use crate::send_cbor;
use anyhow::Context;
use crossterm::cursor;
use crossterm::event::{self, Event, KeyCode, KeyEventKind};
use crossterm::style::Stylize;
use crossterm::terminal::{self, ClearType};
use crossterm::{execute, queue};
use std::collections::{BTreeMap, HashMap};
use std::io::{IsTerminal, Write, stdout};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};
use tokio::net::unix::{OwnedReadHalf, OwnedWriteHalf};
use tokio::sync::mpsc::{self, Receiver};
use tracker_hub_protocol::{
    Calibrate, CalibrationStatus, CancelCalibration, ErrorPayload, MessageType, Pose,
    REFERENCE_FLAG_HMD, REFERENCE_FLAG_LEFT, REFERENCE_FLAG_RIGHT, ReferenceFrame, SetEnabled,
    TrackerInfo, TrackerList, TrackerPose, TrackerRemoved, TrackerStateUpdate, Welcome,
    decode_cbor, read_frame,
};

#[derive(Debug, Clone, Copy)]
enum UiKey {
    Quit,
    Up,
    Down,
    Hmd,
    Left,
    Right,
    Translate,
    SamplesUp,
    SamplesDown,
    ToggleContinuous,
    Toggle,
    Cancel,
}

pub async fn run(
    welcome: Welcome,
    trackers: TrackerList,
    mut reader: OwnedReadHalf,
    mut writer: OwnedWriteHalf,
) -> anyhow::Result<()> {
    if !stdout().is_terminal() {
        anyhow::bail!(
            "the dashboard requires an interactive terminal; use 'tracker-hubctl status' in scripts"
        );
    }

    let _terminal = TerminalGuard::enter()?;
    let stop = Arc::new(AtomicBool::new(false));
    let mut keys = spawn_input(stop.clone());
    let mut state = State::new(welcome, trackers);
    let mut sequence = 0u64;
    let mut tick = tokio::time::interval(Duration::from_millis(100));
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);

    let result: anyhow::Result<()> = async {
        loop {
            tokio::select! {
                Some(key) = keys.recv() => {
                    if state.handle_key(key, &mut writer, &mut sequence).await? {
                        return Ok(());
                    }
                }
                _ = tick.tick() => {
                    state.draw()?;
                }
                frame = read_frame(&mut reader) => {
                    match frame {
                        Ok(frame) => state.handle_frame(frame),
                        Err(tracker_hub_protocol::Error::Disconnected) => {
                            state.status = "disconnected from Tracker Hub".to_string();
                            state.draw()?;
                            return Ok(());
                        }
                        Err(e) => return Err(e.into()),
                    }
                }
            }
        }
    }
    .await;

    stop.store(true, Ordering::Relaxed);
    result
}

struct State {
    welcome: Welcome,
    trackers: Vec<TrackerInfo>,
    poses: HashMap<u16, (TrackerPose, Instant)>,
    calibrations: BTreeMap<String, CalibrationStatus>,
    reference: Option<ReferenceFrame>,
    last_reference: String,
    samples: u32,
    continuous: bool,
    selected: usize,
    status: String,
}

impl State {
    fn new(welcome: Welcome, trackers: TrackerList) -> Self {
        Self {
            welcome,
            trackers: trackers.trackers,
            poses: HashMap::new(),
            calibrations: BTreeMap::new(),
            reference: None,
            last_reference: "hmd".to_string(),
            samples: crate::settings::load_samples(),
            continuous: false,
            selected: 0,
            status: "ready".to_string(),
        }
    }

