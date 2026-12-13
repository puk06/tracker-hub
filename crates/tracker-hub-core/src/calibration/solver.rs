use crate::calibration::transform::Transform;
use nalgebra::{
    Dyn, Matrix3, OMatrix, Quaternion, Rotation3, RowVector3, U1, U3, UnitQuaternion, Vector3,
};
use thiserror::Error;

/// One paired sample: the reference device pose in the reference frame and
/// the calibration tracker pose in its native frame.
#[derive(Debug, Clone, Copy)]
pub struct Sample {
    pub reference: Transform,
    pub tracker: Transform,
    pub time_ns: i64,
}

#[derive(Debug, Clone, Copy)]
pub struct SolveResult {
    pub transform: Transform,
    pub deviation_m: f32,
    pub deviation_deg: f32,
    pub mount_offset_deg: f32,
}

#[derive(Debug, Clone, Copy, Error)]
pub enum SolverError {
    #[error("not enough usable samples")]
    NotEnoughSamples,
    #[error("degenerate motion; move and rotate more")]
    Degenerate,
    #[error("calibration result is invalid: implausible translation")]
    InvalidTranslation,
    #[error(
        "calibration result is invalid: RMS deviation {deviation_m:.2} m / {deviation_deg:.1} deg; \
         the reference device and tracker must move together"
    )]
    LargeDeviation {
        deviation_m: f32,
        deviation_deg: f32,
    },
}

#[derive(Debug, Clone, Copy)]
struct PoseD {
    basis: Rotation3<f64>,
    origin: Vector3<f64>,
}

impl From<Transform> for PoseD {
    fn from(value: Transform) -> Self {
        let orientation = Quaternion::new(
            value.orientation[3] as f64,
            value.orientation[0] as f64,
            value.orientation[1] as f64,
            value.orientation[2] as f64,
        );

        let norm = orientation.norm();
        let rotation = if norm > 1e-9 {
            UnitQuaternion::from_quaternion(orientation / norm)
        } else {
            UnitQuaternion::identity()
        };

        Self {
            basis: rotation.to_rotation_matrix(),
            origin: Vector3::new(
                value.position[0] as f64,
                value.position[1] as f64,
                value.position[2] as f64,
            ),
        }
    }
}

#[derive(Debug, Clone, Copy)]
struct SampleD {
    a: PoseD,
    b: PoseD,
}

struct DeltaRotSample {
    a: RowVector3<f64>,
    b: RowVector3<f64>,
}

impl DeltaRotSample {
    fn new(new: &SampleD, old: &SampleD) -> Option<Self> {
        let delta_a = new.a.basis * old.a.basis.transpose();
        let delta_b = new.b.basis * old.b.basis.transpose();

        let angle_a = angle_from_mat3a(delta_a.matrix());
        let angle_b = angle_from_mat3a(delta_b.matrix());
        let axis_a = axis_from_mat3a(delta_a.matrix());
        let axis_b = axis_from_mat3a(delta_b.matrix());

        if angle_a < 0.4
            || angle_b < 0.4
            || axis_a.norm_squared() < 0.1
            || axis_b.norm_squared() < 0.1
        {
            return None;
        }

        Some(Self {
            a: axis_a.normalize(),
            b: axis_b.normalize(),
        })
    }
}

fn axis_from_mat3a(matrix: &Matrix3<f64>) -> RowVector3<f64> {
    RowVector3::new(
        matrix.row(2)[1] - matrix.row(1)[2],
        matrix.row(0)[2] - matrix.row(2)[0],
        matrix.row(1)[0] - matrix.row(0)[1],
    )
}

fn angle_from_mat3a(matrix: &Matrix3<f64>) -> f64 {
    ((matrix.row(0)[0] + matrix.row(1)[1] + matrix.row(2)[2] - 1.0) / 2.0).acos()
}

