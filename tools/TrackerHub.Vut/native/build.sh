#!/usr/bin/env bash
# Builds libvutshim.so and stages it together with the VIVE Ultimate Tracker
# SDK library under native/prebuilt/linux-<arch>/ so that the C# project can
# copy both next to tracker-hub-vut.
#
# Usage: native/build.sh [SDK_DIR]
#   SDK_DIR defaults to $ULTIMATE_TRACKER_SDK_DIR or ../../../../vive-ultimate-tracker-sdk
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
sdk="${1:-${ULTIMATE_TRACKER_SDK_DIR:-$here/../../../../vive-ultimate-tracker-sdk}}"
sdk="$(cd "$sdk" && pwd)"

case "$(uname -m)" in
    x86_64|amd64) arch=x64 ;;
    aarch64|arm64) arch=arm64 ;;
    *) echo "unsupported architecture: $(uname -m)" >&2; exit 1 ;;
esac

lib="$sdk/bin/linux/$arch/libultimate-tracker.so"
header="$sdk/include/ultimate_tracker.h"
if [[ ! -f "$lib" || ! -f "$header" ]]; then
    echo "VIVE Ultimate Tracker SDK not found under $sdk" >&2
    exit 1
fi

out="$here/prebuilt/linux-$arch"
mkdir -p "$out"

g++ -std=c++20 -O2 -fPIC -shared -Wall -Wextra \
    -I"$sdk/include" \
    "$here/vut_shim.cpp" \
    -L"$sdk/bin/linux/$arch" -lultimate-tracker \
    -Wl,-rpath,'$ORIGIN' \
    -o "$out/libvutshim.so"

cp -f "$lib" "$out/libultimate-tracker.so"
echo "built $out/libvutshim.so"
