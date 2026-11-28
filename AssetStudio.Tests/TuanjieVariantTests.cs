#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Scripting.V1;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class TuanjieVariantTests
    {
        [Theory]
        [InlineData("2022.3.2t1", EngineVariant.Tuanjie)]
        [InlineData("2022.3.2t3", EngineVariant.Tuanjie)]
        [InlineData("2022.3.48t13", EngineVariant.Tuanjie)]
        [InlineData("2022.3.61t5 (Tuanjie 1.4.0)", EngineVariant.Tuanjie)]
        [InlineData("2022.3.62t1b1", EngineVariant.Tuanjie)]
        [InlineData("2022.3.62t1b7", EngineVariant.Tuanjie)]
        [InlineData("2022.3.62t19", EngineVariant.Tuanjie)]
        [InlineData("2022.3.62t19\n2", EngineVariant.Tuanjie)]
        [InlineData("2022.3.62t19_b9304aec7924", EngineVariant.Tuanjie)]
        [InlineData("2022.3.42f1", EngineVariant.Unity)]
        [InlineData("2022.3.62f3c1", EngineVariant.Unity)]
        [InlineData("6000.5.10f1", EngineVariant.Unity)]
        [InlineData("7000.0.1f1", EngineVariant.Unknown)]
        [InlineData("0.0.0", EngineVariant.Unknown)]
        [InlineData("invalid", EngineVariant.Unknown)]
        public void TuanjieDetector_DistinguishesTuanjieFromUnityAndUnknown(string version, EngineVariant expected)
        {
            Assert.Equal(expected, TuanjieDetector.DetectVariant(version));
        }

        [Fact]
        public void Tuanjie_SerializedFileFormat22_ReadsExactBytesAndExportsTextAsset()
        {
            var bytes = BuildTuanjieSerializedTextAsset("2022.3.48t13", [(501L, "tuanjie_doc", "hello from tuanjie")]);

            using var ms = new MemoryStream(bytes);
            using var reader = new FileReader("tuanjie_sample.assets", ms);
            var sf = new SerializedFile(reader, new AssetsManager());

            Assert.Equal(EngineVariant.Tuanjie, sf.EngineVariant);
            Assert.True(sf.IsTuanjie);
            Assert.Equal("2022.3.48t13", sf.unityVersion);
            Assert.Equal(2022, sf.version[0]);
            Assert.Equal(3, sf.version[1]);
            Assert.Equal(48, sf.version[2]);

            var objReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
            objReader.Reset();
            var text = Assert.IsType<TextAsset>(AssetsManager.CreateObjectFromReader(objReader));
            Assert.Equal(sf.m_Objects[0].byteSize, objReader.Position - sf.m_Objects[0].byteStart);
            Assert.Equal("tuanjie_doc", text.m_Name);
            Assert.Equal("hello from tuanjie", Encoding.UTF8.GetString(text.m_Script));
        }

        [Fact]
        public void Tuanjie_UnityFsLz4Bundle_DetectsVariantAndLoadsThroughAssetsManager()
        {
            var sfBytes = BuildTuanjieSerializedTextAsset("2022.3.2t1", [(700L, "bundle_note", "tuanjie bundle ok")]);
            var bundleBytes = BuildUnityFsV6Bundle("2022.3.2t1", "CAB-tuanjie01", sfBytes, CompressionType.Lz4);

            using (var ms = new MemoryStream(bundleBytes))
            using (var reader = new FileReader("tuanjie.bundle", ms))
            using (var bundle = new BundleFile(reader))
            {
                Assert.True(bundle.IsTuanjie);
                Assert.Equal(EngineVariant.Tuanjie, bundle.EngineVariant);
                Assert.Single(bundle.fileList);
            }

            var tempDir = Directory.CreateTempSubdirectory("as_tuanjie_");
            try
            {
                var path = Path.Combine(tempDir.FullName, "tuanjie.bundle");
                File.WriteAllBytes(path, bundleBytes);

                using var am = new AssetsManager();
                am.LoadFiles(path);
                var sf = Assert.Single(am.assetsFileList);
                Assert.True(sf.IsTuanjie);
                var text = Assert.Single(sf.Objects.OfType<TextAsset>());
                Assert.Equal("tuanjie bundle ok", Encoding.UTF8.GetString(text.m_Script));
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void Tuanjie_UnityCnEncryptionFlags_ThrowExplicitDiagnosticInsteadOfCrypticError()
        {
            var sfBytes = BuildTuanjieSerializedTextAsset("2022.3.48t13", [(1L, "enc", "secret")]);

            // 1) Archive flag 0x400 (UnityCN blocks-info encryption)
            var encArchiveBundle = BuildUnityFsV6Bundle("2022.3.48t13", "CAB-enc1", sfBytes, CompressionType.None, extraArchiveFlags: (ArchiveFlags)0x400);
            using (var ms = new MemoryStream(encArchiveBundle))
            using (var reader = new FileReader("unitycn_archive.bundle", ms))
            {
                var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
                Assert.Contains("Tuanjie/UnityCN", ex.Message, StringComparison.Ordinal);
            }

            // 2) StorageBlock flag 0x100 (UnityCN per-block encryption)
            var encBlockBundle = BuildUnityFsV6Bundle("2022.3.48t13", "CAB-enc2", sfBytes, CompressionType.None, extraBlockFlags: (StorageBlockFlags)0x100);
            using (var ms = new MemoryStream(encBlockBundle))
            using (var reader = new FileReader("unitycn_block.bundle", ms))
            {
                var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
                Assert.Contains("Tuanjie/UnityCN", ex.Message, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void TuanjieAssetAdapter_IsIsolatedFromStandardUnityAndRoutesUnambiguously()
        {
            var tuanjieSf = BuildTuanjieSerializedTextAsset("2022.3.48t13", [(88L, "tj_script", "tuanjie payload")]);
            var tuanjieBundle = BuildUnityFsV6Bundle("2022.3.48t13", "CAB-tj", tuanjieSf, CompressionType.Lz4);
            var standardUnitySf = SyntheticSerializedFile.BuildTextAssets([(99L, "std_script", "unity payload")], out _);

            var tempDir = Directory.CreateTempSubdirectory("as_tuanjie_api_");
            try
            {
                var tuanjieSfPath = Path.Combine(tempDir.FullName, "tj.assets");
                var tuanjieBundlePath = Path.Combine(tempDir.FullName, "tj.bundle");
                var unityPath = Path.Combine(tempDir.FullName, "unity.assets");
                File.WriteAllBytes(tuanjieSfPath, tuanjieSf);
                File.WriteAllBytes(tuanjieBundlePath, tuanjieBundle);
                File.WriteAllBytes(unityPath, standardUnitySf);

                // Default AssetSource.Open uses AssetSource.Unity only -> must reject Tuanjie cleanly
                Assert.Throws<NotSupportedException>(() => AssetSource.Open(tuanjieSfPath));
                Assert.Throws<NotSupportedException>(() => AssetSource.Open(tuanjieBundlePath));

                // Explicit TuanjieAssetAdapter opens both Tuanjie SerializedFile and UnityFS bundle cleanly
                using (var doc = AssetSource.Open(tuanjieBundlePath, [TuanjieAssetAdapter.Instance]))
                {
                    var asset = Assert.Single(doc.List());
                    Assert.Equal("2022.3.48t13", asset.UnityVersion);
                    using var outStream = new MemoryStream();
                    doc.Export(asset.Id, AssetExportFormat.TextAssetContent, outStream);
                    Assert.Equal("tuanjie payload", Encoding.UTF8.GetString(outStream.ToArray()));
                }

                // Standard Unity input is never matched by TuanjieAssetAdapter -> unambiguous when both are passed
                using (var doc = AssetSource.Open(unityPath, [AssetSource.Unity, TuanjieAssetAdapter.Instance]))
                {
                    var asset = Assert.Single(doc.List());
                    Assert.Equal("2022.3.20f1", asset.UnityVersion);
                }

                // Capability flags explicitly document verified vs experimental features
                Assert.True(TuanjieDetector.CurrentCapabilities.SerializedFileFormat22Read);
                Assert.False(TuanjieDetector.CurrentCapabilities.UnityCnEncryptedBlocksSupported);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("lz4/fixture")]
        [InlineData("raw-notypetree/fixture")]
        public void Tuanjie_RealEditor1112Fixture_LoadsDeserializesAndExportsAllAssetTypes(string relativeFixturePath)
        {
            string fixturePath = Path.Combine(
                SyntheticSerializedFile.LocateRepositoryRoot(),
                "AssetStudio.Tests", "Fixtures", "Tuanjie", "2022.3.62t19",
                relativeFixturePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fixturePath), $"Real Tuanjie fixture missing: {fixturePath}");

            using var am = new AssetsManager();
            am.LoadFiles(fixturePath);
            var sf = Assert.Single(am.assetsFileList);

            Assert.Equal(EngineVariant.Tuanjie, sf.EngineVariant);
            Assert.True(sf.IsTuanjie);
            Assert.Equal(sf.m_Objects.Count, sf.Objects.Count);

            var gameObjects = sf.Objects.OfType<GameObject>().ToList();
            Assert.Contains(gameObjects, g => g.m_Name == "FixtureRoot" && g.m_IsActive && g.m_Components.Length == 5);
            Assert.Contains(gameObjects, g => g.m_Name == "child" && g.m_IsActive);
            Assert.Contains(gameObjects, g => g.m_Name == "bone0" && g.m_IsActive);
            Assert.Contains(gameObjects, g => g.m_Name == "bone1" && g.m_IsActive);

            var grid = Assert.Single(sf.Objects.OfType<Mesh>(), m => m.m_Name == "fixture_grid");
            Assert.Equal(25, grid.m_VertexCount);
            Assert.Equal(2, grid.m_SubMeshes.Length);

            var skinned = Assert.Single(sf.Objects.OfType<Mesh>(), m => m.m_Name == "fixture_skinned");
            Assert.Equal(9, skinned.m_VertexCount);
            Assert.Equal(2, skinned.m_SubMeshes.Length);

            var rgba = Assert.Single(sf.Objects.OfType<Texture2D>(), t => t.m_Name == "tex_rgba32");
            Assert.Equal(64, rgba.m_Width);
            Assert.Equal(64, rgba.m_Height);
            Assert.Equal(TextureFormat.RGBA32, rgba.m_TextureFormat);
            Assert.Equal(16384, rgba.image_data.Size);
            var conv = new Texture2DConverter(rgba);
            var bgra = new byte[64 * 64 * 4];
            Assert.True(conv.DecodeTexture2D(bgra));
            Assert.Contains(bgra, b => b != 0);

            var dxt1 = Assert.Single(sf.Objects.OfType<Texture2D>(), t => t.m_Name == "tex_dxt1");
            Assert.Equal(TextureFormat.DXT1, dxt1.m_TextureFormat);
            var dxt5 = Assert.Single(sf.Objects.OfType<Texture2D>(), t => t.m_Name == "tex_dxt5");
            Assert.Equal(TextureFormat.DXT5, dxt5.m_TextureFormat);
            var bc7 = Assert.Single(sf.Objects.OfType<Texture2D>(), t => t.m_Name == "tex_bc7");
            Assert.Equal(TextureFormat.BC7, bc7.m_TextureFormat);

            var texArray = Assert.Single(sf.Objects.OfType<Texture2DArray>());
            Assert.Equal("tex_array", texArray.m_Name);
            Assert.Equal(32, texArray.m_Width);
            Assert.Equal(32, texArray.m_Height);
            Assert.Equal(3, texArray.m_Depth);
            Assert.Equal(TextureFormat.RGBA32, texArray.m_TextureFormat);
            Assert.Equal(12288, texArray.image_data.Size);
            Assert.False(texArray.IsTruncated);

            var cubeObj = Assert.Single(sf.Objects, o => o.type == ClassIDType.Cubemap);
            Assert.Equal(ClassIDType.Cubemap, cubeObj.type);
            using (var bundleFs = File.OpenRead(fixturePath))
            using (var bundleFr = new FileReader(fixturePath, bundleFs))
            using (var bf = new BundleFile(bundleFr))
            {
                var cab = Assert.Single(bf.fileList, f => !f.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) && !f.path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase));
                using var cabReader = new FileReader(cab.path, cab.stream);
                var rawSf = new SerializedFile(cabReader, new AssetsManager());
                var cubeInfo = Assert.Single(rawSf.m_Objects, o => ClassIDTypeHelper.FromClassId(o.classID) == ClassIDType.Cubemap);
                var cubeReader = new ObjectReader(rawSf.reader, rawSf, cubeInfo);
                cubeReader.Reset();
                var cubemap = new Cubemap(cubeReader);
                Assert.Equal("tex_cube", cubemap.m_Name);
                Assert.Equal(32, cubemap.Image.m_Width);
                Assert.Equal(24576, cubemap.Image.image_data.Size);
            }

            var mr = Assert.Single(sf.Objects.OfType<MeshRenderer>());
            Assert.Equal(2, mr.m_Materials.Length);
            Assert.False(mr.IsTruncated);
            Assert.False(mr.UsedTypeTreeFallback);

            var smr = Assert.Single(sf.Objects.OfType<SkinnedMeshRenderer>());
            Assert.Single(smr.m_Materials);
            Assert.Equal(2, smr.m_Bones.Length);
            Assert.Equal(skinned.m_PathID, smr.m_Mesh.m_PathID);
            Assert.False(smr.IsTruncated);
            Assert.False(smr.UsedTypeTreeFallback);

            var clip = Assert.Single(sf.Objects.OfType<AnimationClip>());
            Assert.Equal("fixture_move", clip.m_Name);
            Assert.Equal(60f, clip.m_SampleRate);
            Assert.NotNull(clip.m_ClipBindingConstant);
            Assert.NotEmpty(clip.m_ClipBindingConstant!.genericBindings);

            var animator = Assert.Single(sf.Objects.OfType<Animator>());
            Assert.True(animator.m_HasTransformHierarchy);

            var controller = Assert.Single(sf.Objects.OfType<AnimatorController>());
            Assert.Equal("fixture_ctrl", controller.m_Name);
            Assert.Single(controller.m_AnimationClips);

            var shaders = sf.Objects.OfType<Shader>().ToList();
            Assert.Equal(2, shaders.Count);
            Assert.Contains(shaders, s => s.m_ParsedForm?.m_Name == "Standard");
            Assert.Contains(shaders, s => s.m_ParsedForm?.m_Name == "Fixture/Unlit");

            var notes = Assert.Single(sf.Objects.OfType<TextAsset>(), t => t.m_Name == "notes");
            Assert.Contains("Fixture text asset", Encoding.UTF8.GetString(notes.m_Script), StringComparison.Ordinal);

            var font = Assert.Single(sf.Objects.OfType<Font>());
            Assert.Equal("fixture_font", font.m_Name);
            Assert.NotNull(font.m_FontData);
            Assert.Equal(299152, font.m_FontData!.Length);

            // Scripting V1 opt-in isolation check on real Tuanjie bundle
            Assert.Throws<NotSupportedException>(() => AssetSource.Open(fixturePath));
            using var doc = AssetSource.Open(fixturePath, [TuanjieAssetAdapter.Instance]);
            var notesItem = Assert.Single(doc.List(), a => a.ClassId == (int)ClassIDType.TextAsset && a.Id.PathId == notes.m_PathID);
            using var exportMs = new MemoryStream();
            doc.Export(notesItem.Id, AssetExportFormat.TextAssetContent, exportMs);
            Assert.Contains("Fixture text asset", Encoding.UTF8.GetString(exportMs.ToArray()), StringComparison.Ordinal);
        }

        [Fact]
        public void Tuanjie_RealEnableProtectionBundle_ReportsExplicitUnityCnEncryptionDiagnostic()
        {
            string fixturePath = Path.Combine(
                SyntheticSerializedFile.LocateRepositoryRoot(),
                "AssetStudio.Tests", "Fixtures", "Tuanjie", "2022.3.62t19", "protected", "fixture");
            Assert.True(File.Exists(fixturePath), $"Real Tuanjie protected fixture missing: {fixturePath}");

            using var fs = File.OpenRead(fixturePath);
            using var reader = new FileReader(fixturePath, fs);
            var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
            Assert.Contains("Tuanjie/UnityCN encryption flags (0x643)", ex.Message, StringComparison.Ordinal);
        }

        private static byte[] BuildTuanjieSerializedTextAsset(string tuanjieVersion, (long PathId, string Name, string Script)[] assets)
        {
            const int headerSize = 48;
            var blobs = assets.Select(a =>
            {
                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms, Encoding.UTF8);
                WriteAligned(bw, ms, Encoding.UTF8.GetBytes(a.Name));
                WriteAligned(bw, ms, Encoding.UTF8.GetBytes(a.Script));
                bw.Flush();
                return ms.ToArray();
            }).ToArray();

            using var fileMs = new MemoryStream();
            using var w = new BinaryWriter(fileMs, Encoding.UTF8);
            w.Write(new byte[headerSize]);
            w.Write(Encoding.ASCII.GetBytes(tuanjieVersion + "\0"));
            w.Write((int)BuildTarget.StandaloneWindows64);
            w.Write(false); // stripped TypeTree
            w.Write(1); // typeCount
            w.Write((int)ClassIDType.TextAsset);
            w.Write(false);
            w.Write((short)-1);
            w.Write(new byte[16]);
            w.Write(blobs.Length);
            long start = 0;
            for (int i = 0; i < blobs.Length; i++)
            {
                while (fileMs.Position % 4 != 0) w.Write((byte)0);
                w.Write(assets[i].PathId);
                w.Write(start);
                w.Write((uint)blobs[i].Length);
                w.Write(0);
                start += (blobs[i].Length + 7) & ~7;
            }
            w.Write(0); // scriptTypes
            w.Write(0); // externals
            w.Write(0); // refTypes
            w.Write((byte)0); // userInfo
            uint metadataSize = (uint)(fileMs.Position - headerSize);
            while (fileMs.Position % 16 != 0) w.Write((byte)0);
            long dataOffset = fileMs.Position;
            foreach (var blob in blobs)
            {
                w.Write(blob);
                while ((fileMs.Position - dataOffset) % 8 != 0) w.Write((byte)0);
            }
            w.Flush();
            var bytes = fileMs.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
            return bytes;

            static void WriteAligned(BinaryWriter writer, MemoryStream stream, byte[] value)
            {
                writer.Write(value.Length);
                writer.Write(value);
                while (stream.Position % 4 != 0) writer.Write((byte)0);
            }
        }

        private static byte[] BuildUnityFsV6Bundle(
            string unityRevision,
            string entryPath,
            byte[] payload,
            CompressionType blockCompression,
            ArchiveFlags extraArchiveFlags = 0,
            StorageBlockFlags extraBlockFlags = 0)
        {
            byte[] blockBytes;
            if (blockCompression == CompressionType.Lz4)
            {
                var tmp = new byte[LZ4Codec.MaximumOutputSize(payload.Length)];
                int len = LZ4Codec.Encode(payload, 0, payload.Length, tmp, 0, tmp.Length);
                blockBytes = tmp.AsSpan(0, len).ToArray();
            }
            else
            {
                blockBytes = payload;
            }

            byte[] blocksInfo;
            using (var bi = new MemoryStream())
            {
                bi.Write(new byte[16]); // hash
                WriteInt32BE(bi, 1); // 1 block
                WriteUInt32BE(bi, (uint)payload.Length);
                WriteUInt32BE(bi, (uint)blockBytes.Length);
                WriteUInt16BE(bi, (ushort)((ushort)blockCompression | (ushort)extraBlockFlags));
                WriteInt32BE(bi, 1); // 1 node
                WriteInt64BE(bi, 0);
                WriteInt64BE(bi, payload.Length);
                WriteUInt32BE(bi, 4);
                bi.Write(Encoding.UTF8.GetBytes(entryPath));
                bi.WriteByte(0);
                blocksInfo = bi.ToArray();
            }

            using var ms = new MemoryStream();
            ms.Write("UnityFS\0"u8);
            WriteUInt32BE(ms, 6);
            ms.Write("5.x.x\0"u8);
            ms.Write(Encoding.ASCII.GetBytes(unityRevision + "\0"));
            long sizePos = ms.Position;
            WriteInt64BE(ms, 0);
            WriteUInt32BE(ms, (uint)blocksInfo.Length);
            WriteUInt32BE(ms, (uint)blocksInfo.Length);
            WriteUInt32BE(ms, (uint)(ArchiveFlags.BlocksAndDirectoryInfoCombined | extraArchiveFlags));
            ms.Write(blocksInfo);
            ms.Write(blockBytes);
            var bytes = ms.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan((int)sizePos, 8), bytes.Length);
            return bytes;
        }

        private static void WriteUInt16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        private static void WriteInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
        private static void WriteUInt32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        private static void WriteInt64BE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }
    }
}
