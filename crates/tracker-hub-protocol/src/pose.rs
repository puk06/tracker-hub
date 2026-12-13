use crate::error::{Error, Result};

// OpenXR/Monado space-relation flag bits.
pub const ORIENTATION_VALID: u32 = 0x0000_0001;
pub const POSITION_VALID: u32 = 0x0000_0002;
pub const ORIENTATION_TRACKED: u32 = 0x0000_0004;
pub const POSITION_TRACKED: u32 = 0x0000_0008;
pub const LINEAR_VELOCITY_VALID: u32 = 0x0000_0010;
pub const ANGULAR_VELOCITY_VALID: u32 = 0x0000_0020;

pub const BATTERY_UNKNOWN: u8 = 0xFF;

pub const REFERENCE_SPACE_HMD_ORIGIN: u32 = 0;
pub const REFERENCE_SPACE_STAGE: u32 = 1;

pub const REFERENCE_FLAG_HMD: u32 = 1 << 0;
pub const REFERENCE_FLAG_LEFT: u32 = 1 << 1;
pub const REFERENCE_FLAG_RIGHT: u32 = 1 << 2;

pub const POSE_SIZE: usize = 36;
pub const TRACKER_POSE_SIZE: usize = 76;
pub const BACKEND_TRACKER_POSE_SIZE: usize = 80;
pub const REFERENCE_FRAME_SIZE: usize = 124;

/// A rigid pose in OpenXR conventions.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Pose {
    pub position: [f32; 3],
    pub orientation: [f32; 4],
    pub relation_flags: u32,
}

impl Default for Pose {
    fn default() -> Self {
        Self::identity()
    }
}

impl Pose {
    pub fn identity() -> Self {
        Self {
            position: [0.0; 3],
            orientation: [0.0, 0.0, 0.0, 1.0],
            relation_flags: ORIENTATION_VALID
                | POSITION_VALID
                | ORIENTATION_TRACKED
                | POSITION_TRACKED,
        }
    }

    pub fn is_finite(&self) -> bool {
        self.position.iter().all(|v| v.is_finite())
            && self.orientation.iter().all(|v| v.is_finite())
    }

    pub fn quaternion_norm_squared(&self) -> f32 {
        self.orientation.iter().map(|v| v * v).sum()
    }

    pub fn is_valid(&self) -> bool {
        self.relation_flags != 0 && self.is_finite() && self.quaternion_norm_squared() >= 0.1
    }

    pub fn has_position(&self) -> bool {
        self.relation_flags & POSITION_VALID != 0
    }

    pub fn has_orientation(&self) -> bool {
        self.relation_flags & ORIENTATION_VALID != 0
    }
}

/// A tracker pose after calibration, using a session-local tracker index.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct TrackerPose {
    pub tracker_index: u16,
    pub time_ns: i64,
    pub pose: Pose,
    pub linear_velocity: [f32; 3],
    pub angular_velocity: [f32; 3],
    pub battery: u8,
    pub connected: bool,
    pub enabled: bool,
}

impl TrackerPose {
    pub fn encode(&self) -> [u8; TRACKER_POSE_SIZE] {
        let mut out = [0u8; TRACKER_POSE_SIZE];
        write_u16(&mut out, 0, self.tracker_index);
        write_i64(&mut out, 4, self.time_ns);
        write_pose(&mut out, 12, &self.pose);
        write_vec3(&mut out, 48, &self.linear_velocity);
        write_vec3(&mut out, 60, &self.angular_velocity);
        out[72] = self.battery;
        out[73] = u8::from(self.connected);
        out[74] = u8::from(self.enabled);
        out
    }

    pub fn decode(bytes: &[u8]) -> Result<Self> {
        expect_len(bytes, TRACKER_POSE_SIZE)?;
        Ok(Self {
            tracker_index: read_u16(bytes, 0),
            time_ns: read_i64(bytes, 4),
            pose: read_pose(bytes, 12),
            linear_velocity: read_vec3(bytes, 48),
            angular_velocity: read_vec3(bytes, 60),
            battery: bytes[72],
            connected: bytes[73] != 0,
            enabled: bytes[74] != 0,
        })
    }
}

