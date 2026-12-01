# Compatibility

This page says what is known to work and how we know it. "Reads" means every object of the file is parsed. "Exports correctly" means the exported file was compared with the original source data or checked by a structural validator. These are different claims. A version can be read without any export ever having been checked.

Evidence levels used below:

- **Real Editor fixtures (CI)**: real Unity Editor output committed under `AssetStudio.Tests/Fixtures/Unity/`, SHA-256 verified against `manifest.json`, and run on every CI push without skips (see [How to reproduce](#how-to-reproduce)).
- **CI (synthetic)**: a deterministic test builds the binary file in memory or temp storage following exact Unity layouts and runs on every push, on Windows and Linux. Synthetic coverage never replaces real Unity Editor verification.
- **Real games (local)**: checked by hand on installed builds locally. It can't be reproduced by others.
- **Not verified**: the code may handle it, but nobody has checked.

The table describes release `v0.23.1` (and `main`). Earlier releases introduced Unity `7000.0.0a22`, Tuanjie `1.0–1.11.2+` (including ACL clips & Virtual Geometry), Nintendo Switch block-linear texture deswizzling, Live2D Cubism 3/4/5 preview & export, modular game variant adapters, memory-less GPU-instanced full-scene 3D preview with Hi-Z occlusion culling, Modding Hub & `.asmod` packaging, external `.tpk`/JSON TypeTree schemas, reversible encrypted bundle repacking, direct bundle-header key probing, verified macOS/ARM64 CLI packages, unified Cook-Torrance GGX PBR 3D previews across single assets/prefabs/animated models/full scenes, docked live modding editors, and the GUI Batch Queue. `v0.23.1` adds interactive 3D Move/Rotate/Scale X/Y/Z viewport gizmos and streaming-safe Transform anchoring in the Scene 3D Transform editor, fixes `AnimationClip`/`Avatar`/`ModelGroup` preview switching and face culling on standalone single-asset/material previews, and adds automatic bind-pose skeleton synthesis + direct `.fbx` fallback when exporting standalone skinned `Mesh` assets without a paired `SkinnedMeshRenderer` or `Avatar`.

## Unity versions

| Unity | Detect | Read | Preview | Export | Evidence |
| --- | --- | --- | --- | --- | --- |
| 7000.0 (`7000.0.0a22`, SharedTypeTrees / format 28, UnityFS v9) | validated | validated (shared type trees, registry frames, typed assets) | validated (dynamic font material previews + shared PBR/ShaderLab previews) | validated: textures, audio, text, fonts, meshes, shaders (incl. DXBC disassembly on Windows), animations, MonoBehaviour, GLB | Real Editor fixtures (CI) from `7000.0.0a22` (`StandaloneWindows64`, LZ4) under `AssetStudio.Tests/Fixtures/Unity/7000.0.0a22/` |
| Tuanjie 1.0–1.11.2+ (`2022.3.*t*`) | validated (incl. UnityCN encryption flag detection) | validated (with TypeTrees & stripped binary layouts, plus ACL clip & Virtual Geometry cluster decoding) | partial (standard textures/meshes/audio/text) | validated: TextAsset, Texture2D, AudioClip, Mesh (incl. Virtual Geometry fallback), Renderer/SkinnedMeshRenderer, Shader, AnimationClip (incl. ACL), Animator/AnimatorController | Real Tuanjie 1.11.2 (`2022.3.62t19`) Editor fixtures (CI: `lz4`, `raw-notypetree`, `protected`) under `AssetStudio.Tests/Fixtures/Tuanjie/2022.3.62t19/` + CI (synthetic). Encrypted UnityCN payloads require a user key/adapter. |
| 6000.5 (SerializedFile format 23) | validated | validated (byte-exact objects) | partial (real local GUI checks) | validated: textures (RGBA32/NPOT pixel-exact, native DXT1/DXT5/BC7/ETC2/ASTC decode), PCM audio & text/fonts byte-exact, sprites/SpriteAtlas, meshes, MonoBehaviour incl. `[SerializeReference]`, shaders, animation, GLB | Real Editor fixtures (CI) from `6000.5.10f1` (Windows & Android, LZ4, LZMA, uncompressed, stripped TypeTrees, extracted `tthm` TypeTrees, Mono player `.resS`/`.resource`) + CI (synthetic) for format 23 layout |
| 6000.3 (SerializedFile format 22) | validated | validated (byte-exact objects) | partial (real local GUI checks) | validated: same Windows bundle checks + automated Unity Editor `6000.3.18f1` scene/prefab `.unitypackage` roundtrip (`UnityEditorRoundtripTests`) | Real Editor fixtures (CI) from `6000.3.18f1` (Windows LZ4 + Editor import verification baseline) |
| 6000.4 | validated | expected (same layout as 6000.3 for known classes) | partial (real games local) | partial (scene `.unitypackage` imported in `6000.3.18f1`) | CI (synthetic) for `AnimatorController`/`Shader`/`MeshRenderer` layouts + real games (local); 6000.5 class changes apply only from `6000.5` onward |
| 6000.0 (SerializedFile format 22) | validated | validated (byte-exact objects) | partial (real games local) | validated (synthetic): TextAsset, RGBA32/DXT5/ETC2 PNG, MonoBehaviour JSON, external `.resS`/`.resource` WAV/PNG, Mesh OBJ & GLB | CI (synthetic) (`MultiGenerationUnityCorpusTests`, `UnityReaderFidelityTests`) + real games (local); no real `6000.0` Editor fixture committed yet |
| 2022.3 (SerializedFile format 22) | validated | validated (byte-exact objects) | partial (real games local) | validated (synthetic): TextAsset, RGBA32/DXT1/DXT5/ETC2/ASTC PNG, MonoBehaviour JSON, UnityFS LZMA, stored APK/OBB/ZIP | CI (synthetic) (`MultiGenerationUnityCorpusTests`, `UnityReaderFidelityTests`) + real games (local); no real `2022.3` Editor fixture committed yet |
| 2021.3 (SerializedFile format 22) | validated | validated (byte-exact objects) | partial (real games local) | validated (synthetic): TextAsset, RGBA32/PVRTC/ASTC PNG, MonoBehaviour JSON, UnityFS LZ4, concatenated multi-bundle | CI (synthetic) (`MultiGenerationUnityCorpusTests`, `ModernUnityCompatibilityTests`) + real games (local); no real `2021.3` Editor fixture committed yet |
| 2019.4 (SerializedFile format 21) | validated | validated (byte-exact objects) | partial (real games local) | validated (synthetic): inline & stripped TypeTrees, TextAsset, RGBA32 PNG, MonoBehaviour JSON, external `.resS`/`.resource` WAV/PNG, Mesh OBJ & GLB | CI (synthetic) (`MultiGenerationUnityCorpusTests`) + real games (local); no real `2019.4` Editor fixture committed yet |
| 5.3 – 2020.3 (other versions) | validated | validated on checked games | partial | partial | CI (synthetic) for select class layouts + real games (local) |
| 3.4 – 5.2 | validated | inherited from Perfare/AssetStudio | not verified | not verified | not verified in this fork |
| < 3.4 | not supported | not supported | not supported | not supported | not supported |

## Asset families

| Asset family | Detect | Read | Preview | Export | Evidence & limits |
| --- | --- | --- | --- | --- | --- |
| `Texture2D`, `Texture2DArray`, `Cubemap`, `Sprite`, `SpriteAtlas` | validated | validated | validated (channels, mipmaps, 9-slice/pivot) | validated (`png`/`tga`/`jpg`/`bmp`/`webp`, EXR/TIFF for HDR, atlas JSON, Switch block-linear deswizzling) | Real Editor fixtures (CI) + CI (synthetic). Compressed formats (DXT1/DXT5/BC7/ETC2/ASTC/PVRTC) need the native decoder in `x64/` (or `arm64/`). Nintendo Switch block-linear textures (`BuildTarget.Switch`) are deswizzled for RGBA32/BGRA32/RGBA64/Half/Float/BC1–BC7/ASTC with explicit diagnostics on unknown layouts. |
| Live2D Cubism 3/4/5 (`.moc3`, motions, expressions, physics) | validated | validated | validated (interactive GUI preview: gaze, pan/zoom, expressions/parameters) | validated (`.moc3`, `.model3.json`, PNG textures, `.motion3.json`, `.exp3.json`, `.physics3.json`, optional pose/cdi/userdata) | CI (synthetic) across Cubism 3.0–5.x (`Live2DExporterTests`, `MajorExpansionsTests`) in both GUI and CLI (`export-live2d`). Missing components and unverified versions are explicitly reported. |
| `Mesh`, `SkinnedMeshRenderer`, `Avatar`, `Animator` | validated | validated | validated (OpenGL 3D, skeleton, wireframe) | validated (`glb`/`gltf`, binary `fbx`, `obj`, Unity `.unitypackage`) | Real Editor fixtures (CI) + CI (synthetic) + Blender roundtrip (CI) + Unity `6000.3.18f1` FBX/rig import baseline. |
| `AnimationClip`, `AnimatorController` | validated | validated | validated (3D playback scrubber + Animator Graph) | validated (`.anim`, `.controller`, clip JSON metadata, Graphviz `.dot`) | Real Editor fixtures (CI) + CI (synthetic). Humanoid muscle/retargeting edge cases remain partial. |
| `AudioClip`, `VideoClip`, `MovieTexture` | validated | validated | validated (FFmpeg decode + native audio backends: WinMM/OpenAL on Windows, OpenAL/PulseAudio & PipeWire/ALSA on Linux; CoreAudio/OpenAL implemented for macOS, runtime not verified) | validated (`wav`/`ogg`/native audio, embedded video bytes) | Real Editor fixtures (CI) + CI (synthetic, incl. `CrossPlatformAudioBackendTests`). External FMOD `.bank`, Wwise, CRIWARE not supported. |
| `Material`, `Shader` | validated | validated | explicit mode indicator: `D3D11 Shader` (Windows Built-in 5.3/2017.4/2018.2/2019.3/2020.3/7000.0), `OpenGL Shader` (Linux/macOS Built-in via DXBC-to-GLSL transpilation on OpenGL Core 4.1+ offscreen rendering; verified on Linux, macOS CGL runtime not verified), `PBR Approximation` (cross-platform OpenGL Cook-Torrance GGX for URP, HDRP, Built-in, Shader Graph & custom materials/shader defaults), `Basic Fallback` (empty/unresolved utility materials), or `ShaderLab Text` | partial (ShaderLab disassembly; PBR approximation with explicit per-material diagnostics in glTF; Standard fallback in Unity `.mat`) | Real Editor fixtures (CI) + CI (synthetic headless visual PBR comparison in `ShaderPreviewPbrCoverageTests`, plus DXBC transpiler and Linux OpenGL offscreen shader preview tests). Compiled shader bytecode is not decompiled to original HLSL. |
| `MonoBehaviour`, `ScriptableObject`, `MonoScript` | validated | validated (with TypeTrees or Managed/dummy DLLs) | validated (tree/JSON viewer + Script viewer) | validated (JSON, full streaming Unity YAML, C# `.sln`/`.csproj`, Ghidra scripts) | Real Editor fixtures (CI) + CI (synthetic) + Unity `6000.3.18f1` roundtrip baseline. IL2CPP outputs stubs (no native body decompilation). |
| `Terrain`, `TerrainData`, `TerrainLayer` | validated | validated (incl. stripped 5.3–6000.4) | partial (heightmap/mesh via export) | partial (converted mesh `.fbx`/`.glb` + baked splatmap) | CI (synthetic) + real games (local) + Unity `6000.3.18f1` roundtrip baseline. Not exported as native `.asset` terrain. |
| `GameObject`, `Transform`, `LODGroup`, Colliders, Scenes & Prefabs | validated | validated | validated (Scene Hierarchy + component inspector + full-scene memory-less 3D PBR preview with Hi-Z occlusion culling) | validated (`.glb` instanced scene, `.unity`, `.prefab`, `.unitypackage`, collider `.obj`) | Real Editor fixtures (CI) + CI (synthetic) + Unity `6000.3.18f1` roundtrip (`UnityEditorRoundtripTests`). |
| `Font`, `TMP_FontAsset`, `TextAsset` | validated | validated | validated (text, embedded media, font/TMP atlas) | validated (`.ttf`/`.otf`, raw bytes/detected media) | Real Editor fixtures (CI) + CI (synthetic). |

## How the build was made

| Variant | Status | Evidence |
| --- | --- | --- |
| With TypeTrees | read and exported | Real Editor fixtures (CI): `6000.3` & `6000.5` + CI (synthetic): `2019.4`–`6000.0` |
| Without TypeTrees (player builds, stripped bundles) | read and exported; `MonoBehaviour` custom fields can use Managed assemblies, IL2CPP dummy DLLs, or external `.tpk` / JSON TypeTree schemas (`v0.22.0`) | Real Editor fixtures (CI): `6000.5` `raw-notypetree` & Mono player + CI (synthetic): `2019.4`–`6000.0` (`ExternalTypeTreeSchemaTests`) |
| Extracted TypeTrees (`ContentBuildFlags.ExtractTypeTree`, Unity 6000.5) | read and exported when the TypeTree archive (`typetrees.bin`) is opened with the bundles, in any order | Real Editor fixtures (CI) + CI (synthetic) |
| IL2CPP metadata | read for metadata v24–v31, v39 (6000.3) and v107 (6000.5) | CI (synthetic) + real games (local) |

## Containers and compression

| Container | Status | Evidence |
| --- | --- | --- |
| UnityFS with LZ4/LZ4HC, LZMA or no compression | read and exported | Real Editor fixtures (CI): `6000.3` & `6000.5` + CI (synthetic): `2019.4`–`6000.0` |
| UnityFS with Zstd blocks (custom engines) | read and exported | CI (synthetic) |
| Several bundles concatenated in one file | read and exported, each segment | CI (synthetic) |
| `UnityArchive` | rejected cleanly (`NotSupportedException`) | CI (synthetic) (`UnityArchiveTests`, `MalformedAndTruncatedCorpusTests`) |
| Plain serialized files (`level0`, `sharedassets0.assets`) with `.resS` / `.resource` | read and exported | Real Editor fixtures (CI): `6000.5` Mono player + CI (synthetic): `2019.4` & `6000.0` |
| APK / OBB / ZIP (stored entries read in place) | read and exported | CI (synthetic) |
| Addressables `catalog.json` / `catalog.bin` | dependencies resolved | CI (synthetic) |
| Encrypted files | detected; opened only with a user profile or key | CI (synthetic) for the supported cipher modes |
| FMOD `.bank`, Wwise `.bnk`/`.wem`, CRIWARE `.acb`/`.awb`/`.usm` | not extracted | not supported |

## Platform that built the game

| Platform | Status |
| --- | --- |
| Windows (`StandaloneWindows64`) | Real Editor fixtures (CI) for `6000.3` & `6000.5` + CI (synthetic) for `2019.4`–`6000.0` (`RGBA32`, `DXT1`, `DXT5`, `BC7`) |
| Android (ETC2/ASTC textures, split alpha sprites) | Real Editor fixtures (CI) for `6000.5` (`ETC2_RGB`, `ETC2_RGBA8`, `ASTC_RGB_6x6`, split-alpha `ETC_RGB4` sprites) + CI (synthetic) for `2022.3` (`ETC2_RGB`, `ETC2_RGBA8`, `ASTC_RGBA_4x4`) |
| iOS (`PVRTC_RGBA4`, `ASTC_RGBA_4x4`, `RGBA32`) | CI (synthetic) for `2021.3`; real iOS Unity Editor builds not verified |
| WebGL (`DXT5`, `ETC2_RGBA8`, `RGBA32`) | CI (synthetic) for `6000.0`; real WebGL player builds not verified |
| macOS, Linux players | not verified |
| Nintendo Switch (`BuildTarget.Switch`) | CI (synthetic) (`SwitchTextureDeswizzleTests`): Tegra X1 block-linear deswizzling validated for RGBA32, BGRA32, RGBA64, RGBAHalf, RGBAFloat, BC1–BC7, ASTC 4x4–12x12, alpha, and mipmap chains; unknown/custom platform blobs fail cleanly with diagnostics. Other consoles not verified. |

## Where AssetStudio runs

Starting in `v0.21.1`, GitHub Releases also publish verified framework-dependent
.NET 10 `AssetStudio.CLI` archives for macOS x64/ARM64 and Windows/Linux ARM64
(each built, extracted, and verified against BC1 native texture decoding in CI).
The table below describes the official release.

| | Windows x64 | Linux x64 | Windows x86 | macOS x64/ARM64, Linux/Win ARM64 |
| --- | --- | --- | --- | --- |
| GUI (`AssetStudio.Avalonia`) | released | released (`.AppImage`, `.deb`, `.tar.gz`) | can be built (`publish-windows.ps1 -Platform x86`), not released, not verified | not released, not verified |
| CLI (`AssetStudio.CLI`) | released (`.zip`, self-contained) | released (`.tar.gz`, self-contained) | not verified | released (`.tar.gz`, framework-dependent .NET 10) |
| 3D model preview (OpenGL) | yes | yes | not verified | – |
| Shader and material visual preview | Direct3D 11 (`D3D11 Shader`, Built-in) + OpenGL PBR Approximation (URP, HDRP, Shader Graph, Custom) | OpenGL Core 4.1+ via DXBC-to-GLSL (`OpenGL Shader`, Built-in) + OpenGL PBR Approximation (URP, HDRP, Built-in, Shader Graph, Custom) + ShaderLab Text for utility shaders | not verified | macOS CGL OpenGL 4.1 backend implemented, not verified |
| Audio and video preview | yes (WinMM / OpenAL + FFmpeg) | yes (OpenAL / PulseAudio & PipeWire / ALSA + bundled FFmpeg libraries) | not verified | macOS CoreAudio / OpenAL backends implemented, not verified |
| Texture conversion & image export (`png`/`tga`/`jpg`/`bmp`/`webp`/EXR/TIFF) | yes (needs `x64/Texture2DDecoderNative.dll` for compressed formats) | yes (needs `x64/libTexture2DDecoderNative.so` for compressed formats) | `x86/` decoder, not verified | – |
| 3D model & animation export (`glb`/`gltf`/`fbx`/`obj`/`.anim`) | yes (GUI + CLI) | yes (GUI + CLI) | not verified | – |
| Unity Project, Prefab & `.unitypackage` export | yes (GUI; validated in Unity `6000.3.18f1`) | yes (GUI; POSIX USTAR `.unitypackage`, Editor import not verified on Linux) | not verified | – |
| Audio export (`wav`/`ogg`/native) | yes (GUI + CLI; GUI adds FFmpeg transcode) | yes (GUI + CLI; GUI adds FFmpeg transcode) | not verified | – |
| C# script project export (`.sln`/`.csproj`) & Ghidra export | yes (GUI) | yes (GUI) | not verified | – |

"Not released" means no package is published. "Not verified" means nobody has run it. Neither one means it can't work.

## How to reproduce

The test suite uses a committed Unity fixture corpus under `AssetStudio.Tests/Fixtures/Unity/` (regenerated with `tools/unity-fixtures/generate.sh` and checked against `manifest.json` SHA-256 hashes) together with Blender 5.3.0 in CI so every test runs without skips. Locally, ensure Blender is on `PATH` or set `ASSETSTUDIO_BLENDER_EXE`, then run:

```bash
dotnet test AssetStudio.Tests/AssetStudio.Tests.csproj -c Release
```
