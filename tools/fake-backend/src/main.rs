use anyhow::Context;
use clap::Parser;
use std::env;
use std::path::{Path, PathBuf};
use std::time::Duration;
use tokio::net::UnixStream;
use tracker_hub_protocol::{
    ANGULAR_VELOCITY_VALID, BackendControl, BackendHello, BackendTrackerPose, BackendTrackerState,
    BackendWelcome, Frame, LINEAR_VELOCITY_VALID, MessageType, ORIENTATION_TRACKED,
    ORIENTATION_VALID, POSITION_TRACKED, POSITION_VALID, Pose, ProtocolRange, SourceInfo,
    TrackerAdded, decode_cbor, encode_cbor, read_frame, write_frame,
};

#[derive(Debug, Parser)]
#[command(
    name = "fake-backend",
    version,
    about = "Synthetic Tracker Hub backend"
)]
struct Args {
    /// Backend socket path.
    #[arg(long)]
    socket: Option<PathBuf>,

    /// Runtime directory containing backend.sock.
    #[arg(long)]
    runtime_dir: Option<PathBuf>,

    /// Number of synthetic trackers.
    #[arg(long, default_value_t = 3)]
    trackers: u32,

    /// Pose update rate in Hz.
    #[arg(long, default_value_t = 50.0)]
    rate: f64,

    /// Source ID.
    #[arg(long, default_value = "fake:default")]
    source: String,
}

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    let args = Args::parse();
    let socket = resolve_socket(&args);
    let stream = connect_with_retry(&socket).await?;
    let (mut reader, mut writer) = stream.into_split();

    let hello = BackendHello {
        protocol: ProtocolRange::current(),
        backend: "fake-backend".to_string(),
        backend_version: env!("CARGO_PKG_VERSION").to_string(),
        sources: vec![SourceInfo {
            id: args.source.clone(),
            kind: "fake".to_string(),
            display_name: "Fake Tracker Source".to_string(),
            space_fingerprint: None,
            capabilities: vec!["battery".to_string(), "identify".to_string()],
        }],
    };

    let mut sequence = 0;
    send_cbor(
        &mut writer,
        MessageType::BACKEND_HELLO,
        &mut sequence,
        &hello,
    )
    .await?;

    let welcome: BackendWelcome = loop {
        let frame = read_frame(&mut reader).await?;
        if frame.message_type == MessageType::BACKEND_WELCOME {
            break decode_cbor(&frame.payload)?;
        }
    };
    eprintln!(
        "connected to tracker-hub session {} (protocol {})",
        welcome.session_id, welcome.protocol
    );

    let trackers = args.trackers.max(1);
    let mut enabled = vec![true; trackers as usize];
    let mut connected = vec![true; trackers as usize];

    for index in 0..trackers {
        let added = TrackerAdded {
            source: args.source.clone(),
            backend_tracker_id: index,
            serial: Some(format!("FAKE{index:03}")),
            name: format!("Fake Tracker {index}"),
            model: Some("Fake Tracker".to_string()),
            battery: Some(battery(index)),
            capabilities: vec!["battery".to_string(), "identify".to_string()],
        };
        send_cbor(
            &mut writer,
            MessageType::TRACKER_ADDED,
            &mut sequence,
            &added,
        )
        .await?;
    }

    eprintln!(
        "emitting {trackers} fake trackers from source {} at {:.0} Hz",
        args.source, args.rate
    );

    let start = tokio::time::Instant::now();
    let period = 1.0 / args.rate.max(1.0);
    let mut interval = tokio::time::interval(Duration::from_secs_f64(period));

    loop {
        tokio::select! {
            _ = interval.tick() => {
                let elapsed = start.elapsed().as_secs_f64();
                let now = monotonic_ns();

                for index in 0..trackers {
                    let angle = elapsed * 0.8 + index as f64 * 0.7;
                    let half = angle * 0.5;
                    let pose = Pose {
                        position: [
                            (angle.cos() * 0.6) as f32,
                            1.0 + index as f32 * 0.15,
                            (angle.sin() * 0.6 - 1.0) as f32,
                        ],
                        orientation: [0.0, half.sin() as f32, 0.0, half.cos() as f32],
                        relation_flags: ORIENTATION_VALID
                            | POSITION_VALID
                            | ORIENTATION_TRACKED
                            | POSITION_TRACKED
                            | LINEAR_VELOCITY_VALID
                            | ANGULAR_VELOCITY_VALID,
                    };

                    let tracker_pose = BackendTrackerPose {
                        backend_tracker_id: index,
                        time_ns: now,
                        pose,
                        linear_velocity: [
                            (-angle.sin() * 0.48) as f32,
                            0.0,
                            (angle.cos() * 0.48) as f32,
                        ],
                        angular_velocity: [0.0, 0.4, 0.0],
                        battery: battery(index),
                        connected: connected[index as usize],
                        enabled: enabled[index as usize],
                    };

                    send_binary(
                        &mut writer,
                        MessageType::BACKEND_TRACKER_POSE,
                        &mut sequence,
                        &tracker_pose.encode(),
                    )
                    .await?;
                }
            }
            frame = read_frame(&mut reader) => {
                let frame = match frame {
                    Ok(frame) => frame,
                    Err(tracker_hub_protocol::Error::Disconnected) => break,
                    Err(e) => return Err(e.into()),
                };

                match frame.message_type {
                    MessageType::BACKEND_CONTROL => {
                        let control: BackendControl = decode_cbor(&frame.payload)?;
                        let index = control.backend_tracker_id as usize;
                        if index >= enabled.len() {
                            continue;
                        }

                        if let Some(value) = control.enabled {
                            enabled[index] = value;
                            eprintln!("tracker {index}: enabled={value}");
                            send_state(&mut writer, &mut sequence, &args.source, index as u32, connected[index], battery(index as u32)).await?;
                        }
                        if let Some(power) = control.power {
                            let on = power != "off";
                            enabled[index] = on;
                            connected[index] = on;
                            eprintln!("tracker {index}: power={power}");
                            send_state(&mut writer, &mut sequence, &args.source, index as u32, on, battery(index as u32)).await?;
                        }
                        if let Some(duration) = control.identify {
                            eprintln!("tracker {index}: identify for {duration} ms");
                        }
                        if control.pair == Some(true) {
                            eprintln!("tracker {index}: pair (fake backend does nothing)");
                        }
                    }
                    MessageType::BACKEND_SHUTDOWN | MessageType::BACKEND_BYE => break,
                    other => eprintln!("ignoring message {other}"),
                }
            }
            _ = tokio::signal::ctrl_c() => break,
        }
    }

    eprintln!("fake backend stopping");
    Ok(())
}

