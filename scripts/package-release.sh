#!/usr/bin/env bash
# Builds release archives for DeepSeekHarness Bridge.
#
# Usage:
#   bash scripts/package-release.sh [output-dir]     # default: dist
#
# Environment:
#   VERSION  Override version (default: <Version> from Directory.Build.props)
#   RIDS     RIDs to package, space separated (default: "win-x64 linux-x64")
#   SMOKE    "1" runs built-in checks and the linux package smoke test (default: 1)
#
# Outputs (inside <output-dir>):
#   dsh-agent-bridge-v<VERSION>-win-x64.zip          Windows x64, self-contained
#   dsh-agent-bridge-v<VERSION>-win-x64-fdd.zip      Windows x64, .NET 8 runtime required
#   dsh-agent-bridge-v<VERSION>-linux-x64.tar.gz     Linux x64, self-contained
#   SHA256SUMS.txt
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT="$PWD"

VERSION="${VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)}"
if [ -z "$VERSION" ]; then
  echo "error: could not resolve VERSION from Directory.Build.props" >&2
  exit 1
fi
TAG="v${VERSION}"
OUT="${1:-dist}"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
RIDS="${RIDS:-win-x64 linux-x64}"
SMOKE="${SMOKE:-1}"

WORK="$(mktemp -d)"
BRIDGE_PID=""
cleanup() {
  if [ -n "$BRIDGE_PID" ] && kill -0 "$BRIDGE_PID" 2>/dev/null; then
    kill -TERM "$BRIDGE_PID" 2>/dev/null || true
    wait "$BRIDGE_PID" 2>/dev/null || true
  fi
  rm -rf "$WORK"
}
trap cleanup EXIT

say() { printf '==> %s\n' "$*"; }
die() { printf 'error: %s\n' "$*" >&2; exit 1; }

command -v dotnet >/dev/null || die "dotnet SDK 8 is required"
command -v python3 >/dev/null || die "python3 is required for packaging"

say "Version ${VERSION} (tag ${TAG}) -> ${OUT}"

# ---------------------------------------------------------------------------
# 1. Build the sample external adapter (class library, no runtime identifier)
# ---------------------------------------------------------------------------
say "Building SampleAdapter (Release)"
if ! dotnet build src/DeepSeekHarness.SampleAdapter/DeepSeekHarness.SampleAdapter.csproj \
    -c Release --nologo -v minimal >"$WORK/sample.log" 2>&1; then
  cat "$WORK/sample.log" >&2
  die "failed to build SampleAdapter"
fi

SAMPLE_DIR="$ROOT/src/DeepSeekHarness.SampleAdapter/bin/Release/net8.0"
SAMPLE_DLL="$SAMPLE_DIR/SampleAdapter.dll"
CONTRACTS_DLL="$SAMPLE_DIR/DeepSeekHarness.Bridge.Contracts.dll"
[ -f "$CONTRACTS_DLL" ] || CONTRACTS_DLL="$ROOT/src/DeepSeekHarness.Bridge.Contracts/bin/Release/net8.0/DeepSeekHarness.Bridge.Contracts.dll"
[ -f "$SAMPLE_DLL" ] || die "SampleAdapter.dll was not produced at $SAMPLE_DLL"
[ -f "$CONTRACTS_DLL" ] || die "DeepSeekHarness.Bridge.Contracts.dll was not produced"

# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------
publish() { # <project> <rid> <self-contained:true|false> <out-dir>
  local project="$1" rid="$2" self="$3" dir="$4" log="$WORK/publish.log"
  if ! dotnet publish "$project" -c Release -r "$rid" --self-contained "$self" \
      -p:DebugType=None -p:DebugSymbols=false -p:GenerateDocumentationFile=false \
      --nologo -v minimal -o "$dir" >"$log" 2>&1; then
    cat "$log" >&2
    die "dotnet publish failed for $project (rid=$rid, self-contained=$self)"
  fi
}

write_release_config() { # <destination> <host file name, e.g. AdapterHost.exe or AdapterHost>
  python3 - "$1" "$2" <<'PY'
import json
import sys

destination, host = sys.argv[1], sys.argv[2]
config = {
    "bridge_id": "deepseek-harness-bridge",
    "pipe_name": "",
    "auth_token": "",
    "state_directory": "",
    "max_clients": 16,
    "max_message_bytes": 8388608,
    "default_timeout_ms": 30000,
    "enable_remote_shutdown": False,
    "policy": {
        "auto_approve_risks": ["low", "medium"],
        "denied_capabilities": [],
        "confirmation_timeout_ms": 120000,
    },
    "external_adapters": [
        {
            "id": "sample-adapter",
            "host_path": "../" + host,
            "adapter_path": "../adapters/SampleAdapter.dll",
            "enabled": True,
            "restart_on_crash": True,
            "max_restarts": 3,
        }
    ],
}
with open(destination, "w", encoding="utf-8") as handle:
    json.dump(config, handle, ensure_ascii=False, indent=2)
    handle.write("\n")
PY
}

