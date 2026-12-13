use anyhow::Context;
use glam::{Quat, Vec3};
use serde::Deserialize;
use std::collections::HashMap;
use std::path::Path;
use tokio::sync::RwLock;
use tracker_hub_protocol::Pose;

/// A rigid transform from a tracker group's native frame to the reference
/// frame.
#[derive(Debug, Clone, Copy)]
pub struct Transform {
    pub position: [f32; 3],
    pub orientation: [f32; 4],
}

impl Default for Transform {
    fn default() -> Self {
        Self {
            position: [0.0; 3],
            orientation: [0.0, 0.0, 0.0, 1.0],
        }
    }
}

impl Transform {
    fn quat(&self) -> Quat {
        let q = Quat::from_xyzw(
            self.orientation[0],
            self.orientation[1],
            self.orientation[2],
            self.orientation[3],
        );
        if q.length_squared() > f32::EPSILON {
            q.normalize()
        } else {
            Quat::IDENTITY
        }
    }

    pub fn apply_pose(&self, pose: &Pose) -> Pose {
        let q = self.quat();
        let translation = Vec3::from_array(self.position);
        let pose_q = Quat::from_xyzw(
            pose.orientation[0],
            pose.orientation[1],
            pose.orientation[2],
            pose.orientation[3],
        );
        let pose_p = Vec3::from_array(pose.position);

        let out_q = q * pose_q;
        let out_p = q * pose_p + translation;

        Pose {
            position: out_p.to_array(),
            orientation: [out_q.x, out_q.y, out_q.z, out_q.w],
            relation_flags: pose.relation_flags,
        }
    }

    pub fn rotate_vector(&self, value: [f32; 3]) -> [f32; 3] {
        (self.quat() * Vec3::from_array(value)).to_array()
    }
}

#[derive(Debug, Default, Deserialize)]
struct CalibrationFile {
    #[serde(default)]
    groups: HashMap<String, CalibrationGroupFile>,
}

#[derive(Debug, Deserialize)]
struct CalibrationGroupFile {
    transform: TransformFile,
}

#[derive(Debug, Deserialize)]
struct TransformFile {
    position: [f32; 3],
    orientation: [f32; 4],
}

/// Saved transforms, keyed by calibration group.
#[derive(Debug, Default)]
pub struct CalibrationStore {
    groups: RwLock<HashMap<String, Transform>>,
}

impl CalibrationStore {
    pub async fn load(path: &Path) -> anyhow::Result<Self> {
        let text = match tokio::fs::read_to_string(path).await {
            Ok(text) => text,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                return Ok(Self::default());
            }
            Err(e) => {
                return Err(e).with_context(|| format!("reading calibrations {}", path.display()));
            }
        };

        let file: CalibrationFile = serde_json::from_str(&text)
            .with_context(|| format!("parsing calibrations {}", path.display()))?;

        let groups = file
            .groups
            .into_iter()
            .map(|(id, group)| {
                (
                    id,
                    Transform {
                        position: group.transform.position,
                        orientation: group.transform.orientation,
                    },
                )
            })
            .collect();

        Ok(Self {
            groups: RwLock::new(groups),
        })
    }

    pub async fn get(&self, group: &str) -> Option<Transform> {
        self.groups.read().await.get(group).copied()
    }

    pub async fn apply_pose(&self, group: &str, pose: &Pose) -> Pose {
        match self.get(group).await {
            Some(transform) => transform.apply_pose(pose),
            None => *pose,
        }
    }

    pub async fn set(&self, group: String, transform: Transform) {
        self.groups.write().await.insert(group, transform);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tracker_hub_protocol::{ORIENTATION_VALID, POSITION_VALID};

    fn pose() -> Pose {
        Pose {
            position: [1.0, 2.0, 3.0],
            orientation: [0.0, 0.0, 0.0, 1.0],
            relation_flags: ORIENTATION_VALID | POSITION_VALID,
        }
    }

    #[test]
    fn identity_is_noop() {
        let transform = Transform::default();
        assert_eq!(transform.apply_pose(&pose()), pose());
    }

    #[test]
    fn translation_is_applied() {
        let transform = Transform {
            position: [1.0, 0.0, -1.0],
            orientation: [0.0, 0.0, 0.0, 1.0],
        };
        let result = transform.apply_pose(&pose());
        assert_eq!(result.position, [2.0, 2.0, 2.0]);
    }

    #[test]
    fn rotation_is_applied() {
        let half = std::f32::consts::FRAC_1_SQRT_2;
        let transform = Transform {
            position: [0.0; 3],
            orientation: [0.0, half, 0.0, half],
        };
        let result = transform.apply_pose(&pose());
        assert!((result.position[0] - 3.0).abs() < 1e-5);
        assert!((result.position[1] - 2.0).abs() < 1e-5);
        assert!((result.position[2] + 1.0).abs() < 1e-5);
    }
}
