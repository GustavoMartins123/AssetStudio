using System;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Shaders.Rules;

/// <summary>
/// Isolated Lightweight Render Pipeline (LWRP, Unity 2018.4-2019.2) rules.
/// Keeps <see cref="RenderPipelineKind.Urp"/> binary-compatible while cleanly isolating
/// LWRP tags, LightModes, pre-URP-14 80-byte light buffers, and legacy asset decoding.
/// </summary>
internal static class LwrpPipelineRules
{
    internal const string RenderPipelineTagValue = "LightweightPipeline";
    internal const string ForwardLightMode = "LightweightForward";
    internal const int AdditionalLightStructBytes = UrpRenderPipelineProvider.AdditionalLightStructBytesLegacy;
    internal const bool SupportsForwardPlus = false;
    internal const bool SupportsDBufferDecals = false;
    internal const bool SupportsRenderingLayers = false;

    internal static bool IsLwrpGeneration(int urpGeneration) => urpGeneration is >= 4 and <= 6;

    internal static bool IsLwrpOptions(Scene3DShaderPrepareOptions? options) =>
        options is { IsLwrp: true }
        || (options?.UrpSettings is { } urpSettings && IsLwrpGeneration(urpSettings.UrpGeneration));

    internal static bool IsLwrpPipelineTag(string trimmedTag) =>
        trimmedTag.Equals(RenderPipelineTagValue, StringComparison.OrdinalIgnoreCase);

    internal static bool IsLwrpLightMode(string lightMode) =>
        lightMode.Equals(ForwardLightMode, StringComparison.OrdinalIgnoreCase);

    internal static bool IsLwrpShaderName(string? shaderName) =>
        !string.IsNullOrWhiteSpace(shaderName)
        && (shaderName.StartsWith("Lightweight Render Pipeline/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Hidden/Lightweight Render Pipeline/", StringComparison.OrdinalIgnoreCase));

    internal static bool IsLwrpProjectHint(string trimmedLabel) =>
        trimmedLabel.Equals("LWRP", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.StartsWith("LWRP ", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.StartsWith("LWRP\u00B7", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.Equals(RenderPipelineTagValue, StringComparison.OrdinalIgnoreCase);

    internal static bool IsLwrpSubShader(ShaderPreviewSubShader subShader, string? shaderName = null)
    {
        ArgumentNullException.ThrowIfNull(subShader);

        if (subShader.Tags.TryGetValue("RenderPipeline", out string? tag) && !string.IsNullOrWhiteSpace(tag))
        {
            return IsLwrpPipelineTag(tag.Trim());
        }

        foreach (var pass in subShader.Passes)
        {
            if (pass.Type == PassType.Normal && IsLwrpLightMode(pass.LightMode))
            {
                return true;
            }
        }

        return IsLwrpShaderName(shaderName);
    }

    internal static bool TryDecodeLegacyLwrpPipeline(
        ReadOnlySpan<byte> body,
        string? typeHashHex,
        out LightweightPipelineAssetData result) =>
        LegacySrpStrippedDecoders.TryDecodeLwrpPipelineAsset(body, typeHashHex, out result);
}
