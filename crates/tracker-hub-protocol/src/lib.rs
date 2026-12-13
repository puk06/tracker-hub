//! Wire protocol for Tracker Hub.
//!
//! The protocol has two codecs:
//!
//! - Fixed little-endian binary records for poses and reference frames.
//! - CBOR maps for control messages.
//!
//! See `docs/protocol.md` for the specification.

pub mod error;
pub mod framing;
pub mod messages;
pub mod pose;

pub use error::{Error, Result};
pub use framing::{
    Frame, HEADER_SIZE, MAGIC, MAX_PAYLOAD, MessageType, PROTOCOL_VERSION, VERSION_MAJOR,
    VERSION_MINOR, read_frame, write_frame,
};
pub use messages::*;
pub use pose::*;
