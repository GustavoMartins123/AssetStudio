using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using K4os.Compression.LZ4;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio
{
    internal sealed class SerializedShaderPreview : ShaderPreviewReader
    {
        private const int PreviewHardwareTier = 3;
        internal const int PlayerParamFormat2020 = 202012090;
        internal const int PlayerParamFormatTuanjie2023 = 202310270;
        internal const int PlayerParamFormatUnity7 = 202609280;

        private readonly Shader _shader;
        private readonly SerializedShader _form;
        private readonly Dictionary<string, NumericsVector4> _values = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _textureDefaults = new(StringComparer.Ordinal);
        private readonly HashSet<string> _propertyKeywords = new(StringComparer.Ordinal);
        private readonly List<string> _defaultKeywords = [];
        private readonly Lazy<ProgramTable> _programs;

        private sealed record ProgramTable(Lazy<byte[]>[] Segments, int EntryCount, int EntrySize, int TableEnd);

        internal sealed record ConstantBufferLayout(
            string Name,
            int Size,
            bool IsPartial,
            ShaderPreviewParameter[] Parameters,
            ShaderPreviewInstancedArray[]? InstancedArrays = null);
        internal sealed record EmbeddedResourceBinding(string Name, int Slot, int DescriptorSet = 0, byte StageMask = 0);
        internal sealed record EmbeddedTextureEntry(ShaderPreviewTextureBinding Binding, byte StageMask = 0);
        internal sealed record EmbeddedUavEntry(ShaderPreviewUavBinding Binding, byte StageMask = 0);
        internal sealed record EmbeddedSamplerEntry(ShaderPreviewSamplerBinding Binding, byte StageMask = 0);
        internal sealed record EmbeddedBindings(
            IReadOnlyList<ConstantBufferLayout> Layouts,
            IReadOnlyList<EmbeddedResourceBinding> Buffers,
            IReadOnlyList<EmbeddedTextureEntry> Textures,
            IReadOnlyList<EmbeddedResourceBinding> StructuredBuffers,
            IReadOnlyList<EmbeddedUavEntry> Uavs,
            IReadOnlyList<EmbeddedSamplerEntry> Samplers,
            IReadOnlyList<ShaderPreviewSpecializationConstant> SpecializationConstants)
        {
            internal static readonly EmbeddedBindings Empty = new([], [], [], [], [], [], []);
        }

        internal SerializedShaderPreview(Shader shader)
        {
            _shader = shader;
            _form = shader.m_ParsedForm ?? throw new InvalidDataException("The shader has no serialized ShaderLab data.");
            if (!_shader.platforms.Contains(ShaderCompilerPlatform.D3D11))
            {
                throw new NotSupportedException($"'{Name}' has no compiled Direct3D 11 programs.");
            }
            if (_form.m_SubShaders.Length == 0 && _form.m_FallbackName.Length > 0)
            {
                throw new NotSupportedException($"'{Name}' defines no passes and declares Fallback '{_form.m_FallbackName}'.");
            }

            foreach (var property in _form.m_PropInfo.m_Props)
            {
                if (property.m_Type == SerializedPropertyType.Texture)
                {
                    _textureDefaults[property.m_Name] = property.m_DefTexture.m_DefaultName;
                }
                else
                {
                    float[] value = property.m_DefValue;
                    _values[property.m_Name] = property.m_Type switch
                    {
                        SerializedPropertyType.Color or SerializedPropertyType.Vector => new NumericsVector4(value[0], value[1], value[2], value[3]),
                        SerializedPropertyType.Float or SerializedPropertyType.Range or SerializedPropertyType.Int => new NumericsVector4(value[0], 0, 0, 0),
                        _ => throw new NotSupportedException($"Unsupported type '{property.m_Type}' for shader property '{property.m_Name}'.")
                    };
                }
                foreach (string raw in property.m_Attributes)
                {
                    int open = raw.IndexOf('(');
                    string attribute = open >= 0 ? raw[..open].TrimEnd() : raw;
                    string[] arguments = open >= 0 && raw.EndsWith(')')
                        ? raw[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries) : [];
                    float? defaultValue = property.m_Type is SerializedPropertyType.Float or SerializedPropertyType.Range or SerializedPropertyType.Int
                        ? property.m_DefValue[0] : null;
                    if (AddPropertyKeywords(_propertyKeywords, property.m_Name, attribute, arguments, defaultValue) is { } keyword)
                    {
                        _defaultKeywords.Add(keyword);
                    }
                }
            }

            Dependencies = _form.m_Dependencies.ToDictionary(dependency => dependency.from, dependency => dependency.to, StringComparer.Ordinal);
            SubShaders = _form.m_SubShaders.Select(subShader => new ShaderPreviewSubShader(
                ReadTags(subShader.m_Tags), "", subShader.m_Passes.Select(ReadPass).ToArray())).ToArray();
            _programs = new Lazy<ProgramTable>(ReadProgramTable);
        }

        public override string Name => _form.m_Name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values => _values;
        public override IReadOnlyDictionary<string, string> TextureDefaults => _textureDefaults;
        public override IReadOnlyDictionary<string, string> Dependencies { get; }
        public override IReadOnlySet<string> PropertyKeywords => _propertyKeywords;
        public override IReadOnlyList<string> DefaultKeywords => _defaultKeywords;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; }

        private sealed record Variant(uint BlobIndex, ShaderGpuProgramType ProgramType, int Tier, string[] Keywords,
            SerializedProgramParameters? CommonParameters, SerializedSubProgram? LegacyProgram, uint? ParameterIndex);

        private sealed record Pass(string PassName, string Mode, SerializedPass Source, IReadOnlyDictionary<int, string> Names,
            Variant[] Vertex, Variant[] Pixel, Variant[] Geometry, Variant[] Hull, Variant[] Domain) :
            ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [], [])
        {
            public override bool HasDirect3D11 => Vertex.Length != 0 && Pixel.Length != 0;

            public Variant[] GetVariants(ShaderPreviewProgramKind kind) => kind switch
            {
                ShaderPreviewProgramKind.Vertex => Vertex,
                ShaderPreviewProgramKind.Pixel => Pixel,
                ShaderPreviewProgramKind.Geometry => Geometry,
                ShaderPreviewProgramKind.Hull => Hull,
                ShaderPreviewProgramKind.Domain => Domain,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        private ShaderPreviewPassDefinition ReadPass(SerializedPass source)
        {
            switch (source.m_Type)
            {
                case PassType.Use:
                    return new ShaderPreviewPassDefinition(PassType.Use, source.m_UseName, "", "", [], []);
                case PassType.Grab:
                    bool named = source.m_TextureName.Length != 0;
                    return new ShaderPreviewPassDefinition(PassType.Grab, named ? source.m_TextureName : "_GrabTexture", "", "", [], [], named);
                case PassType.Normal:
                    break;
                default:
                    throw new InvalidDataException($"Unknown serialized ShaderLab pass type '{source.m_Type}'.");
            }

            var tags = ReadTags(source.m_State.m_Tags.tags.Length != 0 ? source.m_State.m_Tags : source.m_Tags);
            var names = source.m_NameIndices.ToDictionary(pair => pair.Value, pair => pair.Key);
            return new Pass(source.m_State.m_Name, tags.GetValueOrDefault("LightMode", "Always"), source, names,
                Variants(source.progVertex, ShaderPreviewProgramKind.Vertex), Variants(source.progFragment, ShaderPreviewProgramKind.Pixel),
                Variants(source.progGeometry, ShaderPreviewProgramKind.Geometry), Variants(source.progHull, ShaderPreviewProgramKind.Hull),
                Variants(source.progDomain, ShaderPreviewProgramKind.Domain)) { HasLightModeTag = tags.ContainsKey("LightMode") };

            string ResolveKeyword(ushort index)
            {
                if (_form.m_KeywordNames.Length > 0)
                {
                    return index < _form.m_KeywordNames.Length
                        ? _form.m_KeywordNames[index]
                        : throw new InvalidDataException($"Invalid shader keyword index {index}.");
                }
                return ReadNameIndex(names, index);
            }

            Variant[] Variants(SerializedProgram program, ShaderPreviewProgramKind kind)
            {
                bool hasPlayerSubPrograms = program.m_PlayerSubPrograms is { Length: > 0 }
                    && program.m_PlayerSubPrograms.Any(static tier => tier.Length > 0);
                if (!hasPlayerSubPrograms)
                {
                    return program.m_SubPrograms.Where(sub => IsDirect3D11Stage(sub.m_GpuProgramType, kind))
                        .Select(sub => new Variant(sub.m_BlobIndex, sub.m_GpuProgramType, sub.m_ShaderHardwareTier,
                            sub.m_KeywordIndices.Select(ResolveKeyword).ToArray(),
                            program.m_CommonParameters, sub, null)).ToArray();
                }

                var variants = new List<Variant>();
                var tiers = program.m_PlayerSubPrograms;
                var paramTiers = program.m_ParameterBlobIndices;
                if (paramTiers.Length != 0 && tiers.Length != paramTiers.Length)
                {
                    throw new InvalidDataException("Shader player program and parameter tiers do not match.");
                }
                for (int tier = 0; tier < tiers.Length; tier++)
                {
                    var tierPrograms = tiers[tier];
                    var indices = tier < paramTiers.Length ? paramTiers[tier] : Array.Empty<uint>();
                    if (paramTiers.Length != 0 && tierPrograms.Length != indices.Length)
                    {
                        throw new InvalidDataException("Shader player program and parameter counts do not match.");
                    }
                    for (int i = 0; i < tierPrograms.Length; i++)
                    {
                        var sub = tierPrograms[i];
                        if (!IsDirect3D11Stage(sub.m_GpuProgramType, kind))
                        {
                            continue;
                        }
                        var keywords = sub.m_KeywordIndices.Select(ResolveKeyword).ToArray();
                        uint? paramIndex = i < indices.Length ? indices[i] : null;
                        variants.Add(new Variant(sub.m_BlobIndex, sub.m_GpuProgramType, tier, keywords,
                            program.m_CommonParameters, null, paramIndex));
                    }
                }
                return variants.ToArray();
            }
        }

        private static Dictionary<string, string> ReadTags(SerializedTagMap tags) =>
            tags.tags.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        private static string ReadNameIndex(IReadOnlyDictionary<int, string> names, int index) => names.TryGetValue(index, out var name)
            ? name : throw new InvalidDataException($"The shader pass has no name for index {index}.");

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) =>
            pass is Pass definition ? definition.GetVariants(kind).Select(variant => variant.Keywords) : [];

        public override LegacyShaderPreviewPass PreparePass(ShaderPreviewSubShader subShader, ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords, IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (pass is not Pass { HasDirect3D11: true } definition)
            {
                throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 vertex/pixel program pair.");
            }
            if ((definition.Hull.Length == 0) != (definition.Domain.Length == 0))
            {
                throw new InvalidDataException($"Pass '{pass.DisplayName}' has an incomplete Direct3D 11 hull/domain program pair.");
            }

            Variant? vertex = null;
            ShaderPreviewStage? vertexStage = null;
            string[]? vertexKeywords = null;
            NotSupportedException? vertexError = null;
            try
            {
                vertex = SelectStage(ShaderPreviewProgramKind.Vertex);
                vertexKeywords = vertex.Keywords;
            }
            catch (NotSupportedException ex)
            {
                vertexError = ex;
            }

            Variant pixel;
            if (vertexError != null)
            {
                try
                {
                    pixel = SelectStage(ShaderPreviewProgramKind.Pixel);
                }
                catch (NotSupportedException)
                {
                    throw vertexError;
                }
            }
            else
            {
                pixel = SelectStage(ShaderPreviewProgramKind.Pixel);
            }

            var hull = definition.Hull.Length == 0 ? null : SelectStage(ShaderPreviewProgramKind.Hull);
            var domain = definition.Domain.Length == 0 ? null : SelectStage(ShaderPreviewProgramKind.Domain);
            var geometry = definition.Geometry.Length != 0 ? SelectStage(ShaderPreviewProgramKind.Geometry) : null;
            if (vertex == null)
            {
                if (!TrySelectInvariantVertexStage(definition, enabledKeywords, out vertex, out vertexStage, out vertexKeywords))
                {
                    throw vertexError!;
                }
            }

            IEnumerable<string> stageKeywords = vertexKeywords!
                .Concat(pixel.Keywords)
                .Concat(hull?.Keywords ?? [])
                .Concat(domain?.Keywords ?? [])
                .Concat(geometry?.Keywords ?? []);
            var keywords = stageKeywords.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, keywords,
                SerializedShaderPreviewState.ReadPassState(definition.Source.m_State, values,
                    pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                    || pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                        ? (keywords.Contains("DECALS_4RT") ? 4 : 3) : 1),
                vertexStage ?? ReadStage(vertex, definition.Names), ReadStage(pixel, definition.Names))
            {
                Geometry = geometry == null ? null : ReadStage(geometry, definition.Names),
                Hull = hull == null ? null : ReadStage(hull, definition.Names),
                Domain = domain == null ? null : ReadStage(domain, definition.Names)
            };

            Variant SelectStage(ShaderPreviewProgramKind kind)
            {
                var matches = MatchVariants(definition.GetVariants(kind), variant => variant.Keywords, enabledKeywords, pass, kind);
                var eligible = matches.Where(variant => variant.Tier is 0 or PreviewHardwareTier).ToArray();
                if (eligible.Length == 0 && matches.Length > 0)
                {
                    int bestTier = matches.Max(variant => variant.Tier);
                    eligible = matches.Where(variant => variant.Tier == bestTier).ToArray();
                }
                if (eligible.Length == 0)
                {
                    throw new NotSupportedException($"Pass '{pass.DisplayName}' has no matching D3D11 {kind} program for hardware tier {PreviewHardwareTier}.");
                }
                if (eligible.Length > 1)
                {
                    eligible = eligible
                        .DistinctBy(variant => (variant.BlobIndex, variant.ParameterIndex, variant.ProgramType))
                        .ToArray();
                }
                if (eligible.Length > 1)
                {
                    throw AmbiguousVariant(pass, kind, matches[0].Keywords);
                }
                return eligible[0];
            }
        }

        private bool TrySelectInvariantVertexStage(
            Pass definition,
            IReadOnlySet<string> enabledKeywords,
            out Variant selected,
            out ShaderPreviewStage? stage,
            out string[]? reportedKeywords)
        {
            selected = null!;
            stage = null;
            reportedKeywords = null;

            var allVertex = definition.Vertex;
            if (allVertex.Length == 0)
            {
                return false;
            }

            var tierCandidates = allVertex.Where(variant => variant.Tier is 0 or PreviewHardwareTier).ToArray();
            if (tierCandidates.Length == 0)
            {
                int bestTier = allVertex.Max(variant => variant.Tier);
                tierCandidates = allVertex.Where(variant => variant.Tier == bestTier).ToArray();
            }

            var expected = new HashSet<string>(allVertex.SelectMany(variant => variant.Keywords), StringComparer.Ordinal);
            expected.IntersectWith(enabledKeywords);

            int minExtra = int.MaxValue;
            var minimal = new List<Variant>();
            for (int i = 0; i < tierCandidates.Length; i++)
            {
                var candidate = tierCandidates[i];
                if (!expected.IsSubsetOf(candidate.Keywords))
                {
                    continue;
                }

                int extraCount = 0;
                bool excluded = false;
                for (int k = 0; k < candidate.Keywords.Length; k++)
                {
                    string kw = candidate.Keywords[k];
                    if (expected.Contains(kw))
                    {
                        continue;
                    }
                    if (IsExcludedVertexFallbackKeyword(kw))
                    {
                        excluded = true;
                        break;
                    }
                    extraCount++;
                }

                if (excluded || extraCount <= 0)
                {
                    continue;
                }

                if (extraCount < minExtra)
                {
                    minExtra = extraCount;
                    minimal.Clear();
                    minimal.Add(candidate);
                }
                else if (extraCount == minExtra)
                {
                    minimal.Add(candidate);
                }
            }

            if (minimal.Count < 2)
            {
                return false;
            }

            // Require at least two distinct extra-keyword combinations whose compiled vertex bytecode and
            // parameter layout are byte-for-byte identical, proving the vertex stage does not branch on them.
            var distinctKeywordSets = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < minimal.Count; i++)
            {
                distinctKeywordSets.Add(string.Join('\0', minimal[i].Keywords.Order(StringComparer.Ordinal)));
            }
            if (distinctKeywordSets.Count < 2)
            {
                return false;
            }

            var uniquePrograms = minimal
                .DistinctBy(variant => (variant.BlobIndex, variant.ParameterIndex, variant.ProgramType, variant.LegacyProgram))
                .ToArray();

            ShaderPreviewStage firstStage;
            try
            {
                firstStage = ReadStage(uniquePrograms[0], definition.Names);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
            {
                return false;
            }

            for (int i = 1; i < uniquePrograms.Length; i++)
            {
                ShaderPreviewStage otherStage;
                try
                {
                    otherStage = ReadStage(uniquePrograms[i], definition.Names);
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                {
                    return false;
                }

                if (!AreStagesIdentical(firstStage, otherStage))
                {
                    return false;
                }
            }

            selected = uniquePrograms[0];
            stage = firstStage;
            reportedKeywords = expected.Order(StringComparer.Ordinal).ToArray();
            return true;
        }

        private static bool IsExcludedVertexFallbackKeyword(string keyword) =>
            keyword is "INSTANCING_ON" or "DOTS_INSTANCING_ON" or "PROCEDURAL_INSTANCING_ON" or "UNITY_SINGLE_PASS_STEREO"
            || keyword.StartsWith("STEREO_", StringComparison.Ordinal);

        internal static bool AreStagesIdentical(ShaderPreviewStage a, ShaderPreviewStage b)
        {
            if (!a.Bytecode.AsSpan().SequenceEqual(b.Bytecode) ||
                a.Buffers.Length != b.Buffers.Length ||
                a.Textures.Length != b.Textures.Length ||
                a.StructuredBuffers.Length != b.StructuredBuffers.Length ||
                a.InlineSamplers.Length != b.InlineSamplers.Length ||
                a.Uavs.Length != b.Uavs.Length ||
                a.SpecializationConstants.Length != b.SpecializationConstants.Length)
            {
                return false;
            }

            var buffersA = a.Buffers.OrderBy(buf => buf.Slot).ThenBy(buf => buf.DescriptorSet).ThenBy(buf => buf.Name, StringComparer.Ordinal).ToArray();
            var buffersB = b.Buffers.OrderBy(buf => buf.Slot).ThenBy(buf => buf.DescriptorSet).ThenBy(buf => buf.Name, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < buffersA.Length; i++)
            {
                var ba = buffersA[i];
                var bb = buffersB[i];
                if (ba.Slot != bb.Slot || ba.Size != bb.Size || ba.DescriptorSet != bb.DescriptorSet ||
                    !string.Equals(ba.Name, bb.Name, StringComparison.Ordinal) ||
                    ba.Parameters.Length != bb.Parameters.Length ||
                    !AreInstancedArraysEqual(ba.InstancedArrays, bb.InstancedArrays))
                {
                    return false;
                }
                var paramsA = ba.Parameters.OrderBy(p => p.Offset).ThenBy(p => p.Name, StringComparer.Ordinal);
                var paramsB = bb.Parameters.OrderBy(p => p.Offset).ThenBy(p => p.Name, StringComparer.Ordinal);
                if (!paramsA.SequenceEqual(paramsB))
                {
                    return false;
                }
            }

            if (!a.Textures.OrderBy(t => t.Slot).ThenBy(t => t.DescriptorSet).ThenBy(t => t.Name, StringComparer.Ordinal)
                .SequenceEqual(b.Textures.OrderBy(t => t.Slot).ThenBy(t => t.DescriptorSet).ThenBy(t => t.Name, StringComparer.Ordinal)))
            {
                return false;
            }
            if (!a.StructuredBuffers.OrderBy(s => s.Slot).ThenBy(s => s.DescriptorSet).ThenBy(s => s.Name, StringComparer.Ordinal)
                .SequenceEqual(b.StructuredBuffers.OrderBy(s => s.Slot).ThenBy(s => s.DescriptorSet).ThenBy(s => s.Name, StringComparer.Ordinal)))
            {
                return false;
            }
            if (!a.InlineSamplers.OrderBy(s => s.Slot).ThenBy(s => s.Filter).ThenBy(s => s.WrapU).ThenBy(s => s.WrapV).ThenBy(s => s.WrapW).ThenBy(s => s.CompareMode)
                .SequenceEqual(b.InlineSamplers.OrderBy(s => s.Slot).ThenBy(s => s.Filter).ThenBy(s => s.WrapU).ThenBy(s => s.WrapV).ThenBy(s => s.WrapW).ThenBy(s => s.CompareMode)))
            {
                return false;
            }
            if (!a.Uavs.OrderBy(u => u.Slot).ThenBy(u => u.DescriptorSet).ThenBy(u => u.OriginalSlot).ThenBy(u => u.Name, StringComparer.Ordinal)
                .SequenceEqual(b.Uavs.OrderBy(u => u.Slot).ThenBy(u => u.DescriptorSet).ThenBy(u => u.OriginalSlot).ThenBy(u => u.Name, StringComparer.Ordinal)))
            {
                return false;
            }
            return a.SpecializationConstants.OrderBy(c => c.Slot).ThenBy(c => c.EncodedData).ThenBy(c => c.Name, StringComparer.Ordinal)
                .SequenceEqual(b.SpecializationConstants.OrderBy(c => c.Slot).ThenBy(c => c.EncodedData).ThenBy(c => c.Name, StringComparer.Ordinal));
        }

        private ProgramTable ReadProgramTable()
        {
            int api = Array.IndexOf(_shader.platforms, ShaderCompilerPlatform.D3D11);
            if (api < 0 || _shader.compressedBlob is not { } compressed || api >= _shader.offsets.Length ||
                api >= _shader.compressedLengths.Length || api >= _shader.decompressedLengths.Length)
            {
                throw new InvalidDataException("Missing serialized Direct3D 11 program data.");
            }
            var offsets = _shader.offsets[api];
            var lengths = _shader.compressedLengths[api];
            var sizes = _shader.decompressedLengths[api];
            int entrySize = ShaderSubProgramEntry.SerializedSize(_shader.version);
            if (offsets.Length == 0 || lengths.Length != offsets.Length || sizes.Length != offsets.Length ||
                (entrySize == 2 * sizeof(int) && offsets.Length != 1))
            {
                throw new InvalidDataException("Invalid serialized Direct3D 11 program segment table.");
            }
            var segments = new Lazy<byte[]>[offsets.Length];
            for (int i = 0; i < segments.Length; i++)
            {
                int segment = i;
                segments[i] = new Lazy<byte[]>(() => ReadSegment(compressed, offsets[segment], lengths[segment], sizes[segment], segment));
            }
            var table = segments[0].Value;
            if (table.Length < sizeof(int))
            {
                throw new InvalidDataException("Truncated serialized Direct3D 11 program table.");
            }
            int count = BinaryPrimitives.ReadInt32LittleEndian(table);
            if (count < 0 || count > (table.Length - sizeof(int)) / entrySize)
            {
                throw new InvalidDataException("Invalid serialized shader program table size.");
            }
            return new ProgramTable(segments, count, entrySize, sizeof(int) + count * entrySize);
        }

        private static byte[] ReadSegment(byte[] compressed, uint offset, uint length, uint size, int segment)
        {
            if (size is 0 or > MaxBlobBytes || length == 0 || (ulong)offset + length > (ulong)compressed.Length)
            {
                throw new InvalidDataException($"Invalid bounds for serialized Direct3D 11 program segment {segment}.");
            }
            var bytes = new byte[size];
            if (LZ4Codec.Decode(compressed.AsSpan((int)offset, (int)length), bytes) != bytes.Length)
            {
                throw new InvalidDataException($"Serialized Direct3D 11 program segment {segment} could not be decompressed.");
            }
            return bytes;
        }

        private BinaryReader OpenEntry(uint index)
        {
            var programs = _programs.Value;
            if (index >= programs.EntryCount)
            {
                throw new InvalidDataException($"Invalid serialized GPU program index {index}.");
            }
            int entryOffset = sizeof(int) + (int)index * programs.EntrySize;
            using var entryReader = new BinaryReader(new MemoryStream(programs.Segments[0].Value, entryOffset, programs.EntrySize, writable: false));
            var entry = new ShaderSubProgramEntry(entryReader, _shader.version);
            if ((uint)entry.Segment >= (uint)programs.Segments.Length)
            {
                throw new InvalidDataException($"Invalid segment {entry.Segment} for serialized GPU program {index}.");
            }
            var bytes = programs.Segments[entry.Segment].Value;
            int minOffset = entry.Segment == 0 ? programs.TableEnd : 0;
            if (entry.Offset < minOffset || (entry.Offset & 3) != 0 ||
                entry.Length <= 0 || entry.Offset > bytes.Length - entry.Length)
            {
                throw new InvalidDataException($"Invalid bounds for serialized GPU program {index}.");
            }
            return new BinaryReader(new MemoryStream(bytes, entry.Offset, entry.Length, writable: false));
        }

        private ShaderPreviewStage ReadStage(Variant variant, IReadOnlyDictionary<int, string> names)
        {
            var sub = variant.LegacyProgram;
            uint index = variant.BlobIndex;
            using var reader = OpenEntry(index);
            var code = new ShaderSubProgram(reader);
            var bytecode = DxbcDisassembler.GetBytecode(code.m_ProgramCode);
            if (code.m_ProgramType != variant.ProgramType)
            {
                throw new InvalidDataException($"GPU program {index} does not contain the declared Direct3D 11 stage.");
            }
            var specific = sub?.m_Parameters;
            var common = variant.CommonParameters;
            if ((specific != null || variant.ParameterIndex.HasValue) != (common != null))
            {
                throw new InvalidDataException("The stage has an incomplete common and per-variant parameter layout.");
            }

            string NameOf(int id) => ReadNameIndex(names, id);
            string TryNameOf(int id, string fallbackPrefix) => names.TryGetValue(id, out var n) ? n : $"{fallbackPrefix}_{id}";

            EmbeddedBindings embedded;
            if (variant.ParameterIndex is uint parametersIndex)
            {
                if (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    ReadProgramChannels(reader);
                    if (reader.BaseStream.Position != reader.BaseStream.Length)
                    {
                        throw new InvalidDataException("Unexpected data after the player program channels.");
                    }
                }
                using var parameters = OpenEntry(parametersIndex);
                embedded = ReadPlayerBindings(parameters, decodeVulkanBindings: false);
            }
            else
            {
                embedded = code.m_ProgramCode.Length > 0 && code.m_ProgramCode[0] == 2 && reader.BaseStream.Position < reader.BaseStream.Length
                    ? ReadEmbeddedBindings(reader, decodeVulkanBindings: false)
                    : EmbeddedBindings.Empty;
            }

            var layoutList = Parameters(sub?.m_ConstantBuffers, p => p.m_ConstantBuffers)
                .Select(ReadLayout)
                .Concat(embedded.Layouts)
                .ToList();

            // Fold any ungrouped vector/matrix parameters into a synthetic $Globals layout if present.
            var ungroupedParams = new List<ShaderPreviewParameter>();
            foreach (var v in Parameters(sub?.m_VectorParams, p => p.m_VectorParams))
            {
                ungroupedParams.Add(new ShaderPreviewParameter(NameOf(v.m_NameIndex), v.m_Type, 1, v.m_Dim, false, ReadArraySize(v.m_ArraySize), v.m_Index));
            }
            foreach (var m in Parameters(sub?.m_MatrixParams, p => p.m_MatrixParams))
            {
                ungroupedParams.Add(new ShaderPreviewParameter(NameOf(m.m_NameIndex), m.m_Type, m.m_RowCount, 4, true, ReadArraySize(m.m_ArraySize), m.m_Index));
            }
            if (ungroupedParams.Count > 0)
            {
                int computedSize = ComputeMinimumBufferSize(ungroupedParams);
                layoutList.Add(new ConstantBufferLayout("$Globals", computedSize, true, ungroupedParams.ToArray()));
            }

            var constants = layoutList
                .GroupBy(layout => layout.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            var buffers = new List<ShaderPreviewBuffer>();
            var slots = new HashSet<int>();
            var bindings = Parameters(sub?.m_ConstantBufferBindings, p => p.m_ConstantBufferBindings)
                .Select(binding => (Name: NameOf(binding.m_NameIndex), Slot: binding.m_Index))
                .Concat(embedded.Buffers.Select(b => (b.Name, b.Slot))).Distinct();
            foreach (var (name, slot) in bindings)
            {
                if (slot is < 0 or >= 14 || !slots.Add(slot) || !constants.Remove(name, out var layouts) ||
                    layouts.Count(layout => !layout.IsPartial) > 1)
                {
                    throw new InvalidDataException($"Invalid constant buffer binding '{name}'.");
                }
                int size = layouts.Max(layout => layout.Size);
                if (size is <= 0 or > 65536)
                {
                    throw new InvalidDataException($"Invalid constant buffer size for '{name}'.");
                }
                var parameters = MergeConstantBufferParameters(name, layouts);
                var instancedArrays = MergeConstantBufferInstancedArrays(layouts);
                buffers.Add(new ShaderPreviewBuffer(name, slot, size, parameters)
                {
                    InstancedArrays = instancedArrays
                });
            }
            if (constants.Values.SelectMany(layouts => layouts).Any(layout => layout.Parameters.Length != 0))
            {
                throw new InvalidDataException("The stage contains constants with no buffer binding.");
            }

            var textures = Parameters(sub?.m_TextureParams, p => p.m_TextureParams)
                .Select(binding => ReadTextureBinding(NameOf(binding.m_NameIndex), binding.m_Index, binding.m_SamplerIndex, binding.m_Dim, binding.m_MultiSampled))
                .Concat(embedded.Textures.Select(t => t.Binding))
                .Distinct()
                .ToArray();
            var samplers = Parameters(sub?.m_Samplers, p => p.m_Samplers)
                .Select(binding => ReadInlineSampler(binding.sampler, binding.bindPoint))
                .Concat(embedded.Samplers.Select(s => s.Binding))
                .Distinct()
                .ToArray();
            var structuredBuffers = Parameters(sub?.m_BufferParams, p => p.m_BufferParams)
                .Select(binding => new ShaderPreviewStructuredBufferBinding(NameOf(binding.m_NameIndex), binding.m_Index))
                .Concat(embedded.StructuredBuffers.Select(b => new ShaderPreviewStructuredBufferBinding(b.Name, b.Slot)))
                .Distinct()
                .ToArray();
            var uavs = Parameters(sub?.m_UAVParams, p => p.m_UAVParams)
                .Select(binding => new ShaderPreviewUavBinding(NameOf(binding.m_NameIndex), binding.m_Index, binding.m_OriginalIndex))
                .Concat(embedded.Uavs.Select(u => u.Binding))
                .Distinct()
                .ToArray();
            var specConstants = (common?.m_SpecializationConstantParams ?? [])
                .Concat(specific?.m_SpecializationConstantParams ?? [])
                .Select(p => new ShaderPreviewSpecializationConstant(
                    TryNameOf(p.NameIndex, "spec"),
                    unchecked((int)p.Binding.Slot),
                    p.Binding.EncodedData))
                .Concat(embedded.SpecializationConstants)
                .Distinct()
                .ToArray();
            return new ShaderPreviewStage(bytecode.ToArray(), buffers.ToArray(), textures)
            {
                StructuredBuffers = structuredBuffers,
                InlineSamplers = samplers,
                Uavs = uavs,
                SpecializationConstants = specConstants
            };

            // Unity 2020.3.2 and later share bindings across the variants of a stage.
            IEnumerable<T> Parameters<T>(T[]? legacy, Func<SerializedProgramParameters, T[]> select) =>
                common == null ? (legacy ?? []) : specific == null ? select(common) : select(common).Concat(select(specific));

            ConstantBufferLayout ReadLayout(ConstantBuffer buffer) =>
                ReadConstantBufferLayout(buffer, NameOf);
        }

        internal static ConstantBufferLayout ReadConstantBufferLayout(ConstantBuffer buffer, Func<int, string> nameOf)
        {
            string name = nameOf(buffer.m_NameIndex);
            var parameters = new List<ShaderPreviewParameter>(
                buffer.m_MatrixParams.Length + buffer.m_VectorParams.Length);
            List<ShaderPreviewInstancedArray>? instancedArrays = null;

            foreach (var m in buffer.m_MatrixParams)
            {
                var param = new ShaderPreviewParameter(
                    nameOf(m.m_NameIndex), m.m_Type, m.m_RowCount, 4, true, ReadArraySize(m.m_ArraySize), m.m_Index);
                parameters.Add(param);
                TryAddPlainInstancedArray(name, param, ref instancedArrays);
            }

            foreach (var v in buffer.m_VectorParams)
            {
                var param = new ShaderPreviewParameter(
                    nameOf(v.m_NameIndex), v.m_Type, 1, v.m_Dim, false, ReadArraySize(v.m_ArraySize), v.m_Index);
                parameters.Add(param);
                TryAddPlainInstancedArray(name, param, ref instancedArrays);
            }

            foreach (var s in buffer.m_StructParams)
            {
                string structName = nameOf(s.m_NameIndex);
                var members = new List<ShaderPreviewParameter>(s.m_MatrixParams.Length + s.m_VectorParams.Length);
                foreach (var m in s.m_MatrixParams)
                {
                    members.Add(new ShaderPreviewParameter(
                        nameOf(m.m_NameIndex), m.m_Type, m.m_RowCount, 4, true, ReadArraySize(m.m_ArraySize), m.m_Index));
                }
                foreach (var v in s.m_VectorParams)
                {
                    members.Add(new ShaderPreviewParameter(
                        nameOf(v.m_NameIndex), v.m_Type, 1, v.m_Dim, false, ReadArraySize(v.m_ArraySize), v.m_Index));
                }
                UnfoldStructMembers(parameters, ref instancedArrays, name, structName, s.m_Index, s.m_ArraySize, s.m_StructSize, members);
            }

            return new ConstantBufferLayout(name, buffer.m_Size, buffer.m_IsPartialCB, parameters.ToArray(),
                instancedArrays?.ToArray());
        }

        internal static void UnfoldStructMembers(
            List<ShaderPreviewParameter> destination,
            string structName,
            int structBaseOffset,
            int structArraySize,
            int structSize,
            IReadOnlyList<ShaderPreviewParameter> members)
        {
            List<ShaderPreviewInstancedArray>? unused = null;
            UnfoldStructMembersCore(destination, ref unused, bufferName: string.Empty, structName,
                structBaseOffset, structArraySize, structSize, members, allowInstancedCompaction: false);
        }

        internal static void UnfoldStructMembers(
            List<ShaderPreviewParameter> destination,
            ref List<ShaderPreviewInstancedArray>? instancedArrays,
            string bufferName,
            string structName,
            int structBaseOffset,
            int structArraySize,
            int structSize,
            IReadOnlyList<ShaderPreviewParameter> members) =>
            UnfoldStructMembersCore(destination, ref instancedArrays, bufferName, structName,
                structBaseOffset, structArraySize, structSize, members, allowInstancedCompaction: true);

        private static void UnfoldStructMembersCore(
            List<ShaderPreviewParameter> destination,
            ref List<ShaderPreviewInstancedArray>? instancedArrays,
            string bufferName,
            string structName,
            int structBaseOffset,
            int structArraySize,
            int structSize,
            IReadOnlyList<ShaderPreviewParameter> members,
            bool allowInstancedCompaction)
        {
            int count = ReadArraySize(structArraySize);
            if (members.Count == 0)
            {
                return;
            }

            bool membersAreAbsolute = structBaseOffset > 0 && structSize > 0
                && members.All(m => m.Offset >= structBaseOffset && m.Offset < structBaseOffset + structSize);

            int stride = structSize;
            if (stride <= 0 && count > 1)
            {
                int maxEnd = 0;
                foreach (var m in members)
                {
                    int rel = membersAreAbsolute ? m.Offset - structBaseOffset : m.Offset;
                    int width = m.IsMatrix ? m.Rows * 16 : m.Columns * sizeof(float);
                    int elemStride = m.IsMatrix ? width : 16;
                    int end = rel + (ReadArraySize(m.ArraySize) - 1) * elemStride + width;
                    if (end > maxEnd)
                    {
                        maxEnd = end;
                    }
                }
                stride = (maxEnd + 15) & ~15;
            }

            if (allowInstancedCompaction && IsInstancedStructArray(bufferName, structName, count))
            {
                var instMembers = new ShaderPreviewInstancedMember[members.Count];
                for (int i = 0; i < members.Count; i++)
                {
                    var member = members[i];
                    int relOffset = membersAreAbsolute ? member.Offset - structBaseOffset : member.Offset;
                    int memberArraySize = ReadArraySize(member.ArraySize);
                    string cleanName = StripStructPrefix(structName, member.Name);
                    instMembers[i] = new ShaderPreviewInstancedMember(
                        cleanName, member.Type, member.Rows, member.Columns, member.IsMatrix, memberArraySize, relOffset);
                    string fullName = FormatStructMemberName(structName, member.Name, count, 0);
                    destination.Add(member with
                    {
                        Name = fullName,
                        ArraySize = memberArraySize,
                        Offset = structBaseOffset + relOffset
                    });
                }
                instancedArrays ??= [];
                instancedArrays.Add(new ShaderPreviewInstancedArray(structName, structBaseOffset, stride, count, instMembers));
                return;
            }

            for (int element = 0; element < count; element++)
            {
                int elementOffset = structBaseOffset + element * stride;
                foreach (var member in members)
                {
                    int relOffset = membersAreAbsolute ? member.Offset - structBaseOffset : member.Offset;
                    string fullName = FormatStructMemberName(structName, member.Name, count, element);
                    destination.Add(member with
                    {
                        Name = fullName,
                        ArraySize = ReadArraySize(member.ArraySize),
                        Offset = elementOffset + relOffset
                    });
                }
            }
        }

        internal static bool IsInstancedStructArray(string bufferName, string structName, int arrayCount)
        {
            if (arrayCount <= 1)
            {
                return false;
            }
            if (bufferName.StartsWith("UnityInstancing_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (structName.EndsWith("Array", StringComparison.Ordinal) &&
                (structName.StartsWith("unity_", StringComparison.OrdinalIgnoreCase) || arrayCount >= 8))
            {
                return true;
            }
            return arrayCount >= 16;
        }

        internal static bool IsPlainInstancedArrayParameter(string bufferName, ShaderPreviewParameter param)
        {
            if (param.ArraySize <= 1)
            {
                return false;
            }
            if (bufferName.StartsWith("UnityInstancing_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return param.Name.EndsWith("Array", StringComparison.Ordinal) &&
                (param.Name.StartsWith("unity_", StringComparison.Ordinal) || param.Name.StartsWith("_", StringComparison.Ordinal));
        }

        private static void TryAddPlainInstancedArray(
            string bufferName,
            ShaderPreviewParameter param,
            ref List<ShaderPreviewInstancedArray>? instancedArrays)
        {
            if (!IsPlainInstancedArrayParameter(bufferName, param))
            {
                return;
            }
            int elementStride = param.IsMatrix ? param.Rows * 16 : 16;
            instancedArrays ??= [];
            instancedArrays.Add(new ShaderPreviewInstancedArray(
                param.Name,
                param.Offset,
                elementStride,
                param.ArraySize,
                [
                    new ShaderPreviewInstancedMember(
                        param.Name, param.Type, param.Rows, param.Columns, param.IsMatrix, 1, 0)
                ]));
        }

        private static string StripStructPrefix(string structName, string memberName)
        {
            if (!string.IsNullOrEmpty(structName) && memberName.StartsWith(structName + ".", StringComparison.Ordinal))
            {
                return memberName[(structName.Length + 1)..];
            }
            return memberName;
        }

        internal static ShaderPreviewInstancedArray[] MergeConstantBufferInstancedArrays(IEnumerable<ConstantBufferLayout> layouts)
        {
            List<ShaderPreviewInstancedArray>? merged = null;
            foreach (var layout in layouts)
            {
                if (layout.InstancedArrays is not { Length: > 0 } arrays)
                {
                    continue;
                }
                merged ??= [];
                foreach (var arr in arrays)
                {
                    bool duplicate = false;
                    for (int i = 0; i < merged.Count; i++)
                    {
                        var existing = merged[i];
                        if (string.Equals(existing.Name, arr.Name, StringComparison.Ordinal) &&
                            existing.BaseOffset == arr.BaseOffset &&
                            existing.ElementStride == arr.ElementStride &&
                            existing.MaxInstances == arr.MaxInstances)
                        {
                            if (arr.Members.Length > existing.Members.Length)
                            {
                                merged[i] = arr;
                            }
                            duplicate = true;
                            break;
                        }
                    }
                    if (!duplicate)
                    {
                        merged.Add(arr);
                    }
                }
            }
            return merged == null ? [] : merged.ToArray();
        }

        private static bool AreInstancedArraysEqual(ShaderPreviewInstancedArray[]? a, ShaderPreviewInstancedArray[]? b)
        {
            int lenA = a?.Length ?? 0;
            int lenB = b?.Length ?? 0;
            if (lenA != lenB)
            {
                return false;
            }
            if (lenA == 0)
            {
                return true;
            }
            var orderedA = a!.OrderBy(x => x.BaseOffset).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
            var orderedB = b!.OrderBy(x => x.BaseOffset).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < lenA; i++)
            {
                var ia = orderedA[i];
                var ib = orderedB[i];
                if (!string.Equals(ia.Name, ib.Name, StringComparison.Ordinal) ||
                    ia.BaseOffset != ib.BaseOffset ||
                    ia.ElementStride != ib.ElementStride ||
                    ia.MaxInstances != ib.MaxInstances ||
                    !ia.Members.SequenceEqual(ib.Members))
                {
                    return false;
                }
            }
            return true;
        }

        private static string FormatStructMemberName(string structName, string memberName, int arrayCount, int elementIndex)
        {
            if (string.IsNullOrEmpty(structName))
            {
                return arrayCount > 1 ? $"[{elementIndex}].{memberName}" : memberName;
            }

            string suffix = memberName;
            if (memberName.StartsWith(structName + ".", StringComparison.Ordinal))
            {
                suffix = memberName[(structName.Length + 1)..];
            }
            else if (memberName.StartsWith(structName + "[", StringComparison.Ordinal))
            {
                return memberName;
            }

            return arrayCount > 1
                ? $"{structName}[{elementIndex}].{suffix}"
                : $"{structName}.{suffix}";
        }

        internal static ShaderPreviewParameter[] MergeConstantBufferParameters(string bufferName, IEnumerable<ConstantBufferLayout> layouts)
        {
            var byOffset = new Dictionary<int, ShaderPreviewParameter>();
            foreach (var parameter in layouts.SelectMany(layout => layout.Parameters))
            {
                if (!byOffset.TryGetValue(parameter.Offset, out var existing))
                {
                    byOffset.Add(parameter.Offset, parameter);
                    continue;
                }

                bool compatible = string.Equals(existing.Name, parameter.Name, StringComparison.Ordinal)
                    && existing.Rows == parameter.Rows
                    && existing.Columns == parameter.Columns
                    && existing.IsMatrix == parameter.IsMatrix
                    && existing.ArraySize == parameter.ArraySize;
                if (!compatible)
                {
                    throw new InvalidDataException($"Constant buffer '{bufferName}' has conflicting declarations for offset {parameter.Offset} ('{existing.Name}' vs '{parameter.Name}').");
                }
            }

            return byOffset.Values.ToArray();
        }

        private static int ComputeMinimumBufferSize(IReadOnlyList<ShaderPreviewParameter> parameters)
        {
            int maxEnd = 0;
            foreach (var p in parameters)
            {
                int width = p.IsMatrix ? p.Rows * 16 : p.Columns * sizeof(float);
                int stride = p.IsMatrix ? width : 16;
                int end = p.Offset + (ReadArraySize(p.ArraySize) - 1) * stride + width;
                if (end > maxEnd)
                {
                    maxEnd = end;
                }
            }
            return (maxEnd + 15) & ~15;
        }

        internal static EmbeddedBindings ReadPlayerBindings(BinaryReader reader, bool decodeVulkanBindings = false)
        {
            int version = reader.ReadInt32();
            return version switch
            {
                PlayerParamFormatUnity7 => ReadPlayerBindingsUnity7(reader, decodeVulkanBindings),
                PlayerParamFormat2020 => ReadPlayerBindings2020OrTuanjie(reader, isTuanjie: false, decodeVulkanBindings),
                PlayerParamFormatTuanjie2023 => ReadPlayerBindings2020OrTuanjie(reader, isTuanjie: true, decodeVulkanBindings),
                _ => throw new NotSupportedException($"Unsupported player shader parameter format {version}.")
            };
        }

        private static EmbeddedBindings ReadPlayerBindings2020OrTuanjie(BinaryReader reader, bool isTuanjie, bool decodeVulkanBindings)
        {
            int groupCount = ReadCount(reader, 64);
            var layouts = new List<ConstantBufferLayout>(groupCount);
            for (int i = 0; i < groupCount; i++)
            {
                string name = ReadString(reader);
                int size = ReadCount(reader, 65536);
                if (isTuanjie)
                {
                    _ = reader.ReadInt32(); // m_totalParameterCount
                }

                int paramCount = ReadCount(reader, 4096);
                var fields = new List<ShaderPreviewParameter>(paramCount);
                List<ShaderPreviewInstancedArray>? instancedArrays = null;
                for (int j = 0; j < paramCount; j++)
                {
                    var parameter = ReadProgramParameter(reader);
                    if (isTuanjie)
                    {
                        _ = reader.ReadInt32(); // m_IndexInCB
                    }
                    var normalized = parameter with { ArraySize = ReadArraySize(parameter.ArraySize) };
                    fields.Add(normalized);
                    TryAddPlainInstancedArray(name, normalized, ref instancedArrays);
                }

                int structCount = ReadCount(reader, 4096);
                for (int j = 0; j < structCount; j++)
                {
                    string structName = ReadString(reader);
                    int structIndex = reader.ReadInt32();
                    int structArraySize = ReadCount(reader, 4096);
                    int structSize = ReadCount(reader, 65536);
                    if (isTuanjie)
                    {
                        _ = reader.ReadInt32(); // m_IndexInCB
                    }
                    int memberCount = ReadCount(reader, 4096);
                    var members = new ShaderPreviewParameter[memberCount];
                    for (int k = 0; k < memberCount; k++)
                    {
                        var member = ReadProgramParameter(reader);
                        if (isTuanjie)
                        {
                            _ = reader.ReadInt32(); // m_IndexInCB
                        }
                        members[k] = member with { ArraySize = ReadArraySize(member.ArraySize) };
                    }
                    UnfoldStructMembers(fields, ref instancedArrays, name, structName, structIndex, structArraySize, structSize, members);
                }

                if (name.Length != 0 || size != 0 || fields.Count != 0)
                {
                    layouts.Add(new ConstantBufferLayout(name, size, true, fields.ToArray(), instancedArrays?.ToArray()));
                }
            }

            return ReadResourceList(reader, layouts, decodeVulkanBindings);
        }

        private static EmbeddedBindings ReadPlayerBindingsUnity7(BinaryReader reader, bool decodeVulkanBindings)
        {
            int specCount = ReadCount(reader, 256);
            var specConstants = new ShaderPreviewSpecializationConstant[specCount];
            for (int i = 0; i < specCount; i++)
            {
                string name = ReadString(reader);
                var binding = ReadUnity7Binding(reader, expectedKind: -1);
                specConstants[i] = new ShaderPreviewSpecializationConstant(name, binding.Slot, binding.Encoded);
            }
            var layouts = new ConstantBufferLayout[ReadCount(reader, 64)];
            for (int i = 0; i < layouts.Length; i++)
            {
                string name = ReadString(reader);
                int size = ReadCount(reader, 65536);
                var fields = new List<ShaderPreviewParameter>();
                List<ShaderPreviewInstancedArray>? instancedArrays = null;
                ReadUnity7Fields(reader, name, size, matrix: false, fields);
                ReadUnity7Fields(reader, name, size, matrix: true, fields);
                for (int f = 0; f < fields.Count; f++)
                {
                    TryAddPlainInstancedArray(name, fields[f], ref instancedArrays);
                }

                int structCount = ReadCount(reader, 4096);
                for (int j = 0; j < structCount; j++)
                {
                    string structName = ReadString(reader);
                    int structIndex = ReadCount(reader, size);
                    int structArraySize = ReadCount(reader, 4096);
                    int structSize = ReadCount(reader, 65536);
                    var members = new List<ShaderPreviewParameter>();
                    ReadUnity7Fields(reader, structName, size, matrix: false, members);
                    ReadUnity7Fields(reader, structName, size, matrix: true, members);
                    UnfoldStructMembers(fields, ref instancedArrays, name, structName, structIndex, structArraySize, structSize, members);
                }

                layouts[i] = new ConstantBufferLayout(name, size, true, fields.ToArray(), instancedArrays?.ToArray());
            }

            int maxSlot = decodeVulkanBindings ? 65536 : 128;
            int maxSamplerSlot = decodeVulkanBindings ? 65536 : 16;

            var textures = new EmbeddedTextureEntry[ReadCount(reader, 128)];
            for (int i = 0; i < textures.Length; i++)
            {
                string name = ReadString(reader);
                var texBind = ReadUnity7Binding(reader, expectedKind: 0x30);
                var sampBind = ReadUnity7Binding(reader, expectedKind: 0x50);
                int rawDim = reader.ReadInt32();
                bool multiSampled = (rawDim & 1) != 0;
                int dim = rawDim >> 1;
                DecodeSlot(texBind.Slot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                int samplerSlot = sampBind.Slot == -1
                    ? -1
                    : (decodeVulkanBindings ? (int)(unchecked((uint)sampBind.Slot) & 0xFFFFu) : sampBind.Slot);
                textures[i] = new EmbeddedTextureEntry(
                    ReadTextureBinding(name, slot, samplerSlot, dim, multiSampled, descriptorSet, maxSlot, maxSamplerSlot),
                    stageMask);
            }

            var structuredBuffers = new EmbeddedResourceBinding[ReadCount(reader, 128)];
            for (int i = 0; i < structuredBuffers.Length; i++)
            {
                string name = ReadString(reader);
                var bind = ReadUnity7Binding(reader, expectedKind: -1);
                DecodeSlot(bind.Slot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                structuredBuffers[i] = new EmbeddedResourceBinding(name, slot, descriptorSet, stageMask);
            }

            var buffers = new EmbeddedResourceBinding[ReadCount(reader, 64)];
            for (int i = 0; i < buffers.Length; i++)
            {
                string name = ReadString(reader);
                var bind = ReadUnity7Binding(reader, expectedKind: 0);
                DecodeSlot(bind.Slot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                buffers[i] = new EmbeddedResourceBinding(name, slot, descriptorSet, stageMask);
            }

            var uavs = new EmbeddedUavEntry[ReadCount(reader, 64)];
            for (int i = 0; i < uavs.Length; i++)
            {
                string name = ReadString(reader);
                var bind = ReadUnity7Binding(reader, expectedKind: -1);
                var orig = ReadUnity7Binding(reader, expectedKind: -1);
                DecodeSlot(bind.Slot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                uavs[i] = new EmbeddedUavEntry(
                    new ShaderPreviewUavBinding(name, slot, orig.Slot) { DescriptorSet = descriptorSet },
                    stageMask);
            }

            var samplers = new EmbeddedSamplerEntry[ReadCount(reader, 64)];
            for (int i = 0; i < samplers.Length; i++)
            {
                uint encodedSampler = reader.ReadUInt32();
                var bind = ReadUnity7Binding(reader, expectedKind: -1);
                DecodeSlot(bind.Slot, decodeVulkanBindings, out int slot, out _, out byte stageMask);
                samplers[i] = new EmbeddedSamplerEntry(ReadInlineSampler(encodedSampler, slot, maxSamplerSlot), stageMask);
            }

            if (reader.BaseStream.Position != reader.BaseStream.Length)
            {
                throw new InvalidDataException("Unexpected data after player shader bindings.");
            }
            return new EmbeddedBindings(layouts, buffers, textures, structuredBuffers, uavs, samplers, specConstants);
        }

        private static void ReadUnity7Fields(BinaryReader reader, string ownerName, int size, bool matrix, List<ShaderPreviewParameter> fields)
        {
            int fieldCount = ReadCount(reader, 4096);
            for (int j = 0; j < fieldCount; j++)
            {
                string field = ReadString(reader);
                int dimension = reader.ReadInt32();
                if (dimension is < 1 or > 4)
                {
                    throw new NotSupportedException($"Unsupported player shader field layout {dimension} for '{field}'.");
                }
                int count = ReadArraySize(ReadCount(reader, 4096));
                int offset = ReadCount(reader, size);
                int width = matrix ? dimension * 16 : dimension * sizeof(float);
                int stride = matrix ? width : 16;
                if (size > 0 && offset + (count - 1) * stride + width > size)
                {
                    throw new InvalidDataException($"Shader field '{field}' exceeds constant buffer '{ownerName}'.");
                }
                fields.Add(new ShaderPreviewParameter(field, 0, matrix ? dimension : 1, matrix ? 4 : dimension, matrix, count, offset));
            }
        }

        private static (uint Encoded, int Slot) ReadUnity7Binding(BinaryReader reader, int expectedKind)
        {
            uint encoded = reader.ReadUInt32();
            int slot = reader.ReadInt32();
            uint extra = reader.ReadUInt32();
            if (extra != 0 && expectedKind >= 0 && slot != -1)
            {
                throw new NotSupportedException($"Unsupported player shader resource binding extra data 0x{extra:X8} (0x{encoded:X8}).");
            }
            if (expectedKind >= 0 && slot != -1 && (encoded >> 24) != (uint)expectedKind)
            {
                throw new NotSupportedException($"Unsupported player shader resource binding 0x{encoded:X8}.");
            }
            return (encoded, slot);
        }

        internal static EmbeddedBindings ReadEmbeddedBindings(BinaryReader reader, bool decodeVulkanBindings = false)
        {
            // The extended program stores the rest of each layout and the per-program bindings after bytecode.
            ReadProgramChannels(reader);
            int groupCount = ReadCount(reader, 64);
            var layouts = new List<ConstantBufferLayout>(groupCount);
            for (int i = 0; i < groupCount; i++)
            {
                string name = ReadString(reader);
                int size = ReadCount(reader, 65536);
                int paramCount = ReadCount(reader, 4096);
                var fields = new List<ShaderPreviewParameter>(paramCount);
                List<ShaderPreviewInstancedArray>? instancedArrays = null;
                for (int j = 0; j < paramCount; j++)
                {
                    var parameter = ReadProgramParameter(reader);
                    var normalized = parameter with { ArraySize = ReadArraySize(parameter.ArraySize) };
                    fields.Add(normalized);
                    TryAddPlainInstancedArray(name, normalized, ref instancedArrays);
                }

                int structCount = ReadCount(reader, 4096);
                for (int j = 0; j < structCount; j++)
                {
                    string structName = ReadString(reader);
                    int structIndex = reader.ReadInt32();
                    int structArraySize = ReadCount(reader, 4096);
                    int structSize = ReadCount(reader, 65536);
                    int memberCount = ReadCount(reader, 4096);
                    var members = new ShaderPreviewParameter[memberCount];
                    for (int k = 0; k < memberCount; k++)
                    {
                        var member = ReadProgramParameter(reader);
                        members[k] = member with { ArraySize = ReadArraySize(member.ArraySize) };
                    }
                    UnfoldStructMembers(fields, ref instancedArrays, name, structName, structIndex, structArraySize, structSize, members);
                }

                if (name.Length != 0 || size != 0 || fields.Count != 0)
                {
                    layouts.Add(new ConstantBufferLayout(name, size, true, fields.ToArray(), instancedArrays?.ToArray()));
                }
            }

            return ReadResourceList(reader, layouts, decodeVulkanBindings);
        }

        private static EmbeddedBindings ReadResourceList(
            BinaryReader reader,
            List<ConstantBufferLayout> layouts,
            bool decodeVulkanBindings)
        {
            int resourceCount = ReadCount(reader, 256);
            int maxSlot = decodeVulkanBindings ? 65536 : 128;
            int maxSamplerSlot = decodeVulkanBindings ? 65536 : 16;

            var buffers = new List<EmbeddedResourceBinding>();
            var textures = new List<EmbeddedTextureEntry>();
            var structuredBuffers = new List<EmbeddedResourceBinding>();
            var uavs = new List<EmbeddedUavEntry>();
            var samplers = new List<EmbeddedSamplerEntry>();

            for (int i = 0; i < resourceCount; i++)
            {
                string name = ReadString(reader);
                int kind = reader.ReadInt32();
                int rawSlot = reader.ReadInt32();
                int extra = reader.ReadInt32();
                DecodeSlot(rawSlot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                switch (kind)
                {
                    case 0:
                    {
                        // The texture dimension is stored above the multisample flag.
                        int rawDim = reader.ReadInt32();
                        bool multiSampled = (rawDim & 1) != 0;
                        int dim = rawDim >> 1;
                        int samplerSlot = extra == -1
                            ? -1
                            : (decodeVulkanBindings ? (int)(unchecked((uint)extra) & 0xFFFFu) : extra);
                        textures.Add(new EmbeddedTextureEntry(
                            ReadTextureBinding(name, slot, samplerSlot, dim, multiSampled, descriptorSet, maxSlot, maxSamplerSlot),
                            stageMask));
                        break;
                    }
                    case 1:
                        buffers.Add(new EmbeddedResourceBinding(name, slot, descriptorSet, stageMask));
                        break;
                    case 2 when slot >= 0 && slot < maxSlot:
                        structuredBuffers.Add(new EmbeddedResourceBinding(name, slot, descriptorSet, stageMask));
                        break;
                    case 3 when slot >= 0 && slot < maxSlot:
                        uavs.Add(new EmbeddedUavEntry(
                            new ShaderPreviewUavBinding(name, slot, extra) { DescriptorSet = descriptorSet },
                            stageMask));
                        break;
                    case 4:
                        samplers.Add(new EmbeddedSamplerEntry(ReadInlineSampler(unchecked((uint)extra), slot, maxSamplerSlot), stageMask));
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported embedded shader resource '{name}' (type {kind}, slot {rawSlot}).");
                }
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length)
            {
                throw new InvalidDataException("The shader program contains extra binding data.");
            }
            return new EmbeddedBindings(layouts, buffers, textures, structuredBuffers, uavs, samplers, []);
        }

        internal static void DecodeSlot(int rawSlot, bool decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask)
        {
            if (decodeVulkanBindings && rawSlot != -1)
            {
                uint u = unchecked((uint)rawSlot);
                slot = (int)(u & 0xFFFFu);
                descriptorSet = (int)((u >> 16) & 0xFFu);
                stageMask = (byte)((u >> 24) & 0xFFu);
            }
            else
            {
                slot = rawSlot;
                descriptorSet = 0;
                stageMask = 0;
            }
        }

        private static ShaderPreviewTextureBinding ReadTextureBinding(
            string name,
            int slot,
            int sampler,
            int dimension,
            bool multiSampled = false,
            int descriptorSet = 0,
            int maxSlot = 128,
            int maxSamplerSlot = 16)
        {
            var textureDimension = (ShaderPreviewTextureDimension)dimension;
            if (slot < 0 || slot >= maxSlot || sampler < -1 || sampler >= maxSamplerSlot || !Enum.IsDefined(textureDimension))
            {
                throw new NotSupportedException($"Unsupported shader texture '{name}' (dimension {dimension}, slot {slot}, sampler {sampler}).");
            }
            return new ShaderPreviewTextureBinding(name, slot, sampler, textureDimension)
            {
                IsMultiSampled = multiSampled,
                DescriptorSet = descriptorSet
            };
        }

        // The serialized layout uses a zero array count for single parameters.
        internal static int ReadArraySize(int size) => size <= 0 ? 1 : size;
    }
}