/// Solve a one-shot calibration using the OpenVR-SpaceCalibrator / MoToC
/// sampled method.
pub fn solve(samples: &[Sample]) -> Result<SolveResult, SolverError> {
    let usable: Vec<SampleD> = samples
        .iter()
        .filter(|sample| sample.reference.is_finite() && sample.tracker.is_finite())
        .map(|sample| SampleD {
            a: sample.reference.into(),
            b: sample.tracker.into(),
        })
        .collect();

    if usable.len() < 20 {
        return Err(SolverError::NotEnoughSamples);
    }

    let rotation = calibrate_rotation(&usable)?;
    let translation = calibrate_translation(&usable, &rotation)?;

    if !translation.iter().all(|value| value.is_finite()) || translation.norm() > 100.0 {
        return Err(SolverError::InvalidTranslation);
    }

    let quaternion = UnitQuaternion::from_rotation_matrix(&rotation).into_inner();
    let transform = Transform {
        position: [
            translation.x as f32,
            translation.y as f32,
            translation.z as f32,
        ],
        orientation: [
            quaternion.i as f32,
            quaternion.j as f32,
            quaternion.k as f32,
            quaternion.w as f32,
        ],
    };

    let (deviation_m, _) = deviation(samples, &transform);
    let (mount_offset_deg, residual_deg) = orientation_fit(samples, &rotation);
    if deviation_m > 1.0 || residual_deg > 60.0 {
        return Err(SolverError::LargeDeviation {
            deviation_m,
            deviation_deg: residual_deg,
        });
    }

    Ok(SolveResult {
        transform,
        deviation_m,
        deviation_deg: residual_deg,
        mount_offset_deg,
    })
}

/// Update only the translation of an existing calibration, keeping its
/// rotation. Useful when the reference device's orientation tracking is less
/// reliable than its position tracking.
pub fn solve_translation(
    samples: &[Sample],
    calibration: Transform,
) -> Result<SolveResult, SolverError> {
    let usable: Vec<Sample> = samples
        .iter()
        .copied()
        .filter(|sample| sample.reference.is_finite() && sample.tracker.is_finite())
        .collect();

    if usable.len() < 20 {
        return Err(SolverError::NotEnoughSamples);
    }

    let rotation = PoseD::from(calibration);
    let mut sum = Vector3::zeros();

    for sample in &usable {
        let tracker_position = Vector3::new(
            sample.tracker.position[0] as f64,
            sample.tracker.position[1] as f64,
            sample.tracker.position[2] as f64,
        );
        let reference_position = Vector3::new(
            sample.reference.position[0] as f64,
            sample.reference.position[1] as f64,
            sample.reference.position[2] as f64,
        );
        sum += reference_position - rotation.basis * tracker_position;
    }

    let translation = sum / usable.len() as f64;
    if !translation.iter().all(|value| value.is_finite()) || translation.norm() > 100.0 {
        return Err(SolverError::InvalidTranslation);
    }

    let transform = Transform {
        position: [
            translation.x as f32,
            translation.y as f32,
            translation.z as f32,
        ],
        orientation: calibration.orientation,
    };

    let (deviation_m, _) = deviation(samples, &transform);
    if deviation_m > 0.25 {
        return Err(SolverError::LargeDeviation {
            deviation_m,
            deviation_deg: 0.0,
        });
    }

    Ok(SolveResult {
        transform,
        deviation_m,
        deviation_deg: 0.0,
        mount_offset_deg: 0.0,
    })
}

