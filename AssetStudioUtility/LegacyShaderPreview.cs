using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using K4os.Compression.LZ4;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio
{
    public sealed record ShaderPreviewParameter(string Name, int Type, int Rows, int Columns, bool IsMatrix, int ArraySize, int Offset)
    {
        public bool IsRowMajor { get; init; }
        public int ElementStrideBytes { get; init; }
    }
    public sealed record ShaderPreviewInstancedMember(string Name, int Type, int Rows, int Columns, bool IsMatrix, int ArraySize, int RelativeOffset);
    public sealed record ShaderPreviewInstancedArray(string Name, int BaseOffset, int ElementStride, int MaxInstances, ShaderPreviewInstancedMember[] Members);
    public sealed record ShaderPreviewBuffer(string Name, int Slot, int Size, ShaderPreviewParameter[] Parameters)
    {
        public int DescriptorSet { get; init; }
        public ShaderPreviewInstancedArray[] InstancedArrays { get; init; } = [];
    }
    public enum ShaderPreviewTextureDimension { Texture2D = 2, Texture3D = 3, Cube = 4, Texture2DArray = 5, TextureCubeArray = 6 }
    public sealed record ShaderPreviewTextureBinding(string Name, int Slot, int SamplerSlot, ShaderPreviewTextureDimension Dimension)
    {
        public bool IsMultiSampled { get; init; }
        public int DescriptorSet { get; init; }
    }
    public sealed record ShaderPreviewStructuredBufferBinding(string Name, int Slot)
    {
        public int DescriptorSet { get; init; }
    }
    public sealed record ShaderPreviewSamplerBinding(int Slot, int Filter, int Wrap)
    {
        public int WrapU { get; init; } = Wrap;
        public int WrapV { get; init; } = Wrap;
        public int WrapW { get; init; } = Wrap;
        public int CompareMode { get; init; }
        public bool IsComparison => CompareMode != 0;
        public bool Comparison
        {
            get => CompareMode != 0;
            init => CompareMode = value ? (CompareMode != 0 ? CompareMode : 1) : 0;
        }
    }
    public sealed record ShaderPreviewUavBinding(string Name, int Slot, int OriginalSlot = -1)
    {
        public int DescriptorSet { get; init; }
    }
    public sealed record ShaderPreviewSpecializationConstant(string Name, int Slot, uint EncodedData = 0);
    public enum ShaderPreviewProgramKind { Pixel, Vertex, Geometry, Hull, Domain, Compute }
    internal sealed class SharedTextureSlots : IEquatable<SharedTextureSlots>
    {
        private readonly (int Slot, int Source, int Layer)[] _pairs;
        private readonly int _hash;

        internal SharedTextureSlots(List<(int Slot, int Source, int Layer)> pairs)
        {
            _pairs = pairs.ToArray();
            var hash = new HashCode();
            foreach (var pair in _pairs) hash.Add(pair);
            _hash = hash.ToHashCode();
        }

        internal (int Source, int Layer) Resolve(int slot)
        {
            foreach (var pair in _pairs)
                if (pair.Slot == slot) return (pair.Source, pair.Layer);
            return (slot, -1);
        }

        public bool Equals(SharedTextureSlots? other) => ReferenceEquals(this, other) ||
            (other != null && _hash == other._hash && _pairs.AsSpan().SequenceEqual(other._pairs));
        public override bool Equals(object? obj) => obj is SharedTextureSlots other && Equals(other);
        public override int GetHashCode() => _hash;
    }

    public sealed record ShaderPreviewStage(byte[] Bytecode, ShaderPreviewBuffer[] Buffers, ShaderPreviewTextureBinding[] Textures)
    {
        internal SharedTextureSlots? SharedTextures { get; init; }
        public IReadOnlyDictionary<int, int>? VertexChannels { get; init; }
        public string EntryPoint { get; init; } = "main";
        public ShaderPreviewStructuredBufferBinding[] StructuredBuffers { get; init; } = [];
        public ShaderPreviewSamplerBinding[] InlineSamplers { get; init; } = [];
        public ShaderPreviewUavBinding[] Uavs { get; init; } = [];
        public ShaderPreviewSpecializationConstant[] SpecializationConstants { get; init; } = [];
        public long ShaderRequirements { get; init; }
        public int ShaderModel { get; init; }
        public ShaderGpuProgramType GpuProgramType { get; init; }
        public string[] LocalKeywords { get; init; } = [];
        public string[] GlobalKeywords { get; init; } = [];
    }

    public enum ShaderPreviewBlend { Zero, One, SrcColor, OneMinusSrcColor, DstColor, OneMinusDstColor, SrcAlpha, OneMinusSrcAlpha, DstAlpha, OneMinusDstAlpha, SrcAlphaSaturate }
    public enum ShaderPreviewBlendOp { Add, Sub, RevSub, Min, Max }
    public readonly record struct PreviewRenderTargetBlendDesc(bool Blend,
        ShaderPreviewBlend Source = ShaderPreviewBlend.One, ShaderPreviewBlend Destination = ShaderPreviewBlend.Zero,
        ShaderPreviewBlend SourceAlpha = ShaderPreviewBlend.One, ShaderPreviewBlend DestinationAlpha = ShaderPreviewBlend.Zero,
        ShaderPreviewBlendOp Operation = ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp AlphaOperation = ShaderPreviewBlendOp.Add,
        byte ColorMask = 15);
    public enum ShaderPreviewCull { Off = 1, Front, Back }
    public enum ShaderPreviewDepth { Never = 1, Less, Equal, LEqual, Greater, NotEqual, GEqual, Always, Off }
    public enum ShaderPreviewStencilOp { Keep = 1, Zero, Replace, IncrSat, DecrSat, Invert, IncrWrap, DecrWrap }

    public sealed record ShaderPreviewStencilFace(ShaderPreviewDepth Function, ShaderPreviewStencilOp Pass,
        ShaderPreviewStencilOp Fail, ShaderPreviewStencilOp DepthFail);
    public sealed record ShaderPreviewStencil(byte Reference, byte ReadMask, byte WriteMask,
        ShaderPreviewStencilFace Front, ShaderPreviewStencilFace Back);

    public sealed record ShaderPreviewState
    {
        public ShaderPreviewCull Cull { get; init; } = ShaderPreviewCull.Back;
        public ShaderPreviewDepth ZTest { get; init; } = ShaderPreviewDepth.LEqual;
        public bool ZWrite { get; init; } = true;
        public bool ZClip { get; init; } = true;
        public bool Blend { get; init; }
        public ShaderPreviewBlend Source { get; init; } = ShaderPreviewBlend.One;
        public ShaderPreviewBlend Destination { get; init; } = ShaderPreviewBlend.Zero;
        public ShaderPreviewBlend SourceAlpha { get; init; } = ShaderPreviewBlend.One;
        public ShaderPreviewBlend DestinationAlpha { get; init; } = ShaderPreviewBlend.Zero;
        public ShaderPreviewBlendOp Operation { get; init; }
        public ShaderPreviewBlendOp AlphaOperation { get; init; }
        public bool HasExplicitSeparateAlphaBlend { get; init; }
        public byte ColorMask { get; init; } = 15;
        public IReadOnlyList<PreviewRenderTargetBlendDesc>? ColorTargetBlends { get; init; }
        public float OffsetFactor { get; init; }
        public int OffsetUnits { get; init; }
        public ShaderPreviewStencil? Stencil { get; init; }
        public bool AlphaToMask { get; init; }
        public bool Conservative { get; init; }

        public bool Equals(ShaderPreviewState? other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }
            if (other is null)
            {
                return false;
            }

            return Cull == other.Cull
                && ZTest == other.ZTest
                && ZWrite == other.ZWrite
                && ZClip == other.ZClip
                && Blend == other.Blend
                && Source == other.Source
                && Destination == other.Destination
                && SourceAlpha == other.SourceAlpha
                && DestinationAlpha == other.DestinationAlpha
                && Operation == other.Operation
                && AlphaOperation == other.AlphaOperation
                && HasExplicitSeparateAlphaBlend == other.HasExplicitSeparateAlphaBlend
                && ColorMask == other.ColorMask
                && OffsetFactor.Equals(other.OffsetFactor)
                && OffsetUnits == other.OffsetUnits
                && EqualityComparer<ShaderPreviewStencil?>.Default.Equals(Stencil, other.Stencil)
                && AlphaToMask == other.AlphaToMask
                && Conservative == other.Conservative
                && ColorTargetBlendsEqual(ColorTargetBlends, other.ColorTargetBlends);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Cull);
            hash.Add(ZTest);
            hash.Add(ZWrite);
            hash.Add(ZClip);
            hash.Add(Blend);
            hash.Add(Source);
            hash.Add(Destination);
            hash.Add(SourceAlpha);
            hash.Add(DestinationAlpha);
            hash.Add(Operation);
            hash.Add(AlphaOperation);
            hash.Add(HasExplicitSeparateAlphaBlend);
            hash.Add(ColorMask);
            hash.Add(OffsetFactor);
            hash.Add(OffsetUnits);
            hash.Add(Stencil);
            hash.Add(AlphaToMask);
            hash.Add(Conservative);
            if (ColorTargetBlends is null)
            {
                hash.Add(-1);
            }
            else
            {
                int count = ColorTargetBlends.Count;
                hash.Add(count);
                for (int i = 0; i < count; i++)
                {
                    hash.Add(ColorTargetBlends[i]);
                }
            }
            return hash.ToHashCode();
        }

        private static bool ColorTargetBlendsEqual(
            IReadOnlyList<PreviewRenderTargetBlendDesc>? left,
            IReadOnlyList<PreviewRenderTargetBlendDesc>? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }
            if (left is null || right is null || left.Count != right.Count)
            {
                return false;
            }
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i] != right[i])
                {
                    return false;
                }
            }
            return true;
        }
    }

    public record ShaderPreviewPassDefinition(PassType Type, string Name, string LightMode,
        string RenderState, IReadOnlyList<int> VertexIndices, IReadOnlyList<int> FragmentIndices, bool CaptureOnce = false)
    {
        public bool HasLightModeTag { get; init; } = true;
        public IReadOnlyList<int> GeometryIndices { get; init; } = [];
        public int Lod { get; init; }
        public bool HasInstancingVariant { get; init; }
        public bool HasProceduralInstancingVariant { get; init; }
        public ushort[] LocalKeywordMask { get; init; } = [];
        public ushort[] GlobalKeywordMask { get; init; } = [];
        public ushort[] SerializedKeywordStateMask { get; init; } = [];
        public ushort[] SerializedDynamicBranchKeywordMask { get; init; } = [];
        public IReadOnlyDictionary<string, string>? Tags { get; init; }
        public virtual bool HasGraphicsProgram => HasDirect3D11;
        public virtual bool HasDirect3D11 => VertexIndices.Count != 0 && FragmentIndices.Count != 0;
        public string DisplayName => Name.Length == 0 ? LightMode : $"{Name} ({LightMode})";
    }

    public sealed record ShaderPreviewSubShader(IReadOnlyDictionary<string, string> Tags, string RenderState,
        IReadOnlyList<ShaderPreviewPassDefinition> Passes)
    {
        public int Lod { get; init; }
    }

    public sealed record LegacyShaderPreviewPass(
        string ShaderName, string PassName, string LightMode, IReadOnlyList<string> Keywords, ShaderPreviewState State,
        ShaderPreviewStage Vertex, ShaderPreviewStage Fragment)
    {
        public ShaderPreviewStage? Hull { get; init; }
        public ShaderPreviewStage? Domain { get; init; }
        public ShaderPreviewStage? Geometry { get; init; }
        public long ShaderRequirements { get; init; }
        public string[] LocalKeywords { get; init; } = [];
        public string[] GlobalKeywords { get; init; } = [];
        public string Platform { get; init; } = string.Empty;
        public ShaderVariantDiagnosticReport? DiagnosticReport { get; init; }
        public IEnumerable<ShaderPreviewStage> Stages
        {
            get
            {
                yield return Vertex;
                if (Hull != null)
                {
                    yield return Hull;
                }
                if (Domain != null)
                {
                    yield return Domain;
                }
                if (Geometry != null)
                {
                    yield return Geometry;
                }
                yield return Fragment;
            }
        }
    }

    public sealed class LegacyShaderPreview : ShaderPreviewReader
    {
        private readonly LegacyShaderLab _lab;
        private readonly Shader _shader;
        private readonly Dictionary<(int, ShaderPreviewProgramKind), ProgramHeader> _headers = new();
        private byte[]? _bytes;
        private (int Offset, int Length)[]? _entries;

        private LegacyShaderPreview(Shader shader, LegacyShaderLab lab)
        {
            _shader = shader;
            _lab = lab;
        }

        public override string Name => _lab.Name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values => _lab.Values;
        public override IReadOnlyDictionary<string, string> TextureDefaults => _lab.TextureDefaults;
        public override IReadOnlyDictionary<string, string> Dependencies => _lab.Dependencies;
        public override IReadOnlySet<string> PropertyKeywords => _lab.PropertyKeywords;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders => _lab.SubShaders;
        public override string FallbackName => _lab.DeclaredFallback ?? string.Empty;
        public string? DeclaredFallback => _lab.DeclaredFallback;

        public new static LegacyShaderPreview Read(Shader shader)
        {
            ArgumentNullException.ThrowIfNull(shader);
            if (shader.version.Length < 2 || shader.version[0] != 5 || shader.version[1] is < 3 or > 4)
            {
                throw new NotSupportedException("Legacy shader preview supports Unity 5.3-5.4 Built-in shaders compiled for Direct3D 11.");
            }
            if (shader.m_Script is not { Length: > 0 and <= MaxBlobBytes } script)
            {
                throw new InvalidDataException("The legacy Unity 5.x shader has no compiled ShaderLab header.");
            }
            var lab = LegacyShaderLab.Parse(StrictUtf8.GetString(script));
            if (lab.SubShaders.Count == 0 && lab.DeclaredFallback is { } declared)
            {
                throw new NotSupportedException($"'{lab.Name}' defines no passes and declares Fallback '{declared}'.");
            }
            if (shader.m_SubProgramBlob is not { Length: > 0 } ||
                shader.decompressedSize is 0 or > MaxBlobBytes)
            {
                throw new InvalidDataException("The legacy Unity 5.x shader does not contain a valid program blob.");
            }

            return new LegacyShaderPreview(shader, lab);
        }

        public new static string ReadName(Shader shader)
        {
            if (shader.m_Script is not { Length: > 0 and <= MaxBlobBytes } script)
            {
                throw new InvalidDataException("The shader has no compiled ShaderLab header.");
            }
            return LegacyShaderLab.ReadShaderName(StrictUtf8.GetString(script));
        }

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) =>
            GetIndices(pass, kind).Select(index => (IReadOnlyList<string>)GetProgramHeader(index, kind).Keywords);

        public override LegacyShaderPreviewPass PreparePass(ShaderPreviewSubShader subShader, ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords, IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (!pass.HasDirect3D11)
            {
                throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 vertex/pixel program pair.");
            }
            ProgramHeader vertex = SelectStage(pass.VertexIndices, ShaderPreviewProgramKind.Vertex);
            ProgramHeader fragment = SelectStage(pass.FragmentIndices, ShaderPreviewProgramKind.Pixel);
            ProgramHeader? geometry = pass.GeometryIndices.Count > 0 ? SelectStage(pass.GeometryIndices, ShaderPreviewProgramKind.Geometry) : null;
            var keywords = vertex.Keywords.Concat(fragment.Keywords).Concat(geometry?.Keywords ?? [])
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, keywords,
                LegacyShaderLab.EvaluateState(subShader.RenderState, pass.RenderState, values),
                ReadStage(_bytes!, vertex), ReadStage(_bytes!, fragment))
            {
                Geometry = geometry == null ? null : ReadStage(_bytes!, geometry)
            };

            ProgramHeader SelectStage(IReadOnlyList<int> indices, ShaderPreviewProgramKind kind)
            {
                var matches = MatchVariants(indices.Select(i => GetProgramHeader(i, kind)).Distinct().ToArray(),
                    program => program.Keywords, enabledKeywords, pass, kind);
                if (matches.Length > 1 && matches.Skip(1).Any(other =>
                    !_bytes!.AsSpan(matches[0].Offset, matches[0].Length).SequenceEqual(_bytes.AsSpan(other.Offset, other.Length))))
                {
                    throw AmbiguousVariant(pass, kind, matches[0].Keywords);
                }
                return matches[0];
            }
        }

        private static IReadOnlyList<int> GetIndices(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) => kind switch
        {
            ShaderPreviewProgramKind.Vertex => pass.VertexIndices,
            ShaderPreviewProgramKind.Pixel => pass.FragmentIndices,
            ShaderPreviewProgramKind.Geometry => pass.GeometryIndices,
            ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain => [],
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        private ProgramHeader GetProgramHeader(int index, ShaderPreviewProgramKind stage)
        {
            if (_entries == null)
            {
                ReadBlob();
            }
            if (!_headers.TryGetValue((index, stage), out var header))
            {
                header = ReadHeader(_bytes!, _entries!, index, stage);
                _headers.Add((index, stage), header);
            }
            return header;
        }

        private void ReadBlob()
        {
            var bytes = new byte[_shader.decompressedSize];
            if (LZ4Codec.Decode(_shader.m_SubProgramBlob!, bytes) != bytes.Length)
            {
                throw new InvalidDataException("The Unity shader program blob could not be decompressed.");
            }
            using var reader = new BinaryReader(new ReadOnlyMemoryStream(bytes));
            var entries = new (int Offset, int Length)[ReadCount(reader, bytes.Length / 8)];
            int tableEnd = checked(sizeof(int) + entries.Length * 2 * sizeof(int));
            for (int i = 0; i < entries.Length; i++)
            {
                int offset = reader.ReadInt32();
                int length = reader.ReadInt32();
                if (offset < tableEnd || (offset & 3) != 0 || length <= 0 || offset > bytes.Length - length)
                {
                    throw new InvalidDataException($"Invalid Unity shader program bounds at index {i}.");
                }
                entries[i] = (offset, length);
            }

            _bytes = bytes;
            _entries = entries;
        }

        private sealed record ProgramHeader(int Version, int Offset, int Length, int CodePosition, string[] Keywords);

        private static ProgramHeader ReadHeader(byte[] bytes, (int Offset, int Length)[] entries, int index, ShaderPreviewProgramKind stage)
        {
            if ((uint)index >= (uint)entries.Length)
            {
                throw new InvalidDataException($"Invalid GpuProgramIndex {index}.");
            }
            var (offset, length) = entries[index];
            using var reader = new BinaryReader(new ReadOnlyMemoryStream(bytes.AsMemory(offset, length)));
            int programVersion = reader.ReadInt32();
            if (programVersion is not (201509030 or 201510240))
            {
                throw new NotSupportedException($"This legacy Unity 5.x shader program layout ({programVersion}) is unsupported.");
            }
            var kind = (ShaderGpuProgramType)reader.ReadInt32();
            if (!IsDirect3D11Stage(kind, stage))
            {
                throw new InvalidDataException($"GpuProgramIndex {index} contains {kind} in an unexpected stage.");
            }
            reader.BaseStream.Seek(3 * sizeof(int), SeekOrigin.Current);
            var keywords = new string[ReadCount(reader, 256)];
            for (int i = 0; i < keywords.Length; i++)
            {
                keywords[i] = ReadString(reader);
            }
            return new ProgramHeader(programVersion, offset, length, checked((int)reader.BaseStream.Position), keywords);
        }

        private static ShaderPreviewStage ReadStage(byte[] bytes, ProgramHeader header)
        {
            using var reader = new BinaryReader(new ReadOnlyMemoryStream(bytes.AsMemory(header.Offset, header.Length)));
            reader.BaseStream.Position = header.CodePosition;
            var code = ReadField(reader, MaxBlobBytes);
            int unityDxbcPrefixBytes = header.Version == 201509030 ? 5 : 6;
            if (code.Length >= unityDxbcPrefixBytes + 32 && code[0] == 1 &&
                code.AsSpan(unityDxbcPrefixBytes, 4).SequenceEqual("DXBC"u8))
            {
                // Valid Unity 5.3/5.4 DXBC header prefix.
            }
            else if (code.Length >= 38 && code[0] == 1 && code.AsSpan(6, 4).SequenceEqual("DXBC"u8))
            {
                unityDxbcPrefixBytes = 6;
            }
            else if (code.Length >= 37 && code[0] == 1 && code.AsSpan(5, 4).SequenceEqual("DXBC"u8))
            {
                unityDxbcPrefixBytes = 5;
            }
            else
            {
                throw new InvalidDataException("The selected stage does not contain a Unity 5.3-5.4 Direct3D 11 DXBC program.");
            }

            // Unity stores binding metadata after the DXBC container, including when RDEF is stripped.
            ReadProgramChannels(reader);
            int groupCount = ReadCount(reader, 64);
            var groups = new Dictionary<string, (int Size, ShaderPreviewParameter[] Parameters)>(StringComparer.Ordinal);
            for (int i = 0; i < groupCount; i++)
            {
                string name = ReadString(reader);
                int size = ReadCount(reader, 65536);
                var parameters = new ShaderPreviewParameter[ReadCount(reader, 4096)];
                for (int j = 0; j < parameters.Length; j++)
                {
                    parameters[j] = ReadProgramParameter(reader);
                }
                if (!groups.TryAdd(name, (size, parameters)))
                {
                    throw new InvalidDataException($"Duplicate Unity shader parameter group '{name}'.");
                }
            }

            int resourceCount = ReadCount(reader, 160);
            var buffers = new List<ShaderPreviewBuffer>();
            var textures = new List<ShaderPreviewTextureBinding>();
            var structured = new List<ShaderPreviewStructuredBufferBinding>();
            var uavs = new List<ShaderPreviewUavBinding>();
            var samplers = new List<ShaderPreviewSamplerBinding>();
            for (int i = 0; i < resourceCount; i++)
            {
                string name = ReadString(reader);
                int kind = reader.ReadInt32();
                int slot = reader.ReadInt32();
                int extra = reader.ReadInt32();
                var dimension = (ShaderPreviewTextureDimension)(extra & 0xff);
                if (kind == 0 && Enum.IsDefined(dimension)
                    && slot is >= 0 and < 128 && (extra >> 8) is >= -1 and < 16)
                {
                    textures.Add(new ShaderPreviewTextureBinding(name, slot, extra >> 8, dimension));
                }
                else if (kind == 1 && slot is >= 0 and < 14 && groups.Remove(name, out var group) && group.Size > 0)
                {
                    buffers.Add(new ShaderPreviewBuffer(name, slot, group.Size, group.Parameters));
                }
                else if (kind == 2 && slot is >= 0 and < 128 && extra == 0)
                {
                    structured.Add(new ShaderPreviewStructuredBufferBinding(name, slot));
                }
                else if (kind == 3 && slot is >= 0 and < 64)
                {
                    uavs.Add(new ShaderPreviewUavBinding(name, slot, extra));
                }
                else if (kind == 4)
                {
                    samplers.Add(ReadInlineSampler(unchecked((uint)extra), slot));
                }
                else
                {
                    throw new NotSupportedException($"Unsupported Unity shader resource '{name}' (type {kind}, slot {slot}).");
                }
            }
            if (groups.Values.Any(group => group.Parameters.Length != 0) || reader.BaseStream.Position != reader.BaseStream.Length)
            {
                throw new InvalidDataException("The Unity shader stage contains unbound parameters or extra metadata.");
            }
            return new ShaderPreviewStage(code[unityDxbcPrefixBytes..], buffers.ToArray(), textures.ToArray())
            {
                StructuredBuffers = structured.ToArray(),
                InlineSamplers = samplers.ToArray(),
                Uavs = uavs.ToArray()
            };
        }

    }
}
