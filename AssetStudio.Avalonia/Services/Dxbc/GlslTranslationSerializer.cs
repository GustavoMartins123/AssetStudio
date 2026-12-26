using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio.Avalonia.Services.Dxbc;

/// <summary>
/// Immutable snapshot of a translated GLSL graphics pipeline safe to share across threads
/// and persist to disk without exposing mutable binding lists.
/// </summary>
internal sealed record ImmutableGlslGraphicsTranslation(
    GlslTargetProfile Profile,
    TranslatedGlslStage Vertex,
    TranslatedGlslStage? Fragment,
    TranslatedGlslStage? Geometry,
    TranslatedGlslStage? TessControl,
    TranslatedGlslStage? TessEvaluation,
    bool UsesSynthesizedLayerGeometryShader,
    ImmutableArray<GlslVertexInputBinding> VertexInputs,
    ImmutableArray<GlslUniformBufferBinding> UniformBuffers,
    ImmutableArray<GlslCombinedSamplerBinding> CombinedSamplers,
    ImmutableArray<GlslStorageBufferBinding> StorageBuffers,
    ImmutableArray<GlslFragmentOutputBinding> FragmentOutputs,
    bool WritesDepth,
    int TessellationControlPoints)
{
    internal ImmutableArray<string> InterfaceDiagnostics { get; init; } = ImmutableArray<string>.Empty;

    internal static ImmutableGlslGraphicsTranslation FromTranslated(TranslatedGraphicsProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return new ImmutableGlslGraphicsTranslation(
            program.Profile,
            program.Vertex,
            program.Fragment,
            program.Geometry,
            program.TessControl,
            program.TessEvaluation,
            program.UsesSynthesizedLayerGeometryShader,
            ToImmutableArraySafe(program.VertexInputs),
            ToImmutableArraySafe(program.UniformBuffers),
            ToImmutableArraySafe(program.CombinedSamplers),
            ToImmutableArraySafe(program.StorageBuffers),
            ToImmutableArraySafe(program.FragmentOutputs),
            program.WritesDepth,
            program.TessellationControlPoints)
        {
            InterfaceDiagnostics = ToImmutableArraySafe(program.InterfaceDiagnostics)
        };
    }

    internal TranslatedGraphicsProgram ToTranslatedGraphicsProgram() =>
        new(
            Profile,
            Vertex,
            Fragment,
            Geometry,
            TessControl,
            TessEvaluation,
            UsesSynthesizedLayerGeometryShader,
            VertexInputs,
            UniformBuffers,
            CombinedSamplers,
            StorageBuffers,
            FragmentOutputs,
            WritesDepth,
            TessellationControlPoints)
        {
            InterfaceDiagnostics = InterfaceDiagnostics.IsDefaultOrEmpty ? [] : InterfaceDiagnostics
        };

    internal long EstimateByteSize()
    {
        long bytes = EstimateStageBytes(Vertex)
            + EstimateStageBytes(Fragment)
            + EstimateStageBytes(Geometry)
            + EstimateStageBytes(TessControl)
            + EstimateStageBytes(TessEvaluation);
        bytes += (long)VertexInputs.Length * 64L;
        bytes += (long)UniformBuffers.Length * 64L;
        bytes += (long)CombinedSamplers.Length * 80L;
        bytes += (long)StorageBuffers.Length * 80L;
        bytes += (long)FragmentOutputs.Length * 48L;
        if (!InterfaceDiagnostics.IsDefaultOrEmpty)
        {
            for (int i = 0; i < InterfaceDiagnostics.Length; i++)
            {
                bytes += InterfaceDiagnostics[i] != null ? (long)InterfaceDiagnostics[i].Length * sizeof(char) : 0L;
            }
        }
        return bytes;
    }

    private static long EstimateStageBytes(TranslatedGlslStage? stage) =>
        stage?.GlslSource != null ? (long)stage.GlslSource.Length * sizeof(char) : 0L;

    private static ImmutableArray<T> ToImmutableArraySafe<T>(IReadOnlyList<T>? list) =>
        list == null || list.Count == 0 ? ImmutableArray<T>.Empty : list.ToImmutableArray();
}

