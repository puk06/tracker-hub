# Calibration

Calibration is the part of Tracker Hub that maps each tracker technology's
native coordinate space into the WiVRn reference frame. This document defines
the group model, the reference frame, the solver, persistence, and the user
workflow.

The math follows the proven approach used by
[MoToC](https://github.com/galister/motoc) and
[OpenVR-SpaceCalibrator](https://github.com/pushrax/OpenVR-SpaceCalibrator).
The exact conventions must be validated against those implementations with
synthetic data before shipping.

> **Implementation:** one-shot and continuous calibration live in
> `crates/tracker-hub-core/src/calibration/`. Synthetic solver tests and an
> end-to-end test (backend → core → consumer) pass. The mount-offset caveat
> below still applies, and real-hardware tuning is pending.

- [1. Goals](#1-goals)
- [2. Frames, clocks, and notation](#2-frames-clocks-and-notation)
- [3. Calibration groups](#3-calibration-groups)
- [4. Reference frame](#4-reference-frame)
- [5. Calibration modes](#5-calibration-modes)
- [6. One-shot sampled method](#6-one-shot-sampled-method)
- [7. Continuous method](#7-continuous-method)
- [8. Sample validation](#8-sample-validation)
- [9. Persistence and invalidation](#9-persistence-and-invalidation)
- [10. HMD resets and drift](#10-hmd-resets-and-drift)
- [11. Mount-offset caveat](#11-mount-offset-caveat)
- [12. User workflow](#12-user-workflow)
- [13. Testing](#13-testing)
- [14. Future work](#14-future-work)

## 1. Goals

- Let trackers from different technologies share one play space.
- Calibrate each technology independently, so VUT and Lighthouse groups can
  coexist.
- Reuse saved calibrations across sessions when the underlying spaces are
  unchanged.
- Recover gracefully from tracking resets and tracker reconnects.
- Keep the solver deterministic and testable.

Non-goals:

- Full-body IK.
- Estimating body proportions.
- Calibrating WiVRn's HMD or controllers themselves.
- Replacing the user's play-space boundary.

## 2. Frames, clocks, and notation

### 2.1 Frames

- **Native frame**: the coordinate space in which a backend reports tracker
  poses. Each source has its own native frame.
- **Reference frame**: the common frame used by the consumer. In v1 this is
  the WiVRn **HMD tracking origin**, the same origin used by
  `wivrn_generic_tracker`.
- **Stage frame**: the room-scale OpenXR reference space. It is a consumer
  concept and is not used by the core in v1. It may be added later for VMC or
  other outputs.

### 2.2 Clock

All timestamps are `CLOCK_MONOTONIC` nanoseconds. Backends convert at their
edge. The core pairs tracker samples with reference frames by timestamp, not
by arrival order.

### 2.3 Notation

A rigid transform is `T = (R, t)` where `R` is a unit quaternion and `t` is a
translation in metres. Composition and inverse:

```text
T1 * T2 = (R1 * R2, R1 * t2 + t1)
T^-1    = (R^-1, -R^-1 * t)
```

A pose of device `X` in frame `F` is written `T_X^F`.

The group transform is `T_native^ref`: it maps a pose in the native frame to
the reference frame.

```text
T_tracker^ref = T_native^ref * T_tracker^native
```

## 3. Calibration groups

A calibration group is a set of trackers that share one native frame. All
trackers in a group use the same transform.

Examples:

| Source | Group | Why |
| --- | --- | --- |
| VUT dongle / map | `vut:default` | All VUT trackers live in one SDK map. |
| Lighthouse space | `lighthouse:lh0` | All LH devices share the base-station space. |
| SlimeVR server | `slimevr:server` | The SlimeVR server defines one space. |

If two VUT dongles expose independent maps, they are two sources and two
groups. If a backend cannot prove that two trackers share a space, it must
register separate sources.

### 3.1 Group identity

The group ID is derived from the source ID:

```text
group_id = source_id
```

The source ID is stable across restarts. The backend may attach a
`space_fingerprint` that changes when the native map is recreated. A saved
calibration is only valid for the same fingerprint.

### 3.2 Calibration tracker

One tracker in the group is used as the physical reference during
calibration. It is called the **calibration tracker**. The transform computed
from that tracker applies to the whole group.

For a one-shot calibration, the user holds the calibration tracker against
the reference device (usually the HMD) and moves both together.

For continuous calibration, the calibration tracker is firmly attached to the
reference device.

## 4. Reference frame

v1 uses the WiVRn HMD tracking origin.

Why:

- It is directly available from `xrt_device_get_tracked_pose`.
- `wivrn_generic_tracker` already uses it.
- WiVRn can attach Hub trackers to the HMD's `xrt_tracking_origin` without a
  dedicated origin or a Monado tracking-origin offset.
- Stage/local transforms are applied uniformly by the space overseer.

The consumer sends `reference_frame` messages with HMD and controller poses
in this frame. The core uses the HMD pose by default. The user may choose a
controller instead, for example when the HMD is difficult to reach.

### 4.1 Stage mode (future)

A future consumer option may request stage-space output. The consumer would
send stage-relative poses and WiVRn would attach Hub trackers to an origin
aligned with stage. The core protocol already has a `reference_space` field
so this can be added without a breaking change.

## 5. Calibration modes

| Mode | Use case | Result |
| --- | --- | --- |
| `none` | Development, or a source already in the reference frame | Identity transform |
| `one_shot` | Normal setup | Fixed transform |
| `continuous` | A tracker permanently attached to the HMD | Smoothly updated transform |
| `translation_only` | The reference device's orientation is noisy, but its position is reliable | Rotation kept from the previous calibration; offset updated |

A group can start in `one_shot` and later switch to `continuous` without
recalibrating from scratch, provided the same calibration tracker is still
attached.

`translation_only` is a fallback for controller references. It requires an
existing calibration, keeps that calibration's rotation, and computes the
offset from the sampled positions only. This is useful when the tracker or the
reference device is handled in a way that makes orientation tracking noisy but
position tracking stays accurate. It cannot determine a rotation on its own.

## 6. One-shot sampled method

### 6.1 Input

Collect `N` pairs of simultaneous poses:

- `A_i`: reference device pose in the reference frame (HMD or controller).
- `B_i`: calibration tracker pose in the native frame.
- `t_i`: timestamp.

The two devices must be rigidly held together for the whole collection. The
user should move slowly and rotate around all axes.

### 6.2 Model

Assume a constant rigid transform `X` such that:

```text
A_i = X * B_i
```

`X` includes both the group transform and the physical mount offset between
the tracker and the reference device. See
[Mount-offset caveat](#11-mount-offset-caveat).

### 6.3 Rotation solve

For every pair of samples `(i, j)`, compute the relative rotations:

```text
dA_ij = R_Ai * R_Aj^T
dB_ij = R_Bi * R_Bj^T
```

For a rigidly coupled pair, the relative rotation axes satisfy:

```text
axis(dA_ij) ≈ R_X * axis(dB_ij)
```

where `axis(d)` is the normalized axis of the rotation matrix `d`:

```text
axis(d) = normalize(d32 - d23, d13 - d31, d21 - d12)
```

Reject pairs whose rotation angle is too small or whose axis is degenerate.
The angle is:

```text
angle(d) = acos((trace(d) - 1) / 2)
```

Require `angle > 0.4 rad` (about 23°) for both `dA` and `dB`.

Solve for `R_X` with the Kabsch/SVD method:

```text
H = Σ axis(dB_ij) * axis(dA_ij)^T
H = U * S * V^T
R_X = V * diag(1, 1, det(V * U^T)) * U^T
```

The implementation must match the convention used by MoToC's
`SampledMethod::calibrate_rotation`. A unit test with a known synthetic
rotation is mandatory.

### 6.4 Translation solve

With `R_X` fixed, solve `t_X` from:

```text
A_i.position ≈ R_X * B_i.position + t_X
```

MoToC uses a pairwise least-squares formulation that reduces the influence of
the constant mount offset. The implementation should follow
`SampledMethod::calibrate_translation` directly rather than re-derive the
normal equations, and it must be validated against a synthetic transform.

### 6.5 Acceptance

Reject the calibration if:

- fewer than the minimum number of valid pairs were collected,
- the rotation solve has a high residual,
- the translation norm is larger than 100 m (an obvious anomaly),
- the resulting quaternion is not finite or has a determinant other than +1.

On rejection, keep the previous transform, report `calibration_failed`, and
suggest retrying.

### 6.6 Result

On success, the applied group transform is:

```text
T_applied = X
```

As noted in [Mount-offset caveat](#11-mount-offset-caveat), `X` equals
`M * T_native^ref`, where `M` is the physical mount transform of the
calibration tracker. v1 applies `X` to the whole group and therefore
inherits the mount-offset error. Persist it and apply it to every tracker in
the group.

## 7. Continuous method

Continuous mode keeps the calibration tracker attached to the reference
device and corrects the group transform slowly.

### 7.1 Inputs

- Current group transform `T`.
- Calibration tracker pose `B` in the native frame.
- Reference device pose `A` in the reference frame.
- Velocities are not yet used for gating; Phase 4 relies on the correction
  magnitude and a small blend factor.

### 7.2 Update

Predict the reference pose from the tracker:

```text
A' = T * B
```

Compute the correction in the reference frame:

```text
D = A * A'^-1
```

If `D` is small and the devices are moving slowly, blend it into `T`:

```text
T ← slerp(I, D, α) * T
```

with a small `α` (default 0.02). This is the same idea as MoToC's
`OffsetMethod`.

### 7.3 Motion gating

Do not update while the devices move too fast, because different tracking
technologies predict motion differently. MoToC uses thresholds around:

- linear speed below 0.25 m/s,
- angular speed below 16°/s.

Phase 4 uses the correction magnitude and a small blend factor (`0.02`) to
avoid overcorrection. Explicit per-frame velocity gating is future work and is
a tuning item for real hardware.

The exact thresholds are configuration values. When exceeded, hold the
current transform and report "moving too fast" in the calibration status.

### 7.4 Anomaly handling

If the correction `D` is large (for example more than 1 m or 45°), treat it as
a tracking anomaly:

- ignore the update,
- if the anomaly persists for 5 seconds, reset the continuous state and
  either re-run the one-shot solver or mark the group `degraded`.

This matches MoToC's anomaly behavior.

### 7.5 When to use continuous mode

Only when the calibration tracker is firmly attached to the reference device
with a mount that does not flex. Velcro or rubber bands can introduce
overcorrections during fast movement.

## 8. Sample validation

The core rejects samples when:

- the timestamp is outside the accepted window,
- `relation_flags` has no valid orientation or position,
- any float is NaN or infinite,
- the quaternion norm is below 0.1,
- the tracker is disabled or disconnected,
- the reference device is not tracked.

The core also rejects a pose if the tracker moved unrealistically far between
samples; this usually indicates a tracking glitch or a map reset.

## 9. Persistence and invalidation

### 9.1 Saved data

For each group, persist:

```json
{
  "mode": "one_shot",
  "state": "calibrated",
  "reference": "hmd",
  "calibration_tracker": "vut:default/ABC123",
  "space_fingerprint": "map-2026-12-13",
  "hmd_serial": "QUEST-...",
  "transform": {
    "position": [0.0, 0.0, 0.0],
    "orientation": [0.0, 0.0, 0.0, 1.0]
  },
  "deviation_m": 0.008,
  "deviation_deg": 0.5,
  "updated_at": "2026-12-13T12:00:00Z"
}
```

### 9.2 Load rules

- If the group exists and the space fingerprint matches, apply it.
- If the fingerprint is missing or changed, mark the group `degraded` and do
  not apply the transform. The user can recalibrate or explicitly reuse the
  old transform.
- If the HMD serial changed, mark the group `degraded`. The user may still
  reuse the transform if the play space is the same.
- If the calibration tracker is missing, keep the transform; it is still
  valid for the group.
- If the reference space changed (for example HMD origin changed to stage),
  invalidate.

### 9.3 Reset

`tracker-hubctl calibrate --reset` clears the group transform before
calibrating. `tracker-hubctl forget <group>` removes the saved entry.

## 10. HMD resets and drift

Because v1 uses the HMD tracking origin, a HMD tracking reset moves the HMD
and controllers but not the tracker groups. The core must detect this.

Detection signals:

- a large discontinuity in the HMD pose while the calibration tracker is
  stationary,
- a reference frame timestamp gap,
- the consumer explicitly reporting a reference-space reset.

Response:

- mark affected groups `degraded`,
- stop applying continuous corrections,
- notify the consumer and the user,
- offer `tracker-hubctl calibrate --group <group>` or, if a continuous
  tracker is attached, restart continuous mode.

Do not silently warp tracker poses to compensate. A wrong warp is worse than
a visible "needs recalibration" state.

## 11. Mount-offset caveat

The sampled method solves `X = M * T`, where:

- `T` is the desired native-to-reference transform,
- `M` is the physical transform between the calibration tracker and the
  reference device.

If the tracker is held exactly at the reference origin with the same
orientation, `M ≈ I` and `X ≈ T`. In practice, `M` is not identity:

- holding a tracker against the front of an HMD introduces a forward offset,
- attaching a tracker to the top of an HMD introduces an upward offset,
- mounting with a bracket introduces a fixed offset and rotation.

The resulting error is a systematic shift of the whole group. This is the
same limitation as MoToC. Mitigations:

1. Use a dedicated calibration tracker and hold it at the reference point.
2. For continuous mode, use a tracker that is mounted at the reference origin
   or accept the offset.
3. Provide a future option to enter a known mount offset `M` and solve for
   `T = M^-1 * X`.
4. Provide a future multi-point calibration that estimates `M` and `T`
   together.

Document this clearly in the UI. Do not claim millimetre accuracy.

## 12. User workflow

### 12.1 One-shot

```sh
tracker-hubctl status
tracker-hubctl calibrate vut:default vut:default/ABC123 \
  --reference hmd --mode one_shot
```

The reference can be `hmd`, `left_controller`/`left`, or
`right_controller`/`right`. For a left-controller calibration, hold the
tracker against the left controller's grip pose:

```sh
tracker-hubctl calibrate vut:default vut:default/ABC123 \
  --reference left_controller --mode one_shot
```

The CLI/TUI should:

1. Show which tracker to hold and which device to hold it against.
2. Wait a few seconds before sampling so the user can get into position.
3. Display progress and motion guidance.
4. Report the residual deviation.
5. Save the transform on success.

### 12.2 Continuous

```sh
tracker-hubctl calibrate \
  --group vut:default \
  --tracker vut:default/ABC123 \
  --reference hmd \
  --mode continuous
```

Use only when the tracker is firmly attached to the HMD. The CLI should warn
about flexible mounts.

### 12.3 Multiple groups

Calibrate each group independently:

```sh
tracker-hubctl calibrate --group vut:default --tracker vut:default/ABC123 --reference hmd
tracker-hubctl calibrate --group lighthouse:lh0 --tracker LHR-XXXX --reference hmd
```

The order does not matter. Both groups end up in the same reference frame.

### 12.4 Roles

Roles are independent of calibration:

```sh
tracker-hubctl set-role vut:default/ABC123 left_foot
tracker-hubctl set-role vut:default/DEF456 right_foot
tracker-hubctl set-role vut:default/GHI789 hip
```

## 13. Testing

### 13.1 Synthetic solver tests

Generate a known transform `T`, a random motion trajectory, and samples:

```text
A_i = T * B_i
```

Add noise and outliers. Assert that the solver recovers `T` within a tight
tolerance. Test:

- pure translation,
- pure rotation,
- combined transforms,
- noisy data,
- degenerate motion (too little rotation),
- a deliberately bad sample set.

### 13.2 Replay tests

Record real `reference_frame` and `tracker_pose` streams with
`tools/replay`. Re-run the solver and compare with the online result. This is
how the implementation is tuned without hardware.

### 13.3 Online tests

- One-shot with a real VUT tracker and HMD.
- Continuous with a tracker attached to the HMD.
- Two groups (VUT + Lighthouse) in the same session, once the LH backend
  exists.
- Reconnect during calibration.
- HMD reset during continuous mode.

## 14. Future work

- Stage-space calibration and output.
- Known mount offset input.
- Multi-point calibration that estimates the mount offset.
- Automatic calibration-tracking selection based on motion correlation.
- Per-tracker local offsets for trackers mounted at an angle.
- Calibration quality score and drift logging.
