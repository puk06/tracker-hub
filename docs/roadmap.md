# Roadmap

This document breaks the work into phases. Each phase has a concrete
deliverable and an acceptance criterion so progress is testable without
hardware whenever possible.

- [Phase 0: Design](#phase-0-design)
- [Phase 1: Core skeleton and fake backend](#phase-1-core-skeleton-and-fake-backend)
- [Phase 2: WiVRn adapter](#phase-2-wivrn-adapter)
- [Phase 3: VUT backend](#phase-3-vut-backend)
- [Phase 4: Calibration](#phase-4-calibration)
- [Phase 5: State, roles, and UI](#phase-5-state-roles-and-ui)
- [Phase 6: Lighthouse (post-v1)](#phase-6-lighthouse-post-v1)
- [Risks](#risks)

## Phase 0: Design

**Status:** complete (this repository).

Deliverables:

- Architecture, protocol, calibration, WiVRn integration, VUT backend, and
  xrizer integration documents.
- Accepted decisions in [`decisions.md`](decisions.md).

Acceptance:

- The protocol is precise enough to implement in Rust and C++ independently.
- The calibration assumptions are documented, including the mount-offset
  caveat.
- The WiVRn and xrizer changes are scoped.

## Phase 1: Core skeleton and fake backend

**Status:** implemented.

Deliverables:

- `tracker-hub-protocol` crate: framing, CBOR control messages, binary poses.
- `tracker-hub-core` crate: consumer and backend listeners, tracker registry,
  state persistence, logging.
- `tracker-hubctl` crate: `status`, `list`, `set-enabled`, `set-role`.
- `tools/fake-backend`: emits a configurable set of trackers on known
  trajectories.
- A mock consumer test that receives poses.

Acceptance:

- A fake backend can register a source and two trackers.
- `tracker-hubctl list` shows the trackers.
- A mock consumer receives poses at the expected rate.
- Enable/disable and role changes persist across a core restart.
- Protocol round-trip tests pass.

## Phase 2: WiVRn adapter

**Status:** implemented in the local WiVRn fork. Validated against the fake
backend through the C++ client; real-headset validation is still pending.

Deliverables:

- `wivrn_external_tracker` slot device.
- `tracker_hub_client` socket client.
- `tracker_hub_source` with fixed slots.
- Reference pose sampling in `run_worker`.
- Dashboard tracker list populated from the Hub.
- Removal of VUT-specific code from WiVRn (can be done after Phase 3 if the
  VUT path is still needed during development).

Acceptance:

- With the Hub and fake backend running, WiVRn exposes the configured slots.
- xrizer sees the trackers with valid poses.
- Adding/removing a fake tracker during a session updates the slot state.
- Disabling a tracker from the dashboard stops its pose.
- With the Hub stopped, WiVRn starts normally and logs a single warning.
- Restarting the Hub reconnects and resumes poses.

## Phase 3: VUT backend

**Status:** implemented in the separate [`tracker-hub-vut`](../tracker-hub-vut)
project. It builds, connects to the Hub, and speaks the backend protocol.
Real-tracker and VIVE Hub exclusivity testing is pending hardware access.

Deliverables:

- `tracker-hub-vut` project linking the HTC SDK.
- `ITrackerSubscriber` event translation.
- Coordinate and timestamp conversion.
- Tracker identity from the SDK serial.
- State, battery, and flags mapping.
- Power off, pair, identify commands.
- VIVE Hub conflict detection and retry.

Acceptance:

- With VIVE Hub closed, real VUT trackers appear in `tracker-hubctl list`.
- Poses appear in WiVRn/xrizer.
- Tracker disconnect/reconnect is handled without restarting WiVRn.
- Battery and state are shown.
- Power off works, or the capability is reported as unsupported.
- Starting VIVE Hub produces a clear error and a retry.
- WiVRn no longer reads `/tmp/vive_tracker.sock`.

## Phase 4: Calibration

**Status:** implemented. One-shot sampled calibration, continuous offset,
reference pairing, persistence, calibration status, and an end-to-end
backend → core → consumer test are in place. Real-headset tuning is pending.

Deliverables:

- Calibration group model and persistence.
- Reference ring buffer and sample pairing.
- One-shot sampled solver (rotation + translation).
- Continuous offset solver with motion gating and anomaly detection.
- Calibration status in the protocol and `tracker-hubctl`.
- Replay tool and synthetic solver tests.
- HMD reset detection and `degraded` state.

Acceptance:

- Synthetic tests recover known transforms within tolerance.
- A real VUT group calibrates against the HMD and persists across a Hub
  restart.
- Continuous mode tracks a tracker attached to the HMD without visible jitter.
- A HMD reset marks the group degraded and prompts for recalibration.
- A map fingerprint change invalidates the saved transform.
- Two fake groups can be calibrated independently and coexist.

## Phase 5: State, roles, and UI

**Status:** the local xrizer patch is implemented: metadata refresh,
pose-based connection state, model/tracking-system names, and a one-second
timeout. SteamVR body-part roles remain manual. Real SteamVR testing is
pending.

Deliverables:

- Persistent roles per tracker.
- Role metadata in WiVRn names and dashboard.
- xrizer local patch for metadata refresh and connection state.
- Dashboard polish: source, role, battery, connection, calibration state.
- Optional `SetTrackerPower` D-Bus method.
- Documentation for SteamVR role assignment.

Acceptance:

- Roles survive tracker and Hub restarts.
- SteamVR shows meaningful tracker names.
- Disabled/disconnected trackers are not reported as connected.
- A new tracker appears in xrizer without restarting the game.
- The dashboard reflects Hub state within one second.

## Backend supervision

**Status:** implemented.
Deliverables:

- `[backends.<name>]` configuration with `enabled`, `exec`, `args`, and
  `restart`.
- The core binds `backend.sock` before spawning backends and passes
  `TRACKER_HUB_BACKEND_SOCKET` and `TRACKER_HUB_BACKEND_NAME` in the child
  environment.
- Restart with exponential backoff from 1 second to 30 seconds. A backend
  that runs for 30 seconds resets the backoff.
- On core shutdown, send SIGTERM and wait five seconds before SIGKILL.
- Backend stdout/stderr is inherited into the core's log or journal.

Acceptance:

- `tracker-hub-vut` can be launched from the core configuration.
- A killed backend restarts and its trackers reconnect.
- Stopping the core stops all supervised backends.
- A backend that cannot start is retried with backoff and logged.

## Hardware validation

**Status:** checklist ready; the real-hardware run is the next step. See
[`hardware-validation.md`](hardware-validation.md) for build, setup,
calibration, SteamVR/xrizer, hotplug, and troubleshooting.

## Phase 6: Lighthouse (post-v1)

This phase is intentionally out of v1. The design should not block it.

Options:

1. **Hub-owned Lighthouse backend.** Use libsurvive or SteamVR/OpenVR to read
   LH trackers. Register a `lighthouse:*` source and calibrate it as a second
   group. WiVRn's LH backend is reserved for the HMD/controllers or disabled.
2. **WiVRn-owned Lighthouse devices.** WiVRn keeps exposing LH trackers;
   Tracker Hub mirrors them for display and calibration but does not output
   them back.

The choice depends on whether the user's HMD is Lighthouse-tracked or
standalone. Document the conflict and make it a configuration choice.

Acceptance:

- A VUT group and an LH group can be calibrated independently in the same
  session.
- Enabling/disabling an LH tracker does not disturb the VUT group.
- The ownership mode is explicit in configuration and logs.

## Risks

| Risk | Impact | Mitigation |
| --- | --- | --- |
| Calibration accuracy is insufficient | Trackers visibly offset | Reuse MoToC math, add replay tests, document the mount-offset caveat, allow manual offset and recalibration. |
| HMD origin resets | Trackers jump relative to the play space | Detect discontinuities, mark groups degraded, provide a quick recalibration flow. |
| Fixed slots show phantom trackers | SteamVR clutter | Local xrizer patch reports disconnected; allow reducing `tracker-slots`; optionally hide empty slots later. |
| xrizer caches metadata | New trackers do not appear | Local xrizer patch refreshes metadata and connection state. |
| VUT SDK exclusivity | Backend fails while VIVE Hub runs | Clear error, retry, documentation. |
| VUT map identity is unknown | Stale calibration after a map rebuild | Generation counter heuristic, `SetupRequired` detection, manual forget/reset. |
| Protocol churn | WiVRn and Hub drift apart | Versioned protocol, additive changes, shared test vectors, independent Rust and C++ tests. |
| Vendor licensing | Distribution problems | Keep the SDK in the separate VUT backend; do not link it into the core or WiVRn. |
| Complexity creep | The project stalls | v1 is VUT-only; LH and other backends wait. Fake backend and replay keep testing cheap. |

## Milestone checklist

- [x] Protocol 1.0 implemented in Rust.
- [x] Protocol 1.0 implemented in C++ for the WiVRn adapter.
- [x] Core daemon with consumer and backend sockets.
- [x] Fake backend and mock consumer tests.
- [x] WiVRn external tracker slots with identity transform.
- [x] Persistent roles and enable state.
- [x] One-shot calibration.
- [x] Continuous calibration.
- [ ] VUT backend with real trackers.
- [x] xrizer metadata/connection patch.
- [x] Config-driven backend supervision.
- [x] VUT-specific code removed from WiVRn.
- [ ] SteamVR role assignment testing.
- [x] Documentation for installation and recovery.
