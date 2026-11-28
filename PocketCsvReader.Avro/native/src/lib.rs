use std::ffi::c_void;
use std::io::{self, BufReader, Read};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};

use arrow_array::ffi_stream::FFI_ArrowArrayStream;
use arrow_array::{RecordBatch, RecordBatchReader};
use arrow_avro::reader::{Reader, ReaderBuilder};
use arrow_schema::{ArrowError, SchemaRef};

mod ocf_input;
use ocf_input::OcfInput;

type ReadCallback = unsafe extern "C" fn(*mut c_void, *mut u8, usize) -> isize;

struct Input {
    callback: ReadCallback,
    context: *mut c_void,
}

// The managed owner keeps context alive and serializes all reads and release.
unsafe impl Send for Input {}

impl Read for Input {
    fn read(&mut self, data: &mut [u8]) -> io::Result<usize> {
        if data.is_empty() {
            return Ok(0);
        }
        let size = unsafe { (self.callback)(self.context, data.as_mut_ptr(), data.len()) };
        match usize::try_from(size) {
            Ok(size) if size <= data.len() => Ok(size),
            _ => Err(io::Error::other("managed Avro input read failed")),
        }
    }
}

struct Batches(Reader<OcfInput<Input>>);

impl Iterator for Batches {
    type Item = Result<RecordBatch, ArrowError>;

    fn next(&mut self) -> Option<Self::Item> {
        match catch_unwind(AssertUnwindSafe(|| self.0.next())) {
            Ok(batch) => batch,
            Err(_) => Some(Err(ArrowError::ExternalError(
                io::Error::other("native Avro decoding panicked").into(),
            ))),
        }
    }
}

impl RecordBatchReader for Batches {
    fn schema(&self) -> SchemaRef {
        self.0.schema()
    }
}

// The caller provides writable storage and retains context until stream release.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pocketcsvreader_avro_open(
    callback: ReadCallback,
    context: *mut c_void,
    batch_size: usize,
    stream: *mut FFI_ArrowArrayStream,
    error: *mut u8,
    error_capacity: usize,
) -> usize {
    let result = catch_unwind(|| {
        let reading_blocks = Arc::new(AtomicBool::new(false));
        let input = OcfInput::new(
            BufReader::with_capacity(64 * 1024, Input { callback, context }),
            reading_blocks.clone(),
        );
        let reader = ReaderBuilder::new()
            .with_batch_size(batch_size)
            .build(input)?;
        reading_blocks.store(true, Ordering::Relaxed);
        let batches = FFI_ArrowArrayStream::new(Box::new(Batches(reader)));
        unsafe { stream.write(batches) };
        Ok::<(), ArrowError>(())
    });
    let message = match result {
        Ok(Ok(())) => return 0,
        Ok(Err(error)) => error.to_string(),
        Err(_) => "native Avro initialization panicked".to_string(),
    };
    let count = message.len().min(error_capacity);
    unsafe { std::ptr::copy_nonoverlapping(message.as_ptr(), error, count) };
    count
}
