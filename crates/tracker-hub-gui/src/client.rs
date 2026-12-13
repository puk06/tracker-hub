use anyhow::Context;
use std::collections::{BTreeMap, HashMap};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tokio::net::UnixStream;
use tokio::net::unix::{OwnedReadHalf, OwnedWriteHalf};
use tokio::sync::mpsc;
use tracker_hub_protocol::{
    Calibrate, CalibrationStatus, CancelCalibration, ErrorPayload, Frame, Hello, MessageType,
    ProtocolRange, ReferenceFrame, SetEnabled, TrackerInfo, TrackerList, TrackerPose,
    TrackerRemoved, TrackerStateUpdate, Welcome, decode_cbor, encode_cbor, read_frame, write_frame,
};

#[derive(Debug, Clone, Default)]
pub struct HubState {
    pub connected: bool,
    pub welcome: Option<Welcome>,
    pub trackers: Vec<TrackerInfo>,
    pub poses: HashMap<u16, (TrackerPose, Instant)>,
    pub calibrations: BTreeMap<String, CalibrationStatus>,
    pub reference: Option<ReferenceFrame>,
    pub message: String,
}

#[derive(Debug, Clone)]
pub enum Command {
    Calibrate {
        group: String,
        tracker: String,
        reference: String,
        mode: String,
        samples: Option<u32>,
    },
    SetEnabled {
        id: String,
        enabled: bool,
    },
    Cancel {
        group: String,
    },
}

pub struct Client {
    state: Arc<Mutex<HubState>>,
    commands: mpsc::UnboundedSender<Command>,
}

impl Client {
    pub fn start(socket_path: PathBuf) -> Self {
        let state = Arc::new(Mutex::new(HubState {
            message: format!("connecting to {}", socket_path.display()),
            ..Default::default()
        }));
        let (commands, receiver) = mpsc::unbounded_channel();
        let thread_state = state.clone();

        std::thread::spawn(move || {
            let runtime = match tokio::runtime::Builder::new_current_thread()
                .enable_all()
                .build()
            {
                Ok(runtime) => runtime,
                Err(error) => {
                    update(&thread_state, |state| {
                        state.message = format!("could not start the client runtime: {error}");
                    });
                    return;
                }
            };
            runtime.block_on(run(thread_state, socket_path, receiver));
        });

        Self { state, commands }
    }

    pub fn state(&self) -> Arc<Mutex<HubState>> {
        self.state.clone()
    }

    pub fn send(&self, command: Command) {
        let _ = self.commands.send(command);
    }
}

fn update(state: &Arc<Mutex<HubState>>, change: impl FnOnce(&mut HubState)) {
    if let Ok(mut state) = state.lock() {
        change(&mut state);
    }
}

async fn run(
    state: Arc<Mutex<HubState>>,
    socket_path: PathBuf,
    mut commands: mpsc::UnboundedReceiver<Command>,
) {
    loop {
        match connect(&state, &socket_path).await {
            Ok((mut reader, mut writer)) => {
                serve(&state, &mut reader, &mut writer, &mut commands).await;
            }
            Err(error) => {
                update(&state, |state| {
                    state.connected = false;
                    state.poses.clear();
                    state.reference = None;
                    state.message = format!("cannot connect: {error:#}");
                });
            }
        }

        // Commands issued while disconnected should not fire later.
        while commands.try_recv().is_ok() {}
        update(&state, |state| {
            state.connected = false;
            if state.message.is_empty() {
                state.message = "disconnected; retrying".to_string();
            }
        });
        tokio::time::sleep(Duration::from_secs(1)).await;
    }
}

async fn connect(
    state: &Arc<Mutex<HubState>>,
    socket_path: &PathBuf,
) -> anyhow::Result<(OwnedReadHalf, OwnedWriteHalf)> {
    let stream = UnixStream::connect(socket_path)
        .await
        .with_context(|| format!("connecting to {}", socket_path.display()))?;
    let (reader, mut writer) = stream.into_split();

    let hello = Hello {
        protocol: ProtocolRange::current(),
        client: "tracker-hub-gui".to_string(),
        client_version: env!("CARGO_PKG_VERSION").to_string(),
        slots: 0,
        reference_space: "hmd_origin".to_string(),
        clock: "monotonic".to_string(),
        poses: true,
        features: vec!["reference_frames".to_string()],
    };
    let mut sequence = 0;
    send_cbor(&mut writer, MessageType::HELLO, &mut sequence, &hello).await?;

    update(state, |state| {
        state.connected = true;
        state.message = "connected".to_string();
        state.trackers.clear();
        state.poses.clear();
        state.calibrations.clear();
        state.reference = None;
    });

    Ok((reader, writer))
}

