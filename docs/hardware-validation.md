# Hardware validation

This is the checklist for validating the full stack with real hardware:

- HTC VIVE Ultimate Tracker dongle and trackers
- a standalone headset running the WiVRn client
- Tracker Hub + tracker-hub-vut
- the local WiVRn build with the Tracker Hub adapter
- the local xrizer build

The legacy `wivrn-vut-bridge` and `wivrn-vut-calibrate` are gone. Do not use
them; they are not part of the current WiVRn build.

## 1. Build and install

### WiVRn

The current local package no longer contains VUT files. Installing it removes
the stale entries from the previous `wivrn-local` package.

```sh
cd "/mnt/data/Programming Projects/WiVRn"
./Update.sh
```

This needs your sudo password. After it finishes, check that the old files are
gone:

```sh
ls /usr/bin/wivrn-vut-bridge /usr/bin/wivrn-vut-calibrate \
   /usr/lib/wivrn/libultimate-tracker.so \
   /usr/lib/systemd/user/wivrn-vut-bridge.service 2>/dev/null
```

All four should be missing.

### Tracker Hub

The easiest install is:

```sh
cd "/mnt/data/Programming Projects/tracker-hub"
./install.sh
```

This builds the release binaries and installs `tracker-hub`, `tracker-hubctl`,
and `tracker-hub-gui` to `$HOME/.local/bin`, creates a default config, and
enables/starts the systemd user service.

For a manual build:

```sh
cargo build --release --workspace
```

Binaries:

- `target/release/tracker-hub`
- `target/release/tracker-hubctl`
- `target/release/tracker-hub-gui`

### VUT backend

```sh
cd "/mnt/data/Programming Projects/tracker-hub-vut"
cmake -S . -B build \
  -DULTIMATE_TRACKER_SDK_DIR="/mnt/data/Programming Projects/vive-ultimate-tracker-sdk"
cmake --build build
```

The SDK library is copied next to the binary and found through `$ORIGIN`
RPATH.

### xrizer

```sh
cd "/mnt/data/Programming Projects/xrizer"
cargo install --path xbuild   # once, provides `cargo xbuild`
cargo xbuild --release
```

The generated runtime directory is under `target/release/`, with an
`openvrpaths.vrpath` file and the `bin/linux64/vrclient.so` symlink. Point the
game or `VR_OVERRIDE` at that directory.

## 2. Configure Tracker Hub

Create `~/.config/tracker-hub/config.toml`:

```toml
[hub]
log_level = "info"

[backends.vut]
enabled = true
exec = "/mnt/data/Programming Projects/tracker-hub-vut/build/tracker-hub-vut"
args = []
restart = true
```

The core sets `TRACKER_HUB_BACKEND_SOCKET` for the child. The default
consumer socket is `$XDG_RUNTIME_DIR/tracker-hub/consumer.sock`.

`install.sh` creates this file and starts the service. If you prefer to manage
it yourself:

```sh
systemctl --user daemon-reload
systemctl --user enable --now tracker-hub.service
```

For a manual run:

```sh
tracker-hub
# or, from the build tree:
./target/release/tracker-hub
```

If `--config` is omitted, the core reads
`$XDG_CONFIG_HOME/tracker-hub/config.toml` automatically. Pass `--config` to
use a different file.

## 3. Close VIVE Hub

VIVE Hub and the VUT backend both need exclusive access to the tracker dongle.

```sh
systemctl --user stop vivehub 2>/dev/null || true
pkill -f 'tracker_server --foreground' 2>/dev/null || true
```

The core will restart the VUT backend if it exits. When VIVE Hub is closed, the
next retry should succeed.

## 4. WiVRn configuration

Set the tracker slot pool in the WiVRn configuration or dashboard:

```json
{
	"tracker-slots": 8,
	"tracker-reference-rate": 100
}
```

Start WiVRn and connect the headset. The dashboard should list the Tracker Hub
slots; the Hub fills them with the VUT trackers.

Check the server log for:

```text
Tracker Hub: connected to ...
```

## 5. First tracker check

With the dongle connected and the trackers powered on:

```sh
tracker-hubctl status
tracker-hubctl list
```

Expected:

- one source, `vut:default`
- each tracker has the SDK serial and a battery reading
- connected state follows the tracker pose

If the VUT backend failed to start, the core log shows the SDK error and the
retry backoff. Check that VIVE Hub is closed and the dongle is connected.

### Dashboard

For everyday use, the terminal dashboard avoids typing commands:

```sh
tracker-hubctl dashboard
```

- `j`/`k` or arrow keys: select a tracker
- `h` / `l` / `r`: one-shot calibrate against the HMD / left / right controller
- `C`: toggle continuous mode for the `h`/`l`/`r` keys
- `t`: refine the offset with the last reference, keeping the previous rotation
- `+` / `-`: change the calibration sample count (default 1500)

The sample count is shared by the GUI, TUI, and CLI. It is saved in
`~/.config/tracker-hub/samples`; the first run uses 1500.
- `e`: enable or disable the selected tracker
- `c`: cancel the selected tracker's calibration
- `q`: quit

### Desktop GUI

The egui desktop GUI provides the same controls with a mouse:

```sh
tracker-hub-gui
# or, from the build tree:
./target/release/tracker-hub-gui
```

