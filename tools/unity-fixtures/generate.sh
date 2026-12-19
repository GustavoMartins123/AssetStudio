#!/bin/bash
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"
EDITORS="${UNITY_EDITORS:?Set UNITY_EDITORS to the folder that holds <version>/Editor/Unity.exe}"
WORK="${FIXTURE_WORK:-${TMPDIR:-/tmp}/assetstudio-unity-fixtures}"
OUT="${FIXTURE_OUT:-$REPO/AssetStudio.Tests/Fixtures/Unity}"
LOGS="$WORK/asfix-logs"
V7=7000.0.0a22
V67=6000.7.1f1
V5=6000.5.10f1
V3=6000.3.18f1
V60=6000.0.85f2
V22=2022.3.62f3
V21=2021.3.45f2
V20=2020.3.48f1
V19=2019.4.41f2
V18=2018.4.36f1
V17=2017.4.40f1
V56=5.6.7f1
WIN=StandaloneWindows64
MANIFEST_ROWS=()

mkdir -p "$LOGS"

native_path() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi
}

unity() {
    local ver=$1 log=$2 exe="$EDITORS/$1/Editor/Unity.exe"
    shift 2
    if [ ! -f "$exe" ]; then exe="$EDITORS/$ver/Editor/Unity"; fi
    if ! "$exe" -batchmode -nographics "$@" -quit -logFile "$(native_path "$LOGS/$log.log")"; then
        echo "Unity $ver failed ($*); see $LOGS/$log.log" >&2
        exit 1
    fi
}

unity_gfx() {
    local ver=$1 log=$2 exe="$EDITORS/$1/Editor/Unity.exe"
    shift 2
    if [ ! -f "$exe" ]; then exe="$EDITORS/$ver/Editor/Unity"; fi
    if ! "$exe" -batchmode "$@" -quit -logFile "$(native_path "$LOGS/$log.log")"; then
        echo "Unity $ver failed ($*); see $LOGS/$log.log" >&2
        exit 1
    fi
}

run_method() {
    local ver=$1 project=$2 target=$3 method=$4 log=$5
    echo "== $ver $target $method"
    unity "$ver" "$log" -projectPath "$(native_path "$project")" -buildTarget "$target" -executeMethod "$method"
}

run_method_gfx() {
    local ver=$1 project=$2 target=$3 method=$4 log=$5
    echo "== $ver $target $method"
    unity_gfx "$ver" "$log" -projectPath "$(native_path "$project")" -buildTarget "$target" -executeMethod "$method"
}

ensure_project() {
    local ver=$1 project=$2 sources=$3
    if [ ! -d "$project/Assets" ]; then
        echo "== $ver create $(basename "$project")"
        unity "$ver" "$(basename "$project")-create" -createProject "$(native_path "$project")"
    fi
    cp -r "$sources"/. "$project/Assets/"
}

ensure_scriptable_build_pipeline() {
    local manifest="$1/Packages/manifest.json"
    if ! grep -q '"com.unity.scriptablebuildpipeline"' "$manifest"; then
        sed -i 's/"dependencies": {/"dependencies": {\n    "com.unity.scriptablebuildpipeline": "2.6.1",/' "$manifest"
    fi
}

fixture_project() {
    local ver=$1 project="$WORK/asfix-$1"
    ensure_project "$ver" "$project" "$HERE/Project"
    cp "$HERE/Fonts/FiraCode-Regular.ttf" "$project/FixtureFont.ttf"
    if [ -d "$project/Assets/Fixture/Fonts" ]; then
        cp "$HERE/Fonts/FiraCode-Regular.ttf" "$project/Assets/Fixture/Fonts/fixture_font.ttf"
    fi
    if [ "$ver" = "$V5" ]; then
        ensure_scriptable_build_pipeline "$project"
    fi
    if [ "$ver" = "$V22" ]; then
        cp -r "$HERE/Platforms"/. "$project/Assets/"
    fi
    if [ ! -f "$project/Truth/pattern64.png" ]; then
        if [ "$ver" = "$V17" ] || [ "$ver" = "$V56" ]; then
            run_method_gfx "$ver" "$project" "$WIN" MakeAllFixture.Build "$ver-prepare"
        else
            run_method "$ver" "$project" "$WIN" MakeAllFixture.Build "$ver-prepare"
        fi
    fi
}

