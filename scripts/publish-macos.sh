#!/usr/bin/env bash

set -euo pipefail

export COPYFILE_DISABLE=1

CONFIGURATION="Release"
FRAMEWORK="net10.0"
RID=""
SELF_CONTAINED="true"
OUTPUT_DIR=""
CLI_OUTPUT_DIR=""
DIST_DIR="dist"
VERSION="${RELEASE_VERSION:-}"
PACKAGE_APP="false"
SKIP_GUI="false"
SKIP_CLI="false"
SKIP_NATIVE="false"
SKIP_ARCHIVE="false"
NO_RESTORE="false"
NO_SIGN="false"
FFMPEG_SOURCE_DIR="${ASSETSTUDIO_FFMPEG_DIR:-${FFMPEG_MACOS_DIR:-}}"
OPENAL_SOURCE_DIR="${ASSETSTUDIO_OPENAL_DIR:-${OPENAL_MACOS_DIR:-}}"
DEPLOYMENT_TARGET="${MACOSX_DEPLOYMENT_TARGET:-12.0}"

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

get_cpu_jobs() {
    if command -v sysctl >/dev/null 2>&1; then
        sysctl -n hw.ncpu 2>/dev/null || echo 4
    elif command -v nproc >/dev/null 2>&1; then
        nproc 2>/dev/null || echo 4
    else
        echo 4
    fi
}

compute_sha256_file() {
    if command -v sha256sum >/dev/null 2>&1; then
        LC_ALL=C sha256sum -- "$@"
    elif command -v shasum >/dev/null 2>&1; then
        LC_ALL=C shasum -a 256 -- "$@"
    else
        echo "Error: neither sha256sum nor shasum is installed." >&2
        return 1
    fi
}

verify_sha256_manifest() {
    local manifest="$1"
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum -c "$manifest"
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 -c "$manifest"
    else
        echo "Error: neither sha256sum nor shasum is installed." >&2
        return 1
    fi
}

print_usage() {
    cat <<EOF
Usage: $0 [options]

Builds Texture2DDecoderNative (.dylib), publishes AssetStudio.Avalonia and
AssetStudio.CLI for macOS (osx-arm64 or osx-x64), stages native .dylibs and
optional FFmpeg/OpenAL dylibs, and creates portable .tar.gz archives (plus a
macOS AssetStudio.app bundle and .app.tar.gz when --package-app is specified).

Options:
  --rid, -r, --runtime RID   Target RID: osx-arm64 or osx-x64 (default: host arch)
  -c, --configuration CFG    Build configuration: Release or Debug (default: Release)
  -f, --framework TFM        Target framework (default: net10.0)
  --self-contained BOOL      Publish self-contained: true or false (default: true)
  -o, --output DIR           GUI publish output directory
  --cli-output DIR           CLI publish output directory (default: dist-cli/AssetStudio.CLI-<rid>)
  --dist-dir DIR             Output directory for .app, .tar.gz, and SHA256SUMS (default: dist)
  --version VER              Release version to stamp into binaries and Info.plist
  --package-app              Create AssetStudio.app bundle (Info.plist + icon) and .app.tar.gz
  --ffmpeg-dir DIR           Optional directory containing macOS FFmpeg .dylib files
  --openal-dir DIR           Optional directory containing macOS libopenal*.dylib files
  --deployment-target VER    MACOSX_DEPLOYMENT_TARGET for CMake & Info.plist (default: 12.0)
  --skip-gui                 Do not publish AssetStudio.Avalonia
  --skip-cli                 Do not publish AssetStudio.CLI
  --skip-native              Skip CMake build of Texture2DDecoderNative (still stages existing .dylib)
  --skip-archive             Skip creating .tar.gz archives and SHA256SUMS
  --no-restore               Skip dotnet restore before dotnet publish
  --no-sign                  Skip ad-hoc codesign on macOS
  -h, --help                 Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --rid|-r|--runtime)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: $1 requires a value." >&2
                exit 2
            fi
            RID="$2"
            shift 2
            ;;
        --rid=*)
            RID="${1#--rid=}"
            shift
            ;;
        -c|--configuration)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: $1 requires a value." >&2
                exit 2
            fi
            CONFIGURATION="$2"
            shift 2
            ;;
        --configuration=*)
            CONFIGURATION="${1#--configuration=}"
            shift
            ;;
        -f|--framework)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: $1 requires a value." >&2
                exit 2
            fi
            FRAMEWORK="$2"
            shift 2
            ;;
        --self-contained)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: --self-contained requires true or false." >&2
                exit 2
            fi
            SELF_CONTAINED="$(to_lower "$2")"
            shift 2
            ;;
        --self-contained=*)
            SELF_CONTAINED="$(to_lower "${1#--self-contained=}")"
            shift
            ;;
        -o|--output)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: $1 requires a value." >&2
                exit 2
            fi
            OUTPUT_DIR="$2"
            shift 2
            ;;
        --output=*)
            OUTPUT_DIR="${1#--output=}"
            shift
            ;;
        --cli-output)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: --cli-output requires a value." >&2
                exit 2
            fi
            CLI_OUTPUT_DIR="$2"
            shift 2
            ;;
        --dist-dir)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: --dist-dir requires a value." >&2
                exit 2
            fi
            DIST_DIR="$2"
            shift 2
            ;;
        --version)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: --version requires a value." >&2
                exit 2
            fi
            VERSION="$2"
            shift 2
            ;;
        --version=*)
            VERSION="${1#--version=}"
            shift
            ;;
        --package-app)
            PACKAGE_APP="true"
            shift
            ;;
        --ffmpeg-dir|--ffmpeg-source)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: $1 requires a directory path." >&2
                exit 2
            fi
            FFMPEG_SOURCE_DIR="$2"
            shift 2
            ;;
        --openal-dir)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: --openal-dir requires a directory path." >&2
                exit 2
            fi
            OPENAL_SOURCE_DIR="$2"
            shift 2
            ;;
        --deployment-target)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: --deployment-target requires a macOS version (e.g. 12.0)." >&2
                exit 2
            fi
            DEPLOYMENT_TARGET="$2"
            shift 2
            ;;
        --skip-gui)
            SKIP_GUI="true"
            shift
            ;;
        --skip-cli)
            SKIP_CLI="true"
            shift
            ;;
        --skip-native)
            SKIP_NATIVE="true"
            shift
            ;;
        --skip-archive)
            SKIP_ARCHIVE="true"
            shift
            ;;
        --no-restore)
            NO_RESTORE="true"
            shift
            ;;
        --no-sign)
            NO_SIGN="true"
            shift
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