/// <summary>
/// Immutable snapshot of a translated GLSL compute shader safe to share across threads
/// and persist to disk without exposing mutable binding lists.
/// </summary>
internal sealed record ImmutableGlslComputeTranslation(
    GlslTargetProfile Profile,
    TranslatedGlslStage Compute,
    uint ThreadsX,
    uint ThreadsY,
    uint ThreadsZ,
    ImmutableArray<GlslUniformBufferBinding> UniformBuffers,
    ImmutableArray<GlslCombinedSamplerBinding> CombinedSamplers,
    ImmutableArray<GlslStorageBufferBinding> StorageBuffers,
    ImmutableArray<GlslImageBinding> Images)
{
    internal static ImmutableGlslComputeTranslation FromTranslated(TranslatedComputeProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return new ImmutableGlslComputeTranslation(
            program.Profile,
            program.Compute,
            program.ThreadsX,
            program.ThreadsY,
            program.ThreadsZ,
            ToImmutableArraySafe(program.UniformBuffers),
            ToImmutableArraySafe(program.CombinedSamplers),
            ToImmutableArraySafe(program.StorageBuffers),
            ToImmutableArraySafe(program.Images));
    }

    internal TranslatedComputeProgram ToTranslatedComputeProgram() =>
        new(
            Profile,
            Compute,
            ThreadsX,
            ThreadsY,
            ThreadsZ,
            UniformBuffers,
            CombinedSamplers,
            StorageBuffers,
            Images);

    internal long EstimateByteSize()
    {
        long bytes = Compute.GlslSource != null ? (long)Compute.GlslSource.Length * sizeof(char) : 0L;
        bytes += (long)UniformBuffers.Length * 64L;
        bytes += (long)CombinedSamplers.Length * 80L;
        bytes += (long)StorageBuffers.Length * 80L;
        bytes += (long)Images.Length * 80L;
        if (!Images.IsDefaultOrEmpty)
        {
            for (int i = 0; i < Images.Length; i++)
            {
                if (Images[i].ExplicitGlslFormat is { } fmt)
                {
                    bytes += (long)fmt.Length * sizeof(char);
                }
            }
        }
        return bytes;
    }

    private static ImmutableArray<T> ToImmutableArraySafe<T>(IReadOnlyList<T>? list) =>
        list == null || list.Count == 0 ? ImmutableArray<T>.Empty : list.ToImmutableArray();
}

/// <summary>
/// Compact binary serializer for immutable translated GLSL graphics and compute programs.
/// Performs strict stream bounds and enum validation without reflection or JSON overhead.
/// </summary>
internal static class GlslTranslationSerializer
{
    private const uint Magic = 0x4C534C47u;
    private const uint LegacyFormatVersion = 1u;
    private const uint FormatVersion = 2u;
    private const byte KindGraphics = 1;
    private const byte KindCompute = 2;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static byte[] SerializeGraphics(ImmutableGlslGraphicsTranslation translation)
    {
        ArgumentNullException.ThrowIfNull(translation);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true);

        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(KindGraphics);

        WriteProfile(writer, translation.Profile);
        WriteStage(writer, translation.Vertex);
        WriteNullableStage(writer, translation.Fragment);
        WriteNullableStage(writer, translation.Geometry);
        WriteNullableStage(writer, translation.TessControl);
        WriteNullableStage(writer, translation.TessEvaluation);
        writer.Write(translation.UsesSynthesizedLayerGeometryShader);
        WriteVertexInputs(writer, translation.VertexInputs);
        WriteUniformBuffers(writer, translation.UniformBuffers);
        WriteCombinedSamplers(writer, translation.CombinedSamplers);
        WriteStorageBuffers(writer, translation.StorageBuffers);
        WriteFragmentOutputs(writer, translation.FragmentOutputs);
        writer.Write(translation.WritesDepth);
        writer.Write(translation.TessellationControlPoints);
        WriteDiagnostics(writer, translation.InterfaceDiagnostics);

