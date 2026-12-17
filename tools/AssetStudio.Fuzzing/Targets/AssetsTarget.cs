using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.Fuzzing.Engine;
using AssetStudio.Fuzzing.Formats;
using AssetStudio.Scripting;
using Smolv;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// Per-class object parsers and media decoders: Texture2D (+ native/managed decoders), Mesh, AudioClip / FSB5 /
    /// RIFF / OggS, VideoClip, Shader (+ SMOL-V / SPIR-V), Sprite, Material, AnimationClip and IL2CPP metadata.
    /// Input layout ("ASF1" envelope):
    ///   [0..4) "ASF1"  [4..6) u16 LE class id  [6] platform index  [7] unity-version length  [8..8+n) version  [..] payload
    /// Class ids >= 0xFF00 select raw decoders (0xFF01 FSB5/audio, 0xFF02 SMOL-V, 0xFF03 IL2CPP metadata,
    /// 0xFF04 SPIR-V, 0xFF05 TextAsset binary detection, 0xFF06 FMOD bank).
    /// </summary>
    public sealed class AssetsTarget : IFuzzTarget
    {
        public const ushort RawAudio = 0xFF01;
        public const ushort RawSmolv = 0xFF02;
        public const ushort RawIl2CppMetadata = 0xFF03;
        public const ushort RawSpirv = 0xFF04;
        public const ushort RawTextAsset = 0xFF05;
        public const ushort RawFmodBank = 0xFF06;

        private static readonly int[] PlatformTable =
        {
            (int)BuildTarget.StandaloneWindows64, (int)BuildTarget.Android, (int)BuildTarget.iOS, (int)BuildTarget.Switch,
            (int)BuildTarget.PS4, (int)BuildTarget.WebGL, (int)BuildTarget.XboxOne, (int)BuildTarget.StandaloneOSX
        };

        public string Name => "assets";
        public string Description => "Texture2D/Mesh/AudioClip/FSB5/VideoClip/Shader/SMOL-V/SPIR-V/Sprite/IL2CPP metadata decoders";

        public MutationHints Hints { get; } = new()
        {
            ProtectedPrefix = 8,
            PreferBigEndian = false,
            MaxInputBytes = 256 * 1024,
            Dictionary = Dictionaries.Assets
        };

        public static byte[] Envelope(int classId, string unityVersion, ReadOnlySpan<byte> payload, int platformIndex = 0)
        {
            var version = Encoding.ASCII.GetBytes(unityVersion);
            var result = new byte[8 + version.Length + payload.Length];
            "ASF1"u8.CopyTo(result);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4), (ushort)classId);
            result[6] = (byte)platformIndex;
            result[7] = (byte)version.Length;
            version.CopyTo(result, 8);
            payload.CopyTo(result.AsSpan(8 + version.Length));
            return result;
        }

        public IEnumerable<NamedSeed> BuiltinSeeds()
        {
            yield return new NamedSeed("raw_fsb5_pcm16_loop", Envelope(RawAudio, "", SeedFactory.Fsb5Pcm16()));
            yield return new NamedSeed("raw_smolv", Envelope(RawSmolv, "", SeedFactory.Smolv()));
            yield return new NamedSeed("raw_spirv", Envelope(RawSpirv, "", SeedFactory.SpirV()));
            yield return new NamedSeed("raw_il2cpp_metadata_v29", Envelope(RawIl2CppMetadata, "", SeedFactory.Il2CppMetadata(29)));
            yield return new NamedSeed("raw_il2cpp_metadata_v31", Envelope(RawIl2CppMetadata, "", SeedFactory.Il2CppMetadata(31)));
            yield return new NamedSeed("raw_riff_wav", Envelope(RawTextAsset, "", SeedFactory.RiffWav()));
            yield return new NamedSeed("raw_oggs_vorbis", Envelope(RawTextAsset, "", SeedFactory.OggPage()));
            yield return new NamedSeed("textasset_2022_3", Envelope((int)ClassIDType.TextAsset, "2022.3.20f1", SeedFactory.TextAssetPayload("Doc", "{\"k\":1}")));
            yield return new NamedSeed("texture2d_2019_4_rgba32", Envelope((int)ClassIDType.Texture2D, "2019.4.40f1", Texture2DPayload2019(4, 4, 4)));
            yield return new NamedSeed("texture2d_2019_4_dxt1", Envelope((int)ClassIDType.Texture2D, "2019.4.40f1", Texture2DPayload2019(8, 8, 10)));
            yield return new NamedSeed("texture2d_2019_4_etc2_switch", Envelope((int)ClassIDType.Texture2D, "2019.4.40f1", Texture2DPayload2019(8, 8, 45), platformIndex: 3));
            yield return new NamedSeed("audioclip_2019_4_inline_fsb5", Envelope((int)ClassIDType.AudioClip, "2019.4.40f1", AudioClipPayload2019(SeedFactory.Fsb5Pcm16())));
        }

        public byte[] Generate(FuzzRng rng)
        {
            switch (rng.Next(6))
            {
                case 0: return Envelope(RawAudio, "", SeedFactory.Fsb5Pcm16(rng.Next(1, 200), rng.NextBool()));
                case 1:
                    {
                        int fmt = rng.Pick(new[] { 1, 3, 4, 5, 7, 10, 12, 13, 17, 20, 25, 28, 29, 34, 41, 45, 47, 48, 54, 63, 64, 999 });
                        int w = rng.Pick(new[] { 0, 1, 3, 4, 8, 17, 64, 4096, 65536, -1 });
                        int h = rng.Pick(new[] { 0, 1, 4, 8, 31, 64, 4096, -1 });
                        return Envelope((int)ClassIDType.Texture2D, rng.Pick(new[] { "2019.4.40f1", "2022.3.20f1", "6000.0.30f1", "5.6.7f1" }), Texture2DPayload2019(w, h, fmt), rng.Next(PlatformTable.Length));
                    }
                case 2: return Envelope((int)ClassIDType.AudioClip, "2019.4.40f1", AudioClipPayload2019(SeedFactory.Fsb5Pcm16(rng.Next(1, 64))));
                case 3: return Envelope(RawIl2CppMetadata, "", SeedFactory.Il2CppMetadata(rng.Pick(new[] { 24, 27, 29, 31, 39, 0 })));
                case 4:
                    {
                        var payload = SeedFactory.RandomPayload(rng, false);
                        return Envelope(rng.Pick(SeedFactory.InterestingClassIds), SeedFactory.RandomUnityVersion(rng), payload, rng.Next(PlatformTable.Length));
                    }
                default: return Envelope(rng.NextBool() ? RawSmolv : RawSpirv, "", rng.NextBool() ? SeedFactory.Smolv() : SeedFactory.SpirV());
            }
        }

        public string Execute(byte[] data, FuzzContext context)
        {
            var fb = new Feedback();
            if (data.Length < 8 || !data.AsSpan(0, 4).SequenceEqual("ASF1"u8))
            {
                // Not an envelope: treat the whole input as an IL2CPP metadata / SMOL-V / audio blob for robustness.
                fb.Add("raw");
                RunRaw(RawAudio, data, context, fb);
                RunRaw(RawSmolv, data, context, fb);
                return fb.ToString();
            }

            ushort classId = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
            int platform = PlatformTable[data[6] % PlatformTable.Length];
            int versionLength = Math.Min(data[7], data.Length - 8);
            string unityVersion = Encoding.ASCII.GetString(data, 8, versionLength);
            var payload = data.AsSpan(8 + versionLength).ToArray();

            if (classId >= 0xFF00)
            {
                fb.Add("raw" + classId.ToString("X4"));
                RunRaw(classId, payload, context, fb);
                return fb.ToString();
            }

            fb.Add($"class{classId}");
            int format = FormatForVersion(unityVersion);
            var sfBytes = SerializedFileBuilder.Build(new SfSpec
            {
                Version = format,
                UnityVersion = unityVersion,
                Platform = platform,
                EnableTypeTree = false,
                Types = { new SfType { ClassId = classId } },
                Objects = { new SfObject(1, 0, payload) }
            });
            using var ms = new MemoryStream(sfBytes, writable: false);
            using var reader = new FileReader("asset.assets", ms);
            reader.Position = 0;
            var sf = new SerializedFile(reader, context.Manager);
            foreach (var info in sf.m_Objects)
            {
                var objectReader = new ObjectReader(sf.reader, sf, info);
                objectReader.Reset();
                var obj = AssetsManager.CreateObjectFromReader(objectReader);
                fb.Add(obj.GetType().Name);
                AssetDeepProcessor.Process(obj, context, fb);
            }
            return fb.ToString();
        }

        private static int FormatForVersion(string unityVersion)
        {
            int dot = unityVersion.IndexOf('.');
            if (dot > 0 && int.TryParse(unityVersion.AsSpan(0, dot), out int major))
            {
                return major switch
                {
                    < 5 => 9,
                    5 => 15,
                    < 2019 => 17,
                    2019 => 21,
                    _ => 22
                };
            }
            return 22;
        }

        private static void RunRaw(ushort kind, byte[] payload, FuzzContext context, Feedback fb)
        {
            switch (kind)
            {
                case RawAudio:
                    Fz.Controlled(() => { UnityAudioDecoder.DetectFsb5Codec(payload); }, fb, "fsb5codec");
                    Fz.Controlled(() => { UnityAudioDecoder.TryDecode(payload, 0, out _, out _); }, fb, "audiodecode");
                    Fz.Controlled(() => { UnityAudioDecoder.ConvertToWav(payload); }, fb, "towav");
                    break;
                case RawSmolv:
                    Fz.Controlled(() => { SmolvDecoder.GetDecodedBufferSize(payload); }, fb, "smolvsize");
                    Fz.Controlled(() => { SmolvDecoder.Decode(payload); }, fb, "smolv");
                    Fz.Controlled(() =>
                    {
                        using var outStream = new MemoryStream();
                        SmolvDecoder.Decode(payload, outStream);
                    }, fb, "smolvstream");
                    break;
                case RawIl2CppMetadata:
                    {
                        string path = context.WriteScratch("global-metadata.dat", payload);
                        Fz.Controlled(() => { new Il2CppMetadataReader().InspectMetadata(path); }, fb, "il2cpp");
                        Fz.Controlled(() => { new Il2CppMetadataReader().TryExtractType(path, new ScriptLookupRequest { ClassName = "Hero", Namespace = "Game", AssemblyName = "Assembly-CSharp" }, out _); }, fb, "il2cpptype");
                        break;
                    }
                case RawSpirv:
                    Fz.Controlled(() => { SpirVShaderConverter.Convert(payload); }, fb, "spirv");
                    break;
                case RawTextAsset:
                    Fz.Controlled(() => { TextAssetBinaryFormatDetector.Detect(payload, "fuzz.bytes", null, inspectArchiveEntries: true); }, fb, "textfmt");
                    break;
                case RawFmodBank:
                    Fz.Controlled(() => { FmodBankParser.Parse(payload); }, fb, "fmodbank");
                    break;
                default:
                    fb.Add("unknown-raw");
                    break;
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Synthetic object payloads (Unity 2019.4 layouts).
        // ------------------------------------------------------------------------------------------------

        /// <summary>Texture2D for Unity 2019.4 with inline image data.</summary>
        public static byte[] Texture2DPayload2019(int width, int height, int format)
        {
            var w = new BinWriter(false);
            w.AlignedString("FuzzTexture");
            w.I32(0);                       // m_ForcedFallbackFormat
            w.U8(0).Align(4);               // m_DownscaleFallback
            w.I32(width).I32(height);
            int pixels = Math.Clamp(width, 0, 64) * Math.Clamp(height, 0, 64);
            int dataSize = Math.Max(16, pixels * 4);
            w.I32(dataSize);                // m_CompleteImageSize
            w.I32(format);                  // m_TextureFormat
            w.I32(1);                       // m_MipCount
            w.U8(0).U8(0).U8(0).U8(0);      // m_IsReadable, m_IgnoreMasterTextureLimit, m_IsPreProcessed, m_StreamingMipmaps
            w.I32(0);                       // m_StreamingMipmapsPriority
            w.I32(1);                       // m_ImageCount
            w.I32(2);                       // m_TextureDimension
            w.I32(1).I32(1).I32(1).I32(0).F32(0).I32(1).I32(1); // GLTextureSettings
            w.I32(0);                       // m_LightmapFormat
            w.I32(0);                       // m_ColorSpace
            var image = new byte[dataSize];
            for (int i = 0; i < image.Length; i++) image[i] = (byte)(i * 7 + 3);
            w.AlignedBytes(image);          // image data
            w.U32(0).U32(0).AlignedString(string.Empty); // StreamingInfo (offset, size, path)
            return w.ToArray();
        }

        /// <summary>AudioClip for Unity 2019.4 whose resource points at inline bytes appended to the payload.</summary>
        public static byte[] AudioClipPayload2019(byte[] container)
        {
            var w = new BinWriter(false);
            w.AlignedString("FuzzClip");
            w.I32(0);                       // m_LoadType
            w.I32(1);                       // m_Channels
            w.I32(8000);                    // m_Frequency
            w.I32(16);                      // m_BitsPerSample
            w.F32(0.01f);                   // m_Length
            w.U8(0).Align(4);               // m_IsTrackerFormat
            w.I32(0);                       // m_SubsoundIndex
            w.U8(0).U8(1).U8(0).Align(4);   // m_PreloadAudioData, m_LoadInBackground, m_Legacy3D
            w.AlignedString(string.Empty);  // m_Source (resource path → empty = inline unsupported, exercises fallback)
            w.I64(0);                       // m_Offset
            w.I64(container.Length);        // m_Size
            w.I32(2);                       // m_CompressionFormat (ADPCM / container)
            w.Bytes(container);
            return w.ToArray();
        }
    }
}
