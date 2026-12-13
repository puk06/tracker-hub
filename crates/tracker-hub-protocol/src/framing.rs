use crate::error::{Error, Result};
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};

/// "THUB" as a little-endian u32.
pub const MAGIC: u32 = 0x4255_4854;
pub const VERSION_MAJOR: u8 = 1;
pub const VERSION_MINOR: u8 = 0;
/// Major protocol version advertised in handshakes.
pub const PROTOCOL_VERSION: u16 = 1;
pub const HEADER_SIZE: usize = 20;
pub const MAX_PAYLOAD: usize = 65_536;

/// A message type. Unknown values are preserved so peers can ignore them
/// instead of treating them as protocol errors.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct MessageType(pub u16);

impl MessageType {
    // Consumer protocol.
    pub const HELLO: Self = Self(0x0001);
    pub const WELCOME: Self = Self(0x0002);
    pub const ERROR: Self = Self(0x0003);
    pub const BYE: Self = Self(0x0004);
    pub const TRACKER_LIST: Self = Self(0x0010);
    pub const TRACKER_POSE: Self = Self(0x0011);
    pub const TRACKER_STATE: Self = Self(0x0012);
    pub const TRACKER_REMOVED: Self = Self(0x0013);
    pub const SET_ENABLED: Self = Self(0x0020);
    pub const SET_POWER: Self = Self(0x0021);
    pub const SET_ROLE: Self = Self(0x0022);
    pub const CALIBRATE: Self = Self(0x0030);
    pub const CANCEL_CALIBRATION: Self = Self(0x0031);
    pub const CALIBRATION_STATUS: Self = Self(0x0032);
    pub const REFERENCE_FRAME: Self = Self(0x0040);
    pub const PING: Self = Self(0x0050);
    pub const PONG: Self = Self(0x0051);

    // Backend protocol.
    pub const BACKEND_HELLO: Self = Self(0x0101);
    pub const BACKEND_WELCOME: Self = Self(0x0102);
    pub const BACKEND_ERROR: Self = Self(0x0103);
    pub const BACKEND_BYE: Self = Self(0x0104);
    pub const SOURCE_INFO: Self = Self(0x0110);
    pub const TRACKER_ADDED: Self = Self(0x0111);
    pub const BACKEND_TRACKER_POSE: Self = Self(0x0112);
    pub const BACKEND_TRACKER_STATE: Self = Self(0x0113);
    pub const BACKEND_TRACKER_REMOVED: Self = Self(0x0114);
    pub const BACKEND_CONTROL: Self = Self(0x0120);
    pub const BACKEND_SHUTDOWN: Self = Self(0x01F0);
}

impl std::fmt::Display for MessageType {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "0x{:04x}", self.0)
    }
}

/// A single protocol frame: a 20-byte header and a payload.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Frame {
    pub version_major: u8,
    pub version_minor: u8,
    pub message_type: MessageType,
    pub sequence: u64,
    pub payload: Vec<u8>,
}

impl Frame {
    pub fn new(message_type: MessageType, sequence: u64, payload: Vec<u8>) -> Self {
        Self {
            version_major: VERSION_MAJOR,
            version_minor: VERSION_MINOR,
            message_type,
            sequence,
            payload,
        }
    }

    pub fn with_version(
        version_major: u8,
        version_minor: u8,
        message_type: MessageType,
        sequence: u64,
        payload: Vec<u8>,
    ) -> Self {
        Self {
            version_major,
            version_minor,
            message_type,
            sequence,
            payload,
        }
    }

    pub fn encode(&self) -> Result<Vec<u8>> {
        if self.payload.len() > MAX_PAYLOAD {
            return Err(Error::PayloadTooLarge(self.payload.len()));
        }

        let mut bytes = Vec::with_capacity(HEADER_SIZE + self.payload.len());
        bytes.extend_from_slice(&MAGIC.to_le_bytes());
        bytes.push(self.version_major);
        bytes.push(self.version_minor);
        bytes.extend_from_slice(&self.message_type.0.to_le_bytes());
        bytes.extend_from_slice(&(self.payload.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&self.sequence.to_le_bytes());
        bytes.extend_from_slice(&self.payload);
        Ok(bytes)
    }

    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < HEADER_SIZE {
            return Err(Error::BadLength {
                expected: HEADER_SIZE,
                got: bytes.len(),
            });
        }

        let (version_major, version_minor, message_type, length, sequence) =
            decode_header(&bytes[..HEADER_SIZE])?;

        let expected = HEADER_SIZE + length;
        if bytes.len() != expected {
            return Err(Error::BadLength {
                expected,
                got: bytes.len(),
            });
        }

        Ok(Self {
            version_major,
            version_minor,
            message_type,
            sequence,
            payload: bytes[HEADER_SIZE..].to_vec(),
        })
    }
}

fn decode_header(header: &[u8]) -> Result<(u8, u8, MessageType, usize, u64)> {
    let magic = u32::from_le_bytes(header[0..4].try_into().unwrap());
    if magic != MAGIC {
        return Err(Error::BadMagic(magic));
    }

    let length = u32::from_le_bytes(header[8..12].try_into().unwrap()) as usize;
    if length > MAX_PAYLOAD {
        return Err(Error::PayloadTooLarge(length));
    }

    let version_major = header[4];
    let version_minor = header[5];
    let message_type = MessageType(u16::from_le_bytes(header[6..8].try_into().unwrap()));
    let sequence = u64::from_le_bytes(header[12..20].try_into().unwrap());

    Ok((version_major, version_minor, message_type, length, sequence))
}

fn io_error(error: std::io::Error) -> Error {
    if error.kind() == std::io::ErrorKind::UnexpectedEof {
        Error::Disconnected
    } else {
        Error::Io(error)
    }
}

/// Write a frame to an async writer.
pub async fn write_frame<W: AsyncWrite + Unpin>(writer: &mut W, frame: &Frame) -> Result<()> {
    let bytes = frame.encode()?;
    writer.write_all(&bytes).await.map_err(io_error)?;
    writer.flush().await.map_err(io_error)?;
    Ok(())
}

/// Read a frame from an async reader.
pub async fn read_frame<R: AsyncRead + Unpin>(reader: &mut R) -> Result<Frame> {
    let mut header = [0u8; HEADER_SIZE];
    reader.read_exact(&mut header).await.map_err(io_error)?;
    let (version_major, version_minor, message_type, length, sequence) = decode_header(&header)?;

    let mut payload = vec![0u8; length];
    if length > 0 {
        reader.read_exact(&mut payload).await.map_err(io_error)?;
    }

    Ok(Frame {
        version_major,
        version_minor,
        message_type,
        sequence,
        payload,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn header_round_trip() {
        let frame = Frame::new(MessageType::HELLO, 7, vec![1, 2, 3, 4]);
        let bytes = frame.encode().unwrap();
        assert_eq!(bytes.len(), HEADER_SIZE + 4);
        assert_eq!(&bytes[0..4], b"THUB");
        let decoded = Frame::decode(&bytes).unwrap();
        assert_eq!(decoded, frame);
    }

    #[test]
    fn rejects_bad_magic() {
        let mut bytes = Frame::new(MessageType::PING, 0, vec![]).encode().unwrap();
        bytes[0] = b'X';
        assert!(matches!(Frame::decode(&bytes), Err(Error::BadMagic(_))));
    }

    #[test]
    fn rejects_truncated_frame() {
        let bytes = Frame::new(MessageType::PING, 0, vec![1]).encode().unwrap();
        assert!(matches!(
            Frame::decode(&bytes[..bytes.len() - 1]),
            Err(Error::BadLength { .. })
        ));
    }
}
