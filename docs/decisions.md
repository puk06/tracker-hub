# Architecture decisions

This file records accepted decisions and their consequences. Each decision
has a short context, the decision, and what follows from it.

- [ADR-001: Separate daemon](#adr-001-separate-daemon)
- [ADR-002: Rust core](#adr-002-rust-core)
- [ADR-003: VUT-only v1](#adr-003-vut-only-v1)
- [ADR-004: HMD-origin reference frame](#adr-004-hmd-origin-reference-frame)
- [ADR-005: Fixed tracker slots](#adr-005-fixed-tracker-slots)
- [ADR-006: SOCK_STREAM with length-prefixed frames](#adr-006-sock_stream-with-length-prefixed-frames)
- [ADR-007: CBOR control, binary poses](#adr-007-cbor-control-binary-poses)
- [ADR-008: Backends are processes and do not calibrate](#adr-008-backends-are-processes-and-do-not-calibrate)
- [ADR-009: VUT backend uses ITrackerSubscriber directly](#adr-009-vut-backend-uses-itrackersubscriber-directly)
- [ADR-010: Stable tracker IDs from hardware serials](#adr-010-stable-tracker-ids-from-hardware-serials)
- [ADR-011: GPL core, separate VUT backend](#adr-011-gpl-core-separate-vut-backend)
- [ADR-012: Reuse MoToC calibration math](#adr-012-reuse-motoc-calibration-math)

## ADR-001: Separate daemon

**Context.** The VUT integration currently lives inside WiVRn. Tracker
acquisition, calibration, and device policy are mixed with the VR runtime.
The user wants multiple tracker technologies and independent tracker
management.

**Decision.** Tracker Hub is a user daemon with its own lifecycle. WiVRn is a
consumer over a local UNIX socket.

**Consequences.**

- Crash isolation and independent lifetime.
- Vendor SDKs stay out of WiVRn.
- A new protocol must be maintained.
- WiVRn must handle the Hub being absent or restarting.

## ADR-002: Rust core

**Context.** The calibration math in MoToC is Rust and uses `nalgebra`. The
core needs async socket I/O, CBOR, config, and persistence. xrizer is Rust.

**Decision.** Implement the core and CLI in Rust. The WiVRn adapter remains
C++.

**Consequences.**

- The calibration solver can be ported or adapted from MoToC with less
  friction.
- Backends can be written in Rust or any other language.
- WiVRn needs a small C++ implementation of the protocol.

## ADR-003: VUT-only v1

**Context.** Lighthouse ownership and other backends add scope and hardware
dependencies. The user wants the VUT path working first.

**Decision.** v1 includes VUT plus the common foundation. Lighthouse and other
backends are post-v1.

**Consequences.**

- The protocol and group model must be general enough for Lighthouse, but the
  implementation does not block on it.
- The multi-group use case is tested with fake groups in v1 and with real
  Lighthouse groups later.

## ADR-004: HMD-origin reference frame

**Context.** WiVRn's `wivrn_generic_tracker` uses the HMD tracking origin.
The current VUT code uses a dedicated origin so MoToC can adjust it. If
Tracker Hub calibrates, the dedicated origin is unnecessary.

**Decision.** v1 calibrates and outputs in the WiVRn HMD tracking origin.
WiVRn attaches Hub trackers to the HMD's `xrt_tracking_origin`.

**Consequences.**

- No dedicated origin and no `xrt_space_overseer_set_tracking_origin_offset`
  for Hub trackers.
- Stage/local transforms are applied uniformly by Monado.
- HMD-origin resets must be detected by the Hub.
- Stage-space output can be added later via the protocol's `reference_space`
  field.

## ADR-005: Fixed tracker slots

**Context.** Monado's `static_xdevs` is fixed for a session, and xrizer caches
the xdev list. True dynamic device addition is not available.

**Decision.** WiVRn creates a fixed pool of generic tracker devices at session
start. Tracker Hub fills and empties slots as trackers appear and disappear.

**Consequences.**

- Hotplug works within the pool.
- Empty slots may appear as disconnected trackers unless xrizer hides them.
- The pool size is a configuration value; default 0 in WiVRn (opt-in), 8 is a
  recommended starting value, maximum 16.
- Adding a tracker beyond the pool requires a WiVRn restart or a future
  dynamic-device extension.

## ADR-006: SOCK_STREAM with length-prefixed frames

**Context.** `SOCK_SEQPACKET` preserves message boundaries but is awkward in
`tokio` and less portable. The protocol needs message framing anyway.

**Decision.** Use `AF_UNIX` `SOCK_STREAM` with a 20-byte header that includes
the payload length.

**Consequences.**

- Works with `tokio::net::UnixStream` and plain C++ sockets.
- The receiver must handle partial reads and writes.
- Maximum payload is 64 KiB.
- Message boundaries are preserved by the length field.

## ADR-007: CBOR control, binary poses

**Context.** Poses are high-frequency and fixed-size. Control messages are
low-frequency and evolve.

**Decision.** Encode control messages as CBOR maps with string keys. Encode
poses and reference frames as fixed little-endian binary records.

**Consequences.**

- Poses are cheap to parse and write.
- Control messages are self-describing and easy to extend.
- Two codecs exist, but each has a clear role.
- Binary layouts must never change within a major version.

## ADR-008: Backends are processes and do not calibrate

**Context.** Vendor SDKs have different licenses, build systems, and
languages. Calibration needs a global view of all trackers and the reference
device.

**Decision.** Each backend is a separate process that reports native-frame
poses. The core owns calibration and state.

**Consequences.**

- Vendor SDKs are isolated.
- Backends can be written in any language.
- A backend crash does not affect the core or other backends.
- The backend protocol must carry enough metadata and state.
- Calibration is centralized and testable.

## ADR-009: VUT backend uses ITrackerSubscriber directly

**Context.** The current bridge starts the HTC SDK server and exposes
`/tmp/vive_tracker.sock`; WiVRn parses that IPC protocol. The SDK also offers
direct `ITrackerSubscriber` callbacks in the server process. A separate IPC
client adds a parser and a process hop.

**Decision.** The VUT backend starts the SDK server and implements
`ITrackerSubscriber` directly. It sends Tracker Hub backend events. WiVRn's
`vut_ipc` parser is deleted.

**Consequences.**

- Less code and one fewer protocol.
- Direct access to `SendCommand` and `CommandResponse`.
- The SDK callbacks run on the tracker server thread; the backend must queue
  events and not block.
- The VUT backend must be the process that owns the SDK server.

## ADR-010: Stable tracker IDs from hardware serials

**Context.** The current VUT code uses `vut-<index>`, which is not stable
across reconnects or sessions. Roles, enable state, and calibration references
need stable identity.

**Decision.** The global tracker ID is `<source-id>/<serial>` when a hardware
serial is available. The backend-local ID is only used within a connection.

**Consequences.**

- Roles and enable state persist across reconnects.
- A tracker without a serial gets a weaker fallback ID and a warning.
- Slot assignment can change without changing tracker identity.
- Calibration can reference a tracker by stable ID.

## ADR-011: GPL core, separate VUT backend

**Context.** WiVRn and MoToC are GPL-3.0. The HTC SDK has its own license and
may not be redistributable with the core.

**Decision.** The core and CLI are GPL-3.0-or-later. The VUT backend is a
separate project that links the HTC SDK and follows the SDK license.

**Consequences.**

- The core can be distributed without the SDK.
- The VUT backend distribution must include the SDK license and comply with
  its terms.
- The protocol is the boundary between the two.

## ADR-012: Reuse MoToC calibration math

**Context.** MoToC and OpenVR-SpaceCalibrator contain proven calibration
methods: a sampled solver for one-shot calibration and a smoothed offset for
continuous calibration. Reimplementing from scratch risks subtle convention
errors.

**Decision.** Port or adapt the math from MoToC's `SampledMethod` and
`OffsetMethod`, with synthetic tests that validate the conventions.

**Consequences.**

- Faster and more reliable than a fresh derivation.
- The mount-offset limitation is inherited and must be documented.
- The implementation must be validated against known synthetic transforms,
  not just "it looks right".
- MoToC's GPL license is compatible with the GPL core.
