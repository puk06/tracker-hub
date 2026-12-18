#!/usr/bin/env bash
# Uninstall the user-level Tracker Hub (C# edition) installation.
#
# Usage:
#   ./uninstall.sh [--purge] [--prefix DIR]
#
# By default the configuration, calibration, and saved tracker state are kept.
# --purge removes them too.
set -euo pipefail

PREFIX="${PREFIX:-$HOME/.local}"
PURGE=0

usage() {
	cat <<EOF
Usage: $0 [options]

Options:
  --purge           Also remove configuration, calibrations, and saved state.
  --prefix DIR      Installation root (default: \$HOME/.local).
  -h, --help        Show this help.
EOF
}

while (($#)); do
	case "$1" in
		--purge) PURGE=1 ;;
		--prefix)
			shift
			[[ $# -gt 0 ]] || { echo "--prefix needs a directory" >&2; exit 1; }
			PREFIX="$1"
			;;
		-h|--help)
			usage
			exit 0
			;;
		*)
			echo "unknown option: $1" >&2
			usage >&2
			exit 1
			;;
	esac
	shift
done

BIN_DIR="$PREFIX/bin"
LIB_DIR="$PREFIX/lib/tracker-hub"
CONFIG_HOME="${XDG_CONFIG_HOME:-$HOME/.config}"
DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
STATE_HOME="${XDG_STATE_HOME:-$HOME/.local/state}"
UNIT_DIR="$CONFIG_HOME/systemd/user"
UNIT="$UNIT_DIR/tracker-hub.service"
CONFIG_DIR="$CONFIG_HOME/tracker-hub"
STATE_DIR="$STATE_HOME/tracker-hub"
RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}/tracker-hub"
DESKTOP="$DATA_HOME/applications/tracker-hub-gui.desktop"

if command -v systemctl >/dev/null 2>&1 && systemctl --user show-environment >/dev/null 2>&1; then
	systemctl --user disable --now tracker-hub.service 2>/dev/null || true
	systemctl --user daemon-reload 2>/dev/null || true
fi

# Make sure no supervised backend survives if the service was not running.
if pgrep -f "$LIB_DIR/.*/tracker-hub-vut" >/dev/null 2>&1; then
	pkill -TERM -f "$LIB_DIR/.*/tracker-hub-vut" 2>/dev/null || true
fi

rm -f "$UNIT"
rm -f "$DESKTOP"
rm -f "$BIN_DIR/tracker-hub" \
	"$BIN_DIR/tracker-hubctl" \
	"$BIN_DIR/tracker-hub-gui" \
	"$BIN_DIR/fake-backend" \
	"$BIN_DIR/tracker-hub-vut"
rm -rf "$LIB_DIR"

if command -v update-desktop-database >/dev/null 2>&1; then
	update-desktop-database "$DATA_HOME/applications" 2>/dev/null || true
fi

if ((PURGE)); then
	rm -rf "$CONFIG_DIR" "$STATE_DIR" "$RUNTIME_DIR"
	echo "Removed configuration, calibrations, and saved state."
else
	echo "Kept $CONFIG_DIR and $STATE_DIR (use --purge to remove them)."
fi

cat <<EOF

Uninstalled Tracker Hub.
  binaries removed from: $BIN_DIR
  libraries removed:     $LIB_DIR
  service removed:       $UNIT
  desktop entry removed: $DESKTOP
EOF
