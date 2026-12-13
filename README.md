# Tracker Hub

Tracker Hub is a modular tracker aggregation and calibration daemon for
[WiVRn](https://github.com/WiVRn/WiVRn). It owns tracker backends, tracker
identity and state, and calibration groups, then exposes every tracker to
WiVRn through one small, versioned protocol.

> **Status: usable with VIVE Ultimate Trackers.**
> The Rust core, VUT backend, generic WiVRn adapter, one-shot/continuous
> calibration, terminal dashboard, and egui GUI are implemented and validated
> on real hardware. Lighthouse and SlimeVR backends are planned; see
> [`docs/roadmap.md`](docs/roadmap.md).

| Area | Status |
| --- | --- |
| Protocol 1.0 (Rust) | Implemented: framing, CBOR control messages, binary poses |
| Core daemon | Implemented: consumer/backend sockets, registry, persistent state |
| `tracker-hubctl` | Implemented: list, status, dashboard, poses, enable, role, power, calibrate request |
| `tracker-hub-gui` | Implemented: egui desktop dashboard with live poses, calibration controls, and sample count |
| Fake backend | Implemented: moving trackers, enable/power handling |
| End-to-end test | Implemented: backend → core → consumer pose flow |
| WiVRn adapter | Implemented in the local WiVRn fork as a generic external tracker source; validated with VUT on real hardware |
| Legacy VUT removal | Removed from the local WiVRn fork. Upstream WiVRn never contained VUT-specific code. |
| VUT backend | Implemented in [`tracker-hub-vut`](../tracker-hub-vut); validated with three VUT trackers |
| Backend supervision | Implemented: config-driven spawn, restart with backoff, SIGTERM shutdown |
| Calibration engine | Implemented: one-shot solver with mount-offset estimation, continuous offset, and translation-only fallback; synthetic, end-to-end, and real-hardware tests pass |
| xrizer patch | Implemented in the local xrizer fork: metadata refresh, pose-based connection state, model/tracking-system names; SteamVR role assignment remains manual |

## Why this project exists

Upstream WiVRn has no VIVE Ultimate Tracker support. The trackers are useful
for PC-driven body tracking, but they are not exposed by the headset runtime:
they connect through the VUT dongle and the HTC SDK. A PC-side bridge can
expose them to standalone headsets such as Quest.

The first implementation was added in a WiVRn fork. It worked, but the
VUT-specific code and policy leaked into the VR runtime:

- VUT SDK IPC types and a VUT receiver thread lived in the server driver.
- The server configuration and dashboard grew VUT-specific settings.
- Calibration was tied to a dedicated VUT tracking origin.
- The VUT bridge binary and the MoToC calibration wrapper were built together
  with WiVRn.

That did not scale to other tracker technologies, and it kept the HTC SDK and
VUT-specific policy inside the runtime.

Tracker Hub separates that fork-only work from WiVRn:

- **Backends** acquire trackers and report native poses.
- **Tracker Hub core** owns identity, state, enable/power policy,
  calibration groups, and persistence.
- **WiVRn** only exposes a fixed pool of generic tracker devices and forwards
  HMD/controller reference poses.
- **xrizer** (locally built) reflects tracker state and roles to SteamVR.

The result is a WiVRn side that stays upstream-clean and does not need to know
what an "Ultimate Tracker" is. The same generic adapter can later carry
Lighthouse, SlimeVR, or other backends.

## The contract with WiVRn

- **WiVRn → Tracker Hub:** only the HMD and controller poses, in the HMD
  tracking origin, timestamped with `CLOCK_MONOTONIC` nanoseconds.
- **Tracker Hub → WiVRn:** all trackers in one simple format: stable ID,
  metadata (name, serial, role, battery, state), and poses already calibrated
  into the same HMD-origin frame.
- **Tracker Hub owns:** backends, calibration groups, roles, enable/disable,
  hardware power policy where supported, and persistence.

WiVRn does not need to know what a VIVE Ultimate Tracker is.

## Goals

- Aggregate multiple tracker technologies behind one module system.
- Calibrate tracker groups from different native spaces into the WiVRn
  reference frame, so Lighthouse trackers, VUT trackers, and other sources can
  be used at the same time.
- Be the single authority for tracker enable/disable and, where supported,
  hardware power state.
- Give WiVRn one simple, stable, versioned data format.
- Keep vendor SDKs, vendor licenses, and vendor exclusivity rules out of the
  core daemon and out of WiVRn.
- Allow backends to be developed as separate projects and in different
  languages.

## Non-goals (v1)

- Replacing WiVRn's HMD or controller tracking.
- Solving full-body IK or producing a skeleton. Tracker Hub outputs individual
  tracker poses, not a body solve.
- A Lighthouse backend. v1 targets VUT plus the common foundation; Lighthouse
  is the first post-v1 backend.
- Windows or macOS support.

## v1 scope

The first milestone is deliberately narrow:

1. `tracker-hub` core daemon (Rust) with the backend protocol, tracker
   registry, state persistence, and calibration groups.
2. `tracker-hub-vut` backend (separate binary, links the HTC SDK) that turns
   VUT SDK events into Tracker Hub backend events.
3. A generic Tracker Hub adapter in the local WiVRn fork. Upstream WiVRn has
   no VUT code to replace; the adapter adds a fixed pool of generic tracker
   slots and forwards HMD/controller reference poses.
4. One-shot and continuous calibration for the VUT group against the WiVRn
   HMD or a controller.
5. Per-tracker enable/disable, connection state, battery, and role metadata.
6. A fake backend and a replay tool for testing without hardware.

## Architecture at a glance

```text
VUT backend ─────┐
                 │  backend protocol
LH/SlimeVR ──────┼────────────────▶ tracker-hub core
(future)         │                    ├─ registry / state
                 │                    ├─ calibration groups
                 │                    └─ persistence
                 │                              │
                 │                              │ output protocol
                 │                              ▼
                 │                    WiVRn adapter
                 │                    ├─ fixed tracker slots
                 │                    └─ reference poses
                 │                              │
                 │                              ▼
                 │                    xrizer (local build)
```

See [`docs/architecture.md`](docs/architecture.md) for the full picture.

## Install (user-local)

For a normal desktop install:

```sh
./install.sh
```

This builds the release binaries, installs `tracker-hub`, `tracker-hubctl`,
and `tracker-hub-gui` to `$HOME/.local/bin`, creates a default
`~/.config/tracker-hub/config.toml` if needed, installs the systemd user unit
and a desktop entry, and enables/starts `tracker-hub.service`.

Useful options:

- `--no-build`: use the existing `target/release` binaries.
- `--no-service`: install files without enabling or starting the service.
- `--prefix DIR`: install under a different prefix.
- `TRACKER_HUB_VUT_BACKEND=/path/to/tracker-hub-vut`: use this backend when
  creating a new config.

Uninstall:

```sh
./uninstall.sh           # keep config, calibrations, and saved state
./uninstall.sh --purge   # remove those too
```

## Quick start (development)

```sh
cargo build

# Terminal 1: start the daemon in a temporary runtime directory.
XDG_STATE_HOME=/tmp/tracker-hub-state \
XDG_CONFIG_HOME=/tmp/tracker-hub-config \
cargo run -p tracker-hub-core -- --runtime-dir /tmp/tracker-hub

# Terminal 2: start the synthetic backend.
cargo run -p fake-backend -- --runtime-dir /tmp/tracker-hub --trackers 3

# Terminal 3: inspect and control trackers.
cargo run -p tracker-hubctl -- --runtime-dir /tmp/tracker-hub list
cargo run -p tracker-hubctl -- --runtime-dir /tmp/tracker-hub set-role fake:default/FAKE001 left_foot
cargo run -p tracker-hubctl -- --runtime-dir /tmp/tracker-hub set-enabled fake:default/FAKE000 false
```

The daemon creates `consumer.sock` and `backend.sock` under the runtime
directory. State is written to `$XDG_STATE_HOME/tracker-hub/state.json`.
A commented configuration file is available at
[`config.example.toml`](config.example.toml).

For interactive use, open the terminal dashboard:

```sh
tracker-hubctl dashboard
```

It shows live trackers, calibrated poses, and calibration progress. Use
`j`/`k` or the arrow keys to select a tracker, `h`/`l`/`r` to calibrate
against the HMD/left/right controller, `C` to toggle continuous mode,
`t` to refine only the offset with the last reference, `+`/`-` to change the
sample count, `e` to enable or disable it, `c` to cancel a calibration, and
`q` to quit.

There is also a desktop GUI:

```sh
cargo run -p tracker-hub-gui
```

It shows the tracker list, live pose and reference data, calibration progress,
and the same actions as the TUI. The sample count is a numeric field; the
default is 1500. The value is shared by the GUI, TUI, and CLI and saved in
`~/.config/tracker-hub/samples`. Check **Continuous** to make the
HMD/left/right calibration buttons start continuous mode instead of one-shot.
The GUI needs a graphical session (Wayland or X11) and connects to the same
consumer socket. Pass `--socket` or `--runtime-dir` if the Hub uses a
non-default path.

Run the test suite with:

```sh
cargo test --workspace
cargo clippy --workspace --all-targets -- -D warnings
```

## Calibration

With a real tracker backend and WiVRn sending reference poses, calibrate a
group by holding the selected tracker against the HMD:

```sh
tracker-hubctl calibrate vut:default vut:default/<serial> \
  --reference hmd --mode one_shot
tracker-hubctl status
```

The reference device can be `hmd`, `left_controller`/`left`, or
`right_controller`/`right`:

```sh
tracker-hubctl calibrate vut:default vut:default/<serial> \
  --reference left_controller --mode one_shot
```

If a controller reference always fails with a large orientation deviation, the
controller's orientation may be unreliable while it is held against the
tracker. Keep the rotation from the working HMD calibration and update only the
offset from the controller positions:

```sh
tracker-hubctl calibrate vut:default vut:default/<serial> \
  --reference left_controller --mode translation_only
```

`translation_only` requires an existing calibration and cannot estimate a
rotation by itself.

For a tracker firmly attached to the HMD, use `--mode continuous` after a
one-shot calibration. The calibration is saved to
`$XDG_CONFIG_HOME/tracker-hub/calibrations.json` and re-applied when the Hub
starts. Stop continuous mode with:

```sh
tracker-hubctl cancel vut:default
```

The fake backend does not emulate a matching HMD reference stream, so use the
`calibration_e2e` test for a hardware-free end-to-end check.

## Repository layout

```text
tracker-hub/
├── Cargo.toml                 # workspace
├── crates/
│   ├── tracker-hub-core/      # implemented: daemon, registry, sockets, state
│   ├── tracker-hub-protocol/  # implemented: framing, CBOR messages, poses
│   ├── tracker-hub-client/    # planned: reusable consumer/backend helpers
│   └── tracker-hubctl/        # implemented: CLI
├── backends/
│   └── vut/                   # separate project; links the HTC SDK
├── docs/
│   ├── architecture.md
│   ├── protocol.md
│   ├── calibration.md
│   ├── wivrn-integration.md
│   ├── vut-backend.md
│   ├── xrizer-integration.md
│   ├── roadmap.md
│   └── decisions.md
├── tools/
│   ├── fake-backend/
│   └── replay/
└── packaging/
    └── systemd/
```

The VUT backend may live in its own repository. It is listed here for clarity
only.

## Design documents

- [`docs/overview.ja.md`](docs/overview.ja.md) — Japanese overview and study
  guide.
- [`docs/architecture.md`](docs/architecture.md) — components, data model,
  lifecycle, failure handling.
- [`docs/protocol.md`](docs/protocol.md) — wire protocol for consumers and
  backends.
- [`docs/calibration.md`](docs/calibration.md) — calibration groups, math,
  persistence, and UX.
- [`docs/wivrn-integration.md`](docs/wivrn-integration.md) — the thin WiVRn
  adapter and the removal of fork-only VUT code.
- [`docs/vut-backend.md`](docs/vut-backend.md) — the VUT backend, SDK
  isolation, and power control.
- [`docs/xrizer-integration.md`](docs/xrizer-integration.md) — local xrizer
  changes for hotplug and roles.
- [`docs/roadmap.md`](docs/roadmap.md) — phased implementation plan.
- [`docs/hardware-validation.md`](docs/hardware-validation.md) — full-stack
  hardware test checklist.
- [`docs/decisions.md`](docs/decisions.md) — accepted architecture decisions.

## Design principles

1. **One clock, one coordinate convention.** Every pose inside Tracker Hub is
   OpenXR-convention (right-handed, +X right, +Y up, −Z forward, metres) and
   timestamped with `CLOCK_MONOTONIC` nanoseconds. Backends convert at their
   edge.
2. **Backends do not calibrate.** A backend reports poses in its own native
   space and lets the core apply the group transform.
3. **The core owns state.** Enable/disable, roles, calibration, and
   persistence belong to the core, not to a backend or to WiVRn.
4. **Fixed slots at the OpenXR boundary.** Monado cannot add devices during a
   session. WiVRn exposes a fixed pool of generic tracker devices and the core
   fills those slots as trackers appear and disappear.
5. **Vendor isolation.** The HTC SDK is linked only into the VUT backend. The
   core and WiVRn do not depend on it.
6. **Separate projects, one protocol.** Backends are separate processes and
   may be written in any language. The protocol is the contract.

## Related projects

- [WiVRn](https://github.com/WiVRn/WiVRn) — the VR streaming server.
- [xrizer](https://github.com/Supreeeme/xrizer) — OpenXR to OpenVR bridge.
- [MoToC](https://github.com/galister/motoc) — Monado tracking origin
  calibrator. Its sampled and continuous calibration methods are the reference
  for this project.
- [OpenVR-SpaceCalibrator](https://github.com/pushrax/OpenVR-SpaceCalibrator) —
  the original calibration math.
- [libsurvive](https://github.com/cntools/libsurvive) — a future Lighthouse
  backend.
- [SlimeVR](https://github.com/SlimeVR/SlimeVR-Server) — a future backend.

## License

Tracker Hub is licensed under **GPL-3.0-or-later**. See [`COPYING`](COPYING).

The HTC SDK is **not** part of this repository and must not be redistributed
with the core. The VUT backend is a separate project with its own licensing
obligations.