async fn serve(
    state: &Arc<Mutex<HubState>>,
    reader: &mut OwnedReadHalf,
    writer: &mut OwnedWriteHalf,
    commands: &mut mpsc::UnboundedReceiver<Command>,
) {
    let mut sequence = 0u64;

    loop {
        tokio::select! {
            Some(command) = commands.recv() => {
                if let Err(error) = send_command(writer, &mut sequence, command).await {
                    update(state, |state| {
                        state.connected = false;
                        state.message = format!("send failed: {error:#}");
                    });
                    return;
                }
            }
            frame = read_frame(reader) => {
                match frame {
                    Ok(frame) => handle_frame(state, frame),
                    Err(tracker_hub_protocol::Error::Disconnected) => {
                        update(state, |state| {
                            state.connected = false;
                            state.poses.clear();
                            state.reference = None;
                            state.message = "disconnected; retrying".to_string();
                        });
                        return;
                    }
                    Err(error) => {
                        update(state, |state| {
                            state.connected = false;
                            state.message = format!("protocol error: {error}");
                        });
                        return;
                    }
                }
            }
        }
    }
}

async fn send_command(
    writer: &mut OwnedWriteHalf,
    sequence: &mut u64,
    command: Command,
) -> anyhow::Result<()> {
    match command {
        Command::Calibrate {
            group,
            tracker,
            reference,
            mode,
            samples,
        } => {
            let request = Calibrate {
                group,
                tracker,
                reference,
                mode,
                samples,
                reset: false,
            };
            send_cbor(writer, MessageType::CALIBRATE, sequence, &request).await
        }
        Command::SetEnabled { id, enabled } => {
            let request = SetEnabled { id, enabled };
            send_cbor(writer, MessageType::SET_ENABLED, sequence, &request).await
        }
        Command::Cancel { group } => {
            let request = CancelCalibration { group };
            send_cbor(writer, MessageType::CANCEL_CALIBRATION, sequence, &request).await
        }
    }
}

fn handle_frame(state: &Arc<Mutex<HubState>>, frame: Frame) {
    let Ok(mut state) = state.lock() else {
        return;
    };

    match frame.message_type {
        MessageType::WELCOME => {
            if let Ok(welcome) = decode_cbor::<Welcome>(&frame.payload) {
                state.welcome = Some(welcome);
            }
        }
        MessageType::TRACKER_LIST => {
            if let Ok(list) = decode_cbor::<TrackerList>(&frame.payload) {
                let indices: Vec<u16> = list.trackers.iter().map(|tracker| tracker.index).collect();
                state.poses.retain(|index, _| indices.contains(index));
                state.trackers = list.trackers;
            }
        }
        MessageType::TRACKER_STATE => {
            if let Ok(update) = decode_cbor::<TrackerStateUpdate>(&frame.payload) {
                apply_tracker_state(&mut state.trackers, update);
            }
        }
        MessageType::TRACKER_REMOVED => {
            if let Ok(removed) = decode_cbor::<TrackerRemoved>(&frame.payload) {
                state
                    .trackers
                    .retain(|tracker| tracker.index != removed.index);
                state.poses.remove(&removed.index);
            }
        }
        MessageType::TRACKER_POSE => {
            if let Ok(pose) = TrackerPose::decode(&frame.payload) {
                state
                    .poses
                    .insert(pose.tracker_index, (pose, Instant::now()));
            }
        }
        MessageType::REFERENCE_FRAME => {
            if let Ok(reference) = ReferenceFrame::decode(&frame.payload) {
                state.reference = Some(reference);
            }
        }
        MessageType::CALIBRATION_STATUS => {
            if let Ok(status) = decode_cbor::<CalibrationStatus>(&frame.payload) {
                state.calibrations.insert(status.group.clone(), status);
            }
        }
        MessageType::ERROR => {
            if let Ok(error) = decode_cbor::<ErrorPayload>(&frame.payload) {
                state.message = format!("{}: {}", error.code, error.message);
            }
        }
        _ => {}
    }
}

fn apply_tracker_state(trackers: &mut [TrackerInfo], update: TrackerStateUpdate) {
    let Some(tracker) = trackers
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

async fn send_cbor<W, T>(
    writer: &mut W,
    message_type: MessageType,
    sequence: &mut u64,
    value: &T,
) -> anyhow::Result<()>
where
    W: tokio::io::AsyncWrite + Unpin,
    T: serde::Serialize,
{
    let payload = encode_cbor(value)?;
    write_frame(writer, &Frame::new(message_type, *sequence, payload)).await?;
    *sequence += 1;
    Ok(())
}

pub fn resolve_socket(socket: Option<PathBuf>, runtime_dir: Option<PathBuf>) -> PathBuf {
    if let Some(socket) = socket {
        return socket;
    }
    if let Ok(socket) = std::env::var("TRACKER_HUB_CONSUMER_SOCKET") {
        return PathBuf::from(socket);
    }

    let runtime_dir = runtime_dir
        .or_else(|| std::env::var_os("TRACKER_HUB_RUNTIME_DIR").map(PathBuf::from))
        .or_else(|| {
            std::env::var_os("XDG_RUNTIME_DIR").map(|dir| PathBuf::from(dir).join("tracker-hub"))
        })
        .unwrap_or_else(|| {
            let uid = unsafe { libc::getuid() };
            std::env::temp_dir().join(format!("tracker-hub-{uid}"))
        });

    runtime_dir.join("consumer.sock")
}
