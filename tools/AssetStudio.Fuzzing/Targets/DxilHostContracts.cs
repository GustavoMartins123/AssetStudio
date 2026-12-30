#nullable enable
using System;

namespace AssetStudio.Avalonia.Services.Dxbc
{
    internal enum DxbcShaderStage
    {
        Pixel = 0,
        Vertex = 1,
        Geometry = 2,
        Hull = 3,
        Domain = 4,
        Compute = 5
    }

    internal enum DxbcComponentType : uint
    {
        Unknown = 0,
        UInt32 = 1,
        SInt32 = 2,
        Float32 = 3
    }

    internal enum DxbcSystemValue : uint
    {
        Undefined = 0,
        Position = 1,
        ClipDistance = 2,
        CullDistance = 3,
        RenderTargetArrayIndex = 4,
        ViewportArrayIndex = 5,
        VertexId = 6,
        PrimitiveId = 7,
        InstanceId = 8,
        IsFrontFace = 9,
        SampleIndex = 10,
        FinalQuadEdgeTessFactor = 11,
        FinalQuadInsideTessFactor = 12,
        FinalTriEdgeTessFactor = 13,
        FinalTriInsideTessFactor = 14,
        FinalLineDetailTessFactor = 15,
        FinalLineDensityTessFactor = 16,
        Target = 64,
        Depth = 65,
        Coverage = 66,
        DepthGreaterEqual = 67,
        DepthLessEqual = 68
    }

    internal sealed record DxbcSignatureElement(
        string SemanticName,
        uint SemanticIndex,
        DxbcSystemValue SystemValue,
        DxbcComponentType ComponentType,
        uint Register,
        byte Mask,
        byte ReadWriteMask,
        uint Stream = 0);
}

namespace AssetStudio.Avalonia.Services.Vulkan
{
    using AssetStudio.Avalonia.Services.Dxbc;

    internal readonly record struct VulkanShaderTargetProfile(
        uint TargetApiVersion,
        uint MaxSpirVVersion,
        bool SupportsBindlessTextures,
        bool SupportsClipControlZeroToOne,
        bool SupportsGeometryShader,
        bool SupportsTessellationShader,
        bool SupportsFragmentStoresAndAtomics,
        bool SupportsImageCubeArray,
        bool SupportsShaderOutputLayer = true)
    {
        private readonly bool? _supportsShaderOutputViewportIndex;

        public bool SupportsShaderOutputViewportIndex
        {
            get => _supportsShaderOutputViewportIndex ?? SupportsShaderOutputLayer;
            init => _supportsShaderOutputViewportIndex = value;
        }

        public uint MaxBoundDescriptorSets { get; init; } = 0u;
        public bool SupportsImageGatherExtended { get; init; } = true;
        public bool SupportsStorageImageReadWithoutFormat { get; init; } = true;
        public bool SupportsStorageImageWriteWithoutFormat { get; init; } = true;
        public bool UseDemoteToHelperInvocation { get; init; } = false;

        public bool Equals(VulkanShaderTargetProfile other) =>
            TargetApiVersion == other.TargetApiVersion &&
            MaxSpirVVersion == other.MaxSpirVVersion &&
            SupportsBindlessTextures == other.SupportsBindlessTextures &&
            SupportsClipControlZeroToOne == other.SupportsClipControlZeroToOne &&
            SupportsGeometryShader == other.SupportsGeometryShader &&
            SupportsTessellationShader == other.SupportsTessellationShader &&
            SupportsFragmentStoresAndAtomics == other.SupportsFragmentStoresAndAtomics &&
            SupportsImageCubeArray == other.SupportsImageCubeArray &&
            SupportsShaderOutputLayer == other.SupportsShaderOutputLayer &&
            SupportsShaderOutputViewportIndex == other.SupportsShaderOutputViewportIndex &&
            MaxBoundDescriptorSets == other.MaxBoundDescriptorSets &&
            SupportsImageGatherExtended == other.SupportsImageGatherExtended &&
            SupportsStorageImageReadWithoutFormat == other.SupportsStorageImageReadWithoutFormat &&
            SupportsStorageImageWriteWithoutFormat == other.SupportsStorageImageWriteWithoutFormat &&
            UseDemoteToHelperInvocation == other.UseDemoteToHelperInvocation;

        public override int GetHashCode()
        {
            var hash = new System.HashCode();
            hash.Add(TargetApiVersion);
            hash.Add(MaxSpirVVersion);
            hash.Add(SupportsBindlessTextures);
            hash.Add(SupportsClipControlZeroToOne);
            hash.Add(SupportsGeometryShader);
            hash.Add(SupportsTessellationShader);
            hash.Add(SupportsFragmentStoresAndAtomics);
            hash.Add(SupportsImageCubeArray);
            hash.Add(SupportsShaderOutputLayer);
            hash.Add(SupportsShaderOutputViewportIndex);
            hash.Add(MaxBoundDescriptorSets);
            hash.Add(SupportsImageGatherExtended);
            hash.Add(SupportsStorageImageReadWithoutFormat);
            hash.Add(SupportsStorageImageWriteWithoutFormat);
            hash.Add(UseDemoteToHelperInvocation);
            return hash.ToHashCode();
        }

        internal static VulkanShaderTargetProfile DefaultVulkan11 => new(
            TargetApiVersion: 0x00401000u,
            MaxSpirVVersion: 0x00010300u,
            SupportsBindlessTextures: false,
            SupportsClipControlZeroToOne: true,
            SupportsGeometryShader: false,
            SupportsTessellationShader: false,
            SupportsFragmentStoresAndAtomics: false,
            SupportsImageCubeArray: true,
            SupportsShaderOutputLayer: false);

        internal static VulkanShaderTargetProfile FullSm66 => new(
            TargetApiVersion: 0x00402000u,
            MaxSpirVVersion: 0x00010500u,
            SupportsBindlessTextures: true,
            SupportsClipControlZeroToOne: true,
            SupportsGeometryShader: false,
            SupportsTessellationShader: false,
            SupportsFragmentStoresAndAtomics: true,
            SupportsImageCubeArray: true,
            SupportsShaderOutputLayer: true);
    }
}
