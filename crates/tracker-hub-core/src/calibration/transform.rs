use glam::{Quat, Vec3};
use serde::{Deserialize, Serialize};
use tracker_hub_protocol::Pose;

/// A rigid transform from a tracker group's native frame to the reference
/// frame.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct Transform {
    pub position: [f32; 3],
    pub orientation: [f32; 4],
}

impl Default for Transform {
    fn default() -> Self {
        Self::identity()
    }
}

impl Transform {
    pub fn identity() -> Self {
        Self {
            position: [0.0; 3],
            orientation: [0.0, 0.0, 0.0, 1.0],
        }
    }

    pub fn from_pose(pose: &Pose) -> Self {
        Self {
            position: pose.position,
            orientation: pose.orientation,
        }
    }

    pub fn to_pose(self, relation_flags: u32) -> Pose {
        Pose {
            position: self.position,
            orientation: self.orientation,
            relation_flags,
        }
    }

    pub fn quat(&self) -> Quat {
        let q = Quat::from_xyzw(
            self.orientation[0],
            self.orientation[1],
            self.orientation[2],
            self.orientation[3],
        );
        if q.length_squared() > 1e-6 && q.is_finite() {
            q.normalize()
        } else {
            Quat::IDENTITY
        }
    }

    pub fn compose(&self, other: &Transform) -> Transform {
        let q = self.quat() * other.quat();
        let p = self.quat() * Vec3::from_array(other.position) + Vec3::from_array(self.position);

        Self {
            position: p.to_array(),
            orientation: [q.x, q.y, q.z, q.w],
        }
    }

    pub fn inverse(&self) -> Transform {
        let q = self.quat().conjugate();
        let p = q * -Vec3::from_array(self.position);

        Self {
            position: p.to_array(),
            orientation: [q.x, q.y, q.z, q.w],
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

    pub fn slerp(&self, other: &Transform, t: f32) -> Transform {
        let q = self.quat().slerp(other.quat(), t.clamp(0.0, 1.0));
        let p = Vec3::from_array(self.position)
            .lerp(Vec3::from_array(other.position), t.clamp(0.0, 1.0));

        Self {
            position: p.to_array(),
            orientation: [q.x, q.y, q.z, q.w],
        }
    }

    pub fn angle_to(&self, other: &Transform) -> f32 {
        self.quat().angle_between(other.quat()).abs()
    }

    pub fn position_distance(&self, other: &Transform) -> f32 {
        Vec3::from_array(self.position).distance(Vec3::from_array(other.position))
    }

    pub fn deviation(&self, other: &Transform) -> (f32, f32) {
        (
            self.position_distance(other),
            self.angle_to(other).to_degrees(),
        )
    }

    pub fn is_finite(&self) -> bool {
        self.position.iter().all(|value| value.is_finite())
            && self.orientation.iter().all(|value| value.is_finite())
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
        let transform = Transform::identity();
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

    #[test]
    fn compose_and_inverse_round_trip() {
        let transform = Transform {
            position: [1.0, -2.0, 3.0],
            orientation: [0.0, 0.707_106_77, 0.0, 0.707_106_77],
        };
        let identity = transform.compose(&transform.inverse());
        assert!(identity.position_distance(&Transform::identity()) < 1e-5);
        assert!(identity.angle_to(&Transform::identity()) < 1e-5);
    }

    #[test]
    fn slerp_reaches_endpoints() {
        let a = Transform::identity();
        let b = Transform {
            position: [1.0, 2.0, 3.0],
            orientation: [0.0, 0.707_106_77, 0.0, 0.707_106_77],
        };
        assert!(a.slerp(&b, 0.0).deviation(&a).0 < 1e-5);
        assert!(a.slerp(&b, 1.0).deviation(&b).0 < 1e-5);
    }
}
