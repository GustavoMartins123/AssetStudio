#!/usr/bin/env bash
set -euo pipefail

CONFIGURATION="Release"
RUNTIME="linux-x64"
VERSION="${RELEASE_VERSION:-}"
OUTPUT_DIR=""
DIST_DIR="dist"
FIXTURE_PATHS=()
SKIP_NATIVE="false"
SKIP_SMOKE_TEST="false"
NO_RESTORE="false"

while [[ $# -gt 0 ]]; do
  case "$1" in
    -c|--configuration)
      CONFIGURATION="$2"
      shift 2
      ;;
    -r|--runtime)
      RUNTIME="$2"
      shift 2
      ;;
    --version)
      VERSION="$2"
      shift 2
      ;;
    -o|--output)
      OUTPUT_DIR="$2"
      shift 2
      ;;
    --dist-dir)
      DIST_DIR="$2"
      shift 2
      ;;
    --fixture)
      FIXTURE_PATHS+=("$2")
      shift 2
      ;;
    --skip-native)
      SKIP_NATIVE="true"
      shift
      ;;
    --skip-smoke-test)
      SKIP_SMOKE_TEST="true"
      shift
      ;;
    --no-restore)
      NO_RESTORE="true"
      shift
      ;;
    -h|--help)
      echo "Usage: $0 [--configuration Release] [--runtime linux-x64] [--version VER] [--output DIR] [--dist-dir DIR] [--fixture FILE (repeatable)] [--skip-native] [--skip-smoke-test] [--no-restore]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

SCRIPT_DIR="$(dirname "$(readlink -f "$0")")"
REPO_ROOT="$(dirname "$SCRIPT_DIR")"
CLI_PROJECT="$REPO_ROOT/AssetStudio.CLI/AssetStudio.CLI.csproj"
NATIVE_BUILD_DIR="$REPO_ROOT/Texture2DDecoderNative/build"
NATIVE_SO="$NATIVE_BUILD_DIR/libTexture2DDecoderNative.so"

if [[ -z "$OUTPUT_DIR" ]]; then
  OUTPUT_DIR="dist-cli/AssetStudio.CLI-${RUNTIME}"
fi

case "$RUNTIME" in
  *-x86) NATIVE_ARCH_FOLDER="x86" ;;
  *-arm64) NATIVE_ARCH_FOLDER="arm64" ;;
  *) NATIVE_ARCH_FOLDER="x64" ;;
esac

if [[ -z "$VERSION" ]]; then
  PROPS_FILE="$REPO_ROOT/Directory.Build.props"
  if [[ -f "$PROPS_FILE" ]]; then
    VERSION="$(sed -n 's/.*<DefaultReleaseVersion>\([^<]*\)<\/DefaultReleaseVersion>.*/\1/p' "$PROPS_FILE" | head -n 1 | tr -d '[:space:]' || true)"
  fi
fi
if [[ -z "$VERSION" ]]; then
  VERSION="dev"
fi
VERSION="${VERSION#v}"
VERSION="${VERSION#V}"

