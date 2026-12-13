use crate::client::{Client, Command, HubState};
use eframe::egui::{self, Color32, RichText};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tracker_hub_protocol::{
    Pose, REFERENCE_FLAG_HMD, REFERENCE_FLAG_LEFT, REFERENCE_FLAG_RIGHT, TrackerInfo,
};

const GREEN: Color32 = Color32::from_rgb(100, 210, 130);
const RED: Color32 = Color32::from_rgb(235, 105, 105);
const YELLOW: Color32 = Color32::from_rgb(225, 190, 90);
const BLUE: Color32 = Color32::from_rgb(110, 180, 240);
const MUTED: Color32 = Color32::from_rgb(150, 155, 165);

pub struct TrackerHubApp {
    client: Client,
    state: Arc<Mutex<HubState>>,
    selected: usize,
    last_reference: String,
    samples: u32,
    saved_samples: u32,
    continuous: bool,
    status: String,
}

impl TrackerHubApp {
    pub fn new(cc: &eframe::CreationContext<'_>, socket: PathBuf) -> Self {
        cc.egui_ctx.set_visuals(egui::Visuals::dark());
        cc.egui_ctx.style_mut(|style| {
            style.spacing.item_spacing = egui::vec2(8.0, 6.0);
            style.spacing.button_padding = egui::vec2(10.0, 5.0);
        });

        let client = Client::start(socket);
        let state = client.state();
        let samples = crate::settings::load_samples();
        Self {
            client,
            state,
            selected: 0,
            last_reference: "hmd".to_string(),
            samples,
            saved_samples: samples,
            continuous: false,
            status: "ready".to_string(),
        }
    }

