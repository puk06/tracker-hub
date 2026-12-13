# WiVRn integration

This document describes the changes in the local WiVRn fork that replace the
VIVE Ultimate Tracker-specific integration with a generic Tracker Hub client.

The goal is that WiVRn contains **no** VUT knowledge:

- no VUT SDK types,
- no VUT socket path,
- no VUT tracking origin,
- no VUT calibration file,
- no VUT-specific build option.

WiVRn exposes a fixed pool of generic trackers and forwards HMD/controller
reference poses. Tracker Hub does everything else.

> **Implementation status:** the adapter exists in the local WiVRn fork as
> `server/driver/tracker_hub_protocol.*`, `tracker_hub_client.*`,
> `wivrn_external_tracker.*`, and `tracker_hub_source.*`. It is validated
> against the fake backend through a standalone client test. The legacy VUT
> path has been removed from WiVRn; VUT support lives in the separate
> `tracker-hub-vut` backend.

- [1. Current WiVRn code](#1-current-wivrn-code)
- [2. Target design](#2-target-design)
- [3. New modules](#3-new-modules)
- [4. Slot management](#4-slot-management)
- [5. Reference pose sampling](#5-reference-pose-sampling)
- [6. Pose ingestion](#6-pose-ingestion)
- [7. Dashboard and IPC](#7-dashboard-and-ipc)
- [8. Configuration](#8-configuration)
- [9. Removing VUT code](#9-removing-vut-code)
- [10. Build and packaging](#10-build-and-packaging)
- [11. Testing](#11-testing)
- [12. Migration notes](#12-migration-notes)

## 1. Current WiVRn code

The current fork adds the following VUT-specific pieces:

| File | Purpose |
| --- | --- |
| `server/driver/vut_ipc.h/.cpp` | Parses the HTC SDK IPC protocol from `/tmp/vive_tracker.sock`. |
| `server/driver/wivrn_vut_tracker.h/.cpp` | VUT slot devices and the VUT receiver thread. |
| `server/driver/wivrn_session.cpp` | Creates VUT slots, a dedicated `vut_origin`, and applies MoToC calibration. |
| `server/driver/wivrn_session.h` | Holds `vut_origin`, `vut_trackers`, `vut_source`. |
| `server/driver/configuration.h/.cpp` | `vut-trackers`, `vut-socket`. |
| `dashboard/settings.*`, `SettingsPage.qml` | VUT slot count setting. |
| `dashboard/qml/Main.qml` | Tracker list and switches. |
| `server/main.cpp`, `server/wivrn_ipc.h` | Tracker JSON and D-Bus plumbing. |
| `tools/wivrn-vut-bridge` | Starts the HTC SDK tracker server. |
| `tools/wivrn-vut-calibrate` | MoToC wrapper. |
| `packaging/arch-local`, `THIRD_PARTY_LICENSES.md`, `docs/vut-bridge.md` | VUT packaging and docs. |

The hotplug commit added useful generic pieces:

- a tracker state model (`connected`, `enabled`, `controllable`),
- a dashboard tracker list,
- a D-Bus `SetTrackerEnabled` method,
- a slot-based device lifetime.

These stay, but they become Hub-agnostic.

## 2. Target design

```text
wivrn_session
├── hmd / controllers / existing devices
├── external_tracker_slot[0..N-1]     (xrt_device, generic tracker)
├── tracker_hub_client                (socket, handshake, reader)
└── reference sampler                 (HMD + controllers, ~100 Hz)

static_xdevs = [hmd, controllers, ..., external_tracker_slot...]
```

- All external tracker slots use the **HMD tracking origin**.
- Tracker Hub sends poses already calibrated into the HMD origin.
- No dedicated origin, no `xrt_space_overseer_set_tracking_origin_offset`, no
  `apply_vut_calibration`.
- The slot count is fixed for the session. Tracker Hub fills slots as
  trackers appear and disappear.

## 3. New modules

### 3.1 `wivrn_external_tracker`

A slot device, nearly identical to `wivrn_generic_tracker`:

- `XRT_DEVICE_TYPE_GENERIC_TRACKER`
- `XRT_INPUT_GENERIC_TRACKER_POSE`
- `tracking_origin = hmd.tracking_origin`
- `tracker_pose_list` for interpolation/extrapolation
- `connected`, `enabled`, `role`, `source`, `battery` metadata
- `set_metadata(...)` to update name, serial, role, and state
- `update(const TrackerPose &, XrTime)`
- `get_tracked_pose(...)` returns `XRT_ERROR_INPUT_UNSUPPORTED` and a zero
  relation when disabled or disconnected

`str` should always contain the word `tracker` so xrizer's current xdev
filter (`name().to_lowercase().contains("tracker")`) matches it. Example:

```text
"Tracker Hub: VIVE Ultimate Tracker ABC123 (left foot)"
```

`serial` should be stable and unique, for example:

```text
"th-vut-ABC123"
```

Do not put the role in the serial; roles can change. Put it in the name, or
expose it through a future extension.

### 3.2 `tracker_hub_client`

A small socket client:

- connects to `consumer.sock`,
- performs the `hello`/`welcome` handshake,
- reads `tracker_list`, `tracker_pose`, `tracker_state`,
  `tracker_removed`, `calibration_status`,
- sends `reference_frame`, `set_enabled`, `set_power`, `calibrate`,
  `cancel_calibration`,
- reconnects with backoff if the connection drops,
- owns a reader thread (`std::jthread`) that never blocks the session.

The protocol types can be a small header-only C++ implementation vendored
from `tracker-hub-protocol`. It must not depend on WiVRn internals.

### 3.3 `tracker_hub_source`

Owns the client and the slots:

- creates `tracker_slots` `wivrn_external_tracker` devices,
- maps Hub `tracker_index` to a slot,
- applies metadata and pose updates,
- forwards enable/disable requests,
- produces the dashboard `tracker_info` list,
- exposes `send_reference_frame(...)`.

It is created in the `wivrn_session` constructor after the HMD and
controllers exist, and destroyed before the devices.

## 4. Slot management

### 4.1 Pool size

- Configuration: `tracker-slots`, default 0 in WiVRn so the feature is
  opt-in. 8 is a good starting value.
- Maximum: leave room for HMD, controllers, face/eye/body trackers, and the
  gamepad within `XRT_SYSTEM_MAX_DEVICES` (32). A practical maximum is 16.
- If the Hub reports more trackers than slots, log a warning and ignore the
  extra trackers. They appear after a WiVRn restart or when a slot frees up.

### 4.2 Mapping

Hub `tracker_index` is session-local and stable. Use it directly as the slot
index when `index < slots`:

```text
slot[i] ↔ tracker_index i
```

If the Hub later reuses an index for a different tracker, update the slot
metadata and reset its pose history.

If an index is outside the pool, ignore it. This should only happen if the
Hub and WiVRn disagree about the slot budget.

### 4.3 Metadata updates

On `tracker_list`:

- update `str`, `serial`, `role`, `source`, `battery`,
- set `connected` and `enabled`,
- clear the pose history if the tracker ID changed.

On `tracker_state`:

- update `connected`, `enabled`, `battery`, `role`,
- if disconnected, clear the pose history and mark the slot inactive.

On `tracker_removed`:

- mark the slot disconnected and disabled,
- keep the slot allocated.

### 4.4 Why fixed slots

Monado's `xrt_system_devices::static_xdevs` is fixed for the session, and
xrizer caches the xdev list. A fixed pool is the only way to support tracker
hotplug without restarting the session or adding a dynamic-device extension.

The local xrizer patch makes inactive slots invisible or disconnected so the
pool does not look like phantom trackers. See
[`xrizer-integration.md`](xrizer-integration.md).

## 5. Reference pose sampling

Tracker Hub needs HMD and controller poses to calibrate.

### 5.1 Where to sample

Sample on the session worker thread (`run_worker`) or the compositor update
path. Do **not** create an arbitrary thread that calls
`xrt_device_get_tracked_pose` concurrently with the session; device getters
are not guaranteed to be thread-safe for all backends.

Add a deadline to the existing `run_worker` wait set:

```cpp
std::this_thread::sleep_until(std::min({
    refresh.next,
    control.next,
    offset_est.next(),
    tracker_hub.next_reference_deadline(),
}));
```

When the deadline fires:

```cpp
auto now = os_monotonic_get_ns();

xrt_space_relation hmd_rel;
xrt_device_get_tracked_pose(
    &hmd, XRT_INPUT_GENERIC_HEAD_POSE, now, &hmd_rel);

xrt_space_relation left_rel;
xrt_device_get_tracked_pose(
    &left_controller,
    left_controller.grip_pose_input(),
    now, &left_rel);

xrt_space_relation right_rel;
xrt_device_get_tracked_pose(
    &right_controller,
    right_controller.grip_pose_input(),
    now, &right_rel);

tracker_hub->send_reference_frame(now, hmd_rel, left_rel, right_rel);
```

`grip_pose_input()` is a small new public accessor on `wivrn_controller`. The
input index enum is currently private to `wivrn_controller.cpp`, so the
accessor keeps the session independent of profile-specific
`XRT_INPUT_*_GRIP_POSE` constants.

### 5.2 Rate

- Default: 100 Hz.
- Range: 50–250 Hz.
- 100 Hz is enough for calibration and cheap enough for the worker thread.
- Make it configurable with `tracker-reference-rate`.

### 5.3 Reference space

v1 sends poses in the HMD tracking origin. The HMD and both controllers use
that origin (`wivrn_controller` sets `tracking_origin = hmd->tracking_origin`).

If a future version adds stage-space output, add a `reference_space` field to
the handshake and use the stage-relative relation.

### 5.4 Reference validity

If the HMD is not tracked, send the frame with `relation_flags == 0`. The Hub
pauses calibration. Do not send a fabricated pose.

## 6. Pose ingestion

The reader thread receives `tracker_pose` and calls:

```cpp
slot.update(pose, pose.time_ns);
```

`slot.update` must:

- reject NaN/infinite values,
- normalize the quaternion,
- reject non-positive quaternion norms,
- copy position, orientation, linear velocity, angular velocity, and flags,
- call `tracker_pose_list::update_tracking(time_ns, time_ns, relation,
  clock_offset{.b = 0, .stable = true})`.

The timestamp is already in `CLOCK_MONOTONIC` nanoseconds, so no epoch
conversion is needed.

If the slot is disabled or disconnected, `get_tracked_pose` returns an
unsupported-input result and a zero relation. This is how xrizer sees the
tracker as disconnected.

## 7. Dashboard and IPC

### 7.1 Tracker info

Extend `from_monado::tracker_info`:

```cpp
struct tracker_info
{
    std::string id;          // Hub tracker id, e.g. "vut:default/ABC123"
    std::string name;
    std::string serial;
    std::string source;      // "vut", "lighthouse", ...
    std::string role;        // "left_foot", ...
    std::string group;       // calibration group
    bool connected;
    bool enabled;
    bool controllable;
    int battery;             // -1 if unknown
};
```

Keep the existing `trackers_changed` packet. Update the JSON in
`server/main.cpp` and the D-Bus XML if new fields are exposed.

### 7.2 Enable/disable

`to_monado::set_tracker_enabled` stays. `wivrn_session::set_tracker_enabled`
forwards Hub tracker IDs to `tracker_hub_source` and keeps the existing
behavior for headset-provided generic trackers.

### 7.3 Calibration

Do not implement calibration in WiVRn. The dashboard can:

- show the group state and deviation from `calibration_status`,
- offer a button that runs `tracker-hubctl calibrate ...` or opens the TUI,
- or simply document the CLI command.

A future D-Bus method can request calibration from the Hub directly.

### 7.4 Power

Add `SetTrackerPower` only if the dashboard needs it in v1. The Hub CLI can
handle power without WiVRn.

## 8. Configuration

Remove:

```json
"vut-trackers": 5,
"vut-socket": "/tmp/vive_tracker.sock"
```

Add:

```json
"tracker-slots": 8,
"tracker-hub-socket": "",
"tracker-reference-rate": 100
```

- `tracker-slots`: number of generic tracker devices to expose. 0 disables
  the feature.
- `tracker-hub-socket`: explicit path. Empty means
  `$XDG_RUNTIME_DIR/tracker-hub/consumer.sock`.
- `tracker-reference-rate`: HMD/controller sampling rate.

Environment overrides for local testing:

```text
WIVRN_TRACKER_SLOTS
WIVRN_TRACKER_HUB_SOCKET
WIVRN_TRACKER_REFERENCE_RATE
```

The dashboard settings page replaces the VUT slot spinner with a tracker slot
spinner and a help text that points to Tracker Hub.

## 9. Removing VUT code

Delete or move the following from the WiVRn fork:

- `server/driver/vut_ipc.h/.cpp`
- `server/driver/wivrn_vut_tracker.h/.cpp`
- the VUT block in `wivrn_session.cpp`
- `vut_origin`, `vut_trackers`, `vut_source`, `apply_vut_calibration`
- `vut-trackers` and `vut-socket` from configuration
- `vutTrackers` from dashboard settings
- `tools/wivrn-vut-bridge/`
- `tools/wivrn-vut-calibrate`
- VUT entries in `server/CMakeLists.txt`, `tools/CMakeLists.txt`,
  `packaging/arch-local/PKGBUILD`, `packaging/arch-local/README.md`
- VUT sections in `README.md`, `docs/configuration.md`,
  `docs/maintenance.md`, `docs/vut-bridge.md`,
  `THIRD_PARTY_LICENSES.md`

The VUT SDK and bridge move to the `tracker-hub-vut` project. WiVRn's local
build no longer needs `WIVRN_BUILD_VUT_BRIDGE` or
`ULTIMATE_TRACKER_SDK_DIR`.

Do **not** keep a fallback that reads `/tmp/vive_tracker.sock` in WiVRn.
That would reintroduce the dependency. The VUT backend owns that socket.

## 10. Build and packaging

### 10.1 CMake

- Add the new source files to the server target.
- Do not add the HTC SDK.
- Do not add `tracker-hub` as a build dependency. WiVRn only needs the
  protocol header, which can be vendored or installed by the Hub package.

### 10.2 Runtime dependency

WiVRn connects to the Hub socket. If the Hub is not running:

- log once at info level,
- expose the slot pool as disconnected,
- retry with backoff.

The Hub is a user service:

```sh
systemctl --user enable --now tracker-hub.service
```

The VUT backend is spawned by Tracker Hub, not by WiVRn.

## 11. Testing

1. **No Hub:** WiVRn starts, logs "Tracker Hub not available", no trackers,
   no crash.
2. **Fake backend:** start the Hub and fake backend, connect WiVRn, verify
   the slot xdevs appear and update.
3. **Hotplug:** add/remove a fake tracker while the session runs. Verify the
   slot becomes connected/disconnected without a WiVRn restart.
4. **Enable/disable:** toggle from the dashboard. Verify poses stop and
   xrizer reports the tracker disconnected.
5. **Role/battery:** verify the dashboard shows the correct metadata.
6. **Reconnect:** restart the Hub while WiVRn runs. Verify reconnection and
   pose recovery.
7. **Session end:** close WiVRn. Verify the Hub keeps running and the VUT
   backend stays connected.

## 12. Migration notes

- The current VUT `wivrn_vut_tracker` uses a dedicated origin so MoToC can
  adjust it. That origin disappears. The Hub outputs HMD-origin poses, so no
  origin offset is needed.
- The current hotplug commit's slot mapping is per VUT SDK ID (0–4). The new
  mapping is per Hub `tracker_index`, which is stable for the session and
  backed by a stable tracker ID.
- The current dashboard `tracker_info.id` values are `"vut:*"` and
  `"generic:*"`. The new IDs come from the Hub, for example
  `"vut:default/ABC123"`. Keep the `generic:*` prefix for headset-provided
  generic trackers to avoid collisions.
- The current calibration file `vut-calibration.json` is no longer read by
  WiVRn. The Hub stores its own calibrations. Do not delete the old file
  automatically; document the migration and let the user recalibrate.
