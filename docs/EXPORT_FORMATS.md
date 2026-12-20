# Export formats: what is kept and what is lost

No export format holds everything a Unity asset had. This page lists, per format, what comes out, what is approximated and what is dropped, so you can pick the right one.

## Images

| Source | Output | Notes |
| --- | --- | --- |
| `Texture2D`, `Sprite`, `Texture2DArray` slices | `png`, `tga`, `jpeg`, `bmp`, `webp` (8 bits per channel) | Flipped to the usual top-left origin. Normal maps stored as DXT5nm/BC5 are unpacked to a regular blue tangent-space map. HDR and float formats are clamped to 0–1 in these formats. `jpeg` and lossy `webp` lose detail. |
| HDR textures (`RGBAHalf`, `RGBAFloat`, BC6H, ...) | OpenEXR or 32-bit float TIFF (from the texture preview) | Keeps values above 1. |
| Any texture, "convert" off | raw `.tex` data | Exactly the bytes Unity stored. |
| Sprites | image cut from the texture or atlas, plus a Unity `.meta` file | |

Mipmaps: only the top level is exported, except with the mipmap export of the texture preview.

## Audio

| Source | Output | Notes |
| --- | --- | --- |
| PCM clips | `.wav` | Byte-exact. |
| ADPCM clips | `.wav` | Decoded. FMOD pads the clip to whole 64-sample blocks, so a few silent samples can appear at the end. Unity does the same. |
| Vorbis clips (FSB5) | `.wav` when the GUI's audio conversion is on (decoded with FFmpeg), otherwise `.ogg` | The `.ogg` holds the original Vorbis stream without re-encoding. |
| MP3 / AAC clips | original data (`.mp3`, `.m4a`) | Not re-encoded. |
| FMOD Studio (`.bank`, `.fsb`) | `.wav` (PCM/IMA-ADPCM/FADPCM/GCADPCM), `.ogg` (Vorbis), or raw payload | Extracted via pure-C# middleware modules (GUI & CLI `middleware-export`). Encrypted banks accept user-supplied XOR key profiles (`--key-profile` / `--fmod-key`). |
| Wwise (`.bnk`, `.wem`) | `.wav` (PCM/IEEE-Float/IMA-ADPCM/Vorbis, plus Opus `0x3039`/`0x3040`/`0x3041` & XMA/XMA2 `0x0165`/`0x0166` via `--decode-audio`), `.ogg`, or raw `.opus`/`.xma` | Extracted via pure-C# middleware modules (GUI & CLI `middleware-export`). Corrupt or truncated packets fail closed. |
| CRIWARE (`.acb`, `.awb`, `.hca`, `.cpk`, `.usm`) | `.wav` (ADX v3/v4, HCA incl. encrypted Type 1/56 + subKey), `.cpk` extracted entries (CRILAYLA/XOR), `.usm` demuxed elementary tracks & `@SFA` `.wav` | Extracted via pure-C# middleware modules (GUI & CLI `middleware-export` / `middleware-demux`) with strict path-traversal and CRC-16 checks. |

## 3D models

| | glTF (`.glb` / `.gltf`) | FBX (`.fbx`) | OBJ (`.obj`) |
| --- | --- | --- | --- |
| Hierarchy and transforms | yes | yes | no, one mesh per file |
| Normals, UVs, vertex colors | yes | yes, up to 8 UV sets | normals and first UV set |
| Submeshes | one primitive per submesh | one material slot per submesh | one group per submesh |
| Skinning and bind poses | yes | yes | no |
| Blend shapes | yes (morph targets) | yes | no |
| Animations | yes | yes | no |
| Materials | PBR approximation of the Unity material. Base color, normal, metallic/smoothness, occlusion and emission maps are mapped when they can be identified. Extensions used when needed: `KHR_materials_unlit`, `KHR_materials_transmission`, `KHR_materials_ior`, `KHR_texture_transform`, `KHR_node_visibility`, `KHR_lights_punctual` | textures linked by material | none |
| Repeated meshes in a scene | reused (instancing) in scene export | – | – |

