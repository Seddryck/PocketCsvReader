use std::io::{self, BufRead, BufReader, Read};
use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};

// arrow-avro's synchronous reader treats EOF as end of stream even if its last
// block is incomplete. Track the end of each block without copying its bytes.
pub(crate) struct OcfInput<R> {
    reader: BufReader<R>,
    reading_blocks: Arc<AtomicBool>,
    block: BlockBoundary,
}

impl<R: Read> OcfInput<R> {
    pub(crate) fn new(reader: BufReader<R>, reading_blocks: Arc<AtomicBool>) -> Self {
        Self {
            reader,
            reading_blocks,
            block: BlockBoundary::Start,
        }
    }
}

impl<R: Read> Read for OcfInput<R> {
    fn read(&mut self, output: &mut [u8]) -> io::Result<usize> {
        let input = self.fill_buf()?;
        let count = input.len().min(output.len());
        output[..count].copy_from_slice(&input[..count]);
        self.consume(count);
        Ok(count)
    }
}

impl<R: Read> BufRead for OcfInput<R> {
    fn fill_buf(&mut self) -> io::Result<&[u8]> {
        let bytes = self.reader.fill_buf()?;
        if bytes.is_empty()
            && self.reading_blocks.load(Ordering::Relaxed)
            && !matches!(self.block, BlockBoundary::Start)
        {
            return Err(io::Error::new(
                io::ErrorKind::UnexpectedEof,
                "incomplete Avro block at end of input",
            ));
        }
        Ok(bytes)
    }

    fn consume(&mut self, count: usize) {
        if self.reading_blocks.load(Ordering::Relaxed) {
            self.block.observe(&self.reader.buffer()[..count]);
        }
        self.reader.consume(count);
    }
}

enum BlockBoundary {
    Start,
    Count,
    Size { encoded: u64, shift: u32 },
    Body(u64),
}

impl BlockBoundary {
    fn observe(&mut self, mut bytes: &[u8]) {
        while let Some((&byte, rest)) = bytes.split_first() {
            match *self {
                Self::Start | Self::Count => {
                    *self = if byte < 0x80 {
                        Self::Size {
                            encoded: 0,
                            shift: 0,
                        }
                    } else {
                        Self::Count
                    };
                    bytes = rest;
                }
                Self::Size { encoded, shift } => {
                    // arrow-avro validates both varints before reporting them consumed.
                    let encoded = encoded | (u64::from(byte & 0x7f) << shift);
                    *self = if byte < 0x80 {
                        Self::Body((encoded >> 1) + 16)
                    } else {
                        Self::Size {
                            encoded,
                            shift: shift + 7,
                        }
                    };
                    bytes = rest;
                }
                Self::Body(remaining) => {
                    let count = remaining.min(bytes.len() as u64);
                    let remaining = remaining - count;
                    *self = if remaining == 0 {
                        Self::Start
                    } else {
                        Self::Body(remaining)
                    };
                    bytes = &bytes[count as usize..];
                }
            }
        }
    }
}