if [[ -z "$RID" ]]; then
    RID="$(resolve_host_rid)"
fi

case "$RID" in
    osx-arm64)
        ARCH_FOLDER="arm64"
        CMAKE_OSX_ARCH="arm64"
        ;;
    osx-x64)
        ARCH_FOLDER="x64"
        CMAKE_OSX_ARCH="x86_64"
        ;;
    *)
        echo "Error: unsupported macOS RID '$RID'. Expected 'osx-arm64' or 'osx-x64'." >&2
        exit 2
        ;;
esac

case "$SELF_CONTAINED" in
    true|false) ;;
    *)
        echo "Error: --self-contained must be 'true' or 'false' (got '$SELF_CONTAINED')." >&2
        exit 2
        ;;
esac

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd -P)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd -P)"
HOST_OS="$(uname -s 2>/dev/null || echo Unknown)"
HOST_RID="$(resolve_host_rid)"
CPU_JOBS="$(get_cpu_jobs)"

resolve_path() {
    local p="$1"
    if [[ "$p" = /* ]]; then
        printf '%s' "$p"
    else
        printf '%s' "$REPO_ROOT/$p"
    fi
}

DEFAULT_GUI_PUBLISH_DIR="$REPO_ROOT/AssetStudio.Avalonia/bin/$CONFIGURATION/$FRAMEWORK/$RID/publish"
GUI_PUBLISH_DIR="$(resolve_path "${OUTPUT_DIR:-$DEFAULT_GUI_PUBLISH_DIR}")"
DEFAULT_CLI_PUBLISH_DIR="$REPO_ROOT/dist-cli/AssetStudio.CLI-$RID"
CLI_PUBLISH_DIR="$(resolve_path "${CLI_OUTPUT_DIR:-$DEFAULT_CLI_PUBLISH_DIR}")"
RESOLVED_DIST_DIR="$(resolve_path "$DIST_DIR")"

NATIVE_BUILD_DIR="$REPO_ROOT/Texture2DDecoderNative/build-$RID"
NATIVE_DEFAULT_BUILD_DIR="$REPO_ROOT/Texture2DDecoderNative/build"
AVALONIA_PROJECT="$REPO_ROOT/AssetStudio.Avalonia/AssetStudio.Avalonia.csproj"
CLI_PROJECT="$REPO_ROOT/AssetStudio.CLI/AssetStudio.CLI.csproj"

normalize_release_version() {
    local value="${1:-}"
    value="${value#"${value%%[![:space:]]*}"}"
    value="${value%"${value##*[![:space:]]}"}"
    while [[ "$value" =~ ^[vV][0-9] ]]; do
        value="${value#[vV]}"
    done
    printf '%s' "$value"
}

read_default_release_version() {
    local props_file="$REPO_ROOT/Directory.Build.props"
    local raw=""
    if [[ -f "$props_file" ]]; then
        raw="$(sed -n 's/.*<DefaultReleaseVersion>\([^<]*\)<\/DefaultReleaseVersion>.*/\1/p' "$props_file" | head -n 1 || true)"
    fi
    normalize_release_version "$raw"
}

query_git_release_tag() {
    if ! command -v git >/dev/null 2>&1; then
        return 1
    fi
    local tag=""
    tag="$(git -C "$REPO_ROOT" -c versionsort.suffix=- tag "$@" --list 'v[0-9]*' --sort=-v:refname 2>/dev/null | head -n 1 || true)"
    if [[ "$tag" =~ ^[vV][0-9]+(\.[0-9]+){1,3}(-[0-9A-Za-z.-]+)?$ ]]; then
        normalize_release_version "$tag"
        return 0
    fi
    return 1
}

compare_numeric_versions() {
    local v1="${1%%-*}"
    local v2="${2%%-*}"
    local -a a1 a2
    IFS='.' read -r -a a1 <<< "$v1"
    IFS='.' read -r -a a2 <<< "$v2"
    local i n1 n2
    for i in 0 1 2 3; do
        n1="${a1[$i]:-0}"
        n2="${a2[$i]:-0}"
        if (( 10#$n1 > 10#$n2 )); then
            echo 1
            return 0
        elif (( 10#$n1 < 10#$n2 )); then
            echo -1
            return 0
        fi
    done
    echo 0
}

resolve_release_version() {
    local explicit_version="$1"
    local normalized
    normalized="$(normalize_release_version "$explicit_version")"
    if [[ -n "$normalized" ]]; then
        printf '%s' "$normalized"
        return 0
    fi

    local default_ver
    default_ver="$(read_default_release_version)"

    local exact_tag=""
    if exact_tag="$(query_git_release_tag --points-at HEAD)"; then
        printf '%s' "$exact_tag"
        return 0
    fi

    local git_tag=""
    if ! git_tag="$(query_git_release_tag --merged HEAD)"; then
        git_tag="$(query_git_release_tag || true)"
    fi

    if [[ -z "$git_tag" ]]; then
        printf '%s' "${default_ver:-0.26.0}"
        return 0
    fi
    if [[ -z "$default_ver" ]]; then
        printf '%s' "$git_tag"
        return 0
    fi

    local cmp
    cmp="$(compare_numeric_versions "$git_tag" "$default_ver")"
    if (( cmp > 0 )); then
        printf '%s' "$git_tag"
    elif (( cmp < 0 )); then
        printf '%s' "$default_ver"
    elif [[ "$git_tag" != *-* || "$default_ver" == *-* ]]; then
        printf '%s' "$git_tag"
    else
        printf '%s' "$default_ver"
    fi
}

RESOLVED_VERSION="$(resolve_release_version "$VERSION")"
BUNDLE_NUMERIC_VERSION="${RESOLVED_VERSION%%-*}"
if [[ ! "$BUNDLE_NUMERIC_VERSION" =~ ^[0-9]+(\.[0-9]+){1,3}$ ]]; then
    BUNDLE_NUMERIC_VERSION="0.26.0"
fi

echo "=== AssetStudio macOS Publish ($RID, $CONFIGURATION, self-contained=$SELF_CONTAINED, version=$RESOLVED_VERSION) ==="

NATIVE_DYLIB=""
build_or_locate_native_dylib() {
    if [[ "$SKIP_NATIVE" != "true" ]]; then
        if [[ "$HOST_OS" != "Darwin" ]]; then
            echo "Error: building libTexture2DDecoderNative.dylib requires macOS (current host: $HOST_OS). Use --skip-native to stage a prebuilt .dylib." >&2
            exit 1
        fi
        if ! command -v cmake >/dev/null 2>&1; then
            echo "Error: cmake is required to build Texture2DDecoderNative (install with: brew install cmake)." >&2
            exit 1
        fi

        echo "--> Building Texture2DDecoderNative ($CMAKE_OSX_ARCH, macOS >= $DEPLOYMENT_TARGET)..."
        mkdir -p "$NATIVE_BUILD_DIR"
        cmake -S "$REPO_ROOT/Texture2DDecoderNative" \
            -B "$NATIVE_BUILD_DIR" \
            -DCMAKE_BUILD_TYPE="$CONFIGURATION" \
            -DCMAKE_OSX_ARCHITECTURES="$CMAKE_OSX_ARCH" \
            -DCMAKE_OSX_DEPLOYMENT_TARGET="$DEPLOYMENT_TARGET"
        cmake --build "$NATIVE_BUILD_DIR" --config "$CONFIGURATION" --parallel "$CPU_JOBS"

        NATIVE_DYLIB="$NATIVE_BUILD_DIR/libTexture2DDecoderNative.dylib"
        if [[ ! -s "$NATIVE_DYLIB" ]]; then
            echo "Error: CMake build completed but '$NATIVE_DYLIB' was not produced." >&2
            exit 1
        fi

        if command -v lipo >/dev/null 2>&1; then
            local built_archs
            built_archs="$(lipo -archs "$NATIVE_DYLIB" 2>/dev/null || true)"
            echo "    Built dylib architectures: ${built_archs:-unknown}"
            if [[ -n "$built_archs" && " $built_archs " != *" $CMAKE_OSX_ARCH "* ]]; then
                echo "Error: expected Mach-O slice '$CMAKE_OSX_ARCH' in '$NATIVE_DYLIB', found '$built_archs'." >&2
                exit 1
            fi
        fi

        if [[ "$RID" == "$HOST_RID" ]]; then
            mkdir -p "$NATIVE_DEFAULT_BUILD_DIR"
            cp -f "$NATIVE_DYLIB" "$NATIVE_DEFAULT_BUILD_DIR/libTexture2DDecoderNative.dylib"
        fi
    else
        if [[ -s "$NATIVE_BUILD_DIR/libTexture2DDecoderNative.dylib" ]]; then
            NATIVE_DYLIB="$NATIVE_BUILD_DIR/libTexture2DDecoderNative.dylib"
        elif [[ -s "$NATIVE_DEFAULT_BUILD_DIR/libTexture2DDecoderNative.dylib" ]]; then
            NATIVE_DYLIB="$NATIVE_DEFAULT_BUILD_DIR/libTexture2DDecoderNative.dylib"
        else
            echo "Warning: --skip-native set and no prebuilt libTexture2DDecoderNative.dylib found." >&2
            NATIVE_DYLIB=""
        fi
    fi
}

cleanup_non_macos_artifacts() {
    local target_dir="$1"
    if [[ -d "$target_dir/runtimes" ]]; then
        rm -rf "$target_dir/runtimes/win-x64" \
               "$target_dir/runtimes/win-x86" \
               "$target_dir/runtimes/win-arm64" \
               "$target_dir/runtimes/win" \
               "$target_dir/runtimes/linux-x64" \
               "$target_dir/runtimes/linux-arm64" \
               "$target_dir/runtimes/linux-musl-x64" \
               "$target_dir/runtimes/linux"
        rmdir "$target_dir/runtimes" 2>/dev/null || true
    fi
    rm -f "$target_dir/soft_oal.dll" "$target_dir/OpenAL32.dll"
    rm -rf "$target_dir/temp" "$target_dir/debug"
    find "$target_dir" -type f -name '*.pdb' -delete 2>/dev/null || true
}

adhoc_codesign() {
    local target="$1"
    if codesign --force --timestamp=none --sign - "$target" >/dev/null; then
        return 0
    fi
    touch "$target" 2>/dev/null || true
    sleep 1
    codesign --force --timestamp=none --sign - "$target" >/dev/null
}

stage_native_decoder() {
    local target_dir="$1"
    if [[ -z "$NATIVE_DYLIB" || ! -s "$NATIVE_DYLIB" ]]; then
        return 0
    fi
    mkdir -p "$target_dir/$ARCH_FOLDER"
    cp -f "$NATIVE_DYLIB" "$target_dir/$ARCH_FOLDER/libTexture2DDecoderNative.dylib"
    cp -f "$NATIVE_DYLIB" "$target_dir/libTexture2DDecoderNative.dylib"
    if [[ "$HOST_OS" == "Darwin" && "$NO_SIGN" != "true" ]] && command -v codesign >/dev/null 2>&1; then
        codesign --force --timestamp=none --sign - "$target_dir/$ARCH_FOLDER/libTexture2DDecoderNative.dylib" >/dev/null 2>&1 || true
        codesign --force --timestamp=none --sign - "$target_dir/libTexture2DDecoderNative.dylib" >/dev/null 2>&1 || true
    fi
    echo "    Staged libTexture2DDecoderNative.dylib -> $target_dir/$ARCH_FOLDER/ and $target_dir/"
}

ensure_dylib_alias() {
    local target_dir="$1"
    local alias_name="$2"
    local pattern="$3"
    local alias_path="$target_dir/$alias_name"
    if [[ -e "$alias_path" || -L "$alias_path" ]]; then
        return 0
    fi
    local candidate
    candidate="$(find "$target_dir" -maxdepth 1 \( -type f -o -type l \) -name "$pattern" -print | head -n 1 || true)"
    if [[ -n "$candidate" ]]; then
        ln -sf "$(basename "$candidate")" "$alias_path"
    fi
}

stage_optional_ffmpeg() {
    local target_dir="$1"
    if [[ -z "$FFMPEG_SOURCE_DIR" ]]; then
        return 0
    fi
    if [[ ! -d "$FFMPEG_SOURCE_DIR" ]]; then
        echo "Error: --ffmpeg-dir '$FFMPEG_SOURCE_DIR' does not exist." >&2
        exit 1
    fi

    local ffmpeg_dest="$target_dir/ffmpeg"
    rm -rf "$ffmpeg_dest"
    mkdir -p "$ffmpeg_dest"

    local copied=0
    local lib
    while IFS= read -r lib; do
        [[ -n "$lib" ]] || continue
        cp -pPR "$lib" "$ffmpeg_dest/"
        copied=$((copied + 1))
    done < <(find "$FFMPEG_SOURCE_DIR" -maxdepth 3 \( -type f -o -type l \) \( \
        -name 'libavcodec*.dylib' -o \
        -name 'libavdevice*.dylib' -o \
        -name 'libavfilter*.dylib' -o \
        -name 'libavformat*.dylib' -o \
        -name 'libavutil*.dylib' -o \
        -name 'libswscale*.dylib' -o \
        -name 'libswresample*.dylib' \
    \))

    if [[ "$copied" -eq 0 ]]; then
        echo "Error: no FFmpeg .dylib files found in --ffmpeg-dir '$FFMPEG_SOURCE_DIR'." >&2
        exit 1
    fi

    local tool
    while IFS= read -r tool; do
        [[ -n "$tool" ]] || continue
        cp -pPR "$tool" "$ffmpeg_dest/"
    done < <(find "$FFMPEG_SOURCE_DIR" -maxdepth 3 -type f -name 'ffplay' -perm -111 2>/dev/null || true)

    local notice
    while IFS= read -r notice; do
        [[ -n "$notice" ]] || continue
        cp -f "$notice" "$ffmpeg_dest/"
    done < <(find "$FFMPEG_SOURCE_DIR" -maxdepth 2 -type f \( \
        -iname 'LICENSE*' -o -iname 'COPYING*' -o -iname 'NOTICE*' -o -iname 'README*' \
    \) 2>/dev/null || true)

    ensure_dylib_alias "$ffmpeg_dest" "libavcodec.62.dylib" "libavcodec.62.*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libavcodec.dylib" "libavcodec.62*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libavformat.62.dylib" "libavformat.62.*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libavformat.dylib" "libavformat.62*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libavutil.60.dylib" "libavutil.60.*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libavutil.dylib" "libavutil.60*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libswscale.9.dylib" "libswscale.9.*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libswscale.dylib" "libswscale.9*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libswresample.6.dylib" "libswresample.6.*.dylib"
    ensure_dylib_alias "$ffmpeg_dest" "libswresample.dylib" "libswresample.6*.dylib"

    echo "    Staged $copied FFmpeg .dylib item(s) -> $ffmpeg_dest"
}

stage_optional_openal() {
    local target_dir="$1"
    if [[ -z "$OPENAL_SOURCE_DIR" ]]; then
        return 0
    fi
    if [[ ! -d "$OPENAL_SOURCE_DIR" ]]; then
        echo "Error: --openal-dir '$OPENAL_SOURCE_DIR' does not exist." >&2
        exit 1
    fi

    mkdir -p "$target_dir/$ARCH_FOLDER"
    local copied=0
    local lib
    while IFS= read -r lib; do
        [[ -n "$lib" ]] || continue
        cp -pPR "$lib" "$target_dir/"
        cp -pPR "$lib" "$target_dir/$ARCH_FOLDER/"
        copied=$((copied + 1))
    done < <(find "$OPENAL_SOURCE_DIR" -maxdepth 3 \( -type f -o -type l \) -name 'libopenal*.dylib')

    if [[ "$copied" -eq 0 ]]; then
        echo "Error: no libopenal*.dylib files found in --openal-dir '$OPENAL_SOURCE_DIR'." >&2
        exit 1
    fi

    ensure_dylib_alias "$target_dir" "libopenal.1.dylib" "libopenal.1.*.dylib"
    ensure_dylib_alias "$target_dir" "libopenal.dylib" "libopenal.1*.dylib"
    ensure_dylib_alias "$target_dir/$ARCH_FOLDER" "libopenal.1.dylib" "libopenal.1.*.dylib"
    ensure_dylib_alias "$target_dir/$ARCH_FOLDER" "libopenal.dylib" "libopenal.1*.dylib"

    echo "    Staged $copied OpenAL .dylib item(s) -> $target_dir/ and $target_dir/$ARCH_FOLDER/"
}

publish_dotnet_project() {
    local project_path="$1"
    local out_dir="$2"
    local label="$3"

    echo "--> Publishing $label ($RID, $CONFIGURATION, self-contained=$SELF_CONTAINED)..."
    rm -rf "$out_dir"
    mkdir -p "$out_dir"

    # packages.lock.json tracks win-x64;win-x86;linux-x64.
    # For native macOS framework-dependent builds, use strict --locked-mode (matching cli-portability.yml).
    # For self-contained or cross-arch macOS RID builds, disable lockfile validation/writing and point
    # NuGetLockFilePath at a non-existent file inside an empty temp dir; otherwise NuGet raises NU1005
    # because the tracked packages.lock.json still exists on disk while RestorePackagesWithLockFile=false.
    # This resolves macOS runtime packs via Central Package Management without mutating packages.lock.json.
    local use_locked_framework_dependent="false"
    if [[ "$SELF_CONTAINED" == "false" && "$HOST_OS" == "Darwin" && "$RID" == "$HOST_RID" ]]; then
        use_locked_framework_dependent="true"
    fi

    if [[ "$use_locked_framework_dependent" == "true" ]]; then
        if [[ "$NO_RESTORE" != "true" ]]; then
            dotnet restore "$project_path" --locked-mode
        fi
        dotnet publish "$project_path" \
            -c "$CONFIGURATION" \
            -f "$FRAMEWORK" \
            --self-contained false \
            --no-restore \
            -m:1 \
            -p:ReleaseVersion="$RESOLVED_VERSION" \
            -o "$out_dir"
    else
        local nolock_dir rc=0
        nolock_dir="$(mktemp -d "${TMPDIR:-/tmp}/assetstudio-nolock.XXXXXX")"
        if [[ "$NO_RESTORE" != "true" ]]; then
            dotnet restore "$project_path" \
                -r "$RID" \
                -p:RestorePackagesWithLockFile=false \
                -p:RestoreLockedMode=false \
                -p:NuGetLockFilePath="$nolock_dir/packages.lock.json" || rc=$?
        fi
        if [[ "$rc" -eq 0 ]]; then
            dotnet publish "$project_path" \
                -c "$CONFIGURATION" \
                -f "$FRAMEWORK" \
                -r "$RID" \
                --self-contained "$SELF_CONTAINED" \
                --no-restore \
                -p:RestorePackagesWithLockFile=false \
                -p:RestoreLockedMode=false \
                -p:NuGetLockFilePath="$nolock_dir/packages.lock.json" \
                -m:1 \
                -p:ReleaseVersion="$RESOLVED_VERSION" \
                -o "$out_dir" || rc=$?
        fi
        rm -rf "$nolock_dir"
        if [[ "$rc" -ne 0 ]]; then
            return "$rc"
        fi
    fi

    cleanup_non_macos_artifacts "$out_dir"
    stage_native_decoder "$out_dir"
}

write_macos_launcher() {
    local target_dir="$1"
    local launcher="$target_dir/launch-assetstudio.sh"
    cat > "$launcher" <<EOF
#!/bin/sh
set -eu
HERE="\$(cd "\$(dirname "\$0")" && pwd -P)"
export DYLD_FALLBACK_LIBRARY_PATH="\${HERE}:\${HERE}/${ARCH_FOLDER}:\${HERE}/ffmpeg:/opt/homebrew/lib:/usr/local/lib:\${DYLD_FALLBACK_LIBRARY_PATH:-}"
exec "\${HERE}/AssetStudio.Avalonia" "\$@"
EOF
    chmod +x "$launcher"
}

generate_app_icon_icns() {
    local png_src="$1"
    local icns_dst="$2"

    if [[ ! -f "$png_src" ]]; then
        return 1
    fi

    if [[ "$HOST_OS" == "Darwin" ]] && command -v sips >/dev/null 2>&1 && command -v iconutil >/dev/null 2>&1; then
        local tmp_icon_dir
        tmp_icon_dir="$(mktemp -d "${TMPDIR:-/tmp}/assetstudio-icon.XXXXXX")"
        local iconset="$tmp_icon_dir/AppIcon.iconset"
        mkdir -p "$iconset"

        sips -z 16 16     "$png_src" --out "$iconset/icon_16x16.png" >/dev/null
        sips -z 32 32     "$png_src" --out "$iconset/icon_16x16@2x.png" >/dev/null
        sips -z 32 32     "$png_src" --out "$iconset/icon_32x32.png" >/dev/null
        sips -z 64 64     "$png_src" --out "$iconset/icon_32x32@2x.png" >/dev/null
        sips -z 128 128   "$png_src" --out "$iconset/icon_128x128.png" >/dev/null
        sips -z 256 256   "$png_src" --out "$iconset/icon_128x128@2x.png" >/dev/null
        sips -z 256 256   "$png_src" --out "$iconset/icon_256x256.png" >/dev/null
        sips -z 512 512   "$png_src" --out "$iconset/icon_256x256@2x.png" >/dev/null
        sips -z 512 512   "$png_src" --out "$iconset/icon_512x512.png" >/dev/null
        sips -z 1024 1024 "$png_src" --out "$iconset/icon_512x512@2x.png" >/dev/null

        if iconutil -c icns "$iconset" -o "$icns_dst" >/dev/null 2>&1; then
            rm -rf "$tmp_icon_dir"
            return 0
        fi
        rm -rf "$tmp_icon_dir"
    fi

    return 1
}

package_macos_app_bundle() {
    local app_bundle="$RESOLVED_DIST_DIR/AssetStudio.app"
    local contents_dir="$app_bundle/Contents"
    local macos_dir="$contents_dir/MacOS"
    local resources_dir="$contents_dir/Resources"
    local frameworks_dir="$contents_dir/Frameworks"

    echo "--> Creating macOS bundle: $app_bundle"
    rm -rf "$app_bundle"
    mkdir -p "$macos_dir" "$resources_dir" "$frameworks_dir"

    cp -pPR "$GUI_PUBLISH_DIR"/. "$macos_dir/"
    # Keep non-Mach-O portable helper files out of Contents/MacOS so strict macOS codesign stays clean.
    rm -f "$macos_dir/launch-assetstudio.sh" "$macos_dir/as.png"
    chmod +x "$macos_dir/AssetStudio.Avalonia"

    if [[ -n "$NATIVE_DYLIB" && -s "$NATIVE_DYLIB" ]]; then
        cp -f "$NATIVE_DYLIB" "$frameworks_dir/libTexture2DDecoderNative.dylib"
    fi
    if [[ -n "$OPENAL_SOURCE_DIR" && -d "$OPENAL_SOURCE_DIR" ]]; then
        local oal_lib
        while IFS= read -r oal_lib; do
            [[ -n "$oal_lib" ]] || continue
            cp -pPR "$oal_lib" "$frameworks_dir/"
        done < <(find "$OPENAL_SOURCE_DIR" -maxdepth 3 \( -type f -o -type l \) -name 'libopenal*.dylib')
    fi

    local icon_src="$REPO_ROOT/AssetStudio.Avalonia/Assets/as.png"
    local icon_file_entry=""
    if [[ -f "$icon_src" ]]; then
        cp -f "$icon_src" "$resources_dir/as.png"
        if generate_app_icon_icns "$icon_src" "$resources_dir/AppIcon.icns"; then
            icon_file_entry="AppIcon"
            echo "    Generated $resources_dir/AppIcon.icns"
        else
            icon_file_entry="as.png"
            echo "    Copied $resources_dir/as.png (iconutil unavailable on $HOST_OS)"
        fi
    fi

    cat > "$contents_dir/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>AssetStudio</string>
    <key>CFBundleDisplayName</key>
    <string>AssetStudio</string>
    <key>CFBundleIdentifier</key>
    <string>io.github.gustavomartins123.assetstudio</string>
    <key>CFBundleVersion</key>
    <string>${BUNDLE_NUMERIC_VERSION}</string>
    <key>CFBundleShortVersionString</key>
    <string>${RESOLVED_VERSION}</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleExecutable</key>
    <string>AssetStudio.Avalonia</string>
    <key>CFBundleIconFile</key>
    <string>${icon_file_entry:-AppIcon}</string>
    <key>LSMinimumSystemVersion</key>
    <string>${DEPLOYMENT_TARGET}</string>
    <key>LSApplicationCategoryType</key>
    <string>public.app-category.developer-tools</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSSupportsAutomaticGraphicsSwitching</key>
    <true/>
    <key>NSPrincipalClass</key>
    <string>NSApplication</string>
</dict>
</plist>
EOF

    if [[ "$HOST_OS" == "Darwin" ]] && command -v plutil >/dev/null 2>&1; then
        plutil -lint "$contents_dir/Info.plist"
    fi

    if [[ "$HOST_OS" == "Darwin" && "$NO_SIGN" != "true" ]] && command -v codesign >/dev/null 2>&1; then
        echo "    Ad-hoc signing AssetStudio.app inside-out (Frameworks, MacOS payloads, Mach-O binaries, then bundle)..."
        if command -v xattr >/dev/null 2>&1; then
            xattr -cr "$app_bundle" 2>/dev/null || true
        fi
        find "$app_bundle" -exec touch {} + 2>/dev/null || true
        local candidate file_desc
        local main_exe="$macos_dir/AssetStudio.Avalonia"
        # macOS 15 (Sequoia) treats every regular file inside Contents/MacOS/ (including managed
        # .dll and .json files) as a nested code object during `codesign --verify --deep --strict`.
        # Sign inside-out so non-Mach-O payloads receive com.apple.cs.* xattr signatures before
        # sealing the outer .app bundle.
        while IFS= read -r candidate; do
            [[ -n "$candidate" ]] || continue
            adhoc_codesign "$candidate"
        done < <(find "$frameworks_dir" -type f)
        while IFS= read -r candidate; do
            [[ -n "$candidate" ]] || continue
            if [[ "$candidate" == "$main_exe" ]]; then
                continue
            fi
            adhoc_codesign "$candidate"
        done < <(find "$macos_dir" -type f)
        while IFS= read -r candidate; do
            [[ -n "$candidate" ]] || continue
            if [[ "$candidate" == "$main_exe" ]]; then
                continue
            fi
            file_desc="$(file -b "$candidate" 2>/dev/null || true)"
            case "$file_desc" in
                *Mach-O*)
                    adhoc_codesign "$candidate"
                    ;;
            esac
        done < <(find "$app_bundle" -type f ! -path "$macos_dir/*" ! -path "$frameworks_dir/*" ! -path "$contents_dir/_CodeSignature/*")
        # Sign the outer .app bundle last to sign $main_exe and seal Contents/Resources/ and
        # Info.plist into Contents/_CodeSignature/CodeResources.
        adhoc_codesign "$app_bundle"
        codesign --verify --deep --strict "$app_bundle"
    fi

    if [[ "$SKIP_ARCHIVE" != "true" ]]; then
        local app_tarball="$RESOLVED_DIST_DIR/AssetStudio-${RID}-${RESOLVED_VERSION}.app.tar.gz"
        if [[ "$HOST_OS" == "Darwin" && "$NO_SIGN" != "true" ]]; then
            # Unset COPYFILE_DISABLE so macOS bsdtar archives com.apple.cs.* xattrs produced for
            # signed non-Mach-O files inside Contents/MacOS/, keeping strict deep verify valid.
            env -u COPYFILE_DISABLE tar -czf "$app_tarball" -C "$RESOLVED_DIST_DIR" AssetStudio.app
        else
            tar -czf "$app_tarball" -C "$RESOLVED_DIST_DIR" AssetStudio.app
        fi
        echo "    Created app bundle archive: $app_tarball"

        if [[ "$HOST_OS" == "Darwin" && "$NO_SIGN" != "true" ]] && command -v codesign >/dev/null 2>&1; then
            local verify_extract_dir verify_rc=0
            verify_extract_dir="$(mktemp -d "${TMPDIR:-/tmp}/assetstudio-app-verify.XXXXXX")"
            # Unset COPYFILE_DISABLE so macOS bsdtar restores com.apple.cs.* xattrs during check.
            env -u COPYFILE_DISABLE tar -xzf "$app_tarball" -C "$verify_extract_dir"
            codesign --verify --deep --strict "$verify_extract_dir/AssetStudio.app" || verify_rc=$?
            rm -rf "$verify_extract_dir"
            if [[ "$verify_rc" -ne 0 ]]; then
                echo "Error: extracted AssetStudio.app failed codesign verification (exit=$verify_rc)." >&2
                exit "$verify_rc"
            fi
            echo "    Verified extracted AssetStudio.app signature from archive."
        fi
    fi
}

build_or_locate_native_dylib

mkdir -p "$RESOLVED_DIST_DIR"

if [[ "$SKIP_GUI" != "true" ]]; then
    publish_dotnet_project "$AVALONIA_PROJECT" "$GUI_PUBLISH_DIR" "AssetStudio.Avalonia"
    if [[ ! -x "$GUI_PUBLISH_DIR/AssetStudio.Avalonia" ]]; then
        chmod +x "$GUI_PUBLISH_DIR/AssetStudio.Avalonia" 2>/dev/null || true
    fi
    if [[ ! -f "$GUI_PUBLISH_DIR/AssetStudio.Avalonia" ]]; then
        echo "Error: expected GUI executable '$GUI_PUBLISH_DIR/AssetStudio.Avalonia' was not found." >&2
        exit 1
    fi
    if [[ -f "$REPO_ROOT/AssetStudio.Avalonia/Assets/as.png" ]]; then
        cp -f "$REPO_ROOT/AssetStudio.Avalonia/Assets/as.png" "$GUI_PUBLISH_DIR/as.png"
    fi
    stage_optional_ffmpeg "$GUI_PUBLISH_DIR"
    stage_optional_openal "$GUI_PUBLISH_DIR"
    write_macos_launcher "$GUI_PUBLISH_DIR"

    if [[ "$SKIP_ARCHIVE" != "true" ]]; then
        GUI_STAGE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/assetstudio-gui-stage.XXXXXX")"
        cp -pPR "$GUI_PUBLISH_DIR" "$GUI_STAGE_DIR/AssetStudio-${RID}"
        GUI_TARBALL="$RESOLVED_DIST_DIR/AssetStudio-${RID}-${RESOLVED_VERSION}.tar.gz"
        tar -czf "$GUI_TARBALL" -C "$GUI_STAGE_DIR" "AssetStudio-${RID}"
        rm -rf "$GUI_STAGE_DIR"
        echo "    Created portable GUI archive: $GUI_TARBALL"
    fi

    if [[ "$PACKAGE_APP" == "true" ]]; then
        package_macos_app_bundle
    fi
fi

if [[ "$SKIP_CLI" != "true" ]]; then
    publish_dotnet_project "$CLI_PROJECT" "$CLI_PUBLISH_DIR" "AssetStudio.CLI"
    if [[ ! -x "$CLI_PUBLISH_DIR/AssetStudio.CLI" ]]; then
        chmod +x "$CLI_PUBLISH_DIR/AssetStudio.CLI" 2>/dev/null || true
    fi
    if [[ ! -f "$CLI_PUBLISH_DIR/AssetStudio.CLI" ]]; then
        echo "Error: expected CLI executable '$CLI_PUBLISH_DIR/AssetStudio.CLI' was not found." >&2
        exit 1
    fi

    if [[ "$SKIP_ARCHIVE" != "true" ]]; then
        CLI_STAGE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/assetstudio-cli-stage.XXXXXX")"
        cp -pPR "$CLI_PUBLISH_DIR" "$CLI_STAGE_DIR/AssetStudio.CLI-${RID}"
        CLI_TARBALL="$RESOLVED_DIST_DIR/AssetStudio.CLI-${RID}-${RESOLVED_VERSION}.tar.gz"
        tar -czf "$CLI_TARBALL" -C "$CLI_STAGE_DIR" "AssetStudio.CLI-${RID}"
        rm -rf "$CLI_STAGE_DIR"
        echo "    Created CLI archive: $CLI_TARBALL"
    fi
fi

if [[ "$SKIP_ARCHIVE" != "true" ]]; then
    (
        cd "$RESOLVED_DIST_DIR"
        rm -f "SHA256SUMS-${RID}.txt"
        shopt -s nullglob
        targets=(
            "AssetStudio-${RID}-${RESOLVED_VERSION}.tar.gz"
            "AssetStudio-${RID}-${RESOLVED_VERSION}.app.tar.gz"
            "AssetStudio.CLI-${RID}-${RESOLVED_VERSION}.tar.gz"
        )
        existing=()
        for t in "${targets[@]}"; do
            if [[ -f "$t" ]]; then
                existing+=("$t")
            fi
        done
        if [[ ${#existing[@]} -gt 0 ]]; then
            compute_sha256_file "${existing[@]}" > "SHA256SUMS-${RID}.txt"
            verify_sha256_manifest "SHA256SUMS-${RID}.txt"
            cat "SHA256SUMS-${RID}.txt"
        fi
    )
fi

echo ""
echo "=== macOS publish complete ($RID) ==="
if [[ "$SKIP_GUI" != "true" ]]; then
    echo "  GUI publish dir : $GUI_PUBLISH_DIR"
    if [[ "$PACKAGE_APP" == "true" ]]; then
        echo "  macOS .app      : $RESOLVED_DIST_DIR/AssetStudio.app"
    fi
fi
if [[ "$SKIP_CLI" != "true" ]]; then
    echo "  CLI publish dir : $CLI_PUBLISH_DIR"
fi
if [[ "$SKIP_ARCHIVE" != "true" ]]; then
    echo "  Archives/hashes : $RESOLVED_DIST_DIR"
fi