Unity shaders are not converted. A custom or URP/HDRP shader becomes the closest PBR material, and the result can look different from the game. During glTF/GLB export, AssetStudio records explicit per-material conversion diagnostics (`MaterialDiagnostics` in `GltfExportStatistics`, scene `.manifest.json`, and CLI `--report` / `--format json`) detailing which mode was applied (`StandardPbr`, `Unlit`, `PbrApproximation`, or `BasicFallback`), which PBR channels and glTF extensions were preserved, and which shader approximations, unmapped texture slots, or missing textures occurred. FBX export was checked by re-importing in Blender 5.3. glTF export is checked structurally with `Gltf2StructuralValidator` (hierarchy, units, UVs, alpha modes, skinning, morph targets, and animations) and via the Blender round-trip tests when Blender is installed (see [COMPATIBILITY](COMPATIBILITY.md#how-to-reproduce)).

## Animation and data

| Source | Output | Notes |
| --- | --- | --- |
| `AnimationClip` | Unity `.anim` (YAML) with `.meta` | Bone paths and blend shape names are rebuilt from the loaded Transforms, Avatars and Meshes. Curves whose path can't be found keep the numeric hash. |
| `AnimatorController`, `AnimatorOverrideController` | `.controller`, `.overrideController` | Reconstructs full state-machine YAML (layers, states, transitions, blend trees, parameters) with companion `.anim`/`.meta` files linked via deterministic GUIDs. |
| `MonoBehaviour`, `ScriptableObject` | `.json` with the serialized fields | Needs TypeTrees or the game's assemblies. `[SerializeReference]` objects are written with their class name. |
| `TextAsset`, `Font`, `VideoClip`, `MovieTexture` | original bytes | Not converted. |
| `Shader` | ShaderLab text (`.shader`) | Rebuilt from the compiled shader. Compiled programs stay compiled (disassembly where available). This is not the original source. |
| `ComputeShader` | Unity `.compute` (plus optional `.compute.meta` and `.disasm.txt`) | Reconstructs kernel `#pragma` directives, `[numthreads(...)]`, constant buffer/resource declarations, and optional managed DXBC/SPIR-V/WGSL disassembly across Unity `2017.4–7000.0` (incl. `6000.7` format 26, `7000.0` format 28, and WebGPU). |

## Unity project, prefab and `.unitypackage`

Rebuilds scenes and prefabs as Unity YAML 1.1 files with deterministic `.meta` GUIDs (compatible with both Unity 2019–2022 and Unity 6 `internalIDToNameTable`):

- textures become `.png` (normal maps receive `textureType: 1`, `sRGBTexture: 0`) via bounded parallel encoding;
- **all scene meshes, rigged meshes, and mesh-mode terrains become binary `.fbx`** through the shared `ModelConverter` + `ModelExporter.ExportFbx` pipeline (preserving multi-submeshes, UV0–UV7, blend shapes, and exact 1:1 `SkinnedMeshRenderer` active bone/bindpose alignment);
- **additive multi-scenes, Prefab Variants, native `TerrainData`, and Timelines:** supports multiple additive/chunk scenes (`--additive-scene` with `EditorBuildSettings.asset`), multi-level Prefab Variants with property/component overrides (disable with `--no-prefab-variants`), streaming native `TerrainData` reconstruction (`--terrain-mode native` / `--native-terrain`: heightmaps, `m_Holes`/`m_HolesLOD`, tree prototypes/instances, v5 `m_DetailDatabase`, `.terrainlayer` assets, and neighbor tile linking via `TerrainNeighborLinker.cs`), and `PlayableDirector` / `.playable` `TimelineAsset` Animation, Activation, and Audio tracks with scene bindings (disable with `--no-timelines`);
- colliders (`BoxCollider`, `SphereCollider`, `CapsuleCollider`, `MeshCollider`) and `LODGroup` components are serialized natively, with options to filter by target LOD level and emit auxiliary `Assets/Colliders/*.obj` meshes;
- materials keep their original serialized properties while aliasing URP/ShaderGraph base color and normal textures (`_BaseMap`/`_BaseColorMap` → `_MainTex`, `_BaseColor` → `_Color`, normal → `_BumpMap`) when falling back to Built-in `Standard`;
- `MonoBehaviour` YAML fields stream collections, dictionaries, and `byte[]` arrays incrementally **with no arbitrary element cutoff by default**; if optional safety guardrails (`MaxYamlSerializationDepth`, `MaxYamlCollectionElements`, `MaxYamlByteArrayLength`) are configured and hit, `ExportManifest.json` sets `status: "Partial"`, `isPartial: true`, and records every affected asset, field path, limit, and omitted count in `truncationDiagnostics` and `diagnostics`;
- script-spawned prefab subtrees discovered by `SceneScriptSpawnAnalyzer` attach cleanly to their anchor Transforms just like Scene `.glb` export;
- optional C# script export writes `Assets/Scripts/` with bit-for-bit matching deterministic `MonoScript` GUIDs;
- `.unitypackage` archives use classic POSIX `USTAR` format (zero PAX headers) with atomic writes.

Exact vs. approximate conversions:

- **Exact / preserved:** Transform hierarchy, additive multi-scene structure, Prefab Variant overrides, active/inactive flags, layers/tags (`TagManager.asset`), deterministic GUIDs, multi-submesh topology, active skinning bones & bindposes, collider dimensions, `LODGroup` transitions, native `TerrainData` heightmaps/holes/trees/details/neighbors (in native terrain mode), `PlayableDirector`/`TimelineAsset` tracks & bindings, and `MonoBehaviour` serialized values.
- **Approximate / not reconstructed 1:1:** Custom/URP/HDRP shaders fall back to Built-in `Standard` unless `--render-pipeline auto|urp|hdrp` maps official SRP shaders/GUIDs (custom HLSL/ShaderGraph math is not converted); mesh-mode `Terrain` exports as a converted `.fbx` mesh + baked splatmap texture; IL2CPP scripts export as compilable structural stubs without native method bodies.
- **Validation:** Verified via automated Unity Editor roundtrip checks (`UnityEditorRoundtripTests`, `Unity60007FixtureAndAdvancedReconstructionTests`, CLI `unity-roundtrip`) across Unity `2022.3.62f3`, `6000.0.85f2`, `6000.3.18f1`, and `6000.7.1f1`.

## C# scripts

| Source | Output | What you get |
| --- | --- | --- |
| Mono builds (`Managed/*.dll`) | C# project (`.sln`, `.csproj`, `.cs`) | Decompiled source with method bodies. Close to the original but not identical: comments, local names, and some compiler-lowered syntax differ. |
| IL2CPP builds (`global-metadata.dat` + `GameAssembly.dll`, or `DummyDll/`, `dump.cs`, `script.json`) | C# project in stub mode (`Il2CppStubs`) | Types, fields with offsets, method signatures, and native addresses (RVAs). Method bodies are native code and are **not** recovered. |
| IL2CPP builds containing `*_BackUpThisFolder_ButDontShipItWithYourGame/Managed` | Full Mono decompilation | AssetStudio automatically detects and prefers backup Managed DLLs when present. |
| Either | Ghidra symbol table and Python script | Names and addresses to label the native binary in Ghidra. No decompilation happens inside AssetStudio. |

### Decompiler fallbacks, failures, and unresolved references

- **Per-type fallback & stubs:** When the default ILSpy pass produces syntax anomalies (unbalanced braces, compiler-generated tokens, stripped `set;`-only auto-properties `CS8051`), the conservative fallback re-decompiles that type (`C# 7.3`, tuple syntax disabled). If a type still cannot be decompiled, it is emitted as a commented stub file and counted in `export-report.json` (`failedTypesCount`) so the remaining assembly still exports.
- **Stripped IL2CPP attributes:** Optional sanitization comments out `[CreateAssetMenu(...)]` properties stripped from `UnityEngine.CoreModule.dll` to avoid `CS0617` errors while preserving the original attribute as a comment.
- **Unresolved references:** Engine and third-party DLLs found next to the source are copied into `_References/` (with transitive references). Missing assemblies are listed explicitly in `export-report.json` (`missingReferences`) and in the completion summary.

## Editing & Repacking Format Preservation

When editing assets or repacking containers (GUI Workbench, Modding Hub, and CLI `edit-*` / `tx-*`), **AssetStudio never silently upgrades a container signature, container version, `SerializedFile` format version, endianness, or compression codec**. By default (`--compression preserve`), the source format and codec are preserved; incompatible compression or unsupported layout requests fail closed before writing.

| Surface | Preserved verbatim | Recalculated or normalized | Fail-closed boundaries |
| --- | --- | --- | --- |
| **`UnityFS v6–v9` & v6 `UnityWeb`/`UnityRaw`** | Signature, bundle format version, Unity version/revision strings, table placement (start or end), alignment/padding, unrelated archive flags, directory order, untouched entries, and reversible encryption profile. | Storage block table, block offsets/sizes (including 64-bit `> 4 GiB` offsets on v8/v9), directory entry offsets/sizes, and output blocks (`preserve`, `none`, `lzma`, `lz4`, `lz4hc`, or native `.NET 11` `zstd`). | `LZHAM` blocks and non-reversible encrypted containers remain `ReadOnly`. |
| **Legacy `UnityRaw` / `UnityWeb` (`v1–v4`)** | Signature (`UnityRaw` or `UnityWeb`), bundle format version (`1–4`), Unity version/revision, header padding, directory entry order, and untouched entries. | `UnityRaw` writes uncompressed (`none`) payload; `UnityWeb` writes `LZMA`-alone payload; recalculates header sizes, directory offsets, and v4 MD5 hash + CRC32. | Multi-level streaming bundles (`levelCount > 1`), incompatible compression requests (e.g. LZ4 on `UnityWeb`), and `> 4 GiB - 1` payloads fail closed. |
| **Standalone `SerializedFile` & `.splitN`** | Format version (`2, 3, 5..23, 26, 28`), little- or big-endian byte order, 16B/20B/48B header layout, leading or trailing metadata (`< 9`), 32-bit/64-bit PathIDs (`m_BigIDEnabled`), recursive (`< 12`) & blob (`10, 12..22`) TypeTrees with `CommonString` offsets, `tthm`/shared TypeTrees (`23, 26, 28`), external file IDs, and every untouched object bit-for-bit. | `m_FileSize`, affected object byte offsets/sizes, alignment padding, `.splitN` fragment boundaries (including shrink), and optional Addressables catalog CRC/size. | Checked 32-bit unsigned size/offset overflow (`> 4 GiB - 1`) on formats `< 22`; `BuildTarget.NoTarget` player-only gates remain `ReadOnly`. |
| **`TextAsset`, `Transform`, `GameObject`, `MonoBehaviour`** | Pre-2017 `TextAsset.m_PathName`, surrounding sibling fields, `[SerializeReference]` v1/v2/v3 registry framing (via `ManagedReferenceEditor`), and `PPtr` widths (8B `< 14`, 12B `>= 14`). | Replaced text bytes, edited Transform/GameObject fields, or patched TypeTree field values. | Stripped `< format 13` `MonoBehaviour` requires an external TypeTree or assembly schema; direct unmanaged TypeTree edits on `ManagedReferencesRegistry` fail closed. |
| **`Texture2D` & `AudioClip`** | Versioned headers (`< 5.2` `m_MipMap` bool, `< 5.3` inline-only `Texture2D`, pre-5.0 `AudioClip` inline & uint32 `.resS`, modern `.resS`/`.resource` sidecar linkage) and untouched shared sidecar ranges. | Encoded texture/mipmap bytes or WAV/FSB5 audio payloads, updated dimensions/format/stream info, and appended/patched `.resS`/`.resource` slices. | Big-endian `Texture2D` pixel replacement rejects multi-byte texel formats (allows byte-ordered and block-compressed formats); pre-5.3 streamed texture requests and unsupported legacy audio codecs fail closed. |
| **`Material`, `AnimationClip`, `Mesh`** | Versioned `Material` keyword layouts (`None`, `4.1–4.7` `vector<string>`, `5.0–2021.2` space-separated string, `2021.3+` valid/invalid arrays), `AnimationClip` `3.x/4.x/5.x` headers (`m_AnimationType`, `4.3–5.5` `GenericBinding.classID`), and `Mesh` `3.5–2018` channel schemas (`6`/`8`/`14` channels, `m_Streams`, `m_CurrentChannels`, 44B/48B submeshes, top-level `m_Skin` `< 2018.2`, `4.1–4.2` 2-array blend shapes, `< 5.0` `m_CompressedMesh`). | Patched material properties/keywords, replaced `.anim` YAML curves, and re-packed vertex/index/blendshape buffers on `.glb`/`.gltf` mesh reimport. | Unity `<= 3.4` array-only `Mesh` objects without `m_VertexData` remain `ReadOnly`. |

## Small validated output examples & verification steps

Use these quick checks to verify exported files independently:

1. **Images / HDR (`Texture2D`, `Sprite`):**
   - Expected files: `Texture2D/<name>.png` (8-bit RGBA) or `<name>.exr` / `<name>.tif` (float32 HDR).
   - Verify: confirm image dimensions and alpha channel in any viewer; for `.exr`, inspect pixel values `> 1.0` in Blender / `oiiotool` or check the `hdr` unit tests (`SpritesHdrMipmapsTests`).
2. **Audio (`AudioClip`):**
   - Expected files: `AudioClip/<name>.wav` (PCM/ADPCM) or `<name>.ogg` (FSB5 Vorbis without re-encoding).
   - Verify: header begins with `RIFF....WAVE` (`.wav`) or `OggS` (`.ogg`); check duration/sample rate with `ffprobe` or playback in VLC.
3. **3D Models (`glb`, `fbx`, `obj`):**
   - Expected files: `<name>.glb` (starts with `glTF` magic `0x46546C67`) or `<name>.fbx` (starts with `Kaydara FBX Binary` + `1970-01-01 10:00:00:000`).
   - Verify: open in Blender (`File → Import`) or Unity Editor; check submesh material slot count, UV0/UV2 channels, scale (1:1), and skeleton bone deformation.
4. **Unity Project / Prefab / `.unitypackage`:**
   - Expected files: `Assets/Scenes/<Scene>.unity`, `Assets/Meshes/*.fbx`, `Assets/Materials/*.mat`, `Assets/Textures/*.png`, matching `.meta` files, and `ExportManifest.json`.
   - Verify: import the `.unitypackage` into Unity (**Assets → Import Package → Custom Package...**), confirm `0` Console `ImportFBX Errors` and `0` missing scripts/meshes, and check `ExportManifest.json` (`status`, `isPartial`, `missingAssets`, `truncationDiagnostics`).
5. **CLI structured report (`--report`):**
   - Run: `AssetStudio.CLI export <path> --output out --type all --report out/report.json`
   - Verify: inspect `out/report.json` for `status` (`Completed` / `Partial` / `Failed`), `exportedCount`, `skippedCount`, `failedCount`, `missingDependencies`, and per-asset `diagnostics`.

## Reports

AssetStudio uses a shared `ExportReport` contract (`AssetStudioUtility/ExportReport.cs`) across GUI batch exports, Unity Project/Prefab exports (`ExportManifest.json`), and `AssetStudio.CLI --report <json>`:

- **Outcomes:** `Completed`, `Partial` (some assets exported while others failed, were truncated by a configured guardrail, or had missing dependencies), `Failed`, or `Cancelled`.
- **Metadata:** `exporterVersion`, `commitHash`, `buildChannel` (`release` vs. `dev`), `elapsedMs`, and export `options` for reproducibility.
- **Diagnostics:** Every skipped, partial, or failed item records `severity`, `outcome`, `code`, `assetName`, `assetType`, `sourceFile`, `pathId`, `fieldOrResource`, and `message`.
- GUI batch exports continue to write `errors.txt` (now stamped with version and commit) next to the output when errors occur; the CLI prints the `Export complete: <n> exported, <n> skipped[, <n> failed].` summary and never counts skipped or failed assets as exported.