    async fn handle_key(
        &mut self,
        key: UiKey,
        writer: &mut OwnedWriteHalf,
        sequence: &mut u64,
    ) -> anyhow::Result<bool> {
        match key {
            UiKey::Quit => return Ok(true),
            UiKey::Up => {
                self.selected = self.selected.saturating_sub(1);
            }
            UiKey::Down => {
                if self.selected + 1 < self.trackers.len() {
                    self.selected += 1;
                }
            }
            UiKey::Hmd => {
                self.start_calibration("hmd", "one_shot", writer, sequence)
                    .await?
            }
            UiKey::Left => {
                self.start_calibration("left_controller", "one_shot", writer, sequence)
                    .await?
            }
            UiKey::Right => {
                self.start_calibration("right_controller", "one_shot", writer, sequence)
                    .await?
            }
            UiKey::Translate => {
                let reference = self.last_reference.clone();
                self.start_calibration(&reference, "translation_only", writer, sequence)
                    .await?
            }
            UiKey::SamplesUp => {
                self.samples = (self.samples + 100).min(5000);
                crate::settings::save_samples(self.samples);
            }
            UiKey::SamplesDown => {
                self.samples = self.samples.saturating_sub(100).max(50);
                crate::settings::save_samples(self.samples);
            }
            UiKey::ToggleContinuous => {
                self.continuous = !self.continuous;
                self.status = format!(
                    "continuous mode {}; h/l/r will start {}",
                    if self.continuous { "on" } else { "off" },
                    if self.continuous {
                        "continuous calibration"
                    } else {
                        "one-shot calibration"
                    }
                );
            }
            UiKey::Toggle => self.toggle_enabled(writer, sequence).await?,
            UiKey::Cancel => self.cancel_calibration(writer, sequence).await?,
        }
        Ok(false)
    }

    fn selected_tracker(&self) -> Option<&TrackerInfo> {
        self.trackers.get(self.selected)
    }

    async fn start_calibration(
        &mut self,
        reference: &str,
        mode: &str,
        writer: &mut OwnedWriteHalf,
        sequence: &mut u64,
    ) -> anyhow::Result<()> {
        let Some((id, group)) = self.selected_tracker().map(|tracker| {
            let group = if tracker.group.is_empty() {
                tracker.source.clone()
            } else {
                tracker.group.clone()
            };
            (tracker.id.clone(), group)
        }) else {
            self.status = "no tracker selected".to_string();
            return Ok(());
        };

        let mode = if mode == "one_shot" && self.continuous {
            "continuous"
        } else {
            mode
        };
        let samples = if mode == "continuous" {
            None
        } else {
            Some(self.samples)
        };

        let request = Calibrate {
            group,
            tracker: id.clone(),
            reference: reference.to_string(),
            mode: mode.to_string(),
            samples,
            reset: false,
        };
        send_cbor(writer, MessageType::CALIBRATE, sequence, &request).await?;
        self.last_reference = reference.to_string();

        if mode == "continuous" {
            self.status = format!(
                "continuous calibration of {id} with {reference}: keep it attached and move; press c to stop"
            );
        } else if mode == "translation_only" {
            self.status = format!(
                "refining the offset of {id} with {reference} ({} samples); the rotation from the previous calibration is kept",
                self.samples
            );
        } else {
            self.status = format!(
                "calibrating {id} against {reference} ({} samples): hold the tracker and the reference together",
                self.samples
            );
        }
        Ok(())
    }

    async fn toggle_enabled(
        &mut self,
        writer: &mut OwnedWriteHalf,
        sequence: &mut u64,
    ) -> anyhow::Result<()> {
        let Some((id, enabled)) = self
            .selected_tracker()
            .map(|tracker| (tracker.id.clone(), tracker.enabled))
        else {
            self.status = "no tracker selected".to_string();
            return Ok(());
        };

        let request = SetEnabled {
            id: id.clone(),
            enabled: !enabled,
        };
        send_cbor(writer, MessageType::SET_ENABLED, sequence, &request).await?;
        self.status = format!("{} {id}", if enabled { "disabling" } else { "enabling" });
        Ok(())
    }

