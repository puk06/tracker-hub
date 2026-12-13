use thiserror::Error;

/// Errors produced by the protocol codec.
#[derive(Debug, Error)]
pub enum Error {
    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),

    #[error("CBOR error: {0}")]
    Cbor(String),

    #[error("bad magic: 0x{0:08x}")]
    BadMagic(u32),

    #[error("payload too large: {0} bytes")]
    PayloadTooLarge(usize),

    #[error("bad payload length: expected {expected}, got {got}")]
    BadLength { expected: usize, got: usize },

    #[error("connection closed")]
    Disconnected,

    #[error("unsupported protocol version {major}.{minor}")]
    UnsupportedVersion { major: u8, minor: u8 },

    #[error("invalid data: {0}")]
    Invalid(String),
}

pub type Result<T> = std::result::Result<T, Error>;