/// Estimate the constant body-frame rotation between the calibration tracker
/// and the reference device, then return the residual orientation error after
/// removing it. The mount rotation is physical: it must not be baked into the
/// group transform, but it should not make an otherwise good calibration fail.
fn orientation_fit(samples: &[Sample], rotation: &Rotation3<f64>) -> (f32, f32) {
    let rotation = UnitQuaternion::from_rotation_matrix(rotation);
    let offsets: Vec<UnitQuaternion<f64>> = samples
        .iter()
        .filter(|sample| sample.reference.is_finite() && sample.tracker.is_finite())
        .map(|sample| {
            let predicted = rotation * to_unit(sample.tracker.orientation);
            let observed = to_unit(sample.reference.orientation);
            predicted.conjugate() * observed
        })
        .collect();

    if offsets.is_empty() {
        return (0.0, 0.0);
    }

    let first = offsets[0];
    let mut sum = Quaternion::new(0.0, 0.0, 0.0, 0.0);
    for offset in &offsets {
        let sign = if offset.coords.dot(&first.coords) < 0.0 {
            -1.0
        } else {
            1.0
        };
        sum += offset.into_inner() * sign;
    }

    let norm = sum.norm();
    let mount = if norm > 1e-9 && norm.is_finite() {
        UnitQuaternion::from_quaternion(sum / norm)
    } else {
        UnitQuaternion::identity()
    };

    let mut sum_sq = 0.0;
    for sample in samples {
        if !sample.reference.is_finite() || !sample.tracker.is_finite() {
            continue;
        }
        let predicted = rotation * to_unit(sample.tracker.orientation) * mount;
        let observed = to_unit(sample.reference.orientation);
        let angle = observed.rotation_to(&predicted).angle();
        sum_sq += angle * angle;
    }

    let count = samples
        .iter()
        .filter(|sample| sample.reference.is_finite() && sample.tracker.is_finite())
        .count()
        .max(1);
    let residual = (sum_sq / count as f64).sqrt();

    (
        mount.angle().to_degrees() as f32,
        residual.to_degrees() as f32,
    )
}

fn to_unit(value: [f32; 4]) -> UnitQuaternion<f64> {
    let quaternion = Quaternion::new(
        value[3] as f64,
        value[0] as f64,
        value[1] as f64,
        value[2] as f64,
    );
    let norm = quaternion.norm();
    if norm > 1e-9 && norm.is_finite() {
        UnitQuaternion::from_quaternion(quaternion / norm)
    } else {
        UnitQuaternion::identity()
    }
}

fn calibrate_rotation(samples: &[SampleD]) -> Result<Rotation3<f64>, SolverError> {
    let mut deltas = Vec::new();

    for i in 0..samples.len() {
        for j in 0..i {
            if let Some(delta) = DeltaRotSample::new(&samples[i], &samples[j]) {
                deltas.push(delta);
            }
        }
    }

    if deltas.len() < 10 {
        return Err(SolverError::Degenerate);
    }

    let mut a_centroid = RowVector3::zeros();
    let mut b_centroid = RowVector3::zeros();

    for delta in &deltas {
        a_centroid += delta.a;
        b_centroid += delta.b;
    }

    let inverse_len = 1.0 / deltas.len() as f64;
    a_centroid *= inverse_len;
    b_centroid *= inverse_len;

    let mut a_points = OMatrix::<f64, Dyn, U3>::zeros(deltas.len());
    let mut b_points = OMatrix::<f64, Dyn, U3>::zeros(deltas.len());

    for (i, delta) in deltas.iter().enumerate() {
        a_points.set_row(i, &(delta.a - a_centroid));
        b_points.set_row(i, &(delta.b - b_centroid));
    }

    let cross_covariance = a_points.transpose() * b_points;
    let svd = cross_covariance.svd(true, true);
    let u = svd.u.ok_or(SolverError::Degenerate)?;
    let v = svd.v_t.ok_or(SolverError::Degenerate)?.transpose();

    let mut correction = Matrix3::identity();
    if (u * v.transpose()).determinant() < 0.0 {
        correction.row_mut(2)[2] = -1.0;
    }

    let rotation = v * correction * u.transpose();
    let rotation = rotation.transpose();

    Ok(Rotation3::from_matrix_unchecked(rotation))
}

