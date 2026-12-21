using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Shaders.Rules;

/// <summary>
/// Custom shader and Custom SRP rules: unset script-driven <c>$Globals</c> policy,
/// Custom SRP hint detection, and custom RendererFeature LightMode eligibility.
/// </summary>
internal static class CustomShaderRules
{
    internal static bool IsCustomSrpProjectHint(string trimmedLabel) =>
        trimmedLabel.StartsWith("Custom SRP", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Unity's D3D11 runtime zero-initializes custom script-driven globals in <c>$Globals</c> when no controller sets them.
    /// Engine constant buffers, reserved Unity/SRP engine uniforms, and underscore-prefixed unknowns on tagless (<c>Always</c>)
    /// Built-in passes remain strictly validated.
    /// </summary>
    internal static bool IsUnsetCustomGlobal(
        string bufferName,
        string name,
        IRenderPipelineProvider? provider,
        string lightMode)
    {
        if (bufferName != "$Globals" || name.Length == 0 || provider == null)
        {
            return false;
        }
        if (name.StartsWith("unity_", StringComparison.Ordinal)
            || name.StartsWith("UNITY_", StringComparison.Ordinal)
            || name.StartsWith("g_", StringComparison.Ordinal)
            || name.StartsWith("hlslcc_", StringComparison.Ordinal)
            || name.StartsWith("glstate_", StringComparison.Ordinal))
        {
            return false;
        }
        if (provider.Kind == RenderPipelineKind.Hdrp)
        {
            return name[0] != '_';
        }
        if (provider.Kind == RenderPipelineKind.BuiltIn)
        {
            if (name[0] != '_')
            {
                return true;
            }
            return BuiltInPipelineRules.IsBuiltInLightingLightMode(lightMode)
                && !BuiltInPipelineRules.IsReservedEngineGlobal(name);
        }
        return false;
    }

    internal static bool IsIgnoredCustomSrpPass(SrpPipelineProfile profile, ShaderPreviewPassDefinition pass)
    {
        var ignored = profile.IgnoredLightModes;
        for (int i = 0; i < ignored.Count; i++)
        {
            if (pass.LightMode.Equals(ignored[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool MatchesCustomProfile(SrpPipelineProfile profile, ShaderPreviewReader reader, ShaderPreviewSubShader subShader)
    {
        bool tagMatch = !string.IsNullOrWhiteSpace(profile.RenderPipelineTag)
            && subShader.Tags.TryGetValue("RenderPipeline", out string? tag)
            && tag.Equals(profile.RenderPipelineTag, StringComparison.OrdinalIgnoreCase);
        if (tagMatch)
        {
            return true;
        }

        IReadOnlyList<string> prefixes = profile.ShaderNamePrefixes;
        for (int i = 0; i < prefixes.Count; i++)
        {
            string prefix = prefixes[i];
            if (!string.IsNullOrWhiteSpace(prefix) && reader.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