    async fn cancel_calibration(
        &mut self,
        writer: &mut OwnedWriteHalf,
        sequence: &mut u64,
    ) -> anyhow::Result<()> {
        let Some(group) = self.selected_tracker().map(|tracker| {
            if tracker.group.is_empty() {
                tracker.source.clone()
            } else {
                tracker.group.clone()
            }
        }) else {
            self.status = "no tracker selected".to_string();
            return Ok(());
        };

        let request = CancelCalibration {
            group: group.clone(),
        };
        send_cbor(writer, MessageType::CANCEL_CALIBRATION, sequence, &request).await?;
        self.status = format!("cancelling calibration for {group}");
        Ok(())
    }

    fn handle_frame(&mut self, frame: tracker_hub_protocol::Frame) {
        match frame.message_type {
            MessageType::TRACKER_LIST => {
                if let Ok(list) = decode_cbor::<TrackerList>(&frame.payload) {
                    self.replace_trackers(list);
                }
            }
            MessageType::TRACKER_STATE => {
                if let Ok(update) = decode_cbor::<TrackerStateUpdate>(&frame.payload) {
                    self.apply_state(update);
                }
            }
            MessageType::TRACKER_REMOVED => {
                if let Ok(removed) = decode_cbor::<TrackerRemoved>(&frame.payload) {
                    self.trackers
                        .retain(|tracker| tracker.index != removed.index);
                    self.poses.remove(&removed.index);
                    if self.selected >= self.trackers.len() {
                        self.selected = self.trackers.len().saturating_sub(1);
                    }
                }
            }
            MessageType::TRACKER_POSE => {
                if let Ok(pose) = TrackerPose::decode(&frame.payload) {
                    self.poses
                        .insert(pose.tracker_index, (pose, Instant::now()));
                }
            }
            MessageType::REFERENCE_FRAME => {
                if let Ok(reference) = ReferenceFrame::decode(&frame.payload) {
                    self.reference = Some(reference);
                }
            }
            MessageType::CALIBRATION_STATUS => {
                if let Ok(status) = decode_cbor::<CalibrationStatus>(&frame.payload) {
                    self.calibrations.insert(status.group.clone(), status);
                }
            }
            MessageType::ERROR => {
                if let Ok(error) = decode_cbor::<ErrorPayload>(&frame.payload) {
                    self.status = format!("error {}: {}", error.code, error.message);
                }
            }
            _ => {}
        }
    }

    fn replace_trackers(&mut self, list: TrackerList) {
        let selected_id = self.selected_tracker().map(|tracker| tracker.id.clone());
        self.trackers = list.trackers;
        if let Some(id) = selected_id
            && let Some(position) = self.trackers.iter().position(|tracker| tracker.id == id)
        {
            self.selected = position;
        }
        if self.trackers.is_empty() {
            self.selected = 0;
        } else {
            self.selected = self.selected.min(self.trackers.len() - 1);
        }
    }

    fn apply_state(&mut self, update: TrackerStateUpdate) {
        let Some(tracker) = self
            .trackers
            .iter_mut()
            .find(|tracker| tracker.index == update.index)
        else {
            return;
        };

        if let Some(id) = update.id {
            tracker.id = id;
        }
        if let Some(connected) = update.connected {
            tracker.connected = connected;
        }
        if let Some(enabled) = update.enabled {
            tracker.enabled = enabled;
        }
        if let Some(battery) = update.battery {
            tracker.battery = Some(battery);
        }
        if let Some(role) = update.role {
            tracker.role = role;
        }
    }

