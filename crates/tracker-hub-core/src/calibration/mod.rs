pub mod solver;
pub mod transform;

use crate::calibration::solver::Sample;
use crate::calibration::transform::Transform;
use anyhow::Context;
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicI64, Ordering};
use std::time::{Duration, Instant};
use tokio::sync::RwLock;
use tracker_hub_protocol::{
    Calibrate, CalibrationStatus, Pose, REFERENCE_FLAG_HMD, REFERENCE_FLAG_LEFT,
    REFERENCE_FLAG_RIGHT, ReferenceFrame,
};

const REFERENCE_HISTORY_NS: i64 = 2_000_000_000;
const PAIRING_TOLERANCE_NS: i64 = 50_000_000;
const CONTINUOUS_ALPHA: f32 = 0.02;
const CONTINUOUS_SAVE_INTERVAL: Duration = Duration::from_secs(5);
const CONTINUOUS_REPORT_INTERVAL: Duration = Duration::from_secs(1);
const ANOMALY_TIMEOUT: Duration = Duration::from_secs(5);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum CalibrationMode {
    #[default]
    None,
    OneShot,
    Continuous,
    TranslationOnly,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum CalibrationState {
    #[default]
    Uncalibrated,
    Calibrating,
    Calibrated,
    Degraded,
    Failed,
}

impl CalibrationState {
    fn as_str(self) -> &'static str {
        match self {
            Self::Uncalibrated => "uncalibrated",
            Self::Calibrating => "calibrating",
            Self::Calibrated => "calibrated",
            Self::Degraded => "degraded",
            Self::Failed => "failed",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum ReferenceDevice {
    #[default]
    Hmd,
    LeftController,
    RightController,
}

impl ReferenceDevice {
    fn from_request(value: &str) -> Self {
        match value {
            "left_controller" | "left" => Self::LeftController,
            "right_controller" | "right" => Self::RightController,
            _ => Self::Hmd,
        }
    }
}

#[derive(Debug, Clone)]
struct ReferenceSample {
    time_ns: i64,
    frame: ReferenceFrame,
}

#[derive(Debug, Clone)]
struct GroupCalibration {
    mode: CalibrationMode,
    state: CalibrationState,
    transform: Transform,
    reference: ReferenceDevice,
    calibration_tracker: String,
    samples: Vec<Sample>,
    required_samples: usize,
    started_at: Option<Instant>,
    deviation_m: f32,
    deviation_deg: f32,
    message: String,
    dirty: bool,
    last_save: Instant,
    anomaly_started: Option<Instant>,
    last_progress_report: usize,
    last_continuous_report: Instant,
}

impl Default for GroupCalibration {
    fn default() -> Self {
        Self {
            mode: CalibrationMode::None,
            state: CalibrationState::Uncalibrated,
            transform: Transform::identity(),
            reference: ReferenceDevice::Hmd,
            calibration_tracker: String::new(),
            samples: Vec::new(),
            required_samples: 1500,
            started_at: None,
            deviation_m: 0.0,
            deviation_deg: 0.0,
            message: String::new(),
            dirty: false,
            last_save: Instant::now(),
            anomaly_started: None,
            last_progress_report: 0,
            last_continuous_report: Instant::now(),
        }
    }
}

#[derive(Debug, Serialize, Deserialize, Default)]
struct CalibrationFile {
    #[serde(default)]
    version: u32,
    #[serde(default)]
    groups: HashMap<String, PersistedGroup>,
}

#[derive(Debug, Serialize, Deserialize)]
struct PersistedGroup {
    #[serde(default)]
    mode: CalibrationMode,
    #[serde(default)]
    state: CalibrationState,
    #[serde(default)]
    reference: ReferenceDevice,
    #[serde(default)]
    calibration_tracker: String,
    #[serde(default)]
    space_fingerprint: Option<String>,
    transform: Transform,
    #[serde(default)]
    deviation_m: f32,
    #[serde(default)]
    deviation_deg: f32,
}

/// Owns calibration groups, reference history, and the one-shot/continuous
/// solvers.
pub struct CalibrationManager {
    path: PathBuf,
    groups: RwLock<HashMap<String, GroupCalibration>>,
    references: RwLock<VecDeque<ReferenceSample>>,
    last_hmd: RwLock<Option<(i64, Pose)>>,
    reference_log_second: AtomicI64,
}

impl CalibrationManager {
    pub fn new(path: PathBuf) -> Self {
        Self {
            path,
            groups: RwLock::new(HashMap::new()),
            references: RwLock::new(VecDeque::new()),
            last_hmd: RwLock::new(None),
            reference_log_second: AtomicI64::new(i64::MIN),
        }
    }

    pub async fn load(path: &Path) -> anyhow::Result<Self> {
        let groups = match tokio::fs::read_to_string(path).await {
            Ok(text) => {
                let file: CalibrationFile = serde_json::from_str(&text)
                    .with_context(|| format!("parsing calibrations {}", path.display()))?;

                file.groups
                    .into_iter()
                    .map(|(id, group)| {
                        let state = match group.state {
                            CalibrationState::Calibrating => CalibrationState::Uncalibrated,
                            CalibrationState::Failed
                                if group.transform != Transform::identity() =>
                            {
                                CalibrationState::Degraded
                            }
                            CalibrationState::Failed => CalibrationState::Uncalibrated,
                            state => state,
                        };

                        let group = GroupCalibration {
                            mode: group.mode,
                            state,
                            transform: group.transform,
                            reference: group.reference,
                            calibration_tracker: group.calibration_tracker,
                            deviation_m: group.deviation_m,
                            deviation_deg: group.deviation_deg,
                            message: if state == CalibrationState::Degraded {
                                "previous calibration loaded; last recalibration failed".to_string()
                            } else {
                                String::new()
                            },
                            dirty: false,
                            ..Default::default()
                        };

                        (id, group)
                    })
                    .collect()
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => HashMap::new(),
            Err(e) => {
                return Err(e).with_context(|| format!("reading calibrations {}", path.display()));
            }
        };

        Ok(Self {
            path: path.to_path_buf(),
            groups: RwLock::new(groups),
            references: RwLock::new(VecDeque::new()),
            last_hmd: RwLock::new(None),
            reference_log_second: AtomicI64::new(i64::MIN),
        })
    }

    pub async fn apply_pose(&self, group: &str, pose: &Pose) -> Pose {
        match self.groups.read().await.get(group) {
            Some(calibration) => calibration.transform.apply_pose(pose),
            None => *pose,
        }
    }

    pub async fn transform(&self, group: &str) -> Option<Transform> {
        self.groups
            .read()
            .await
            .get(group)
            .map(|calibration| calibration.transform)
    }

    pub async fn start(&self, request: Calibrate) -> CalibrationStatus {
        let mut groups = self.groups.write().await;
        let group = groups.entry(request.group.clone()).or_default();

        if request.reset {
            group.transform = Transform::identity();
            group.state = CalibrationState::Uncalibrated;
            group.mode = CalibrationMode::None;
            group.samples.clear();
            group.deviation_m = 0.0;
            group.deviation_deg = 0.0;
            group.message = "calibration reset".to_string();
            group.dirty = true;
        }

        group.reference = ReferenceDevice::from_request(&request.reference);
        group.calibration_tracker = request.tracker.clone();
        group.samples.clear();
        group.anomaly_started = None;
        group.last_progress_report = 0;
        group.started_at = Some(Instant::now());

        match request.mode.as_str() {
            "one_shot" => {
                group.mode = CalibrationMode::OneShot;
                group.state = CalibrationState::Calibrating;
                group.required_samples = request.samples.unwrap_or(1500).clamp(50, 5000) as usize;
                group.deviation_m = 0.0;
                group.deviation_deg = 0.0;
                group.message =
                    "Hold the calibration tracker and the reference device together and move slowly."
                        .to_string();
            }
            "continuous" => {
                if group.transform == Transform::identity()
                    && !matches!(
                        group.state,
                        CalibrationState::Calibrated | CalibrationState::Degraded
                    )
                {
                    group.state = CalibrationState::Failed;
                    group.message = "run a one-shot calibration first".to_string();
                    return status(&request.group, group);
                }

                group.mode = CalibrationMode::Continuous;
                group.state = CalibrationState::Calibrating;
                group.message =
                    "Continuous calibration active. Keep the tracker firmly attached.".to_string();
            }
            "translation_only" | "translation" | "position" => {
                if group.transform == Transform::identity() {
                    group.state = CalibrationState::Failed;
                    group.message =
                        "run a full one-shot calibration first; translation-only keeps its rotation"
                            .to_string();
                    return status(&request.group, group);
                }

                group.mode = CalibrationMode::TranslationOnly;
                group.state = CalibrationState::Calibrating;
                group.required_samples = request.samples.unwrap_or(1500).clamp(50, 5000) as usize;
                group.deviation_m = 0.0;
                group.deviation_deg = 0.0;
                group.message =
                    "Hold the calibration tracker and the reference device together; only the offset is updated."
                        .to_string();
            }
            other => {
                group.state = CalibrationState::Failed;
                group.message = format!("unknown calibration mode '{other}'");
            }
        }

        status(&request.group, group)
    }

    pub async fn cancel(&self, group_id: &str) -> CalibrationStatus {
        let status = {
            let mut groups = self.groups.write().await;
            let group = groups.entry(group_id.to_string()).or_default();

            group.mode = CalibrationMode::None;
            group.samples.clear();
            group.anomaly_started = None;
            group.message = "calibration cancelled".to_string();
            group.state = if group.transform == Transform::identity() {
                CalibrationState::Uncalibrated
            } else {
                CalibrationState::Calibrated
            };
            group.dirty = true;

            status(group_id, group)
        };

        self.save().await;
        status
    }

    /// Store a reference frame and return statuses for groups invalidated by
    /// a large reference discontinuity.
    pub async fn on_reference_frame(&self, frame: ReferenceFrame) -> Vec<CalibrationStatus> {
        let mut changed = Vec::new();

        {
            let mut last = self.last_hmd.write().await;
            if let Some((last_time, last_pose)) = *last {
                let delta = frame.time_ns.saturating_sub(last_time);
                if delta > 0 && delta < 200_000_000 && frame.flags & REFERENCE_FLAG_HMD != 0 {
                    let previous = Transform::from_pose(&last_pose);
                    let current = Transform::from_pose(&frame.hmd);
                    let (position_error, angle_error) = previous.deviation(&current);

                    if position_error > 5.0 || angle_error > 120.0 {
                        let mut groups = self.groups.write().await;
                        for (id, group) in groups.iter_mut() {
                            if matches!(
                                group.state,
                                CalibrationState::Calibrated | CalibrationState::Degraded
                            ) {
                                group.state = CalibrationState::Degraded;
                                group.message =
                                    "reference discontinuity detected; recalibrate".to_string();
                                group.dirty = true;
                                changed.push(status(id, group));
                            }
                        }
                    }
                }
            }

            if frame.flags & REFERENCE_FLAG_HMD != 0 {
                *last = Some((frame.time_ns, frame.hmd));
            } else {
                *last = None;
            }
        }

        let cutoff = frame.time_ns - REFERENCE_HISTORY_NS;

        let second = frame.time_ns / 1_000_000_000;
        if self.reference_log_second.swap(second, Ordering::Relaxed) != second {
            tracing::debug!(
                flags = frame.flags,
                hmd_flags = frame.hmd.relation_flags,
                hmd_position = ?frame.hmd.position,
                hmd_orientation = ?frame.hmd.orientation,
                left_flags = frame.left.relation_flags,
                left_position = ?frame.left.position,
                left_orientation = ?frame.left.orientation,
                right_flags = frame.right.relation_flags,
                right_position = ?frame.right.position,
                "reference frame"
            );
        }

        let mut references = self.references.write().await;
        references.push_back(ReferenceSample {
            time_ns: frame.time_ns,
            frame,
        });
        while references
            .front()
            .is_some_and(|sample| sample.time_ns < cutoff)
        {
            references.pop_front();
        }

        changed
    }

    /// Observe a native tracker pose. Returns a calibration status update when
    /// progress or the final result is worth reporting.
    pub async fn on_tracker_pose(
        &self,
        group_id: &str,
        tracker_id: &str,
        pose: &Pose,
        time_ns: i64,
    ) -> Option<CalibrationStatus> {
        if !pose.is_valid() || !pose.has_position() || !pose.has_orientation() {
            return None;
        }

        let (mode, state, reference, calibration_tracker) = {
            let groups = self.groups.read().await;
            let group = groups.get(group_id)?;
            (
                group.mode,
                group.state,
                group.reference,
                group.calibration_tracker.clone(),
            )
        };

        if tracker_id != calibration_tracker
            || !matches!(
                state,
                CalibrationState::Calibrating
                    | CalibrationState::Calibrated
                    | CalibrationState::Degraded
            )
        {
            return None;
        }

        let (reference_pose, pair_delta_ns) = {
            let references = self.references.read().await;
            let sample = references
                .iter()
                .min_by_key(|sample| (sample.time_ns - time_ns).abs())?;

            let pair_delta_ns = sample.time_ns - time_ns;
            if pair_delta_ns.abs() > PAIRING_TOLERANCE_NS {
                return None;
            }

            (select_pose(&sample.frame, reference)?, pair_delta_ns)
        };

        let tracker_pose = Transform::from_pose(pose);

        match mode {
            CalibrationMode::OneShot | CalibrationMode::TranslationOnly => {
                let (samples, required, should_solve, report, translation_only, rotation) = {
                    let mut groups = self.groups.write().await;
                    let group = groups.get_mut(group_id)?;

                    if !matches!(
                        group.mode,
                        CalibrationMode::OneShot | CalibrationMode::TranslationOnly
                    ) || group.state != CalibrationState::Calibrating
                    {
                        return None;
                    }

                    group.samples.push(Sample {
                        reference: reference_pose,
                        tracker: tracker_pose,
                        time_ns,
                    });

                    if group.samples.len().is_multiple_of(50) {
                        tracing::debug!(
                            group = group_id,
                            samples = group.samples.len(),
                            pair_delta_ms = pair_delta_ns as f64 / 1e6,
                            reference_position = ?reference_pose.position,
                            reference_orientation = ?reference_pose.orientation,
                            tracker_position = ?tracker_pose.position,
                            tracker_orientation = ?tracker_pose.orientation,
                            "calibration sample"
                        );
                    }

                    let should_solve = group.samples.len() >= group.required_samples;
                    let report = group
                        .samples
                        .len()
                        .saturating_sub(group.last_progress_report)
                        >= 25;
                    if report {
                        group.last_progress_report = group.samples.len();
                    }

                    (
                        group.samples.clone(),
                        group.required_samples,
                        should_solve,
                        report,
                        group.mode == CalibrationMode::TranslationOnly,
                        group.transform,
                    )
                };

                if should_solve {
                    let samples_for_solve = samples.clone();
                    let samples_for_fallback = samples.clone();
                    let result = if translation_only {
                        tokio::task::spawn_blocking(move || {
                            solver::solve_translation(&samples_for_solve, rotation)
                        })
                        .await
                        .unwrap_or(Err(solver::SolverError::InvalidTranslation))
                    } else {
                        tokio::task::spawn_blocking(move || solver::solve(&samples_for_solve))
                            .await
                            .unwrap_or(Err(solver::SolverError::InvalidTranslation))
                    };

                    // A controller reference often has good positions but
                    // noisy orientation while the tracker is held against it.
                    // Keep the rotation from the previous calibration and
                    // update only the offset when that is the failure mode.
                    let (result, used_fallback) = match result {
                        Err(solver::SolverError::LargeDeviation {
                            deviation_m,
                            deviation_deg,
                        }) if !translation_only
                            && deviation_m <= 0.25
                            && deviation_deg > 60.0
                            && rotation.angle_to(&Transform::identity()) > 1.0 =>
                        {
                            match solver::solve_translation(&samples_for_fallback, rotation) {
                                Ok(fallback) => (Ok(fallback), true),
                                Err(_) => (
                                    Err(solver::SolverError::LargeDeviation {
                                        deviation_m,
                                        deviation_deg,
                                    }),
                                    false,
                                ),
                            }
                        }
                        other => (other, false),
                    };

                    {
                        let mut groups = self.groups.write().await;
                        let group = groups.get_mut(group_id)?;
                        group.required_samples = required;

                        match result {
                            Ok(result) => {
                                group.transform = result.transform;
                                group.state = CalibrationState::Calibrated;
                                group.deviation_m = result.deviation_m;
                                group.deviation_deg = result.deviation_deg;
                                group.message = if translation_only {
                                    format!(
                                        "Offset updated: {:.2} cm (rotation kept from the previous calibration)",
                                        result.deviation_m * 100.0
                                    )
                                } else if used_fallback {
                                    format!(
                                        "Calibration complete: offset {:.2} cm; orientation was unreliable, kept the previous rotation",
                                        result.deviation_m * 100.0
                                    )
                                } else {
                                    let mount = if result.mount_offset_deg > 5.0 {
                                        format!(
                                            ", mount offset {:.0} deg ignored",
                                            result.mount_offset_deg
                                        )
                                    } else {
                                        String::new()
                                    };
                                    format!(
                                        "Calibration complete: {:.2} cm, {:.1} deg{}",
                                        result.deviation_m * 100.0,
                                        result.deviation_deg,
                                        mount
                                    )
                                };
                                group.dirty = true;
                                group.last_save = Instant::now();
                            }
                            Err(e) => {
                                if group.transform == Transform::identity() {
                                    group.state = CalibrationState::Failed;
                                    group.message = format!("Calibration failed: {e}");
                                    group.deviation_m = 0.0;
                                    group.deviation_deg = 0.0;
                                } else {
                                    // The previous calibration is still applied;
                                    // mark it degraded until a retry succeeds.
                                    group.state = CalibrationState::Degraded;
                                    group.message = format!(
                                        "Recalibration failed: {e}; keeping the previous calibration"
                                    );
                                }
                            }
                        }
                    }

                    self.save().await;

                    let groups = self.groups.read().await;
                    return groups.get(group_id).map(|group| status(group_id, group));
                }

                if report {
                    let groups = self.groups.read().await;
                    return groups.get(group_id).map(|group| status(group_id, group));
                }

                None
            }
            CalibrationMode::Continuous => {
                let (should_report, should_save) = {
                    let mut groups = self.groups.write().await;
                    let group = groups.get_mut(group_id)?;
                    let should_report =
                        group.last_continuous_report.elapsed() >= CONTINUOUS_REPORT_INTERVAL;
                    let mut should_save = false;

                    let (updated, deviation_m, deviation_deg) = solver::continuous_update(
                        group.transform,
                        reference_pose,
                        tracker_pose,
                        CONTINUOUS_ALPHA,
                    );

                    if deviation_m > 2.0 || deviation_deg > 90.0 {
                        match group.anomaly_started {
                            Some(started) if started.elapsed() > ANOMALY_TIMEOUT => {
                                group.state = CalibrationState::Degraded;
                                group.message =
                                    "tracking anomaly detected; recalibrate".to_string();
                                group.anomaly_started = None;
                            }
                            Some(_) => {}
                            None => group.anomaly_started = Some(Instant::now()),
                        }
                    } else {
                        group.anomaly_started = None;
                        group.transform = updated;
                        group.state = CalibrationState::Calibrated;
                        group.deviation_m = deviation_m;
                        group.deviation_deg = deviation_deg;
                        group.message = "continuous calibration active".to_string();
                        group.dirty = true;

                        if group.last_save.elapsed() >= CONTINUOUS_SAVE_INTERVAL {
                            group.last_save = Instant::now();
                            should_save = true;
                        }
                    }

                    if should_report {
                        group.last_continuous_report = Instant::now();
                    }

                    (should_report, should_save)
                };

                if should_save || should_report {
                    self.save().await;
                }

                if should_report {
                    let groups = self.groups.read().await;
                    return groups.get(group_id).map(|group| status(group_id, group));
                }

                None
            }
            CalibrationMode::None => None,
        }
    }

    pub async fn statuses(&self) -> Vec<CalibrationStatus> {
        self.groups
            .read()
            .await
            .iter()
            .map(|(id, group)| status(id, group))
            .collect()
    }

    pub async fn status(&self, group_id: &str) -> Option<CalibrationStatus> {
        self.groups
            .read()
            .await
            .get(group_id)
            .map(|group| status(group_id, group))
    }

    async fn save(&self) {
        let groups: HashMap<String, PersistedGroup> = {
            let groups = self.groups.read().await;
            groups
                .iter()
                .filter(|(_, group)| {
                    group.dirty
                        || group.transform != Transform::identity()
                        || matches!(
                            group.state,
                            CalibrationState::Calibrated | CalibrationState::Degraded
                        )
                })
                .map(|(id, group)| {
                    (
                        id.clone(),
                        PersistedGroup {
                            mode: group.mode,
                            state: group.state,
                            reference: group.reference,
                            calibration_tracker: group.calibration_tracker.clone(),
                            space_fingerprint: None,
                            transform: group.transform,
                            deviation_m: group.deviation_m,
                            deviation_deg: group.deviation_deg,
                        },
                    )
                })
                .collect()
        };

        let file = CalibrationFile { version: 1, groups };

        let json = match serde_json::to_vec_pretty(&file) {
            Ok(json) => json,
            Err(e) => {
                tracing::warn!("could not serialise calibrations: {e}");
                return;
            }
        };

        if let Some(parent) = self.path.parent()
            && let Err(e) = tokio::fs::create_dir_all(parent).await
        {
            tracing::warn!(
                "could not create calibration directory {}: {e}",
                parent.display()
            );
            return;
        }

        let tmp = self.path.with_extension("json.tmp");
        if let Err(e) = tokio::fs::write(&tmp, json).await {
            tracing::warn!("could not write {}: {e}", tmp.display());
            return;
        }
        if let Err(e) = tokio::fs::rename(&tmp, &self.path).await {
            tracing::warn!("could not replace {}: {e}", self.path.display());
        }
    }
}

fn select_pose(frame: &ReferenceFrame, reference: ReferenceDevice) -> Option<Transform> {
    let (pose, flag) = match reference {
        ReferenceDevice::Hmd => (&frame.hmd, REFERENCE_FLAG_HMD),
        ReferenceDevice::LeftController => (&frame.left, REFERENCE_FLAG_LEFT),
        ReferenceDevice::RightController => (&frame.right, REFERENCE_FLAG_RIGHT),
    };

    if frame.flags & flag == 0
        || !pose.is_valid()
        || !pose.has_position()
        || !pose.has_orientation()
    {
        return None;
    }

    Some(Transform::from_pose(pose))
}

fn status(group_id: &str, group: &GroupCalibration) -> CalibrationStatus {
    let progress = if matches!(
        group.state,
        CalibrationState::Calibrated | CalibrationState::Degraded
    ) {
        1.0
    } else if group.required_samples > 0 {
        (group.samples.len() as f32 / group.required_samples as f32).min(1.0)
    } else {
        0.0
    };

    CalibrationStatus {
        group: group_id.to_string(),
        state: group.state.as_str().to_string(),
        progress,
        samples: group.samples.len() as u32,
        required: group.required_samples as u32,
        deviation_m: group.deviation_m,
        deviation_deg: group.deviation_deg,
        message: group.message.clone(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use glam::{EulerRot, Quat};
    use std::time::Duration;
    use tracker_hub_protocol::{
        ORIENTATION_TRACKED, ORIENTATION_VALID, POSITION_TRACKED, POSITION_VALID,
    };

    fn truth() -> Transform {
        let rotation = Quat::from_euler(EulerRot::XYZ, 0.3, -0.2, 0.25);
        Transform {
            position: [0.4, 1.1, -0.3],
            orientation: [rotation.x, rotation.y, rotation.z, rotation.w],
        }
    }

    fn tracker_pose(i: usize) -> Transform {
        let t = i as f32 * 0.05;
        let rotation = Quat::from_euler(EulerRot::XYZ, t * 0.8, t * 0.3, t * 0.2);
        Transform {
            position: [(t * 0.5).sin() * 0.4, 1.0 + t * 0.02, (t * 0.5).cos() * 0.4],
            orientation: [rotation.x, rotation.y, rotation.z, rotation.w],
        }
    }

    fn pose(transform: Transform) -> Pose {
        transform
            .to_pose(ORIENTATION_VALID | POSITION_VALID | ORIENTATION_TRACKED | POSITION_TRACKED)
    }

    async fn feed(
        manager: &CalibrationManager,
        count: usize,
        truth: Transform,
        time_offset: i64,
        reference_device: ReferenceDevice,
    ) {
        for i in 0..count {
            let tracker = tracker_pose(i);
            let reference = truth.compose(&tracker);
            let time_ns = time_offset + i as i64 * 10_000_000;

            let mut frame = ReferenceFrame {
                time_ns,
                ..Default::default()
            };
            match reference_device {
                ReferenceDevice::Hmd => {
                    frame.flags |= REFERENCE_FLAG_HMD;
                    frame.hmd = pose(reference);
                }
                ReferenceDevice::LeftController => {
                    frame.flags |= REFERENCE_FLAG_LEFT;
                    frame.left = pose(reference);
                }
                ReferenceDevice::RightController => {
                    frame.flags |= REFERENCE_FLAG_RIGHT;
                    frame.right = pose(reference);
                }
            }
            manager.on_reference_frame(frame).await;

            manager
                .on_tracker_pose("test:default", "test:default/T", &pose(tracker), time_ns)
                .await;
        }
    }

    #[tokio::test]
    async fn one_shot_calibration() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("calibrations.json");
        let manager = CalibrationManager::load(&path).await.unwrap();

        let start = manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "one_shot".to_string(),
                samples: Some(200),
                reset: true,
            })
            .await;
        assert_eq!(start.state, "calibrating");

        feed(&manager, 200, truth(), 0, ReferenceDevice::Hmd).await;

        let status = manager.status("test:default").await.unwrap();
        assert_eq!(status.state, "calibrated", "{status:?}");
        assert!(status.deviation_m < 0.05, "{status:?}");

        let applied = manager
            .apply_pose("test:default", &pose(tracker_pose(10)))
            .await;
        let expected = truth().compose(&tracker_pose(10));
        assert!(Transform::from_pose(&applied).deviation(&expected).0 < 0.05);

        // Persisted transform survives a reload.
        let reloaded = CalibrationManager::load(&path).await.unwrap();
        let status = reloaded.status("test:default").await.unwrap();
        assert_eq!(status.state, "calibrated");

        // Keep the temporary directory alive.
        tokio::time::sleep(Duration::from_millis(1)).await;
    }

    #[tokio::test]
    async fn one_shot_with_left_controller() {
        let dir = tempfile::tempdir().unwrap();
        let manager = CalibrationManager::load(&dir.path().join("calibrations.json"))
            .await
            .unwrap();

        let start = manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "left_controller".to_string(),
                mode: "one_shot".to_string(),
                samples: Some(200),
                reset: true,
            })
            .await;
        assert_eq!(start.state, "calibrating");

        feed(&manager, 200, truth(), 0, ReferenceDevice::LeftController).await;

        let status = manager.status("test:default").await.unwrap();
        assert_eq!(status.state, "calibrated", "{status:?}");
        assert!(status.deviation_m < 0.05, "{status:?}");

        let applied = manager
            .apply_pose("test:default", &pose(tracker_pose(10)))
            .await;
        let expected = truth().compose(&tracker_pose(10));
        assert!(Transform::from_pose(&applied).deviation(&expected).0 < 0.05);
    }

    #[tokio::test]
    async fn translation_only_keeps_rotation() {
        let dir = tempfile::tempdir().unwrap();
        let manager = CalibrationManager::load(&dir.path().join("calibrations.json"))
            .await
            .unwrap();

        // Establish a full calibration first.
        manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "one_shot".to_string(),
                samples: Some(200),
                reset: true,
            })
            .await;
        feed(&manager, 200, truth(), 0, ReferenceDevice::Hmd).await;

        // Move the reference point and refine only the offset.
        let moved = Transform {
            position: [0.6, 1.0, -0.2],
            orientation: truth().orientation,
        };
        let start = manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "translation_only".to_string(),
                samples: Some(200),
                reset: false,
            })
            .await;
        assert_eq!(start.state, "calibrating");

        feed(&manager, 200, moved, 3_000_000_000, ReferenceDevice::Hmd).await;

        let status = manager.status("test:default").await.unwrap();
        assert_eq!(status.state, "calibrated", "{status:?}");
        assert!(status.message.contains("rotation kept"), "{status:?}");

        let transform = manager.transform("test:default").await.unwrap();
        assert!(transform.position_distance(&moved) < 0.01);
        assert!(transform.angle_to(&moved) < 0.5);
    }

    #[tokio::test]
    async fn default_sample_count_is_1500() {
        let dir = tempfile::tempdir().unwrap();
        let manager = CalibrationManager::load(&dir.path().join("calibrations.json"))
            .await
            .unwrap();

        let status = manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "one_shot".to_string(),
                samples: None,
                reset: true,
            })
            .await;

        assert_eq!(status.state, "calibrating");
        assert_eq!(status.required, 1500);
    }

    #[tokio::test]
    async fn cancel_persists_stopped_mode() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("calibrations.json");
        let manager = CalibrationManager::load(&path).await.unwrap();

        manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "one_shot".to_string(),
                samples: Some(200),
                reset: true,
            })
            .await;
        feed(&manager, 200, truth(), 0, ReferenceDevice::Hmd).await;

        manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "continuous".to_string(),
                samples: None,
                reset: false,
            })
            .await;

        let status = manager.cancel("test:default").await;
        assert_eq!(status.state, "calibrated", "{status:?}");
        assert!(status.message.contains("cancelled"), "{status:?}");

        let text = std::fs::read_to_string(&path).unwrap();
        let file: serde_json::Value = serde_json::from_str(&text).unwrap();
        assert_eq!(file["groups"]["test:default"]["mode"], "none");
        assert_eq!(file["groups"]["test:default"]["state"], "calibrated");
    }

    #[tokio::test]
    async fn continuous_converges_to_reference() {
        let dir = tempfile::tempdir().unwrap();
        let manager = CalibrationManager::load(&dir.path().join("calibrations.json"))
            .await
            .unwrap();

        // Calibrate to a deliberately wrong transform first.
        let error = Transform {
            position: [0.2, -0.1, 0.15],
            orientation: [0.0, 0.1, 0.0, 0.995],
        };
        let wrong = truth().compose(&error);
        manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "one_shot".to_string(),
                samples: Some(200),
                reset: true,
            })
            .await;
        feed(&manager, 200, wrong, 0, ReferenceDevice::Hmd).await;

        let initial = manager.transform("test:default").await.unwrap();
        let initial_error = initial.deviation(&truth()).0;

        // Continuous calibration against the true reference should converge.
        let status = manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "continuous".to_string(),
                samples: None,
                reset: false,
            })
            .await;
        assert_eq!(status.state, "calibrating", "{status:?}");

        feed(&manager, 500, truth(), 10_000_000_000, ReferenceDevice::Hmd).await;

        let updated = manager.transform("test:default").await.unwrap();
        assert!(
            updated.deviation(&truth()).0 < initial_error * 0.25,
            "continuous calibration did not converge: {} -> {}",
            initial_error,
            updated.deviation(&truth()).0
        );
    }

    #[tokio::test]
    async fn continuous_requires_one_shot() {
        let dir = tempfile::tempdir().unwrap();
        let manager = CalibrationManager::load(&dir.path().join("calibrations.json"))
            .await
            .unwrap();

        let status = manager
            .start(Calibrate {
                group: "test:default".to_string(),
                tracker: "test:default/T".to_string(),
                reference: "hmd".to_string(),
                mode: "continuous".to_string(),
                samples: None,
                reset: false,
            })
            .await;

        assert_eq!(status.state, "failed");
    }
}
