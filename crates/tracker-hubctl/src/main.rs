use anyhow::Context;
use clap::{Parser, Subcommand};
use std::collections::HashMap;
use std::env;
use std::path::PathBuf;
use std::time::Duration;
use tokio::net::UnixStream;
use tracker_hub_protocol::{
    Calibrate, CalibrationStatus, CancelCalibration, ErrorPayload, Frame, Hello, MessageType,
    ProtocolRange, SetEnabled, SetPower, SetRole, TrackerList, TrackerPose, TrackerStateUpdate,
    Welcome, decode_cbor, encode_cbor, read_frame, write_frame,
};

mod dashboard;
mod settings;

#[derive(Debug, Parser)]
#[command(
    name = "tracker-hubctl",
    version,
    about = "Tracker Hub command line client"
)]
struct Args {
    /// Consumer socket path.
    #[arg(long)]
    socket: Option<PathBuf>,

    /// Runtime directory containing consumer.sock.
    #[arg(long)]
    runtime_dir: Option<PathBuf>,

    #[command(subcommand)]
    command: Command,
}

#[derive(Debug, Subcommand)]
enum Command {
    /// Show the server and tracker summary.
    Status,
    /// List trackers.
    List,
    /// Enable or disable a tracker.
    SetEnabled {
        id: String,
        #[arg(action = clap::ArgAction::Set)]
        enabled: bool,
    },
    /// Set a tracker role.
    SetRole { id: String, role: String },
    /// Request a hardware power change.
    SetPower { id: String, power: String },
    /// Print live calibrated tracker poses.
    Poses {
        /// How long to listen for poses.
        #[arg(long, default_value_t = 5)]
        seconds: u64,
        /// Time between pose summaries, in milliseconds.
        #[arg(long, default_value_t = 1000)]
        interval_ms: u64,
    },
    /// Open the interactive terminal dashboard.
    Dashboard,
    /// Start a calibration.
    Calibrate {
        group: String,
        tracker: String,
        #[arg(
            long,
            default_value = "hmd",
            help = "Reference device: hmd, left_controller (left), or right_controller (right)"
        )]
        reference: String,
        #[arg(
            long,
            default_value = "one_shot",
            help = "one_shot, continuous, or translation_only"
        )]
        mode: String,
        #[arg(long, help = "Number of samples for one-shot calibration")]
        samples: Option<u32>,
    },
    /// Cancel a calibration.
    Cancel { group: String },
}

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    let args = Args::parse();
    let socket = resolve_socket(&args);

    let stream = UnixStream::connect(&socket)
        .await
        .with_context(|| format!("connecting to {}", socket.display()))?;
    let (mut reader, mut writer) = stream.into_split();

    let wants_poses = matches!(&args.command, Command::Poses { .. } | Command::Dashboard);
    let features = if matches!(&args.command, Command::Dashboard) {
        vec!["reference_frames".to_string()]
    } else {
        Vec::new()
    };
    let hello = Hello {
        protocol: ProtocolRange::current(),
        client: "tracker-hubctl".to_string(),
        client_version: env!("CARGO_PKG_VERSION").to_string(),
        slots: 0,
        reference_space: "hmd_origin".to_string(),
        clock: "monotonic".to_string(),
        poses: wants_poses,
        features,
    };
    let mut sequence = 0;
    send_cbor(&mut writer, MessageType::HELLO, &mut sequence, &hello).await?;

    let welcome: Welcome = decode_expected(&mut reader, MessageType::WELCOME).await?;
    let trackers: TrackerList = decode_expected(&mut reader, MessageType::TRACKER_LIST).await?;

    match args.command {
        Command::Status => {
            println!(
                "Tracker Hub {} (protocol {}, session {})",
                welcome.server_version, welcome.protocol, welcome.session_id
            );
            println!("trackers: {}", trackers.trackers.len());
            print_trackers(&trackers);

            for status in read_calibrations(&mut reader, Duration::from_millis(300)).await {
                println!(
                    "calibration {}: {} ({:.0}%, {}/{}) {:.2} cm, {:.1} deg - {}",
                    status.group,
                    status.state,
                    status.progress * 100.0,
                    status.samples,
                    status.required,
                    status.deviation_m * 100.0,
                    status.deviation_deg,
                    status.message
                );
            }
        }
        Command::List => {
            print_trackers(&trackers);
        }
        Command::SetEnabled { id, enabled } => {
            let request = SetEnabled {
                id: id.clone(),
                enabled,
            };
            send_cbor(
                &mut writer,
                MessageType::SET_ENABLED,
                &mut sequence,
                &request,
            )
            .await?;
            wait_for_state(&mut reader, &id).await?;
        }
        Command::SetRole { id, role } => {
            let request = SetRole {
                id: id.clone(),
                role: role.clone(),
            };
            send_cbor(&mut writer, MessageType::SET_ROLE, &mut sequence, &request).await?;
            wait_for_state(&mut reader, &id).await?;
        }
        Command::SetPower { id, power } => {
            let request = SetPower {
                id: id.clone(),
                power,
            };
            send_cbor(&mut writer, MessageType::SET_POWER, &mut sequence, &request).await?;
            match tokio::time::timeout(Duration::from_millis(500), read_frame(&mut reader)).await {
                Ok(Ok(frame)) if frame.message_type == MessageType::ERROR => {
                    let error: ErrorPayload = decode_cbor(&frame.payload)?;
                    anyhow::bail!("{}: {}", error.code, error.message);
                }
                Ok(Ok(_)) => println!("power command sent for {id}"),
                Ok(Err(e)) => return Err(e.into()),
                Err(_) => println!("power command sent for {id}"),
            }
        }
        Command::Poses {
            seconds,
            interval_ms,
        } => {
            let deadline = tokio::time::Instant::now() + Duration::from_secs(seconds);
            let interval = Duration::from_millis(interval_ms.max(100));
            let mut next_print = tokio::time::Instant::now();
            let mut latest: HashMap<u16, TrackerPose> = HashMap::new();

            while tokio::time::Instant::now() < deadline {
                let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
                let wait = remaining
                    .min(next_print.saturating_duration_since(tokio::time::Instant::now()));

                match tokio::time::timeout(wait, read_frame(&mut reader)).await {
                    Ok(Ok(frame)) if frame.message_type == MessageType::TRACKER_POSE => {
                        if let Ok(pose) = TrackerPose::decode(&frame.payload) {
                            latest.insert(pose.tracker_index, pose);
                        }
                    }
                    Ok(Ok(_)) => {}
                    Ok(Err(e)) => return Err(e.into()),
                    Err(_) => {}
                }

                if tokio::time::Instant::now() >= next_print {
                    print_poses(&trackers, &latest);
                    next_print += interval;
                    if next_print <= tokio::time::Instant::now() {
                        next_print = tokio::time::Instant::now() + interval;
                    }
                }
            }
        }
        Command::Dashboard => {
            dashboard::run(welcome, trackers, reader, writer).await?;
        }
        Command::Calibrate {
            group,
            tracker,
            reference,
            mode,
            samples,
        } => {
            let samples = match samples {
                Some(value) => {
                    let value = value.clamp(50, 5000);
                    settings::save_samples(value);
                    Some(value)
                }
                None => Some(settings::load_samples()),
            };
            let request = Calibrate {
                group,
                tracker,
                reference,
                mode,
                samples,
                reset: false,
            };
            let continuous = request.mode == "continuous";

            // The server sends existing calibration statuses right after the
            // tracker list. Drain them so the first status we read is the
            // response to this request.
            let _ = read_calibrations(&mut reader, Duration::from_millis(100)).await;

            send_cbor(&mut writer, MessageType::CALIBRATE, &mut sequence, &request).await?;

            loop {
                let status: CalibrationStatus = match tokio::time::timeout(
                    Duration::from_secs(60),
                    decode_expected(&mut reader, MessageType::CALIBRATION_STATUS),
                )
                .await
                {
                    Ok(result) => result?,
                    Err(_) => {
                        anyhow::bail!("timed out waiting for calibration status");
                    }
                };

                println!(
                    "{}: {} ({:.0}%, {}/{}) {:.2} cm, {:.1} deg - {}",
                    status.group,
                    status.state,
                    status.progress * 100.0,
                    status.samples,
                    status.required,
                    status.deviation_m * 100.0,
                    status.deviation_deg,
                    status.message
                );

                if status.state != "calibrating" || continuous {
                    break;
                }
            }
        }
        Command::Cancel { group } => {
            let request = CancelCalibration { group };
            let _ = read_calibrations(&mut reader, Duration::from_millis(100)).await;
            send_cbor(
                &mut writer,
                MessageType::CANCEL_CALIBRATION,
                &mut sequence,
                &request,
            )
            .await?;

            let status: CalibrationStatus = match tokio::time::timeout(
                Duration::from_secs(10),
                decode_expected(&mut reader, MessageType::CALIBRATION_STATUS),
            )
            .await
            {
                Ok(result) => result?,
                Err(_) => anyhow::bail!("timed out waiting for calibration status"),
            };

            println!("{}: {} - {}", status.group, status.state, status.message);
        }
    }

    Ok(())
}