        writer.Flush();
        return stream.ToArray();
    }

    internal static bool TryDeserializeGraphics(
        byte[] data,
        [NotNullWhen(true)] out ImmutableGlslGraphicsTranslation? translation)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var stream = new MemoryStream(data, writable: false);
        return TryDeserializeGraphicsCore(stream, out translation);
    }

    internal static bool TryDeserializeGraphics(
        ReadOnlyMemory<byte> data,
        [NotNullWhen(true)] out ImmutableGlslGraphicsTranslation? translation)
    {
        using var stream = CreateReadStream(data);
        return TryDeserializeGraphicsCore(stream, out translation);
    }

    internal static bool TryDeserializeGraphics(
        ReadOnlySpan<byte> data,
        [NotNullWhen(true)] out ImmutableGlslGraphicsTranslation? translation)
    {
        using var stream = new MemoryStream(data.ToArray(), writable: false);
        return TryDeserializeGraphicsCore(stream, out translation);
    }

    private static bool TryDeserializeGraphicsCore(
        MemoryStream stream,
        [NotNullWhen(true)] out ImmutableGlslGraphicsTranslation? translation)
    {
        translation = null;
        try
        {
            using var reader = new BinaryReader(stream, StrictUtf8, leaveOpen: true);

            if (!ReadHeader(reader, stream, KindGraphics, out uint formatVersion))
            {
                return false;
            }

            var profile = ReadProfile(reader);
            var vertex = ReadStage(reader, stream);
            var fragment = ReadNullableStage(reader, stream);
            var geometry = ReadNullableStage(reader, stream);
            var tessControl = ReadNullableStage(reader, stream);
            var tessEvaluation = ReadNullableStage(reader, stream);
            bool usesSynthLayerGs = reader.ReadBoolean();
            var vertexInputs = ReadVertexInputs(reader, stream);
            var uniformBuffers = ReadUniformBuffers(reader, stream);
            var combinedSamplers = ReadCombinedSamplers(reader, stream);
            var storageBuffers = ReadStorageBuffers(reader, stream);
            var fragmentOutputs = ReadFragmentOutputs(reader, stream);
            bool writesDepth = reader.ReadBoolean();
            int tessControlPoints = reader.ReadInt32();
            ImmutableArray<string> interfaceDiagnostics = formatVersion >= FormatVersion
                ? ReadDiagnostics(reader, stream)
                : ImmutableArray<string>.Empty;

            if (stream.Position != stream.Length)
            {
                return false;
            }

            translation = new ImmutableGlslGraphicsTranslation(
                profile,
                vertex,
                fragment,
                geometry,
                tessControl,
                tessEvaluation,
                usesSynthLayerGs,
                vertexInputs,
                uniformBuffers,
                combinedSamplers,
                storageBuffers,
                fragmentOutputs,
                writesDepth,
                tessControlPoints)
            {
                InterfaceDiagnostics = interfaceDiagnostics
            };
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ArgumentException)
        {
            return false;
        }
    }

    internal static byte[] SerializeCompute(ImmutableGlslComputeTranslation translation)
    {
        ArgumentNullException.ThrowIfNull(translation);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true);

        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(KindCompute);

        WriteProfile(writer, translation.Profile);
        WriteStage(writer, translation.Compute);
        writer.Write(translation.ThreadsX);
        writer.Write(translation.ThreadsY);
        writer.Write(translation.ThreadsZ);
        WriteUniformBuffers(writer, translation.UniformBuffers);
        WriteCombinedSamplers(writer, translation.CombinedSamplers);
        WriteStorageBuffers(writer, translation.StorageBuffers);
        WriteImages(writer, translation.Images);

        writer.Flush();
        return stream.ToArray();
    }

    internal static bool TryDeserializeCompute(
        byte[] data,
        [NotNullWhen(true)] out ImmutableGlslComputeTranslation? translation)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var stream = new MemoryStream(data, writable: false);
        return TryDeserializeComputeCore(stream, out translation);
    }

    internal static bool TryDeserializeCompute(
        ReadOnlyMemory<byte> data,
        [NotNullWhen(true)] out ImmutableGlslComputeTranslation? translation)
    {
        using var stream = CreateReadStream(data);
        return TryDeserializeComputeCore(stream, out translation);
    }

    internal static bool TryDeserializeCompute(
        ReadOnlySpan<byte> data,
        [NotNullWhen(true)] out ImmutableGlslComputeTranslation? translation)
    {
        using var stream = new MemoryStream(data.ToArray(), writable: false);
        return TryDeserializeComputeCore(stream, out translation);
    }

    private static bool TryDeserializeComputeCore(
        MemoryStream stream,
        [NotNullWhen(true)] out ImmutableGlslComputeTranslation? translation)
    {
        translation = null;
        try
        {
            using var reader = new BinaryReader(stream, StrictUtf8, leaveOpen: true);

            if (!ReadHeader(reader, stream, KindCompute, out uint formatVersion))
            {
                return false;
            }

            var profile = ReadProfile(reader);
            var compute = ReadStage(reader, stream);
            uint threadsX = reader.ReadUInt32();
            uint threadsY = reader.ReadUInt32();
            uint threadsZ = reader.ReadUInt32();
            var uniformBuffers = ReadUniformBuffers(reader, stream);
            var combinedSamplers = ReadCombinedSamplers(reader, stream);
            var storageBuffers = ReadStorageBuffers(reader, stream);
            var images = ReadImages(reader, stream, includeExplicitFormat: formatVersion >= FormatVersion);

            if (stream.Position != stream.Length)
            {
                return false;
            }

            translation = new ImmutableGlslComputeTranslation(
                profile,
                compute,
                threadsX,
                threadsY,
                threadsZ,
                uniformBuffers,
                combinedSamplers,
                storageBuffers,
                images);
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ArgumentException)
        {
            return false;
        }
    }

    private static bool ReadHeader(BinaryReader reader, Stream stream, byte expectedKind, out uint formatVersion)
    {
        formatVersion = 0u;
        if (stream.Length < 9)
        {
            return false;
        }
        uint magic = reader.ReadUInt32();
        uint version = reader.ReadUInt32();
        byte kind = reader.ReadByte();
        if (magic != Magic || kind != expectedKind || (version != LegacyFormatVersion && version != FormatVersion))
        {
            return false;
        }
        formatVersion = version;
        return true;
    }

    private static void WriteProfile(BinaryWriter writer, GlslTargetProfile profile)
    {
        writer.Write(profile.GlslVersion);
        writer.Write(profile.UseClipControlZeroToOne);
        writer.Write(profile.SupportsShaderStorageBuffers);
        writer.Write(profile.SupportsComputeShaders);
        writer.Write(profile.SupportsVertexLayerOutput);
        writer.Write(profile.SupportsTextureQueryLevels);
        writer.Write(profile.FlipClipY);
        if (profile.TextureLimits is { } limits)
        {
            writer.Write(true);
            writer.Write(limits.Pixel);
            writer.Write(limits.Vertex);
            writer.Write(limits.Geometry);
            writer.Write(limits.Hull);
            writer.Write(limits.Domain);
            writer.Write(limits.Combined);
            writer.Write(limits.Bindless);
        }
        else
        {
            writer.Write(false);
        }
    }

    private static GlslTargetProfile ReadProfile(BinaryReader reader)
    {
        int glslVersion = reader.ReadInt32();
        bool clipZeroToOne = reader.ReadBoolean();
        bool supportsSsbo = reader.ReadBoolean();
        bool supportsCompute = reader.ReadBoolean();
        bool supportsVertexLayer = reader.ReadBoolean();
        bool supportsQueryLevels = reader.ReadBoolean();
        bool flipClipY = reader.ReadBoolean();
        GlslTextureLimits? limits = null;
        if (reader.ReadBoolean())
        {
            limits = new GlslTextureLimits(
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadBoolean());
        }

        return new GlslTargetProfile(
            glslVersion,
            clipZeroToOne,
            supportsSsbo,
            supportsCompute,
            supportsVertexLayer,
            supportsQueryLevels,
            flipClipY)
        {
            TextureLimits = limits
        };
    }

    private static void WriteStage(BinaryWriter writer, TranslatedGlslStage stage)
    {
        writer.Write((int)stage.Stage);
        WriteUtf8String(writer, stage.GlslSource);
    }

    private static void WriteNullableStage(BinaryWriter writer, TranslatedGlslStage? stage)
    {
        if (stage == null)
        {
            writer.Write(false);
            return;
        }
        writer.Write(true);
        WriteStage(writer, stage);
    }

    private static TranslatedGlslStage ReadStage(BinaryReader reader, Stream stream)
    {
        var stage = ReadEnum<DxbcShaderStage>(reader);
        string source = ReadUtf8String(reader, stream);
        return new TranslatedGlslStage(stage, source);
    }

    private static TranslatedGlslStage? ReadNullableStage(BinaryReader reader, Stream stream) =>
        reader.ReadBoolean() ? ReadStage(reader, stream) : null;

    private static void WriteVertexInputs(BinaryWriter writer, ImmutableArray<GlslVertexInputBinding> items)
    {
        writer.Write(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            writer.Write(item.Location);
            WriteUtf8String(writer, item.SemanticName);
            writer.Write(item.SemanticIndex);
            writer.Write(item.Register);
            writer.Write(item.ComponentCount);
            writer.Write((uint)item.ComponentType);
        }
    }

    private static ImmutableArray<GlslVertexInputBinding> ReadVertexInputs(BinaryReader reader, Stream stream)
    {
        int count = ReadBoundedCount(reader, stream, minBytesPerElement: 20);
        if (count == 0) return ImmutableArray<GlslVertexInputBinding>.Empty;
        var builder = ImmutableArray.CreateBuilder<GlslVertexInputBinding>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(new GlslVertexInputBinding(
                reader.ReadInt32(),
                ReadUtf8String(reader, stream),
                reader.ReadUInt32(),
                reader.ReadUInt32(),
                reader.ReadInt32(),
                ReadEnumUInt32<DxbcComponentType>(reader)));
        }
        return builder.MoveToImmutable();
    }

    private static void WriteUniformBuffers(BinaryWriter writer, ImmutableArray<GlslUniformBufferBinding> items)
    {
        writer.Write(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            writer.Write((int)item.Stage);
            writer.Write(item.DxbcSlot);
            WriteUtf8String(writer, item.GlslBlockName);
            writer.Write(item.BindingPoint);
            writer.Write(item.Vec4Count);
        }
    }

    private static ImmutableArray<GlslUniformBufferBinding> ReadUniformBuffers(BinaryReader reader, Stream stream)
    {
        int count = ReadBoundedCount(reader, stream, minBytesPerElement: 20);
        if (count == 0) return ImmutableArray<GlslUniformBufferBinding>.Empty;
        var builder = ImmutableArray.CreateBuilder<GlslUniformBufferBinding>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(new GlslUniformBufferBinding(
                ReadEnum<DxbcShaderStage>(reader),
                reader.ReadInt32(),
                ReadUtf8String(reader, stream),
                reader.ReadInt32(),
                reader.ReadInt32()));
        }
        return builder.MoveToImmutable();
    }

    private static void WriteCombinedSamplers(BinaryWriter writer, ImmutableArray<GlslCombinedSamplerBinding> items)
    {
        writer.Write(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            writer.Write((int)item.Stage);
            writer.Write(item.TextureSlot);
            writer.Write(item.SamplerSlot);
            WriteUtf8String(writer, item.GlslUniformName);
            writer.Write(item.TextureUnit);
            writer.Write((uint)item.Dimension);
            writer.Write(item.IsShadowComparison);
            writer.Write(item.IsMultisampled);
            writer.Write((uint)item.ReturnType);
        }
    }

    private static ImmutableArray<GlslCombinedSamplerBinding> ReadCombinedSamplers(BinaryReader reader, Stream stream)
    {
        int count = ReadBoundedCount(reader, stream, minBytesPerElement: 30);
        if (count == 0) return ImmutableArray<GlslCombinedSamplerBinding>.Empty;
        var builder = ImmutableArray.CreateBuilder<GlslCombinedSamplerBinding>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(new GlslCombinedSamplerBinding(
                ReadEnum<DxbcShaderStage>(reader),
                reader.ReadInt32(),
                reader.ReadInt32(),
                ReadUtf8String(reader, stream),
                reader.ReadInt32(),
                ReadEnumUInt32<DxbcResourceDimension>(reader),
                reader.ReadBoolean(),
                reader.ReadBoolean(),
                ReadEnumUInt32<DxbcReturnType>(reader)));
        }
        return builder.MoveToImmutable();
    }

    private static void WriteStorageBuffers(BinaryWriter writer, ImmutableArray<GlslStorageBufferBinding> items)
    {
        writer.Write(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            writer.Write((int)item.Stage);
            writer.Write(item.DxbcSlot);
            writer.Write(item.IsUnorderedAccess);
            writer.Write(item.IsAppendBuffer);
            writer.Write(item.UsesTextureBuffer);
            writer.Write(item.BindingPoint);
            writer.Write(item.TextureUnit);
            writer.Write(item.CounterBindingPoint);
            WriteUtf8String(writer, item.GlslName);
            writer.Write(item.ElementStride);
        }
    }

    private static ImmutableArray<GlslStorageBufferBinding> ReadStorageBuffers(BinaryReader reader, Stream stream)
    {
        int count = ReadBoundedCount(reader, stream, minBytesPerElement: 31);
        if (count == 0) return ImmutableArray<GlslStorageBufferBinding>.Empty;
        var builder = ImmutableArray.CreateBuilder<GlslStorageBufferBinding>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(new GlslStorageBufferBinding(
                ReadEnum<DxbcShaderStage>(reader),
                reader.ReadInt32(),
                reader.ReadBoolean(),
                reader.ReadBoolean(),
                reader.ReadBoolean(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                ReadUtf8String(reader, stream),
                reader.ReadUInt32()));
        }
        return builder.MoveToImmutable();
    }

    private static void WriteFragmentOutputs(BinaryWriter writer, ImmutableArray<GlslFragmentOutputBinding> items)
    {
        writer.Write(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            writer.Write(item.TargetIndex);
            WriteUtf8String(writer, item.GlslOutputName);
        }
    }

    private static ImmutableArray<GlslFragmentOutputBinding> ReadFragmentOutputs(BinaryReader reader, Stream stream)
    {
        int count = ReadBoundedCount(reader, stream, minBytesPerElement: 8);
        if (count == 0) return ImmutableArray<GlslFragmentOutputBinding>.Empty;
        var builder = ImmutableArray.CreateBuilder<GlslFragmentOutputBinding>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(new GlslFragmentOutputBinding(
                reader.ReadInt32(),
                ReadUtf8String(reader, stream)));
        }
        return builder.MoveToImmutable();
    }

    private static void WriteDiagnostics(BinaryWriter writer, ImmutableArray<string> items)
    {
        if (items.IsDefaultOrEmpty)
        {
            writer.Write(0);
            return;
        }
        writer.Write(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            WriteUtf8String(writer, items[i]);
        }
    }

    private static ImmutableArray<string> ReadDiagnostics(BinaryReader reader, Stream stream)
    {
        int count = ReadBoundedCount(reader, stream, minBytesPerElement: 4);
        if (count == 0) return ImmutableArray<string>.Empty;
        var builder = ImmutableArray.CreateBuilder<string>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(ReadUtf8String(reader, stream));
        }
        return builder.MoveToImmutable();
    }

    private static void WriteImages(BinaryWriter writer, ImmutableArray<GlslImageBinding> items)
    {
        writer.Write(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            writer.Write(item.DxbcUavSlot);
            writer.Write(item.ImageUnit);
            WriteUtf8String(writer, item.GlslName);
            writer.Write((uint)item.Dimension);
            writer.Write((uint)item.ReturnType);
            writer.Write((int)item.Format);
            writer.Write(item.IsReadWrite);
            WriteUtf8String(writer, item.ExplicitGlslFormat ?? string.Empty);
        }
    }

    private static ImmutableArray<GlslImageBinding> ReadImages(BinaryReader reader, Stream stream, bool includeExplicitFormat)
    {
        int count = ReadBoundedCount(reader, stream, minBytesPerElement: includeExplicitFormat ? 29 : 25);
        if (count == 0) return ImmutableArray<GlslImageBinding>.Empty;
        var builder = ImmutableArray.CreateBuilder<GlslImageBinding>(count);
        for (int i = 0; i < count; i++)
        {
            int slot = reader.ReadInt32();
            int unit = reader.ReadInt32();
            string name = ReadUtf8String(reader, stream);
            var dim = ReadEnumUInt32<DxbcResourceDimension>(reader);
            var retType = ReadEnumUInt32<DxbcReturnType>(reader);
            var fmt = ReadEnum<DxbcImageFormat>(reader);
            bool isRw = reader.ReadBoolean();
            string? explicitFmt = null;
            if (includeExplicitFormat)
            {
                string raw = ReadUtf8String(reader, stream);
                explicitFmt = raw.Length == 0 ? null : raw;
            }
            builder.Add(new GlslImageBinding(slot, unit, name, dim, retType, fmt, isRw)
            {
                ExplicitGlslFormat = explicitFmt
            });
        }
        return builder.MoveToImmutable();
    }

    private static MemoryStream CreateReadStream(ReadOnlyMemory<byte> data)
    {
        if (MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Array != null)
        {
            return new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false);
        }

        return new MemoryStream(data.ToArray(), writable: false);
    }

    private static void WriteUtf8String(BinaryWriter writer, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[] utf8 = StrictUtf8.GetBytes(value);
        writer.Write(utf8.Length);
        if (utf8.Length > 0)
        {
            writer.Write(utf8);
        }
    }

    private static string ReadUtf8String(BinaryReader reader, Stream stream)
    {
        int byteLength = reader.ReadInt32();
        if (byteLength < 0)
        {
            throw new InvalidDataException("Unexpected null string in serialized GLSL translation.");
        }
        if (byteLength == 0)
        {
            return string.Empty;
        }
        long remaining = stream.Length - stream.Position;
        if (byteLength > remaining)
        {
            throw new InvalidDataException("Serialized GLSL string length exceeds remaining stream bytes.");
        }
        byte[] bytes = reader.ReadBytes(byteLength);
        if (bytes.Length != byteLength)
        {
            throw new EndOfStreamException("Truncated serialized GLSL string.");
        }
        return StrictUtf8.GetString(bytes);
    }

    private static int ReadBoundedCount(BinaryReader reader, Stream stream, int minBytesPerElement)
    {
        int count = reader.ReadInt32();
        if (count < 0)
        {
            throw new InvalidDataException("Negative collection count in serialized GLSL translation.");
        }
        long remaining = stream.Length - stream.Position;
        if ((long)count * minBytesPerElement > remaining)
        {
            throw new InvalidDataException("Serialized GLSL collection count exceeds remaining stream bytes.");
        }
        return count;
    }

    private static TEnum ReadEnum<TEnum>(BinaryReader reader) where TEnum : struct, Enum
    {
        int raw = reader.ReadInt32();
        TEnum value = (TEnum)Enum.ToObject(typeof(TEnum), raw);
        if (!Enum.IsDefined(value))
        {
            throw new InvalidDataException($"Invalid enum value {raw} for {typeof(TEnum).Name}.");
        }
        return value;
    }

    private static TEnum ReadEnumUInt32<TEnum>(BinaryReader reader) where TEnum : struct, Enum
    {
        uint raw = reader.ReadUInt32();
        TEnum value = (TEnum)Enum.ToObject(typeof(TEnum), raw);
        if (!Enum.IsDefined(value))
        {
            throw new InvalidDataException($"Invalid enum value {raw} for {typeof(TEnum).Name}.");
        }
        return value;
    }
}
