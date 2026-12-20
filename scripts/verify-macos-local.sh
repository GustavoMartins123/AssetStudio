#!/usr/bin/env bash

set -euo pipefail

export COPYFILE_DISABLE=1

CONFIGURATION="Release"
RID=""
SELF_CONTAINED="true"
REPORT_MD=""
REPORT_JSON=""
HEADLESS="false"
SKIP_GUI_LAUNCH="false"
GUI_TIMEOUT="6"
SKIP_PUBLISH="false"
SKIP_TESTS="false"
FFMPEG_DIR="${ASSETSTUDIO_FFMPEG_DIR:-${FFMPEG_MACOS_DIR:-}}"
OPENAL_DIR="${ASSETSTUDIO_OPENAL_DIR:-${OPENAL_MACOS_DIR:-}}"

to_lower() {
    printf '%s' "$1" | tr '[:upper:]' '[:lower:]'
}

resolve_host_rid() {
    local arch
    arch="$(uname -m 2>/dev/null || echo arm64)"
    case "$arch" in
        arm64|aarch64) printf 'osx-arm64' ;;
        x86_64|amd64) printf 'osx-x64' ;;
        *) printf 'osx-arm64' ;;
    esac
}

print_usage() {
    cat <<EOF
Usage: $0 [options]

Single-command local macOS (Apple Silicon / Intel) runtime verification for AssetStudio.
Checks prerequisites, builds Texture2DDecoderNative (.dylib), publishes AssetStudio.app
and AssetStudio.CLI, runs the native --verify-macos-runtime probe (CGL OpenGL 4.1,
CoreAudio, OpenAL, Texture2DDecoderNative, Avalonia GUI init), executes MacOsRuntime
xUnit tests, smoke-tests AssetStudio.CLI on a compressed Unity fixture, verifies real
GUI startup, and writes a shareable Markdown + JSON report.

Options:
  --rid, -r RID              Target RID: osx-arm64 or osx-x64 (default: host arch)
  -c, --configuration CFG    Release or Debug (default: Release)
  --self-contained BOOL      true or false (default: true)
  --report PATH              Markdown report output path (default: macos-runtime-verification-report.md)
  --report-json PATH         JSON report output path (default: sibling .json of --report)
  --headless                 Run probe with --headless and skip live GUI window launch
  --skip-gui-launch          Skip live GUI window launch check
  --gui-timeout SECONDS      Seconds to verify live GUI startup stays healthy (default: 6)
  --skip-publish             Reuse existing dist/AssetStudio.app and CLI publish output
  --skip-tests               Skip dotnet test (MacOsRuntime + AppUpdateMacOsTests)
  --ffmpeg-dir DIR           Optional macOS FFmpeg .dylib directory to bundle
  --openal-dir DIR           Optional macOS libopenal*.dylib directory to bundle
  -h, --help                 Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --rid|-r|--runtime)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then echo "Error: $1 requires a value." >&2; exit 2; fi
            RID="$2"
            shift 2
            ;;
        --rid=*)
            RID="${1#--rid=}"
            shift
            ;;
        -c|--configuration)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then echo "Error: $1 requires a value." >&2; exit 2; fi
            CONFIGURATION="$2"
            shift 2
            ;;
        --self-contained)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then echo "Error: --self-contained requires true or false." >&2; exit 2; fi
            SELF_CONTAINED="$(to_lower "$2")"
            shift 2
            ;;
        --self-contained=*)
            SELF_CONTAINED="$(to_lower "${1#--self-contained=}")"
            shift
            ;;
        --report)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then echo "Error: --report requires a file path." >&2; exit 2; fi
            REPORT_MD="$2"
            shift 2
            ;;
        --report=*)
            REPORT_MD="${1#--report=}"
            shift
            ;;
        --report-json)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then echo "Error: --report-json requires a file path." >&2; exit 2; fi
            REPORT_JSON="$2"
            shift 2
            ;;
        --headless)
            HEADLESS="true"
            SKIP_GUI_LAUNCH="true"
            shift
            ;;
        --skip-gui-launch)
            SKIP_GUI_LAUNCH="true"
            shift
            ;;
        --gui-timeout)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then echo "Error: --gui-timeout requires seconds." >&2; exit 2; fi
            GUI_TIMEOUT="$2"
            shift 2
            ;;
        --skip-publish)
            SKIP_PUBLISH="true"
            shift
            ;;
        --skip-tests)
            SKIP_TESTS="true"
            shift
            ;;
        --ffmpeg-dir)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then echo "Error: --ffmpeg-dir requires a directory." >&2; exit 2; fi
            FFMPEG_DIR="$2"
            shift 2
            ;;
        --openal-dir)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then echo "Error: --openal-dir requires a directory." >&2; exit 2; fi
            OPENAL_DIR="$2"
            shift 2
            ;;
        -h|--help)
            print_usage
            exit 0
            ;;
        *)
            echo "Unknown argument: $1" >&2
            print_usage >&2
            exit 2
            ;;
    esac