    fn draw(&self) -> anyhow::Result<()> {
        let mut out = stdout();
        queue!(out, terminal::Clear(ClearType::All), cursor::MoveTo(0, 0))?;

        let title = format!(
            "Tracker Hub {}  session {}  trackers {}",
            self.welcome.server_version,
            self.welcome.session_id,
            self.trackers.len()
        );
        writeln!(out, "{}", title.bold().cyan())?;
        writeln!(out, "{}", "-".repeat(100))?;
        writeln!(
            out,
            " {:>4}  {:<34}  {:<12}  {:<3}  {:<12}  {:>4}",
            "IDX", "ID", "STATE", "ON", "ROLE", "BAT"
        )?;

        for (position, tracker) in self.trackers.iter().enumerate() {
            let marker = if position == self.selected { ">" } else { " " };
            let state = if tracker.connected {
                "connected"
            } else {
                "disconnected"
            };
            let enabled = if tracker.enabled { "yes" } else { "no" };
            let battery = tracker
                .battery
                .map(|battery| format!("{battery}%"))
                .unwrap_or_else(|| "-".to_string());
            let line = format!(
                "{marker} {:>4}  {:<34}  {:<12}  {:<3}  {:<12}  {:>4}",
                tracker.index, tracker.id, state, enabled, tracker.role, battery
            );
            if position == self.selected {
                writeln!(out, "{}", line.bold())?;
            } else {
                writeln!(out, "{line}")?;
            }
        }

        if self.trackers.is_empty() {
            writeln!(out, "  no trackers")?;
        }

        writeln!(out, "{}", "-".repeat(100))?;
        if let Some(tracker) = self.selected_tracker() {
            writeln!(
                out,
                "selected: {}  ({}, {})",
                tracker.id, tracker.name, tracker.source
            )?;
            if let Some((pose, received)) = self.poses.get(&tracker.index) {
                let [x, y, z] = pose.pose.position;
                writeln!(
                    out,
                    "pose: x={x:>7.3}  y={y:>7.3}  z={z:>7.3}   ({:.1} s ago)",
                    received.elapsed().as_secs_f32()
                )?;
            } else {
                writeln!(out, "pose: no data (is the WiVRn session running?)")?;
            }
        } else {
            writeln!(out, "selected: -")?;
        }

        if let Some(reference) = &self.reference {
            writeln!(out)?;
            writeln!(out, "{}", "Reference".bold())?;
            write_reference_pose(
                &mut out,
                "hmd",
                &reference.hmd,
                reference.flags & REFERENCE_FLAG_HMD != 0,
            )?;
            write_reference_pose(
                &mut out,
                "left",
                &reference.left,
                reference.flags & REFERENCE_FLAG_LEFT != 0,
            )?;
            write_reference_pose(
                &mut out,
                "right",
                &reference.right,
                reference.flags & REFERENCE_FLAG_RIGHT != 0,
            )?;

            if reference.flags & REFERENCE_FLAG_LEFT != 0
                && let Some(tracker) = self.selected_tracker()
                && let Some((pose, _)) = self.poses.get(&tracker.index)
            {
                let distance = position_distance(pose.pose.position, reference.left.position);
                let angle = quaternion_angle(pose.pose.orientation, reference.left.orientation);
                writeln!(
                    out,
                    "  selected vs left: {distance:.3} m / {angle:.1} deg (should stay steady while held together)"
                )?;
            }
        }

        writeln!(out)?;
        writeln!(out, "{}", "Calibration".bold())?;
        if self.calibrations.is_empty() {
            writeln!(out, "  no calibration groups")?;
        }
        for status in self.calibrations.values() {
            let progress = status.progress.clamp(0.0, 1.0);
            let filled = (progress * 20.0).round() as usize;
            let bar = format!(
                "[{}{}]",
                "#".repeat(filled),
                "-".repeat(20usize.saturating_sub(filled))
            );
            let line = format!(
                "  {}: {} {} {:>3.0}% ({}/{}) {:.2} cm / {:.1} deg - {}",
                status.group,
                status.state,
                bar,
                progress * 100.0,
                status.samples,
                status.required,
                status.deviation_m * 100.0,
                status.deviation_deg,
                status.message
            );
            if status.state == "failed" {
                writeln!(out, "{}", line.red())?;
            } else if status.state == "degraded" {
                writeln!(out, "{}", line.yellow())?;
            } else if status.state == "calibrated" {
                writeln!(out, "{}", line.green())?;
            } else {
                writeln!(out, "{line}")?;
            }
        }

        writeln!(out)?;
        writeln!(out, "{}", "-".repeat(100))?;
        writeln!(
            out,
            "[h] HMD   [l] left controller   [r] right controller   [e] enable/disable"
        )?;
        writeln!(
            out,
            "[t] refine offset (translation only)   [+/-] samples {}   [C] continuous: {}",
            self.samples,
            if self.continuous { "on" } else { "off" }
        )?;
        writeln!(
            out,
            "[c] cancel calibration   [j/k or up/down] select   [q] quit"
        )?;
        writeln!(out, "status: {}", self.status)?;

        out.flush()?;
        Ok(())
    }
}