    fn header(&self, ctx: &egui::Context, state: &HubState) {
        egui::TopBottomPanel::top("header").show(ctx, |ui| {
            ui.add_space(6.0);
            ui.horizontal(|ui| {
                ui.heading("Tracker Hub");
                if let Some(welcome) = &state.welcome {
                    ui.label(RichText::new(format!("v{}", welcome.server_version)).color(MUTED));
                    let session = welcome
                        .session_id
                        .split('-')
                        .next()
                        .unwrap_or(&welcome.session_id);
                    ui.label(RichText::new(format!("session {session}")).color(MUTED));
                }
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    let (color, text) = if state.connected {
                        (GREEN, "connected")
                    } else {
                        (RED, "disconnected")
                    };
                    ui.colored_label(color, RichText::new(text).strong());
                });
            });
            ui.add_space(4.0);
        });
    }

    fn footer(&self, ctx: &egui::Context, state: &HubState) {
        egui::TopBottomPanel::bottom("footer").show(ctx, |ui| {
            ui.add_space(4.0);
            ui.horizontal(|ui| {
                let hub = if state.message.is_empty() {
                    "ok"
                } else {
                    &state.message
                };
                ui.label(format!("status: {}   |   hub: {}", self.status, hub));
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.label(
                        RichText::new(
                            "h/l/r calibrate  •  t refine  •  e enable  •  c cancel  •  q quit",
                        )
                        .color(MUTED),
                    );
                });
            });
            ui.add_space(4.0);
        });
    }

    fn trackers(&mut self, ctx: &egui::Context, state: &HubState) {
        egui::SidePanel::left("trackers")
            .resizable(true)
            .default_width(485.0)
            .width_range(360.0..=720.0)
            .show(ctx, |ui| {
                ui.add_space(4.0);
                ui.horizontal(|ui| {
                    ui.heading("Trackers");
                    ui.label(RichText::new(state.trackers.len().to_string()).color(MUTED));
                });
                ui.separator();

                egui::ScrollArea::vertical()
                    .auto_shrink([false, false])
                    .max_height(260.0)
                    .show(ui, |ui| {
                        if state.trackers.is_empty() {
                            ui.label(
                                RichText::new("No trackers. Is the backend running?").color(MUTED),
                            );
                        }
                        for (position, tracker) in state.trackers.iter().enumerate() {
                            let selected = position == self.selected;
                            let enabled = if tracker.enabled { "on " } else { "off" };
                            let connection = if tracker.connected {
                                "connected"
                            } else {
                                "disconnected"
                            };
                            let battery = tracker
                                .battery
                                .map(|battery| format!("{battery:>3}%"))
                                .unwrap_or_else(|| "  - ".to_string());
                            let short_id =
                                tracker.id.rsplit('/').next().unwrap_or(tracker.id.as_str());
                            let line = format!(
                                "#{:>2} {:<14} {} {}  {}",
                                tracker.index, short_id, battery, enabled, connection
                            );
                            if ui
                                .selectable_label(selected, RichText::new(line).monospace())
                                .clicked()
                            {
                                self.selected = position;
                            }
                        }
                    });

                ui.separator();
                self.actions(ui, state);
            });
    }

    fn actions(&mut self, ui: &mut egui::Ui, state: &HubState) {
        let tracker = state.trackers.get(self.selected).cloned();
        let enabled = state.connected && tracker.is_some();

        ui.add_enabled_ui(enabled, |ui| {
            ui.horizontal_wrapped(|ui| {
                if ui.button("HMD  [h]").clicked()
                    && let Some(tracker) = &tracker
                {
                    self.start_reference(tracker, "hmd");
                }
                if ui.button("Left  [l]").clicked()
                    && let Some(tracker) = &tracker
                {
                    self.start_reference(tracker, "left_controller");
                }
                if ui.button("Right  [r]").clicked()
                    && let Some(tracker) = &tracker
                {
                    self.start_reference(tracker, "right_controller");
                }
            });
            ui.horizontal_wrapped(|ui| {
                if ui.button("Refine offset  [t]").clicked()
                    && let Some(tracker) = &tracker
                {
                    let reference = self.last_reference.clone();
                    self.calibrate(tracker, &reference, "translation_only");
                }
                if ui.button("Enable/Disable  [e]").clicked()
                    && let Some(tracker) = &tracker
                {
                    self.client.send(Command::SetEnabled {
                        id: tracker.id.clone(),
                        enabled: !tracker.enabled,
                    });
                    self.status = format!(
                        "{} {}",
                        if tracker.enabled {
                            "Disabling"
                        } else {
                            "Enabling"
                        },
                        tracker.id
                    );
                }
                if ui.button("Cancel  [c]").clicked()
                    && let Some(tracker) = &tracker
                {
                    let group = tracker_group(tracker);
                    self.client.send(Command::Cancel {
                        group: group.clone(),
                    });
                    self.status = format!("Cancelling calibration for {group}");
                }
            });
        });

        ui.add_space(6.0);
        ui.horizontal(|ui| {
            ui.label("Samples");
            ui.add(
                egui::DragValue::new(&mut self.samples)
                    .range(50..=5000)
                    .speed(25),
            );
            ui.label(RichText::new("(one-shot and refine)").color(MUTED));
        });
        ui.checkbox(
            &mut self.continuous,
            "Continuous (tracker attached to the reference)",
        );

        ui.add_space(6.0);
        ui.label(
            RichText::new(
                "Hold the tracker and the reference together. Keep the tracker's cameras unobstructed.",
            )
            .color(MUTED),
        );
    }

    fn start_reference(&mut self, tracker: &TrackerInfo, reference: &str) {
        let mode = if self.continuous {
            "continuous"
        } else {
            "one_shot"
        };
        self.calibrate(tracker, reference, mode);
    }

    fn calibrate(&mut self, tracker: &TrackerInfo, reference: &str, mode: &str) {
        let group = tracker_group(tracker);
        let samples = self.samples.clamp(50, 5000);
        self.samples = samples;
        self.client.send(Command::Calibrate {
            group,
            tracker: tracker.id.clone(),
            reference: reference.to_string(),
            mode: mode.to_string(),
            samples: if mode == "continuous" {
                None
            } else {
                Some(samples)
            },
        });
        self.last_reference = reference.to_string();

        let reference = reference_name(reference);
        self.status = if mode == "continuous" {
            format!(
                "Continuous calibration for {} with {} (keep it attached and move; press c to stop)",
                tracker.id, reference
            )
        } else if mode == "translation_only" {
            format!(
                "Refining the offset of {} with {} (rotation kept, {samples} samples)",
                tracker.id, reference
            )
        } else {
            format!(
                "Calibrating {} with {} ({samples} samples)",
                tracker.id, reference
            )
        };
    }

    fn details(&mut self, ctx: &egui::Context, state: &HubState) {
        egui::CentralPanel::default().show(ctx, |ui| {
            if let Some(tracker) = state.trackers.get(self.selected) {
                tracker_details(ui, state, tracker);
            } else {
                ui.label(RichText::new("No tracker selected.").color(MUTED));
            }

            ui.add_space(6.0);
            ui.separator();
            calibrations(ui, state);
        });
    }

    fn handle_keys(&mut self, ctx: &egui::Context, state: &HubState) {
        if ctx.input(|input| input.key_pressed(egui::Key::Q)) {
            ctx.send_viewport_cmd(egui::ViewportCommand::Close);
            return;
        }
        if !state.connected {
            return;
        }

        let Some(tracker) = state.trackers.get(self.selected).cloned() else {
            return;
        };

        if ctx.input(|input| {
            input.key_pressed(egui::Key::ArrowDown) || input.key_pressed(egui::Key::J)
        }) && self.selected + 1 < state.trackers.len()
        {
            self.selected += 1;
        }
        if ctx
            .input(|input| input.key_pressed(egui::Key::ArrowUp) || input.key_pressed(egui::Key::K))
        {
            self.selected = self.selected.saturating_sub(1);
        }

        if ctx.input(|input| input.key_pressed(egui::Key::H)) {
            self.start_reference(&tracker, "hmd");
        }
        if ctx.input(|input| input.key_pressed(egui::Key::L)) {
            self.start_reference(&tracker, "left_controller");
        }
        if ctx.input(|input| input.key_pressed(egui::Key::R)) {
            self.start_reference(&tracker, "right_controller");
        }
        if ctx.input(|input| input.key_pressed(egui::Key::T)) {
            let reference = self.last_reference.clone();
            self.calibrate(&tracker, &reference, "translation_only");
        }
        if ctx.input(|input| input.key_pressed(egui::Key::E)) {
            self.client.send(Command::SetEnabled {
                id: tracker.id.clone(),
                enabled: !tracker.enabled,
            });
            self.status = format!(
                "{} {}",
                if tracker.enabled {
                    "Disabling"
                } else {
                    "Enabling"
                },
                tracker.id
            );
        }
        if ctx.input(|input| input.key_pressed(egui::Key::C)) {
            let group = tracker_group(&tracker);
            self.client.send(Command::Cancel {
                group: group.clone(),
            });
            self.status = format!("Cancelling calibration for {group}");
        }
    }
}