Use the **Samples** field to change the sample count. Check **Continuous** to
make the calibration buttons start continuous mode for a tracker attached to
the reference. The GUI connects to the default consumer socket; pass `--socket`
or `--runtime-dir` for a non-default Hub.

The dashboard also shows the selected tracker's calibrated position, which is
useful for identifying units and checking that the tracker moves with the
reference device.

### Identifying a tracker

The serial numbers are not printed on the hardware. To find which tracker is
which, move one tracker at a time and watch the calibrated play-space position:

```sh
tracker-hubctl poses --seconds 10
```

The `X Y Z` values update once per second. The tracker that moves is the one
whose ID you should use in the calibration command. A tracker that stays still
while another moves is not the calibration tracker.

This also shows whether the tracker is close to the reference device. A HMD
calibration must already be loaded for the positions to be meaningful.

## 6. Calibration

Start with the HMD tracked and the WiVRn session running. Hold the selected
tracker firmly against the HMD and move slowly in figure eights.

```sh
tracker-hubctl calibrate vut:default vut:default/<serial> \
  --reference hmd --mode one_shot
```

The reference can be the HMD or a controller:

```sh
# Left controller: hold the tracker against the left controller grip
tracker-hubctl calibrate vut:default vut:default/<serial> \
  --reference left_controller --mode one_shot

# Right controller
tracker-hubctl calibrate vut:default vut:default/<serial> \
  --reference right_controller --mode one_shot
```

The command prints progress and the final deviation. Then:

```sh
tracker-hubctl status
```

Expected:

- state `calibrated`
- a small deviation (a few centimetres and a few degrees)
- trackers aligned with the play space

If calibration fails:

| Message | Action |
| --- | --- |
| `not enough samples` | The WiVRn session may not be running, or reference frames are not arriving. Check the WiVRn log for `Tracker Hub`. |
| `degenerate motion` | Rotate around all axes; pure translation is not enough. |
| `calibration result is invalid: RMS deviation ...` | The reference device and the tracker did not move together. Check that you are holding the tracker named in the command, and hold it firmly against the reference device. If the angle is large but the position error is small, use `--mode translation_only` after a working HMD calibration. |
| `calibration result is invalid: implausible translation` | The motion was too small or one-sided. Move the pair over a larger volume and rotate it more. |
| wrong alignment | The mount offset is included in the calibration. Hold the tracker closer to the reference point, or recalibrate. |

### Controller reference and translation-only mode

When a controller is the reference, its orientation can be noisy while it is
held against the tracker, even though its position is accurate. If a one-shot
calibration reports a small position deviation but a large angle deviation:

```sh
tracker-hubctl calibrate vut:default vut:default/<serial> \
  --reference left_controller --mode translation_only
```

This keeps the rotation from the existing calibration and updates only the
offset from the sampled positions. Run a full HMD calibration first; the
dashboard `t` key does the same thing after a controller attempt.

### Continuous mode

For a tracker firmly attached to the HMD, run a one-shot first, then:

```sh
tracker-hubctl calibrate vut:default vut:default/<serial> \
  --reference hmd --mode continuous
```

The command starts continuous mode and returns after the first status. Stop it
with:

```sh
tracker-hubctl cancel vut:default
```

Use a rigid mount. Velcro or rubber bands can cause overcorrection during fast
movement.

## 7. SteamVR / xrizer

Launch SteamVR or the game through xrizer. Verify:

- the trackers appear as generic trackers
- names show the Tracker Hub name and role, for example
  `Tracker Hub: VIVE Ultimate Tracker ABC123 (left foot)`
- disconnecting a tracker makes SteamVR report it disconnected
- reconnecting it brings it back without restarting the game

SteamVR body-part roles are assigned manually in SteamVR's "Manage Trackers"
UI. The role is included in the tracker name to make this easier.

## 8. Hotplug and state tests

| Test | Expected |
| --- | --- |
| Power a tracker off | Hub marks it disconnected; WiVRn/xrizer follow. |
| Power it on again | Hub marks it connected; poses resume. |
| Disable a tracker from the WiVRn dashboard | Poses stop; the tracker remains connected but disabled. |
| Enable it again | Poses resume. |
| Restart the VUT backend | Core restarts it; trackers reconnect and metadata is resent. |
| Restart Tracker Hub | WiVRn reconnects; saved calibration is re-applied. |
| Touch / recenter the play space | If the HMD origin jumps, the Hub marks groups degraded; recalibrate. |

## 9. Logs

- Tracker Hub (manual): the terminal running `tracker-hub`
- Tracker Hub (service): `journalctl --user -u tracker-hub -f`
- WiVRn: `journalctl --user -u wivrn -f`
- VUT backend: its stdout/stderr is inherited by Tracker Hub
- Calibration/state: `tracker-hubctl status`
- xrizer: the game log; use `RUST_LOG=debug` if needed

## 10. Known limitations

- Calibration includes the mount offset of the calibration tracker. See
  [`calibration.md`](calibration.md).
- Continuous mode uses a low blend factor and correction threshold; explicit
  velocity gating is future work.
- Empty tracker slots remain visible as disconnected devices. Reduce
  `tracker-slots` if the SteamVR list is too noisy.
- SteamVR tracker roles are manual.
- VIVE Hub and the VUT backend cannot run at the same time.