sprite_project() {
    local ver=$1 project="$WORK/asfix-sprites-$1"
    ensure_project "$ver" "$project" "$HERE/Sprites"
    if [ ! -d "$project/SourcePng" ]; then
        if [ "$ver" = "$V56" ]; then
            run_method_gfx "$ver" "$project" "$WIN" MakeSpriteFixture.Build "$ver-sprites-prepare"
        else
            run_method "$ver" "$project" "$WIN" MakeSpriteFixture.Build "$ver-sprites-prepare"
        fi
    fi
}

hdr_terrain_project() {
    local ver=$1 project="$WORK/asfix-hdrterrain-$1"
    ensure_project "$ver" "$project" "$HERE/HdrTerrain"
    if [ ! -f "$project/Assets/HdrTerrain/FixtureTerrain.prefab" ]; then
        run_method "$ver" "$project" "$WIN" MakeHdrTerrainFixture.Build "$ver-hdrterrain-prepare"
    fi
}

video_project() {
    local ver=$1 project="$WORK/asfix-video-$1"
    ensure_project "$ver" "$project" "$HERE/Video"
    if [ -f "$OUT/6000.5/fixture/Truth/fixture_video.webm" ] && [ ! -f "$project/FixtureVideo.webm" ]; then
        cp "$OUT/6000.5/fixture/Truth/fixture_video.webm" "$project/FixtureVideo.webm"
    fi
    if [ ! -f "$project/Truth/fixture_video.webm" ]; then
        run_method "$ver" "$project" "$WIN" MakeVideoFixture.Build "$ver-video-prepare"
    fi
}

export_roundtrip_packages() {
    local stage="$WORK/asfix-roundtrip-export"
    rm -rf "$stage"
    mkdir -p "$stage"
    echo "== roundtrip export"
    ASSETSTUDIO_ROUNDTRIP_EXPORT_DIR="$(native_path "$stage")" dotnet test "$(native_path "$REPO/AssetStudio.Tests/AssetStudio.Tests.csproj")" \
        -c Release --filter "FullyQualifiedName~UnityEditorRoundtripTests" > "$LOGS/roundtrip-export.log" 2>&1 || true
    local name
    for name in Roundtrip_Scene.unitypackage Roundtrip_KnightPrefab.unitypackage scene-package.json prefab-package.json; do
        if [ ! -f "$stage/$name" ]; then
            echo "Roundtrip export did not write $name; see $LOGS/roundtrip-export.log" >&2
            exit 1
        fi
    done
}

editor_roundtrip() {
    local ver=$1 stage="$WORK/asfix-roundtrip-export" project="$WORK/asfix-roundtrip-$1"
    rm -rf "$project"
    echo "== $ver roundtrip import and verify"
    unity "$ver" "roundtrip-$ver-import-scene" -createProject "$(native_path "$project")" -importPackage "$(native_path "$stage/Roundtrip_Scene.unitypackage")"
    unity "$ver" "roundtrip-$ver-import-prefab" -projectPath "$(native_path "$project")" -importPackage "$(native_path "$stage/Roundtrip_KnightPrefab.unitypackage")"
    mkdir -p "$project/Assets/Editor"
    cp "$HERE/EditorRoundtrip/Editor/UnityRoundtripVerifier.cs" "$project/Assets/Editor/"
    unity "$ver" "roundtrip-$ver-verify" -projectPath "$(native_path "$project")" -executeMethod UnityRoundtripVerifier.Run
    if grep -l -e "ImportFBX Errors" -e "File is corrupted" -e "error CS" "$LOGS/roundtrip-$ver-import-scene.log" "$LOGS/roundtrip-$ver-import-prefab.log" "$LOGS/roundtrip-$ver-verify.log"; then
        echo "Unity reported import or compile errors in the roundtrip logs above" >&2
        exit 1
    fi
    if [ ! -f "$project/roundtrip_report.json" ]; then
        echo "Unity verifier did not write roundtrip_report.json; see $LOGS/roundtrip-$ver-verify.log" >&2
        exit 1
    fi
}