impl eframe::App for TrackerHubApp {
    fn update(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        ctx.request_repaint_after(Duration::from_millis(50));

        let state = match self.state.lock() {
            Ok(state) => state.clone(),
            Err(_) => return,
        };

        if self.selected >= state.trackers.len() {
            self.selected = state.trackers.len().saturating_sub(1);
        }

        if self.samples != self.saved_samples {
            self.samples = self.samples.clamp(50, 5000);
            self.saved_samples = self.samples;
            crate::settings::save_samples(self.samples);
        }

        self.header(ctx, &state);
        self.footer(ctx, &state);
        self.trackers(ctx, &state);
        self.details(ctx, &state);
        self.handle_keys(ctx, &state);
    }

    fn save(&mut self, _storage: &mut dyn eframe::Storage) {
        crate::settings::save_samples(self.samples);
    }
}

fn tracker_group(tracker: &TrackerInfo) -> String {
    if tracker.group.is_empty() {
        tracker.source.clone()
    } else {
        tracker.group.clone()
    }
}

fn reference_name(reference: &str) -> &str {
    match reference {
        "left_controller" | "left" => "the left controller",
        "right_controller" | "right" => "the right controller",
        _ => "the HMD",
    }
}

fn tracker_details(ui: &mut egui::Ui, state: &HubState, tracker: &TrackerInfo) {
    ui.heading(&tracker.name);
    ui.label(RichText::new(format!("{}   •   {}", tracker.id, tracker.source)).color(MUTED));
    ui.add_space(6.0);

    egui::Grid::new("tracker-details")
        .num_columns(2)
        .spacing([18.0, 4.0])
        .show(ui, |ui| {
            ui.label("Index");
            ui.label(tracker.index.to_string());
            ui.end_row();

            ui.label("State");
            ui.colored_label(
                if tracker.connected { GREEN } else { RED },
                if tracker.connected {
                    "connected"
                } else {
                    "disconnected"
                },
            );
            ui.end_row();

            ui.label("Enabled");
            ui.label(if tracker.enabled { "yes" } else { "no" });
            ui.end_row();

            ui.label("Role");
            ui.label(&tracker.role);
            ui.end_row();

            ui.label("Battery");
            ui.label(
                tracker
                    .battery
                    .map(|battery| format!("{battery}%"))
                    .unwrap_or_else(|| "-".to_string()),
            );
            ui.end_row();

            if !tracker.serial.is_empty() {
                ui.label("Serial");
                ui.label(&tracker.serial);
                ui.end_row();
            }
        });

    ui.add_space(8.0);
    ui.heading("Pose");
    if let Some((pose, received)) = state.poses.get(&tracker.index) {
        let [x, y, z] = pose.pose.position;
        ui.monospace(format!(
            "x={x:>7.3}   y={y:>7.3}   z={z:>7.3}      ({:.1} s ago)",
            received.elapsed().as_secs_f32()
        ));
    } else {
        ui.label(RichText::new("No pose data. Start a WiVRn session.").color(MUTED));
    }

    ui.add_space(8.0);
    reference_section(ui, state, tracker);
}

