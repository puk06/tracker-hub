use crate::calibration::CalibrationManager;
use crate::config::Config;
use crate::registry::Registry;
use crate::state::StateStore;
use crate::supervisor::BackendSupervisor;
use anyhow::{Context, anyhow};
use std::collections::HashMap;
use std::future::Future;
use std::os::unix::fs::PermissionsExt;
use std::path::Path;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};
use tokio::io::AsyncWrite;
use tokio::net::{UnixListener, UnixStream};
use tokio::sync::{RwLock, broadcast, mpsc, watch};
use tracing::{debug, info, warn};
use tracker_hub_protocol::{
    BackendControl, BackendHello, BackendTrackerPose, BackendTrackerRemoved, BackendTrackerState,
    BackendWelcome, Calibrate, CalibrationStatus, CancelCalibration, ErrorPayload, Frame, Hello,
    MessageType, PROTOCOL_VERSION, ReferenceFrame, SetEnabled, SetPower, SetRole, SourceInfo,
    TrackerAdded, TrackerInfo, TrackerList, TrackerPose, TrackerStateUpdate, VERSION_MAJOR,
    Welcome, decode_cbor, encode_cbor, read_frame, write_frame,
};

#[derive(Debug, Clone)]
pub enum HubEvent {
    TrackerList(Vec<TrackerInfo>),
    TrackerState(TrackerStateUpdate),
    TrackerPose(TrackerPose),
    CalibrationStatus(CalibrationStatus),
    ReferenceFrame(ReferenceFrame),
}

pub struct Hub {
    config: Config,
    registry: Arc<Registry>,
    state: Arc<StateStore>,
    calibration: Arc<CalibrationManager>,
    events: broadcast::Sender<HubEvent>,
    backend_controls: RwLock<HashMap<String, mpsc::Sender<BackendControl>>>,
    session_id: String,
}

impl Hub {
    pub async fn new(config: Config) -> anyhow::Result<Self> {
        let state = Arc::new(StateStore::load(config.state_path.clone()).await?);
        let calibration = match CalibrationManager::load(&config.calibrations_path).await {
            Ok(store) => Arc::new(store),
            Err(e) => {
                warn!("could not load calibrations: {e:#}");
                Arc::new(CalibrationManager::new(config.calibrations_path.clone()))
            }
        };

        let (events, _) = broadcast::channel(2048);

        Ok(Self {
            config,
            registry: Arc::new(Registry::default()),
            state,
            calibration,
            events,
            backend_controls: RwLock::new(HashMap::new()),
            session_id: make_session_id(),
        })
    }

