#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 1 ]]; then
  echo "Usage: $0 <path-to-AssetStudio.CLI> [expected-version] [--require-native-decoder] [--fixture <path>]" >&2
  exit 2
fi

cli_bin="$1"
shift

expected_version=""
require_native_decoder="false"
fixture_bundle=""

if [[ $# -gt 0 && "$1" != --* ]]; then
  expected_version="$1"
  shift
fi

while [[ $# -gt 0 ]]; do
  case "$1" in
    --require-native-decoder)
      require_native_decoder="true"
      shift
      ;;
    --fixture)
      if [[ $# -lt 2 || -z "${2:-}" ]]; then
        echo "Error: --fixture requires a path." >&2
        exit 2
      fi
      fixture_bundle="$2"
      shift 2
      ;;
    --expected-version)
      if [[ $# -lt 2 ]]; then
        echo "Error: --expected-version requires a value." >&2
        exit 2
      fi
      expected_version="$2"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

if [[ ! -x "$cli_bin" ]]; then
  echo "CLI executable not found or not executable: '$cli_bin'." >&2
  exit 1
fi

cli_dir="$(dirname "$(readlink -f "$cli_bin")")"
if [[ "$require_native_decoder" == "true" ]]; then
  native_so="$cli_dir/x64/libTexture2DDecoderNative.so"
  if [[ ! -s "$native_so" ]]; then
    echo "Required native texture decoder missing or empty: '$native_so'." >&2
    exit 1
  fi
  echo "[smoke] Verified native decoder: $native_so"
fi

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

echo "[smoke] Checking --help, export-scene --help, and update --help..."
help_out="$("$cli_bin" --help)"
if [[ "$help_out" != *"AssetStudio.CLI"* || "$help_out" != *"export-scene"* || "$help_out" != *"update"* ]]; then
  echo "--help output did not contain expected AssetStudio.CLI / export-scene / update usage." >&2
  exit 1
fi
scene_help_out="$("$cli_bin" export-scene --help)"
if [[ "$scene_help_out" != *"unity-project"* ]]; then
  echo "export-scene --help output missing unity-project description." >&2
  exit 1
fi
update_help_out="$("$cli_bin" update --help)"
if [[ "$update_help_out" != *"--check"* || "$update_help_out" != *"--status"* ]]; then
  echo "update --help output missing --check / --status options." >&2
  exit 1
fi

echo "[smoke] Checking middleware-modules --format json and middleware/compute help..."
mw_modules_json="$("$cli_bin" middleware-modules --format json)"
python3 - "$mw_modules_json" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
assert data["moduleCount"] >= 5, data
modules = data["modules"]
assert len(modules) == data["moduleCount"], data
ids = {m["moduleId"] for m in modules}
expected = {"criware-audio", "external-auxiliary", "external-video", "fmod-audio", "wwise-audio"}
assert expected.issubset(ids), f"Missing modules: {expected - ids}"
PY

mw_inspect_help="$("$cli_bin" middleware-inspect --help)"
for flag in --key-profile --hca-subkey --fmod-key --fmod-xor-mode; do
  if [[ "$mw_inspect_help" != *"$flag"* ]]; then
    echo "middleware-inspect --help output missing expected option '$flag'." >&2
    exit 1
  fi
done

mw_export_help="$("$cli_bin" middleware-export --help)"
for flag in --key-profile --hca-subkey --fmod-key --fmod-xor-mode --decode-audio; do
  if [[ "$mw_export_help" != *"$flag"* ]]; then
    echo "middleware-export --help output missing expected option '$flag'." >&2
    exit 1
  fi
done

mw_demux_help="$("$cli_bin" middleware-demux --help)"
for flag in --key-profile --hca-subkey --fmod-key --fmod-xor-mode --decode-audio; do
  if [[ "$mw_demux_help" != *"$flag"* ]]; then
    echo "middleware-demux --help output missing expected option '$flag'." >&2
    exit 1
  fi
done

compute_help_out="$("$cli_bin" compute inspect --help)"
if [[ "$compute_help_out" != *"--platform"* || "$compute_help_out" != *"--format"* ]]; then
  echo "compute inspect --help output missing expected options." >&2
  exit 1
fi

echo "[smoke] Checking offline update --status --json..."
update_status_json="$("$cli_bin" update --status --json)"
python3 - "$update_status_json" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
assert data["status"] == "status", data
assert data["currentVersion"].startswith("v"), data
PY

echo "[smoke] Checking --version..."
ver_out="$("$cli_bin" --version)"
if [[ "$ver_out" != AssetStudio.CLI\ v* ]]; then
  echo "Unexpected --version output: '$ver_out'." >&2
  exit 1
fi
if [[ -n "$expected_version" && "$ver_out" != *"$expected_version"* ]]; then
  echo "--version output '$ver_out' did not contain expected version '$expected_version'." >&2
  exit 1
fi
echo "[smoke] Version verified: $ver_out"

fixture_dir="$tmp_dir/fixture"
mkdir -p "$fixture_dir"
fixture_path="$fixture_dir/level0"

python3 - "$fixture_path" <<'PY'
import struct, sys

out_path = sys.argv[1]

def aligned_string(text: str) -> bytes:
    raw = text.encode("utf-8")
    pad = (4 - (len(raw) % 4)) % 4
    return struct.pack("<i", len(raw)) + raw + (b"\x00" * pad)

assets = [
    (101, "greeting", "hello-from-cli-smoke"),
    (102, "config", "mode=release"),
]
blobs = [aligned_string(name) + aligned_string(script) for _, name, script in assets]

buf = bytearray(48)
buf += b"2022.3.20f1\x00"
buf += struct.pack("<i", 19)  # StandaloneWindows64
buf += struct.pack("<B", 0)   # no TypeTrees
buf += struct.pack("<i", 1)   # type count
buf += struct.pack("<i", 49)  # TextAsset
buf += struct.pack("<B", 0)   # stripped
buf += struct.pack("<h", -1)  # script type index
buf += b"\x00" * 16           # old type hash

buf += struct.pack("<i", len(blobs))
start = 0
for (path_id, _, _), blob in zip(assets, blobs):
    while len(buf) % 4 != 0:
        buf.append(0)
    buf += struct.pack("<qqIi", path_id, start, len(blob), 0)
    start += (len(blob) + 7) & ~7

buf += struct.pack("<iiiB", 0, 0, 0, 0)
metadata_size = len(buf) - 48
while len(buf) % 16 != 0:
    buf.append(0)
data_offset = len(buf)
for blob in blobs:
    buf += blob
    while (len(buf) - data_offset) % 8 != 0:
        buf.append(0)

struct.pack_into(">I", buf, 8, 22)
struct.pack_into(">I", buf, 20, metadata_size)
struct.pack_into(">q", buf, 24, len(buf))
struct.pack_into(">q", buf, 32, data_offset)

with open(out_path, "wb") as fh:
    fh.write(buf)
PY

echo "[smoke] Checking scan --json..."
scan_json="$("$cli_bin" scan --no-local-profiles "$fixture_dir" --json)"
python3 - "$scan_json" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
assert data["serializedFileCount"] == 1, data
PY

echo "[smoke] Checking list --json..."
list_json="$("$cli_bin" list --no-local-profiles --no-decompression-cache "$fixture_path" --json)"
python3 - "$list_json" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
assert data["count"] == 2, data
PY

echo "[smoke] Checking export --type TextAsset --report..."
out_dir="$tmp_dir/out"
report_path="$tmp_dir/report.json"
"$cli_bin" export --no-local-profiles --no-decompression-cache "$fixture_path" --output "$out_dir" --type TextAsset --report "$report_path" >/dev/null

python3 - "$out_dir" "$report_path" <<'PY'
import json, os, sys
out_dir, report_path = sys.argv[1], sys.argv[2]
with open(os.path.join(out_dir, "TextAsset", "greeting.txt"), "r", encoding="utf-8") as fh:
    assert fh.read() == "hello-from-cli-smoke"
with open(os.path.join(out_dir, "TextAsset", "config.txt"), "r", encoding="utf-8") as fh:
    assert fh.read() == "mode=release"
with open(report_path, "r", encoding="utf-8") as fh:
    report = json.load(fh)
assert report["schemaVersion"] == 1, report
assert report["status"] == "Completed", report
assert report["exportedCount"] == 2, report
assert report["failedCount"] == 0, report
PY

echo "[smoke] Checking export --json..."
out_json_dir="$tmp_dir/out-json"
export_json="$("$cli_bin" export --no-local-profiles --no-decompression-cache "$fixture_path" --output "$out_json_dir" --type TextAsset --json)"
python3 - "$export_json" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
assert data["status"] == "Completed", data
assert data["exportedCount"] == 2, data
PY

echo "[smoke] Checking batch-export --json --report..."
batch_out_dir="$tmp_dir/out-batch"
batch_report="$tmp_dir/batch-report.json"
batch_json="$("$cli_bin" batch-export --no-local-profiles --no-decompression-cache "$fixture_path" --output "$batch_out_dir" --type TextAsset --json --report "$batch_report")"
python3 - "$batch_json" "$batch_report" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
assert data["status"] == "Completed", data
assert data["summary"]["exportedCount"] == 2, data
with open(sys.argv[2], "r", encoding="utf-8") as fh:
    rep = json.load(fh)
assert rep["schemaVersion"] == 1 and rep["status"] == "Completed" and rep["exportedCount"] == 2, rep
PY

echo "[smoke] Checking export-object raw --json --report..."
obj_out_dir="$tmp_dir/out-obj"
obj_report="$tmp_dir/obj-report.json"
obj_json="$("$cli_bin" export-object --no-local-profiles --no-decompression-cache "$fixture_path" raw --file level0 --path-id 101 --output "$obj_out_dir" --json --report "$obj_report")"
python3 - "$obj_json" "$obj_out_dir" <<'PY'
import json, os, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1 and data["status"] == "Completed", data
assert os.path.isfile(os.path.join(sys.argv[2], "object.bin"))
PY

echo "[smoke] Checking partial failure exit code (3) and stdout JSON purity..."
partial_dir="$tmp_dir/out-partial"
partial_report="$tmp_dir/partial-report.json"
partial_stdout="$tmp_dir/partial.stdout"
partial_stderr="$tmp_dir/partial.stderr"
mkdir -p "$partial_dir/TextAsset/greeting.txt"
set +e
"$cli_bin" export --no-local-profiles --no-decompression-cache "$fixture_path" --output "$partial_dir" --type TextAsset --json --report "$partial_report" >"$partial_stdout" 2>"$partial_stderr"
rc_partial=$?
set -e
if [[ $rc_partial -ne 3 ]]; then
  echo "Expected exit code 3 for partial export, got $rc_partial." >&2
  cat "$partial_stderr" >&2
  exit 1
fi
if [[ ! -s "$partial_stderr" ]]; then
  echo "Expected failure diagnostic on stderr during partial export." >&2
  exit 1
fi
python3 - "$partial_stdout" <<'PY'
import json, sys
with open(sys.argv[1], "r", encoding="utf-8") as fh:
    data = json.load(fh)
assert data["schemaVersion"] == 1, data
assert data["status"] == "Partial", data
assert data["exportedCount"] == 1 and data["failedCount"] == 1, data
PY

echo "[smoke] Checking exit code semantics..."
missing_stdout="$tmp_dir/missing.stdout"
set +e
"$cli_bin" unknown-command >/dev/null 2>&1
rc_invalid=$?
"$cli_bin" export --no-local-profiles --no-decompression-cache "$tmp_dir/does-not-exist" --output "$tmp_dir/missing-out" --json >"$missing_stdout" 2>/dev/null
rc_missing=$?
set -e

if [[ $rc_invalid -ne 2 ]]; then
  echo "Expected exit code 2 for unknown command, got $rc_invalid." >&2
  exit 1
fi
if [[ $rc_missing -ne 1 ]]; then
  echo "Expected exit code 1 for missing path, got $rc_missing." >&2
  exit 1
fi
python3 - "$missing_stdout" <<'PY'
import json, sys
with open(sys.argv[1], "r", encoding="utf-8") as fh:
    data = json.load(fh)
assert data["schemaVersion"] == 1 and data["status"] == "Failed", data
PY

if [[ -n "$fixture_bundle" ]]; then
  if [[ ! -f "$fixture_bundle" ]]; then
    echo "Provided --fixture does not exist: '$fixture_bundle'." >&2
    exit 1
  fi

  echo "[smoke] Checking native compressed Texture2D decoding on fixture..."
  tex_out="$tmp_dir/fixture-tex"
  tex_report="$tmp_dir/fixture-tex-report.json"
  tex_json="$("$cli_bin" export --no-local-profiles --no-decompression-cache "$fixture_bundle" --output "$tex_out" --type Texture2D --filter tex_dxt1 --image-format png --json --report "$tex_report")"
  python3 - "$tex_json" "$tex_out" <<'PY'
import json, os, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1 and data["status"] == "Completed" and data["exportedCount"] >= 1, data
png_path = os.path.join(sys.argv[2], "Texture2D", "tex_dxt1.png")
with open(png_path, "rb") as fh:
    sig = fh.read(8)
assert sig[:4] == b"\x89PNG", f"Invalid PNG header: {sig!r}"
PY

  echo "[smoke] Checking export-scene --mode glb on fixture..."
  scene_out="$tmp_dir/fixture-scene/scene.glb"
  scene_report="$tmp_dir/fixture-scene-report.json"
  scene_json="$("$cli_bin" export-scene --no-local-profiles --no-decompression-cache "$fixture_bundle" --mode glb --output "$scene_out" --json --report "$scene_report")"
  python3 - "$scene_json" "$scene_out" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1 and data["status"] == "Completed", data
with open(sys.argv[2], "rb") as fh:
    assert fh.read(4) == b"glTF"
PY

  echo "[smoke] Checking ComputeShader list and compute inspect on fixture..."
  cs_list_json="$("$cli_bin" list --no-local-profiles --no-decompression-cache "$fixture_bundle" --type ComputeShader --json)"
  cs_count="$(python3 - "$cs_list_json" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
print(int(data["count"]))
PY
)"
  if [[ "$cs_count" -gt 0 ]]; then
    compute_json="$("$cli_bin" compute inspect --no-local-profiles --no-decompression-cache "$fixture_bundle" --format json)"
    python3 - "$compute_json" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data["schemaVersion"] == 1, data
assert data["command"] == "compute inspect", data
assert data["count"] >= 1 and data["failedCount"] == 0, data
first = data["computeShaders"][0]
assert first["success"] is True, first
assert first["trailingBytes"] == 0, first
assert len(first["variants"]) >= 1, first
print(f"[smoke] Verified compute inspect for '{first['name']}' ({first['variantCount']} variants, {first['kernelCount']} kernels, 0 trailing bytes).")
PY
  fi
fi

echo "[smoke] All AssetStudio.CLI smoke checks passed!"