prepare_stage() { # <stage-dir> <host-file>
  local stage="$1" host="$2"
  mkdir -p "$stage/adapters" "$stage/config"
  cp README.md CHANGELOG.md "$stage/"
  cp -R contracts "$stage/contracts"
  cp -R docs "$stage/docs"
  cp "$SAMPLE_DLL" "$stage/adapters/SampleAdapter.dll"
  cp "$CONTRACTS_DLL" "$stage/adapters/DeepSeekHarness.Bridge.Contracts.dll"
  write_release_config "$stage/config/bridge.json" "$host"
}

make_zip() { # <stage-dir> <archive-path>
  local stage="$1" archive="$2"
  rm -f "$archive"
  python3 - "$stage" "$archive" <<'PY'
import os
import sys
import zipfile

stage, archive = sys.argv[1], sys.argv[2]
base = os.path.basename(os.path.normpath(stage))
with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
    for root, dirs, files in os.walk(stage):
        dirs.sort()
        for name in sorted(files):
            path = os.path.join(root, name)
            arcname = os.path.join(base, os.path.relpath(path, stage)).replace(os.sep, "/")
            zf.write(path, arcname)
PY
  [ -s "$archive" ] || die "failed to create $archive"
}

# ---------------------------------------------------------------------------
# 2. Windows x64 packages (self-contained + framework-dependent)
# ---------------------------------------------------------------------------
package_win() { # <suffix> <self-contained:true|false>
  local suffix="$1" self="$2"
  local name="dsh-agent-bridge-${TAG}-win-x64${suffix}"
  local stage="$WORK/$name"
  say "Publishing ${name}"
  mkdir -p "$stage"
  publish src/DeepSeekHarness.Bridge.Agent win-x64 "$self" "$stage"
  publish src/DeepSeekHarness.Bridge.AdapterHost win-x64 "$self" "$stage"
  publish src/DeepSeekHarness.Cli win-x64 "$self" "$stage"
  [ -f "$stage/BridgeAgent.exe" ] || die "$name is missing BridgeAgent.exe"
  [ -f "$stage/AdapterHost.exe" ] || die "$name is missing AdapterHost.exe"
  [ -f "$stage/DeepSeekHarness.Cli.exe" ] || die "$name is missing DeepSeekHarness.Cli.exe"
  prepare_stage "$stage" "AdapterHost.exe"
  make_zip "$stage" "$OUT/${name}.zip"
  say "Created $(basename "$OUT/${name}.zip")"
}

case "$RIDS" in
  *win-x64*)
    package_win "" true
    package_win "-fdd" false
    ;;
esac

# ---------------------------------------------------------------------------
# 3. Linux x64 package (self-contained)
# ---------------------------------------------------------------------------
package_linux() {
  local name="dsh-agent-bridge-${TAG}-linux-x64"
  local stage="$WORK/$name"
  say "Publishing ${name}"
  mkdir -p "$stage"
  publish src/DeepSeekHarness.Bridge.Agent linux-x64 true "$stage"
  publish src/DeepSeekHarness.Bridge.AdapterHost linux-x64 true "$stage"
  publish src/DeepSeekHarness.Cli linux-x64 true "$stage"
  [ -x "$stage/BridgeAgent" ] || die "$name is missing executable BridgeAgent"
  [ -x "$stage/AdapterHost" ] || die "$name is missing executable AdapterHost"
  [ -x "$stage/DeepSeekHarness.Cli" ] || die "$name is missing executable DeepSeekHarness.Cli"
  prepare_stage "$stage" "AdapterHost"
  rm -f "$OUT/${name}.tar.gz"
  tar -C "$WORK" -czf "$OUT/${name}.tar.gz" "$name"
  [ -s "$OUT/${name}.tar.gz" ] || die "failed to create ${name}.tar.gz"
  say "Created ${name}.tar.gz"
}

case "$RIDS" in
  *linux-x64*)
    package_linux
    ;;
esac