    pub async fn run(self: Arc<Self>) -> anyhow::Result<()> {
        self.run_until(async {
            #[cfg(unix)]
            {
                let mut terminate =
                    match tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate())
                    {
                        Ok(signal) => signal,
                        Err(e) => {
                            warn!("could not listen for SIGTERM: {e}");
                            let _ = tokio::signal::ctrl_c().await;
                            return;
                        }
                    };

                tokio::select! {
                    result = tokio::signal::ctrl_c() => {
                        if let Err(e) = result {
                            warn!("could not listen for Ctrl-C: {e}");
                        }
                    }
                    _ = terminate.recv() => {}
                }
            }

            #[cfg(not(unix))]
            {
                if let Err(e) = tokio::signal::ctrl_c().await {
                    warn!("could not listen for Ctrl-C: {e}");
                }
            }
        })
        .await
    }

    pub async fn run_until<F>(self: Arc<Self>, shutdown: F) -> anyhow::Result<()>
    where
        F: Future<Output = ()> + Send + 'static,
    {
        let consumer_listener = bind_socket(&self.config.consumer_socket)?;
        let backend_listener = bind_socket(&self.config.backend_socket)?;

        info!(
            consumer_socket = %self.config.consumer_socket.display(),
            backend_socket = %self.config.backend_socket.display(),
            session = %self.session_id,
            "tracker-hub listening"
        );

        let hub = self.clone();
        let mut consumer_task =
            tokio::spawn(async move { hub.accept_consumers(consumer_listener).await });
        let hub = self.clone();
        let mut backend_task =
            tokio::spawn(async move { hub.accept_backends(backend_listener).await });
        let hub = self.clone();
        let sweep_task = tokio::spawn(async move { hub.sweep_stale().await });

        let (supervisor_shutdown, supervisor_receiver) = watch::channel(false);
        let mut supervisor_tasks = Vec::new();
        for backend in &self.config.backends {
            let supervisor =
                BackendSupervisor::new(backend.clone(), self.config.backend_socket.clone());
            let receiver = supervisor_receiver.clone();
            supervisor_tasks.push(tokio::spawn(async move {
                supervisor.run(receiver).await;
            }));
        }

        tokio::select! {
            _ = shutdown => info!("shutdown requested"),
            result = &mut consumer_task => match result {
                Ok(Ok(())) => warn!("consumer listener ended unexpectedly"),
                Ok(Err(e)) => warn!("consumer listener failed: {e:#}"),
                Err(e) => warn!("consumer listener panicked: {e}"),
            },
            result = &mut backend_task => match result {
                Ok(Ok(())) => warn!("backend listener ended unexpectedly"),
                Ok(Err(e)) => warn!("backend listener failed: {e:#}"),
                Err(e) => warn!("backend listener panicked: {e}"),
            },
        }

        let _ = supervisor_shutdown.send(true);
        for task in supervisor_tasks {
            if let Err(e) = task.await {
                warn!("backend supervisor task failed: {e}");
            }
        }

        consumer_task.abort();
        backend_task.abort();
        sweep_task.abort();

        let _ = std::fs::remove_file(&self.config.consumer_socket);
        let _ = std::fs::remove_file(&self.config.backend_socket);
        Ok(())
    }

    async fn accept_consumers(self: Arc<Self>, listener: UnixListener) -> anyhow::Result<()> {
        loop {
            let (stream, _) = listener.accept().await?;
            if let Err(e) = check_peer(&stream) {
                warn!("rejecting consumer: {e}");
                continue;
            }

            let hub = self.clone();
            tokio::spawn(async move {
                if let Err(e) = hub.handle_consumer(stream).await {
                    debug!("consumer disconnected: {e:#}");
                }
            });
        }
    }

    async fn accept_backends(self: Arc<Self>, listener: UnixListener) -> anyhow::Result<()> {
        loop {
            let (stream, _) = listener.accept().await?;
            if let Err(e) = check_peer(&stream) {
                warn!("rejecting backend: {e}");
                continue;
            }

            let hub = self.clone();
            tokio::spawn(async move {
                if let Err(e) = hub.handle_backend(stream).await {
                    debug!("backend disconnected: {e:#}");
                }
            });
        }
    }

    async fn handle_consumer(self: Arc<Self>, stream: UnixStream) -> anyhow::Result<()> {
        let (mut reader, mut writer) = stream.into_split();

        let first = read_frame(&mut reader).await?;
        if first.message_type != MessageType::HELLO {
            send_error(
                &mut writer,
                "bad_payload",
                "expected hello as the first frame",
                true,
            )
            .await?;
            return Ok(());
        }
        if first.version_major != VERSION_MAJOR {
            send_error(
                &mut writer,
                "unsupported_version",
                format!("server supports protocol {VERSION_MAJOR}.x"),
                true,
            )
            .await?;
            return Ok(());
        }

        let hello: Hello = decode_cbor(&first.payload)?;
        if !hello.protocol.supports(PROTOCOL_VERSION) {
            send_error(
                &mut writer,
                "unsupported_version",
                format!("client does not support protocol {PROTOCOL_VERSION}"),
                true,
            )
            .await?;
            return Ok(());
        }

        let trackers = self.registry.list().await;
        let welcome = Welcome {
            protocol: PROTOCOL_VERSION,
            server: "tracker-hub".to_string(),
            server_version: env!("CARGO_PKG_VERSION").to_string(),
            session_id: self.session_id.clone(),
            slots: hello.slots,
            tracker_count: trackers.len(),
            features: vec!["battery".to_string(), "calibration_status".to_string()],
        };

        let mut sequence = 0;
        send_cbor(&mut writer, MessageType::WELCOME, &mut sequence, &welcome).await?;
        send_cbor(
            &mut writer,
            MessageType::TRACKER_LIST,
            &mut sequence,
            &TrackerList { trackers },
        )
        .await?;

        for status in self.calibration.statuses().await {
            send_cbor(
                &mut writer,
                MessageType::CALIBRATION_STATUS,
                &mut sequence,
                &status,
            )
            .await?;
        }

        let send_poses = hello.poses;
        let send_reference_frames = hello
            .features
            .iter()
            .any(|feature| feature == "reference_frames");
        let mut events = self.events.subscribe();

        loop {
            tokio::select! {
                event = events.recv() => match event {
                    Ok(HubEvent::TrackerList(trackers)) => {
                        send_cbor(
                            &mut writer,
                            MessageType::TRACKER_LIST,
                            &mut sequence,
                            &TrackerList { trackers },
                        )
                        .await?;
                    }
                    Ok(HubEvent::TrackerState(update)) => {
                        send_cbor(&mut writer, MessageType::TRACKER_STATE, &mut sequence, &update)
                            .await?;
                    }
                    Ok(HubEvent::TrackerPose(pose)) if send_poses => {
                        send_binary(
                            &mut writer,
                            MessageType::TRACKER_POSE,
                            &mut sequence,
                            &pose.encode(),
                        )
                        .await?;
                    }
                    Ok(HubEvent::TrackerPose(_)) => {}
                    Ok(HubEvent::ReferenceFrame(frame)) if send_reference_frames => {
                        send_binary(
                            &mut writer,
                            MessageType::REFERENCE_FRAME,
                            &mut sequence,
                            &frame.encode(),
                        )
                        .await?;
                    }
                    Ok(HubEvent::ReferenceFrame(_)) => {}
                    Ok(HubEvent::CalibrationStatus(status)) => {
                        send_cbor(
                            &mut writer,
                            MessageType::CALIBRATION_STATUS,
                            &mut sequence,
                            &status,
                        )
                        .await?;
                    }
                    Err(broadcast::error::RecvError::Lagged(skipped)) => {
                        warn!("consumer lagged by {skipped} events; resending tracker list");
                        let trackers = self.registry.list().await;
                        send_cbor(
                            &mut writer,
                            MessageType::TRACKER_LIST,
                            &mut sequence,
                            &TrackerList { trackers },
                        )
                        .await?;
                    }
                    Err(broadcast::error::RecvError::Closed) => break,
                },
                frame = read_frame(&mut reader) => {
                    let frame = match frame {
                        Ok(frame) => frame,
                        Err(tracker_hub_protocol::Error::Disconnected) => break,
                        Err(e) => return Err(e.into()),
                    };

                    match frame.message_type {
                        MessageType::REFERENCE_FRAME => {
                            let frame = ReferenceFrame::decode(&frame.payload)?;
                            let _ = self.events.send(HubEvent::ReferenceFrame(frame));
                            for status in self.calibration.on_reference_frame(frame).await {
                                let _ = self.events.send(HubEvent::CalibrationStatus(status));
                            }
                        }
                        MessageType::SET_ENABLED => {
                            let request: SetEnabled = decode_cbor(&frame.payload)?;
                            if let Some(error) = self.handle_set_enabled(request).await {
                                send_cbor(&mut writer, MessageType::ERROR, &mut sequence, &error)
                                    .await?;
                            }
                        }
                        MessageType::SET_ROLE => {
                            let request: SetRole = decode_cbor(&frame.payload)?;
                            if let Some(error) = self.handle_set_role(request).await {
                                send_cbor(&mut writer, MessageType::ERROR, &mut sequence, &error)
                                    .await?;
                            }
                        }
                        MessageType::SET_POWER => {
                            let request: SetPower = decode_cbor(&frame.payload)?;
                            if let Some(error) = self.handle_set_power(request).await {
                                send_cbor(&mut writer, MessageType::ERROR, &mut sequence, &error)
                                    .await?;
                            }
                        }
                        MessageType::CALIBRATE => {
                            let request: Calibrate = decode_cbor(&frame.payload)?;
                            let status = self.handle_calibrate(request).await;
                            send_cbor(
                                &mut writer,
                                MessageType::CALIBRATION_STATUS,
                                &mut sequence,
                                &status,
                            )
                            .await?;
                        }
                        MessageType::CANCEL_CALIBRATION => {
                            let request: CancelCalibration = decode_cbor(&frame.payload)?;
                            let status = self.calibration.cancel(&request.group).await;
                            send_cbor(
                                &mut writer,
                                MessageType::CALIBRATION_STATUS,
                                &mut sequence,
                                &status,
                            )
                            .await?;
                        }
                        MessageType::PING => {
                            send_binary(&mut writer, MessageType::PONG, &mut sequence, &[])
                                .await?;
                        }
                        MessageType::BYE => break,
                        other => debug!("ignoring consumer message {other}"),
                    }
                }
            }
        }

        Ok(())
    }

    async fn handle_backend(self: Arc<Self>, stream: UnixStream) -> anyhow::Result<()> {
        let (mut reader, mut writer) = stream.into_split();

        let first = read_frame(&mut reader).await?;
        if first.message_type != MessageType::BACKEND_HELLO {
            send_backend_error(
                &mut writer,
                "bad_payload",
                "expected backend_hello as the first frame",
                true,
            )
            .await?;
            return Ok(());
        }
        if first.version_major != VERSION_MAJOR {
            send_backend_error(
                &mut writer,
                "unsupported_version",
                format!("server supports protocol {VERSION_MAJOR}.x"),
                true,
            )
            .await?;
            return Ok(());
        }

        let hello: BackendHello = decode_cbor(&first.payload)?;
        if !hello.protocol.supports(PROTOCOL_VERSION) {
            send_backend_error(
                &mut writer,
                "unsupported_version",
                format!("backend does not support protocol {PROTOCOL_VERSION}"),
                true,
            )
            .await?;
            return Ok(());
        }

        let source_ids: Vec<String> = hello.sources.iter().map(|s| s.id.clone()).collect();
        for source in &hello.sources {
            self.registry.register_source(source.clone()).await;
        }

        let (control_tx, mut control_rx) = mpsc::channel::<BackendControl>(128);
        {
            let mut controls = self.backend_controls.write().await;
            for source_id in &source_ids {
                controls.insert(source_id.clone(), control_tx.clone());
            }
        }

        let mut sequence = 0;
        let welcome = BackendWelcome {
            protocol: PROTOCOL_VERSION,
            session_id: self.session_id.clone(),
        };
        send_cbor(
            &mut writer,
            MessageType::BACKEND_WELCOME,
            &mut sequence,
            &welcome,
        )
        .await?;

        loop {
            tokio::select! {
                control = control_rx.recv() => match control {
                    Some(control) => {
                        send_cbor(
                            &mut writer,
                            MessageType::BACKEND_CONTROL,
                            &mut sequence,
                            &control,
                        )
                        .await?;
                    }
                    None => break,
                },
                frame = read_frame(&mut reader) => {
                    let frame = match frame {
                        Ok(frame) => frame,
                        Err(tracker_hub_protocol::Error::Disconnected) => break,
                        Err(e) => return Err(e.into()),
                    };

                    match frame.message_type {
                        MessageType::TRACKER_ADDED => {
                            let added: TrackerAdded = decode_cbor(&frame.payload)?;
                            self.handle_tracker_added(added).await;
                        }
                        MessageType::BACKEND_TRACKER_POSE => {
                            let pose = BackendTrackerPose::decode(&frame.payload)?;
                            self.handle_backend_pose(pose).await;
                        }
                        MessageType::BACKEND_TRACKER_STATE => {
                            let state: BackendTrackerState = decode_cbor(&frame.payload)?;
                            self.handle_backend_state(state).await;
                        }
                        MessageType::BACKEND_TRACKER_REMOVED => {
                            let removed: BackendTrackerRemoved = decode_cbor(&frame.payload)?;
                            self.handle_backend_removed(removed).await;
                        }
                        MessageType::SOURCE_INFO => {
                            let source: SourceInfo = decode_cbor(&frame.payload)?;
                            self.registry.register_source(source).await;
                            self.broadcast_list().await;
                        }
                        MessageType::BACKEND_BYE => break,
                        other => debug!("ignoring backend message {other}"),
                    }
                }
            }
        }

        {
            let mut controls = self.backend_controls.write().await;
            for source_id in &source_ids {
                controls.remove(source_id);
            }
        }
        for source_id in &source_ids {
            for tracker in self.registry.mark_source_disconnected(source_id).await {
                self.broadcast_state(&tracker).await;
            }
        }
        self.broadcast_list().await;

        Ok(())
    }

    async fn handle_tracker_added(&self, added: TrackerAdded) {
        let id = Registry::global_id(
            &added.source,
            added.serial.as_deref(),
            added.backend_tracker_id,
        );
        let prefs = self.state.prefs(&id).await;
        let info = self.registry.add_tracker(&added, prefs).await;
        info!(
            index = info.index,
            id = %info.id,
            source = %info.source,
            "tracker added"
        );
        self.broadcast_list().await;
    }

    async fn handle_backend_pose(&self, pose: BackendTrackerPose) {
        if pose.connected {
            if let Some(info) = self.registry.mark_connected(pose.backend_tracker_id).await {
                self.broadcast_state(&info).await;
            }
            self.registry
                .touch_pose(pose.backend_tracker_id, pose.time_ns)
                .await;
        }

        let Some(index) = self
            .registry
            .index_for_backend_id(pose.backend_tracker_id)
            .await
        else {
            return;
        };

        if !self.registry.is_enabled_index(index).await {
            return;
        }

        if !pose.pose.is_valid() {
            debug!(index, "dropping invalid pose");
            return;
        }

        let group = self
            .registry
            .group_for_index(index)
            .await
            .unwrap_or_default();
        let tracker_id = self
            .registry
            .tracker_id_for_index(index)
            .await
            .unwrap_or_default();

        if let Some(status) = self
            .calibration
            .on_tracker_pose(&group, &tracker_id, &pose.pose, pose.time_ns)
            .await
        {
            let _ = self.events.send(HubEvent::CalibrationStatus(status));
        }

        let (calibrated, linear_velocity, angular_velocity) =
            match self.calibration.transform(&group).await {
                Some(transform) => (
                    transform.apply_pose(&pose.pose),
                    transform.rotate_vector(pose.linear_velocity),
                    transform.rotate_vector(pose.angular_velocity),
                ),
                None => (pose.pose, pose.linear_velocity, pose.angular_velocity),
            };

        let tracker_pose = TrackerPose {
            tracker_index: index,
            time_ns: pose.time_ns,
            pose: calibrated,
            linear_velocity,
            angular_velocity,
            battery: pose.battery,
            connected: pose.connected,
            enabled: pose.enabled,
        };

        let _ = self.events.send(HubEvent::TrackerPose(tracker_pose));
    }

    async fn handle_backend_state(&self, state: BackendTrackerState) {
        if let Some(info) = self
            .registry
            .update_state(state.backend_tracker_id, state.connected, state.battery)
            .await
        {
            self.broadcast_state(&info).await;
        }
    }

    async fn handle_backend_removed(&self, removed: BackendTrackerRemoved) {
        if let Some(info) = self
            .registry
            .mark_backend_tracker_disconnected(removed.backend_tracker_id)
            .await
        {
            self.broadcast_state(&info).await;
            self.broadcast_list().await;
        }
    }

    async fn handle_set_enabled(&self, request: SetEnabled) -> Option<ErrorPayload> {
        match self
            .registry
            .set_enabled(&request.id, request.enabled)
            .await
        {
            Some(info) => {
                if let Err(e) = self.state.set_enabled(&request.id, request.enabled).await {
                    warn!("could not persist enabled state for {}: {e:#}", request.id);
                }
                self.broadcast_state(&info).await;

                if let Some(tracker) = self.registry.get(&request.id).await {
                    self.send_backend_control(BackendControl {
                        source: tracker.source,
                        backend_tracker_id: tracker.backend_tracker_id,
                        enabled: Some(request.enabled),
                        ..Default::default()
                    })
                    .await;
                }
                None
            }
            None => {
                warn!("set_enabled for unknown tracker {}", request.id);
                Some(unknown_tracker(&request.id))
            }
        }
    }

    async fn handle_set_role(&self, request: SetRole) -> Option<ErrorPayload> {
        match self.registry.set_role(&request.id, &request.role).await {
            Some(info) => {
                if let Err(e) = self.state.set_role(&request.id, &request.role).await {
                    warn!("could not persist role for {}: {e:#}", request.id);
                }
                self.broadcast_state(&info).await;
                None
            }
            None => {
                warn!("set_role for unknown tracker {}", request.id);
                Some(unknown_tracker(&request.id))
            }
        }
    }

    async fn handle_set_power(&self, request: SetPower) -> Option<ErrorPayload> {
        let Some(tracker) = self.registry.get(&request.id).await else {
            return Some(unknown_tracker(&request.id));
        };

        let sender = self
            .backend_controls
            .read()
            .await
            .get(&tracker.source)
            .cloned();

        match sender {
            Some(sender) => {
                let control = BackendControl {
                    source: tracker.source,
                    backend_tracker_id: tracker.backend_tracker_id,
                    power: Some(request.power),
                    ..Default::default()
                };
                if sender.send(control).await.is_err() {
                    Some(ErrorPayload {
                        code: "not_supported".to_string(),
                        message: "backend control channel closed".to_string(),
                        fatal: false,
                    })
                } else {
                    None
                }
            }
            None => Some(ErrorPayload {
                code: "not_supported".to_string(),
                message: "tracker backend does not accept power commands".to_string(),
                fatal: false,
            }),
        }
    }

    async fn handle_calibrate(&self, request: Calibrate) -> CalibrationStatus {
        self.calibration.start(request).await
    }

    async fn send_backend_control(&self, control: BackendControl) {
        let source = control.source.clone();
        let sender = self.backend_controls.read().await.get(&source).cloned();
        if let Some(sender) = sender {
            if sender.send(control).await.is_err() {
                debug!("backend control channel closed for {source}");
            }
        } else {
            debug!("no backend control channel for {source}");
        }
    }

    async fn sweep_stale(self: Arc<Self>) {
        const TIMEOUT_NS: i64 = 1_000_000_000;
        loop {
            tokio::time::sleep(std::time::Duration::from_millis(500)).await;
            for info in self
                .registry
                .stale_trackers(monotonic_ns(), TIMEOUT_NS)
                .await
            {
                debug!(id = %info.id, "tracker pose timed out");
                self.broadcast_state(&info).await;
            }
        }
    }

    async fn broadcast_state(&self, info: &TrackerInfo) {
        let update = TrackerStateUpdate {
            index: info.index,
            id: Some(info.id.clone()),
            connected: Some(info.connected),
            enabled: Some(info.enabled),
            battery: info.battery,
            state: Some(if info.connected {
                "connected".to_string()
            } else {
                "disconnected".to_string()
            }),
            role: Some(info.role.clone()),
        };
        let _ = self.events.send(HubEvent::TrackerState(update));
    }

    async fn broadcast_list(&self) {
        let trackers = self.registry.list().await;
        let _ = self.events.send(HubEvent::TrackerList(trackers));
    }
}