put() {
    local src=$1 rel=$2 unity_version=$3 target=$4 build=$5
    if [ ! -f "$src" ]; then
        echo "Missing generated file: $src" >&2
        exit 1
    fi
    mkdir -p "$(dirname "$OUT/$rel")"
    cp "$src" "$OUT/$rel"
    local hash size
    hash=$(sha256sum "$OUT/$rel" | cut -d' ' -f1)
    size=$(wc -c < "$OUT/$rel" | tr -d ' ')
    MANIFEST_ROWS+=("    { \"path\": \"$rel\", \"unity\": \"$unity_version\", \"target\": \"$target\", \"build\": \"$build\", \"size\": $size, \"sha256\": \"$hash\" }")
}

write_manifest() {
    {
        echo "{"
        echo "  \"generator\": \"tools/unity-fixtures/generate.sh\","
        echo "  \"font\": \"Fira Code 5.002 (SIL Open Font License 1.1, see FONT-OFL.txt)\","
        echo "  \"files\": ["
        local i last=$((${#MANIFEST_ROWS[@]} - 1))
        for i in "${!MANIFEST_ROWS[@]}"; do
            if [ "$i" -lt "$last" ]; then echo "${MANIFEST_ROWS[$i]},"; else echo "${MANIFEST_ROWS[$i]}"; fi
        done
        echo "  ]"
        echo "}"
    } > "$OUT/manifest.json"
}

P7="$WORK/asfix-$V7"
P67="$WORK/asfix-$V67"
P5="$WORK/asfix-$V5"
P3="$WORK/asfix-$V3"
P60="$WORK/asfix-$V60"
P22="$WORK/asfix-$V22"
P21="$WORK/asfix-$V21"
P20="$WORK/asfix-$V20"
P19="$WORK/asfix-$V19"
P18="$WORK/asfix-$V18"
P17="$WORK/asfix-$V17"
P56="$WORK/asfix-$V56"
PS5="$WORK/asfix-sprites-$V5"
PS60="$WORK/asfix-sprites-$V60"
PS22="$WORK/asfix-sprites-$V22"
PS21="$WORK/asfix-sprites-$V21"
PS19="$WORK/asfix-sprites-$V19"
PS56="$WORK/asfix-sprites-$V56"
PH60="$WORK/asfix-hdrterrain-$V60"
PH22="$WORK/asfix-hdrterrain-$V22"
PH21="$WORK/asfix-hdrterrain-$V21"
PH19="$WORK/asfix-hdrterrain-$V19"
PV60="$WORK/asfix-video-$V60"
PV22="$WORK/asfix-video-$V22"

rm -rf "$P7/Out/$WIN/lz4" "$P7/Out/$WIN/lzma" "$P7/Out/$WIN/raw-notypetree" \
    "$P67/Out/$WIN/lz4" "$P67/Out/$WIN/lzma" "$P67/Out/$WIN/raw-notypetree" \
    "$P5/Out/$WIN/lz4" "$P5/Out/$WIN/lzma" "$P5/Out/$WIN/raw-notypetree" "$P5/Out/$WIN/extracted" \
    "$P5/Out/Android/lz4" "$P5/Out/Android/lzma" "$P5/Out/Android/raw-notypetree" \
    "$P5/Out/WebGL/lz4" "$P5/Out/WebGL/lzma" "$P5/Out/WebGL/raw-notypetree" "$P5/Out/Player-Mono" \
    "$P3/Out/$WIN/lz4" "$P3/Out/$WIN/lzma" "$P3/Out/$WIN/raw-notypetree" \
    "$P60/Out/$WIN/lz4" "$P60/Out/$WIN/lzma" "$P60/Out/$WIN/raw-notypetree" \
    "$P22/Out/$WIN/lz4" "$P22/Out/$WIN/lzma" "$P22/Out/$WIN/raw-notypetree" \
    "$P22/Out/Android/lz4" "$P22/Out/Android/lzma" "$P22/Out/Android/raw-notypetree" \
    "$P22/Out/iOS/lz4" \
    "$P22/Out/StandaloneLinux64/lz4" "$P22/Out/StandaloneLinux64/lzma" "$P22/Out/StandaloneLinux64/raw-notypetree" \
    "$P22/Out/StandaloneOSX/lz4" "$P22/Out/StandaloneOSX/lzma" "$P22/Out/StandaloneOSX/raw-notypetree" \
    "$P22/Out/WebGL/lz4" "$P22/Out/WebGL/lzma" "$P22/Out/WebGL/raw-notypetree" "$P22/Out/Player-Mono" \
    "$P21/Out/$WIN/lz4" "$P21/Out/$WIN/lzma" "$P21/Out/$WIN/raw-notypetree" \
    "$P20/Out/$WIN/lz4" "$P20/Out/$WIN/lzma" "$P20/Out/$WIN/raw-notypetree" \
    "$P19/Out/$WIN/lz4" "$P19/Out/$WIN/lzma" "$P19/Out/$WIN/raw-notypetree" "$P19/Out/Player-Mono" \
    "$P18/Out/$WIN/lz4" "$P18/Out/$WIN/lzma" "$P18/Out/$WIN/raw-notypetree" \
    "$P17/Out/$WIN/lz4" "$P17/Out/$WIN/lzma" "$P17/Out/$WIN/raw-notypetree" \
    "$P56/Out/$WIN/lz4" "$P56/Out/$WIN/lzma" "$P56/Out/$WIN/raw-notypetree" "$P56/Out/Player-Mono" \
    "$PS5/Out" "$PS60/Out" "$PS22/Out" "$PS21/Out" "$PS19/Out" "$PS56/Out" \
    "$PH60/Out" "$PH22/Out" "$PH21/Out" "$PH19/Out" \
    "$PV60/Out" "$PV22/Out"

fixture_project "$V7"
run_method "$V7" "$P7" "$WIN" MakeAllFixture.BuildBundles "$V7-$WIN-bundles"

fixture_project "$V67"
run_method "$V67" "$P67" "$WIN" MakeAllFixture.BuildBundles "$V67-$WIN-bundles"

fixture_project "$V5"
run_method "$V5" "$P5" "$WIN" MakeAllFixture.BuildBundles "$V5-$WIN-bundles"
run_method "$V5" "$P5" "$WIN" MakeExtractedFixture.Build "$V5-extracted"
run_method "$V5" "$P5" "$WIN" MakePlayerFixture.BuildMono "$V5-player-mono"
run_method "$V5" "$P5" Android MakeAllFixture.BuildBundles "$V5-Android-bundles"
run_method "$V5" "$P5" WebGL MakeAllFixture.BuildBundles "$V5-WebGL-bundles"

fixture_project "$V3"
run_method "$V3" "$P3" "$WIN" MakeAllFixture.BuildBundles "$V3-$WIN-bundles"

fixture_project "$V60"
run_method "$V60" "$P60" "$WIN" MakeAllFixture.BuildBundles "$V60-$WIN-bundles"

fixture_project "$V22"
run_method "$V22" "$P22" "$WIN" MakeAllFixture.BuildBundles "$V22-$WIN-bundles"
run_method "$V22" "$P22" "$WIN" MakePlayerFixture.BuildMono "$V22-player-mono"
run_method "$V22" "$P22" Android MakeAllFixture.BuildBundles "$V22-Android-bundles"
run_method "$V22" "$P22" iOS MakePlatformFixture.ConfigureIosAndBuild "$V22-iOS-bundles"
run_method "$V22" "$P22" StandaloneLinux64 MakeAllFixture.BuildBundles "$V22-StandaloneLinux64-bundles"
run_method "$V22" "$P22" StandaloneOSX MakeAllFixture.BuildBundles "$V22-StandaloneOSX-bundles"
run_method "$V22" "$P22" WebGL MakeAllFixture.BuildBundles "$V22-WebGL-bundles"

fixture_project "$V21"
run_method "$V21" "$P21" "$WIN" MakeAllFixture.BuildBundles "$V21-$WIN-bundles"

fixture_project "$V20"
run_method "$V20" "$P20" "$WIN" MakeAllFixture.BuildBundles "$V20-$WIN-bundles"

fixture_project "$V19"
run_method "$V19" "$P19" "$WIN" MakeAllFixture.BuildBundles "$V19-$WIN-bundles"
run_method "$V19" "$P19" "$WIN" MakePlayerFixture.BuildMono "$V19-player-mono"

fixture_project "$V18"
run_method "$V18" "$P18" "$WIN" MakeAllFixture.BuildBundles "$V18-$WIN-bundles"

fixture_project "$V17"
run_method "$V17" "$P17" "$WIN" MakeAllFixture.BuildBundles "$V17-$WIN-bundles"

fixture_project "$V56"
run_method "$V56" "$P56" "$WIN" MakeAllFixture.BuildBundles "$V56-$WIN-bundles"
run_method_gfx "$V56" "$P56" "$WIN" MakePlayerFixture.BuildMono "$V56-player-mono"

sprite_project "$V5"
run_method "$V5" "$PS5" "$WIN" MakeSpriteFixture.BuildBundles "$V5-sprites-$WIN"
run_method "$V5" "$PS5" Android MakeSpriteFixture.BuildBundles "$V5-sprites-Android"

sprite_project "$V60"
run_method "$V60" "$PS60" "$WIN" MakeSpriteFixture.BuildBundles "$V60-sprites-$WIN"

sprite_project "$V22"
run_method "$V22" "$PS22" "$WIN" MakeSpriteFixture.BuildBundles "$V22-sprites-$WIN"
run_method "$V22" "$PS22" Android MakeSpriteFixture.BuildBundles "$V22-sprites-Android"

sprite_project "$V21"
run_method "$V21" "$PS21" "$WIN" MakeSpriteFixture.BuildBundles "$V21-sprites-$WIN"

sprite_project "$V19"
run_method "$V19" "$PS19" "$WIN" MakeSpriteFixture.BuildBundles "$V19-sprites-$WIN"

sprite_project "$V56"
run_method_gfx "$V56" "$PS56" "$WIN" MakeSpriteFixture.BuildBundles "$V56-sprites-$WIN"

hdr_terrain_project "$V60"
run_method "$V60" "$PH60" "$WIN" MakeHdrTerrainFixture.BuildBundles "$V60-hdrterrain-$WIN"

hdr_terrain_project "$V22"
run_method "$V22" "$PH22" "$WIN" MakeHdrTerrainFixture.BuildBundles "$V22-hdrterrain-$WIN"

hdr_terrain_project "$V21"
run_method "$V21" "$PH21" "$WIN" MakeHdrTerrainFixture.BuildBundles "$V21-hdrterrain-$WIN"

hdr_terrain_project "$V19"
run_method "$V19" "$PH19" "$WIN" MakeHdrTerrainFixture.BuildBundles "$V19-hdrterrain-$WIN"

video_project "$V60"
run_method "$V60" "$PV60" "$WIN" MakeVideoFixture.BuildBundles "$V60-video-$WIN"

video_project "$V22"
run_method "$V22" "$PV22" "$WIN" MakeVideoFixture.BuildBundles "$V22-video-$WIN"

export_roundtrip_packages
editor_roundtrip "$V67"
editor_roundtrip "$V3"
editor_roundtrip "$V60"
editor_roundtrip "$V22"

rm -rf "$OUT"
mkdir -p "$OUT"
put "$P7/Out/$WIN/lz4/fixture" 7000.0.0a22/fixture/$WIN/lz4/fixture "$V7" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P67/Out/$WIN/lz4/fixture" 6000.7/fixture/$WIN/lz4/fixture "$V67" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P5/Out/$WIN/lz4/fixture" 6000.5/fixture/$WIN/lz4/fixture "$V5" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P5/Out/$WIN/lzma/fixture" 6000.5/fixture/$WIN/lzma/fixture "$V5" "$WIN" "None (LZMA)"
put "$P5/Out/$WIN/raw-notypetree/fixture" 6000.5/fixture/$WIN/raw-notypetree/fixture "$V5" "$WIN" "UncompressedAssetBundle, DisableWriteTypeTree"
put "$P5/Out/$WIN/extracted/fixture" 6000.5/fixture/$WIN/extracted/fixture "$V5" "$WIN" "Scriptable Build Pipeline, ContentBuildFlags.ExtractTypeTree"
put "$P5/Out/$WIN/extracted/typetrees.bin" 6000.5/fixture/$WIN/extracted/typetrees.bin "$V5" "$WIN" "CombineExtractedTypeTreeData"
put "$P5/Out/Android/lz4/fixture" 6000.5/fixture/Android/lz4/fixture "$V5" Android "ChunkBasedCompression (LZ4)"
put "$P5/Out/WebGL/lz4/fixture" 6000.5/fixture/WebGL/lz4/fixture "$V5" WebGL "ChunkBasedCompression (LZ4)"
for name in sharedassets0.assets sharedassets0.assets.resS sharedassets0.resource; do
    put "$P5/Out/Player-Mono/FixtureGame_Data/$name" 6000.5/player-mono/$name "$V5" "$WIN" "Player, Mono"
done
put "$PS5/Out/$WIN/sprites" 6000.5/$WIN/sprites "$V5" "$WIN" "ChunkBasedCompression (LZ4), SpriteAtlas"
put "$PS5/Out/Android/sprites" 6000.5/Android/sprites "$V5" Android "ChunkBasedCompression (LZ4), SpriteAtlas"
put "$P3/Out/$WIN/lz4/fixture" 6000.3/fixture/$WIN/lz4/fixture "$V3" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P60/Out/$WIN/lz4/fixture" 6000.0/fixture/$WIN/lz4/fixture "$V60" "$WIN" "ChunkBasedCompression (LZ4)"
put "$PS60/Out/$WIN/sprites" 6000.0/$WIN/sprites "$V60" "$WIN" "ChunkBasedCompression (LZ4), SpriteAtlas"
put "$PH60/Out/$WIN/hdr-terrain" 6000.0/$WIN/hdr-terrain "$V60" "$WIN" "ChunkBasedCompression (LZ4), HDR Textures and Terrain"
put "$PV60/Out/$WIN/video" 6000.0/$WIN/video "$V60" "$WIN" "ChunkBasedCompression (LZ4), VideoClip"
put "$P22/Out/$WIN/lz4/fixture" 2022.3/fixture/$WIN/lz4/fixture "$V22" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P22/Out/Android/lz4/fixture" 2022.3/fixture/Android/lz4/fixture "$V22" Android "ChunkBasedCompression (LZ4)"
put "$P22/Out/iOS/lz4/fixture" 2022.3/fixture/iOS/lz4/fixture "$V22" iOS "ChunkBasedCompression (LZ4)"
put "$P22/Out/StandaloneLinux64/lz4/fixture" 2022.3/fixture/StandaloneLinux64/lz4/fixture "$V22" StandaloneLinux64 "ChunkBasedCompression (LZ4)"
put "$P22/Out/StandaloneOSX/lz4/fixture" 2022.3/fixture/StandaloneOSX/lz4/fixture "$V22" StandaloneOSX "ChunkBasedCompression (LZ4)"
put "$P22/Out/WebGL/lz4/fixture" 2022.3/fixture/WebGL/lz4/fixture "$V22" WebGL "ChunkBasedCompression (LZ4)"
for name in sharedassets0.assets sharedassets0.assets.resS sharedassets0.resource; do
    put "$P22/Out/Player-Mono/FixtureGame_Data/$name" 2022.3/player-mono/$name "$V22" "$WIN" "Player, Mono"
done
put "$PS22/Out/$WIN/sprites" 2022.3/$WIN/sprites "$V22" "$WIN" "ChunkBasedCompression (LZ4), SpriteAtlas"
put "$PS22/Out/Android/sprites" 2022.3/Android/sprites "$V22" Android "ChunkBasedCompression (LZ4), SpriteAtlas"
put "$PH22/Out/$WIN/hdr-terrain" 2022.3/$WIN/hdr-terrain "$V22" "$WIN" "ChunkBasedCompression (LZ4), HDR Textures and Terrain"
put "$PV22/Out/$WIN/video" 2022.3/$WIN/video "$V22" "$WIN" "ChunkBasedCompression (LZ4), VideoClip"
put "$P21/Out/$WIN/lz4/fixture" 2021.3/fixture/$WIN/lz4/fixture "$V21" "$WIN" "ChunkBasedCompression (LZ4)"
put "$PS21/Out/$WIN/sprites" 2021.3/$WIN/sprites "$V21" "$WIN" "ChunkBasedCompression (LZ4), SpriteAtlas"
put "$PH21/Out/$WIN/hdr-terrain" 2021.3/$WIN/hdr-terrain "$V21" "$WIN" "ChunkBasedCompression (LZ4), HDR Textures and Terrain"
put "$P20/Out/$WIN/lz4/fixture" 2020.3/fixture/$WIN/lz4/fixture "$V20" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P19/Out/$WIN/lz4/fixture" 2019.4/fixture/$WIN/lz4/fixture "$V19" "$WIN" "ChunkBasedCompression (LZ4)"
for name in sharedassets0.assets sharedassets0.assets.resS sharedassets0.resource; do
    put "$P19/Out/Player-Mono/FixtureGame_Data/$name" 2019.4/player-mono/$name "$V19" "$WIN" "Player, Mono"
done
put "$PS19/Out/$WIN/sprites" 2019.4/$WIN/sprites "$V19" "$WIN" "ChunkBasedCompression (LZ4), SpriteAtlas"
put "$PH19/Out/$WIN/hdr-terrain" 2019.4/$WIN/hdr-terrain "$V19" "$WIN" "ChunkBasedCompression (LZ4), HDR Textures and Terrain"
put "$P18/Out/$WIN/lz4/fixture" 2018.4/fixture/$WIN/lz4/fixture "$V18" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P17/Out/$WIN/lz4/fixture" 2017.4/fixture/$WIN/lz4/fixture "$V17" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P56/Out/$WIN/lz4/fixture" 5.6/fixture/$WIN/lz4/fixture "$V56" "$WIN" "ChunkBasedCompression (LZ4)"
put "$P56/Out/$WIN/lzma/fixture" 5.6/fixture/$WIN/lzma/fixture "$V56" "$WIN" "None (LZMA)"
put "$P56/Out/$WIN/raw-notypetree/fixture" 5.6/fixture/$WIN/raw-notypetree/fixture "$V56" "$WIN" "UncompressedAssetBundle, DisableWriteTypeTree"
for name in sharedassets0.assets sharedassets0.assets.resS sharedassets0.resource; do
    put "$P56/Out/Player-Mono/FixtureGame_Data/$name" 5.6/player-mono/$name "$V56" "$WIN" "Player, Mono"
done
put "$PS56/Out/$WIN/sprites" 5.6/$WIN/sprites "$V56" "$WIN" "ChunkBasedCompression (LZ4), Tight Sprites and SpriteRenderer"
put "$WORK/asfix-roundtrip-export/scene-package.json" editor-roundtrip/scene-package.json "$V3" "$WIN" "UnityProjectExporterService scene package contents imported by Unity"
put "$WORK/asfix-roundtrip-export/prefab-package.json" editor-roundtrip/prefab-package.json "$V3" "$WIN" "UnityProjectExporterService prefab package contents imported by Unity"
put "$WORK/asfix-roundtrip-$V3/roundtrip_report.json" editor-roundtrip/roundtrip_report.json "$V3" "$WIN" "UnityRoundtripVerifier report after importing both packages"
put "$WORK/asfix-roundtrip-export/scene-package.json" editor-roundtrip/6000.0/scene-package.json "$V60" "$WIN" "UnityProjectExporterService scene package contents imported by Unity"
put "$WORK/asfix-roundtrip-export/prefab-package.json" editor-roundtrip/6000.0/prefab-package.json "$V60" "$WIN" "UnityProjectExporterService prefab package contents imported by Unity"
put "$WORK/asfix-roundtrip-$V60/roundtrip_report.json" editor-roundtrip/6000.0/roundtrip_report.json "$V60" "$WIN" "UnityRoundtripVerifier report after importing both packages"
put "$WORK/asfix-roundtrip-export/scene-package.json" editor-roundtrip/2022.3/scene-package.json "$V22" "$WIN" "UnityProjectExporterService scene package contents imported by Unity"
put "$WORK/asfix-roundtrip-export/prefab-package.json" editor-roundtrip/2022.3/prefab-package.json "$V22" "$WIN" "UnityProjectExporterService prefab package contents imported by Unity"
put "$WORK/asfix-roundtrip-$V22/roundtrip_report.json" editor-roundtrip/2022.3/roundtrip_report.json "$V22" "$WIN" "UnityRoundtripVerifier report after importing both packages"
for truth in "$P5"/Truth/*; do
    put "$truth" "6000.5/fixture/Truth/$(basename "$truth")" "$V5" source "source data written by MakeAllFixture.Build"
done
put "$PV60/Truth/fixture_video.webm" "6000.5/fixture/Truth/fixture_video.webm" "$V60" source "source data written by MakeVideoFixture.Build"
cp "$HERE/Fonts/OFL.txt" "$OUT/FONT-OFL.txt"
write_manifest
echo "Corpus written to $OUT (${#MANIFEST_ROWS[@]} files)"