done

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd -P)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd -P)"
HOST_OS="$(uname -s 2>/dev/null || echo Unknown)"

if [[ "$HOST_OS" != "Darwin" ]]; then
    echo "Error: scripts/verify-macos-local.sh must be run on macOS (detected host OS: $HOST_OS)." >&2
    exit 2
fi

if [[ -z "$RID" ]]; then
    RID="$(resolve_host_rid)"
fi

case "$RID" in
    osx-arm64) ARCH_FOLDER="arm64"; EXPECTED_MACHO_ARCH="arm64" ;;
    osx-x64)   ARCH_FOLDER="x64";   EXPECTED_MACHO_ARCH="x86_64" ;;
    *)
        echo "Error: unsupported macOS RID '$RID'. Expected 'osx-arm64' or 'osx-x64'." >&2
        exit 2
        ;;
esac

case "$SELF_CONTAINED" in
    true|false) ;;
    *)
        echo "Error: --self-contained must be 'true' or 'false'." >&2
        exit 2
        ;;
esac

if [[ ! "$GUI_TIMEOUT" =~ ^[0-9]+$ ]] || [[ "$GUI_TIMEOUT" -lt 1 ]]; then
    echo "Error: --gui-timeout must be a positive integer (got '$GUI_TIMEOUT')." >&2
    exit 2
fi

