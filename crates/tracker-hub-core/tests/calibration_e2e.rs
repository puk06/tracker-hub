use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use glam::{EulerRot, Quat};
use tokio::net::UnixStream;
use tokio::sync::mpsc;
use tracker_hub_core::calibration::transform::Transform;
use tracker_hub_core::config::Config;
use tracker_hub_core::hub::Hub;
use tracker_hub_protocol::{
    BackendHello, BackendTrackerPose, BackendWelcome, Calibrate, CalibrationStatus, Frame, Hello,
    MessageType, ORIENTATION_TRACKED, ORIENTATION_VALID, POSITION_TRACKED, POSITION_VALID,
    ProtocolRange, REFERENCE_FLAG_HMD, ReferenceFrame, SourceInfo, TrackerAdded, TrackerList,
    TrackerPose, Welcome, decode_cbor, encode_cbor, read_frame, write_frame,
};

async fn wait_for_socket(path: &Path) {
    for _ in 0..200 {
        if path.exists() {
            return;
        }
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
    panic!("socket {} was not created", path.display());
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

fn truth() -> Transform {
    let rotation = Quat::from_euler(EulerRot::XYZ, 0.3, -0.15, 0.25);
    Transform {
        position: [0.4, 1.2, -0.3],
        orientation: [rotation.x, rotation.y, rotation.z, rotation.w],
    }
}

fn trajectory(i: usize) -> Transform {
    let t = i as f32 * 0.05;
    let rotation = Quat::from_euler(EulerRot::XYZ, t * 0.8, t * 0.3, t * 0.2);

    Transform {
        position: [(t * 0.5).sin() * 0.4, 1.0 + t * 0.02, (t * 0.5).cos() * 0.4],
        orientation: [rotation.x, rotation.y, rotation.z, rotation.w],
    }
}

fn pose(transform: Transform) -> tracker_hub_protocol::Pose {
    transform.to_pose(ORIENTATION_VALID | POSITION_VALID | ORIENTATION_TRACKED | POSITION_TRACKED)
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

#[tokio::test]
async fn calibration_through_hub() -> anyhow::Result<()> {
    let dir = tempfile::tempdir()?;
    let config = Config {
        runtime_dir: dir.path().to_path_buf(),
        consumer_socket: dir.path().join("consumer.sock"),
        backend_socket: dir.path().join("backend.sock"),
        state_path: dir.path().join("state.json"),
        calibrations_path: dir.path().join("calibrations.json"),
        log_level: "debug".to_string(),
        backends: vec![],
    };

    let hub = Arc::new(Hub::new(config.clone()).await?);
    let (shutdown_tx, shutdown_rx) = tokio::sync::oneshot::channel();
    let hub_task = tokio::spawn(hub.clone().run_until(async move {
        let _ = shutdown_rx.await;
    }));

    wait_for_socket(&config.consumer_socket).await;
    wait_for_socket(&config.backend_socket).await;

    // Backend connection.
    let backend = UnixStream::connect(&config.backend_socket).await?;
    let (mut backend_reader, mut backend_writer) = backend.into_split();
    let backend_hello = BackendHello {
        protocol: ProtocolRange::current(),
        backend: "calibration-test".to_string(),
        backend_version: "0.0.0".to_string(),
        sources: vec![SourceInfo {
            id: "cal:default".to_string(),
            kind: "test".to_string(),
            display_name: "Calibration Test".to_string(),
            space_fingerprint: None,
            capabilities: vec!["battery".to_string()],
        }],
    };
    let mut backend_sequence = 0;
    send_cbor(
        &mut backend_writer,
        MessageType::BACKEND_HELLO,
        &mut backend_sequence,
        &backend_hello,
    )
    .await?;
    let frame = read_frame(&mut backend_reader).await?;
    assert_eq!(frame.message_type, MessageType::BACKEND_WELCOME);
    let _: BackendWelcome = decode_cbor(&frame.payload)?;

    let added = TrackerAdded {
        source: "cal:default".to_string(),
        backend_tracker_id: 1,
        serial: Some("T".to_string()),
        name: "Calibration Tracker".to_string(),
        model: Some("Test".to_string()),
        battery: Some(90),
        capabilities: vec!["battery".to_string()],
    };
    send_cbor(
        &mut backend_writer,
        MessageType::TRACKER_ADDED,
        &mut backend_sequence,
        &added,
    )
    .await?;

    // Consumer connection.
    let consumer = UnixStream::connect(&config.consumer_socket).await?;
    let (mut consumer_reader, mut consumer_writer) = consumer.into_split();
    let hello = Hello {
        protocol: ProtocolRange::current(),
        client: "calibration-test".to_string(),
        client_version: "0.0.0".to_string(),
        slots: 8,
        reference_space: "hmd_origin".to_string(),
        clock: "monotonic".to_string(),
        poses: true,
        features: vec![],
    };
    let mut consumer_sequence = 0;
    send_cbor(
        &mut consumer_writer,
        MessageType::HELLO,
        &mut consumer_sequence,
        &hello,
    )
    .await?;

    let frame = read_frame(&mut consumer_reader).await?;
    assert_eq!(frame.message_type, MessageType::WELCOME);
    let _: Welcome = decode_cbor(&frame.payload)?;

    let frame = read_frame(&mut consumer_reader).await?;
    assert_eq!(frame.message_type, MessageType::TRACKER_LIST);
    let list: TrackerList = decode_cbor(&frame.payload)?;
    assert_eq!(list.trackers.len(), 1);
    assert_eq!(list.trackers[0].id, "cal:default/T");

    // Reader task: forward consumer frames to a channel so the socket never
    // blocks while the test is feeding samples.
    let (tx, mut rx) = mpsc::unbounded_channel();
    tokio::spawn(async move {
        while let Ok(frame) = read_frame(&mut consumer_reader).await {
            if tx.send(frame).is_err() {
                break;
            }
        }
    });

    let request = Calibrate {
        group: "cal:default".to_string(),
        tracker: "cal:default/T".to_string(),
        reference: "hmd".to_string(),
        mode: "one_shot".to_string(),
        samples: Some(200),
        reset: true,
    };
    send_cbor(
        &mut consumer_writer,
        MessageType::CALIBRATE,
        &mut consumer_sequence,
        &request,
    )
    .await?;

    let base = monotonic_ns();
    let truth = truth();

    for i in 0..200 {
        let time_ns = base + i as i64 * 10_000_000;
        let tracker = trajectory(i);
        let reference = truth.compose(&tracker);

        let mut frame = ReferenceFrame {
            time_ns,
            flags: REFERENCE_FLAG_HMD,
            ..Default::default()
        };
        frame.hmd = pose(reference);
        write_frame(
            &mut consumer_writer,
            &Frame::new(
                MessageType::REFERENCE_FRAME,
                consumer_sequence,
                frame.encode().to_vec(),
            ),
        )
        .await?;
        consumer_sequence += 1;

        // Give the Hub's consumer task time to store the reference frame
        // before the backend pose is paired with it.
        tokio::time::sleep(Duration::from_millis(5)).await;

        let tracker_pose = BackendTrackerPose {
            backend_tracker_id: 1,
            time_ns,
            pose: pose(tracker),
            linear_velocity: [0.0; 3],
            angular_velocity: [0.0; 3],
            battery: 90,
            connected: true,
            enabled: true,
        };
        write_frame(
            &mut backend_writer,
            &Frame::new(
                MessageType::BACKEND_TRACKER_POSE,
                backend_sequence,
                tracker_pose.encode().to_vec(),
            ),
        )
        .await?;
        backend_sequence += 1;

        tokio::time::sleep(Duration::from_millis(5)).await;
    }

    // Wait for the calibration to finish.
    let mut calibrated = None;
    let deadline = tokio::time::Instant::now() + Duration::from_secs(10);
    while tokio::time::Instant::now() < deadline {
        let frame = match tokio::time::timeout(Duration::from_millis(500), rx.recv()).await {
            Ok(Some(frame)) => frame,
            Ok(None) => break,
            Err(_) => continue,
        };
        if frame.message_type == MessageType::CALIBRATION_STATUS {
            let status: CalibrationStatus = decode_cbor(&frame.payload)?;
            if status.state != "calibrating" {
                calibrated = Some(status);
                break;
            }
        }
    }

    let status = calibrated.expect("calibration status");
    assert_eq!(status.state, "calibrated", "{status:?}");
    assert!(status.deviation_m < 0.05, "{status:?}");

    // Send a final pose and verify that the Hub applies the calibration.
    let final_time = base + 200 * 10_000_000;
    let final_tracker = trajectory(37);
    let tracker_pose = BackendTrackerPose {
        backend_tracker_id: 1,
        time_ns: final_time,
        pose: pose(final_tracker),
        linear_velocity: [0.0; 3],
        angular_velocity: [0.0; 3],
        battery: 90,
        connected: true,
        enabled: true,
    };
    write_frame(
        &mut backend_writer,
        &Frame::new(
            MessageType::BACKEND_TRACKER_POSE,
            backend_sequence,
            tracker_pose.encode().to_vec(),
        ),
    )
    .await?;

    let expected = truth.compose(&final_tracker);
    let deadline = tokio::time::Instant::now() + Duration::from_secs(5);
    let mut received = None;
    while tokio::time::Instant::now() < deadline {
        let frame = match tokio::time::timeout(Duration::from_millis(500), rx.recv()).await {
            Ok(Some(frame)) => frame,
            Ok(None) => break,
            Err(_) => continue,
        };
        if frame.message_type == MessageType::TRACKER_POSE {
            let pose = TrackerPose::decode(&frame.payload)?;
            if pose.time_ns == final_time {
                received = Some(pose);
                break;
            }
        }
    }

    let received = received.expect("final tracker pose");
    let error = Transform::from_pose(&received.pose).deviation(&expected);
    assert!(error.0 < 0.05, "position error {}", error.0);
    assert!(error.1 < 2.0, "angle error {}", error.1);

    let _ = shutdown_tx.send(());
    let _ = tokio::time::timeout(Duration::from_secs(2), hub_task).await;
    Ok(())
}
