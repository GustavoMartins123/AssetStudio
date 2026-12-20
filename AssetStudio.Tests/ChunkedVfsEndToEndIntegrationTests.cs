#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Containers;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Auxiliary;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using AssetStudio.Profiles;
using AssetStudio.SpecializedExport;
using AssetStudio.UseCases;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class ChunkedVfsEndToEndIntegrationTests : IDisposable
{
    private readonly string _tempRoot;

    // Strictly synthetic test secrets (never real cryptographic keys or constants).
    private static readonly byte[] SyntheticVfsKey32 = Enumerable.Range(0x10, 32).Select(static i => (byte)i).ToArray();
    private static readonly byte[] SyntheticBundleAesKey16 = Enumerable.Range(0x31, 16).Select(static i => (byte)i).ToArray();
    private static readonly byte[] SyntheticBundleAesIv16 = Enumerable.Range(0x71, 16).Select(static i => (byte)i).ToArray();
    private static readonly byte[] SyntheticBundleSBox256 = CreateSyntheticBijectiveSBox(multiplier: 73, offset: 29);
    private const ulong SyntheticFeedbackXor = 0x1122334455667788UL;
    private const uint SyntheticFnvMultiplier = 0x05A7C31Du;
    private const uint SyntheticFnvXor = 0x2468ACE1u;
    private const string SyntheticPckMagicAscii = "ZPCK";
    private const string SyntheticPckMagicHex = "5A50434B";
    private const string SyntheticXxteaKey = "SynthKey_0123456";

    private static readonly byte[] SharedTextureTypeHash = Enumerable.Range(0x41, 16).Select(static i => (byte)i).ToArray();

    public ChunkedVfsEndToEndIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"AssetStudio_ChunkedVfsE2E_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        DecryptionHelper.Clear();
        ChunkedCatalogVfsRegistry.ClearCachedReaders();
    }

    public void Dispose()
    {
        DecryptionHelper.Clear();
        ChunkedCatalogVfsRegistry.ClearCachedReaders();
        UnityFsBlockStream.TrimGlobalCache(0);
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore transient antivirus/indexer cleanup locks on temp directories.
        }
    }

    [Fact]
    public async Task FullEndToEnd_ExternalProfile_ChunkedVfs_ObfuscatedBundle_CustomTypeTrees_StrippedLearning_And_Middleware_DecodesWithZeroErrorsAndZeroLeakedHandles()
    {
        string projectRoot = Path.Combine(_tempRoot, "Project");
        string dataDir = Path.Combine(projectRoot, "App_Data");
        string vfsGroupDir = Path.Combine(projectRoot, "VFS", "0A1B2C3D");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(vfsGroupDir);

        // 1. Build synthetic external JSON profile (dummy keys/S-Box/masks) and load through real profile loader.
        var bundleProfile = CreateSyntheticObfuscatedBundleProfile();
        string profileJsonPath = Path.Combine(_tempRoot, "synthetic_e2e_profile.json");
        WriteSyntheticExternalProfileJson(profileJsonPath, bundleProfile);

        int loadedProfiles = DecryptionHelper.LoadProfilesFromFile(profileJsonPath);
        Assert.Equal(2, loadedProfiles); // 1 chunkedCatalogVfs + 1 obfuscatedBundleContainer
        Assert.Contains(ChunkedCatalogVfsRegistry.GetRegisteredProfiles(), p => p.ProfileId == "e2e-synthetic-vfs");
        Assert.Contains(ObfuscatedBundleRegistry.GetRegisteredProfiles(), p => p.Id == bundleProfile.Id);

        var mwUseCases = new ExternalMiddlewareUseCases();
        int mwProfilesLoaded = mwUseCases.LoadKeyProfilesFromLoadedDecryptionProfiles();
        Assert.Equal(2, mwProfilesLoaded); // 1 seededFnvXor + 1 xxteaText
        var wwiseModule = Assert.IsType<WwiseAudioModule>(mwUseCases.Registry.GetModule(WwiseAudioModule.DefaultModuleId));
        Assert.NotNull(wwiseModule.KeyProfiles);
        Assert.Single(wwiseModule.KeyProfiles!.SeededFnvXorProfiles);
        Assert.Single(mwUseCases.KeyProfiles.XxteaTextProfiles);

        // 2. Build synthetic Unity 2021.3 SerializedFile with all 8 custom-layout objects:
        //    AssetBundle, Texture2D, render Mesh (10-10-10-2 octahedral normals), baked collision-only Mesh,
        //    Shader (signed -1 m_SamplerIndex + subShaderBlobs external streaming suffix),
        //    AnimationClip (quantized dense clip), AnimatorController (vector<string> m_TOSData),
        //    and SkinnedMeshRenderer.
        byte[] customBundleSfBytes = BuildSyntheticCustomUnitySerializedFile(
            out Vector3[] expectedNormals,
            out uint expectedStateHash);

        // Pack into 48-byte obfuscated .ab bundle using Scatter-OFB + Interleaved-LZ4 (codec 5).
        byte[] obfuscatedAbBytes = BuildSyntheticObfuscatedBundle(
            bundleProfile,
            entryPath: "CAB-e2esynthetic0000000000000001",
            entryPayload: customBundleSfBytes);

        // 3. Build stripped (m_EnableTypeTree = 0) top-level resources.assets sharing exact Texture2D OldTypeHash.
        byte[] strippedTexPayload = BuildCustomTexture2DPayload(
            name: "Stripped_TopLevel_Tex",
            width: 4,
            height: 4,
            textureGroup: 9,
            rgbaPixels: CreateSolidRgbaPixels(4, 4, r: 0x33, g: 0x99, b: 0xCC, a: 0xFF));
        byte[] strippedResourcesBytes = BuildSerializedFileV22(
            unityVersion: "2021.3.34f5",
            enableTypeTree: false,
            types: new[] { ((int)ClassIDType.Texture2D, SharedTextureTypeHash, (TypeTree?)null) },
            objects: new[] { (5001L, 0, strippedTexPayload) });

        string resourcesPath = Path.Combine(dataDir, "resources.assets");
        File.WriteAllBytes(resourcesPath, strippedResourcesBytes);

        // 4. Build synthetic middleware & auxiliary payloads:
        //    - Obfuscated Wwise AKPK .pck (seeded-FNV-XOR)
        //    - Keyless Self-Describing SchemaBuffer .bytes
        //    - Base64-XXTEA encrypted .lua
        byte[] embeddedWem = BuildSyntheticPcm16Wem(sampleRate: 24000, channels: 1, frames: 480);
        byte[] bankBytes = BuildSyntheticWwiseBank(bankId: 7001u, bankName: "SynthInitBank", embeddedMediaId: 8001u, embeddedWem: embeddedWem);
        byte[] streamedWem = BuildSyntheticPcm16Wem(sampleRate: 16000, channels: 2, frames: 320);
        byte[] plainPck = BuildSyntheticAkpkPackage(
            languages: new[] { (0u, "SFX"), (1u, "English") },
            banks: new[] { (7001u, 0u, bankBytes) },
            sounds: new[] { (9001u, 1u, streamedWem) });
        byte[] obfuscatedPck = ObfuscateSyntheticAkpkPackage(plainPck, SyntheticPckMagicAscii, SyntheticFnvMultiplier, SyntheticFnvXor);

        byte[] schemaBufferBytes = BuildSyntheticSchemaBufferBytes();

        const string expectedLuaText = "local cfg = { version = 1, tag = \"synthetic_e2e\" }\nreturn cfg";
        byte[] xxteaKeyBytes = Encoding.UTF8.GetBytes(SyntheticXxteaKey);
        byte[] encryptedLuaBytes = Encoding.ASCII.GetBytes(Base64XxteaTextDecoder.EncryptToBase64(expectedLuaText, xxteaKeyBytes));

        // 5. Pack all 4 files into a v5 ChaCha20 .blc + .chk chunked VFS.
        byte[] chunkData = Concat(obfuscatedAbBytes, obfuscatedPck, schemaBufferBytes, encryptedLuaBytes);
        byte[] chunkMd5 = MD5.HashData(chunkData);
        string chunkPath = Path.Combine(vfsGroupDir, Convert.ToHexString(chunkMd5) + ".chk");
        File.WriteAllBytes(chunkPath, chunkData);

        long offAb = 0;
        long offPck = offAb + obfuscatedAbBytes.Length;
        long offSchema = offPck + obfuscatedPck.Length;
        long offLua = offSchema + schemaBufferBytes.Length;

        var vfsEntries = new[]
        {
            new SyntheticVfsEntry("Data/Bundles/e2e_bundle.ab", offAb, obfuscatedAbBytes.Length, UseEncrypt: false, IvSeed: 0),
            new SyntheticVfsEntry("Data/Audio/init_synth.pck", offPck, obfuscatedPck.Length, UseEncrypt: false, IvSeed: 0),
            new SyntheticVfsEntry("Data/TableCfg/ConfigTable.bytes", offSchema, schemaBufferBytes.Length, UseEncrypt: false, IvSeed: 0),
            new SyntheticVfsEntry("Data/LuaScripts/Bootstrap.lua", offLua, encryptedLuaBytes.Length, UseEncrypt: false, IvSeed: 0)
        };

        byte[] blcBytes = BuildEncryptedV5CatalogBytes(
            groupName: "E2EGroup",
            dirHash: 0x0A1B2C3DL,
            chunkMd5: chunkMd5,
            chunkLength: chunkData.Length,
            entries: vfsEntries,
            key32: SyntheticVfsKey32);
        File.WriteAllBytes(Path.Combine(vfsGroupDir, "0A1B2C3D.blc"), blcBytes);

        // 6. Verify ProjectScanner discovers all virtual VFS entries and suppresses raw .blc/.chk blobs.
        var scanResult = ProjectScanner.ScanFolder(projectRoot);
        Assert.Equal(0, scanResult.ErrorCount);
        Assert.DoesNotContain(scanResult.Files, f => !ArchiveContainerReader.TrySplitVirtualPath(f.Path, out _, out _) && f.Path.EndsWith(".chk", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(scanResult.Files, f => !ArchiveContainerReader.TrySplitVirtualPath(f.Path, out _, out _) && f.Path.EndsWith(".blc", StringComparison.OrdinalIgnoreCase));

        var abScanEntry = Assert.Single(scanResult.Files, f => f.Path.EndsWith("!Data/Bundles/e2e_bundle.ab", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ProjectFileKind.UnityBundle, abScanEntry.Kind);
        var pckScanEntry = Assert.Single(scanResult.Files, f => f.Path.EndsWith("!Data/Audio/init_synth.pck", StringComparison.OrdinalIgnoreCase));
        var bytesScanEntry = Assert.Single(scanResult.Files, f => f.Path.EndsWith("!Data/TableCfg/ConfigTable.bytes", StringComparison.OrdinalIgnoreCase));
        var luaScanEntry = Assert.Single(scanResult.Files, f => f.Path.EndsWith("!Data/LuaScripts/Bootstrap.lua", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scanResult.Files, f => string.Equals(Path.GetFullPath(f.Path), Path.GetFullPath(resourcesPath), StringComparison.OrdinalIgnoreCase));

        // Verify SQLite FolderManifest computes cleanly with virtual VFS paths.
        var manifest = SQLiteProjectIndexCache.ComputeFolderManifest(scanResult, caseSensitive: false);
        Assert.Equal(2, manifest.Entries.Count); // resources.assets + virtual e2e_bundle.ab
        Assert.Contains(manifest.Entries, e => e.FullPath.EndsWith("!Data/Bundles/e2e_bundle.ab", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(manifest.Entries, e => e.RelativePath.EndsWith("resources.assets", StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrWhiteSpace(manifest.Signature));

        // 7. Load stripped resources.assets FIRST, then the virtual .ab bundle via AssetsManager.
        bool savedLazyMesh = Mesh.LazyLoadMeshData;
        var am = new AssetsManager
        {
            AutoLoadCatalogDependencies = false,
            AutoLoadExternalDependencies = false,
            LazyLoading = false
        };
        try
        {
            Mesh.LazyLoadMeshData = true;
            am.LoadFiles(resourcesPath, abScanEntry.Path);

            Assert.DoesNotContain(am.Diagnostics, static d => d.Severity == AssetDiagnosticSeverity.Error);
            Assert.Equal(2, am.assetsFileList.Count);
            Assert.True(am.TypeTreeStore.LearnedTypeTreeCount >= 7);

            // Verify stripped resources.assets Texture2D decoded cleanly via learned TypeTree!
            var strippedSf = Assert.Single(am.assetsFileList, sf => sf.fileName.Equals("resources.assets", StringComparison.OrdinalIgnoreCase));
            var strippedTex = Assert.Single(strippedSf.Objects.OfType<Texture2D>());
            Assert.Equal("Stripped_TopLevel_Tex", strippedTex.m_Name);
            Assert.Equal(4, strippedTex.m_Width);
            Assert.Equal(4, strippedTex.m_Height);
            Assert.Equal(TextureFormat.RGBA32, strippedTex.m_TextureFormat);
            Assert.Equal(64, strippedTex.image_data.Size);
            byte[] strippedRaw = strippedTex.image_data.GetData();
            Assert.Equal(0x33, strippedRaw[0]);
            Assert.Equal(0x99, strippedRaw[1]);
            Assert.Equal(0xCC, strippedRaw[2]);
            Assert.Equal(0xFF, strippedRaw[3]);

            // Verify every single custom Unity 2021.3 object inside the obfuscated VFS .ab bundle!
            var bundleSf = Assert.Single(am.assetsFileList, sf => sf.fileName.StartsWith("CAB-e2esynthetic", StringComparison.OrdinalIgnoreCase));

            var ab = Assert.Single(bundleSf.Objects.OfType<AssetBundle>());
            Assert.Equal("e2e_custom_bundle", ab.m_Name);
            Assert.Equal(0x2468, ab.m_PathFlags);
            Assert.Single(ab.m_Container);
            Assert.Equal("assets/e2e/hero.prefab", ab.m_Container[0].Key);

            var bundleTex = Assert.Single(bundleSf.Objects.OfType<Texture2D>());
            Assert.Equal("Bundle_CustomTex", bundleTex.m_Name);
            Assert.Equal(2, bundleTex.m_Width);
            Assert.Equal(2, bundleTex.m_Height);

            var meshes = bundleSf.Objects.OfType<Mesh>().ToList();
            Assert.Equal(2, meshes.Count);

            var renderMesh = Assert.Single(meshes, m => m.m_Name == "RenderMesh_Octa");
            renderMesh.EnsureProcessed();
            Assert.Equal(expectedNormals.Length, renderMesh.m_VertexCount);
            Assert.NotNull(renderMesh.m_Normals);
            Assert.Equal(expectedNormals.Length * 3, renderMesh.m_Normals!.Length);
            Assert.Equal(new uint[] { 7u, 8u }, renderMesh.m_VariableBoneCountWeights);
            for (int v = 0; v < expectedNormals.Length; v++)
            {
                float nx = renderMesh.m_Normals[v * 3];
                float ny = renderMesh.m_Normals[v * 3 + 1];
                float nz = renderMesh.m_Normals[v * 3 + 2];
                Assert.True(float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz));
                float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                Assert.InRange(len, 0.99f, 1.01f);
                float dot = Math.Clamp(nx * expectedNormals[v].X + ny * expectedNormals[v].Y + nz * expectedNormals[v].Z, -1f, 1f);
                Assert.True(MathF.Acos(dot) * (180f / MathF.PI) < 0.35f);
            }

            // Baked collision-only mesh (m_CollisionMeshOnly=true, m_CollisionMeshBaked=true, omits m_CompressedMesh,
            // empty vertex/index buffers with non-zero SubMesh.indexCount) must decode and EnsureProcessed cleanly!
            var collisionMesh = Assert.Single(meshes, m => m.m_Name == "BakedCollision_COL");
            collisionMesh.EnsureProcessed();
            Assert.Equal(0, collisionMesh.m_VertexCount);
            Assert.Empty(collisionMesh.m_Indices);

            // Shader with signed -1 TextureParameter.m_SamplerIndex and subShaderBlobs external streaming suffix!
            var shader = Assert.Single(bundleSf.Objects.OfType<Shader>());
            Assert.Equal("Custom/E2EShader", shader.m_ParsedForm?.m_Name);
            Assert.NotNull(shader.m_ParsedForm?.m_SubShaders);
            Assert.Single(shader.m_ParsedForm!.m_SubShaders);
            Assert.True(shader.m_ShaderIsBaked);

            // Quantized dense AnimationClip
            var animClip = Assert.Single(bundleSf.Objects.OfType<AnimationClip>());
            Assert.Equal("E2E_QuantizedClip", animClip.m_Name);
            Assert.NotNull(animClip.m_MuscleClip?.m_Clip?.m_DenseClip);
            Assert.NotEmpty(animClip.m_MuscleClip!.m_Clip.m_DenseClip.m_SampleArray);
            Assert.All(animClip.m_MuscleClip.m_Clip.m_DenseClip.m_SampleArray, s => Assert.True(float.IsFinite(s)));

            // AnimatorController with vector<string> m_TOSData reconstructed to CRC32 m_TOS pairs!
            var ac = Assert.Single(bundleSf.Objects.OfType<AnimatorController>());
            Assert.Equal("E2E_Controller", ac.m_Name);
            Assert.NotEmpty(ac.m_TOS);
            Assert.Contains(ac.m_TOS, kv => kv.Key == expectedStateHash && kv.Value == "IdleState");

            // SkinnedMeshRenderer with extra fields
            var smr = Assert.Single(bundleSf.Objects.OfType<SkinnedMeshRenderer>());
            Assert.False(smr.IsTruncated);
            Assert.Equal(103L, smr.m_Mesh.m_PathID);
            Assert.Single(smr.m_Bones);
            Assert.Equal(701L, smr.m_Bones[0].m_PathID);

            // Verify LoadFolder works seamlessly on the same project root!
            am.Clear();
            Assert.Equal(0, am.TypeTreeStore.LearnedTypeTreeCount);

            await am.LoadFolderAsync(projectRoot);
            Assert.DoesNotContain(am.Diagnostics, static d => d.Severity == AssetDiagnosticSeverity.Error);
            Assert.Equal(2, am.assetsFileList.Count);
            Assert.Contains(am.assetsFileList, sf => sf.Objects.OfType<Texture2D>().Any(t => t.m_Name == "Stripped_TopLevel_Tex"));
            Assert.Contains(am.assetsFileList, sf => sf.Objects.OfType<AssetBundle>().Any(a => a.m_Name == "e2e_custom_bundle"));

            // Verify Lazy streaming worker indexing handles virtual VFS paths!
            am.Clear();
            am.LazyLoading = true;
            await am.IndexSingleFileInWorkerAsync(abScanEntry.Path);
            var indexedHandles = am.ProjectIndex.GetHandles().ToList();
            Assert.Equal(8, indexedHandles.Count);
            Assert.Contains(indexedHandles, h => h.Type == ClassIDType.Shader);
            Assert.Contains(indexedHandles, h => h.Type == ClassIDType.AnimatorController);
        }
        finally
        {
            Mesh.LazyLoadMeshData = savedLazyMesh;
            am.Clear();
        }

        // 8. Verify middleware & auxiliary formats directly from VFS streams:
        //    a) Obfuscated Wwise .pck -> WwiseAudioModule lists banks/sounds and decodes WAV
        Assert.True(ChunkedCatalogVfsRegistry.TryOpenVirtualEntry(pckScanEntry.Path, out var pckStream, out var pckErr), pckErr);
        using (pckStream!)
        {
            var readRes = wwiseModule.ReadContainer(pckStream, pckScanEntry.Path);
            Assert.True(readRes.Success, readRes.ErrorMessage);
            Assert.NotNull(readRes.Resource);
            Assert.Equal(2, readRes.Resource!.Streams.Count); // 1 embedded bank WEM + 1 streamed WEM
            foreach (var st in readRes.Resource.Streams)
            {
                var dec = wwiseModule.DecodeStream(pckStream, pckScanEntry.Path, st);
                Assert.True(dec.Success, dec.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(dec.WavBytes!, out var wavInfo));
                Assert.True(wavInfo.SampleRate > 0);
            }
        }

        //    b) Keyless Self-Describing SchemaBuffer .bytes -> valid UTF-8 JSON
        Assert.True(ChunkedCatalogVfsRegistry.TryOpenVirtualEntry(bytesScanEntry.Path, out var bytesStream, out var bytesErr), bytesErr);
        using (bytesStream!)
        {
            byte[] rawSchema = ReadAllBytes(bytesStream);
            Assert.True(SelfDescribingSchemaBufferDecoder.TryDecodeToJsonString(rawSchema, out string? json, out var summary, out string? schemaErr), schemaErr);
            Assert.NotNull(json);
            Assert.NotNull(summary);
            using var doc = JsonDocument.Parse(json!);
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
            Assert.Equal(11, doc.RootElement.GetProperty("first").GetProperty("value").GetInt32());
            Assert.Equal(22, doc.RootElement.GetProperty("second").GetProperty("value").GetInt32());
        }

        //    c) Base64-XXTEA .lua -> readable Lua text using loaded profile key
        Assert.True(ChunkedCatalogVfsRegistry.TryOpenVirtualEntry(luaScanEntry.Path, out var luaStream, out var luaErr), luaErr);
        using (luaStream!)
        {
            byte[] rawLua = ReadAllBytes(luaStream);
            var xxteaProfile = Assert.Single(mwUseCases.KeyProfiles.XxteaTextProfiles);
            Assert.True(xxteaProfile.TryResolveKeyBytes(out byte[] resolvedKey, out string? keyErr), keyErr);
            Assert.True(Base64XxteaTextDecoder.TryDecode(rawLua, resolvedKey, out string? decodedLua, out string? luaDecErr), luaDecErr);
            Assert.Equal(expectedLuaText, decodedLua);
        }

        // 9. Verify zero leaked OS handles after clearing registries & deleting projectRoot!
        ChunkedCatalogVfsRegistry.ClearCachedReaders();
        DecryptionHelper.Clear();
        Assert.DoesNotContain(ChunkedCatalogVfsRegistry.GetRegisteredProfiles(), p => p.ProfileId == "e2e-synthetic-vfs");
        Assert.DoesNotContain(ObfuscatedBundleRegistry.GetRegisteredProfiles(), p => p.Id == bundleProfile.Id);

        // Deleting projectRoot verifies no lingering ChunkedCatalogVfs SharedFileHandle locks remain on .chk/.blc files.
        Directory.Delete(projectRoot, recursive: true);
        Assert.False(Directory.Exists(projectRoot));
    }

    [Fact]
    public void ExternalVariantProfileRegistry_RegisterAndUnregister_SyncsChunkedVfsAndObfuscatedBundleRegistries()
    {
        const string variantId = "e2e-variant-profile-test";
        const string vfsId = "e2e-variant-vfs";
        const string bundleId = "e2e-variant-bundle";

        var vfsProfile = new ChunkedCatalogVfsProfile
        {
            ProfileId = vfsId,
            Enabled = true,
            CipherKind = ChunkedVfsCipherKind.ChaCha20,
            KeyHex = Convert.ToHexString(SyntheticVfsKey32),
            CatalogNonceLength = 12,
            EntryNoncePrefix = 3,
            InitialCounter = 1u
        };

        var bundleProfile = CreateSyntheticObfuscatedBundleProfile(bundleId);

        var variant = new ExternalVariantProfile
        {
            Id = variantId,
            Name = "Synthetic Variant Profile",
            ChunkedCatalogVfs = vfsProfile,
            ObfuscatedBundleContainer = bundleProfile
        };

        var registry = new ExternalVariantProfileRegistry();
        try
        {
            var validation = variant.Validate();
            Assert.True(validation.IsValid, string.Join("; ", validation.Diagnostics.Select(i => i.Message)));

            var regResult = registry.Register(variant);
            Assert.True(regResult.IsValid, string.Join("; ", regResult.Diagnostics.Select(i => i.Message)));
            Assert.Contains(ChunkedCatalogVfsRegistry.GetRegisteredProfiles(), p => p.ProfileId == vfsId);
            Assert.Contains(ObfuscatedBundleRegistry.GetRegisteredProfiles(), p => p.Id == bundleId);

            Assert.True(registry.Unregister(variantId));
            Assert.DoesNotContain(ChunkedCatalogVfsRegistry.GetRegisteredProfiles(), p => p.ProfileId == vfsId);
            Assert.DoesNotContain(ObfuscatedBundleRegistry.GetRegisteredProfiles(), p => p.Id == bundleId);
        }
        finally
        {
            registry.Unregister(variantId);
            ChunkedCatalogVfsRegistry.UnregisterProfile(vfsId);
            ObfuscatedBundleRegistry.UnregisterProfile(bundleId);
        }
    }

    [Fact]
    public void MissingChunkedCatalogVfsProfile_SurfacesBarrierAndGenericCatalogDecryptionHint()
    {
        string lockedRoot = Path.Combine(_tempRoot, "LockedVfs");
        string groupDir = Path.Combine(lockedRoot, "VFS", "DEAD0001");
        Directory.CreateDirectory(groupDir);

        byte[] dummyChunk = Encoding.UTF8.GetBytes("synthetic-chunk-payload");
        byte[] dummyMd5 = MD5.HashData(dummyChunk);
        File.WriteAllBytes(Path.Combine(groupDir, Convert.ToHexString(dummyMd5) + ".chk"), dummyChunk);

        byte[] encryptedBlc = BuildEncryptedV5CatalogBytes(
            groupName: "LockedGroup",
            dirHash: 0xDEAD0001L,
            chunkMd5: dummyMd5,
            chunkLength: dummyChunk.Length,
            entries: new[] { new SyntheticVfsEntry("Data/Bundles/locked.ab", 0, dummyChunk.Length, false, 0) },
            key32: SyntheticVfsKey32);
        string blcPath = Path.Combine(groupDir, "DEAD0001.blc");
        File.WriteAllBytes(blcPath, encryptedBlc);

        // No profile registered -> scanner must flag encrypted chunked catalog barrier cleanly.
        DecryptionHelper.Clear();
        ChunkedCatalogVfsRegistry.ClearProfiles();

        var scan = ProjectScanner.ScanFolder(lockedRoot);
        Assert.True(scan.EncryptedFileCount >= 1);
        var blcScanned = Assert.Single(scan.Files, f => f.Path.EndsWith(".blc", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ProjectFileKind.Encrypted, blcScanned.Kind);
        Assert.NotNull(blcScanned.EncryptionBarrier);
        Assert.Equal(ChunkedCatalogVfsRegistry.MissingProfileBarrierProviderId, blcScanned.EncryptionBarrier!.Value.ProviderId);

        // CatalogDecryptionHints must recognize the barrier both directly and via FindForFiles.
        var barrier = new StreamEncryptionBarrier(
            ChunkedCatalogVfsRegistry.MissingProfileBarrierProviderId,
            blcPath,
            "Encrypted chunked catalog VFS requires an external profile.",
            0.96,
            Convert.ToHexString(encryptedBlc.AsSpan(0, 16)));
        var directHint = CatalogDecryptionHints.TryCreateHintForBarrier(barrier);
        Assert.NotNull(directHint);
        Assert.Equal(ChunkedCatalogVfsRegistry.MissingProfileBarrierProviderId, directHint!.Provider);
        Assert.Contains("chunkedCatalogVfs", directHint.Reason, StringComparison.OrdinalIgnoreCase);

        var fileHints = CatalogDecryptionHints.FindForFiles(lockedRoot, new[] { blcPath });
        Assert.Contains(fileHints, h => string.Equals(h.Provider, ChunkedCatalogVfsRegistry.MissingProfileBarrierProviderId, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AutoLoadFromUserDataDirectories_PopulatesDecryptionVariantAndExternalMiddlewareViewModel()
    {
        string isolatedDataDir = Path.Combine(_tempRoot, "UserDataDir");
        string decDir = Path.Combine(isolatedDataDir, "DecryptionProfiles");
        string varDir = Path.Combine(isolatedDataDir, "VariantProfiles");
        Directory.CreateDirectory(decDir);
        Directory.CreateDirectory(varDir);

        var bundleProfile = CreateSyntheticObfuscatedBundleProfile("autoload-synth-bundle");
        WriteSyntheticExternalProfileJson(Path.Combine(decDir, "synth_collection.json"), bundleProfile);

        var variantDoc = new
        {
            schemaVersion = 1,
            id = "autoload-synth-variant",
            name = "Synthetic Variant Profile",
            version = "1.0.0",
            enabled = true,
            chunkedCatalogVfs = new
            {
                profileId = "autoload-synth-vfs-variant",
                displayName = "Synthetic Variant VFS",
                enabled = true,
                catalogExtension = ".blc",
                chunkExtension = ".chk",
                cipherKind = "ChaCha20",
                keyHex = Convert.ToHexString(SyntheticVfsKey32),
                catalogNonceLength = 12,
                entryNoncePrefix = 3,
                initialCounter = 1u,
                verifyTrailingCrc32 = true
            },
            obfuscatedBundleContainer = CreateSyntheticObfuscatedBundleProfile("autoload-synth-bundle-variant")
        };
        File.WriteAllText(
            Path.Combine(varDir, "synth_variant.json"),
            JsonSerializer.Serialize(variantDoc, new JsonSerializerOptions { WriteIndented = true }),
            Encoding.UTF8);

        string? priorDataDir = Environment.GetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable);
        try
        {
            Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, isolatedDataDir);
            DecryptionHelper.Clear();

            var (profilesLoaded, _) = DecryptionHelper.LoadLocalProfilesAndPlugins();
            Assert.True(profilesLoaded >= 4);
            Assert.Contains(ChunkedCatalogVfsRegistry.GetRegisteredProfiles(), p => p.ProfileId == "e2e-synthetic-vfs");
            Assert.Contains(ChunkedCatalogVfsRegistry.GetRegisteredProfiles(), p => p.ProfileId == "autoload-synth-vfs-variant");
            Assert.Contains(ObfuscatedBundleRegistry.GetRegisteredProfiles(), p => p.Id == "autoload-synth-bundle");
            Assert.Contains(ObfuscatedBundleRegistry.GetRegisteredProfiles(), p => p.Id == "autoload-synth-bundle-variant");

            var variantRegistry = new ExternalVariantProfileRegistry();
            var variantResults = variantRegistry.LoadFromDirectory(ExternalVariantProfileRegistry.GetDefaultProfilesDirectory());
            var singleVariant = Assert.Single(variantResults);
            Assert.True(singleVariant.IsValid);
            Assert.Equal("autoload-synth-variant", singleVariant.ProfileId);

            var mwUseCases = new ExternalMiddlewareUseCases();
            int ucCount = mwUseCases.LoadKeyProfilesFromLoadedDecryptionProfiles();
            Assert.Equal(2, ucCount);

            using var vm = new ExternalMiddlewareViewModel();
            int vmCount = vm.LoadKeyProfilesFromLoadedDecryptionProfiles();
            Assert.Equal(2, vmCount);
            Assert.True(vm.HasActiveKeyProfiles);
            var wwiseMod = Assert.IsType<WwiseAudioModule>(vm.Registry.GetModule(WwiseAudioModule.DefaultModuleId));
            Assert.NotNull(wwiseMod.KeyProfiles);
            Assert.Single(wwiseMod.KeyProfiles!.SeededFnvXorProfiles);
            Assert.Single(vm.KeyProfiles.XxteaTextProfiles);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, priorDataDir);
        }
    }

    [Fact]
    public async Task WarmCacheLazyLoad_VirtualVfsPaths_AndStrippedMaterialTypeTreeAutoLearning_SucceedWithZeroErrors()
    {
        string projectRoot = Path.Combine(_tempRoot, "WarmLazyProject");
        string dataDir = Path.Combine(projectRoot, "App_Data");
        string vfsGroupDir = Path.Combine(projectRoot, "VFS", "0A1B2C3D");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(vfsGroupDir);

        var bundleProfile = CreateSyntheticObfuscatedBundleProfile("warm-lazy-bundle");
        string profileJsonPath = Path.Combine(_tempRoot, "warm_lazy_profile.json");
        WriteSyntheticExternalProfileJson(profileJsonPath, bundleProfile);
        DecryptionHelper.LoadProfilesFromFile(profileJsonPath);

        byte[] customMatHash = MakeHash(0x91);
        TypeTree customMatTree = BuildCustomMaterialTypeTree();
        byte[] bundleMatPayload = BuildCustomMaterialPayload("BundleCustomMat", customFlag: 0x12345678, shaderFileId: 0, shaderPathId: 42);
        byte[] strippedMatPayload = BuildCustomMaterialPayload("StrippedResourcesMat", customFlag: 0x0BADF00D, shaderFileId: 0, shaderPathId: 99);

        byte[] bundleSfBytes = BuildSerializedFileV22(
            unityVersion: "2021.3.34f5",
            enableTypeTree: true,
            types: new[] { ((int)ClassIDType.Material, customMatHash, (TypeTree?)customMatTree) },
            objects: new[] { (101L, 0, bundleMatPayload) });

        byte[] obfuscatedAbBytes = BuildSyntheticObfuscatedBundle(
            bundleProfile,
            entryPath: "CAB-warmlazy00000000000000000001",
            entryPayload: bundleSfBytes);

        byte[] strippedResourcesBytes = BuildSerializedFileV22(
            unityVersion: "2021.3.34f5",
            enableTypeTree: false,
            types: new[] { ((int)ClassIDType.Material, customMatHash, (TypeTree?)null) },
            objects: new[] { (1L, 0, strippedMatPayload) });

        string resourcesPath = Path.Combine(dataDir, "resources.assets");
        File.WriteAllBytes(resourcesPath, strippedResourcesBytes);

        byte[] chunkMd5 = MD5.HashData(obfuscatedAbBytes);
        string chunkPath = Path.Combine(vfsGroupDir, Convert.ToHexString(chunkMd5) + ".chk");
        File.WriteAllBytes(chunkPath, obfuscatedAbBytes);

        var vfsEntries = new[]
        {
            new SyntheticVfsEntry("Data/Bundles/warm_mat.ab", 0, obfuscatedAbBytes.Length, UseEncrypt: false, IvSeed: 0)
        };
        byte[] blcBytes = BuildEncryptedV5CatalogBytes(
            groupName: "WarmGroup",
            dirHash: 0x0A1B2C3DL,
            chunkMd5: chunkMd5,
            chunkLength: obfuscatedAbBytes.Length,
            entries: vfsEntries,
            key32: SyntheticVfsKey32);
        File.WriteAllBytes(Path.Combine(vfsGroupDir, "0A1B2C3D.blc"), blcBytes);

        var scan = ProjectScanner.ScanFolder(projectRoot);
        var virtualAb = Assert.Single(scan.Files, f => f.Path.EndsWith("!Data/Bundles/warm_mat.ab", StringComparison.OrdinalIgnoreCase)).Path;

        var am = new AssetsManager
        {
            ProjectRoot = projectRoot,
            LazyLoading = true,
            AutoLoadCatalogDependencies = false,
            AutoLoadExternalDependencies = false
        };
        try
        {
            var lazyService = new LazyAssetResolutionService();
            lazyService.RememberSourcePath(resourcesPath);
            lazyService.RememberSourcePath(virtualAb);
            await am.IndexSingleFileInWorkerAsync(resourcesPath);
            await am.IndexSingleFileInWorkerAsync(virtualAb);
            am.ClearLoadedFilesKeepIndex();

            Assert.True(LazyAssetResolutionService.SourcePathExists(virtualAb));
            Assert.Equal(ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(virtualAb), LazyAssetResolutionService.TryResolveExistingPath(virtualAb));

            var sources = SemanticGraphService.GetLazyConnectionSourcePaths(
                am.ProjectIndex,
                lazyService.RememberHandleSourcePath,
                h => lazyService.ResolveHandleSourcePath(h, projectRoot));
            Assert.Equal(2, sources.Count);
            Assert.Equal(ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(virtualAb), sources[0], ignoreCase: true);
            Assert.Equal(Path.GetFullPath(resourcesPath), sources[1], ignoreCase: true);

            // Simulate warm SQLite cache open with zero learned TypeTrees in RAM.
            am.TypeTreeStore.ClearLearnedTypeTrees();
            Assert.Equal(0, am.TypeTreeStore.LearnedTypeTreeCount);

            var strippedOnlyResult = await SemanticGraphService.BuildLazySemanticRelationsForSourcesAsync(
                am,
                new[] { Path.GetFullPath(resourcesPath) },
                static (_, _) => { });
            Assert.Equal(0, strippedOnlyResult.Diagnostics.FailedObjects);
            Assert.True(strippedOnlyResult.Diagnostics.ResolvedObjects >= 1);
            Assert.True(am.TypeTreeStore.LearnedTypeTreeCount >= 1);

            // Clear TypeTreeStore again and test direct warm-cache lazy preview on both stripped resources.assets and virtual VFS .ab.
            am.TypeTreeStore.ClearLearnedTypeTrees();
            am.ClearLoadedFilesKeepIndex();

            var strippedHandle = Assert.Single(am.ProjectIndex.GetHandles(), h => h.SerializedFileName.Equals("resources.assets", StringComparison.OrdinalIgnoreCase) && h.PathID == 1L);
            var strippedItem = new AssetItem(strippedHandle);
            LazyAssetResolutionService.EnsureLazyAssetReadyForPreview(
                am,
                strippedItem,
                lazyService.LazySourcePathBySerializedFile,
                lazyService.LazySourceFileSearchCache,
                lazyService.ResolvedSourcePathCache);
            var resolvedStrippedMat = Assert.IsType<Material>(am.ResolveHandle(strippedHandle));
            Assert.Equal("StrippedResourcesMat", resolvedStrippedMat.m_Name);
            Assert.Equal(99L, resolvedStrippedMat.m_Shader.m_PathID);

            var vfsHandle = Assert.Single(am.ProjectIndex.GetHandles(), h => h.PathID == 101L);
            var vfsItem = new AssetItem(vfsHandle);
            LazyAssetResolutionService.EnsureLazyAssetReadyForPreview(
                am,
                vfsItem,
                lazyService.LazySourcePathBySerializedFile,
                lazyService.LazySourceFileSearchCache,
                lazyService.ResolvedSourcePathCache);
            var resolvedVfsMat = Assert.IsType<Material>(am.ResolveHandle(vfsHandle));
            Assert.Equal("BundleCustomMat", resolvedVfsMat.m_Name);
            Assert.Equal(42L, resolvedVfsMat.m_Shader.m_PathID);
        }
        finally
        {
            am.Clear();
        }
    }

    private static TypeTree BuildCustomMaterialTypeTree()
    {
        var tb = new TypeTreeBuilder();
        tb.Add(0, "Material", "Base", -1);
        tb.AddString(1, "m_Name");
        tb.Add(1, "int", "m_CustomForkMaterialFlags", 4);
        tb.AddPPtr(1, "PPtr<Shader>", "m_Shader");
        tb.AddVector(1, "m_ValidKeywords", l => tb.AddString(l, "data"));
        tb.AddVector(1, "m_InvalidKeywords", l => tb.AddString(l, "data"));
        tb.Add(1, "unsigned int", "m_LightmapFlags", 4);
        tb.Add(1, "bool", "m_EnableInstancingVariants", 1);
        tb.Add(1, "bool", "m_DoubleSidedGI", 1, align: true);
        tb.Add(1, "int", "m_CustomRenderQueue", 4);
        tb.AddMap(1, "stringTagMap", l => tb.AddString(l, "first"), l => tb.AddString(l, "second"));
        tb.AddVector(1, "disabledShaderPasses", l => tb.AddString(l, "data"));
        tb.Add(1, "UnityPropertySheet", "m_SavedProperties", -1);
        tb.AddMap(2, "m_TexEnvs", l => tb.AddString(l, "first"), l =>
        {
            tb.Add(l, "UnityTexEnv", "second", -1);
            tb.AddPPtr(l + 1, "PPtr<Texture>", "m_Texture");
            tb.Add(l + 1, "Vector2f", "m_Scale", 8);
            tb.Add(l + 2, "float", "x", 4);
            tb.Add(l + 2, "float", "y", 4);
            tb.Add(l + 1, "Vector2f", "m_Offset", 8);
            tb.Add(l + 2, "float", "x", 4);
            tb.Add(l + 2, "float", "y", 4);
        });
        tb.AddMap(2, "m_Ints", l => tb.AddString(l, "first"), l => tb.Add(l, "int", "second", 4));
        tb.AddMap(2, "m_Floats", l => tb.AddString(l, "first"), l => tb.Add(l, "float", "second", 4));
        tb.AddMap(2, "m_Colors", l => tb.AddString(l, "first"), l =>
        {
            tb.Add(l, "ColorRGBA", "second", 16);
            tb.Add(l + 1, "float", "r", 4);
            tb.Add(l + 1, "float", "g", 4);
            tb.Add(l + 1, "float", "b", 4);
            tb.Add(l + 1, "float", "a", 4);
        });
        return tb.Build();
    }

    private static byte[] BuildCustomMaterialPayload(string name, int customFlag, int shaderFileId, long shaderPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        bw.Write(customFlag);
        bw.Write(shaderFileId);
        bw.Write(shaderPathId);
        bw.Write(0); // m_ValidKeywords
        bw.Write(0); // m_InvalidKeywords
        bw.Write(0u); // m_LightmapFlags
        bw.Write(false); // m_EnableInstancingVariants
        bw.Write(false); // m_DoubleSidedGI
        Align4(bw, ms);
        bw.Write(-1); // m_CustomRenderQueue
        bw.Write(0); // stringTagMap
        bw.Write(0); // disabledShaderPasses
        bw.Write(0); // m_TexEnvs
        bw.Write(0); // m_Ints
        bw.Write(0); // m_Floats
        bw.Write(0); // m_Colors
        return ms.ToArray();
    }

    #region Synthetic External Profile & Container Builders

    private static ObfuscatedBundleProfile CreateSyntheticObfuscatedBundleProfile(string id = "e2e-synthetic-bundle")
    {
        return new ObfuscatedBundleProfile
        {
            Id = id,
            Description = "Synthetic E2E Obfuscated Bundle",
            Enabled = true,
            PreambleFormula = ObfuscatedPreambleFormula.ShiftLeftRotateRight,
            PreambleXor0 = 0x55AA33CCu,
            PreambleXor1 = 0x13579BDFu,
            PreambleShiftLeft = 2,
            PreambleRotateBits = 14,
            HeaderLayout = ObfuscatedHeaderFieldLayout.LayoutB,
            CompactHeaderSize = 40,
            ExtendedHeaderSize = 48,
            ExtendedHeaderEncFlagThreshold = 7u,
            RotateLeftBits = 7,
            Size32HalfXor = 0x1357,
            Size32Xor = 0x2468ACE0u,
            Size64HalfXor = 0x11223344u,
            Size64Xor = 0x0102030405060708UL,
            FlagsXor = 0x12345678u,
            CountLittleEndianXor = false,
            BlockCountRawXor = 0x10203040u,
            BlockCountXor = 0x01020304u,
            NodeCountRawXor = 0x50607080u,
            NodeCountXor = 0x05060708u,
            BlockFlagsRawXor = 0x2244,
            BlockFlagsXor = 0x1122,
            NodeFlagsRawXor = 0x33445566u,
            NodeFlagsXor = 0x778899AAu,
            PathMaskMode = ObfuscatedPathMaskMode.IndexXorMask,
            PathXorMask = 0x5A,
            CompressedBlockCodecId = 5,
            StorageCodecKind = ObfuscatedStorageCodecKind.InterleavedBigEndianLz4,
            ScatterStride = ScatterOfbBlockCipher.DefaultStride,
            SBox256Hex = Convert.ToHexString(SyntheticBundleSBox256),
            Key16Hex = Convert.ToHexString(SyntheticBundleAesKey16),
            Iv16Hex = Convert.ToHexString(SyntheticBundleAesIv16),
            FeedbackXor64 = SyntheticFeedbackXor
        };
    }

    private static void WriteSyntheticExternalProfileJson(string path, ObfuscatedBundleProfile bundleProfile)
    {
        var doc = new
        {
            schemaVersion = 1,
            chunkedCatalogVfs = new[]
            {
                new
                {
                    profileId = "e2e-synthetic-vfs",
                    displayName = "Synthetic E2E VFS",
                    enabled = true,
                    catalogExtension = ".blc",
                    chunkExtension = ".chk",
                    cipherKind = "ChaCha20",
                    keyHex = Convert.ToHexString(SyntheticVfsKey32),
                    catalogNonceLength = 12,
                    entryNoncePrefix = 3,
                    initialCounter = 1u,
                    verifyTrailingCrc32 = true
                }
            },
            obfuscatedBundleContainers = new[] { bundleProfile },
            seededFnvXorProfiles = new[]
            {
                new
                {
                    id = "e2e-synthetic-fnv",
                    displayName = "Synthetic E2E Seeded FNV XOR",
                    enabled = true,
                    magicHex = SyntheticPckMagicHex,
                    multiplier = SyntheticFnvMultiplier,
                    xorConstant = SyntheticFnvXor
                }
            },
            xxteaTextProfiles = new[]
            {
                new
                {
                    id = "e2e-synthetic-xxtea",
                    displayName = "Synthetic E2E XXTEA Text",
                    enabled = true,
                    key = SyntheticXxteaKey,
                    fileExtensions = new[] { ".lua" }
                }
            }
        };

        File.WriteAllText(path, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
    }

    private sealed record SyntheticVfsEntry(string Path, long Offset, long Length, bool UseEncrypt, long IvSeed);

    private static byte[] BuildEncryptedV5CatalogBytes(
        string groupName,
        long dirHash,
        byte[] chunkMd5,
        long chunkLength,
        IReadOnlyList<SyntheticVfsEntry> entries,
        byte[] key32)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(5); // codeVersion = 5
            bw.Write(20260101); // catalogVersion
            byte[] nameBytes = Encoding.UTF8.GetBytes(groupName);
            bw.Write((ushort)nameBytes.Length);
            bw.Write(nameBytes);
            bw.Write(dirHash);
            bw.Write(entries.Count);
            bw.Write(chunkLength);
            bw.Write((byte)11); // blockType
            bw.Write(1); // chunkCount

            // Chunk 0
            bw.Write(chunkMd5);
            bw.Write(chunkMd5);
            bw.Write(chunkLength);
            bw.Write((byte)11);
            bw.Write(0x1122334455667788UL); // v5 8-byte tag
            bw.Write(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                byte[] pathBytes = Encoding.UTF8.GetBytes(e.Path);
                bw.Write((ushort)pathBytes.Length);
                bw.Write(pathBytes);
                bw.Write((long)(i + 1));
                bw.Write(chunkMd5);
                bw.Write(new byte[16]);
                bw.Write(e.Offset);
                bw.Write(e.Length);
                bw.Write((byte)11);
                bw.Write((byte)(e.UseEncrypt ? 1 : 0));
                if (e.UseEncrypt) bw.Write(e.IvSeed);
                bw.Write(0x1122334455667788UL);
            }

            // v5 10-byte footer before trailing IEEE CRC32
            bw.Write(1700000000L);
            bw.Write((ushort)0);
        }

        byte[] body = ms.ToArray();
        uint crc = ChunkedCatalogVfsReader.IeeeCrc32.Compute(body);
        byte[] withCrc = new byte[body.Length + 4];
        Buffer.BlockCopy(body, 0, withCrc, 0, body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(withCrc.AsSpan(body.Length, 4), crc);

        byte[] nonce = { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0, 0xB0, 0xC0 };
        using var plainMs = new MemoryStream(withCrc, writable: false);
        using var cipher = new CipherTransformStream(
            plainMs,
            StreamCipherAlgorithm.ChaCha20,
            key32,
            nonce,
            headerSkipBytes: 0,
            rangeStart: 0,
            rangeLength: -1,
            pkcs7Padding: false,
            counterStart: 1u);
        byte[] encrypted = ReadAllBytes(cipher);
        return Concat(nonce, encrypted);
    }

    private static byte[] BuildSyntheticObfuscatedBundle(
        ObfuscatedBundleProfile profile,
        string entryPath,
        byte[] entryPayload)
    {
        var cipher = profile.GetOrCreateBlockCipher()!;
        byte[] compressedBlock = InterleavedLz4BlockCodec.Compress(entryPayload, Lz4VariantTokenLayout.InterleavedBigEndian);
        cipher.TransformInPlace(compressedBlock);

        var blocks = new[]
        {
            new BundleFile.StorageBlock
            {
                uncompressedSize = (uint)entryPayload.Length,
                compressedSize = (uint)compressedBlock.Length,
                flags = (StorageBlockFlags)profile.CompressedBlockCodecId
            }
        };

        var nodes = new[]
        {
            new BundleFile.Node
            {
                offset = 0,
                size = entryPayload.Length,
                flags = 4u,
                path = entryPath
            }
        };

        byte[] rawTable = EncodeSyntheticBlocksAndDirectoryTable(profile, blocks, nodes);
        byte[] compTableBuf = new byte[LZ4Codec.MaximumOutputSize(rawTable.Length)];
        int compTableLen = LZ4Codec.Encode(rawTable, compTableBuf, LZ4Level.L00_FAST);
        byte[] compTable = compTableBuf.AsSpan(0, compTableLen).ToArray();
        cipher.TransformInPlace(compTable);

        const uint encFlags = 11u; // triggers 48-byte extended header
        ArchiveFlags archiveFlags = ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)CompressionType.Lz4;
        int headerLen = profile.ExtendedHeaderSize;
        long totalSize = headerLen + compTable.Length + compressedBlock.Length;

        byte[] header = EncodeSyntheticHeader(
            profile,
            w0: 0x33557799u,
            bundleSize: totalSize,
            compressedBlocksInfoSize: (uint)compTable.Length,
            uncompressedBlocksInfoSize: (uint)rawTable.Length,
            encFlags: encFlags,
            archiveFlags: archiveFlags);

        return Concat(header, compTable, compressedBlock);
    }

    private static byte[] EncodeSyntheticHeader(
        ObfuscatedBundleProfile profile,
        uint w0,
        long bundleSize,
        uint compressedBlocksInfoSize,
        uint uncompressedBlocksInfoSize,
        uint encFlags,
        ArchiveFlags archiveFlags)
    {
        int headerLen = encFlags < profile.ExtendedHeaderEncFlagThreshold ? profile.CompactHeaderSize : profile.ExtendedHeaderSize;
        byte[] buf = new byte[headerLen];
        int rot = profile.RotateLeftBits;

        uint w1 = ObfuscatedBundleReader.ComputeExpectedPreambleWord1(w0, profile);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), w0);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), w1);

        (ushort num, ushort num2) = EncodeSplitUInt32(compressedBlocksInfoSize, profile.Size32HalfXor, rot, profile.Size32Xor);
        (ushort num3, ushort num4) = EncodeSplitUInt32(uncompressedBlocksInfoSize, profile.Size32HalfXor, rot, profile.Size32Xor);
        (uint num8, uint num9) = EncodeSplitUInt64((ulong)bundleSize, profile.Size64HalfXor, rot, profile.Size64Xor);

        const uint num6 = 0x5A3C96E1u;
        uint num7 = encFlags ^ num6;
        uint num5 = (uint)archiveFlags ^ num6 ^ profile.FlagsXor;

        // LayoutB
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), num5);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), num3);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), num);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), 0u);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), num4);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(22, 4), num7);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(26, 4), num8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), num2);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(32, 4), num6);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(36, 4), num9);
        return buf;
    }

    private static byte[] EncodeSyntheticBlocksAndDirectoryTable(
        ObfuscatedBundleProfile profile,
        BundleFile.StorageBlock[] blocks,
        BundleFile.Node[] nodes)
    {
        using var ms = new MemoryStream();
        int rot = profile.RotateLeftBits;

        WriteObfuscatedCount(ms, (uint)blocks.Length, profile.CountLittleEndianXor, profile.BlockCountRawXor, rot, profile.BlockCountXor);
        for (int i = 0; i < blocks.Length; i++)
        {
            var b = blocks[i];
            (ushort uHiUncomp, ushort uLoUncomp) = EncodeSplitUInt32(b.uncompressedSize, profile.Size32HalfXor, rot, profile.Size32Xor);
            (ushort uHiComp, ushort uLoComp) = EncodeSplitUInt32(b.compressedSize, profile.Size32HalfXor, rot, profile.Size32Xor);
            ushort flagsRaw = EncodeSplitUInt16Flags((ushort)b.flags, uLoUncomp, profile.BlockFlagsRawXor, rot, profile.BlockFlagsXor);
            WriteU16BE(ms, flagsRaw);
            WriteU16BE(ms, uLoComp);
            WriteU16BE(ms, uLoUncomp);
            WriteU16BE(ms, uHiUncomp);
            WriteU16BE(ms, uHiComp);
        }

        WriteObfuscatedCount(ms, (uint)nodes.Length, profile.CountLittleEndianXor, profile.NodeCountRawXor, rot, profile.NodeCountXor);
        for (int i = 0; i < nodes.Length; i++)
        {
            var n = nodes[i];
            (uint offHi, uint offLo) = EncodeSplitUInt64((ulong)n.offset, profile.Size64HalfXor, rot, profile.Size64Xor);
            (uint szHi, uint szLo) = EncodeSplitUInt64((ulong)n.size, profile.Size64HalfXor, rot, profile.Size64Xor);
            uint x8 = EncodeSplitUInt32CountWord(n.flags ^ szLo, rot, profile.NodeFlagsXor);
            WriteU32BE(ms, offLo);
            WriteU32BE(ms, szLo);
            WriteU32BE(ms, offHi);
            WriteMaskedNullTerminatedPath(ms, n.path, profile.PathMaskMode, profile.PathXorMask);
            WriteU32BE(ms, x8 ^ profile.NodeFlagsRawXor);
            WriteU32BE(ms, szHi);
        }

        return ms.ToArray();
    }

    private static (ushort Hi, ushort Lo) EncodeSplitUInt32(uint value, ushort halfXor, int rotLeftBits, uint finalXor)
    {
        uint combined = BitOperations.RotateRight(value ^ finalXor, rotLeftBits);
        ushort lo = (ushort)combined;
        ushort hi = (ushort)(combined >> 16);
        return ((ushort)(hi ^ lo ^ halfXor), lo);
    }

    private static (uint Hi, uint Lo) EncodeSplitUInt64(ulong value, uint halfXor, int rotLeftBits, ulong finalXor)
    {
        ulong combined = BitOperations.RotateRight(value ^ finalXor, rotLeftBits);
        uint lo = (uint)combined;
        uint hi = (uint)(combined >> 32);
        return (hi ^ lo ^ halfXor, lo);
    }

    private static uint EncodeSplitUInt32CountWord(uint value, int rotLeftBits, uint finalXor)
    {
        uint combined = BitOperations.RotateRight(value ^ finalXor, rotLeftBits);
        ushort lo = (ushort)combined;
        ushort hi = (ushort)((ushort)(combined >> 16) ^ lo);
        return ((uint)hi << 16) | lo;
    }

    private static ushort EncodeSplitUInt16Flags(ushort value, ushort saltLo, ushort rawXor, int rotLeftBits, ushort finalXor)
    {
        ushort rotated = (ushort)(value ^ saltLo ^ finalXor);
        int shift = rotLeftBits & 15;
        ushort combined = shift == 0 ? rotated : (ushort)((rotated >> shift) | (rotated << (16 - shift)));
        byte lo = (byte)combined;
        byte hi = (byte)((byte)(combined >> 8) ^ lo);
        return (ushort)((((ushort)hi << 8) | lo) ^ rawXor);
    }

    private static void WriteObfuscatedCount(Stream dst, uint value, bool littleEndianXor, uint rawXor, int rotLeftBits, uint finalXor)
    {
        uint word = EncodeSplitUInt32CountWord(value, rotLeftBits, finalXor);
        Span<byte> buf = stackalloc byte[4];
        if (littleEndianXor)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf, BinaryPrimitives.ReverseEndianness(word) ^ rawXor);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(buf, word ^ rawXor);
        }
        dst.Write(buf);
    }

    private static void WriteMaskedNullTerminatedPath(Stream dst, string path, ObfuscatedPathMaskMode mode, byte xorMask)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(path);
        for (int i = 0; i < utf8.Length; i++)
        {
            byte b = utf8[i];
            if (mode == ObfuscatedPathMaskMode.IndexXorMask) b = (byte)(b ^ ((i ^ xorMask) & 0xFF));
            else if (mode == ObfuscatedPathMaskMode.ConstantMask) b = (byte)(b ^ xorMask);
            dst.WriteByte(b);
        }
        dst.WriteByte(0);
    }

    private static byte[] CreateSyntheticBijectiveSBox(int multiplier, int offset)
    {
        byte[] sBox = new byte[256];
        for (int i = 0; i < 256; i++) sBox[i] = (byte)((i * multiplier + offset) & 0xFF);
        return sBox;
    }

    #endregion

    #region Synthetic Custom Unity 2021.3 SerializedFile & Object Builders

    private static byte[] BuildSyntheticCustomUnitySerializedFile(
        out Vector3[] expectedNormals,
        out uint expectedStateHash)
    {
        var abTree = BuildCustomAssetBundleTypeTree();
        var texTree = BuildCustomTexture2DTypeTree();
        var meshTree = BuildCustomMeshTypeTree();
        var shaderTree = BuildCustomShaderTypeTree();
        var animTree = BuildCustomAnimationClipTypeTree();
        var acTree = BuildCustomAnimatorControllerTypeTree();
        var smrTree = BuildCustomSkinnedMeshRendererTypeTree();

        byte[] abPayload = BuildCustomAssetBundlePayload();
        byte[] texPayload = BuildCustomTexture2DPayload("Bundle_CustomTex", 2, 2, textureGroup: 5, CreateSolidRgbaPixels(2, 2, 0xFF, 0x80, 0x40, 0xFF));
        byte[] renderMeshPayload = BuildCustomRenderMeshPayload(out expectedNormals);
        byte[] collisionMeshPayload = BuildCustomBakedCollisionOnlyMeshPayload();
        byte[] shaderPayload = BuildCustomShaderPayloadWithSignedSamplerAndExternalStreamingSuffix();
        byte[] animPayload = BuildCustomQuantizedAnimationClipPayload();
        byte[] acPayload = BuildCustomAnimatorControllerPayloadWithStringListTos(out expectedStateHash);
        byte[] smrPayload = BuildCustomSkinnedMeshRendererPayload(meshPathId: 103L, bonePathId: 701L);

        var types = new (int ClassId, byte[] OldTypeHash, TypeTree? Tree)[]
        {
            ((int)ClassIDType.AssetBundle, MakeHash(0x11), abTree),
            ((int)ClassIDType.Texture2D, SharedTextureTypeHash, texTree),
            ((int)ClassIDType.Mesh, MakeHash(0x33), meshTree),
            ((int)ClassIDType.Shader, MakeHash(0x44), shaderTree),
            ((int)ClassIDType.AnimationClip, MakeHash(0x55), animTree),
            ((int)ClassIDType.AnimatorController, MakeHash(0x66), acTree),
            ((int)ClassIDType.SkinnedMeshRenderer, MakeHash(0x77), smrTree)
        };

        var objects = new (long PathId, int TypeIndex, byte[] Payload)[]
        {
            (101L, 0, abPayload),
            (102L, 1, texPayload),
            (103L, 2, renderMeshPayload),
            (104L, 2, collisionMeshPayload),
            (105L, 3, shaderPayload),
            (106L, 4, animPayload),
            (107L, 5, acPayload),
            (108L, 6, smrPayload)
        };

        return BuildSerializedFileV22("2021.3.34f5", enableTypeTree: true, types, objects);
    }

    private static byte[] BuildCustomAssetBundlePayload()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, "e2e_custom_bundle");
        bw.Write(0x2468); // m_PathFlags first
        bw.Write(1); bw.Write(0); bw.Write(102L); // m_PreloadTable
        bw.Write(1); // m_Container
        WriteAlignedString(bw, ms, "assets/e2e/hero.prefab");
        bw.Write(0); bw.Write(1); bw.Write(0); bw.Write(102L);
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0L); // m_MainAsset
        bw.Write(1u); // m_RuntimeCompatibility
        WriteAlignedString(bw, ms, "e2e_bundle");
        bw.Write(0); // m_Dependencies
        bw.Write((byte)0); Align4(bw, ms); // m_IsStreamedSceneAssetBundle
        bw.Write(0); // m_ExplicitDataLayout
        bw.Write(0); // m_SceneHashes
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildCustomTexture2DPayload(string name, int width, int height, int textureGroup, byte[] rgbaPixels)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        bw.Write(0); // m_ForcedFallbackFormat
        bw.Write((byte)0); Align4(bw, ms); // m_DownscaleFallback
        bw.Write((byte)0); Align4(bw, ms); // m_IsAlphaChannelOptional
        bw.Write(width);
        bw.Write(height);
        bw.Write(rgbaPixels.Length); // m_CompleteImageSize
        bw.Write(0); // m_MipsStripped
        bw.Write((int)TextureFormat.RGBA32);
        bw.Write(1); // m_MipCount
        bw.Write((byte)1); // m_IsReadable
        bw.Write((byte)0); // m_IsPreProcessed
        bw.Write((byte)0); // m_IgnoreMasterTextureLimit
        Align4(bw, ms);
        bw.Write(1); // m_ImageCount
        bw.Write(2); // m_TextureDimension
        // GLTextureSettings
        bw.Write(1); bw.Write(1); bw.Write(0f); bw.Write(0); bw.Write(0); bw.Write(0);
        bw.Write(0); // m_LightmapFormat
        bw.Write(1); // m_ColorSpace
        bw.Write(textureGroup); // EXTRA: m_TextureGroup
        bw.Write(rgbaPixels.Length);
        bw.Write(rgbaPixels);
        Align4(bw, ms);
        bw.Write(0UL); bw.Write(0u); WriteAlignedString(bw, ms, ""); // m_StreamData
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildCustomRenderMeshPayload(out Vector3[] expectedNormals)
    {
        expectedNormals = new[]
        {
            Normalize(new Vector3(0.3f, 0.7f, 0.65f)),
            Normalize(new Vector3(-0.6f, 0.2f, 0.77f)),
            Normalize(new Vector3(0.1f, -0.8f, -0.59f))
        };

        byte[] vertexBytes = new byte[expectedNormals.Length * 16];
        for (int v = 0; v < expectedNormals.Length; v++)
        {
            int off = v * 16;
            BinaryPrimitives.WriteSingleLittleEndian(vertexBytes.AsSpan(off, 4), v * 1.0f);
            BinaryPrimitives.WriteSingleLittleEndian(vertexBytes.AsSpan(off + 4, 4), v * 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(vertexBytes.AsSpan(off + 8, 4), 0.25f);
            BinaryPrimitives.WriteInt32LittleEndian(vertexBytes.AsSpan(off + 12, 4), EncodePackedOctahedralNormal10_10_10_2(expectedNormals[v]));
        }

        byte[] indexBytes = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(4, 2), 2);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, "RenderMesh_Octa");
        // m_SubMeshes (1)
        bw.Write(1);
        bw.Write(0u); bw.Write(3u); bw.Write(0); bw.Write(0u); bw.Write(0u); bw.Write((uint)expectedNormals.Length);
        WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(1, 1, 1));
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); // m_Shapes
        bw.Write(0); bw.Write(0); bw.Write(0u); bw.Write(0); // BindPose, BoneNameHashes, RootHash, BonesAABB
        // VariableBoneCountWeights wrapper struct with nested m_Data
        bw.Write(2); bw.Write(7u); bw.Write(8u);
        // Flags + 3 extra collision bools
        bw.Write((byte)0); bw.Write((byte)1); bw.Write((byte)1); bw.Write((byte)1);
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)1); // Only=false, Baked=false, Convex=true
        Align4(bw, ms);
        bw.Write(0); // m_IndexFormat = 16-bit
        bw.Write(indexBytes.Length); bw.Write(indexBytes); Align4(bw, ms);
        // m_VertexData
        bw.Write((uint)expectedNormals.Length);
        bw.Write(2);
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3);  // pos
        bw.Write((byte)0); bw.Write((byte)12); bw.Write((byte)0); bw.Write((byte)1); // packed 10-10-10-2 normal
        bw.Write(vertexBytes.Length); bw.Write(vertexBytes); Align4(bw, ms);
        WriteEmptyCompressedMesh(bw, ms);
        WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(1, 1, 1));
        bw.Write(0); // m_MeshUsageFlags
        bw.Write(0); bw.Write(0); // baked convex/triangle
        bw.Write(1f); bw.Write(1f); bw.Write(1f); // m_MeshMetrics[0..2]
        bw.Write(0UL); bw.Write(0u); WriteAlignedString(bw, ms, ""); // m_StreamData
        bw.Write(4u); // m_BonesPerVertex
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildCustomBakedCollisionOnlyMeshPayload()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, "BakedCollision_COL");
        // m_SubMeshes (1) — preserves pre-bake indexCount=96 even though vertex/index buffers are stripped!
        bw.Write(1);
        bw.Write(0u); bw.Write(96u); bw.Write(0); bw.Write(0u); bw.Write(0u); bw.Write(0u);
        WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(2, 2, 2));
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); // m_Shapes
        bw.Write(0); bw.Write(0); bw.Write(0u); bw.Write(0); // BindPose, BoneNameHashes, RootHash, BonesAABB
        bw.Write(0); // m_VariableBoneCountWeights.m_Data
        // Flags: m_CollisionMeshOnly = 1, m_CollisionMeshBaked = 1, m_CollisionMeshConvex = 0
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        bw.Write((byte)1); bw.Write((byte)1); bw.Write((byte)0);
        Align4(bw, ms);
        bw.Write(0); // m_IndexFormat
        bw.Write(0); // m_IndexBuffer (empty)
        // m_VertexData (empty)
        bw.Write(0u); // m_VertexCount = 0
        bw.Write(0);  // m_Channels = 0
        bw.Write(0);  // m_DataSize = 0
        // NOTE: m_CompressedMesh is intentionally OMITTED on disk when m_CollisionMeshOnly && m_CollisionMeshBaked!
        WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(2, 2, 2));
        bw.Write(0); // m_MeshUsageFlags
        bw.Write(0); // m_BakedConvexCollisionMesh
        bw.Write(12); bw.Write(Encoding.ASCII.GetBytes("NXS\x01MESH0000")); // m_BakedTriangleCollisionMesh
        bw.Write(1f); bw.Write(1f); bw.Write(1f); // m_MeshMetrics[0..2]
        bw.Write(0UL); bw.Write(0u); WriteAlignedString(bw, ms, ""); // m_StreamData
        bw.Write(0u); // m_BonesPerVertex
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildCustomShaderPayloadWithSignedSamplerAndExternalStreamingSuffix()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, "Custom/E2EShader");
        // m_ParsedForm
        bw.Write(0); // m_PropInfo.m_Props
        bw.Write(1); // m_SubShaders (1)
        bw.Write(1); // m_Passes (1)
        bw.Write(0); // m_EditorDataHash
        bw.Write(0); // m_Platforms
        bw.Write(0); // m_NameIndices
        bw.Write(0); // m_Type
        // m_State
        WriteAlignedString(bw, ms, "Forward");
        bw.Write((byte)0); Align4(bw, ms); // rtSeparateBlend
        bw.Write(0); bw.Write(0); // fogMode, gpuProgramID
        bw.Write(0); // m_Tags
        bw.Write(100); // m_LOD
        bw.Write((byte)1); Align4(bw, ms); // lighting
        bw.Write(0u); // m_ProgramMask
        // 6 SerializedPrograms — progVertex carries a TextureParameter with signed -1 m_SamplerIndex!
        WriteSerializedProgramWithTextureParam(bw, ms, samplerIndex: -1);
        for (int p = 0; p < 5; p++) WriteSerializedProgramWithTextureParam(bw, ms, samplerIndex: null);
        bw.Write((byte)0); bw.Write((byte)0); Align4(bw, ms); // instancing bools
        WriteAlignedString(bw, ms, ""); WriteAlignedString(bw, ms, "MainPass"); WriteAlignedString(bw, ms, "");
        bw.Write(0); // pass m_Tags
        bw.Write(0); // m_SerializedKeywordStateMask
        bw.Write(0); // subShader m_Tags
        bw.Write(100); // subShader m_LOD
        bw.Write(0); // m_KeywordNames
        bw.Write(0); // m_DifferentMaterialCbKeywordNames
        bw.Write(0); // m_KeywordFlags
        WriteAlignedString(bw, ms, "Custom/E2EShader");
        WriteAlignedString(bw, ms, "");
        WriteAlignedString(bw, ms, "");
        bw.Write(0); // m_Dependencies
        bw.Write(0); // m_CustomEditorForRenderPipelines
        bw.Write((byte)0); Align4(bw, ms); // m_DisableNoSubshadersMessage

        // Top-level shader blobs
        bw.Write(0); // platforms
        bw.Write(0); // offsets
        bw.Write(0); // compressedLengths
        bw.Write(0); // decompressedLengths
        bw.Write(0); // compressedBlob
        bw.Write(0); // stageCounts
        bw.Write((byte)1); Align4(bw, ms); // m_EnableShaderLODStreaming = true

        // subShaderBlobs (1 SubShaderBlob with 8-byte sentinel + unmodeled external streaming suffix!)
        bw.Write(1); // count = 1
        // m_CompressedBlob = 8-byte sentinel
        bw.Write(8);
        bw.Write(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 });
        // m_Offsets (1 outer group -> 1 offset)
        bw.Write(1); bw.Write(1); bw.Write(0u);
        // m_CompressedLengths (1 outer group -> 1 length = 128)
        bw.Write(1); bw.Write(1); bw.Write(128u);
        // m_DecompressedLengths (1 outer group -> 1 length = 256)
        bw.Write(1); bw.Write(1); bw.Write(256u);
        // Unmodeled external streaming suffix: tableCount(=1) + 1 chunk (16B) + StreamingInfo(offset=64, size=128, path="archive:/cab/shader.resS")
        bw.Write(1);
        bw.Write(16); bw.Write(new byte[16]);
        bw.Write(64UL);
        bw.Write(128u);
        WriteAlignedString(bw, ms, "archive:/cab/shader.resS");

        bw.Write(1); // m_CompressionType
        bw.Write(0); // m_Dependencies
        bw.Write(0); // m_NonModifiableTextures
        bw.Write((byte)1); Align4(bw, ms); // m_ShaderIsBaked = true
        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteSerializedProgramWithTextureParam(BinaryWriter bw, MemoryStream ms, int? samplerIndex)
    {
        _ = ms;
        bw.Write(0); // m_SubPrograms
        if (samplerIndex.HasValue)
        {
            bw.Write(1); // m_TextureParams count = 1
            bw.Write(10); // m_NameIndex
            bw.Write(0);  // m_Index
            bw.Write(samplerIndex.Value); // m_SamplerIndex (signed int, e.g. -1!)
            bw.Write((byte)0); // m_MultiSampled
            bw.Write((byte)2); // m_Dim
            Align4(bw, ms);
        }
        else
        {
            bw.Write(0);
        }
        bw.Write(0); // m_DescriptorSetParams
    }

    private static byte[] BuildCustomQuantizedAnimationClipPayload()
    {
        // 1 frame, 1 float curve quantized with factor=2.0f, raw uint16 = 32768 -> ~0.0f
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, "E2E_QuantizedClip");
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)1); bw.Write((byte)1); // Legacy, Compressed, TransferCompressed, HQ
        for (int i = 0; i < 7; i++) bw.Write(0); // legacy curves
        bw.Write(30f); // m_SampleRate
        bw.Write(0);   // m_WrapMode
        bw.Write(0);   // m_aclType
        WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(1, 1, 1));
        bw.Write(64u); // m_MuscleClipSize
        bw.Write(0f); bw.Write(1f); // m_StartTime, m_StopTime
        // m_Clip -> StreamedClip (empty)
        bw.Write(0); bw.Write(0u);
        // DenseClip with 2 frames, 1 float curve stored as raw float samples
        bw.Write(2);   // m_FrameCount
        bw.Write(1u);  // m_CurveCount
        bw.Write(30f); // m_SampleRate
        bw.Write(0f);  // m_BeginTime
        bw.Write(2); bw.Write(0.25f); bw.Write(0.75f); // m_SampleArray
        bw.Write(0);   // m_ACLType
        bw.Write(0);   // m_ACLArray
        bw.Write(1f); bw.Write(1f); bw.Write(1f); bw.Write(1f); // factors
        bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); // curve counts
        bw.Write(0); // ConstantClip.data
        bw.Write((byte)1); Align4(bw, ms); // m_LoopTime
        bw.Write(0); bw.Write(0); // m_ClipBindingConstant
        bw.Write(0); // m_AclCompressedBuffer
        bw.Write((byte)0); bw.Write((byte)0); Align4(bw, ms);
        bw.Write(0); // m_Events
        bw.Write(0); bw.Write(0); // m_ClipTag, m_TotalSize
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildCustomAnimatorControllerPayloadWithStringListTos(out uint expectedStateHash)
    {
        var crc = new SevenZip.CRC();
        byte[] idleUtf8 = Encoding.UTF8.GetBytes("IdleState");
        crc.Update(idleUtf8, 0, (uint)idleUtf8.Length);
        expectedStateHash = crc.GetDigest();

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, "E2E_Controller");
        bw.Write(64u); // m_ControllerSize
        bw.Write(0);   // m_LayerArray
        // m_StateMachineArray (1 state machine with 1 state whose m_NameID == expectedStateHash)
        bw.Write(1);
        bw.Write(1); // m_StateConstantArray (1)
        bw.Write(expectedStateHash); // m_NameID
        bw.Write(expectedStateHash); // m_FullPathID
        bw.Write(0); // m_AnyStateTransitionConstantArray
        bw.Write(0); // m_SelectorStateConstantArray
        bw.Write(0u); // m_DefaultState
        bw.Write(1u); // m_MotionSetCount
        bw.Write(0); // m_Values
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); // m_DefaultValues
        bw.Write(0); // m_ClothCalculatorType
        // m_TOSData as vector<string> (NOT map<uint, string>!) — exercises CRC32 reconstruction!
        bw.Write(2);
        WriteAlignedString(bw, ms, "GravityWeight");
        WriteAlignedString(bw, ms, "IdleState");
        bw.Write(0); // m_AnimationClips
        bw.Write(0); bw.Write(0); // m_StateMachineBehaviourVectorDescription
        bw.Write(0); // m_StateMachineBehaviours
        bw.Write((byte)1); Align4(bw, ms); // m_MultiThreadedStateMachine
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildCustomSkinnedMeshRendererPayload(long meshPathId, long bonePathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0); bw.Write(0L); // m_GameObject
        bw.Write((byte)1); bw.Write((byte)1); Align4(bw, ms); // m_Enabled, m_RealtimeShadowCaster
        bw.Write(0); // m_SubMeshRenderMode
        bw.Write(0); // m_Materials
        bw.Write(0); bw.Write(0L); // m_SkinningRoot
        bw.Write(4); // m_Quality
        bw.Write((byte)0); Align4(bw, ms); // m_UpdateWhenOffscreen
        bw.Write(0); bw.Write(meshPathId); // m_Mesh
        bw.Write(1); bw.Write(0); bw.Write(bonePathId); // m_Bones (1)
        bw.Write(0); // m_BlendShapeWeights
        bw.Write(0); bw.Write(0L); // m_RootBone
        WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(1, 1, 1));
        bw.Write((byte)0); Align4(bw, ms); // m_DirtyAABB
        bw.Flush();
        return ms.ToArray();
    }

    private static TypeTree BuildCustomAssetBundleTypeTree()
    {
        var b = new TypeTreeBuilder();
        b.Add(0, "AssetBundle", "Base", -1);
        b.AddString(1, "m_Name");
        b.Add(1, "int", "m_PathFlags", 4);
        b.AddVector(1, "m_PreloadTable", lvl => b.AddPPtr(lvl, "PPtr<Object>", "data"));
        b.AddMap(1, "m_Container", lvl => b.AddString(lvl, "first"), lvl => b.AddAssetInfo(lvl, "second"));
        b.AddAssetInfo(1, "m_MainAsset");
        b.Add(1, "unsigned int", "m_RuntimeCompatibility", 4);
        b.AddString(1, "m_AssetBundleName");
        b.AddVector(1, "m_Dependencies", lvl => b.AddString(lvl, "data"));
        b.Add(1, "bool", "m_IsStreamedSceneAssetBundle", 1, align: true);
        b.Add(1, "int", "m_ExplicitDataLayout", 4);
        b.AddMap(1, "m_SceneHashes", lvl => b.AddString(lvl, "first"), lvl => b.AddString(lvl, "second"));
        return b.Build();
    }

    private static TypeTree BuildCustomTexture2DTypeTree()
    {
        var b = new TypeTreeBuilder();
        b.Add(0, "Texture2D", "Base", -1);
        b.AddString(1, "m_Name");
        b.Add(1, "int", "m_ForcedFallbackFormat", 4);
        b.Add(1, "bool", "m_DownscaleFallback", 1, align: true);
        b.Add(1, "bool", "m_IsAlphaChannelOptional", 1, align: true);
        b.Add(1, "int", "m_Width", 4);
        b.Add(1, "int", "m_Height", 4);
        b.Add(1, "unsigned int", "m_CompleteImageSize", 4);
        b.Add(1, "int", "m_MipsStripped", 4);
        b.Add(1, "int", "m_TextureFormat", 4);
        b.Add(1, "int", "m_MipCount", 4);
        b.Add(1, "bool", "m_IsReadable", 1);
        b.Add(1, "bool", "m_IsPreProcessed", 1);
        b.Add(1, "bool", "m_IgnoreMasterTextureLimit", 1, align: true);
        b.Add(1, "int", "m_ImageCount", 4);
        b.Add(1, "int", "m_TextureDimension", 4);
        b.Add(1, "GLTextureSettings", "m_TextureSettings", 24);
        b.Add(2, "int", "m_FilterMode", 4);
        b.Add(2, "int", "m_Aniso", 4);
        b.Add(2, "float", "m_MipBias", 4);
        b.Add(2, "int", "m_WrapU", 4);
        b.Add(2, "int", "m_WrapV", 4);
        b.Add(2, "int", "m_WrapW", 4);
        b.Add(1, "int", "m_LightmapFormat", 4);
        b.Add(1, "int", "m_ColorSpace", 4);
        b.Add(1, "int", "m_TextureGroup", 4); // EXTRA!
        b.AddTypelessData(1, "image data", align: true);
        b.AddStreamingInfo(1, "m_StreamData");
        return b.Build();
    }

    private static TypeTree BuildCustomMeshTypeTree()
    {
        var b = new TypeTreeBuilder();
        b.Add(0, "Mesh", "Base", -1);
        b.AddString(1, "m_Name");
        b.AddVector(1, "m_SubMeshes", lvl =>
        {
            b.Add(lvl, "SubMesh", "data", 48);
            b.Add(lvl + 1, "unsigned int", "firstByte", 4);
            b.Add(lvl + 1, "unsigned int", "indexCount", 4);
            b.Add(lvl + 1, "int", "topology", 4);
            b.Add(lvl + 1, "unsigned int", "baseVertex", 4);
            b.Add(lvl + 1, "unsigned int", "firstVertex", 4);
            b.Add(lvl + 1, "unsigned int", "vertexCount", 4);
            b.AddAABB(lvl + 1, "localAABB");
        });
        b.Add(1, "BlendShapeData", "m_Shapes", -1);
        b.AddVector(2, "vertices", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(2, "shapes", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(2, "channels", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(2, "fullWeights", lvl => b.Add(lvl, "float", "data", 4));
        b.AddVector(1, "m_BindPose", lvl => b.AddMatrix4x4(lvl, "data"));
        b.AddVector(1, "m_BoneNameHashes", lvl => b.Add(lvl, "unsigned int", "data", 4));
        b.Add(1, "unsigned int", "m_RootBoneNameHash", 4);
        b.AddVector(1, "m_BonesAABB", lvl => b.Add(lvl, "int", "data", 4));
        // Wrapper struct matching Unity 2021.3 VariableBoneCountWeights
        b.Add(1, "VariableBoneCountWeights", "m_VariableBoneCountWeights", -1);
        b.AddVector(2, "m_Data", lvl => b.Add(lvl, "unsigned int", "data", 4));
        b.Add(1, "UInt8", "m_MeshCompression", 1);
        b.Add(1, "bool", "m_IsReadable", 1);
        b.Add(1, "bool", "m_KeepVertices", 1);
        b.Add(1, "bool", "m_KeepIndices", 1);
        b.Add(1, "bool", "m_CollisionMeshOnly", 1);
        b.Add(1, "bool", "m_CollisionMeshBaked", 1);
        b.Add(1, "bool", "m_CollisionMeshConvex", 1, align: true);
        b.Add(1, "int", "m_IndexFormat", 4);
        b.AddVector(1, "m_IndexBuffer", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
        b.Add(1, "VertexData", "m_VertexData", -1, align: true);
        b.Add(2, "unsigned int", "m_VertexCount", 4);
        b.AddVector(2, "m_Channels", lvl =>
        {
            b.Add(lvl, "ChannelInfo", "data", 4);
            b.Add(lvl + 1, "UInt8", "stream", 1);
            b.Add(lvl + 1, "UInt8", "offset", 1);
            b.Add(lvl + 1, "UInt8", "format", 1);
            b.Add(lvl + 1, "UInt8", "dimension", 1);
        });
        b.AddTypelessData(2, "m_DataSize", align: true);
        b.AddCompressedMesh(1, "m_CompressedMesh");
        b.AddAABB(1, "m_LocalAABB");
        b.Add(1, "int", "m_MeshUsageFlags", 4);
        b.AddVector(1, "m_BakedConvexCollisionMesh", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
        b.AddVector(1, "m_BakedTriangleCollisionMesh", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
        b.Add(1, "float", "m_MeshMetrics[0]", 4);
        b.Add(1, "float", "m_MeshMetrics[1]", 4);
        b.Add(1, "float", "m_MeshMetrics[2]", 4);
        b.AddStreamingInfo(1, "m_StreamData");
        b.Add(1, "unsigned int", "m_BonesPerVertex", 4);
        return b.Build();
    }

    private static TypeTree BuildCustomShaderTypeTree()
    {
        var b = new TypeTreeBuilder();
        b.Add(0, "Shader", "Base", -1);
        b.AddString(1, "m_Name");
        b.Add(1, "SerializedShader", "m_ParsedForm", -1);
        b.Add(2, "SerializedProperties", "m_PropInfo", -1);
        b.AddVector(3, "m_Props", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(2, "m_SubShaders", lvl =>
        {
            b.Add(lvl, "SerializedSubShader", "data", -1);
            b.AddVector(lvl + 1, "m_Passes", pl =>
            {
                b.Add(pl, "SerializedPass", "data", -1);
                b.AddVector(pl + 1, "m_EditorDataHash", hl => b.AddHash128(hl, "data"));
                b.AddVector(pl + 1, "m_Platforms", ul => b.Add(ul, "UInt8", "data", 1), alignArray: true);
                b.AddMap(pl + 1, "m_NameIndices", kl => b.AddString(kl, "first"), vl => b.Add(vl, "int", "second", 4));
                b.Add(pl + 1, "int", "m_Type", 4);
                b.Add(pl + 1, "SerializedShaderState", "m_State", -1);
                b.AddString(pl + 2, "m_Name");
                b.Add(pl + 2, "bool", "rtSeparateBlend", 1, align: true);
                b.Add(pl + 2, "int", "fogMode", 4);
                b.Add(pl + 2, "int", "gpuProgramID", 4);
                b.Add(pl + 2, "SerializedTagMap", "m_Tags", -1);
                b.AddMap(pl + 3, "tags", kl => b.AddString(kl, "first"), vl => b.AddString(vl, "second"));
                b.Add(pl + 2, "int", "m_LOD", 4);
                b.Add(pl + 2, "bool", "lighting", 1, align: true);
                b.Add(pl + 1, "unsigned int", "m_ProgramMask", 4);
                AddProgramNode(b, pl + 1, "progVertex");
                AddProgramNode(b, pl + 1, "progFragment");
                AddProgramNode(b, pl + 1, "progGeometry");
                AddProgramNode(b, pl + 1, "progHull");
                AddProgramNode(b, pl + 1, "progDomain");
                AddProgramNode(b, pl + 1, "progRayTracing");
                b.Add(pl + 1, "bool", "m_HasInstancingVariant", 1);
                b.Add(pl + 1, "bool", "m_HasProceduralInstancingVariant", 1, align: true);
                b.AddString(pl + 1, "m_UseName");
                b.AddString(pl + 1, "m_Name");
                b.AddString(pl + 1, "m_TextureName");
                b.Add(pl + 1, "SerializedTagMap", "m_Tags", -1);
                b.AddMap(pl + 2, "tags", kl => b.AddString(kl, "first"), vl => b.AddString(vl, "second"));
                b.AddVector(pl + 1, "m_SerializedKeywordStateMask", ul => b.Add(ul, "UInt16", "data", 2), alignArray: true);
            });
            b.Add(lvl + 1, "SerializedTagMap", "m_Tags", -1);
            b.AddMap(lvl + 2, "tags", kl => b.AddString(kl, "first"), vl => b.AddString(vl, "second"));
            b.Add(lvl + 1, "int", "m_LOD", 4);
        });
        b.AddVector(2, "m_KeywordNames", lvl => b.AddString(lvl, "data"));
        b.AddVector(2, "m_DifferentMaterialCbKeywordNames", lvl => b.AddString(lvl, "data"));
        b.AddVector(2, "m_KeywordFlags", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
        b.AddString(2, "m_Name");
        b.AddString(2, "m_CustomEditorName");
        b.AddString(2, "m_FallbackName");
        b.AddVector(2, "m_Dependencies", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(2, "m_CustomEditorForRenderPipelines", lvl => b.Add(lvl, "int", "data", 4));
        b.Add(2, "bool", "m_DisableNoSubshadersMessage", 1, align: true);
        b.AddVector(1, "platforms", lvl => b.Add(lvl, "unsigned int", "data", 4));
        b.AddVector(1, "offsets", lvl => b.AddVector(lvl, "data", il => b.Add(il, "unsigned int", "data", 4)));
        b.AddVector(1, "compressedLengths", lvl => b.AddVector(lvl, "data", il => b.Add(il, "unsigned int", "data", 4)));
        b.AddVector(1, "decompressedLengths", lvl => b.AddVector(lvl, "data", il => b.Add(il, "unsigned int", "data", 4)));
        b.AddVector(1, "compressedBlob", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
        b.AddVector(1, "stageCounts", lvl => b.Add(lvl, "unsigned int", "data", 4));
        b.Add(1, "bool", "m_EnableShaderLODStreaming", 1, align: true);
        b.AddVector(1, "subShaderBlobs", lvl =>
        {
            b.Add(lvl, "SubShaderBlob", "data", -1);
            b.AddVector(lvl + 1, "m_CompressedBlob", il => b.Add(il, "UInt8", "data", 1), alignArray: true);
            b.AddVector(lvl + 1, "m_Offsets", il => b.AddVector(il, "data", jl => b.Add(jl, "unsigned int", "data", 4)));
            b.AddVector(lvl + 1, "m_CompressedLengths", il => b.AddVector(il, "data", jl => b.Add(jl, "unsigned int", "data", 4)));
            b.AddVector(lvl + 1, "m_DecompressedLengths", il => b.AddVector(il, "data", jl => b.Add(jl, "unsigned int", "data", 4)));
        });
        b.Add(1, "int", "m_CompressionType", 4);
        b.AddVector(1, "m_Dependencies", lvl => b.AddPPtr(lvl, "PPtr<Shader>", "data"));
        b.AddMap(1, "m_NonModifiableTextures", lvl => b.AddString(lvl, "first"), lvl => b.AddPPtr(lvl, "PPtr<Texture>", "second"));
        b.Add(1, "bool", "m_ShaderIsBaked", 1, align: true);
        return b.Build();
    }

    private static void AddProgramNode(TypeTreeBuilder b, int level, string name)
    {
        b.Add(level, "SerializedProgram", name, -1);
        b.AddVector(level + 1, "m_SubPrograms", lvl => b.Add(lvl, "int", "data", 4));
        b.Add(level + 1, "SerializedProgramParameters", "m_CommonParameters", -1);
        b.AddVector(level + 2, "m_TextureParams", lvl =>
        {
            b.Add(lvl, "TextureParameter", "data", 16, align: true);
            b.Add(lvl + 1, "int", "m_NameIndex", 4);
            b.Add(lvl + 1, "int", "m_Index", 4);
            b.Add(lvl + 1, "int", "m_SamplerIndex", 4); // Signed int that can hold -1!
            b.Add(lvl + 1, "bool", "m_MultiSampled", 1);
            b.Add(lvl + 1, "SInt8", "m_Dim", 1, align: true);
        });
        b.AddVector(level + 2, "m_DescriptorSetParams", lvl => b.Add(lvl, "int", "data", 4));
    }

    private static TypeTree BuildCustomAnimationClipTypeTree()
    {
        var b = new TypeTreeBuilder();
        b.Add(0, "AnimationClip", "Base", -1);
        b.AddString(1, "m_Name");
        b.Add(1, "bool", "m_Legacy", 1);
        b.Add(1, "bool", "m_Compressed", 1);
        b.Add(1, "bool", "m_TransferCompressed", 1);
        b.Add(1, "bool", "m_UseHighQualityCurve", 1, align: true);
        b.AddVector(1, "m_RotationCurves", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(1, "m_CompressedRotationCurves", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(1, "m_EulerCurves", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(1, "m_PositionCurves", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(1, "m_ScaleCurves", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(1, "m_FloatCurves", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(1, "m_PPtrCurves", lvl => b.Add(lvl, "int", "data", 4));
        b.Add(1, "float", "m_SampleRate", 4);
        b.Add(1, "int", "m_WrapMode", 4);
        b.Add(1, "int", "m_aclType", 4);
        b.AddAABB(1, "m_Bounds");
        b.Add(1, "unsigned int", "m_MuscleClipSize", 4);
        b.Add(1, "ClipMuscleConstant", "m_MuscleClip", -1);
        b.Add(2, "float", "m_StartTime", 4);
        b.Add(2, "float", "m_StopTime", 4);
        b.Add(2, "OffsetPtr", "m_Clip", -1);
        b.Add(3, "Clip", "data", -1);
        b.Add(4, "StreamedClip", "m_StreamedClip", -1);
        b.AddVector(5, "data", lvl => b.Add(lvl, "unsigned int", "data", 4));
        b.Add(5, "unsigned int", "curveCount", 4);
        b.Add(4, "DenseClip", "m_DenseClip", -1);
        b.Add(5, "int", "m_FrameCount", 4);
        b.Add(5, "unsigned int", "m_CurveCount", 4);
        b.Add(5, "float", "m_SampleRate", 4);
        b.Add(5, "float", "m_BeginTime", 4);
        b.AddVector(5, "m_SampleArray", lvl => b.Add(lvl, "float", "data", 4));
        b.Add(5, "int", "m_ACLType", 4);
        b.AddVector(5, "m_ACLArray", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
        b.Add(5, "float", "m_PositionFactor", 4);
        b.Add(5, "float", "m_EulerFactor", 4);
        b.Add(5, "float", "m_ScaleFactor", 4);
        b.Add(5, "float", "m_FloatFactor", 4);
        b.Add(5, "unsigned int", "m_nPositionCurves", 4);
        b.Add(5, "unsigned int", "m_nRotationCurves", 4);
        b.Add(5, "unsigned int", "m_nEulerCurves", 4);
        b.Add(5, "unsigned int", "m_nScaleCurves", 4);
        b.Add(4, "ConstantClip", "m_ConstantClip", -1);
        b.AddVector(5, "data", lvl => b.Add(lvl, "float", "data", 4));
        b.Add(2, "bool", "m_LoopTime", 1, align: true);
        b.Add(1, "AnimationClipBindingConstant", "m_ClipBindingConstant", -1);
        b.AddVector(2, "genericBindings", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(2, "pptrCurveMapping", lvl => b.AddPPtr(lvl, "PPtr<Object>", "data"));
        b.Add(1, "AnimClipAclCompressedBuffer", "m_AclCompressedBuffer", -1);
        b.AddVector(2, "m_Data", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
        b.Add(1, "bool", "m_HasGenericRootTransform", 1);
        b.Add(1, "bool", "m_HasMotionFloatCurves", 1, align: true);
        b.AddVector(1, "m_Events", lvl => b.Add(lvl, "int", "data", 4));
        b.Add(1, "int", "m_ClipTag", 4);
        b.Add(1, "int", "m_TotalSize", 4);
        return b.Build();
    }

    private static TypeTree BuildCustomAnimatorControllerTypeTree()
    {
        var b = new TypeTreeBuilder();
        b.Add(0, "AnimatorController", "Base", -1);
        b.AddString(1, "m_Name");
        b.Add(1, "unsigned int", "m_ControllerSize", 4);
        b.Add(1, "OffsetPtr", "m_Controller", -1);
        b.Add(2, "ControllerConstant", "data", -1);
        b.AddVector(3, "m_LayerArray", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(3, "m_StateMachineArray", lvl =>
        {
            b.Add(lvl, "OffsetPtr", "data", -1);
            b.Add(lvl + 1, "StateMachineConstant", "data", -1);
            b.AddVector(lvl + 2, "m_StateConstantArray", sl =>
            {
                b.Add(sl, "OffsetPtr", "data", -1);
                b.Add(sl + 1, "StateConstant", "data", -1);
                b.Add(sl + 2, "unsigned int", "m_NameID", 4);
                b.Add(sl + 2, "unsigned int", "m_FullPathID", 4);
            });
            b.AddVector(lvl + 2, "m_AnyStateTransitionConstantArray", sl => b.Add(sl, "int", "data", 4));
            b.AddVector(lvl + 2, "m_SelectorStateConstantArray", sl => b.Add(sl, "int", "data", 4));
            b.Add(lvl + 2, "unsigned int", "m_DefaultState", 4);
            b.Add(lvl + 2, "unsigned int", "m_MotionSetCount", 4);
        });
        b.Add(3, "OffsetPtr", "m_Values", -1);
        b.Add(4, "ValueArrayConstant", "data", -1);
        b.AddVector(5, "m_ValueArray", lvl => b.Add(lvl, "int", "data", 4));
        b.Add(3, "OffsetPtr", "m_DefaultValues", -1);
        b.Add(4, "ValueArray", "data", -1);
        b.AddVector(5, "m_PositionValues", lvl => b.AddVector3(lvl, "data"));
        b.AddVector(5, "m_QuaternionValues", lvl => b.AddVector4(lvl, "data"));
        b.AddVector(5, "m_ScaleValues", lvl => b.AddVector3(lvl, "data"));
        b.AddVector(5, "m_FloatValues", lvl => b.Add(lvl, "float", "data", 4));
        b.AddVector(5, "m_IntValues", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(5, "m_BoolValues", lvl => b.Add(lvl, "bool", "data", 1), alignArray: true);
        b.Add(3, "int", "m_ClothCalculatorType", 4);
        // vector<string> m_TOSData!
        b.AddVector(1, "m_TOSData", lvl => b.AddString(lvl, "data"));
        b.AddVector(1, "m_AnimationClips", lvl => b.AddPPtr(lvl, "PPtr<AnimationClip>", "data"));
        b.Add(1, "StateMachineBehaviourVectorDescription", "m_StateMachineBehaviourVectorDescription", -1);
        b.AddVector(2, "m_StateMachineBehaviourRanges", lvl => b.Add(lvl, "int", "data", 4));
        b.AddVector(2, "m_StateMachineBehaviourIndices", lvl => b.Add(lvl, "unsigned int", "data", 4));
        b.AddVector(1, "m_StateMachineBehaviours", lvl => b.AddPPtr(lvl, "PPtr<MonoBehaviour>", "data"));
        b.Add(1, "bool", "m_MultiThreadedStateMachine", 1, align: true);
        return b.Build();
    }

    private static TypeTree BuildCustomSkinnedMeshRendererTypeTree()
    {
        var b = new TypeTreeBuilder();
        b.Add(0, "SkinnedMeshRenderer", "Base", -1);
        b.AddPPtr(1, "PPtr<GameObject>", "m_GameObject");
        b.Add(1, "bool", "m_Enabled", 1);
        b.Add(1, "bool", "m_RealtimeShadowCaster", 1, align: true);
        b.Add(1, "int", "m_SubMeshRenderMode", 4);
        b.AddVector(1, "m_Materials", lvl => b.AddPPtr(lvl, "PPtr<Material>", "data"));
        b.AddPPtr(1, "PPtr<Transform>", "m_SkinningRoot");
        b.Add(1, "int", "m_Quality", 4);
        b.Add(1, "bool", "m_UpdateWhenOffscreen", 1, align: true);
        b.AddPPtr(1, "PPtr<Mesh>", "m_Mesh");
        b.AddVector(1, "m_Bones", lvl => b.AddPPtr(lvl, "PPtr<Transform>", "data"));
        b.AddVector(1, "m_BlendShapeWeights", lvl => b.Add(lvl, "float", "data", 4));
        b.AddPPtr(1, "PPtr<Transform>", "m_RootBone");
        b.AddAABB(1, "m_AABB");
        b.Add(1, "bool", "m_DirtyAABB", 1, align: true);
        return b.Build();
    }

    private static byte[] BuildSerializedFileV22(
        string unityVersion,
        bool enableTypeTree,
        (int ClassId, byte[] OldTypeHash, TypeTree? Tree)[] types,
        (long PathId, int TypeIndex, byte[] Payload)[] objects)
    {
        const int headerSize = 48;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(enableTypeTree);

        bw.Write(types.Length);
        foreach (var (classId, oldTypeHash, tree) in types)
        {
            bw.Write(classId);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(oldTypeHash.Length == 16 ? oldTypeHash : new byte[16]);
            if (enableTypeTree)
            {
                WriteTypeTreeBlob(bw, tree ?? new TypeTree { m_Nodes = [] });
                bw.Write(0);
            }
        }

        var starts = new long[objects.Length];
        long cursor = 0;
        for (int i = 0; i < objects.Length; i++)
        {
            starts[i] = cursor;
            cursor += objects[i].Payload.Length;
            cursor = (cursor + 7) & ~7L;
        }

        bw.Write(objects.Length);
        for (int i = 0; i < objects.Length; i++)
        {
            Align4(bw, ms);
            bw.Write(objects[i].PathId);
            bw.Write(starts[i]);
            bw.Write((uint)objects[i].Payload.Length);
            bw.Write(objects[i].TypeIndex);
        }

        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write((byte)0);
        uint metadataSize = (uint)(ms.Position - headerSize);
        while (ms.Position % 16 != 0) bw.Write((byte)0);
        long dataOffset = ms.Position;

        for (int i = 0; i < objects.Length; i++)
        {
            bw.Write(objects[i].Payload);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
        }

        bw.Flush();
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }

    private static void WriteTypeTreeBlob(BinaryWriter bw, TypeTree tree)
    {
        var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        using var strMs = new MemoryStream();
        uint Intern(string s)
        {
            if (stringOffsets.TryGetValue(s, out uint off)) return off;
            uint pos = (uint)strMs.Position;
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            strMs.Write(utf8, 0, utf8.Length);
            strMs.WriteByte(0);
            stringOffsets[s] = pos;
            return pos;
        }

        var nodes = tree.m_Nodes;
        var encoded = new (ushort V, byte L, byte TF, uint TO, uint NO, int BS, int Idx, int MF)[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            encoded[i] = ((ushort)n.m_Version, (byte)n.m_Level, (byte)n.m_TypeFlags, Intern(n.m_Type ?? ""), Intern(n.m_Name ?? ""), n.m_ByteSize, i, n.m_MetaFlag);
        }

        byte[] strBuf = strMs.ToArray();
        bw.Write(nodes.Count);
        bw.Write(strBuf.Length);
        for (int i = 0; i < encoded.Length; i++)
        {
            var e = encoded[i];
            bw.Write(e.V); bw.Write(e.L); bw.Write(e.TF); bw.Write(e.TO); bw.Write(e.NO); bw.Write(e.BS); bw.Write(e.Idx); bw.Write(e.MF); bw.Write(0UL);
        }
        bw.Write(strBuf);
    }

    #endregion

    #region Synthetic Wwise PCK & SchemaBuffer Builders

    private static byte[] BuildSyntheticAkpkPackage(
        IReadOnlyList<(uint Id, string Name)> languages,
        IReadOnlyList<(uint Id, uint LangId, byte[] Data)> banks,
        IReadOnlyList<(uint Id, uint LangId, byte[] Data)> sounds)
    {
        const uint blockSize = 16u;
        byte[] langSec = BuildLanguageSection(languages);
        int banksSecLen = 4 + banks.Count * 20;
        int soundsSecLen = 4 + sounds.Count * 20;
        uint headerSize = (uint)(4 + 12 + langSec.Length + banksSecLen + soundsSecLen);

        int cursor = AlignUp((int)(8 + headerSize), (int)blockSize);
        int[] bankOffs = new int[banks.Count];
        for (int i = 0; i < banks.Count; i++) { bankOffs[i] = cursor; cursor = AlignUp(cursor + banks[i].Data.Length, (int)blockSize); }
        int[] soundOffs = new int[sounds.Count];
        for (int i = 0; i < sounds.Count; i++) { soundOffs[i] = cursor; cursor = AlignUp(cursor + sounds[i].Data.Length, (int)blockSize); }

        byte[] output = new byte[cursor];
        Encoding.ASCII.GetBytes("AKPK").CopyTo(output, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), 1u);

        int pos = 12;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos, 4), (uint)langSec.Length); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos, 4), (uint)banksSecLen); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos, 4), (uint)soundsSecLen); pos += 4;
        Buffer.BlockCopy(langSec, 0, output, pos, langSec.Length); pos += langSec.Length;

        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos, 4), (uint)banks.Count); pos += 4;
        for (int i = 0; i < banks.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos, 4), banks[i].Id);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 4, 4), blockSize);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 8, 4), (uint)banks[i].Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 12, 4), (uint)(bankOffs[i] / (int)blockSize));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 16, 4), banks[i].LangId);
            pos += 20;
            Buffer.BlockCopy(banks[i].Data, 0, output, bankOffs[i], banks[i].Data.Length);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos, 4), (uint)sounds.Count); pos += 4;
        for (int i = 0; i < sounds.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos, 4), sounds[i].Id);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 4, 4), blockSize);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 8, 4), (uint)sounds[i].Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 12, 4), (uint)(soundOffs[i] / (int)blockSize));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 16, 4), sounds[i].LangId);
            pos += 20;
            Buffer.BlockCopy(sounds[i].Data, 0, output, soundOffs[i], sounds[i].Data.Length);
        }

        return output;
    }

    private static byte[] ObfuscateSyntheticAkpkPackage(byte[] plainAkpk, string customMagic4, uint multiplier, uint xorConstant)
    {
        using var parseMs = new MemoryStream(plainAkpk, writable: false);
        var parsed = WwisePackageReader.Parse(parseMs);
        Assert.True(parsed.IsValid);

        byte[] output = (byte[])plainAkpk.Clone();
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4, 4));
        foreach (var entry in parsed.Entries)
        {
            SeededFnvXorTransform.TransformInPlace(output.AsSpan((int)entry.Offset, (int)entry.Length), entry.IdLow, 0, multiplier, xorConstant);
        }
        SeededFnvXorTransform.TransformInPlace(output.AsSpan(12, (int)(headerSize - 4u)), headerSize, 0, multiplier, xorConstant);
        Encoding.ASCII.GetBytes(customMagic4).CopyTo(output, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), 0xDEADBEEFu);
        return output;
    }

    private static byte[] BuildLanguageSection(IReadOnlyList<(uint Id, string Name)> languages)
    {
        int tableSize = 4 + languages.Count * 8;
        var encoded = new byte[languages.Count][];
        var offsets = new int[languages.Count];
        int cursor = tableSize;
        for (int i = 0; i < languages.Count; i++)
        {
            offsets[i] = cursor;
            encoded[i] = Encoding.Unicode.GetBytes(languages[i].Name);
            cursor += encoded[i].Length + 2;
        }

        cursor = AlignUp(cursor, 4);
        byte[] buf = new byte[cursor];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), (uint)languages.Count);
        for (int i = 0; i < languages.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4 + i * 8, 4), (uint)offsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8 + i * 8, 4), languages[i].Id);
            Buffer.BlockCopy(encoded[i], 0, buf, offsets[i], encoded[i].Length);
        }
        return buf;
    }

    private static byte[] BuildSyntheticWwiseBank(uint bankId, string bankName, uint embeddedMediaId, byte[] embeddedWem)
    {
        byte[] bkhd = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(0, 4), 140u);
        BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(4, 4), bankId);

        byte[] didx = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(0, 4), embeddedMediaId);
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(4, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(8, 4), (uint)embeddedWem.Length);

        byte[] nameBytes = Encoding.UTF8.GetBytes(bankName);
        using var stidMs = new MemoryStream();
        using var sw = new BinaryWriter(stidMs);
        sw.Write(1u); sw.Write(1u); sw.Write(bankId); sw.Write((byte)nameBytes.Length); sw.Write(nameBytes);

        return Concat(MakeWwiseChunk("BKHD", bkhd), MakeWwiseChunk("DIDX", didx), MakeWwiseChunk("DATA", embeddedWem), MakeWwiseChunk("STID", stidMs.ToArray()));
    }

    private static byte[] BuildSyntheticPcm16Wem(int sampleRate, int channels, int frames)
    {
        short[] samples = new short[frames * channels];
        for (int i = 0; i < samples.Length; i++) samples[i] = (short)((i % 32) * 512);
        return WwiseWemParser.BuildPcm16Wav(samples, sampleRate, channels);
    }

    private static byte[] BuildSyntheticSchemaBufferBytes()
    {
        const int nodeHash = 0x4001;
        using var ms = new MemoryStream();
        void WriteI32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); ms.Write(b); }
        void PatchI32(int off, int v) { long s = ms.Position; ms.Position = off; WriteI32(v); ms.Position = s; }
        void Align(int a) { while ((ms.Length & (a - 1)) != 0) ms.WriteByte(0); }
        void WriteCStr(string s) { byte[] u = Encoding.UTF8.GetBytes(s); ms.Write(u, 0, u.Length); ms.WriteByte(0); }

        int pType = (int)ms.Length; WriteI32(0);
        int pRoot = (int)ms.Length; WriteI32(0);
        int pData = (int)ms.Length; WriteI32(0);

        PatchI32(pType, (int)ms.Length);
        WriteI32(1);
        ms.WriteByte((byte)SchemaBufferValueKind.Bean);
        Align(4);
        WriteI32(nodeHash);
        WriteCStr("Entry");
        Align(4);
        WriteI32(1);
        WriteCStr("value");
        ms.WriteByte((byte)SchemaBufferValueKind.Int32);

        Align(4);
        PatchI32(pRoot, (int)ms.Length);
        ms.WriteByte((byte)SchemaBufferValueKind.Map);
        WriteCStr("EntryMap");
        ms.WriteByte((byte)SchemaBufferValueKind.String);
        ms.WriteByte((byte)SchemaBufferValueKind.Bean);
        Align(4);
        WriteI32(nodeHash);

        Align(4);
        PatchI32(pData, (int)ms.Length);
        WriteI32(2);
        for (int z = 0; z < 16; z++) ms.WriteByte(0);
        int k1 = (int)ms.Length; WriteI32(0);
        int v1 = (int)ms.Length; WriteI32(0);
        int k2 = (int)ms.Length; WriteI32(0);
        int v2 = (int)ms.Length; WriteI32(0);

        PatchI32(v1, (int)ms.Length); WriteI32(11);
        PatchI32(v2, (int)ms.Length); WriteI32(22);
        PatchI32(k1, (int)ms.Length); WriteCStr("first");
        PatchI32(k2, (int)ms.Length); WriteCStr("second");
        return ms.ToArray();
    }

    #endregion

    #region Primitive Helpers

    private static byte[] MakeHash(byte start) => Enumerable.Range(start, 16).Select(static i => (byte)i).ToArray();

    private static byte[] CreateSolidRgbaPixels(int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] buf = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            buf[i * 4] = r; buf[i * 4 + 1] = g; buf[i * 4 + 2] = b; buf[i * 4 + 3] = a;
        }
        return buf;
    }

    private static Vector3 Normalize(Vector3 v)
    {
        float len = MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return len > 0 ? new Vector3(v.X / len, v.Y / len, v.Z / len) : new Vector3(0, 0, 1);
    }

    private static int EncodePackedOctahedralNormal10_10_10_2(Vector3 n)
    {
        float l1 = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
        float ox = n.X / l1;
        float oy = n.Y / l1;
        if (n.Z < 0f)
        {
            float fx = (1f - MathF.Abs(oy)) * (ox >= 0f ? 1f : -1f);
            float fy = (1f - MathF.Abs(ox)) * (oy >= 0f ? 1f : -1f);
            ox = fx;
            oy = fy;
        }
        int ix = Math.Clamp((int)MathF.Round(ox * 511f), -511, 511);
        int iy = Math.Clamp((int)MathF.Round(oy * 511f), -511, 511);
        return (ix & 0x3FF) | ((iy & 0x3FF) << 10);
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        Align4(bw, ms);
    }

    private static void Align4(BinaryWriter bw, MemoryStream ms)
    {
        while ((ms.Position & 3) != 0) bw.Write((byte)0);
    }

    private static void WriteAABB(BinaryWriter bw, Vector3 center, Vector3 extent)
    {
        bw.Write(center.X); bw.Write(center.Y); bw.Write(center.Z);
        bw.Write(extent.X); bw.Write(extent.Y); bw.Write(extent.Z);
    }

    private static void WriteEmptyCompressedMesh(BinaryWriter bw, MemoryStream ms)
    {
        void PF() { bw.Write(0u); bw.Write(0f); bw.Write(0f); bw.Write(0); bw.Write((byte)0); Align4(bw, ms); }
        void PI() { bw.Write(0u); bw.Write(0); bw.Write((byte)0); Align4(bw, ms); }
        PF(); PF(); PF(); PF(); PI(); PI(); PI(); PF(); PI(); PI();
        bw.Write(0u);
    }

    private static void WriteU16BE(Stream dst, ushort val) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, val); dst.Write(b); }
    private static void WriteU32BE(Stream dst, uint val) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, val); dst.Write(b); }
    private static int AlignUp(int v, int a) => (v + a - 1) & ~(a - 1);

    private static byte[] MakeWwiseChunk(string fourCc, byte[] payload)
    {
        byte[] r = new byte[8 + payload.Length];
        Encoding.ASCII.GetBytes(fourCc).CopyTo(r, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, r, 8, payload.Length);
        return r;
    }

    private static byte[] Concat(params byte[][] arrays)
    {
        int total = 0;
        for (int i = 0; i < arrays.Length; i++) total += arrays[i].Length;
        byte[] result = new byte[total];
        int offset = 0;
        for (int i = 0; i < arrays.Length; i++)
        {
            Buffer.BlockCopy(arrays[i], 0, result, offset, arrays[i].Length);
            offset += arrays[i].Length;
        }
        return result;
    }

    private static byte[] ReadAllBytes(Stream s)
    {
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private sealed class TypeTreeBuilder
    {
        private readonly List<TypeTreeNode> _nodes = [];
        public void Add(int level, string type, string name, int byteSize, bool align = false, int typeFlags = 0)
            => _nodes.Add(new TypeTreeNode { m_Version = 1, m_Level = level, m_Type = type, m_Name = name, m_ByteSize = byteSize, m_Index = _nodes.Count, m_TypeFlags = typeFlags, m_MetaFlag = align ? 0x4000 : 0 });
        public void AddString(int level, string name) { Add(level, "string", name, -1); Add(level + 1, "Array", "Array", -1, align: true, typeFlags: 1); Add(level + 2, "int", "size", 4); Add(level + 2, "char", "data", 1); }
        public void AddTypelessData(int level, string name, bool align = false) { Add(level, "TypelessData", name, -1, align: align, typeFlags: 1); Add(level + 1, "int", "size", 4); Add(level + 1, "UInt8", "data", 1); }
        public void AddVector(int level, string name, Action<int> addElement, bool alignArray = false) { Add(level, "vector", name, -1); Add(level + 1, "Array", "Array", -1, align: alignArray, typeFlags: 1); Add(level + 2, "int", "size", 4); addElement(level + 2); }
        public void AddMap(int level, string name, Action<int> addKey, Action<int> addValue) { Add(level, "map", name, -1); Add(level + 1, "Array", "Array", -1, typeFlags: 1); Add(level + 2, "int", "size", 4); Add(level + 2, "pair", "data", -1); addKey(level + 3); addValue(level + 3); }
        public void AddPPtr(int level, string type, string name) { Add(level, type, name, 12); Add(level + 1, "int", "m_FileID", 4); Add(level + 1, "SInt64", "m_PathID", 8); }
        public void AddAssetInfo(int level, string name) { Add(level, "AssetInfo", name, 20); Add(level + 1, "int", "preloadIndex", 4); Add(level + 1, "int", "preloadSize", 4); AddPPtr(level + 1, "PPtr<Object>", "asset"); }
        public void AddVector3(int level, string name) { Add(level, "Vector3f", name, 12); Add(level + 1, "float", "x", 4); Add(level + 1, "float", "y", 4); Add(level + 1, "float", "z", 4); }
        public void AddVector4(int level, string name) { Add(level, "float4", name, 16); Add(level + 1, "float", "x", 4); Add(level + 1, "float", "y", 4); Add(level + 1, "float", "z", 4); Add(level + 1, "float", "w", 4); }
        public void AddMatrix4x4(int level, string name) { Add(level, "Matrix4x4f", name, 64); for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) Add(level + 1, "float", $"e{r}{c}", 4); }
        public void AddAABB(int level, string name) { Add(level, "AABB", name, 24); AddVector3(level + 1, "m_Center"); AddVector3(level + 1, "m_Extent"); }
        public void AddHash128(int level, string name) { Add(level, "Hash128", name, 16); for (int i = 0; i < 16; i++) Add(level + 1, "UInt8", $"bytes[{i}]", 1); }
        public void AddStreamingInfo(int level, string name) { Add(level, "StreamingInfo", name, -1); Add(level + 1, "UInt64", "offset", 8); Add(level + 1, "unsigned int", "size", 4); AddString(level + 1, "path"); }
        public void AddCompressedMesh(int level, string name)
        {
            Add(level, "CompressedMesh", name, -1);
            AddPF(level + 1, "m_Vertices"); AddPF(level + 1, "m_UV"); AddPF(level + 1, "m_Normals"); AddPF(level + 1, "m_Tangents");
            AddPI(level + 1, "m_Weights"); AddPI(level + 1, "m_NormalSigns"); AddPI(level + 1, "m_TangentSigns");
            AddPF(level + 1, "m_FloatColors"); AddPI(level + 1, "m_BoneIndices"); AddPI(level + 1, "m_Triangles");
            Add(level + 1, "unsigned int", "m_UVInfo", 4);
        }
        private void AddPF(int level, string name) { Add(level, "PackedBitVector", name, -1); Add(level + 1, "unsigned int", "m_NumItems", 4); Add(level + 1, "float", "m_Range", 4); Add(level + 1, "float", "m_Start", 4); AddVector(level + 1, "m_Data", l => Add(l, "UInt8", "data", 1), alignArray: true); Add(level + 1, "UInt8", "m_BitSize", 1, align: true); }
        private void AddPI(int level, string name) { Add(level, "PackedBitVector", name, -1); Add(level + 1, "unsigned int", "m_NumItems", 4); AddVector(level + 1, "m_Data", l => Add(l, "UInt8", "data", 1), alignArray: true); Add(level + 1, "UInt8", "m_BitSize", 1, align: true); }
        public TypeTree Build() => new() { m_Nodes = _nodes };
    }

    #endregion
}