async fn send_cbor<W, T>(
    writer: &mut W,
    message_type: MessageType,
    sequence: &mut u64,
    value: &T,
) -> anyhow::Result<()>
where
    W: AsyncWrite + Unpin,
    T: serde::Serialize,
{
    let payload = encode_cbor(value)?;
    write_frame(writer, &Frame::new(message_type, *sequence, payload)).await?;
    *sequence += 1;
    Ok(())
}

async fn send_binary<W: AsyncWrite + Unpin>(
    writer: &mut W,
    message_type: MessageType,
    sequence: &mut u64,
    payload: &[u8],
) -> anyhow::Result<()> {
    write_frame(
        writer,
        &Frame::new(message_type, *sequence, payload.to_vec()),
    )
    .await?;
    *sequence += 1;
    Ok(())
}

async fn send_error<W: AsyncWrite + Unpin>(
    writer: &mut W,
    code: &str,
    message: impl Into<String>,
    fatal: bool,
) -> anyhow::Result<()> {
    send_protocol_error(writer, MessageType::ERROR, code, message, fatal).await
}

async fn send_backend_error<W: AsyncWrite + Unpin>(
    writer: &mut W,
    code: &str,
    message: impl Into<String>,
    fatal: bool,
) -> anyhow::Result<()> {
    send_protocol_error(writer, MessageType::BACKEND_ERROR, code, message, fatal).await
}