fn resolve_socket(args: &Args) -> PathBuf {
    if let Some(socket) = &args.socket {
        return socket.clone();
    }
    if let Ok(socket) = env::var("TRACKER_HUB_CONSUMER_SOCKET") {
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

    runtime_dir.join("consumer.sock")
}

fn print_poses(list: &TrackerList, poses: &HashMap<u16, TrackerPose>) {
    if poses.is_empty() {
        println!("no tracker poses");
        return;
    }

    println!(
        "{:>5}  {:<34}  {:>9} {:>9} {:>9}",
        "INDEX", "ID", "X", "Y", "Z"
    );

    let mut indexes: Vec<u16> = poses.keys().copied().collect();
    indexes.sort_unstable();
    for index in indexes {
        let pose = &poses[&index];
        let id = list
            .trackers
            .iter()
            .find(|tracker| tracker.index == index)
            .map(|tracker| tracker.id.as_str())
            .unwrap_or("?");
        println!(
            "{:>5}  {:<34}  {:>9.3} {:>9.3} {:>9.3}",
            index, id, pose.pose.position[0], pose.pose.position[1], pose.pose.position[2]
        );
    }
}

fn print_trackers(list: &TrackerList) {
    if list.trackers.is_empty() {
        println!("no trackers");
        return;
    }

    println!(
        "{:>5}  {:<12}  {:<3}  {:<14}  {:<4}  {:<16}  ID",
        "INDEX", "STATE", "ON", "ROLE", "BAT", "SOURCE"
    );
    for tracker in &list.trackers {
        println!(
            "{:>5}  {:<12}  {:<3}  {:<14}  {:<4}  {:<16}  {}",
            tracker.index,
            if tracker.connected {
                "connected"
            } else {
                "disconnected"
            },
            if tracker.enabled { "yes" } else { "no" },
            tracker.role,
            tracker
                .battery
                .map(|battery| battery.to_string())
                .unwrap_or_else(|| "-".to_string()),
            tracker.source,
            tracker.id
        );
    }
}

pub(crate) async fn send_cbor<W, T>(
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

async fn decode_expected<T: serde::de::DeserializeOwned>(
    reader: &mut tokio::net::unix::OwnedReadHalf,
    expected: MessageType,
) -> anyhow::Result<T> {
    loop {
        let frame = read_frame(reader).await?;
        if frame.message_type == MessageType::ERROR {
            let error: ErrorPayload = decode_cbor(&frame.payload)?;
            anyhow::bail!("{}: {}", error.code, error.message);
        }
        if frame.message_type == expected {
            return Ok(decode_cbor(&frame.payload)?);
        }
    }
}

async fn read_calibrations(
    reader: &mut tokio::net::unix::OwnedReadHalf,
    window: Duration,
) -> Vec<CalibrationStatus> {
    let deadline = tokio::time::Instant::now() + window;
    let mut statuses = Vec::new();

    loop {
        let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
        if remaining.is_zero() {
            break;
        }

        match tokio::time::timeout(remaining, read_frame(reader)).await {
            Ok(Ok(frame)) if frame.message_type == MessageType::CALIBRATION_STATUS => {
                if let Ok(status) = decode_cbor::<CalibrationStatus>(&frame.payload) {
                    statuses.push(status);
                }
            }
            Ok(Ok(_)) => {}
            _ => break,
        }
    }

    statuses
}

async fn wait_for_state(
    reader: &mut tokio::net::unix::OwnedReadHalf,
    id: &str,
) -> anyhow::Result<()> {
    let deadline = tokio::time::Instant::now() + Duration::from_secs(2);
    loop {
        let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
        if remaining.is_zero() {
            anyhow::bail!("timed out waiting for tracker state");
        }

        let frame = tokio::time::timeout(remaining, read_frame(reader)).await??;
        match frame.message_type {
            MessageType::ERROR => {
                let error: ErrorPayload = decode_cbor(&frame.payload)?;
                anyhow::bail!("{}: {}", error.code, error.message);
            }
            MessageType::TRACKER_STATE => {
                let update: TrackerStateUpdate = decode_cbor(&frame.payload)?;
                let matches = update
                    .id
                    .as_deref()
                    .map(|value| value == id)
                    .unwrap_or(true);
                if matches {
                    println!(
                        "{}: connected={:?} enabled={:?} role={:?} battery={:?}",
                        id, update.connected, update.enabled, update.role, update.battery
                    );
                    return Ok(());
                }
            }
            MessageType::TRACKER_LIST => {
                // Ignore unrelated refreshes.
            }
            _ => {}
        }
    }
}
