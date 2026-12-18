#!/usr/bin/env bash
# Install Tracker Hub (C# edition) for the current user.
#
# Usage:
#   ./install.sh [--no-build] [--no-service] [--self-contained] [--prefix DIR]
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
SELF_CONTAINED=0

usage() {
	cat <<EOF
Usage: $0 [options]

Options:
  --no-build        Use the existing artifacts/publish output.
  --no-service      Install files but do not enable or start the user service.
  --self-contained  Publish self-contained binaries (no .NET runtime needed).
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
		--self-contained) SELF_CONTAINED=1 ;;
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

case "$(uname -m)" in
	x86_64|amd64) ARCH=x64 ;;
	aarch64|arm64) ARCH=arm64 ;;
	*) echo "unsupported architecture: $(uname -m)" >&2; exit 1 ;;
esac

mkdir -p "$PREFIX"
PREFIX="$(cd -- "$PREFIX" && pwd)"
BIN_DIR="$PREFIX/bin"
LIB_DIR="$PREFIX/lib/tracker-hub"
PUBLISH_DIR="$REPO_ROOT/artifacts/publish"
CONFIG_HOME="${XDG_CONFIG_HOME:-$HOME/.config}"
DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
UNIT_DIR="$CONFIG_HOME/systemd/user"
UNIT="$UNIT_DIR/tracker-hub.service"
CONFIG_DIR="$CONFIG_HOME/tracker-hub"
CONFIG="$CONFIG_DIR/config.toml"
DESKTOP="$DATA_HOME/applications/tracker-hub-gui.desktop"

VUT_ARCH_LIB="$REPO_ROOT/tools/TrackerHub.Vut/native/prebuilt/linux-$ARCH/libvutshim.so"
HAVE_VUT=0
if [[ -f "$VUT_ARCH_LIB" ]]; then
	HAVE_VUT=1
fi

if ((BUILD)); then
	command -v dotnet >/dev/null 2>&1 || { echo "dotnet SDK not found; install .NET 10 SDK" >&2; exit 1; }
	echo "Publishing Tracker Hub (Release)..."
	rm -rf "$PUBLISH_DIR"

	publish() {
		local name="$1" project="$2"
		shift 2
		local args=(publish "$REPO_ROOT/$project" -c Release -o "$PUBLISH_DIR/$name" --nologo -v q)
		if ((SELF_CONTAINED)); then
			args+=(-r "linux-$ARCH" --self-contained true)
		else
			args+=(--self-contained false)
		fi
		dotnet "${args[@]}" "$@"
	}

	publish daemon src/TrackerHub.Daemon/TrackerHub.Daemon.csproj
	publish cli src/TrackerHub.Cli/TrackerHub.Cli.csproj
	publish gui src/TrackerHub.Gui/TrackerHub.Gui.csproj
	publish fake-backend tools/TrackerHub.FakeBackend/TrackerHub.FakeBackend.csproj
	if ((HAVE_VUT)); then
		publish vut tools/TrackerHub.Vut/TrackerHub.Vut.csproj "-p:VutArch=$ARCH"
	else
		echo "note: libvutshim.so is not built for linux-$ARCH; skipping tracker-hub-vut"
		echo "      build it with tools/TrackerHub.Vut/native/build.sh to include it"
	fi
fi

for component in daemon cli gui fake-backend; do
	if [[ ! -d "$PUBLISH_DIR/$component" ]]; then
		echo "missing $PUBLISH_DIR/$component; build first or omit --no-build" >&2
		exit 1
	fi
done
if [[ ! -d "$PUBLISH_DIR/vut" ]]; then
	HAVE_VUT=0
fi

echo "Installing Tracker Hub into $LIB_DIR"
rm -rf "$LIB_DIR"
mkdir -p "$LIB_DIR" "$BIN_DIR"

install_component() {
	local name="$1" exe="$2"
	cp -a "$PUBLISH_DIR/$name/." "$LIB_DIR/$name/"
	cat >"$BIN_DIR/$exe" <<EOF
#!/bin/sh
exec "$LIB_DIR/$name/$exe" "\$@"
EOF
	chmod 755 "$BIN_DIR/$exe"
}

install_component daemon tracker-hub
install_component cli tracker-hubctl
install_component gui tracker-hub-gui
install_component fake-backend fake-backend
if ((HAVE_VUT)); then
	install_component vut tracker-hub-vut
fi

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
Exec="$BIN_DIR/tracker-hub-gui"
Terminal=false
Categories=Utility;
Keywords=tracker;WiVRn;VR;
EOF
chmod 644 "$DESKTOP"

if [[ ! -f "$CONFIG" ]]; then
	mkdir -p "$CONFIG_DIR"
	backend="${TRACKER_HUB_VUT_BACKEND:-}"
	if [[ -z "$backend" && -x "$BIN_DIR/tracker-hub-vut" ]]; then
		backend="$BIN_DIR/tracker-hub-vut"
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
  binaries:  $BIN_DIR/{tracker-hub,tracker-hubctl,tracker-hub-gui,fake-backend$( ((HAVE_VUT)) && echo ',tracker-hub-vut' )}
  libraries: $LIB_DIR
  config:    $CONFIG
  service:   $UNIT
  desktop:   $DESKTOP

Check the service with:
  systemctl --user status tracker-hub.service
  $BIN_DIR/tracker-hubctl status
EOF