fn calibrate_translation(
    samples: &[SampleD],
    rotation: &Rotation3<f64>,
) -> Result<Vector3<f64>, SolverError> {
    let mut deltas = Vec::new();

    for i in 0..samples.len() {
        let mut current = samples[i];
        current.b.basis = rotation * current.b.basis;
        current.b.origin = rotation * current.b.origin;

        for previous in samples.iter().take(i) {
            let mut previous = *previous;
            previous.b.basis = rotation * previous.b.basis;
            previous.b.origin = rotation * previous.b.origin;

            let rot_a_i = current.a.basis.transpose();
            let rot_a_j = previous.a.basis.transpose();
            let delta_rot_a = rot_a_j.matrix() - rot_a_i.matrix();
            let constant_a = rot_a_j * (previous.a.origin - previous.b.origin)
                - rot_a_i * (current.a.origin - current.b.origin);
            deltas.push((constant_a, delta_rot_a));

            let rot_b_i = current.b.basis.transpose();
            let rot_b_j = previous.b.basis.transpose();
            let delta_rot_b = rot_b_j.matrix() - rot_b_i.matrix();
            let constant_b = rot_b_j * (previous.a.origin - previous.b.origin)
                - rot_b_i * (current.a.origin - current.b.origin);
            deltas.push((constant_b, delta_rot_b));
        }
    }

    if deltas.is_empty() {
        return Err(SolverError::Degenerate);
    }

    let mut constants = OMatrix::<f64, Dyn, U1>::zeros(deltas.len() * 3);
    let mut coefficients = OMatrix::<f64, Dyn, U3>::zeros(deltas.len() * 3);

    for (i, (constant, delta_rotation)) in deltas.iter().enumerate() {
        for axis in 0..3 {
            constants[i * 3 + axis] = constant[axis];
            coefficients.set_row(i * 3 + axis, &delta_rotation.row(axis));
        }
    }

    let solution = coefficients
        .svd(true, true)
        .solve(&constants, f64::EPSILON)
        .map_err(|_| SolverError::Degenerate)?;

    Ok(Vector3::new(solution[0], solution[1], solution[2]))
}

/// RMS position and orientation deviation of a transform against the samples.
pub fn deviation(samples: &[Sample], transform: &Transform) -> (f32, f32) {
    if samples.is_empty() {
        return (0.0, 0.0);
    }

    let mut sum_m = 0.0f64;
    let mut sum_deg = 0.0f64;

    for sample in samples {
        let predicted = transform.compose(&sample.tracker);
        let (position_error, angle_error) = predicted.deviation(&sample.reference);
        sum_m += (position_error as f64) * (position_error as f64);
        sum_deg += (angle_error as f64) * (angle_error as f64);
    }

    let count = samples.len() as f64;
    (
        (sum_m / count).sqrt() as f32,
        (sum_deg / count).sqrt() as f32,
    )
}

/// Blend a continuous correction into the current transform. The caller is
/// responsible for anomaly detection using the returned deviation.
pub fn continuous_update(
    current: Transform,
    reference: Transform,
    tracker: Transform,
    alpha: f32,
) -> (Transform, f32, f32) {
    let predicted = current.compose(&tracker);
    let correction = reference.compose(&predicted.inverse());
    let (deviation_m, deviation_deg) = correction.deviation(&Transform::identity());

    if deviation_m > 2.0 || deviation_deg > 90.0 {
        return (current, deviation_m, deviation_deg);
    }

    let small = correction.slerp(&Transform::identity(), 1.0 - alpha.clamp(0.0, 1.0));
    (small.compose(&current), deviation_m, deviation_deg)
}

#[cfg(test)]
mod tests {
    use super::*;
    use glam::{EulerRot, Quat};

    fn trajectory(i: usize) -> Transform {
        let t = i as f32 * 0.05;
        let rotation = Quat::from_euler(EulerRot::XYZ, t * 0.9, t * 0.4, t * 0.2);

        Transform {
            position: [(t * 0.6).sin() * 0.5, 1.0 + t * 0.03, (t * 0.6).cos() * 0.5],
            orientation: [rotation.x, rotation.y, rotation.z, rotation.w],
        }
    }

