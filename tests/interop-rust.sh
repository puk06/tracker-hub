#!/usr/bin/env bash
# Cross-checks the C# implementation against the Rust implementation over
# real Unix sockets, in both directions:
#
#   1. Rust tracker-hub  + C# fake-backend + Rust tracker-hubctl / C# tracker-hubctl
#   2. C# tracker-hub    + Rust fake-backend + Rust tracker-hubctl / C# tracker-hubctl
#
# Usage: tests/interop-rust.sh [/path/to/rust-tracker-hub]
#   The Rust directory defaults to ../tracker-hub, and binaries are taken from
#   target/release (run `cargo build --release` there first).
set -euo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd -- "$HERE/.." && pwd)"
RUST_DIR="${1:-$ROOT/../tracker-hub}"
RUST_BIN="$RUST_DIR/target/release"

for exe in tracker-hub tracker-hubctl fake-backend; do
	if [[ ! -x "$RUST_BIN/$exe" ]]; then
		echo "missing Rust binary: $RUST_BIN/$exe (run cargo build --release in $RUST_DIR)" >&2
		exit 1
	fi
done

echo "Building C# projects..."
dotnet build "$ROOT/TrackerHub.slnx" -v q --nologo >/dev/null

CS_DAEMON="$ROOT/src/TrackerHub.Daemon/bin/Debug/net10.0/tracker-hub"
CS_CLI="$ROOT/src/TrackerHub.Cli/bin/Debug/net10.0/tracker-hubctl"
CS_FAKE="$ROOT/tools/TrackerHub.FakeBackend/bin/Debug/net10.0/fake-backend"

WORK="$(mktemp -d /tmp/tracker-hub-interop.XXXXXX)"
PIDS=()
cleanup() {
	for pid in "${PIDS[@]}"; do
		kill "$pid" 2>/dev/null || true
	done
	wait 2>/dev/null || true
	rm -rf "$WORK"
}
trap cleanup EXIT

wait_for() {
	local path="$1"
	for _ in $(seq 1 100); do
		[[ -S "$path" ]] && return 0
		sleep 0.05
	done
	echo "socket $path did not appear" >&2
	exit 1
}

run_scenario() {
	local title="$1" hub_bin="$2" fake_bin="$3"
	local dir="$WORK/$4"
	mkdir -p "$dir/run" "$dir/state" "$dir/config"
	local runtime="$dir/run"

	echo "=== $title ==="
	XDG_STATE_HOME="$dir/state" XDG_CONFIG_HOME="$dir/config" "$hub_bin" --runtime-dir "$runtime" >"$dir/hub.log" 2>&1 &
	PIDS+=($!)
	wait_for "$runtime/consumer.sock"
	wait_for "$runtime/backend.sock"

	"$fake_bin" --socket "$runtime/backend.sock" --trackers 2 --rate 20 >"$dir/fake.log" 2>&1 &
	PIDS+=($!)
	sleep 0.8

	echo "--- Rust tracker-hubctl list"
	"$RUST_BIN/tracker-hubctl" --runtime-dir "$runtime" list
	echo "--- Rust tracker-hubctl set-role"
	"$RUST_BIN/tracker-hubctl" --runtime-dir "$runtime" set-role fake:default/FAKE000 waist
	echo "--- C# tracker-hubctl set-enabled"
	"$CS_CLI" --runtime-dir "$runtime" set-enabled fake:default/FAKE001 false
	echo "--- C# tracker-hubctl poses"
	"$CS_CLI" --runtime-dir "$runtime" poses --seconds 1 --interval-ms 800 || true
}

run_scenario "Rust hub + C# fake-backend" "$RUST_BIN/tracker-hub" "$CS_FAKE" rust-hub
run_scenario "C# hub + Rust fake-backend" "$CS_DAEMON" "$RUST_BIN/fake-backend" cs-hub
echo "Interop checks completed."