fn write_reference_pose(
    out: &mut impl Write,
    name: &str,
    pose: &Pose,
    valid: bool,
) -> std::io::Result<()> {
    if valid {
        let [x, y, z] = pose.position;
        writeln!(out, "  {name:<5} x={x:>7.3}  y={y:>7.3}  z={z:>7.3}")
    } else {
        writeln!(out, "  {name:<5} -")
    }
}

fn position_distance(a: [f32; 3], b: [f32; 3]) -> f32 {
    ((a[0] - b[0]).powi(2) + (a[1] - b[1]).powi(2) + (a[2] - b[2]).powi(2)).sqrt()
}

fn quaternion_angle(a: [f32; 4], b: [f32; 4]) -> f32 {
    let dot: f32 = a.iter().zip(b.iter()).map(|(x, y)| x * y).sum();
    2.0 * dot.abs().clamp(0.0, 1.0).acos().to_degrees()
}

struct TerminalGuard;

impl TerminalGuard {
    fn enter() -> anyhow::Result<Self> {
        terminal::enable_raw_mode().context("enabling terminal raw mode")?;
        execute!(stdout(), terminal::EnterAlternateScreen, cursor::Hide)
            .context("entering the alternate screen")?;
        Ok(Self)
    }
}

impl Drop for TerminalGuard {
    fn drop(&mut self) {
        let _ = execute!(stdout(), cursor::Show, terminal::LeaveAlternateScreen);
        let _ = terminal::disable_raw_mode();
    }
}

fn spawn_input(stop: Arc<AtomicBool>) -> Receiver<UiKey> {
    let (sender, receiver) = mpsc::channel(16);

    std::thread::spawn(move || {
        while !stop.load(Ordering::Relaxed) {
            let ready = match event::poll(Duration::from_millis(100)) {
                Ok(ready) => ready,
                Err(_) => break,
            };
            if !ready {
                continue;
            }

            let key = match event::read() {
                Ok(Event::Key(key)) if key.kind == KeyEventKind::Press => key,
                Ok(_) => continue,
                Err(_) => break,
            };

            let Some(action) = (match key.code {
                KeyCode::Char('q') | KeyCode::Esc => Some(UiKey::Quit),
                KeyCode::Char('h') => Some(UiKey::Hmd),
                KeyCode::Char('l') => Some(UiKey::Left),
                KeyCode::Char('r') => Some(UiKey::Right),
                KeyCode::Char('t') => Some(UiKey::Translate),
                KeyCode::Char('+') | KeyCode::Char('=') => Some(UiKey::SamplesUp),
                KeyCode::Char('-') | KeyCode::Char('_') => Some(UiKey::SamplesDown),
                KeyCode::Char('C') => Some(UiKey::ToggleContinuous),
                KeyCode::Char('e') => Some(UiKey::Toggle),
                KeyCode::Char('c') => Some(UiKey::Cancel),
                KeyCode::Up | KeyCode::Char('k') => Some(UiKey::Up),
                KeyCode::Down | KeyCode::Char('j') => Some(UiKey::Down),
                _ => None,
            }) else {
                continue;
            };

            if sender.blocking_send(action).is_err() {
                break;
            }
        }
    });

    receiver
}
