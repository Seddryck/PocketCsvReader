//! The CRC API used by the pinned arrow-avro Snappy codec.

use std::marker::PhantomData;

pub struct IsoHdlc(());

pub const CRC_32_ISO_HDLC: IsoHdlc = IsoHdlc(());

pub struct Crc<T>(PhantomData<T>);

impl Crc<u32> {
    pub const fn new(_: &IsoHdlc) -> Self {
        Self(PhantomData)
    }

    pub fn checksum(&self, bytes: &[u8]) -> u32 {
        crc32fast::hash(bytes)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn matches_iso_hdlc_check_value() {
        let crc = Crc::<u32>::new(&CRC_32_ISO_HDLC);
        assert_eq!(crc.checksum(b"123456789"), 0xcbf4_3926);
        assert_eq!(crc.checksum(b""), 0);
    }
}
