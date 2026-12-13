# Protocol

This document defines the Tracker Hub wire protocol. It is the contract
between:

- the core daemon and **consumers** (WiVRn, `tracker-hubctl`),
- the core daemon and **backends** (VUT, future technologies).

The protocol is versioned and language-neutral. A reference implementation
lives in the `tracker-hub-protocol` crate, but any language can implement it.

- [1. Design goals](#1-design-goals)
- [2. Transport](#2-transport)
- [3. Framing](#3-framing)
- [4. Versioning](#4-versioning)
- [5. Common types](#5-common-types)
- [6. Consumer protocol](#6-consumer-protocol)
- [7. Backend protocol](#7-backend-protocol)
- [8. Payload schemas](#8-payload-schemas)
- [9. Binary layouts](#9-binary-layouts)
- [10. Errors](#10-errors)
- [11. Compatibility rules](#11-compatibility-rules)
- [12. Examples](#12-examples)

## 1. Design goals

- **Simple to implement.** A new backend should be possible in an afternoon.
- **Cheap on the pose path.** Poses are fixed-size binary records; control
  messages are CBOR.
- **Debuggable.** Control messages are self-describing; a `tracker-hubctl`
  mode can print them.
- **Forward compatible.** Unknown CBOR keys are ignored; unknown message
  types are skipped.
- **No OpenXR dependency.** Backends and the core do not link OpenXR or
  Monado. The conventions are documented, not imported.

## 2. Transport

| Property | Value |
| --- | --- |
| Address family | `AF_UNIX` |
| Socket type | `SOCK_STREAM` (length-prefixed frames) |
| Consumer socket | `${XDG_RUNTIME_DIR}/tracker-hub/consumer.sock` |
| Backend socket | `${XDG_RUNTIME_DIR}/tracker-hub/backend.sock` |
| Permissions | directory `0700`, socket `0600` |
| Peer check | `SO_PEERCRED`, same UID required |
| Encoding | little-endian |
| Max payload | 65 536 bytes |

`SOCK_STREAM` is chosen over `SOCK_SEQPACKET` because it is portable, works
with `tokio::net::UnixStream`, and is trivial to implement in C++. Message
boundaries are preserved by the frame length.

The protocol is full-duplex: both sides may send frames at any time after the
handshake.

### 2.1 Keepalive

After the handshake, either side may send `ping` every 5 seconds. A peer that
receives no traffic for 15 seconds may close the connection. Poses count as
traffic, so an active tracker stream does not need extra pings.

## 3. Framing

Every message is a 20-byte header followed by `length` bytes of payload.

```text
offset  size  field
0       4     magic          bytes 'T' 'H' 'U' 'B' (u32 LE 0x42554854)
4       1     version_major
5       1     version_minor
6       2     type           u16 LE
8       4     length         u32 LE, payload size
12      8     sequence       u64 LE, monotonic per connection
20      ...   payload
```

Rules:

- `magic` must be `THUB`. Reject otherwise.
- `length` must not exceed 65 536. Reject otherwise.
- `sequence` starts at 0 and increments by 1 for every frame. A gap is
  diagnostic only; the stream is reliable.
- A frame with `length == 0` is valid for messages with no payload.
- Unknown `type` values are ignored. A peer must not close the connection
  because of an unknown type.

## 4. Versioning

`version_major` / `version_minor` are independent of the message type.

- **Major** changes are incompatible. A peer that does not support the other
  major version must send `error` with `unsupported_version` and close.
- **Minor** changes are additive. New fields may appear; unknown fields must
  be ignored. New message types may appear; unknown types must be ignored.
- The first handshake (`hello` / `backend_hello`) advertises a supported
  range. The server picks the highest common major and the highest common
  minor.

This document describes protocol **1.0**.

## 5. Common types

### 5.1 Conventions

- Right-handed coordinate system.
- `+X` right, `+Y` up, `-Z` forward.
- Metres.
- Quaternions are `(x, y, z, w)`.
- Timestamps are `CLOCK_MONOTONIC` nanoseconds as `i64`. They are not Unix
  epoch time. Backends must convert their native timestamps before sending.
- Poses are relative to the source's native space for backend messages, and
  relative to the consumer's reference space for consumer messages.

### 5.2 Relation flags

`relation_flags` follows the OpenXR `XrSpaceLocationFlags` bit layout for the
bits that are relevant:

| Bit | Name |
| --- | --- |
| 0 | `ORIENTATION_VALID` |
| 1 | `POSITION_VALID` |
| 2 | `ORIENTATION_TRACKED` |
| 3 | `POSITION_TRACKED` |
| 4 | `LINEAR_VELOCITY_VALID` |
| 5 | `ANGULAR_VELOCITY_VALID` |

A pose with `relation_flags == 0` is invalid. Consumers must treat it as no
pose.

Monado's `xrt_space_relation_flags` uses a different bit order: linear and
angular velocity valid are bits 2 and 3, and orientation/position tracked are
bits 4 and 5. Adapters must translate explicitly. The local WiVRn adapter
does this in `server/driver/tracker_hub_source.cpp` and
`server/driver/wivrn_external_tracker.cpp`.

### 5.3 Identifiers

- `source_id`: stable string, for example `vut:default`.
- `tracker_id`: stable global string, for example
  `vut:default/ABC123`.
- `tracker_index`: session-local `u16` assigned by the core. It is stable for
  the lifetime of a consumer connection. Binary pose messages use this index
  instead of the string ID.
- `backend_tracker_id`: backend-local integer. It is unique within one
  backend process across all of its sources, so binary pose messages do not
  need to carry a source ID. A backend that aggregates several sources must
  assign disjoint ID ranges.

### 5.4 Roles

Roles are strings:

```text
none, hip, waist, chest, left_foot, right_foot,
left_knee, right_knee, left_elbow, right_elbow,
left_shoulder, right_shoulder, camera, prop
```

A custom role is allowed as an arbitrary string prefixed with `custom:`.
Consumers that do not understand a role must treat it as `none`.

## 6. Consumer protocol

A consumer connects to `consumer.sock`. The first frame from the consumer must
be `hello`; the first frame from the core must be `welcome`.

### 6.1 Message types

| Type | Name | Direction | Payload |
| --- | --- | --- | --- |
| `0x0001` | `hello` | C → S | CBOR |
| `0x0002` | `welcome` | S → C | CBOR |
| `0x0003` | `error` | S → C | CBOR |
| `0x0004` | `bye` | both | CBOR or empty |
| `0x0010` | `tracker_list` | S → C | CBOR |
| `0x0011` | `tracker_pose` | S → C | binary |
| `0x0012` | `tracker_state` | S → C | CBOR |
| `0x0013` | `tracker_removed` | S → C | CBOR |
| `0x0020` | `set_enabled` | C → S | CBOR |
| `0x0021` | `set_power` | C → S | CBOR |
| `0x0022` | `set_role` | C → S | CBOR |
| `0x0030` | `calibrate` | C → S | CBOR |
| `0x0031` | `cancel_calibration` | C → S | CBOR |
| `0x0032` | `calibration_status` | S → C | CBOR |
| `0x0040` | `reference_frame` | C → S | binary |
| `0x0050` | `ping` | both | empty |
| `0x0051` | `pong` | both | empty |

### 6.2 Handshake

1. Consumer connects.
2. Consumer sends `hello`.
3. Core validates the version and replies `welcome`.
4. Core sends `tracker_list` with the current trackers.
5. Core starts streaming `tracker_pose` for enabled, connected trackers.
6. Consumer starts sending `reference_frame` at its chosen rate.

If the consumer is control-only (for example `tracker-hubctl status`), it may
send `hello` with `"poses": false`. The core then does not stream poses.

### 6.3 Tracker list changes

- `tracker_list` is sent on connect and whenever a tracker is added or
  removed, or a metadata field that is not covered by `tracker_state`
  changes.
- `tracker_state` covers connection, enable, battery, and role changes. It is
  incremental and cheaper than a full list.
- A consumer that receives an unknown `tracker_index` in `tracker_pose` must
  ignore that pose until the next `tracker_list`.

### 6.4 Reference frames

The consumer sends `reference_frame` at 100–250 Hz. It contains the HMD and
both controller poses in the consumer's reference space. The core uses these
for calibration and for continuous corrections.

If the consumer stops sending reference frames, calibration pauses and
continuous mode holds its last transform. Poses continue to be output using
the last known transform.

## 7. Backend protocol

A backend connects to `backend.sock`. The first frame from the backend must be
`backend_hello`; the first frame from the core must be `backend_welcome`.

### 7.1 Message types

| Type | Name | Direction | Payload |
| --- | --- | --- | --- |
| `0x0101` | `backend_hello` | B → S | CBOR |
| `0x0102` | `backend_welcome` | S → B | CBOR |
| `0x0103` | `backend_error` | S → B | CBOR |
| `0x0104` | `backend_bye` | both | CBOR or empty |
| `0x0110` | `source_info` | B → S | CBOR |
| `0x0111` | `tracker_added` | B → S | CBOR |
| `0x0112` | `tracker_pose` | B → S | binary |
| `0x0113` | `tracker_state` | B → S | CBOR |
| `0x0114` | `tracker_removed` | B → S | CBOR |
| `0x0120` | `backend_control` | S → B | CBOR |
| `0x01F0` | `shutdown` | S → B | empty |

### 7.2 Handshake

1. Backend connects.
2. Backend sends `backend_hello` with its name, version, protocol range, and
   one or more source descriptions.
3. Core replies `backend_welcome`.
4. Backend sends `tracker_added` for every tracker it already knows.
5. Poses and state updates stream.
6. Core sends control messages for enable, power, pair, and identify.

A backend may register additional sources later with `source_info` if a
hardware dongle appears after startup.

### 7.3 Backend responsibilities

- Convert native coordinates to OpenXR conventions.
- Convert native timestamps to `CLOCK_MONOTONIC` nanoseconds.
- Provide a stable `backend_tracker_id` and, when available, a hardware
  serial.
- Report `space_fingerprint` when the native map changes.
- Never apply calibration; the core owns transforms.
- Stop hardware access on `shutdown` and on process exit.

### 7.4 Core responsibilities

- Assign global tracker IDs and session-local indices.
- Persist roles and enable state.
- Apply calibration transforms.
- Supervise the backend process.
- Reject malformed or stale poses.

## 8. Payload schemas

Control payloads are CBOR maps with string keys. Unknown keys are ignored.
Unless stated otherwise, all fields are required.

### 8.1 `hello`

```cddl
{
  "protocol": { "min": 1, "max": 1 },
  "client": "wivrn",
  "client_version": "26.12",
  "slots": 8,
  "reference_space": "hmd_origin",   ; or "stage"
  "clock": "monotonic",
  "poses": true,                     ; optional, default true
  "features": ["battery", "calibration_status"] ; optional
}
```

### 8.2 `welcome`

```cddl
{
  "protocol": 1,
  "server": "tracker-hub",
  "server_version": "0.1.0",
  "session_id": "uuid",
  "slots": 8,
  "tracker_count": 3,
  "features": ["battery", "calibration_status"]
}
```

### 8.3 `tracker_list`

```cddl
{
  "trackers": [
    {
      "index": 0,
      "id": "vut:default/ABC123",
      "source": "vut:default",
      "name": "VIVE Ultimate Tracker ABC123",
      "serial": "ABC123",
      "model": "VIVE Ultimate Tracker",
      "role": "left_foot",
      "connected": true,
      "enabled": true,
      "battery": 96,
      "capabilities": ["battery", "power", "identify"],
      "group": "vut:default"
    }
  ]
}
```

`index` is the value used in binary `tracker_pose` messages. `battery` may be
`null` or omitted if unknown. `capabilities` is an array of strings:

```text
battery, power, pair, identify, firmware, signal
```

### 8.4 `tracker_state`

```cddl
{
  "index": 0,
  "id": "vut:default/ABC123",
  "connected": true,
  "enabled": true,
  "battery": 96,
  "state": "connected",       ; disconnected | connecting | connected | error
  "role": "left_foot"
}
```

At least `index` and one changed field must be present. The core may send
partial updates.

### 8.5 `tracker_removed`

```cddl
{ "index": 0, "id": "vut:default/ABC123" }
```

### 8.6 `set_enabled`

```cddl
{ "id": "vut:default/ABC123", "enabled": false }
```

### 8.7 `set_power`

```cddl
{ "id": "vut:default/ABC123", "power": "off" }   ; on | off
```

If the tracker or backend does not support power control, the core replies
with `error` code `not_supported`.

### 8.8 `set_role`

```cddl
{ "id": "vut:default/ABC123", "role": "left_foot" }
```

### 8.9 `calibrate`

```cddl
{
  "group": "vut:default",
  "tracker": "vut:default/ABC123",
  "reference": "hmd",          ; hmd | left_controller | right_controller
  "mode": "one_shot",          ; one_shot | continuous
  "samples": 500,              ; optional
  "reset": false               ; optional
}
```

### 8.10 `cancel_calibration`

```cddl
{ "group": "vut:default" }
```

### 8.11 `calibration_status`

```cddl
{
  "group": "vut:default",
  "state": "calibrating",      ; uncalibrated | calibrating | calibrated | degraded | failed
  "progress": 0.42,
  "samples": 210,
  "required": 500,
  "deviation_m": 0.0,
  "deviation_deg": 0.0,
  "message": "Move the tracker and the HMD together, slowly."
}
```

### 8.12 `error`

```cddl
{
  "code": "unsupported_version",
  "message": "Tracker Hub supports protocol 1.x",
  "fatal": true
}
```

### 8.13 `backend_hello`

```cddl
{
  "protocol": { "min": 1, "max": 1 },
  "backend": "tracker-hub-vut",
  "backend_version": "0.1.0",
  "sources": [
    {
      "id": "vut:default",
      "kind": "vut",
      "display_name": "VIVE Ultimate Tracker",
      "space_fingerprint": "map-2026-12-13",
      "capabilities": ["battery", "power", "pair", "identify"]
    }
  ]
}
```

### 8.14 `source_info`

Same object as one entry in `backend_hello.sources`. Sent when a source is
added after the handshake.

`space_fingerprint` is optional. It may be omitted or `null` when the backend
cannot identify the native map. In that case the core keeps the saved
calibration until the user resets it or another invalidation signal fires.

### 8.15 `tracker_added`

```cddl
{
  "source": "vut:default",
  "backend_tracker_id": 3,
  "serial": "ABC123",
  "name": "VIVE Ultimate Tracker ABC123",
  "model": "VIVE Ultimate Tracker",
  "battery": 96,
  "capabilities": ["battery", "power", "identify"]
}
```

If `serial` is absent, the core derives a stable ID from `backend_tracker_id`
and logs a warning. Backends should provide a serial whenever possible.

### 8.16 `tracker_state` (backend)

```cddl
{
  "source": "vut:default",
  "backend_tracker_id": 3,
  "connected": true,
  "battery": 96,
  "state": "connected"
}
```

### 8.17 `tracker_removed` (backend)

```cddl
{ "source": "vut:default", "backend_tracker_id": 3 }
```

### 8.18 Backend control

```cddl
{
  "source": "vut:default",
  "backend_tracker_id": 3,
  "enabled": false,      ; optional
  "power": "off",        ; optional, on | off
  "pair": true,          ; optional
  "identify": 1000       ; optional, duration in ms
}
```

At least one of `enabled`, `power`, `pair`, or `identify` must be present.
The backend applies the fields it supports and ignores the rest. If the
tracker does not support an operation, the backend may report an error or
simply ignore it; the core exposes the capability list so clients can avoid
unsupported requests.

## 9. Binary layouts

All multi-byte values are little-endian. Floats are IEEE-754 binary32.

### 9.1 `Pose` (36 bytes)

```text
offset  size  field
0       12    position[3]       float32 x, y, z
12      16    orientation[4]    float32 x, y, z, w
28      4     relation_flags    uint32
32      4     reserved          uint32, zero
```

### 9.2 Consumer `tracker_pose` (76 bytes)

```text
offset  size  field
0       2     tracker_index     uint16
2       2     reserved
4       8     time_ns           int64
12      36    pose              Pose
48      12    linear_velocity[3]  float32
60      12    angular_velocity[3] float32
72      1     battery           uint8, 0xFF = unknown
73      1     connected         uint8, 0/1
74      1     enabled           uint8, 0/1
75      1     reserved
```

### 9.3 Backend `tracker_pose` (80 bytes)

```text
offset  size  field
0       4     backend_tracker_id uint32
4       4     reserved
8       8     time_ns            int64
16      36    pose               Pose
52      12    linear_velocity[3] float32
64      12    angular_velocity[3] float32
76      1     battery            uint8, 0xFF = unknown
77      1     connected          uint8, 0/1
78      1     enabled            uint8, 0/1
79      1     reserved
```

### 9.4 `reference_frame` (124 bytes)

```text
offset  size  field
0       8     time_ns           int64
8       4     reference_space   uint32: 0 = hmd_origin, 1 = stage
12      4     flags             uint32: bit0 hmd present, bit1 left present, bit2 right present
16      36    hmd               Pose
52      36    left              Pose
88      36    right             Pose
```

Each `Pose` carries its own `relation_flags`. The `flags` field indicates
which device entries are meaningful in this frame.

### 9.5 Staleness

The core rejects a pose if:

- `time_ns` is more than 10 seconds in the past or more than 1 second in the
  future compared with `CLOCK_MONOTONIC`,
- `relation_flags == 0`,
- any float is NaN or infinite,
- the quaternion norm is too small.

A rejected pose does not disconnect the tracker. If no valid pose arrives for
the configured stale timeout (default 1 second), the core marks the tracker
disconnected and notifies consumers.

## 10. Errors

| Code | Meaning |
| --- | --- |
| `bad_magic` | Framing error. |
| `bad_payload` | CBOR or binary payload is malformed. |
| `unsupported_version` | No common protocol version. |
| `unauthorized` | Peer UID mismatch. |
| `unknown_tracker` | Operation references an unknown tracker. |
| `not_supported` | Operation is not supported by the tracker/backend. |
| `calibration_busy` | Another calibration is running for the group. |
| `calibration_failed` | The solver rejected the samples. |
| `internal_error` | Unexpected server error. |

Fatal errors are followed by connection close. Non-fatal errors leave the
connection usable.

## 11. Compatibility rules

- Never change the binary layout of an existing message within a major
  version. Add a new message type or a new major version instead.
- Add new CBOR fields as optional. Readers must ignore unknown keys.
- Add new message types with new type numbers. Readers must ignore unknown
  types.
- Keep `tracker_index` stable for a connection. Reassigning indices requires
  a new `tracker_list`.
- Document every change in this file and bump `version_minor`.

## 12. Examples

### 12.1 Consumer handshake and pose

```text
C → S  hello {
         "protocol": {"min": 1, "max": 1},
         "client": "wivrn",
         "client_version": "26.12",
         "slots": 8,
         "reference_space": "hmd_origin",
         "clock": "monotonic"
       }
S → C  welcome {
         "protocol": 1,
         "server": "tracker-hub",
         "server_version": "0.1.0",
         "session_id": "3f2c...",
         "slots": 8,
         "tracker_count": 1
       }
S → C  tracker_list {
         "trackers": [
           {
             "index": 0,
             "id": "vut:default/ABC123",
             "source": "vut:default",
             "name": "VIVE Ultimate Tracker ABC123",
             "serial": "ABC123",
             "model": "VIVE Ultimate Tracker",
             "role": "left_foot",
             "connected": true,
             "enabled": true,
             "battery": 96,
             "capabilities": ["battery", "power"],
             "group": "vut:default"
           }
         ]
       }
S → C  tracker_pose (binary, 76 bytes)
C → S  reference_frame (binary, 124 bytes) every 10 ms
```

### 12.2 One-shot calibration

```text
C → S  calibrate {
         "group": "vut:default",
         "tracker": "vut:default/ABC123",
         "reference": "hmd",
         "mode": "one_shot",
         "samples": 500
       }
S → C  calibration_status { "group": "vut:default", "state": "calibrating", "progress": 0.0, ... }
S → C  calibration_status { "group": "vut:default", "state": "calibrating", "progress": 0.42, ... }
S → C  calibration_status { "group": "vut:default", "state": "calibrated", "progress": 1.0, "deviation_m": 0.008, ... }
```

### 12.3 Backend handshake

```text
B → S  backend_hello {
         "protocol": {"min": 1, "max": 1},
         "backend": "tracker-hub-vut",
         "backend_version": "0.1.0",
         "sources": [
           {
             "id": "vut:default",
             "kind": "vut",
             "display_name": "VIVE Ultimate Tracker",
             "space_fingerprint": "map-2026-12-13",
             "capabilities": ["battery", "power", "pair", "identify"]
           }
         ]
       }
S → B  backend_welcome { "protocol": 1, "session_id": "..." }
B → S  tracker_added { "source": "vut:default", "backend_tracker_id": 3, "serial": "ABC123", ... }
B → S  tracker_pose (binary, 80 bytes, ~125 Hz)
```
