#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class ShaderPreviewUnionAndClosedTests
{
    [Fact]
    public void PreviewSpecializationConstantValue_SizeAndAllSevenTypes_RoundtripBitIdentically()
    {
        Assert.Equal(16, Unsafe.SizeOf<PreviewSpecializationConstantValue>());

        PreviewSpecializationConstantValue empty = default;
        Assert.False(empty.HasValue);
        Assert.Null(((IUnion)empty).Value);
        Assert.False(empty.TryGetValue(out bool _));
        Assert.False(empty.TryGetValue(out int _));
        Assert.False(empty.TryGetValue(out uint _));
        Assert.False(empty.TryGetValue(out float _));
        Assert.False(empty.TryGetValue(out long _));
        Assert.False(empty.TryGetValue(out ulong _));
        Assert.False(empty.TryGetValue(out double _));

        VerifyBool(0u, false);
        VerifyBool(1u, true);
        VerifyInt32(2u, -123456789);
        VerifyInt32(3u, int.MaxValue);
        VerifyUInt32(4u, 0xDEAD_BEEFu);
        VerifyFloat(5u, -3.5f);
        VerifyFloat(6u, -0.0f);
        VerifyInt64(7u, -0x1234_5678_9ABC_DEF0L);
        VerifyUInt64(8u, 0xFEDC_BA98_7654_3210UL);
        VerifyDouble(9u, -Math.PI);
        VerifyDouble(10u, -0.0);
    }

    [Fact]
    public void PreviewSpecializationConstantValue_ExhaustiveUnionSwitch_AllocatesZeroBytesPerOp()
    {
        ulong warmup = 0;
        for (int w = 0; w < 65; w++)
        {
            warmup = unchecked(warmup + DispatchAllSevenUnionCases(64));
        }
        Assert.NotEqual(0UL, warmup);

        long before = GC.GetAllocatedBytesForCurrentThread();
        ulong checksum = DispatchAllSevenUnionCases(50_000);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.NotEqual(0UL, checksum);
        Assert.Equal(0L, after - before);
    }

    [Fact]
    public void VulkanResolveSpecialization_AllSevenUnionCases_PackExactPayloadAndFailClosedOnUninitialized()
    {
        PreviewSpecializationConstantMetadata[] declared =
        [
            new(0u, PreviewSpecializationConstantType.Bool, 4u, 0UL, "bFlag"),
            new(1u, PreviewSpecializationConstantType.Int32, 4u, 0UL, "iCount"),
            new(2u, PreviewSpecializationConstantType.UInt32, 4u, 0UL, "uMask"),
            new(3u, PreviewSpecializationConstantType.Float32, 4u, 0UL, "fScale"),
            new(4u, PreviewSpecializationConstantType.Int64, 8u, 0UL, "i64Offset"),
            new(5u, PreviewSpecializationConstantType.UInt64, 8u, 0UL, "u64Hash"),
            new(6u, PreviewSpecializationConstantType.Float64, 8u, 0UL, "dPrecision")
        ];

        PreviewSpecializationConstantOverride[] overrides =
        [
            PreviewSpecializationConstantOverride.FromDouble(6u, -6.25),
            PreviewSpecializationConstantOverride.FromUInt64(5u, 0x0123_4567_89AB_CDEFUL),
            PreviewSpecializationConstantOverride.FromInt64(4u, -9_876_543_210_123L),
            PreviewSpecializationConstantOverride.FromFloat(3u, 2.75f),
            PreviewSpecializationConstantOverride.FromUInt32(2u, 0xCAFE_BABEu),
            PreviewSpecializationConstantOverride.FromInt32(1u, -42),
            PreviewSpecializationConstantOverride.FromBool(0u, true)
        ];

        VulkanPackedSpecialization packed = VulkanShaderTranslator.ResolveSpecialization(
            declared, overrides, ShaderPreviewProgramKind.Compute);

        Assert.Equal(7, packed.MapEntries.Length);
        Assert.Equal(40, packed.Data.Length);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(packed.Data.AsSpan(0, 4)));
        Assert.Equal(-42, BinaryPrimitives.ReadInt32LittleEndian(packed.Data.AsSpan(4, 4)));
        Assert.Equal(0xCAFE_BABEu, BinaryPrimitives.ReadUInt32LittleEndian(packed.Data.AsSpan(8, 4)));
        Assert.Equal(BitConverter.SingleToUInt32Bits(2.75f), BinaryPrimitives.ReadUInt32LittleEndian(packed.Data.AsSpan(12, 4)));
        Assert.Equal(-9_876_543_210_123L, BinaryPrimitives.ReadInt64LittleEndian(packed.Data.AsSpan(16, 8)));
        Assert.Equal(0x0123_4567_89AB_CDEFUL, BinaryPrimitives.ReadUInt64LittleEndian(packed.Data.AsSpan(24, 8)));
        Assert.Equal(BitConverter.DoubleToUInt64Bits(-6.25), BinaryPrimitives.ReadUInt64LittleEndian(packed.Data.AsSpan(32, 8)));

        PreviewSpecializationConstantOverride uninitialized = default;
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            VulkanShaderTranslator.ResolveSpecialization(declared, [uninitialized], ShaderPreviewProgramKind.Compute));
        Assert.Contains("Uninitialized", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShaderPreviewOperation_ClosedHierarchy_ExhaustiveSwitchCoversAllFiveSealedLeaves()
    {
        Assert.True(typeof(ShaderPreviewOperation).IsAbstract);
        Assert.True(typeof(ShaderPreviewProgramOperation).IsAbstract);

        Type[] concreteSubtypes = typeof(ShaderPreviewOperation).Assembly
            .GetTypes()
            .Where(static t => !t.IsAbstract && typeof(ShaderPreviewOperation).IsAssignableFrom(t))
            .OrderBy(static t => t.Name, StringComparer.Ordinal)
            .ToArray();

        Type[] expectedLeaves =
        [
            typeof(ShaderPreviewCopyMip),
            typeof(ShaderPreviewDispatch),
            typeof(ShaderPreviewDraw),
            typeof(ShaderPreviewGrab),
            typeof(ShaderPreviewPresentSlice)
        ];

        Assert.Equal(expectedLeaves, concreteSubtypes);
        Assert.All(concreteSubtypes, static t => Assert.True(t.IsSealed));

        ShaderPreviewStage stage = new(
            "DXBC"u8.ToArray(),
            Array.Empty<ShaderPreviewBuffer>(),
            [new ShaderPreviewTextureBinding("_MainTex", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        LegacyShaderPreviewPass pass = new(
            "Test/ClosedShader", PassName: "ForwardBase", LightMode: "FORWARD", Array.Empty<string>(), new ShaderPreviewState(), stage, stage);
        ShaderPreviewLight light = new(NVector3.UnitY, NVector3.One);
        ShaderPreviewComputeKernel kernel = new(
            "Test/ClosedCompute", "CSMain", stage, 8, 8, 1, Array.Empty<ShaderPreviewComputeOutput>());
        ShaderPreviewRenderTarget srcTarget = new("SrcRt", 64);
        ShaderPreviewRenderTarget dstTarget = new("DstRt", 128) { MipLevels = 2 };
        ShaderPreviewRenderTarget arrayTarget = new("SliceRt", 64) { ArraySize = 4, Format = PreviewTextureFormat.Rgba8Unorm };

        ShaderPreviewDraw draw = new(pass, light);
        ShaderPreviewDispatch dispatch = new(kernel, 4, 2, 1);
        ShaderPreviewCopyMip copyMip = new(srcTarget, dstTarget, 1);
        ShaderPreviewPresentSlice presentSlice = new(arrayTarget, 2);
        ShaderPreviewGrab grab = new("_GrabTexture", Once: true);

        ShaderPreviewOperation[] operations = [draw, dispatch, copyMip, presentSlice, grab];
        string[] descriptions = operations.Select(DescribeOperation).ToArray();

        Assert.Equal(
            new[]
            {
                "draw:ForwardBase",
                "dispatch:CSMain:4x2x1",
                "copymip:SrcRt->DstRt@1",
                "present:SliceRt[2]",
                "grab:_GrabTexture:True"
            },
            descriptions);

        ShaderPreviewProgramOperation[] programOps = [draw, dispatch];
        Assert.Equal(
            new[] { "draw:FORWARD", "dispatch:Test/ClosedCompute/CSMain" },
            programOps.Select(DescribeProgramOperation).ToArray());

        ShaderPreviewTexture texture = new(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[4], 1, 0, 1, 0f);
        Dictionary<string, ShaderPreviewTexture> textures = new(StringComparer.Ordinal) { ["_MainTex"] = texture };

        Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(CreateScene([grab, draw], textures), out string reason), reason);
        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(CreateScene([draw, dispatch], textures), out reason));
        Assert.Contains("compute or copy", reason, StringComparison.Ordinal);
        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(CreateScene([draw, copyMip], textures), out reason));
        Assert.Contains("compute or copy", reason, StringComparison.Ordinal);
        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(CreateScene([draw, presentSlice], textures), out reason));
        Assert.Contains("compute or copy", reason, StringComparison.Ordinal);
    }

    private static void VerifyBool(uint id, bool value)
    {
        ulong expectedBits = value ? 1UL : 0UL;
        PreviewSpecializationConstantValue unionValue = value;
        PreviewSpecializationConstantOverride fromFactory = PreviewSpecializationConstantOverride.FromBool(id, value);
        PreviewSpecializationConstantOverride fromLegacy = new(id, PreviewSpecializationConstantType.Bool, expectedBits);

        Assert.Equal(fromFactory, fromLegacy);
        Assert.Equal(fromFactory.GetHashCode(), fromLegacy.GetHashCode());
        Assert.Equal(unionValue, fromFactory.OverrideValue);
        Assert.True(unionValue.HasValue);
        Assert.Equal(PreviewSpecializationConstantType.Bool, fromFactory.Type);
        Assert.Equal(expectedBits, fromFactory.RawBits);
        Assert.True(unionValue.TryGetValue(out bool extracted));
        Assert.Equal(value, extracted);
        Assert.False(unionValue.TryGetValue(out int _));
        Assert.False(unionValue.TryGetValue(out uint _));
        Assert.False(unionValue.TryGetValue(out float _));
        Assert.False(unionValue.TryGetValue(out long _));
        Assert.False(unionValue.TryGetValue(out ulong _));
        Assert.False(unionValue.TryGetValue(out double _));
        Assert.Equal(value, Assert.IsType<bool>(((IUnion)unionValue).Value));
        Assert.Equal(expectedBits, ExtractNormalizedBits(unionValue));

        var (decId, decType, decBits) = fromFactory;
        Assert.Equal(id, decId);
        Assert.Equal(PreviewSpecializationConstantType.Bool, decType);
        Assert.Equal(expectedBits, decBits);
    }

    private static void VerifyInt32(uint id, int value)
    {
        ulong expectedBits = unchecked((uint)value);
        PreviewSpecializationConstantValue unionValue = value;
        PreviewSpecializationConstantOverride fromFactory = PreviewSpecializationConstantOverride.FromInt32(id, value);
        PreviewSpecializationConstantOverride fromLegacy = new(id, PreviewSpecializationConstantType.Int32, expectedBits);

        Assert.Equal(fromFactory, fromLegacy);
        Assert.Equal(fromFactory.GetHashCode(), fromLegacy.GetHashCode());
        Assert.Equal(unionValue, fromFactory.OverrideValue);
        Assert.True(unionValue.HasValue);
        Assert.Equal(PreviewSpecializationConstantType.Int32, fromFactory.Type);
        Assert.Equal(expectedBits, fromFactory.RawBits);
        Assert.True(unionValue.TryGetValue(out int extracted));
        Assert.Equal(value, extracted);
        Assert.False(unionValue.TryGetValue(out bool _));
        Assert.False(unionValue.TryGetValue(out uint _));
        Assert.False(unionValue.TryGetValue(out float _));
        Assert.False(unionValue.TryGetValue(out long _));
        Assert.False(unionValue.TryGetValue(out ulong _));
        Assert.False(unionValue.TryGetValue(out double _));
        Assert.Equal(value, Assert.IsType<int>(((IUnion)unionValue).Value));
        Assert.Equal(expectedBits, ExtractNormalizedBits(unionValue));
    }

    private static void VerifyUInt32(uint id, uint value)
    {
        ulong expectedBits = value;
        PreviewSpecializationConstantValue unionValue = value;
        PreviewSpecializationConstantOverride fromFactory = PreviewSpecializationConstantOverride.FromUInt32(id, value);
        PreviewSpecializationConstantOverride fromLegacy = new(id, PreviewSpecializationConstantType.UInt32, expectedBits);

        Assert.Equal(fromFactory, fromLegacy);
        Assert.Equal(fromFactory.GetHashCode(), fromLegacy.GetHashCode());
        Assert.Equal(unionValue, fromFactory.OverrideValue);
        Assert.True(unionValue.HasValue);
        Assert.Equal(PreviewSpecializationConstantType.UInt32, fromFactory.Type);
        Assert.Equal(expectedBits, fromFactory.RawBits);
        Assert.True(unionValue.TryGetValue(out uint extracted));
        Assert.Equal(value, extracted);
        Assert.False(unionValue.TryGetValue(out bool _));
        Assert.False(unionValue.TryGetValue(out int _));
        Assert.False(unionValue.TryGetValue(out float _));
        Assert.False(unionValue.TryGetValue(out long _));
        Assert.False(unionValue.TryGetValue(out ulong _));
        Assert.False(unionValue.TryGetValue(out double _));
        Assert.Equal(value, Assert.IsType<uint>(((IUnion)unionValue).Value));
        Assert.Equal(expectedBits, ExtractNormalizedBits(unionValue));
    }

    private static void VerifyFloat(uint id, float value)
    {
        uint expectedBits32 = BitConverter.SingleToUInt32Bits(value);
        ulong expectedBits = expectedBits32;
        PreviewSpecializationConstantValue unionValue = value;
        PreviewSpecializationConstantOverride fromFactory = PreviewSpecializationConstantOverride.FromFloat(id, value);
        PreviewSpecializationConstantOverride fromLegacy = new(id, PreviewSpecializationConstantType.Float32, expectedBits);

        Assert.Equal(fromFactory, fromLegacy);
        Assert.Equal(fromFactory.GetHashCode(), fromLegacy.GetHashCode());
        Assert.Equal(unionValue, fromFactory.OverrideValue);
        Assert.True(unionValue.HasValue);
        Assert.Equal(PreviewSpecializationConstantType.Float32, fromFactory.Type);
        Assert.Equal(expectedBits, fromFactory.RawBits);
        Assert.True(unionValue.TryGetValue(out float extracted));
        Assert.Equal(expectedBits32, BitConverter.SingleToUInt32Bits(extracted));
        Assert.False(unionValue.TryGetValue(out bool _));
        Assert.False(unionValue.TryGetValue(out int _));
        Assert.False(unionValue.TryGetValue(out uint _));
        Assert.False(unionValue.TryGetValue(out long _));
        Assert.False(unionValue.TryGetValue(out ulong _));
        Assert.False(unionValue.TryGetValue(out double _));
        Assert.Equal(expectedBits32, BitConverter.SingleToUInt32Bits(Assert.IsType<float>(((IUnion)unionValue).Value)));
        Assert.Equal(expectedBits, ExtractNormalizedBits(unionValue));
    }

    private static void VerifyInt64(uint id, long value)
    {
        ulong expectedBits = unchecked((ulong)value);
        PreviewSpecializationConstantValue unionValue = value;
        PreviewSpecializationConstantOverride fromFactory = PreviewSpecializationConstantOverride.FromInt64(id, value);
        PreviewSpecializationConstantOverride fromLegacy = new(id, PreviewSpecializationConstantType.Int64, expectedBits);

        Assert.Equal(fromFactory, fromLegacy);
        Assert.Equal(fromFactory.GetHashCode(), fromLegacy.GetHashCode());
        Assert.Equal(unionValue, fromFactory.OverrideValue);
        Assert.True(unionValue.HasValue);
        Assert.Equal(PreviewSpecializationConstantType.Int64, fromFactory.Type);
        Assert.Equal(expectedBits, fromFactory.RawBits);
        Assert.True(unionValue.TryGetValue(out long extracted));
        Assert.Equal(value, extracted);
        Assert.False(unionValue.TryGetValue(out bool _));
        Assert.False(unionValue.TryGetValue(out int _));
        Assert.False(unionValue.TryGetValue(out uint _));
        Assert.False(unionValue.TryGetValue(out float _));
        Assert.False(unionValue.TryGetValue(out ulong _));
        Assert.False(unionValue.TryGetValue(out double _));
        Assert.Equal(value, Assert.IsType<long>(((IUnion)unionValue).Value));
        Assert.Equal(expectedBits, ExtractNormalizedBits(unionValue));
    }

    private static void VerifyUInt64(uint id, ulong value)
    {
        ulong expectedBits = value;
        PreviewSpecializationConstantValue unionValue = value;
        PreviewSpecializationConstantOverride fromFactory = PreviewSpecializationConstantOverride.FromUInt64(id, value);
        PreviewSpecializationConstantOverride fromLegacy = new(id, PreviewSpecializationConstantType.UInt64, expectedBits);

        Assert.Equal(fromFactory, fromLegacy);
        Assert.Equal(fromFactory.GetHashCode(), fromLegacy.GetHashCode());
        Assert.Equal(unionValue, fromFactory.OverrideValue);
        Assert.True(unionValue.HasValue);
        Assert.Equal(PreviewSpecializationConstantType.UInt64, fromFactory.Type);
        Assert.Equal(expectedBits, fromFactory.RawBits);
        Assert.True(unionValue.TryGetValue(out ulong extracted));
        Assert.Equal(value, extracted);
        Assert.False(unionValue.TryGetValue(out bool _));
        Assert.False(unionValue.TryGetValue(out int _));
        Assert.False(unionValue.TryGetValue(out uint _));
        Assert.False(unionValue.TryGetValue(out float _));
        Assert.False(unionValue.TryGetValue(out long _));
        Assert.False(unionValue.TryGetValue(out double _));
        Assert.Equal(value, Assert.IsType<ulong>(((IUnion)unionValue).Value));
        Assert.Equal(expectedBits, ExtractNormalizedBits(unionValue));
    }

    private static void VerifyDouble(uint id, double value)
    {
        ulong expectedBits = BitConverter.DoubleToUInt64Bits(value);
        PreviewSpecializationConstantValue unionValue = value;
        PreviewSpecializationConstantOverride fromFactory = PreviewSpecializationConstantOverride.FromDouble(id, value);
        PreviewSpecializationConstantOverride fromLegacy = new(id, PreviewSpecializationConstantType.Float64, expectedBits);

        Assert.Equal(fromFactory, fromLegacy);
        Assert.Equal(fromFactory.GetHashCode(), fromLegacy.GetHashCode());
        Assert.Equal(unionValue, fromFactory.OverrideValue);
        Assert.True(unionValue.HasValue);
        Assert.Equal(PreviewSpecializationConstantType.Float64, fromFactory.Type);
        Assert.Equal(expectedBits, fromFactory.RawBits);
        Assert.True(unionValue.TryGetValue(out double extracted));
        Assert.Equal(expectedBits, BitConverter.DoubleToUInt64Bits(extracted));
        Assert.False(unionValue.TryGetValue(out bool _));
        Assert.False(unionValue.TryGetValue(out int _));
        Assert.False(unionValue.TryGetValue(out uint _));
        Assert.False(unionValue.TryGetValue(out float _));
        Assert.False(unionValue.TryGetValue(out long _));
        Assert.False(unionValue.TryGetValue(out ulong _));
        Assert.Equal(expectedBits, BitConverter.DoubleToUInt64Bits(Assert.IsType<double>(((IUnion)unionValue).Value)));
        Assert.Equal(expectedBits, ExtractNormalizedBits(unionValue));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong DispatchAllSevenUnionCases(int iterations)
    {
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < iterations; i++)
        {
            PreviewSpecializationConstantOverride ovBool = PreviewSpecializationConstantOverride.FromBool(0u, (i & 1) != 0);
            PreviewSpecializationConstantOverride ovInt = PreviewSpecializationConstantOverride.FromInt32(1u, i - 12345);
            PreviewSpecializationConstantOverride ovUInt = PreviewSpecializationConstantOverride.FromUInt32(2u, unchecked((uint)i * 2654435761u));
            PreviewSpecializationConstantOverride ovFloat = PreviewSpecializationConstantOverride.FromFloat(3u, i * 0.25f - 10.5f);
            PreviewSpecializationConstantOverride ovLong = PreviewSpecializationConstantOverride.FromInt64(4u, (long)i * -987654321L);
            PreviewSpecializationConstantOverride ovULong = PreviewSpecializationConstantOverride.FromUInt64(5u, unchecked((ulong)i * 11400714819323198485UL));
            PreviewSpecializationConstantOverride ovDouble = PreviewSpecializationConstantOverride.FromDouble(6u, i * 0.125 - 3.5);

            hash = Mix(hash, ExtractNormalizedBits(ovBool.OverrideValue));
            hash = Mix(hash, ExtractNormalizedBits(ovInt.OverrideValue));
            hash = Mix(hash, ExtractNormalizedBits(ovUInt.OverrideValue));
            hash = Mix(hash, ExtractNormalizedBits(ovFloat.OverrideValue));
            hash = Mix(hash, ExtractNormalizedBits(ovLong.OverrideValue));
            hash = Mix(hash, ExtractNormalizedBits(ovULong.OverrideValue));
            hash = Mix(hash, ExtractNormalizedBits(ovDouble.OverrideValue));
        }
        return hash;

        static ulong Mix(ulong acc, ulong bits) => unchecked((acc ^ bits) * 1099511628211UL);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong ExtractNormalizedBits(PreviewSpecializationConstantValue value) => value switch
    {
        bool b => b ? 1UL : 0UL,
        int i => unchecked((uint)i),
        uint u => u,
        float f => BitConverter.SingleToUInt32Bits(f),
        long l => unchecked((ulong)l),
        ulong ul => ul,
        double d => BitConverter.DoubleToUInt64Bits(d)
    };

    private static string DescribeOperation(ShaderPreviewOperation operation) => operation switch
    {
        ShaderPreviewDraw draw => $"draw:{draw.Pass.PassName}",
        ShaderPreviewDispatch dispatch => $"dispatch:{dispatch.Kernel.Name}:{dispatch.Width}x{dispatch.Height}x{dispatch.Depth}",
        ShaderPreviewCopyMip copy => $"copymip:{copy.Source.Name}->{copy.Destination.Name}@{copy.Mip}",
        ShaderPreviewPresentSlice present => $"present:{present.Source.Name}[{present.Slice}]",
        ShaderPreviewGrab grab => $"grab:{grab.TextureName}:{grab.Once}"
    };

    private static string DescribeProgramOperation(ShaderPreviewProgramOperation operation) => operation switch
    {
        ShaderPreviewDraw draw => $"draw:{draw.Pass.LightMode}",
        ShaderPreviewDispatch dispatch => $"dispatch:{dispatch.Kernel.ShaderName}/{dispatch.Kernel.Name}"
    };

    private static ShaderPreviewScene CreateScene(
        IReadOnlyList<ShaderPreviewOperation> operations,
        IReadOnlyDictionary<string, ShaderPreviewTexture> textures) => new(
            "Test/ClosedShader",
            ShaderPreviewGeometry.Sphere,
            false,
            operations,
            NVector3.Zero,
            [new ShaderPreviewLight(NVector3.UnitY, NVector3.One)],
            new Dictionary<string, NVector4>(),
            textures,
            Array.Empty<string>(),
            BuiltInLightingPass.None,
            null,
            new HashSet<string>());
}
