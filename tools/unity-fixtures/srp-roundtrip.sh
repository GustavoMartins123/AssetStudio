#!/bin/bash
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"
EDITORS="${UNITY_EDITORS:?Set UNITY_EDITORS to the folder that holds <version>/Editor/Unity.exe}"
WORK="${SRP_ROUNDTRIP_WORK:-${TMPDIR:-/tmp}/as-srp-rt}"
LOGS="$WORK/logs"

VERSIONS=(${SRP_UNITY_VERSIONS:-2022.3.62f3 6000.0.85f2 6000.3.18f1 6000.7.1f1})
PIPELINES=(${SRP_PIPELINES:-builtin urp hdrp})

mkdir -p "$WORK" "$LOGS"

native_path() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi
}

unity_verify() {
    local ver=$1 pipe=$2 project=$3 log=$4
    local exe="$EDITORS/$ver/Editor/Unity.exe"
    if [ ! -f "$exe" ]; then exe="$EDITORS/$ver/Editor/Unity"; fi
    if [ ! -f "$exe" ]; then
        echo "Unity Editor not found for version $ver under $EDITORS" >&2
        exit 1
    fi

    mkdir -p "$project/Assets/Editor"
    cp "$HERE/SrpRoundtrip/Editor/UnitySrpRoundtripVerifier.cs" "$project/Assets/Editor/"

    echo "== [$ver] Importing & verifying $pipe project: $project"
    if ! "$exe" -batchmode -nographics -quit \
        -projectPath "$(native_path "$project")" \
        -executeMethod UnitySrpRoundtripVerifier.Run \
        -logFile "$(native_path "$LOGS/$log.log")"; then
        echo "Unity $ver failed on $project; see $LOGS/$log.log" >&2
        exit 1
    fi

    if grep -E -q "error CS[0-9]+|ImportFBX Errors|File is corrupted|Shader error in|An error occurred while resolving packages|Failed to resolve packages" "$LOGS/$log.log"; then
        echo "Unity $ver reported import/compile/UPM/shader errors; see $LOGS/$log.log" >&2
        exit 1
    fi

    if [ ! -f "$project/srp_roundtrip_report.json" ]; then
        echo "Unity verifier did not emit srp_roundtrip_report.json; see $LOGS/$log.log" >&2
        exit 1
    fi

    if ! grep -q '"pinkErrorMaterials": 0' "$project/srp_roundtrip_report.json" \
        || ! grep -q '"nullShaderMaterials": 0' "$project/srp_roundtrip_report.json" \
        || ! grep -q '"verifierErrorCount": 0' "$project/srp_roundtrip_report.json"; then
        echo "Roundtrip verification failed material/error assertions in $project/srp_roundtrip_report.json" >&2
        exit 1
    fi

    if [ "$pipe" != "builtin" ] && grep -q '"activeRenderPipelineAsset": ""' "$project/srp_roundtrip_report.json"; then
        echo "SRP verification failed activeRenderPipelineAsset assertion in $project/srp_roundtrip_report.json" >&2
        exit 1
    fi
}

echo "== Exporting synthetic Built-in, URP & HDRP Unity projects via AssetStudio.Tests"
ASSETSTUDIO_SRP_ROUNDTRIP_EXPORT_DIR="$(native_path "$WORK/projects")" \
    dotnet test "$(native_path "$REPO/AssetStudio.Tests/AssetStudio.Tests.csproj")" \
    -c Release --filter "FullyQualifiedName~UnityEditorSrpRoundtripTests" \
    > "$LOGS/srp-export.log" 2>&1

for ver in "${VERSIONS[@]}"; do
    for pipe in "${PIPELINES[@]}"; do
        proj="$WORK/projects/srp-${pipe}-${ver}"
        if [ -d "$proj" ]; then
            unity_verify "$ver" "$pipe" "$proj" "srp-${pipe}-${ver}"
        fi
    done
done

echo "All Built-in/URP/HDRP Unity Editor roundtrips passed. Reports stored under $WORK/projects/*/srp_roundtrip_report.json"