# ---------------------------------------------------------------------------
# 4. Smoke test the Linux package (runs its built-in checks + CLI round trip)
# ---------------------------------------------------------------------------
smoke_linux() {
  [ "$SMOKE" = "1" ] || return 0
  [ "$(uname -s)" = "Linux" ] || return 0
  local archive="$OUT/dsh-agent-bridge-${TAG}-linux-x64.tar.gz"
  [ -f "$archive" ] || return 0

  say "Smoke-testing $(basename "$archive")"
  local dir="$WORK/smoke"
  local pkg="$dir/dsh-agent-bridge-${TAG}-linux-x64"
  mkdir -p "$dir"
  tar -C "$dir" -xzf "$archive"
  [ -x "$pkg/BridgeAgent" ] || die "smoke: BridgeAgent is missing or not executable"

  if ! (cd "$pkg" && ./BridgeAgent --selftest --output "$dir/selftest.log" >"$dir/selftest.out" 2>&1); then
    cat "$dir/selftest.out" >&2
    die "smoke: --selftest failed"
  fi
  grep -q 'SELFTEST PASS' "$dir/selftest.log" || { cat "$dir/selftest.log" >&2; die "smoke: --selftest did not pass"; }

  if ! (cd "$pkg" && ./BridgeAgent --verify --output "$dir/verify.log" >"$dir/verify.out" 2>&1); then
    cat "$dir/verify.out" >&2
    die "smoke: --verify failed"
  fi
  grep -q '0 failed' "$dir/verify.log" || { cat "$dir/verify.log" >&2; die "smoke: --verify did not pass"; }

  if ! (cd "$pkg" && ./BridgeAgent --stress --output "$dir/stress.log" >"$dir/stress.out" 2>&1); then
    cat "$dir/stress.out" >&2
    die "smoke: --stress failed"
  fi
  grep -q '0 failed' "$dir/stress.log" || { cat "$dir/stress.log" >&2; die "smoke: --stress did not pass"; }

  local data="$dir/data"
  mkdir -p "$data"
  XDG_DATA_HOME="$data" "$pkg/BridgeAgent" --config "$pkg/config/bridge.json" >"$dir/bridge.out" 2>&1 &
  BRIDGE_PID=$!

  local state="$data/DeepSeekHarnessBridge/bridge.json"
  local waited=0
  while [ ! -f "$state" ] && [ "$waited" -lt 100 ]; do
    sleep 0.2
    waited=$((waited + 1))
  done
  if [ ! -f "$state" ]; then
    cat "$dir/bridge.out" >&2
    die "smoke: Bridge did not create its state file"
  fi

  if ! XDG_DATA_HOME="$data" "$pkg/DeepSeekHarness.Cli" status >"$dir/status.out" 2>&1; then
    cat "$dir/status.out" >&2
    die "smoke: CLI status failed"
  fi
  if ! XDG_DATA_HOME="$data" "$pkg/DeepSeekHarness.Cli" invoke --adapter echo --capability echo.echo \
      --params '{"text":"smoke"}' >"$dir/echo.out" 2>&1; then
    cat "$dir/echo.out" >&2
    die "smoke: built-in echo invoke failed"
  fi
  grep -q 'smoke' "$dir/echo.out" || { cat "$dir/echo.out" >&2; die "smoke: echo response missing payload"; }

  if ! XDG_DATA_HOME="$data" "$pkg/DeepSeekHarness.Cli" invoke --adapter sample-adapter --capability sample.echo \
      --params '{"text":"smoke"}' >"$dir/sample.out" 2>&1; then
    cat "$dir/sample.out" >&2
    die "smoke: external sample adapter invoke failed"
  fi
  grep -q 'smoke' "$dir/sample.out" || { cat "$dir/sample.out" >&2; die "smoke: external adapter response missing payload"; }

  kill -TERM "$BRIDGE_PID" 2>/dev/null || true
  wait "$BRIDGE_PID" 2>/dev/null || true
  BRIDGE_PID=""
  say "Linux package smoke test passed (selftest + verify + stress + CLI echo/sample-adapter)"
}

smoke_linux

# ---------------------------------------------------------------------------
# 5. Checksums
# ---------------------------------------------------------------------------
say "Writing SHA256SUMS.txt"
(
  cd "$OUT"
  rm -f SHA256SUMS.txt
  shopt -s nullglob
  assets=(dsh-agent-bridge-"${TAG}"-*.zip dsh-agent-bridge-"${TAG}"-*.tar.gz)
  [ "${#assets[@]}" -gt 0 ] || die "no archives were produced in $OUT"
  sha256sum "${assets[@]}" > SHA256SUMS.txt
  cat SHA256SUMS.txt
)

say "Done. Archives and SHA256SUMS.txt are in $OUT"
