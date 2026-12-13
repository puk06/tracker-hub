# VUT backend

The VUT backend is the first Tracker Hub backend and the replacement for
WiVRn's `wivrn-vut-bridge`, `vut_ipc`, and `wivrn_vut_tracker` code.

It is a **separate project** because it links HTC's Ultimate Tracker SDK and
because the SDK and VIVE Hub need exclusive access to the tracker dongle.
Tracker Hub core does not link the SDK.

> **Implementation:** [`tracker-hub-vut`](../tracker-hub-vut). It builds and
> connects to the Hub; real-tracker and VIVE Hub exclusivity testing is
> pending hardware access.

- [1. Responsibilities](#1-responsibilities)
- [2. Relationship to the existing bridge](#2-relationship-to-the-existing-bridge)
- [3. SDK integration](#3-sdk-integration)
- [4. Tracker identity](#4-tracker-identity)
- [5. Coordinate conversion](#5-coordinate-conversion)
- [6. Timestamp conversion](#6-timestamp-conversion)
- [7. State, flags, and battery](#7-state-flags-and-battery)
- [8. Power, pairing, and identify](#8-power-pairing-and-identify)
- [9. VIVE Hub exclusivity](#9-vive-hub-exclusivity)
- [10. Source and calibration group](#10-source-and-calibration-group)
- [11. Configuration](#11-configuration)
- [12. Packaging](#12-packaging)
- [13. Testing](#13-testing)
- [14. Licensing](#14-licensing)

## 1. Responsibilities

- Start the HTC tracker server.
- Implement `vive::ITrackerSubscriber`.
- Translate SDK callbacks into Tracker Hub backend protocol events.
- Convert poses and timestamps.
- Report tracker state, battery, and capabilities.
- Execute supported commands (power off, pair, unpair, restart, setup,
  identify/echo).
- Reconnect/restart the SDK server if it stops.

Non-responsibilities:

- Calibration. The core owns transforms.
- HMD/controller tracking.
- Other tracker technologies.
- Dashboard UI.

## 2. Relationship to the existing bridge

The current `wivrn-vut-bridge` already starts the SDK server and implements
`vive::ITrackerSubscriber`, but it only logs events. It also creates
`/tmp/vive_tracker.sock`, which WiVRn reads with a custom IPC parser
(`vut_ipc.*`).

The new backend should evolve from that bridge:

- Keep `vive::StartTrackerServer()` and the subscriber.
- Replace logging with Tracker Hub backend protocol events.
- Do **not** rely on `/tmp/vive_tracker.sock` or a separate IPC client. The
  subscriber sees the same data directly and avoids duplicating the SDK IPC
  parser.
- Add command support via `ITrackerSubscriber::SendCommand`.

This removes the need for `vut_ipc.*` in WiVRn entirely.

## 3. SDK integration

The SDK exposes:

```cpp
namespace vive {
bool StartTrackerServer(int argc = 0, char ** argv = nullptr);
void StopTrackerServer();
int64_t GetTimestamp();
uint32_t GetNumTrackers();
char const * GetVersion();

class ITrackerSubscriber {
    virtual void ServerStart() = 0;
    virtual void ServerStop() = 0;
    virtual void Add(uint32_t tracker_id, char const * name) = 0;
    virtual void Update(TrackerData const & data) = 0;
    virtual void Click(uint32_t tracker_id, int button_id, int clicks) = 0;
    virtual void Remove(uint32_t tracker_id) = 0;
    virtual bool SendCommand(char const * cmd, int len = -1) = 0;
    virtual void CommandResponse(TrackerCommandResponse const & resp) = 0;
};
}
```

`Update` is called from the tracker server thread. The backend must not block
inside a callback. The recommended structure is:

```text
SDK tracker server thread
    └── ITrackerSubscriber callbacks
          └── lock-free queue / mpsc channel
                └── backend main thread
                      └── Tracker Hub backend socket
```

The backend main thread also handles commands from the core and calls
`SendCommand` on the subscriber. `SendCommand` is non-blocking, and
`CommandResponse` reports the result.

## 4. Tracker identity

`Add(uint32_t tracker_id, char const * name)` provides a tracker ID in the
range `0..GetNumTrackers()-1` and a name. The SDK documentation and observed
behavior indicate that the name is the tracker serial number.

Rules:

- Use `name` as the hardware serial when it is non-empty.
- Use `tracker_id` as `backend_tracker_id` for the lifetime of the SDK
  connection.
- The global tracker ID is `"vut:default/<serial>"`.
- Do **not** use `vut-<index>` as the stable ID. The SDK index can change
  between sessions, and the current WiVRn code's index-based IDs are not
  stable across reconnects.
- If `name` is empty, fall back to `"id-<tracker_id>"` and log a warning. The
  user can still assign a role, but persistence is weaker.

`GetNumTrackers()` returns the maximum number of trackers (currently 5). The
backend should report the actual connected trackers, not five phantom
trackers. The core and WiVRn handle empty slots.

## 5. Coordinate conversion

The SDK uses the Isaac Sim convention:

- `+X` forward
- `+Y` left
- `+Z` up

OpenXR uses:

- `+X` right
- `+Y` up
- `-Z` forward

Position conversion:

```text
openxr.x = -sdk.y
openxr.y =  sdk.z
openxr.z = -sdk.x
```

Orientation conversion: reuse the basis rotation from the current
`server/driver/wivrn_vut_tracker.cpp`:

```text
R = [ 0 -1  0
      0  0  1
     -1  0  0 ]
```

The current code computes a quaternion from this matrix and applies:

```text
q_openxr = R * q_sdk * R^-1
```

Keep the same convention and add a unit test that checks a known SDK pose
against a manually converted OpenXR pose. Do not re-derive the axes from
memory in the backend.

Velocity and angular velocity use the same axis permutation as position.

## 6. Timestamp conversion

`TrackerData::Timestamp_us` is in microseconds, but its exact clock domain
must be handled robustly. The SDK also exposes `vive::GetTimestamp()`, and the
header comment describes `elapsed_time = GetTimestamp() - Timestamp_us`.

The current WiVRn code assumes Unix epoch microseconds and converts to
`CLOCK_MONOTONIC`. That happens to work with the observed SDK build, but it is
fragile.

Recommended approach:

1. At startup, sample `vive::GetTimestamp()` and both
   `clock_gettime(CLOCK_REALTIME)` and `clock_gettime(CLOCK_MONOTONIC)`.
2. Classify the SDK timestamp domain:
   - If `GetTimestamp()` is within a few seconds of `CLOCK_REALTIME`
     microseconds, treat it as Unix epoch.
   - If it is within a few seconds of `CLOCK_MONOTONIC` microseconds, use it
     directly.
   - Otherwise, treat it as a monotonic counter with an unknown offset and
     map it using the measured offset.
3. Convert each `Timestamp_us` to `CLOCK_MONOTONIC` nanoseconds.
4. Refresh the offset periodically (for example every 10 seconds) so a system
   clock adjustment does not break tracking.
5. If the converted timestamp is more than 10 seconds in the past or more
   than 1 second in the future, replace it with the receive time and log a
   warning.

Send the converted value in the backend `tracker_pose` message.

## 7. State, flags, and battery

The SDK provides:

- `TrackerState`: `Unpaired`, `Pairing`, `Paired`, `Connecting`,
  `Connected`, `Initialized`, `Syncing`, `BuildMap`, `Ready`.
- `TrackerData::Flags`:
  - `PoseStateMask = 0x07`
  - `Charging = 1<<3`
  - `PoseStable = 1<<4`
  - `RotationOnly = 1<<5`
  - `IsHostTracker = 1<<6`
  - `SetupRequired = 1<<7`
- `TrackerData::Battery` in percent.

Mapping:

- The tracker is **connected** when the SDK is emitting updates for it and
  the state is not `Unpaired`, `Pairing`, `Paired`, or `Connecting`.
- The tracker is **ready** when `State == Ready` (8).
- If `RotationOnly` is set, report orientation as valid but position as
  invalid.
- If `State != Ready`, report orientation valid but position invalid, and log
  the state transition.
- `SetupRequired` means the map needs to be rebuilt. Emit a tracker state
  message and let the user run setup.
- `Battery` maps directly to the protocol battery field; `0xFF` means
  unknown.
- `PoseStable` can be exposed as a capability/status flag later; v1 may log
  it.

The backend should send a `tracker_state` message on every state transition,
not on every pose.

## 8. Power, pairing, and identify

The SDK supports commands through `ITrackerSubscriber::SendCommand`:

```text
Pairing <id-list>
Unpair <id-list>
Restart <id-list>
PowerOff <id-list>
Echo [id-list]
Setup [id]
```

Map Tracker Hub control messages:

| Core request | SDK command |
| --- | --- |
| `set_power { power: "off" }` | `PowerOff <id>` |
| `set_power { power: "on" }` | Not directly supported; the user must press the tracker button or use `Restart` if the SDK supports it. Report `not_supported` if the SDK cannot power on. |
| `pair` | `Pairing <id>` |
| `identify { duration_ms }` | `Echo <id>` (blink/beep if the tracker supports it) |
| `restart` (future) | `Restart <id>` |
| `setup` (future) | `Setup <id>` |

`CommandResponse` returns the tracker states before the change. The backend
should translate the response into `tracker_state` updates and log the
result.

Power control is optional. Advertise the `power` capability only if
`PowerOff` is known to work on the current SDK version. VIVE Hub can power
trackers off; the SDK may or may not support power-on. Do not promise it.

## 9. VIVE Hub exclusivity

VIVE Hub's `tracker_server` owns the dongle. The SDK's `StartTrackerServer`
cannot run at the same time.

The backend must:

- Detect `StartTrackerServer` failure.
- Report a clear error to the core: "VIVE Hub is running or the tracker
  dongle is unavailable".
- Retry with backoff if configured.
- Stop cleanly on `shutdown` so VIVE Hub can start afterward.

The core should display this error in `tracker-hubctl status` and in the
WiVRn dashboard (through tracker state or a server error message).

Do not attempt to kill VIVE Hub automatically.

## 10. Source and calibration group

The backend registers one source:

```json
{
  "id": "vut:default",
  "kind": "vut",
  "display_name": "VIVE Ultimate Tracker",
  "space_fingerprint": null,
  "capabilities": ["battery", "power", "pair", "identify"]
}
```

All VUT trackers share this source and therefore one calibration group.

### 10.1 Space fingerprint

The SDK does not obviously expose a persistent map ID. If it does, use it.
Otherwise:

- Leave `space_fingerprint` null.
- The core treats the saved calibration as valid until the user resets it or
  the HMD reference changes.
- Provide a `tracker-hubctl forget vut:default` command for the user to
  invalidate it manually.
- Log when the SDK reports `SetupRequired` or `BuildMap`, because that
  strongly suggests the map changed. The backend can bump a local generation
  counter and send a new `space_fingerprint` such as
  `"vut:<boot-id>:<generation>"`.

A heuristic fingerprint is better than none, but it must not cause silent
mis-calibration. When in doubt, mark the group `degraded` and ask the user.

## 11. Configuration

The backend is spawned by the core. It may also be run manually.

```toml
[backends.vut]
enabled = true
exec = "/usr/lib/tracker-hub/tracker-hub-vut"
args = []
restart = true
```

The core sets `TRACKER_HUB_BACKEND_SOCKET` and
`TRACKER_HUB_BACKEND_NAME` in the child environment. The backend resolves the
socket from `--hub-socket`, then `TRACKER_HUB_BACKEND_SOCKET`, then the
default runtime path. It must not hard-code a socket path.

Manual invocation:

```text
tracker-hub-vut --hub-socket /run/user/1000/tracker-hub/backend.sock
```

The SDK library path is a packaging/`RPATH` concern, not a core setting.

## 12. Packaging

- Install the binary as `/usr/lib/tracker-hub/tracker-hub-vut` or
  `/usr/bin/tracker-hub-vut`.
- Install the HTC SDK shared library to a private directory such as
  `/usr/lib/tracker-hub/vut/` and set `RPATH`/`RUNPATH` or use a wrapper.
- Do not install the HTC SDK into the system library path.
- Do not redistribute the HTC SDK unless its license allows it.
- The core's systemd user unit spawns the backend; a separate unit is only
  needed for standalone debugging.
- Document the VIVE Hub exclusivity and the dongle permissions.

## 13. Testing

### 13.1 Without hardware

- Mock the SDK subscriber and feed synthetic `TrackerData` into the
  translation layer.
- Verify coordinate conversion, timestamp conversion, state mapping, and
  backend protocol frames.
- Run a fake SDK server that emits Add/Update/Remove events.

### 13.2 With hardware

- Start with VIVE Hub closed.
- Start the backend and the core.
- Verify `tracker-hubctl list` shows the serials.
- Verify poses in WiVRn/xrizer.
- Test one tracker disconnect/reconnect.
- Test power off via `tracker-hubctl power <id> off`.
- Test VIVE Hub conflict: start VIVE Hub, verify the backend reports a clear
  error and retries.
- Test map rebuild: run setup, verify `SetupRequired`/`BuildMap` handling and
  calibration invalidation.

## 14. Licensing

The HTC SDK is licensed separately. The backend must:

- keep the SDK isolated in its own binary/project,
- include the SDK's license text in its distribution,
- not link the SDK into `tracker-hub` core or WiVRn,
- not redistribute the SDK unless the license permits it.

The backend itself can be GPL-3.0-or-later, but the combined distribution must
respect the SDK license. This is one of the main reasons the backend is a
separate project.
