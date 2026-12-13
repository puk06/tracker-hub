#!/usr/bin/env bash
# Install Tracker Hub for the current user.
#
# Usage:
#   ./install.sh [--no-build] [--no-service] [--prefix DIR]
#
# Environment:
#   TRACKER_HUB_VUT_BACKEND=/path/to/tracker-hub-vut
#       Write a fresh config that enables this backend. Ignored if a config
#       already exists.
#   PREFIX=/some/dir
#       Installation root (default: $HOME/.local).
set -euo pipefail

REPO_ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
PREFIX="${PREFIX:-$HOME/.local}"
BUILD=1
SERVICE=1

usage() {
	cat <<EOF
Usage: $0 [options]

Options:
  --no-build        Use the existing target/release binaries.
  --no-service      Install files but do not enable or start the user service.
  --prefix DIR      Installation root (default: \$HOME/.local).
  -h, --help        Show this help.

Environment:
  TRACKER_HUB_VUT_BACKEND=/path/to/tracker-hub-vut
      Create the default config with this backend if no config exists.
EOF
}

while (($#)); do
	case "$1" in
		--no-build) BUILD=0 ;;
		--no-service) SERVICE=0 ;;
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
CONFIG_HOME="${XDG_CONFIG_HOME:-$HOME/.config}"
DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
STATE_HOME="${XDG_STATE_HOME:-$HOME/.local/state}"
UNIT_DIR="$CONFIG_HOME/systemd/user"
UNIT="$UNIT_DIR/tracker-hub.service"
CONFIG_DIR="$CONFIG_HOME/tracker-hub"
CONFIG="$CONFIG_DIR/config.toml"
DESKTOP="$DATA_HOME/applications/tracker-hub-gui.desktop"

if ((BUILD)); then
	echo "Building release binaries..."
	(cd "$REPO_ROOT" && cargo build --release --workspace)
fi

for binary in tracker-hub tracker-hubctl tracker-hub-gui; do
	if [[ ! -x "$REPO_ROOT/target/release/$binary" ]]; then
		echo "missing $REPO_ROOT/target/release/$binary; build first or omit --no-build" >&2
		exit 1
	fi
done

echo "Installing binaries to $BIN_DIR"
install -Dm755 "$REPO_ROOT/target/release/tracker-hub" "$BIN_DIR/tracker-hub"
install -Dm755 "$REPO_ROOT/target/release/tracker-hubctl" "$BIN_DIR/tracker-hubctl"
install -Dm755 "$REPO_ROOT/target/release/tracker-hub-gui" "$BIN_DIR/tracker-hub-gui"

echo "Installing the systemd user unit"
mkdir -p "$UNIT_DIR"
cat >"$UNIT" <<EOF
[Unit]
Description=Tracker Hub
After=graphical-session.target
PartOf=graphical-session.target

[Service]
Type=simple
ExecStart="$BIN_DIR/tracker-hub"
Restart=on-failure
RestartSec=2

[Install]
WantedBy=graphical-session.target
EOF

echo "Installing the desktop entry"
mkdir -p "$(dirname "$DESKTOP")"
cat >"$DESKTOP" <<EOF
[Desktop Entry]
Type=Application
Name=Tracker Hub
Comment=Tracker Hub dashboard
Exec=sh -c 'exec "$BIN_DIR/tracker-hub-gui"'
Terminal=false
Categories=Utility;
Keywords=tracker;WiVRn;VR;
EOF
chmod 644 "$DESKTOP"

if [[ ! -f "$CONFIG" ]]; then
	mkdir -p "$CONFIG_DIR"
	backend="${TRACKER_HUB_VUT_BACKEND:-}"
	if [[ -z "$backend" ]]; then
		sibling="$(cd -- "$REPO_ROOT/.." && pwd)/tracker-hub-vut/build/tracker-hub-vut"
		if [[ -x "$sibling" ]]; then
			backend="$sibling"
		fi
	fi

	if [[ -n "$backend" ]]; then
		echo "Creating $CONFIG with backend $backend"
		cat >"$CONFIG" <<EOF
[hub]
log_level = "info"

[backends.vut]
enabled = true
exec = "$backend"
args = []
restart = true
EOF
	else
		echo "Creating $CONFIG from config.example.toml"
		cp "$REPO_ROOT/config.example.toml" "$CONFIG"
		echo "warning: edit $CONFIG and add a [backends.*] section" >&2
	fi
else
	echo "Keeping existing $CONFIG"
fi

if ((SERVICE)); then
	if command -v systemctl >/dev/null 2>&1 && systemctl --user show-environment >/dev/null 2>&1; then
		if pgrep -x tracker-hub >/dev/null 2>&1 && ! systemctl --user is-active --quiet tracker-hub.service; then
			echo "warning: another tracker-hub process is running; the service may fail to bind its socket" >&2
		fi
		systemctl --user daemon-reload
		if systemctl --user is-active --quiet tracker-hub.service; then
			systemctl --user restart tracker-hub.service
		else
			systemctl --user enable --now tracker-hub.service
		fi
		echo "tracker-hub.service is enabled and running"
	else
		echo "systemd user session not available; start the daemon manually: $BIN_DIR/tracker-hub"
	fi
fi

cat <<EOF

Installed Tracker Hub.
  binaries:  $BIN_DIR/{tracker-hub,tracker-hubctl,tracker-hub-gui}
  config:    $CONFIG
  service:   $UNIT
  desktop:   $DESKTOP

Check the service with:
  systemctl --user status tracker-hub.service
  $BIN_DIR/tracker-hubctl status
EOF
