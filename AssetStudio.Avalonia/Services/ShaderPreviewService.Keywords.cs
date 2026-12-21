using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    internal static LegacyShaderPreviewPass? TryPrepareInstancedPassVariant(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        LegacyShaderPreviewPass basePass,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible) =>
        InstancedVariantSelector.TryPrepareInstancedPassVariant(
            owner, ownerSub, definition, basePass, values, isPassCompatible, CompatibilityAndFallbackStage.IsSceneCompatiblePass);

    internal static bool HasSupportedInstancedArrays(LegacyShaderPreviewPass pass) =>
        InstancedVariantSelector.HasSupportedInstancedArrays(pass);

    private static bool IsSceneCompatiblePass(LegacyShaderPreviewPass pass) =>
        CompatibilityAndFallbackStage.IsSceneCompatiblePass(pass);

    internal static (HashSet<string> Keywords, HashSet<string> AllowedRuntime) BuildScene3DPassKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> baseKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions options) =>
        Scene3DKeywordPolicy.BuildScene3DPassKeywords(reader, pass, pipelineKind, baseKeywords, values, options);
}