async fn send_protocol_error<W: AsyncWrite + Unpin>(
    writer: &mut W,
    message_type: MessageType,
    code: &str,
    message: impl Into<String>,
    fatal: bool,
) -> anyhow::Result<()> {
    let error = ErrorPayload {
        code: code.to_string(),
        message: message.into(),
        fatal,
    };
    write_frame(writer, &Frame::new(message_type, 0, encode_cbor(&error)?)).await?;
    Ok(())
}

fn bind_socket(path: &Path) -> anyhow::Result<UnixListener> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)
            .with_context(|| format!("creating socket directory {}", parent.display()))?;
        let _ = std::fs::set_permissions(parent, std::fs::Permissions::from_mode(0o700));
    }

    match std::fs::remove_file(path) {
        Ok(()) => {}
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => {
            return Err(e).with_context(|| format!("removing stale socket {}", path.display()));
        }
    }

    let listener =
        UnixListener::bind(path).with_context(|| format!("binding socket {}", path.display()))?;
    std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600))
        .with_context(|| format!("setting socket permissions {}", path.display()))?;
    Ok(listener)
}

fn check_peer(stream: &UnixStream) -> anyhow::Result<()> {
    let credentials = stream.peer_cred().context("reading peer credentials")?;
    let uid = unsafe { libc::getuid() };
    if credentials.uid() != uid {
        return Err(anyhow!(
            "peer uid {} does not match server uid {}",
            credentials.uid(),
            uid
        ));
    }
    Ok(())
}

fn make_session_id() -> String {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    format!("{now:x}-{:x}", std::process::id())
}

fn monotonic_ns() -> i64 {
    let mut ts = libc::timespec {
        tv_sec: 0,
        tv_nsec: 0,
    };
    unsafe {
        libc::clock_gettime(libc::CLOCK_MONOTONIC, &mut ts);
    }
    ts.tv_sec * 1_000_000_000 + ts.tv_nsec
}

fn unknown_tracker(id: &str) -> ErrorPayload {
    ErrorPayload {
        code: "unknown_tracker".to_string(),
        message: format!("unknown tracker {id}"),
        fatal: false,
    }
}