fn reference_section(ui: &mut egui::Ui, state: &HubState, tracker: &TrackerInfo) {
    ui.heading("Reference");
    let Some(reference) = &state.reference else {
        ui.label(RichText::new("No reference frames. Is the WiVRn session running?").color(MUTED));
        return;
    };

    egui::Grid::new("reference-grid")
        .num_columns(2)
        .spacing([18.0, 4.0])
        .show(ui, |ui| {
            reference_row(
                ui,
                "HMD",
                &reference.hmd,
                reference.flags & REFERENCE_FLAG_HMD != 0,
            );
            reference_row(
                ui,
                "Left",
                &reference.left,
                reference.flags & REFERENCE_FLAG_LEFT != 0,
            );
            reference_row(
                ui,
                "Right",
                &reference.right,
                reference.flags & REFERENCE_FLAG_RIGHT != 0,
            );
        });

    if reference.flags & REFERENCE_FLAG_LEFT != 0
        && let Some((pose, _)) = state.poses.get(&tracker.index)
    {
        let distance = position_distance(pose.pose.position, reference.left.position);
        let angle = quaternion_angle(pose.pose.orientation, reference.left.orientation);
        ui.add_space(4.0);
        ui.monospace(format!(
            "selected vs left: {distance:.3} m / {angle:.1} deg"
        ));
        ui.label(
            RichText::new("This should stay steady while you hold them together.").color(MUTED),
        );
    }
}

fn reference_row(ui: &mut egui::Ui, name: &str, pose: &Pose, valid: bool) {
    ui.label(name);
    if valid {
        let [x, y, z] = pose.position;
        ui.monospace(format!("{x:>6.2} {y:>6.2} {z:>6.2}"));
    } else {
        ui.label(RichText::new("-").color(MUTED));
    }
    ui.end_row();
}

fn calibrations(ui: &mut egui::Ui, state: &HubState) {
    ui.heading("Calibration");
    if state.calibrations.is_empty() {
        ui.label(RichText::new("No calibration groups.").color(MUTED));
        return;
    }

    for status in state.calibrations.values() {
        ui.add_space(4.0);
        ui.horizontal(|ui| {
            ui.label(RichText::new(&status.group).strong());
            ui.add(
                egui::ProgressBar::new(status.progress.clamp(0.0, 1.0))
                    .desired_width(220.0)
                    .show_percentage(),
            );
            ui.label(RichText::new(format!("{}/{}", status.samples, status.required)).color(MUTED));
        });

        let color = match status.state.as_str() {
            "calibrated" => GREEN,
            "calibrating" => BLUE,
            "degraded" => YELLOW,
            "failed" => RED,
            _ => MUTED,
        };
        ui.colored_label(color, format!("{}: {}", status.state, status.message));
    }
}

fn position_distance(a: [f32; 3], b: [f32; 3]) -> f32 {
    ((a[0] - b[0]).powi(2) + (a[1] - b[1]).powi(2) + (a[2] - b[2]).powi(2)).sqrt()
}

fn quaternion_angle(a: [f32; 4], b: [f32; 4]) -> f32 {
    let dot: f32 = a.iter().zip(b.iter()).map(|(x, y)| x * y).sum();
    2.0 * dot.abs().clamp(0.0, 1.0).acos().to_degrees()
}