if [[ "$OUTPUT_DIR" = /* ]]; then
  RESOLVED_OUT="$OUTPUT_DIR"
else
  RESOLVED_OUT="$REPO_ROOT/$OUTPUT_DIR"
fi

if [[ "$DIST_DIR" = /* ]]; then
  RESOLVED_DIST="$DIST_DIR"
else
  RESOLVED_DIST="$REPO_ROOT/$DIST_DIR"
fi

if [[ "$SKIP_NATIVE" != "true" ]]; then
  cmake -S "$REPO_ROOT/Texture2DDecoderNative" -B "$NATIVE_BUILD_DIR" -DCMAKE_BUILD_TYPE="$CONFIGURATION"
  cmake --build "$NATIVE_BUILD_DIR" --parallel
fi

if [[ ! -s "$NATIVE_SO" ]]; then
  echo "Required native texture decoder not found: '$NATIVE_SO'." >&2
  exit 1
fi

rm -rf "$RESOLVED_OUT"
mkdir -p "$RESOLVED_OUT" "$RESOLVED_DIST"

if [[ "$NO_RESTORE" != "true" ]]; then
  dotnet restore "$CLI_PROJECT" -p:RuntimeIdentifier="$RUNTIME" --locked-mode
fi

PUBLISH_ARGS=(
  publish "$CLI_PROJECT"
  -c "$CONFIGURATION"
  -p:RuntimeIdentifier="$RUNTIME"
  --self-contained true
  --no-restore
  --disable-build-servers
  -o "$RESOLVED_OUT"
)
if [[ "$VERSION" != "dev" ]]; then
  PUBLISH_ARGS+=("-p:ReleaseVersion=${VERSION}")
fi

dotnet "${PUBLISH_ARGS[@]}"

mkdir -p "$RESOLVED_OUT/$NATIVE_ARCH_FOLDER"
cp "$NATIVE_SO" "$RESOLVED_OUT/$NATIVE_ARCH_FOLDER/libTexture2DDecoderNative.so"
find "$RESOLVED_OUT" -name '*.pdb' -delete

OUT_PARENT="$(dirname "$RESOLVED_OUT")"
OUT_LEAF="$(basename "$RESOLVED_OUT")"
CLI_TARBALL="$RESOLVED_DIST/AssetStudio.CLI-${RUNTIME}-${VERSION}.tar.gz"
tar -czf "$CLI_TARBALL" -C "$OUT_PARENT" "$OUT_LEAF"

if [[ "$SKIP_SMOKE_TEST" != "true" ]]; then
  UNPACK_DIR="$(mktemp -d)"
  trap 'rm -rf "$UNPACK_DIR"' EXIT
  tar -xzf "$CLI_TARBALL" -C "$UNPACK_DIR"
  if [[ ${#FIXTURE_PATHS[@]} -eq 0 ]]; then
    SMOKE_ARGS=("$UNPACK_DIR/$OUT_LEAF/AssetStudio.CLI")
    if [[ "$VERSION" != "dev" ]]; then
      SMOKE_ARGS+=("$VERSION")
    fi
    SMOKE_ARGS+=("--require-native-decoder")
    bash "$SCRIPT_DIR/smoke-test-cli.sh" "${SMOKE_ARGS[@]}"
  else
    for fixture_item in "${FIXTURE_PATHS[@]}"; do
      SMOKE_ARGS=("$UNPACK_DIR/$OUT_LEAF/AssetStudio.CLI")
      if [[ "$VERSION" != "dev" ]]; then
        SMOKE_ARGS+=("$VERSION")
      fi
      SMOKE_ARGS+=("--require-native-decoder")
      if [[ "$fixture_item" = /* ]]; then
        SMOKE_ARGS+=("--fixture" "$fixture_item")
      else
        SMOKE_ARGS+=("--fixture" "$REPO_ROOT/$fixture_item")
      fi
      bash "$SCRIPT_DIR/smoke-test-cli.sh" "${SMOKE_ARGS[@]}"
    done
  fi
fi

(
  cd "$RESOLVED_DIST"
  rm -f "SHA256SUMS-${RUNTIME}.txt"
  shopt -s nullglob
  targets=(*.AppImage *.deb AssetStudio-"${RUNTIME}"-*.tar.gz AssetStudio.CLI-"${RUNTIME}"-*.tar.gz)
  if [[ ${#targets[@]} -eq 0 ]]; then
    echo "No release archives found in '$RESOLVED_DIST'." >&2
    exit 1
  fi
  LC_ALL=C sha256sum -- "${targets[@]}" > "SHA256SUMS-${RUNTIME}.txt"
  sha256sum -c "SHA256SUMS-${RUNTIME}.txt"
  cat "SHA256SUMS-${RUNTIME}.txt"
)
ls -lh "$CLI_TARBALL"
