using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio
{
    public abstract class ShaderPreviewReader
    {
        // Matches .NET Array.MaxLength (0x7FFFFFC7) so valid monolithic shader blobs are never blocked
        // by an artificial low ceiling while structural stream/LZ4 bounds still guard against corrupt headers.
        protected const int MaxBlobBytes = 0x7FFFFFC7;
        private const string FatalProgramBlobDataKey = "AssetStudio.FatalShaderProgramBlob";

        public static InvalidDataException CreateFatalProgramBlobException(string message)
        {
            var ex = new InvalidDataException(message);
            ex.Data[FatalProgramBlobDataKey] = true;
            return ex;
        }

        public static bool IsFatalProgramBlobException(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is InvalidDataException && current.Data.Contains(FatalProgramBlobDataKey))
                {
                    return true;
                }
            }
            return false;
        }
        protected static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private readonly ConditionalWeakTable<ShaderPreviewPassDefinition, FrozenSet<string>> declaredKeywords = new();

        public abstract string Name { get; }
        public abstract IReadOnlyDictionary<string, NumericsVector4> Values { get; }
        public abstract IReadOnlyDictionary<string, string> TextureDefaults { get; }
        public abstract IReadOnlyDictionary<string, string> Dependencies { get; }
        public abstract IReadOnlySet<string> PropertyKeywords { get; }
        public virtual IReadOnlyList<string> DefaultKeywords => [];
        public virtual string FallbackName => string.Empty;
        public virtual IReadOnlyList<string> KeywordNames => [];
        public virtual IReadOnlyList<byte> KeywordFlags => [];
        public virtual ShaderCompilerPlatform Platform => ShaderCompilerPlatform.D3D11;
        public virtual IReadOnlyList<ShaderCompilerPlatform> AvailablePlatforms => [];
        public abstract IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; }
        public virtual long EstimatedMemoryBytes => 0;

        public static IReadOnlyList<ShaderCompilerPlatform> GetSupportedPlatforms(Shader shader)
        {
            ArgumentNullException.ThrowIfNull(shader);
            if (shader.platforms == null || shader.platforms.Length == 0)
            {
                return [];
            }

            var supported = new List<ShaderCompilerPlatform>(shader.platforms.Length);
            for (int i = 0; i < shader.platforms.Length; i++)
            {
                var p = shader.platforms[i];
                if (p is ShaderCompilerPlatform.D3D11
                    or ShaderCompilerPlatform.D3D12
                    or ShaderCompilerPlatform.Vulkan
                    or ShaderCompilerPlatform.OpenGLCore
                    or ShaderCompilerPlatform.GLES3Plus
                    or ShaderCompilerPlatform.Metal
                    or ShaderCompilerPlatform.WebGPU)
                {
                    if (!supported.Contains(p))
                    {
                        supported.Add(p);
                    }
                }
            }
            return supported;
        }

        public static bool SupportsVersion(int[] version) =>
            version is not null && (IsLegacyVersion(version) || SupportsSerializedVersion(version));

        private static bool IsLegacyVersion(int[] version) =>
            version is [5, 3 or 4, ..];

        private static bool SupportsSerializedVersion(int[] version) =>
            version is [5, >= 5, ..]
            or [>= 2017 and <= 2023, ..]
            or [>= 6000 and <= 7999, ..];

        public static ShaderPreviewReader ReadVulkan(Shader shader)
        {
            ArgumentNullException.ThrowIfNull(shader);
            if (!SupportsSerializedVersion(shader.version))
                throw new NotSupportedException("Vulkan preview requires a serialized Unity shader.");
            return new SerializedShaderPreview(shader, vulkan: true);
        }

        public static ShaderPreviewReader Read(Shader shader)
        {
            ArgumentNullException.ThrowIfNull(shader);
            return shader.version switch
            {
                _ when IsLegacyVersion(shader.version) => LegacyShaderPreview.Read(shader),
                _ when SupportsSerializedVersion(shader.version) => new SerializedShaderPreview(shader),
                _ => throw new NotSupportedException($"Unsupported Unity version {string.Join(".", shader.version)} for Direct3D 11 shader preview.")
            };
        }

        public static string ReadName(Shader shader) => shader.m_ParsedForm is { } form
            ? form.m_Name : LegacyShaderPreview.ReadName(shader);

        public IEnumerable<string> GetKeywords(ShaderPreviewPassDefinition pass) =>
            GetVariantKeywords(pass, ShaderPreviewProgramKind.Vertex)
                .Concat(GetVariantKeywords(pass, ShaderPreviewProgramKind.Hull))
                .Concat(GetVariantKeywords(pass, ShaderPreviewProgramKind.Domain))
                .Concat(GetVariantKeywords(pass, ShaderPreviewProgramKind.Pixel))
                .Concat(GetVariantKeywords(pass, ShaderPreviewProgramKind.Geometry)).SelectMany(keywords => keywords);

        public IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, bool vertex) =>
            GetVariantKeywords(pass, vertex ? ShaderPreviewProgramKind.Vertex : ShaderPreviewProgramKind.Pixel);

        public IReadOnlySet<string> GetDeclaredKeywords(ShaderPreviewPassDefinition pass) =>
            declaredKeywords.GetValue(pass, p => GetKeywords(p).ToFrozenSet(StringComparer.Ordinal));

        protected abstract IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind);

        public abstract LegacyShaderPreviewPass PreparePass(ShaderPreviewSubShader subShader, ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords, IReadOnlyDictionary<string, NumericsVector4> values);

        protected static bool IsDirect3D11Stage(ShaderGpuProgramType type, ShaderPreviewProgramKind stage) => stage switch
        {
            ShaderPreviewProgramKind.Vertex => type is ShaderGpuProgramType.DX11VertexSM40 or ShaderGpuProgramType.DX11VertexSM50,
            ShaderPreviewProgramKind.Pixel => type is ShaderGpuProgramType.DX11PixelSM40 or ShaderGpuProgramType.DX11PixelSM50,
            ShaderPreviewProgramKind.Geometry => type is ShaderGpuProgramType.DX11GeometrySM40 or ShaderGpuProgramType.DX11GeometrySM50,
            ShaderPreviewProgramKind.Hull => type == ShaderGpuProgramType.DX11HullSM50,
            ShaderPreviewProgramKind.Domain => type == ShaderGpuProgramType.DX11DomainSM50,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };

        protected internal static void ReadProgramChannels(BinaryReader reader)
        {
            reader.ReadUInt32(); // Source-channel mask.
            int channelCount = ReadCount(reader, 32);
            for (int i = 0; i < channelCount; i++)
            {
                reader.ReadUInt32(); // Source channel.
                reader.ReadUInt32(); // Destination channel.
            }
        }

        protected internal static ShaderPreviewParameter ReadProgramParameter(BinaryReader reader) =>
            new(ReadString(reader), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
                reader.ReadInt32() != 0, reader.ReadInt32(), reader.ReadInt32());

        protected internal static int ReadCount(BinaryReader reader, int maximum)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maximum)
            {
                throw new InvalidDataException($"Invalid Unity shader field length {count}.");
            }
            return count;
        }

        protected internal static string ReadString(BinaryReader reader) => StrictUtf8.GetString(ReadField(reader, 4096));

        protected internal static byte[] ReadField(BinaryReader reader, int maximum)
        {
            int count = ReadCount(reader, maximum);
            int padding = (4 - count % 4) % 4;
            if ((long)count + padding > reader.BaseStream.Length - reader.BaseStream.Position)
            {
                throw new EndOfStreamException("The Unity shader program ended inside an aligned field.");
            }
            byte[] value = reader.ReadBytes(count);
            reader.BaseStream.Seek(padding, SeekOrigin.Current);
            return value;
        }

        public static ShaderPreviewSamplerBinding ReadInlineSampler(uint encoded, int slot, int maxSlot = 16)
        {
            if (slot < 0 || slot >= maxSlot)
            {
                throw new NotSupportedException($"Unsupported inline sampler 0x{encoded:X} at slot {slot}.");
            }

            int filter = (int)(encoded & 0x3u);
            if (filter > 2)
            {
                throw new NotSupportedException($"Unsupported inline sampler filter mode {filter} (0x{encoded:X}) at slot {slot}.");
            }

            int wrapU = (int)((encoded >> 2) & 0x3u);
            int wrapV = (int)((encoded >> 4) & 0x3u);
            int wrapW = (int)((encoded >> 6) & 0x3u);
            int compareMode = (int)((encoded >> 8) & 0xFu);
            if (compareMode > 8)
            {
                throw new NotSupportedException($"Unsupported inline sampler compare mode {compareMode} (0x{encoded:X}) at slot {slot}.");
            }

            return new ShaderPreviewSamplerBinding(slot, Filter: filter, Wrap: wrapU)
            {
                WrapU = wrapU,
                WrapV = wrapV,
                WrapW = wrapW,
                CompareMode = compareMode
            };
        }

        public static IReadOnlyList<ShaderPreviewParameter> UnfoldStructParameters(
            string structName,
            int structBaseOffset,
            int structArraySize,
            int structSize,
            IReadOnlyList<ShaderPreviewParameter> members)
        {
            var unfolded = new List<ShaderPreviewParameter>();
            SerializedShaderPreview.UnfoldStructMembers(
                unfolded, structName, structBaseOffset, structArraySize, structSize, members);
            return unfolded;
        }

        protected static T[] MatchVariants<T>(IReadOnlyList<T> programs, Func<T, string[]> keywords,
            IReadOnlySet<string> enabled, ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            var expected = new HashSet<string>(programs.SelectMany(keywords), StringComparer.Ordinal);
            expected.IntersectWith(enabled);
            var matches = programs.Where(program => expected.SetEquals(keywords(program))).ToArray();
            return matches.Length != 0 ? matches : throw new NotSupportedException(
                $"Pass '{pass.DisplayName}' has no exact D3D11 {kind.ToString().ToLowerInvariant()} variant for [{FormatKeywords(expected)}].");
        }

        protected static NotSupportedException AmbiguousVariant(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind,
            IEnumerable<string> keywords) => new($"Pass '{pass.DisplayName}' has ambiguous D3D11 {kind.ToString().ToLowerInvariant()} variants for [{FormatKeywords(keywords)}].");

        private static string FormatKeywords(IEnumerable<string> keywords) => string.Join(", ", keywords.Order(StringComparer.Ordinal));

        internal static string? AddPropertyKeywords(HashSet<string> keywords, string name, string attribute, IReadOnlyList<string> arguments,
            float? defaultValue = null)
        {
            string property = name.ToUpperInvariant();
            if (attribute == "KeywordEnum")
            {
                int selected = defaultValue is { } value && float.IsFinite(value) ? (int)value : -1;
                string? enabled = null;
                for (int option = 0; option < arguments.Count; option++)
                {
                    string keyword = property + "_" + arguments[option].Replace(' ', '_').ToUpperInvariant();
                    keywords.Add(keyword);
                    if (option == selected)
                    {
                        enabled = keyword;
                    }
                }
                return enabled;
            }
            if (attribute is "Toggle" or "ToggleOff")
            {
                bool toggleOff = attribute == "ToggleOff";
                string keyword = arguments.Count == 1 ? arguments[0].Trim('"') : property + (toggleOff ? "_OFF" : "_ON");
                keywords.Add(keyword);
                return defaultValue is { } value && (MathF.Abs(value) > 0.001f) != toggleOff ? keyword : null;
            }
            return null;
        }
    }
}
