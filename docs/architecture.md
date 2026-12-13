# Architecture

This document describes the components, data model, lifecycle, and failure
handling of Tracker Hub. It is the top-level design reference.

- [1. Context](#1-context)
- [2. Components](#2-components)
- [3. Process model](#3-process-model)
- [4. Data model](#4-data-model)
- [5. Data flow](#5-data-flow)
- [6. Lifecycle](#6-lifecycle)
- [7. Failure handling](#7-failure-handling)
- [8. Security](#8-security)
- [9. Configuration and persistence](#9-configuration-and-persistence)
- [10. Threading model](#10-threading-model)
- [11. Testing strategy](#11-testing-strategy)
- [12. Open questions](#12-open-questions)

## 1. Context

WiVRn is a Monado-based OpenXR runtime. Its device list (`static_xdevs`) is
fixed for the lifetime of a session, and applications enumerate generic
trackers through the `XR_MNDX_xdev_space` extension. xrizer consumes those
xdevs and exposes them to SteamVR as generic trackers.

Tracker Hub is a separate user daemon that:

- starts and supervises tracker backends,
- receives native-frame tracker poses,
- maintains tracker identity, roles, connection state, and enable/power
  policy,
- calibrates each tracker group into the WiVRn reference frame,
- streams the resulting poses to WiVRn over a local socket.

WiVRn remains responsible for the HMD, controllers, compositor, and OpenXR
session. It provides Tracker Hub with the reference poses needed for
calibration.

## 2. Components

### 2.1 Tracker Hub core

The core is a single-user daemon. It has no dependency on the HTC SDK, on
OpenXR, or on Monado.

Responsibilities:

- Accept backend registrations and tracker events.
- Assign globally stable tracker IDs.
- Maintain the tracker registry and per-tracker state.
- Supervise backend processes (start, restart, stop).
- Run calibration groups and persist their transforms.
- Serve consumer connections (WiVRn, `tracker-hubctl`, future consumers).
- Expose control operations: enable, disable, power, pair, set role,
  calibrate, cancel calibration.
- Persist configuration, tracker preferences, and calibrations.

Non-responsibilities:

- Talking to tracker hardware directly (that is a backend).
- Rendering or compositing.
- HMD/controller tracking.
- Full-body IK.

### 2.2 Backends

A backend is a separate process that owns one tracker technology. It:

- connects to the core's backend socket,
- declares one or more **sources** (native spaces),
- emits `tracker_added`, `tracker_pose`, `tracker_state`, and
  `tracker_removed` events,
- accepts control operations it supports (`set_enabled`, `set_power`, `pair`,
  `identify`),
- converts its native poses to OpenXR conventions and `CLOCK_MONOTONIC`
  nanoseconds before sending.

Backends do **not** calibrate. They do not know about WiVRn, HMD origins, or
other tracker technologies.

The first backend is `tracker-hub-vut`, which wraps the HTC Ultimate Tracker
SDK. It is a separate project because of the SDK license and VIVE Hub
exclusivity.

### 2.3 Consumers

A consumer reads tracker state and poses from the core. The first consumer is
the WiVRn adapter.

A consumer:

- connects to the core's consumer socket,
- sends `hello` with its slot budget, reference space, and clock,
- receives `tracker_list`, `tracker_pose`, `tracker_state`, and calibration
  status,
- sends `reference_frame` with HMD and controller poses,
- sends control operations such as `set_enabled` and `calibrate`.

`tracker-hubctl` is a second consumer used for setup and diagnostics. It does
not need pose streaming.

### 2.4 WiVRn adapter

The WiVRn adapter is a small module inside the local WiVRn fork. It:

- opens a fixed pool of generic tracker devices at session start,
- connects to Tracker Hub,
- maps Hub tracker indices to those devices,
- forwards HMD/controller reference poses,
- forwards dashboard enable/disable requests,
- merges Hub tracker state into the existing dashboard tracker list.

It does not contain any VUT-specific code.

### 2.5 xrizer

xrizer is not part of Tracker Hub, but the local xrizer build needs small
changes so that:

- generic trackers appear and disappear as Hub slots become active,
- disabled or disconnected trackers do not remain visible as connected,
- Hub role metadata can be reflected to SteamVR where possible.

See [`xrizer-integration.md`](xrizer-integration.md).

## 3. Process model

```text
systemd --user
├── tracker-hub.service
│   ├── tracker-hub-vut        (spawned and supervised)
│   └── future backends
├── wivrn-server               (local build)
└── xrizer                     (loaded by the game / SteamVR)
```

### 3.1 Why a daemon

- **Crash isolation.** A VUT SDK crash does not take down WiVRn.
- **Independent lifetime.** Trackers can stay powered and managed while WiVRn
  is not running.
- **Vendor isolation.** The HTC SDK lives only in the VUT backend.
- **Multiple consumers.** A future VMC/OSC output or a diagnostics tool can
  read the same data.
- **Language freedom.** A backend can be C++, Rust, Python, or anything that
  speaks the protocol.

### 3.2 Sockets

All sockets live under `${XDG_RUNTIME_DIR}/tracker-hub/`:

| Socket | Direction | Purpose |
| --- | --- | --- |
| `consumer.sock` | consumers → core | tracker output and control |
| `backend.sock` | backends → core | tracker input and backend control |

Both are `SOCK_STREAM` with length-prefixed protocol frames (see
[`protocol.md`](protocol.md)). The directory is mode `0700`, sockets are mode
`0600`, and peers are checked with `SO_PEERCRED`.

### 3.3 Backend supervision

The core starts enabled backends from configuration and supervises them:

- Restart with exponential backoff (1 s, 2 s, 4 s, capped at 30 s).
- A backend that runs for at least 30 seconds resets the backoff.
- A backend with `restart = false` is not restarted.
- On core shutdown, the backend receives SIGTERM and is killed after a
  five-second grace period.
- Backend stdout/stderr is inherited and appears in the core's log or the
  systemd journal.
- A backend that crashes marks all of its trackers disconnected; a restart
  reconnects and resends tracker metadata.

A backend can also be run manually for development. The core accepts any
process that connects to `backend.sock` and presents the expected handshake.
The core sets `TRACKER_HUB_BACKEND_SOCKET` and `TRACKER_HUB_BACKEND_NAME` in
the child environment.

## 4. Data model

### 4.1 Source (native space)

A source is a tracker acquisition context with its own native coordinate
frame.

```text
Source {
  id                 // stable, e.g. "vut:default", "lighthouse:lh0"
  backend_id         // which backend process owns it
  kind               // "vut", "lighthouse", "slimevr", ...
  display_name
  space_fingerprint  // optional; changes when the native map is recreated
  capabilities       // power, pair, battery, identify, ...
  state              // starting, running, error
}
```

All trackers from one source share one native space and therefore one
calibration group by default.

### 4.2 Tracker

```text
Tracker {
  id                 // globally stable: "<source-id>/<serial>"
  index              // session-local u16 used in pose messages
  source_id
  serial             // hardware serial if available
  backend_tracker_id // backend-local id
  name
  model
  role               // none, hip, chest, left_foot, ...
  state              // disconnected, connecting, connected, error
  enabled            // user policy
  power              // on, off, unknown, unsupported
  battery
  last_pose
  last_update_ns
  capabilities
}
```

The stable ID is persisted. If a tracker has no serial, the backend must
provide a stable per-device identifier (for example a hardware address) in
`backend_tracker_id`; the core falls back to that.

### 4.3 Calibration group

```text
CalibrationGroup {
  id                 // "<source-kind>:<space>"
  source_id
  mode               // none, one_shot, continuous
  state              // uncalibrated, calibrating, calibrated, degraded
  transform          // native -> reference frame
  reference          // hmd, left_controller, right_controller
  calibration_tracker
  deviation_m
  deviation_deg
  space_fingerprint
  updated_at
}
```

See [`calibration.md`](calibration.md).

### 4.4 Roles

Roles are metadata, not calibration data. They are persisted per tracker ID.

```text
TrackerRole =
  none | hip | waist | chest | left_foot | right_foot |
  left_knee | right_knee | left_elbow | right_elbow |
  left_shoulder | right_shoulder | camera | prop | custom(String)
```

The role is passed to WiVRn and can be used by xrizer or a future VMC output.

## 5. Data flow

### 5.1 Pose path

```text
backend hardware
      │
      ▼
backend converts to OpenXR conventions + CLOCK_MONOTONIC
      │  tracker_pose { index, time_ns, pose, velocity, flags }
      ▼
core: reject stale/invalid samples, store latest pose
      │
      ▼
calibration group: apply T_native→reference
      │
      ▼
consumer: tracker_pose { index, time_ns, pose, velocity, flags }
      │
      ▼
WiVRn: tracker_pose_list.update_tracking(...)
      │
      ▼
Monado space overseer → xrizer → SteamVR → application
```

### 5.2 Reference path

```text
WiVRn worker/compositor thread
      │  reference_frame { time_ns, hmd, left, right }
      ▼
core: ring buffer of reference frames
      │
      ▼
calibration task pairs tracker samples with reference frames
```

The reference frame is the WiVRn **HMD tracking origin** in v1. That is the
same origin used by `wivrn_generic_tracker`, so WiVRn can attach Hub trackers
to the HMD's `xrt_tracking_origin` without a dedicated origin or a Monado
tracking-origin offset.

### 5.3 Control path

```text
WiVRn dashboard
      │ D-Bus SetTrackerEnabled
      ▼
WiVRn server
      │ set_enabled { id, enabled }
      ▼
core → backend (optional hardware action)
      │
      ▼
tracker_state → WiVRn → dashboard
```

`tracker-hubctl` uses the same consumer socket for calibration, roles, and
diagnostics.

## 6. Lifecycle

### 6.1 Startup

1. Core loads configuration, persisted tracker preferences, and saved
   calibrations.
2. Core creates `consumer.sock` and `backend.sock`.
3. Core starts enabled backends.
4. Backends register sources and trackers.
5. Core loads saved calibration transforms and marks groups `calibrated` or
   `degraded` based on fingerprints.

### 6.2 WiVRn session start

1. WiVRn creates its fixed tracker pool (default 0 in WiVRn so the feature is
   opt-in; 8 is a good starting value).
2. WiVRn connects to `consumer.sock` and sends `hello` with its slot budget.
3. Core replies with `welcome` and `tracker_list`.
4. WiVRn maps Hub indices to slots and updates xdev names/serials.
5. WiVRn starts sending `reference_frame` messages.
6. Core streams poses for enabled and connected trackers.

### 6.3 Hotplug

- A backend emits `tracker_added`; the core assigns a stable ID and a
  session-local index.
- If a free slot exists, WiVRn maps it and updates the xdev metadata.
- A backend emits `tracker_removed` or `tracker_state`; the core marks the
  tracker disconnected and stops emitting poses.
- The slot remains allocated until the session ends, so a reconnecting
  tracker can reuse it.

### 6.4 WiVRn session end

1. WiVRn sends `bye` and closes the socket.
2. Core stops emitting poses to that consumer.
3. Backends keep running according to configuration.
4. Optionally, the core powers off trackers after a grace period.

### 6.5 Shutdown

1. Core sends `shutdown` to backends.
2. Backends stop hardware access and exit.
3. Core releases sockets and saves state.

## 7. Failure handling

| Failure | Behavior |
| --- | --- |
| Backend crashes | Core restarts with backoff; its trackers become disconnected; other backends continue. |
| Tracker disconnects | Backend emits state; core marks disconnected; slot stays; xrizer sees invalid pose. |
| Tracker stops updating | Core marks stale after a timeout (default 1 s) and emits disconnected state. |
| Consumer disconnects | Core stops output for that consumer; backends continue. |
| Core crashes | WiVRn marks all Hub trackers disconnected and reconnects; slots remain. |
| HMD origin resets | Core detects a reference discontinuity; groups become `degraded` and may auto-recalibrate or require user action. |
| VUT map changes | Backend reports a new `space_fingerprint`; saved calibration is invalidated. |
| VIVE Hub is running | VUT backend fails to acquire the dongle; core reports an error and retries when configured. |

## 8. Security

- The daemon runs as the logged-in user, never as root.
- Sockets are created in `$XDG_RUNTIME_DIR` with mode `0600`.
- The socket directory is mode `0700`.
- The core checks `SO_PEERCRED` and rejects peers with a different UID.
- No network listener is opened in v1.
- Backend processes are spawned by the core with a minimal environment.
- The VUT backend must document that the HTC SDK and VIVE Hub need exclusive
  access to the tracker dongle.

## 9. Configuration and persistence

### 9.1 Configuration

`$XDG_CONFIG_HOME/tracker-hub/config.toml` is loaded automatically when the
daemon starts without `--config`. A different file can be selected with
`--config`.

```toml
[hub]
consumer_socket = "consumer.sock"
backend_socket = "backend.sock"
log_level = "info"

[backends.vut]
enabled = true
exec = "/usr/lib/tracker-hub/tracker-hub-vut"
args = []
restart = true
```

`runtime_dir`, `state_path`, and `calibrations_path` are optional. A bare
`exec` name is resolved through `PATH`; an `exec` containing `/` is resolved
relative to the configuration file unless it is absolute.

An example systemd user unit is provided in
`packaging/systemd/tracker-hub.service`.

### 9.2 State

`$XDG_STATE_HOME/tracker-hub/state.json`:

```json
{
  "trackers": {
    "vut:default/ABC123": {
      "enabled": true,
      "role": "left_foot",
      "slot_preference": 2
    }
  }
}
```

### 9.3 Calibration

`$XDG_CONFIG_HOME/tracker-hub/calibrations.json`:

```json
{
  "version": 1,
  "groups": {
    "vut:default": {
      "mode": "one_shot",
      "reference": "hmd",
      "calibration_tracker": "vut:default/ABC123",
      "space_fingerprint": "map-2026-12-13",
      "transform": {
        "position": [0.0, 0.0, 0.0],
        "orientation": [0.0, 0.0, 0.0, 1.0]
      },
      "updated_at": "2026-12-13T12:00:00Z"
    }
  }
}
```

## 10. Threading model

The reference implementation uses Rust with `tokio` for socket I/O:

- **Consumer listener**: accepts consumers and spawns one task per connection.
- **Backend listener**: accepts backends and spawns one task per connection.
- **Registry**: a `tokio::sync::RwLock` around the tracker map and index
  assignments.
- **Events**: a `tokio::sync::broadcast` channel distributes tracker lists,
  state updates, poses, and calibration status to consumers.
- **Backend control**: one `mpsc` channel per backend connection carries
  enable, power, pair, and identify requests.
- **Calibration manager**: a reference ring buffer, one-shot and continuous
  solvers, and persisted group state. The one-shot solver runs on
  `spawn_blocking` so the async runtime stays responsive.
- **Persistence**: state is written atomically (temporary file plus rename).

The current phase uses a single registry lock and a bounded broadcast channel.
Poses are dropped for a lagging consumer, which then receives a fresh tracker
list. If profiling shows contention, the registry can publish snapshots
through `arc-swap` and pose distribution can move to per-consumer channels.

## 11. Testing strategy

### 11.1 Unit tests

- Frame encoding/decoding round trips.
- Handshake and version negotiation.
- Tracker ID assignment and slot stability.
- State persistence and migration.
- Calibration solver with synthetic transforms.
- Coordinate conversion helpers.

### 11.2 Fake backend

`tools/fake-backend` emits a configurable set of trackers moving on known
trajectories. It supports:

- a fixed number of trackers,
- configurable connect/disconnect events,
- configurable battery and role,
- an optional synthetic reference motion for calibration tests.

This allows the full core → WiVRn path to be tested without hardware.

### 11.3 Replay

`tools/replay` records `reference_frame` and `tracker_pose` streams and replays
them into a calibration test harness. This is how calibration parameters and
the mount-offset behaviour are tuned.

### 11.4 Integration

- Core + fake backend + a mock consumer: assert tracker list and pose flow.
- Core + fake backend + WiVRn local build: assert xdev enumeration and
  dashboard state.
- Hardware tests: VUT backend with real trackers, one-shot and continuous
  calibration.

## 12. Open questions

- **Reference space.** v1 uses the HMD tracking origin. Should v2 add a
  stage-space mode for consumers that want floor-aligned poses?
- **Multiple consumers.** v1 supports one pose consumer (WiVRn) plus
  control-only clients. Should multiple pose consumers be allowed later?
- **Lighthouse ownership.** v1 excludes Lighthouse. If v2 adds it, should the
  Hub own LH trackers directly, or mirror WiVRn's LH devices?
- **Role mapping.** How far should the local xrizer patch go? At minimum,
  expose meaningful names/serials; ideally, map Hub roles to SteamVR tracker
  roles.
- **Mount offset.** Should v2 support a user-specified or estimated mount
  offset for the calibration tracker?
- **Map identity.** What fingerprint can the VUT SDK provide when a map is
  recreated? If none, what heuristic should invalidate saved calibrations?
