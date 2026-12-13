//! CBOR control messages.
//!
//! Field names are the wire names. Readers must ignore unknown fields.

use crate::error::{Error, Result};
use crate::framing::PROTOCOL_VERSION;
use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};

fn default_true() -> bool {
    true
}

fn default_role() -> String {
    "none".to_string()
}

fn default_reference_space() -> String {
    "hmd_origin".to_string()
}

fn default_reference_device() -> String {
    "hmd".to_string()
}

fn default_clock() -> String {
    "monotonic".to_string()
}

/// Encode a control payload as CBOR.
pub fn encode_cbor<T: Serialize>(value: &T) -> Result<Vec<u8>> {
    let mut bytes = Vec::new();
    ciborium::ser::into_writer(value, &mut bytes).map_err(|e| Error::Cbor(e.to_string()))?;
    Ok(bytes)
}

/// Decode a control payload from CBOR.
pub fn decode_cbor<T: DeserializeOwned>(bytes: &[u8]) -> Result<T> {
    ciborium::de::from_reader(bytes).map_err(|e| Error::Cbor(e.to_string()))
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
pub struct ProtocolRange {
    pub min: u16,
    pub max: u16,
}

impl ProtocolRange {
    pub fn current() -> Self {
        Self {
            min: PROTOCOL_VERSION,
            max: PROTOCOL_VERSION,
        }
    }

    pub fn supports(&self, version: u16) -> bool {
        self.min <= version && version <= self.max
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Hello {
    pub protocol: ProtocolRange,
    pub client: String,
    pub client_version: String,
    pub slots: u16,
    #[serde(default = "default_reference_space")]
    pub reference_space: String,
    #[serde(default = "default_clock")]
    pub clock: String,
    #[serde(default = "default_true")]
    pub poses: bool,
    #[serde(default)]
    pub features: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Welcome {
    pub protocol: u16,
    pub server: String,
    pub server_version: String,
    pub session_id: String,
    pub slots: u16,
    pub tracker_count: usize,
    #[serde(default)]
    pub features: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct TrackerInfo {
    pub index: u16,
    pub id: String,
    pub source: String,
    pub name: String,
    #[serde(default)]
    pub serial: String,
    #[serde(default)]
    pub model: String,
    #[serde(default = "default_role")]
    pub role: String,
    pub connected: bool,
    pub enabled: bool,
    #[serde(default)]
    pub battery: Option<u8>,
    #[serde(default)]
    pub capabilities: Vec<String>,
    #[serde(default)]
    pub group: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct TrackerList {
    pub trackers: Vec<TrackerInfo>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct TrackerStateUpdate {
    pub index: u16,
    #[serde(default)]
    pub id: Option<String>,
    #[serde(default)]
    pub connected: Option<bool>,
    #[serde(default)]
    pub enabled: Option<bool>,
    #[serde(default)]
    pub battery: Option<u8>,
    #[serde(default)]
    pub state: Option<String>,
    #[serde(default)]
    pub role: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct TrackerRemoved {
    pub index: u16,
    pub id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct SetEnabled {
    pub id: String,
    pub enabled: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct SetPower {
    pub id: String,
    pub power: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct SetRole {
    pub id: String,
    pub role: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Calibrate {
    pub group: String,
    pub tracker: String,
    #[serde(default = "default_reference_device")]
    pub reference: String,
    pub mode: String,
    #[serde(default)]
    pub samples: Option<u32>,
    #[serde(default)]
    pub reset: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct CancelCalibration {
    pub group: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
pub struct CalibrationStatus {
    pub group: String,
    pub state: String,
    #[serde(default)]
    pub progress: f32,
    #[serde(default)]
    pub samples: u32,
    #[serde(default)]
    pub required: u32,
    #[serde(default)]
    pub deviation_m: f32,
    #[serde(default)]
    pub deviation_deg: f32,
    #[serde(default)]
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct ErrorPayload {
    pub code: String,
    pub message: String,
    #[serde(default)]
    pub fatal: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct SourceInfo {
    pub id: String,
    pub kind: String,
    pub display_name: String,
    #[serde(default)]
    pub space_fingerprint: Option<String>,
    #[serde(default)]
    pub capabilities: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct BackendHello {
    pub protocol: ProtocolRange,
    pub backend: String,
    pub backend_version: String,
    pub sources: Vec<SourceInfo>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct BackendWelcome {
    pub protocol: u16,
    pub session_id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct TrackerAdded {
    pub source: String,
    pub backend_tracker_id: u32,
    #[serde(default)]
    pub serial: Option<String>,
    pub name: String,
    #[serde(default)]
    pub model: Option<String>,
    #[serde(default)]
    pub battery: Option<u8>,
    #[serde(default)]
    pub capabilities: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct BackendTrackerState {
    pub source: String,
    pub backend_tracker_id: u32,
    pub connected: bool,
    #[serde(default)]
    pub battery: Option<u8>,
    #[serde(default)]
    pub state: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct BackendTrackerRemoved {
    pub source: String,
    pub backend_tracker_id: u32,
}

/// A single control message from the core to a backend. Only the fields that
/// are present are meaningful.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
pub struct BackendControl {
    pub source: String,
    pub backend_tracker_id: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub enabled: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub power: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pair: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub identify: Option<u32>,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hello_round_trip() {
        let hello = Hello {
            protocol: ProtocolRange::current(),
            client: "wivrn".to_string(),
            client_version: "26.12".to_string(),
            slots: 8,
            reference_space: "hmd_origin".to_string(),
            clock: "monotonic".to_string(),
            poses: true,
            features: vec!["battery".to_string()],
        };
        let bytes = encode_cbor(&hello).unwrap();
        assert_eq!(decode_cbor::<Hello>(&bytes).unwrap(), hello);
    }

    #[test]
    fn tracker_list_round_trip() {
        let list = TrackerList {
            trackers: vec![TrackerInfo {
                index: 0,
                id: "vut:default/ABC123".to_string(),
                source: "vut:default".to_string(),
                name: "VIVE Ultimate Tracker ABC123".to_string(),
                serial: "ABC123".to_string(),
                model: "VIVE Ultimate Tracker".to_string(),
                role: "left_foot".to_string(),
                connected: true,
                enabled: true,
                battery: Some(96),
                capabilities: vec!["battery".to_string(), "power".to_string()],
                group: "vut:default".to_string(),
            }],
        };
        let bytes = encode_cbor(&list).unwrap();
        assert_eq!(decode_cbor::<TrackerList>(&bytes).unwrap(), list);
    }

    #[test]
    fn backend_hello_round_trip() {
        let hello = BackendHello {
            protocol: ProtocolRange::current(),
            backend: "tracker-hub-vut".to_string(),
            backend_version: "0.1.0".to_string(),
            sources: vec![SourceInfo {
                id: "vut:default".to_string(),
                kind: "vut".to_string(),
                display_name: "VIVE Ultimate Tracker".to_string(),
                space_fingerprint: None,
                capabilities: vec!["battery".to_string()],
            }],
        };
        let bytes = encode_cbor(&hello).unwrap();
        assert_eq!(decode_cbor::<BackendHello>(&bytes).unwrap(), hello);
    }

    #[test]
    fn backend_control_round_trip() {
        let control = BackendControl {
            source: "vut:default".to_string(),
            backend_tracker_id: 3,
            enabled: Some(false),
            power: None,
            pair: None,
            identify: None,
        };
        let bytes = encode_cbor(&control).unwrap();
        assert_eq!(decode_cbor::<BackendControl>(&bytes).unwrap(), control);
    }

    #[test]
    fn unknown_fields_are_ignored() {
        use ciborium::value::Value;

        let value = Value::Map(vec![
            (Value::Text("min".to_string()), Value::Integer(1u64.into())),
            (Value::Text("max".to_string()), Value::Integer(1u64.into())),
            (
                Value::Text("a_field_from_the_future".to_string()),
                Value::Text("ignored".to_string()),
            ),
        ]);
        let mut bytes = Vec::new();
        ciborium::ser::into_writer(&value, &mut bytes).unwrap();
        let range: ProtocolRange = decode_cbor(&bytes).unwrap();
        assert_eq!(range, ProtocolRange::current());
    }
}