    fn truth() -> Transform {
        let rotation = Quat::from_euler(EulerRot::XYZ, 0.4, -0.2, 0.3);
        Transform {
            position: [0.5, 1.2, -0.4],
            orientation: [rotation.x, rotation.y, rotation.z, rotation.w],
        }
    }

    fn samples(count: usize, error: Transform) -> Vec<Sample> {
        (0..count)
            .map(|i| {
                let tracker = trajectory(i);
                Sample {
                    reference: error.compose(&tracker),
                    tracker,
                    time_ns: i as i64 * 10_000_000,
                }
            })
            .collect()
    }

    #[test]
    fn recovers_known_transform() {
        let samples = samples(200, truth());
        let result = solve(&samples).expect("solver result");
        let (position_error, angle_error) = result.transform.deviation(&truth());

        assert!(position_error < 0.05, "position error {position_error}");
        assert!(angle_error < 2.0, "angle error {angle_error}");
        assert!(result.deviation_m < 0.05);
        assert!(result.deviation_deg < 2.0);
    }

    #[test]
    fn translation_only_keeps_rotation() {
        let truth = truth();
        let samples = samples(200, truth);
        let stale = Transform {
            position: [1.0, -2.0, 3.0],
            orientation: truth.orientation,
        };

        let result = solve_translation(&samples, stale).expect("translation result");
        assert_eq!(result.transform.orientation, truth.orientation);
        assert!(result.transform.position_distance(&truth) < 1e-4);
        assert!(result.deviation_m < 1e-4);
    }

    #[test]
    fn absorbs_mount_rotation() {
        let truth = truth();
        let axis = nalgebra::Unit::new_normalize(Vector3::new(1.0, 1.0, 1.0));
        let mount = UnitQuaternion::from_axis_angle(&axis, 120f64.to_radians());
        let mount = Transform {
            position: [0.0; 3],
            orientation: [
                mount.i as f32,
                mount.j as f32,
                mount.k as f32,
                mount.w as f32,
            ],
        };

        let samples: Vec<Sample> = (0..200)
            .map(|i| {
                let tracker = trajectory(i);
                Sample {
                    reference: truth.compose(&tracker).compose(&mount),
                    tracker,
                    time_ns: i as i64 * 10_000_000,
                }
            })
            .collect();

        let result = solve(&samples).expect("solver result");
        assert!(result.transform.position_distance(&truth) < 0.05);
        assert!(result.transform.angle_to(&truth) < 2.0);
        assert!(result.mount_offset_deg > 100.0, "{result:?}");
        assert!(result.deviation_deg < 5.0, "{result:?}");
    }

    #[test]
    fn rejects_degenerate_motion() {
        let tracker = trajectory(0);
        let samples: Vec<Sample> = (0..100)
            .map(|i| Sample {
                reference: truth().compose(&tracker),
                tracker,
                time_ns: i as i64 * 10_000_000,
            })
            .collect();

        assert!(matches!(solve(&samples), Err(SolverError::Degenerate)));
    }

    #[test]
    fn rejects_too_few_samples() {
        let samples = samples(5, truth());
        assert!(matches!(
            solve(&samples),
            Err(SolverError::NotEnoughSamples)
        ));
    }

    #[test]
    fn continuous_update_reduces_error() {
        let truth = truth();
        let current = truth.compose(&Transform {
            position: [0.2, -0.1, 0.15],
            orientation: [0.0, 0.1, 0.0, 0.995],
        });
        let tracker = trajectory(10);
        let reference = truth.compose(&tracker);

        let (updated, _, _) = continuous_update(current, reference, tracker, 0.2);
        assert!(
            updated.deviation(&truth).0 < current.deviation(&truth).0,
            "continuous update did not reduce the error"
        );
    }
}
