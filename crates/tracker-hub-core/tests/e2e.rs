use std::path::Path;
use std::sync::Arc;
use std::time::Duration;
use tokio::net::UnixStream;
use tracker_hub_core::config::Config;
use tracker_hub_core::hub::Hub;
use tracker_hub_protocol::{
    ANGULAR_VELOCITY_VALID, BackendHello, BackendTrackerPose, BackendWelcome, Frame, Hello,
    LINEAR_VELOCITY_VALID, MessageType, ORIENTATION_TRACKED, ORIENTATION_VALID, POSITION_TRACKED,
    POSITION_VALID, Pose, ProtocolRange, SourceInfo, TrackerAdded, TrackerList, TrackerPose,
    Welcome, decode_cbor, encode_cbor, read_frame, write_frame,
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

#[tokio::test]
async fn backend_to_consumer_pose_flow() -> anyhow::Result<()> {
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

    // Connect the consumer first, so the test exercises the tracker-list
    // update path as well as the pose path.
    let consumer = UnixStream::connect(&config.consumer_socket).await?;
    let (mut consumer_reader, mut consumer_writer) = consumer.into_split();
    let hello = Hello {
        protocol: ProtocolRange::current(),
        client: "test-consumer".to_string(),
        client_version: "0.0.0".to_string(),
        slots: 8,
        reference_space: "hmd_origin".to_string(),
        clock: "monotonic".to_string(),
        poses: true,
        features: vec![],
    };
    let mut sequence = 0;
    send_cbor(
        &mut consumer_writer,
        MessageType::HELLO,
        &mut sequence,
        &hello,
    )
    .await?;

    let frame = read_frame(&mut consumer_reader).await?;
    assert_eq!(frame.message_type, MessageType::WELCOME);
    let welcome: Welcome = decode_cbor(&frame.payload)?;
    assert_eq!(welcome.tracker_count, 0);

    let frame = read_frame(&mut consumer_reader).await?;
    assert_eq!(frame.message_type, MessageType::TRACKER_LIST);
    let list: TrackerList = decode_cbor(&frame.payload)?;
    assert!(list.trackers.is_empty());

    // Connect the backend and add one tracker.
    let backend = UnixStream::connect(&config.backend_socket).await?;
    let (mut backend_reader, mut backend_writer) = backend.into_split();
    let backend_hello = BackendHello {
        protocol: ProtocolRange::current(),
        backend: "test-backend".to_string(),
        backend_version: "0.0.0".to_string(),
        sources: vec![SourceInfo {
            id: "test:default".to_string(),
            kind: "test".to_string(),
            display_name: "Test Source".to_string(),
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
        source: "test:default".to_string(),
        backend_tracker_id: 7,
        serial: Some("TEST1".to_string()),
        name: "Test Tracker".to_string(),
        model: Some("Test Model".to_string()),
        battery: Some(77),
        capabilities: vec!["battery".to_string()],
    };
    send_cbor(
        &mut backend_writer,
        MessageType::TRACKER_ADDED,
        &mut backend_sequence,
        &added,
    )
    .await?;

    let pose = BackendTrackerPose {
        backend_tracker_id: 7,
        time_ns: 123_456_789,
        pose: Pose {
            position: [1.0, 2.0, 3.0],
            orientation: [0.0, 0.0, 0.0, 1.0],
            relation_flags: ORIENTATION_VALID
                | POSITION_VALID
                | ORIENTATION_TRACKED
                | POSITION_TRACKED
                | LINEAR_VELOCITY_VALID
                | ANGULAR_VELOCITY_VALID,
        },
        linear_velocity: [0.1, 0.2, 0.3],
        angular_velocity: [0.4, 0.5, 0.6],
        battery: 77,
        connected: true,
        enabled: true,
    };
    let payload = pose.encode();
    write_frame(
        &mut backend_writer,
        &Frame::new(
            MessageType::BACKEND_TRACKER_POSE,
            backend_sequence,
            payload.to_vec(),
        ),
    )
    .await?;

    // The consumer should receive a tracker list update and then a pose.
    let mut saw_list = false;
    let mut saw_pose = false;
    for _ in 0..10 {
        let frame = tokio::time::timeout(Duration::from_secs(2), read_frame(&mut consumer_reader))
            .await??;

        match frame.message_type {
            MessageType::TRACKER_LIST => {
                let list: TrackerList = decode_cbor(&frame.payload)?;
                if list.trackers.len() == 1 {
                    assert_eq!(list.trackers[0].id, "test:default/TEST1");
                    assert_eq!(list.trackers[0].index, 0);
                    assert!(list.trackers[0].connected);
                    saw_list = true;
                }
            }
            MessageType::TRACKER_POSE => {
                let pose = TrackerPose::decode(&frame.payload)?;
                assert_eq!(pose.tracker_index, 0);
                assert_eq!(pose.time_ns, 123_456_789);
                assert_eq!(pose.pose.position, [1.0, 2.0, 3.0]);
                assert!(pose.pose.is_valid());
                saw_pose = true;
            }
            _ => {}
        }

        if saw_list && saw_pose {
            break;
        }
    }

    assert!(saw_list, "consumer did not receive the tracker list update");
    assert!(saw_pose, "consumer did not receive the tracker pose");

    let _ = shutdown_tx.send(());
    let _ = tokio::time::timeout(Duration::from_secs(2), hub_task).await;
    Ok(())
}