resolve_path() {
    local p="$1"
    if [[ "$p" = /* ]]; then
        printf '%s' "$p"
    else
        printf '%s' "$REPO_ROOT/$p"
    fi
}

if [[ -z "$REPORT_MD" ]]; then
    REPORT_MD="$REPO_ROOT/macos-runtime-verification-report.md"
else
    REPORT_MD="$(resolve_path "$REPORT_MD")"
fi

if [[ -z "$REPORT_JSON" ]]; then
    REPORT_JSON="${REPORT_MD%.md}.json"
    if [[ "$REPORT_JSON" == "$REPORT_MD" ]]; then
        REPORT_JSON="${REPORT_MD}.json"
    fi
else
    REPORT_JSON="$(resolve_path "$REPORT_JSON")"
fi

WORK_TMP="$(mktemp -d "${TMPDIR:-/tmp}/assetstudio-macos-verify.XXXXXX")"
cleanup_tmp() {
    rm -rf "$WORK_TMP"
}
trap cleanup_tmp EXIT

echo "======================================================================"
echo " AssetStudio macOS Local Runtime Verification ($RID / $CONFIGURATION)"
echo "======================================================================"

echo "[1/6] Checking macOS prerequisites..."
missing_prereqs=0

if ! command -v dotnet >/dev/null 2>&1; then
    echo "  [MISSING] dotnet SDK 11.0+ not found. Install via: brew install --cask dotnet-sdk" >&2
    missing_prereqs=1
else
    DOTNET_VER="$(dotnet --version 2>/dev/null || echo unknown)"
    DOTNET_SDKS="$(dotnet --list-sdks 2>/dev/null || true)"
    if ! grep -qE '^11\.' <<< "$DOTNET_SDKS"; then
        echo "  [MISSING] .NET 11 SDK is required (active dotnet: $DOTNET_VER). Install .NET 11 SDK." >&2
        missing_prereqs=1
    else
        echo "  [OK] dotnet SDK: $DOTNET_VER"
    fi
fi

if ! command -v cmake >/dev/null 2>&1; then
    echo "  [MISSING] cmake not found. Install via: brew install cmake" >&2
    missing_prereqs=1
else
    CMAKE_VER="$(cmake --version | awk 'NR==1{print}')"
    echo "  [OK] $CMAKE_VER"
fi

if ! xcode-select -p >/dev/null 2>&1 || ! command -v clang++ >/dev/null 2>&1; then
    echo "  [MISSING] Xcode Command Line Tools (clang++) not found. Install via: xcode-select --install" >&2
    missing_prereqs=1
else
    XCODE_PATH="$(xcode-select -p)"
    CLANG_VER="$(clang++ --version | awk 'NR==1{print}')"
    echo "  [OK] Xcode CLI tools: $XCODE_PATH ($CLANG_VER)"
fi

if ! command -v python3 >/dev/null 2>&1; then
    echo "  [MISSING] python3 not found (expected from Xcode CLI tools)." >&2
    missing_prereqs=1
else
    PY_VER="$(python3 --version 2>&1)"
    echo "  [OK] $PY_VER"
fi

if [[ "$missing_prereqs" -ne 0 ]]; then
    echo "" >&2
    echo "Please install the missing prerequisites above and re-run:" >&2
    echo "  bash scripts/verify-macos-local.sh" >&2
    exit 2
fi

# Detect non-Aqua/headless sessions automatically so SSH sessions don't falsely fail live GUI launch.
LAUNCHCTL_MANAGER="$(launchctl managername 2>/dev/null || echo unknown)"
if [[ "$HEADLESS" != "true" && "$LAUNCHCTL_MANAGER" != "Aqua" && ( -n "${SSH_CONNECTION:-}" || -n "${CI:-}" ) ]]; then
    echo "  [INFO] Non-Aqua session detected ($LAUNCHCTL_MANAGER); enabling headless mode for GUI window launch."
    HEADLESS="true"
    SKIP_GUI_LAUNCH="true"
fi

MACOS_PRODUCT="$(sw_vers -productName 2>/dev/null || echo macOS)"
MACOS_VERSION="$(sw_vers -productVersion 2>/dev/null || echo unknown)"
MACOS_BUILD="$(sw_vers -buildVersion 2>/dev/null || echo unknown)"
HOST_ARCH="$(uname -m 2>/dev/null || echo unknown)"
CPU_BRAND="$(sysctl -n machdep.cpu.brand_string 2>/dev/null || echo unknown)"
CPU_CORES="$(sysctl -n hw.ncpu 2>/dev/null || echo unknown)"
GIT_BRANCH="$(git -C "$REPO_ROOT" rev-parse --abbrev-ref HEAD 2>/dev/null || echo unknown)"
GIT_COMMIT="$(git -C "$REPO_ROOT" rev-parse --short=7 HEAD 2>/dev/null || echo unknown)"

GPU_INFO_FILE="$WORK_TMP/gpu.txt"
AUDIO_INFO_FILE="$WORK_TMP/audio.txt"
system_profiler SPDisplaysDataType 2>/dev/null > "$GPU_INFO_FILE" || true
system_profiler SPAudioDataType 2>/dev/null > "$AUDIO_INFO_FILE" || true

# Step status tracking
STEP_PUBLISH_STATUS="skipped"
STEP_PUBLISH_DETAIL=""
STEP_PROBE_STATUS="failed"
STEP_PROBE_EXIT="1"
STEP_PROBE_DETAIL=""
STEP_TESTS_STATUS="skipped"
STEP_TESTS_DETAIL=""
STEP_CLI_STATUS="failed"
STEP_CLI_DETAIL=""
STEP_GUI_STATUS="skipped"
STEP_GUI_DETAIL=""

APP_BUNDLE="$REPO_ROOT/dist/AssetStudio.app"
APP_EXE="$APP_BUNDLE/Contents/MacOS/AssetStudio.Avalonia"
APP_DYLIB="$APP_BUNDLE/Contents/MacOS/$ARCH_FOLDER/libTexture2DDecoderNative.dylib"
CLI_DIR="$REPO_ROOT/dist-cli/AssetStudio.CLI-$RID"
CLI_EXE="$CLI_DIR/AssetStudio.CLI"
PROBE_JSON="$WORK_TMP/runtime-probe.json"
PROBE_MD="$WORK_TMP/runtime-probe.md"
PROBE_LOG="$WORK_TMP/runtime-probe.log"
TRX_DIR="$WORK_TMP/trx"
TEST_LOG="$WORK_TMP/tests.log"
CLI_LOG="$WORK_TMP/cli-smoke.log"
GUI_LOG="$WORK_TMP/gui-launch.log"

if [[ "$SKIP_PUBLISH" != "true" ]]; then
    echo ""
    echo "[2/6] Building Texture2DDecoderNative (.dylib) & publishing AssetStudio.app + AssetStudio.CLI..."
    PUBLISH_ARGS=(
        --rid "$RID"
        --configuration "$CONFIGURATION"
        --self-contained "$SELF_CONTAINED"
        --package-app
    )
    if [[ -n "$FFMPEG_DIR" ]]; then
        PUBLISH_ARGS+=(--ffmpeg-dir "$FFMPEG_DIR")
    fi
    if [[ -n "$OPENAL_DIR" ]]; then
        PUBLISH_ARGS+=(--openal-dir "$OPENAL_DIR")
    fi

    set +e
    bash "$SCRIPT_DIR/publish-macos.sh" "${PUBLISH_ARGS[@]}" 2>&1 | tee "$WORK_TMP/publish.log"
    pub_rc="${PIPESTATUS[0]}"
    set -e

    if [[ "$pub_rc" -eq 0 && -x "$APP_EXE" && -s "$APP_DYLIB" && -x "$CLI_EXE" ]]; then
        dylib_archs="$(lipo -archs "$APP_DYLIB" 2>/dev/null || echo unknown)"
        exe_archs="$(lipo -archs "$APP_EXE" 2>/dev/null || echo unknown)"
        if [[ " $dylib_archs " == *" $EXPECTED_MACHO_ARCH "* ]]; then
            STEP_PUBLISH_STATUS="passed"
            STEP_PUBLISH_DETAIL="AssetStudio.app ($exe_archs) + libTexture2DDecoderNative.dylib ($dylib_archs) + AssetStudio.CLI packaged cleanly."
        else
            STEP_PUBLISH_STATUS="failed"
            STEP_PUBLISH_DETAIL="libTexture2DDecoderNative.dylib architecture mismatch: expected $EXPECTED_MACHO_ARCH, got $dylib_archs."
        fi
    else
        STEP_PUBLISH_STATUS="failed"
        STEP_PUBLISH_DETAIL="publish-macos.sh failed (exit=$pub_rc) or expected .app/.dylib/CLI outputs missing."
    fi
else
    echo ""
    echo "[2/6] Skipping publish (--skip-publish); verifying existing artifacts..."
    if [[ -x "$APP_EXE" && -s "$APP_DYLIB" && -x "$CLI_EXE" ]]; then
        STEP_PUBLISH_STATUS="passed"
        STEP_PUBLISH_DETAIL="Reused prebuilt AssetStudio.app and AssetStudio.CLI."
    else
        STEP_PUBLISH_STATUS="failed"
        STEP_PUBLISH_DETAIL="--skip-publish specified, but AssetStudio.app or AssetStudio.CLI was not found."
    fi
fi

echo ""
echo "[3/6] Running native macOS runtime verification probe (--verify-macos-runtime)..."
if [[ -x "$APP_EXE" ]]; then
    PROBE_ARGS=(
        --verify-macos-runtime
        --report-json "$PROBE_JSON"
        --report-md "$PROBE_MD"
    )
    if [[ "$HEADLESS" == "true" ]]; then
        PROBE_ARGS+=(--headless)
    fi

    set +e
    "$APP_EXE" "${PROBE_ARGS[@]}" >"$PROBE_LOG" 2>&1
    STEP_PROBE_EXIT=$?
    set -e
    cat "$PROBE_LOG"

    if [[ "$STEP_PROBE_EXIT" -eq 0 && -s "$PROBE_JSON" ]]; then
        STEP_PROBE_STATUS="passed"
        STEP_PROBE_DETAIL="Runtime probe exited 0 and generated JSON report."
    elif [[ "$STEP_PROBE_EXIT" -eq 0 ]]; then
        STEP_PROBE_STATUS="failed"
        STEP_PROBE_DETAIL="Runtime probe exited 0 but did not write expected JSON report '$PROBE_JSON'."
    else
        STEP_PROBE_STATUS="failed"
        STEP_PROBE_DETAIL="Runtime probe failed with exit code $STEP_PROBE_EXIT."
    fi
else
    STEP_PROBE_STATUS="failed"
    STEP_PROBE_EXIT="127"
    STEP_PROBE_DETAIL="Executable '$APP_EXE' not found; cannot execute --verify-macos-runtime."
fi

echo ""
if [[ "$SKIP_TESTS" != "true" ]]; then
    echo "[4/6] Running xUnit MacOsRuntime + AppUpdateMacOsTests..."
    mkdir -p "$TRX_DIR"
    TEST_BIN_DIR="$REPO_ROOT/AssetStudio.Tests/bin/$CONFIGURATION/net11.0"

    set +e
    (
        set -euo pipefail
        dotnet restore "$REPO_ROOT/AssetStudio.Tests/AssetStudio.Tests.csproj" --locked-mode
        dotnet build "$REPO_ROOT/AssetStudio.Tests/AssetStudio.Tests.csproj" -c "$CONFIGURATION" --no-restore
        if [[ -s "$APP_DYLIB" ]]; then
            mkdir -p "$TEST_BIN_DIR/$ARCH_FOLDER"
            cp -f "$APP_DYLIB" "$TEST_BIN_DIR/$ARCH_FOLDER/libTexture2DDecoderNative.dylib"
            cp -f "$APP_DYLIB" "$TEST_BIN_DIR/libTexture2DDecoderNative.dylib"
        fi
        MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 \
            dotnet test "$REPO_ROOT/AssetStudio.Tests/AssetStudio.Tests.csproj" \
                -c "$CONFIGURATION" \
                --no-build \
                --filter "Category=MacOsRuntime|FullyQualifiedName~AppUpdateMacOsTests" \
                --verbosity normal \
                --logger "trx;LogFileName=macos-runtime-tests.trx" \
                --results-directory "$TRX_DIR"
    ) 2>&1 | tee "$TEST_LOG"
    test_rc="${PIPESTATUS[0]}"
    set -e

    if [[ "$test_rc" -eq 0 ]]; then
        STEP_TESTS_STATUS="passed"
        STEP_TESTS_DETAIL="xUnit MacOsRuntime and AppUpdateMacOsTests passed."
    else
        STEP_TESTS_STATUS="failed"
        STEP_TESTS_DETAIL="dotnet test exited with code $test_rc."
    fi
else
    echo "[4/6] Skipping xUnit tests (--skip-tests)."
    STEP_TESTS_STATUS="skipped"
    STEP_TESTS_DETAIL="Skipped via --skip-tests."
fi

echo ""
echo "[5/6] Running AssetStudio.CLI smoke test (compressed Texture2D decode + GLB export)..."
FIXTURE_PATH="$REPO_ROOT/AssetStudio.Tests/Fixtures/Unity/6000.5/fixture/StandaloneWindows64/lz4/fixture"
SMOKE_CLI_BIN="$CLI_EXE"
shopt -s nullglob
cli_tarballs=("$REPO_ROOT/dist/AssetStudio.CLI-${RID}-"*.tar.gz)
shopt -u nullglob
if [[ ${#cli_tarballs[@]} -gt 0 ]]; then
    newest_cli_tarball="$(ls -t "${cli_tarballs[@]}" 2>/dev/null | awk 'NR==1{print}' || printf '%s' "${cli_tarballs[0]}")"
    CLI_UNPACK_DIR="$WORK_TMP/cli-unpacked"
    mkdir -p "$CLI_UNPACK_DIR"
    tar -xzf "$newest_cli_tarball" -C "$CLI_UNPACK_DIR"
    if [[ -x "$CLI_UNPACK_DIR/AssetStudio.CLI-${RID}/AssetStudio.CLI" ]]; then
        SMOKE_CLI_BIN="$CLI_UNPACK_DIR/AssetStudio.CLI-${RID}/AssetStudio.CLI"
    fi
fi

if [[ -x "$SMOKE_CLI_BIN" && -f "$FIXTURE_PATH" ]]; then
    set +e
    (
        set -euo pipefail
        echo "  CLI binary: $SMOKE_CLI_BIN"
        cli_ver="$("$SMOKE_CLI_BIN" --version)"
        echo "  CLI version: $cli_ver"
        [[ "$cli_ver" == AssetStudio.CLI\ v* ]]
        "$SMOKE_CLI_BIN" --help >/dev/null
        scan_out="$("$SMOKE_CLI_BIN" scan --no-local-profiles "$FIXTURE_PATH" --json)"
        python3 - "$scan_out" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
PY

        tex_bmp_dir="$WORK_TMP/cli-tex-bmp"
        "$SMOKE_CLI_BIN" export --no-local-profiles --no-decompression-cache "$FIXTURE_PATH" --type Texture2D --filter tex_dxt1 --image-format bmp --output "$tex_bmp_dir" >/dev/null
        python3 - "$tex_bmp_dir/Texture2D/tex_dxt1.bmp" <<'PY'
import struct, sys
with open(sys.argv[1], "rb") as fh:
    raw = fh.read()
assert raw[:2] == b"BM", "Invalid BMP magic"
offset = struct.unpack_from("<I", raw, 10)[0]
width = struct.unpack_from("<i", raw, 18)[0]
height = struct.unpack_from("<i", raw, 22)[0]
assert width == 64 and height == 64, (width, height)
assert len(raw) == offset + 64 * 64 * 4, len(raw)
white = offset + 63 * 64 * 4
assert raw[white] == 255 and raw[white + 1] == 255 and raw[white + 2] == 255, raw[white:white+4]
assert raw[offset + 2] <= 48 and raw[offset + 63 * 4 + 2] >= 207, (raw[offset + 2], raw[offset + 63 * 4 + 2])
print("  [OK] DXT1 Texture2D native decode pixel check passed (64x64)")
PY

        tex_png_dir="$WORK_TMP/cli-tex-png"
        "$SMOKE_CLI_BIN" export --no-local-profiles --no-decompression-cache "$FIXTURE_PATH" --type Texture2D --filter tex_dxt1 --image-format png --output "$tex_png_dir" >/dev/null
        python3 - "$tex_png_dir/Texture2D/tex_dxt1.png" <<'PY'
import sys
with open(sys.argv[1], "rb") as fh:
    assert fh.read(4) == b"\x89PNG"
print("  [OK] PNG Texture2D export header verified")
PY

        glb_out="$WORK_TMP/cli-scene/scene.glb"
        "$SMOKE_CLI_BIN" export-scene --no-local-profiles --no-decompression-cache "$FIXTURE_PATH" --mode glb --output "$glb_out" >/dev/null
        python3 - "$glb_out" <<'PY'
import sys
with open(sys.argv[1], "rb") as fh:
    assert fh.read(4) == b"glTF"
print("  [OK] GLB scene export header verified")
PY
    ) 2>&1 | tee "$CLI_LOG"
    cli_rc="${PIPESTATUS[0]}"
    set -e

    if [[ "$cli_rc" -eq 0 ]]; then
        STEP_CLI_STATUS="passed"
        STEP_CLI_DETAIL="Unpacked AssetStudio.CLI verified (--version, scan, native DXT1 Texture2D BMP/PNG decode + pixel assertions, GLB export)."
    else
        STEP_CLI_STATUS="failed"
        STEP_CLI_DETAIL="CLI smoke test failed with exit code $cli_rc."
    fi
else
    STEP_CLI_STATUS="failed"
    STEP_CLI_DETAIL="CLI executable '$SMOKE_CLI_BIN' or Unity fixture '$FIXTURE_PATH' missing."
fi

echo ""
if [[ "$SKIP_GUI_LAUNCH" != "true" ]]; then
    echo "[6/6] Running live GUI startup sanity check (${GUI_TIMEOUT}s)..."
    if [[ -x "$APP_EXE" ]]; then
        set +e
        python3 - "$APP_EXE" "$GUI_TIMEOUT" "$GUI_LOG" <<'PY'
import os, signal, subprocess, sys, time

exe_path, timeout_s, log_path = sys.argv[1], int(sys.argv[2]), sys.argv[3]
crash_logs = [
    os.path.expanduser("~/Library/Application Support/AssetStudio/crash.log"),
    os.path.expanduser("~/.local/share/AssetStudio/crash.log"),
]
before_sizes = {p: (os.path.getsize(p) if os.path.exists(p) else 0) for p in crash_logs}

with open(log_path, "wb") as log_fh:
    proc = subprocess.Popen(
        [exe_path],
        stdout=log_fh,
        stderr=subprocess.STDOUT,
        cwd=os.path.dirname(exe_path),
    )

    deadline = time.monotonic() + timeout_s
    exited_early = None
    while time.monotonic() < deadline:
        rc = proc.poll()
        if rc is not None:
            exited_early = rc
            break
        time.sleep(0.25)

    if exited_early is not None:
        print(f"GUI exited prematurely with exit code {exited_early}")
        sys.exit(1)

    proc.terminate()
    try:
        proc.wait(timeout=5)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=3)

new_crash_entries = []
for p, old_sz in before_sizes.items():
    if os.path.exists(p) and os.path.getsize(p) > old_sz:
        new_crash_entries.append(p)

if new_crash_entries:
    print(f"New crash log entries detected: {', '.join(new_crash_entries)}")
    sys.exit(1)

print(f"GUI launched cleanly and stayed alive for {timeout_s}s with zero crash log entries.")
sys.exit(0)
PY
        gui_rc=$?
        set -e

        if [[ "$gui_rc" -eq 0 ]]; then
            STEP_GUI_STATUS="passed"
            STEP_GUI_DETAIL="AssetStudio.app launched cleanly and remained healthy for ${GUI_TIMEOUT}s with zero crash.log entries."
        else
            STEP_GUI_STATUS="failed"
            STEP_GUI_DETAIL="GUI startup check failed (exit=$gui_rc)."
            if [[ -s "$GUI_LOG" ]]; then
                echo "  --- AssetStudio.Avalonia stdout/stderr (last 30 lines) ---" >&2
                tail -n 30 "$GUI_LOG" >&2
            fi
        fi
    else
        STEP_GUI_STATUS="failed"
        STEP_GUI_DETAIL="AssetStudio.app executable missing."
    fi
else
    echo "[6/6] Skipping live GUI window launch check (--skip-gui-launch / headless)."
    STEP_GUI_STATUS="skipped"
    STEP_GUI_DETAIL="Skipped (headless or --skip-gui-launch)."
fi

LOCKFILE_DIRTY="$(git -C "$REPO_ROOT" status --porcelain -- '**/packages.lock.json' 'packages.lock.json' 2>/dev/null || true)"
LOCKFILE_STATUS="passed"
if [[ -n "$LOCKFILE_DIRTY" ]]; then
    LOCKFILE_STATUS="failed"
fi

mkdir -p "$(dirname "$REPORT_MD")" "$(dirname "$REPORT_JSON")"

python3 - \
    "$REPORT_MD" \
    "$REPORT_JSON" \
    "$PROBE_JSON" \
    "$TRX_DIR/macos-runtime-tests.trx" \
    "$GPU_INFO_FILE" \
    "$AUDIO_INFO_FILE" \
    "$REPO_ROOT" \
    "$RID" \
    "$CONFIGURATION" \
    "$SELF_CONTAINED" \
    "$MACOS_PRODUCT" \
    "$MACOS_VERSION" \
    "$MACOS_BUILD" \
    "$HOST_ARCH" \
    "$CPU_BRAND" \
    "$CPU_CORES" \
    "$GIT_BRANCH" \
    "$GIT_COMMIT" \
    "$LAUNCHCTL_MANAGER" \
    "$HEADLESS" \
    "$STEP_PUBLISH_STATUS" \
    "$STEP_PUBLISH_DETAIL" \
    "$STEP_PROBE_STATUS" \
    "$STEP_PROBE_EXIT" \
    "$STEP_PROBE_DETAIL" \
    "$STEP_TESTS_STATUS" \
    "$STEP_TESTS_DETAIL" \
    "$STEP_CLI_STATUS" \
    "$STEP_CLI_DETAIL" \
    "$STEP_GUI_STATUS" \
    "$STEP_GUI_DETAIL" \
    "$LOCKFILE_STATUS" <<'PY'
import datetime, glob, json, os, re, sys, xml.etree.ElementTree as ET

(
    report_md,
    report_json,
    probe_json_path,
    trx_path,
    gpu_file,
    audio_file,
    repo_root,
    rid,
    configuration,
    self_contained,
    macos_product,
    macos_version,
    macos_build,
    host_arch,
    cpu_brand,
    cpu_cores,
    git_branch,
    git_commit,
    launchctl_mgr,
    headless_flag,
    pub_status,
    pub_detail,
    probe_status,
    probe_exit,
    probe_detail,
    tests_status,
    tests_detail,
    cli_status,
    cli_detail,
    gui_status,
    gui_detail,
    lockfile_status,
) = sys.argv[1:]

def extract_profiler_lines(path, patterns, limit=10):
    if not os.path.isfile(path):
        return []
    out = []
    with open(path, "r", encoding="utf-8", errors="replace") as fh:
        for line in fh:
            s = line.strip()
            if any(p in s for p in patterns):
                out.append(s)
                if len(out) >= limit:
                    break
    return out

gpu_lines = extract_profiler_lines(gpu_file, ["Chipset Model:", "Vendor:", "Metal Support:", "VRAM", "Resolution:"])
audio_lines = extract_profiler_lines(audio_file, ["Default Output Device:", "Output Channels:", "Manufacturer:", "Transport:"])

probe_data = None
if os.path.isfile(probe_json_path) and os.path.getsize(probe_json_path) > 0:
    try:
        with open(probe_json_path, "r", encoding="utf-8") as fh:
            probe_data = json.load(fh)
    except Exception as exc:
        probe_data = {"parseError": str(exc)}
        probe_status = "failed"
        probe_detail = f"Runtime probe JSON failed to parse: {exc}"

if isinstance(probe_data, dict) and probe_data.get("passed") is False:
    probe_status = "failed"
    probe_detail = f"Runtime probe reported overallStatus={probe_data.get('overallStatus', 'failed')}."

trx_summary = None
if os.path.isfile(trx_path):
    try:
        tree = ET.parse(trx_path)
        root = tree.getroot()
        ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
        counters = root.find(".//t:ResultSummary/t:Counters", ns)
        if counters is not None:
            trx_summary = {
                "total": int(counters.attrib.get("total", "0")),
                "executed": int(counters.attrib.get("executed", "0")),
                "passed": int(counters.attrib.get("passed", "0")),
                "failed": int(counters.attrib.get("failed", "0")),
                "skipped": int(counters.attrib.get("notExecuted", "0")),
            }
    except Exception:
        trx_summary = None

dist_artifacts = []
dist_dir = os.path.join(repo_root, "dist")
if os.path.isdir(dist_dir):
    for name in sorted(os.listdir(dist_dir)):
        full = os.path.join(dist_dir, name)
        if name.endswith(".tar.gz") or name.startswith("SHA256SUMS-") or name == "AssetStudio.app":
            kind = "bundle" if os.path.isdir(full) else "file"
            size = 0 if os.path.isdir(full) else os.path.getsize(full)
            dist_artifacts.append({"name": name, "kind": kind, "sizeBytes": size})

stages = [
    {"id": "publish-and-package", "name": "Build Texture2DDecoderNative & Publish (.app + CLI)", "status": pub_status, "detail": pub_detail},
    {"id": "macos-runtime-probe", "name": "Runtime Probe (--verify-macos-runtime)", "status": probe_status, "exitCode": int(probe_exit), "detail": probe_detail},
    {"id": "xunit-macos-runtime", "name": "xUnit (Category=MacOsRuntime + AppUpdateMacOsTests)", "status": tests_status, "detail": tests_detail, "trx": trx_summary},
    {"id": "cli-smoke-test", "name": "AssetStudio.CLI Smoke Test (DXT1 Decode + GLB)", "status": cli_status, "detail": cli_detail},
    {"id": "gui-live-launch", "name": "Live AssetStudio.app Startup Check", "status": gui_status, "detail": gui_detail},
    {"id": "lockfile-hygiene", "name": "NuGet packages.lock.json Clean Check", "status": lockfile_status, "detail": "No lockfile drift." if lockfile_status == "passed" else "packages.lock.json was modified!"},
]

failed_stages = [s for s in stages if s["status"] == "failed"]
skipped_stages = [s for s in stages if s["status"] == "skipped"]
overall_passed = len(failed_stages) == 0
overall_status = "failed" if not overall_passed else ("passed-with-skips" if skipped_stages else "passed")

timestamp_utc = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

report = {
    "schemaVersion": 1,
    "timestampUtc": timestamp_utc,
    "overallStatus": overall_status,
    "passed": overall_passed,
    "host": {
        "osProduct": macos_product,
        "osVersion": macos_version,
        "osBuild": macos_build,
        "hostArch": host_arch,
        "targetRid": rid,
        "configuration": configuration,
        "selfContained": self_contained == "true",
        "cpuBrand": cpu_brand,
        "cpuCores": cpu_cores,
        "launchctlManager": launchctl_mgr,
        "headlessMode": headless_flag == "true",
        "gitBranch": git_branch,
        "gitCommit": git_commit,
        "gpuSummary": gpu_lines,
        "audioSummary": audio_lines,
    },
    "stages": stages,
    "runtimeProbe": probe_data,
    "artifacts": dist_artifacts,
}

with open(report_json, "w", encoding="utf-8") as fh:
    json.dump(report, fh, indent=2)
    fh.write("\n")

badge = "PASS" if overall_status == "passed" else ("PASS (with skips)" if overall_status == "passed-with-skips" else "FAIL")
md = []
md.append(f"# AssetStudio macOS Runtime Verification Report — {badge}")
md.append("")
md.append(f"- **Timestamp (UTC):** `{timestamp_utc}`")
md.append(f"- **Git Revision:** `{git_branch}` @ `{git_commit}`")
md.append(f"- **macOS:** {macos_product} {macos_version} (`{macos_build}`)")
md.append(f"- **Hardware:** `{cpu_brand}` (`{host_arch}`, {cpu_cores} cores)")
md.append(f"- **Target Build:** `{rid}` (`{configuration}`, self-contained=`{self_contained}`, session=`{launchctl_mgr}`)")
if gpu_lines:
    md.append(f"- **GPU:** {'; '.join(gpu_lines[:4])}")
if audio_lines:
    md.append(f"- **Audio:** {'; '.join(audio_lines[:4])}")
md.append("")
md.append("## Stage Summary")
md.append("")
md.append("| Stage | Status | Details |")
md.append("| --- | --- | --- |")
for s in stages:
    detail = s["detail"]
    if s["id"] == "xunit-macos-runtime" and trx_summary:
        detail += f" (passed={trx_summary['passed']}, failed={trx_summary['failed']}, skipped={trx_summary['skipped']}, total={trx_summary['total']})"
    md.append(f"| {s['name']} | `{s['status']}` | {detail} |")
md.append("")

md.append("## Native Runtime Probe (`--verify-macos-runtime`)")
md.append("")
if isinstance(probe_data, dict) and isinstance(probe_data.get("checks"), list):
    md.append(f"- **Probe Overall:** `{probe_data.get('overallStatus', 'unknown')}` (exit `{probe_data.get('exitCode', probe_exit)}`)")
    md.append("")
    md.append("| Check ID | Subsystem | Status | Duration | Summary |")
    md.append("| --- | --- | --- | --- | --- |")
    for chk in probe_data["checks"]:
        cid = chk.get("id", "")
        cname = chk.get("name", cid)
        cstatus = chk.get("status", "unknown")
        cdur = f"{chk.get('durationMs', 0)} ms"
        csum = (chk.get("summary") or chk.get("error") or "").replace("|", "\\|").replace("\n", " ")
        md.append(f"| `{cid}` | {cname} | `{cstatus}` | {cdur} | {csum} |")
    md.append("")

    for chk in probe_data["checks"]:
        details = chk.get("details")
        if isinstance(details, dict) and details:
            md.append(f"### `{chk.get('id', 'check')}` Details")
            md.append("")
            for k, v in details.items():
                md.append(f"- **{k}:** `{v}`")
            md.append("")
else:
    md.append("_No structured JSON probe output was available._")
    md.append("")

if dist_artifacts:
    md.append("## Packaged Artifacts (`dist/`)")
    md.append("")
    for art in dist_artifacts:
        if art["kind"] == "bundle":
            md.append(f"- `{art['name']}/` (macOS `.app` bundle)")
        else:
            mb = art["sizeBytes"] / (1024 * 1024)
            md.append(f"- `{art['name']}` ({mb:.2f} MB)")
    md.append("")

with open(report_md, "w", encoding="utf-8") as fh:
    fh.write("\n".join(md))

print("")
print("======================================================================")
print(f" Overall Result : {badge}")
print(f" Markdown Report: {report_md}")
print(f" JSON Report    : {report_json}")
print("======================================================================")
sys.exit(0 if overall_passed else 1)
PY
