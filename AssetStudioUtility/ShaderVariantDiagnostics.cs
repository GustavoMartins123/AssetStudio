#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio
{
    public enum ShaderExecutionMode
    {
        OriginalNative = 0,
        CompatibleTranslation = 1,
        ApproximateInterpretation = 2,
        UnsupportedFallback = 3
    }

    public enum ShaderResourceIncompatibilityKind
    {
        Other = 0,
        MissingConstantBuffer,
        ConstantBufferLayoutMismatch,
        MatrixPackingMismatch,
        UnsupportedRegisterSpace,
        MissingTextureBinding,
        IncompatibleTextureDimension,
        UnsupportedSamplerState,
        UnsupportedStructuredBuffer,
        UnsupportedUniformArray,
        StageInputOutputMismatch,
        UnsupportedOpcode,
        UnsupportedShaderModel,
        UnsupportedPlatformSubprogram,
        MissingShaderVariant,
        ValidationFailed,
        RenderStateIncompatible,
        ExternalCompilerUnavailable
    }

    public sealed record ShaderVariantIncompatibility(
        ShaderResourceIncompatibilityKind Kind,
        string ResourceName,
        int RegisterSlot = -1,
        int RegisterSpace = 0,
        string Stage = "",
        string Detail = "");

    public sealed record ShaderVariantDiagnosticReport(
        string ShaderName,
        int SubShaderIndex,
        string PassName,
        string LightMode,
        ShaderExecutionMode ExecutionMode,
        string SourceIrFormat,
        string TargetBackend,
        IReadOnlyList<string> MatchedKeywords,
        IReadOnlyList<string> LocalKeywords,
        IReadOnlyList<string> GlobalKeywords,
        IReadOnlyList<string> DroppedKeywords,
        long ShaderRequirements,
        string Platform,
        IReadOnlyList<ShaderVariantIncompatibility> Incompatibilities,
        IReadOnlyList<string> Notes,
        bool SpirVValidated = false,
        string SpirVValidationSummary = "");

    public static class ShaderRequirementsDecoder
    {
        public static int GetShaderModelRank(ShaderGpuProgramType type) => type switch
        {
            ShaderGpuProgramType.DX12VertexSM60
                or ShaderGpuProgramType.DX12PixelSM60
                or ShaderGpuProgramType.DX12GeometrySM60
                or ShaderGpuProgramType.DX12HullSM60
                or ShaderGpuProgramType.DX12DomainSM60 => 60,
            ShaderGpuProgramType.DX11VertexSM50
                or ShaderGpuProgramType.DX11PixelSM50
                or ShaderGpuProgramType.DX11GeometrySM50
                or ShaderGpuProgramType.DX11HullSM50
                or ShaderGpuProgramType.DX11DomainSM50
                or ShaderGpuProgramType.DX12VertexSM50
                or ShaderGpuProgramType.DX12PixelSM50
                or ShaderGpuProgramType.DX12GeometrySM50
                or ShaderGpuProgramType.DX12HullSM50
                or ShaderGpuProgramType.DX12DomainSM50 => 50,
            ShaderGpuProgramType.DX11VertexSM40
                or ShaderGpuProgramType.DX11PixelSM40
                or ShaderGpuProgramType.DX11GeometrySM40
                or ShaderGpuProgramType.DX12VertexSM40
                or ShaderGpuProgramType.DX12PixelSM40
                or ShaderGpuProgramType.DX12GeometrySM40 => 40,
            ShaderGpuProgramType.GLCore43 => 43,
            ShaderGpuProgramType.GLCore41 => 41,
            ShaderGpuProgramType.GLCore32 => 32,
            ShaderGpuProgramType.GLES31AEP or ShaderGpuProgramType.GLES31 => 31,
            ShaderGpuProgramType.GLES3 => 30,
            ShaderGpuProgramType.DX9VertexSM30 or ShaderGpuProgramType.DX9PixelSM30 => 30,
            ShaderGpuProgramType.DX9VertexSM20 or ShaderGpuProgramType.DX9PixelSM20 or ShaderGpuProgramType.GLES => 20,
            ShaderGpuProgramType.DX10Level9Vertex or ShaderGpuProgramType.DX10Level9Pixel => 20,
            ShaderGpuProgramType.SPIRV or ShaderGpuProgramType.WebGPU or ShaderGpuProgramType.RayTracing => 50,
            ShaderGpuProgramType.MetalVS or ShaderGpuProgramType.MetalFS => 45,
            _ => 0
        };

        public static string FormatShaderModel(ShaderGpuProgramType type) => GetShaderModelRank(type) switch
        {
            60 => "SM 6.0",
            50 => "SM 5.0",
            45 => "SM 4.5",
            43 => "GLCore 4.3",
            41 => "GLCore 4.1",
            40 => "SM 4.0",
            32 => "GLCore 3.2",
            31 => "GLES 3.1",
            30 => type is ShaderGpuProgramType.GLES3 ? "GLES 3.0" : "SM 3.0",
            20 => "SM 2.0",
            _ => "Unknown"
        };

        public static string FormatMinimumShaderModelFromRequirements(long requirements)
        {
            if (requirements == 0)
            {
                return "SM 2.0";
            }

            if ((requirements & (1L << 22)) != 0 || (requirements & (1L << 23)) != 0 || (requirements & (1L << 25)) != 0)
            {
                return "SM 6.0";
            }

            if ((requirements & (1L << 14)) != 0 || (requirements & (1L << 11)) != 0 || (requirements & (1L << 10)) != 0)
            {
                return "SM 5.0";
            }

            if ((requirements & (1L << 8)) != 0 || (requirements & (1L << 9)) != 0)
            {
                return "SM 4.5";
            }

            if ((requirements & (1L << 5)) != 0 || (requirements & (1L << 4)) != 0 || (requirements & (1L << 3)) != 0)
            {
                return "SM 4.0";
            }

            if ((requirements & (1L << 1)) != 0 || (requirements & (1L << 2)) != 0)
            {
                return "SM 3.0";
            }

            return "SM 2.0";
        }

        public static IReadOnlyList<string> DecodeFeatureFlags(long requirements)
        {
            if (requirements == 0)
            {
                return Array.Empty<string>();
            }

            var features = new List<string>();
            if ((requirements & (1L << 0)) != 0) features.Add("base");
            if ((requirements & (1L << 1)) != 0) features.Add("interpolators10");
            if ((requirements & (1L << 2)) != 0) features.Add("interpolators32");
            if ((requirements & (1L << 3)) != 0) features.Add("interpolators15integers");
            if ((requirements & (1L << 4)) != 0) features.Add("texture2darray");
            if ((requirements & (1L << 5)) != 0) features.Add("instancing");
            if ((requirements & (1L << 6)) != 0) features.Add("fragcoord");
            if ((requirements & (1L << 7)) != 0) features.Add("fragdepth");
            if ((requirements & (1L << 8)) != 0) features.Add("2darray");
            if ((requirements & (1L << 9)) != 0) features.Add("derivatives");
            if ((requirements & (1L << 10)) != 0) features.Add("randomwrite");
            if ((requirements & (1L << 11)) != 0) features.Add("cubearray");
            if ((requirements & (1L << 14)) != 0) features.Add("compute");
            if ((requirements & (1L << 22)) != 0) features.Add("waveops");
            if ((requirements & (1L << 23)) != 0) features.Add("int64");
            if ((requirements & (1L << 25)) != 0) features.Add("native16bit");
            return features;
        }
    }
}