async fn send_state<W>(
    writer: &mut W,
    sequence: &mut u64,
    source: &str,
    tracker_id: u32,
    connected: bool,
    battery: u8,
) -> anyhow::Result<()>
where
    W: tokio::io::AsyncWrite + Unpin,
{
    let state = BackendTrackerState {
        source: source.to_string(),
        backend_tracker_id: tracker_id,
        connected,
        battery: Some(battery),
        state: Some(if connected {
            "connected".to_string()
        } else {
            "disconnected".to_string()
        }),
    };
    send_cbor(writer, MessageType::BACKEND_TRACKER_STATE, sequence, &state).await
}

fn battery(index: u32) -> u8 {
    90u8.saturating_sub((index * 5) as u8)
}

fn resolve_socket(args: &Args) -> PathBuf {
    if let Some(socket) = &args.socket {
        return socket.clone();
    }
    if let Ok(socket) = env::var("TRACKER_HUB_BACKEND_SOCKET") {
        return PathBuf::from(socket);
    }

    let runtime_dir = args
        .runtime_dir
        .clone()
        .or_else(|| env::var_os("TRACKER_HUB_RUNTIME_DIR").map(PathBuf::from))
        .or_else(|| {
            env::var_os("XDG_RUNTIME_DIR").map(|dir| PathBuf::from(dir).join("tracker-hub"))
        })
        .unwrap_or_else(|| {
            let uid = unsafe { libc::getuid() };
            env::temp_dir().join(format!("tracker-hub-{uid}"))
        });

    runtime_dir.join("backend.sock")
}

async fn connect_with_retry(path: &Path) -> anyhow::Result<UnixStream> {
    let deadline = tokio::time::Instant::now() + Duration::from_secs(10);
    loop {
        match UnixStream::connect(path).await {
            Ok(stream) => return Ok(stream),
            Err(e) if tokio::time::Instant::now() < deadline => {
                eprintln!("waiting for tracker-hub at {}: {e}", path.display());
                tokio::time::sleep(Duration::from_millis(200)).await;
            }
            Err(e) => {
                return Err(e).with_context(|| format!("connecting to {}", path.display()));
            }
        }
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

async fn send_binary<W: tokio::io::AsyncWrite + Unpin>(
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