/// A tracker pose in the backend's native frame.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct BackendTrackerPose {
    pub backend_tracker_id: u32,
    pub time_ns: i64,
    pub pose: Pose,
    pub linear_velocity: [f32; 3],
    pub angular_velocity: [f32; 3],
    pub battery: u8,
    pub connected: bool,
    pub enabled: bool,
}

impl BackendTrackerPose {
    pub fn encode(&self) -> [u8; BACKEND_TRACKER_POSE_SIZE] {
        let mut out = [0u8; BACKEND_TRACKER_POSE_SIZE];
        write_u32(&mut out, 0, self.backend_tracker_id);
        write_i64(&mut out, 8, self.time_ns);
        write_pose(&mut out, 16, &self.pose);
        write_vec3(&mut out, 52, &self.linear_velocity);
        write_vec3(&mut out, 64, &self.angular_velocity);
        out[76] = self.battery;
        out[77] = u8::from(self.connected);
        out[78] = u8::from(self.enabled);
        out
    }

    pub fn decode(bytes: &[u8]) -> Result<Self> {
        expect_len(bytes, BACKEND_TRACKER_POSE_SIZE)?;
        Ok(Self {
            backend_tracker_id: read_u32(bytes, 0),
            time_ns: read_i64(bytes, 8),
            pose: read_pose(bytes, 16),
            linear_velocity: read_vec3(bytes, 52),
            angular_velocity: read_vec3(bytes, 64),
            battery: bytes[76],
            connected: bytes[77] != 0,
            enabled: bytes[78] != 0,
        })
    }
}

/// HMD and controller poses used for calibration.
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct ReferenceFrame {
    pub time_ns: i64,
    pub reference_space: u32,
    pub flags: u32,
    pub hmd: Pose,
    pub left: Pose,
    pub right: Pose,
}

impl ReferenceFrame {
    pub fn encode(&self) -> [u8; REFERENCE_FRAME_SIZE] {
        let mut out = [0u8; REFERENCE_FRAME_SIZE];
        write_i64(&mut out, 0, self.time_ns);
        write_u32(&mut out, 8, self.reference_space);
        write_u32(&mut out, 12, self.flags);
        write_pose(&mut out, 16, &self.hmd);
        write_pose(&mut out, 52, &self.left);
        write_pose(&mut out, 88, &self.right);
        out
    }

    pub fn decode(bytes: &[u8]) -> Result<Self> {
        expect_len(bytes, REFERENCE_FRAME_SIZE)?;
        Ok(Self {
            time_ns: read_i64(bytes, 0),
            reference_space: read_u32(bytes, 8),
            flags: read_u32(bytes, 12),
            hmd: read_pose(bytes, 16),
            left: read_pose(bytes, 52),
            right: read_pose(bytes, 88),
        })
    }
}

fn expect_len(bytes: &[u8], expected: usize) -> Result<()> {
    if bytes.len() != expected {
        return Err(Error::BadLength {
            expected,
            got: bytes.len(),
        });
    }
    Ok(())
}

fn write_u16(out: &mut [u8], offset: usize, value: u16) {
    out[offset..offset + 2].copy_from_slice(&value.to_le_bytes());
}

