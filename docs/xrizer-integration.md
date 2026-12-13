# xrizer integration

xrizer is the OpenXR-to-OpenVR bridge used by SteamVR applications. Tracker
Hub relies on a locally built xrizer so that tracker hotplug and metadata are
visible to SteamVR.

This document describes the current behavior, the gaps, and the minimal local
patch.

> **Implementation status:** the local xrizer fork refreshes generic tracker
> metadata in place, reports connection state from pose validity with a
> one-second timeout, exposes the Tracker Hub name as the OpenVR model number,
> and uses `tracker_hub` as the tracking system name. SteamVR body-part roles
> remain manual; Tracker Hub includes the role in the tracker name to make
> assignment easier.

- [1. Current behavior](#1-current-behavior)
- [2. Gaps](#2-gaps)
- [3. Goals](#3-goals)
- [4. Naming convention](#4-naming-convention)
- [5. Patch plan](#5-patch-plan)
- [6. SteamVR roles](#6-steamvr-roles)
- [7. Testing](#7-testing)
- [8. Upstreamability](#8-upstreamability)

## 1. Current behavior

Relevant code:

| File | Behavior |
| --- | --- |
| `src/input/devices.rs` | `create_monado_generic_trackers()` enumerates Monado xdevs, filters names containing `tracker` or serials listed in `XRIZER_TRACKER_SERIALS`, creates `GenericTracker` devices, and sets `connected = true`. |
| `src/input/devices.rs` | `get_generic_tracker_pose()` locates the xdev space and converts the relation to an OpenVR pose. |
| `src/input/devices.rs` | `is_tracked_device_connected()` reads `TrackedDevice::connected`. |
| `src/input.rs` | `create_monado_generic_trackers()` is called from `interaction_profile_changed()`, not every frame. |
| `openvr/src/convert.rs` | An invalid OpenXR pose becomes `bPoseIsValid = false`, `bDeviceIsConnected = false`, `eTrackingResult = Running_OutOfRange`. |

The existing behavior is enough for a fixed set of trackers that are present
before the session starts. It is not enough for Tracker Hub.

## 2. Gaps

### 2.1 No metadata refresh

`create_monado_generic_trackers()` runs when the interaction profile changes.
If a Tracker Hub tracker appears in a slot after that, xrizer keeps the old
name and serial. The xdev count is fixed by WiVRn, so the xdev list itself
does not change; only the metadata does.

### 2.2 Phantom connected trackers

`create_monado_generic_trackers()` sets `connected = true` for every xdev in
the list. Empty Tracker Hub slots are still xdevs, so xrizer reports them as
connected even when no tracker is present. The pose conversion correctly
returns `bDeviceIsConnected = false`, but `is_tracked_device_connected()` and
some SteamVR paths use the cached `connected` flag.

### 2.3 No role metadata

Tracker Hub knows which tracker is the hip, left foot, and so on. OpenVR does
not have a body-part role API; SteamVR stores tracker roles separately. At
minimum, xrizer should expose a meaningful name so the user can identify the
tracker in SteamVR.

## 3. Goals

- Update generic tracker metadata when Tracker Hub state changes.
- Report `connected` based on actual pose validity, not on xdev existence.
- Expose the Tracker Hub role in the OpenVR device name (and optionally in a
  SteamVR role helper).
- Keep the patch small and behind the existing `monado` feature.

Non-goals:

- Implementing full-body IK.
- Replacing SteamVR's tracker role UI.
- Changing xrizer's controller or HMD behavior.

## 4. Naming convention

WiVRn sets the xdev name and serial from Tracker Hub metadata.

Recommended:

```text
name   = "Tracker Hub: <tracker name> (<role>)"
serial = "th-<sanitized tracker id>"
```

Examples:

```text
name   = "Tracker Hub: VIVE Ultimate Tracker ABC123 (left foot)"
serial = "th-vut-ABC123"
```

Rules:

- The name must contain the word `tracker` (case-insensitive) so the current
  xrizer filter matches it.
- The serial must be stable for the physical tracker. Do not include the role
  in the serial.
- The role is a lowercase string: `hip`, `left_foot`, `right_foot`, and so on.
- If the role is `none`, omit the parenthesized suffix.

xrizer can parse the trailing `(<role>)` from the name if it needs the role.

## 5. Patch plan

### 5.1 Make `GenericTracker` state mutable

Current:

```rust
GenericTracker {
    space: xr::Space,
    serial: CString,
}
```

Change to something like:

```rust
GenericTracker {
    space: xr::Space,
    serial: Mutex<CString>,
    name: Mutex<CString>,
    connected: AtomicBool,
    last_valid_ns: AtomicU64,
}
```

Or keep the metadata in a separate side table keyed by xdev ID. The exact
shape is an implementation detail; the requirement is that metadata and
connection state can change without recreating the device.

### 5.2 Refresh metadata

Add a function that enumerates the Monado xdev list and updates existing
generic trackers:

```text
for each xdev:
    if it matches the tracker filter:
        find or create a GenericTracker entry
        update name and serial
        update role (parsed from the name)
```

Call it:

- on connection to the WiVRn session,
- when the xdev list generation changes (if Monado exposes one),
- periodically at a low rate (for example 1 Hz) as a fallback,
- or on a new Tracker Hub event if xrizer gains a way to receive one.

Do not recreate the device on every refresh; that would break SteamVR's
device indices and role assignments.

### 5.3 Connection state

In `get_generic_tracker_pose()`:

```rust
let (location, velocity) = space.relate(...)?;
let valid = location.location_flags.contains(
    xr::SpaceLocationFlags::POSITION_VALID
        | xr::SpaceLocationFlags::ORIENTATION_VALID,
);
tracker.connected.store(valid, Ordering::Relaxed);
```

Also update `last_valid_ns` when valid. In
`is_tracked_device_connected()`, return `connected.load()`.

If a tracker has not produced a valid pose for a timeout (for example 1
second), mark it disconnected even if xrizer has not queried it recently. This
can be done in `frame_start_update()`.

### 5.4 Hide or mark empty slots

Two options:

1. **Keep the slot and report disconnected.** Simple and stable. SteamVR
   shows a few disconnected trackers. The user can reduce `tracker-slots` to
   match the expected number.
2. **Do not expose slots without a valid pose.** This requires delaying the
   device creation until a pose arrives, which changes OpenVR device indices
   and may confuse SteamVR.

For v1, option 1 is recommended. Option 2 can be added later if the phantom
devices are a problem.

### 5.5 Role parsing

If the role is needed inside xrizer, parse the suffix:

```text
"Tracker Hub: VIVE Ultimate Tracker ABC123 (left foot)"
                                                    ^ role
```

Map `left foot` to `left_foot`, and so on. Do not fail if the suffix is
missing.

## 6. SteamVR roles

OpenVR's `ETrackedControllerRole` only defines:

```text
Invalid, LeftHand, RightHand, OptOut, Treadmill, Stylus
```

It does not define hip, feet, chest, and so on. SteamVR stores tracker roles in
`steamvr.vrsettings` under the `trackers` section, keyed by serial. VRChat and
other applications read those roles through SteamVR.

Options:

1. **Manual assignment.** The user opens SteamVR's "Manage Trackers" UI and
   assigns roles. This works today and is the least invasive option. Good
   names make it easier.
2. **Helper tool.** A small `xrizer-tracker-roles` script or `tracker-hubctl`
   command writes the `trackers` section of `steamvr.vrsettings` from Tracker
   Hub roles. This is convenient but invasive: it edits SteamVR's config and
   may require a SteamVR restart. It should be opt-in and back up the file.
3. **Wait for an OpenVR/SteamVR API.** There is no body-role API today.

For v1, implement option 1 and expose good names. Add option 2 only if the
manual workflow is painful.

## 7. Testing

1. Start xrizer with no Hub trackers. Verify no crash and an empty or
   disconnected tracker list.
2. Start the Hub + fake backend with two trackers. Verify they appear with
   the expected names and serials.
3. Add a third fake tracker during the session. Verify it appears without
   restarting xrizer (after the metadata refresh).
4. Remove a tracker. Verify `IsTrackedDeviceConnected` becomes false and the
   pose is invalid.
5. Disable a tracker from WiVRn. Verify the same.
6. Change a role. Verify the name updates.
7. Assign a SteamVR role manually and verify the application sees it.
8. Reconnect the Hub. Verify xrizer recovers.

## 8. Upstreamability

Keep the patch:

- behind `#[cfg(feature = "monado")]`,
- independent of Tracker Hub types (parse names only),
- small enough to propose upstream later,
- free of hard-coded WiVRn paths or VUT assumptions.

The metadata refresh and connection-state fixes are generally useful for any
Monado runtime with generic trackers, not just Tracker Hub. They have a good
chance of being accepted upstream.