fn write_u32(out: &mut [u8], offset: usize, value: u32) {
    out[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
}

fn write_i64(out: &mut [u8], offset: usize, value: i64) {
    out[offset..offset + 8].copy_from_slice(&value.to_le_bytes());
}

fn write_f32(out: &mut [u8], offset: usize, value: f32) {
    out[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
}

fn write_vec3(out: &mut [u8], offset: usize, value: &[f32; 3]) {
    for (i, v) in value.iter().enumerate() {
        write_f32(out, offset + i * 4, *v);
    }
}

fn write_pose(out: &mut [u8], offset: usize, pose: &Pose) {
    write_vec3(out, offset, &pose.position);
    for (i, v) in pose.orientation.iter().enumerate() {
        write_f32(out, offset + 12 + i * 4, *v);
    }
    write_u32(out, offset + 28, pose.relation_flags);
    write_u32(out, offset + 32, 0);
}

fn read_u16(bytes: &[u8], offset: usize) -> u16 {
    u16::from_le_bytes(bytes[offset..offset + 2].try_into().unwrap())
}

fn read_u32(bytes: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes(bytes[offset..offset + 4].try_into().unwrap())
}

fn read_i64(bytes: &[u8], offset: usize) -> i64 {
    i64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap())
}

fn read_f32(bytes: &[u8], offset: usize) -> f32 {
    f32::from_le_bytes(bytes[offset..offset + 4].try_into().unwrap())
}

fn read_vec3(bytes: &[u8], offset: usize) -> [f32; 3] {
    [
        read_f32(bytes, offset),
        read_f32(bytes, offset + 4),
        read_f32(bytes, offset + 8),
    ]
}

fn read_pose(bytes: &[u8], offset: usize) -> Pose {
    Pose {
        position: read_vec3(bytes, offset),
        orientation: [
            read_f32(bytes, offset + 12),
            read_f32(bytes, offset + 16),
            read_f32(bytes, offset + 20),
            read_f32(bytes, offset + 24),
        ],
        relation_flags: read_u32(bytes, offset + 28),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_pose() -> Pose {
        Pose {
            position: [1.0, 2.0, 3.0],
            orientation: [0.0, 0.707_106_77, 0.0, 0.707_106_77],
            relation_flags: ORIENTATION_VALID
                | POSITION_VALID
                | ORIENTATION_TRACKED
                | POSITION_TRACKED
                | LINEAR_VELOCITY_VALID
                | ANGULAR_VELOCITY_VALID,
        }
    }

    #[test]
    fn tracker_pose_round_trip() {
        let pose = TrackerPose {
            tracker_index: 3,
            time_ns: 123_456_789,
            pose: sample_pose(),
            linear_velocity: [0.1, 0.2, 0.3],
            angular_velocity: [0.4, 0.5, 0.6],
            battery: 96,
            connected: true,
            enabled: false,
        };
        let bytes = pose.encode();
        assert_eq!(bytes.len(), TRACKER_POSE_SIZE);
        assert_eq!(TrackerPose::decode(&bytes).unwrap(), pose);
    }

    #[test]
    fn backend_pose_round_trip() {
        let pose = BackendTrackerPose {
            backend_tracker_id: 42,
            time_ns: 987_654_321,
            pose: sample_pose(),
            linear_velocity: [1.1, 1.2, 1.3],
            angular_velocity: [1.4, 1.5, 1.6],
            battery: BATTERY_UNKNOWN,
            connected: false,
            enabled: true,
        };
        let bytes = pose.encode();
        assert_eq!(bytes.len(), BACKEND_TRACKER_POSE_SIZE);
        assert_eq!(BackendTrackerPose::decode(&bytes).unwrap(), pose);
    }

    #[test]
    fn reference_frame_round_trip() {
        let frame = ReferenceFrame {
            time_ns: 55,
            reference_space: REFERENCE_SPACE_HMD_ORIGIN,
            flags: REFERENCE_FLAG_HMD | REFERENCE_FLAG_LEFT | REFERENCE_FLAG_RIGHT,
            hmd: sample_pose(),
            left: sample_pose(),
            right: Pose::identity(),
        };
        let bytes = frame.encode();
        assert_eq!(bytes.len(), REFERENCE_FRAME_SIZE);
        assert_eq!(ReferenceFrame::decode(&bytes).unwrap(), frame);
    }

    #[test]
    fn rejects_short_payload() {
        let bytes = [0u8; TRACKER_POSE_SIZE - 1];
        assert!(matches!(
            TrackerPose::decode(&bytes),
            Err(Error::BadLength { .. })
        ));
    }

    #[test]
    fn validity_requires_flags_and_finite_values() {
        let mut pose = sample_pose();
        assert!(pose.is_valid());
        pose.relation_flags = 0;
        assert!(!pose.is_valid());
        pose.relation_flags = ORIENTATION_VALID | POSITION_VALID;
        pose.position[0] = f32::NAN;
        assert!(!pose.is_valid());
    }
}
