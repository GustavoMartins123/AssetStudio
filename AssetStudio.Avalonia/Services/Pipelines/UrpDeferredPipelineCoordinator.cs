#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal enum UrpRenderingPathMode
{
    Forward = 0,
    Deferred = 1,
    ForwardPlus = 2,
    DeferredPlus = 3
}

internal enum UrpPassRole
{
    Unknown = 0,
    UniversalGBuffer = 1,
    UniversalForwardOnly = 2,
    UniversalForward = 3,
    LightweightForward = 4,
    SrpDefaultUnlit = 5,
    DepthOnly = 6,
    DepthNormalsOnly = 7,
    ShadowCaster = 8,
    Always = 9
}

internal enum UrpDeferredRouteKind
{
    NoColorPass = 0,
    DeferredGBuffer = 1,
    PostDeferredForwardOnly = 2,
    Forward = 3,
    DeferredPassRequiredDiagnostic = 4
}

internal sealed record UrpPassDescriptor(
    string PassName,
    string LightMode,
    bool HasGraphicsProgram = true,
    bool IsDisabled = false,
    bool UsesOctahedralNormals = false,
    bool WritesBakedGiOrIbl = false);

internal sealed record UrpMaterialPassClassification(
    IReadOnlyList<int> GBufferPassIndices,
    IReadOnlyList<int> ForwardOnlyPassIndices,
    IReadOnlyList<int> ForwardPassIndices,
    IReadOnlyList<int> DepthOnlyPassIndices,
    IReadOnlyList<int> DepthNormalsOnlyPassIndices,
    IReadOnlyList<int> ShadowCasterPassIndices,
    IReadOnlyList<int> DefaultUnlitPassIndices,
    bool HasEnabledGBuffer,
    bool HasEnabledForwardOnly,
    bool HasEnabledForward,
    bool IsDeferredOnly)
{
    internal bool HasAnyColorPass => HasEnabledGBuffer || HasEnabledForwardOnly || HasEnabledForward || DefaultUnlitPassIndices.Count > 0;
}

internal sealed record UrpDeferredDiagnostic(
    string Code,
    string MaterialName,
    string ShaderName,
    string Reason,
    UrpRenderingPathMode RendererMode);

internal sealed record UrpDeferredRoutingDecision(
    UrpDeferredRouteKind Route,
    int PrimaryPassIndex,
    string? SelectedLightMode,
    UrpMaterialPassClassification Classification,
    UrpDeferredDiagnostic? Diagnostic = null)
{
    internal bool UsesClusteredLighting { get; init; }
}

internal sealed record UrpDeferredMaterialInput(
    string MaterialName,
    string ShaderName,
    IReadOnlyList<UrpPassDescriptor> Passes,
    bool IsTransparent = false,
    int RenderQueue = 2000);

internal sealed record UrpDeferredFrameEntry(
    int MaterialIndex,
    string MaterialName,
    string ShaderName,
    int PassIndex,
    string LightMode,
    int RenderQueue);

internal sealed record UrpDeferredFramePlan(
    UrpRenderingPathMode RendererMode,
    bool RequiresDeferredResolve,
    IReadOnlyList<UrpDeferredFrameEntry> GBufferEntries,
    IReadOnlyList<UrpDeferredFrameEntry> PostDeferredForwardOnlyEntries,
    IReadOnlyList<UrpDeferredFrameEntry> ForwardEntries,
    IReadOnlyList<UrpDeferredDiagnostic> Diagnostics)
{
    internal bool UsesClusteredLighting => UrpDeferredPipelineCoordinator.UsesClusteredLighting(RendererMode);
}

/// <summary>
/// Explicit URP 12-17.5 Deferred / DeferredPlus pass classification and routing coordinator.
/// Prevents deferred-only (<c>UniversalGBuffer</c>-only) materials from silently falling back to <c>UniversalForward</c>.
/// </summary>
internal static class UrpDeferredPipelineCoordinator
{
    internal const string DiagnosticDeferredPassRequired = "UrpDeferredPassRequired";

    internal static UrpRenderingPathMode NormalizeRenderingMode(int rawMode) => rawMode switch
    {
        1 => UrpRenderingPathMode.Deferred,
        2 => UrpRenderingPathMode.ForwardPlus,
        3 => UrpRenderingPathMode.DeferredPlus,
        _ => UrpRenderingPathMode.Forward
    };

    internal static bool IsDeferredPath(UrpRenderingPathMode mode) =>
        mode is UrpRenderingPathMode.Deferred or UrpRenderingPathMode.DeferredPlus;

    internal static bool IsDeferredPath(int rawMode) => rawMode is 1 or 3;

    internal static bool IsDeferredPlusPath(int rawMode) => rawMode == 3;

    internal static bool UsesClusteredLighting(UrpRenderingPathMode mode) =>
        mode is UrpRenderingPathMode.ForwardPlus or UrpRenderingPathMode.DeferredPlus;

    internal static bool UsesClusteredLighting(int rawMode) => rawMode is 2 or 3;

    internal static RenderPathKind ToRenderPathKind(UrpRenderingPathMode mode) => mode switch
    {
        UrpRenderingPathMode.Forward => RenderPathKind.Forward,
        UrpRenderingPathMode.Deferred => RenderPathKind.Deferred,
        UrpRenderingPathMode.ForwardPlus => RenderPathKind.ForwardPlus,
        UrpRenderingPathMode.DeferredPlus => RenderPathKind.DeferredPlus,
        _ => RenderPathKind.Unknown
    };

    internal static UrpPassRole ClassifyLightMode(string? lightMode)
    {
        if (string.IsNullOrWhiteSpace(lightMode))
        {
            return UrpPassRole.SrpDefaultUnlit;
        }

        return lightMode.Trim() switch
        {
            var m when m.Equals("UniversalGBuffer", StringComparison.OrdinalIgnoreCase) => UrpPassRole.UniversalGBuffer,
            var m when m.Equals("UniversalForwardOnly", StringComparison.OrdinalIgnoreCase) => UrpPassRole.UniversalForwardOnly,
            var m when m.Equals("UniversalForward", StringComparison.OrdinalIgnoreCase) => UrpPassRole.UniversalForward,
            var m when m.Equals("LightweightForward", StringComparison.OrdinalIgnoreCase) => UrpPassRole.LightweightForward,
            var m when m.Equals("SRPDefaultUnlit", StringComparison.OrdinalIgnoreCase) => UrpPassRole.SrpDefaultUnlit,
            var m when m.Equals("DepthOnly", StringComparison.OrdinalIgnoreCase) => UrpPassRole.DepthOnly,
            var m when m.Equals("DepthNormalsOnly", StringComparison.OrdinalIgnoreCase)
                    || m.Equals("DepthNormals", StringComparison.OrdinalIgnoreCase) => UrpPassRole.DepthNormalsOnly,
            var m when m.Equals("ShadowCaster", StringComparison.OrdinalIgnoreCase) => UrpPassRole.ShadowCaster,
            var m when m.Equals("Always", StringComparison.OrdinalIgnoreCase) => UrpPassRole.Always,
            _ => UrpPassRole.Unknown
        };
    }

    internal static UrpMaterialPassClassification ClassifyPasses(IReadOnlyList<UrpPassDescriptor> passes)
    {
        ArgumentNullException.ThrowIfNull(passes);
        var gbuffer = new List<int>();
        var forwardOnly = new List<int>();
        var forward = new List<int>();
        var depthOnly = new List<int>();
        var depthNormalsOnly = new List<int>();
        var shadowCaster = new List<int>();
        var defaultUnlit = new List<int>();

        for (int i = 0; i < passes.Count; i++)
        {
            var pass = passes[i];
            if (!pass.HasGraphicsProgram || pass.IsDisabled)
            {
                continue;
            }

            switch (ClassifyLightMode(pass.LightMode))
            {
                case UrpPassRole.UniversalGBuffer:
                    gbuffer.Add(i);
                    break;
                case UrpPassRole.UniversalForwardOnly:
                    forwardOnly.Add(i);
                    break;
                case UrpPassRole.UniversalForward:
                case UrpPassRole.LightweightForward:
                case UrpPassRole.Always:
                    forward.Add(i);
                    break;
                case UrpPassRole.SrpDefaultUnlit:
                    defaultUnlit.Add(i);
                    break;
                case UrpPassRole.DepthOnly:
                    depthOnly.Add(i);
                    break;
                case UrpPassRole.DepthNormalsOnly:
                    depthNormalsOnly.Add(i);
                    break;
                case UrpPassRole.ShadowCaster:
                    shadowCaster.Add(i);
                    break;
            }
        }

        bool hasGBuffer = gbuffer.Count > 0;
        bool hasForwardOnly = forwardOnly.Count > 0;
        bool hasForward = forward.Count > 0;
        bool isDeferredOnly = hasGBuffer && !hasForwardOnly && !hasForward && defaultUnlit.Count == 0;

        return new UrpMaterialPassClassification(
            gbuffer,
            forwardOnly,
            forward,
            depthOnly,
            depthNormalsOnly,
            shadowCaster,
            defaultUnlit,
            hasGBuffer,
            hasForwardOnly,
            hasForward,
            isDeferredOnly);
    }

    internal static UrpDeferredRoutingDecision RouteMaterial(
        UrpMaterialInputWrapper input,
        UrpRenderingPathMode rendererMode,
        bool deferredResolveAvailable) =>
        RouteMaterial(input.MaterialName, input.ShaderName, input.Passes, input.IsTransparent, rendererMode, deferredResolveAvailable);

    internal static UrpDeferredRoutingDecision RouteMaterial(
        string materialName,
        string shaderName,
        IReadOnlyList<UrpPassDescriptor> passes,
        bool isTransparent,
        UrpRenderingPathMode rendererMode,
        bool deferredResolveAvailable)
    {
        var classification = ClassifyPasses(passes);
        bool deferredActive = IsDeferredPath(rendererMode);
        bool clusteredActive = UsesClusteredLighting(rendererMode);

        // Deferred-only materials must never silently fall back to UniversalForward.
        if (classification.IsDeferredOnly)
        {
            int gbufferIndex = classification.GBufferPassIndices[0];
            if (deferredResolveAvailable)
            {
                return new UrpDeferredRoutingDecision(
                    UrpDeferredRouteKind.DeferredGBuffer,
                    gbufferIndex,
                    passes[gbufferIndex].LightMode,
                    classification)
                {
                    UsesClusteredLighting = clusteredActive
                };
            }

            return new UrpDeferredRoutingDecision(
                UrpDeferredRouteKind.DeferredPassRequiredDiagnostic,
                gbufferIndex,
                passes[gbufferIndex].LightMode,
                classification,
                new UrpDeferredDiagnostic(
                    DiagnosticDeferredPassRequired,
                    materialName,
                    shaderName,
                    "Material exposes only a UniversalGBuffer pass, and URP deferred lighting resolve is unavailable.",
                    rendererMode))
            {
                UsesClusteredLighting = clusteredActive
            };
        }

        if (deferredActive && !isTransparent)
        {
            if (classification.HasEnabledForwardOnly)
            {
                int idx = classification.ForwardOnlyPassIndices[0];
                return new UrpDeferredRoutingDecision(
                    UrpDeferredRouteKind.PostDeferredForwardOnly,
                    idx,
                    passes[idx].LightMode,
                    classification)
                {
                    UsesClusteredLighting = clusteredActive
                };
            }

            if (classification.HasEnabledGBuffer && deferredResolveAvailable)
            {
                int idx = classification.GBufferPassIndices[0];
                return new UrpDeferredRoutingDecision(
                    UrpDeferredRouteKind.DeferredGBuffer,
                    idx,
                    passes[idx].LightMode,
                    classification)
                {
                    UsesClusteredLighting = clusteredActive
                };
            }
        }

        if (classification.HasEnabledForwardOnly)
        {
            int idx = classification.ForwardOnlyPassIndices[0];
            return new UrpDeferredRoutingDecision(
                deferredActive && !isTransparent ? UrpDeferredRouteKind.PostDeferredForwardOnly : UrpDeferredRouteKind.Forward,
                idx,
                passes[idx].LightMode,
                classification)
            {
                UsesClusteredLighting = clusteredActive
            };
        }

        if (classification.HasEnabledForward)
        {
            int idx = classification.ForwardPassIndices[0];
            return new UrpDeferredRoutingDecision(
                UrpDeferredRouteKind.Forward,
                idx,
                passes[idx].LightMode,
                classification)
            {
                UsesClusteredLighting = clusteredActive
            };
        }

        if (classification.DefaultUnlitPassIndices.Count > 0)
        {
            int idx = classification.DefaultUnlitPassIndices[0];
            return new UrpDeferredRoutingDecision(
                UrpDeferredRouteKind.Forward,
                idx,
                string.IsNullOrWhiteSpace(passes[idx].LightMode) ? "SRPDefaultUnlit" : passes[idx].LightMode,
                classification)
            {
                UsesClusteredLighting = clusteredActive
            };
        }

        return new UrpDeferredRoutingDecision(
            UrpDeferredRouteKind.NoColorPass,
            -1,
            null,
            classification)
        {
            UsesClusteredLighting = clusteredActive
        };
    }

    internal static UrpDeferredFramePlan BuildFramePlan(
        IReadOnlyList<UrpDeferredMaterialInput> materials,
        UrpRenderingPathMode rendererMode,
        bool deferredResolveAvailable)
    {
        ArgumentNullException.ThrowIfNull(materials);
        var gbuffer = new List<UrpDeferredFrameEntry>();
        var forwardOnly = new List<UrpDeferredFrameEntry>();
        var forward = new List<UrpDeferredFrameEntry>();
        var diagnostics = new List<UrpDeferredDiagnostic>();

        for (int i = 0; i < materials.Count; i++)
        {
            var mat = materials[i];
            var decision = RouteMaterial(
                mat.MaterialName,
                mat.ShaderName,
                mat.Passes,
                mat.IsTransparent,
                rendererMode,
                deferredResolveAvailable);

            switch (decision.Route)
            {
                case UrpDeferredRouteKind.DeferredGBuffer:
                    gbuffer.Add(new UrpDeferredFrameEntry(i, mat.MaterialName, mat.ShaderName, decision.PrimaryPassIndex, decision.SelectedLightMode ?? "UniversalGBuffer", mat.RenderQueue));
                    break;
                case UrpDeferredRouteKind.PostDeferredForwardOnly:
                    forwardOnly.Add(new UrpDeferredFrameEntry(i, mat.MaterialName, mat.ShaderName, decision.PrimaryPassIndex, decision.SelectedLightMode ?? "UniversalForwardOnly", mat.RenderQueue));
                    break;
                case UrpDeferredRouteKind.Forward:
                    forward.Add(new UrpDeferredFrameEntry(i, mat.MaterialName, mat.ShaderName, decision.PrimaryPassIndex, decision.SelectedLightMode ?? "UniversalForward", mat.RenderQueue));
                    break;
                case UrpDeferredRouteKind.DeferredPassRequiredDiagnostic when decision.Diagnostic != null:
                    diagnostics.Add(decision.Diagnostic);
                    break;
            }
        }

        int CompareEntries(UrpDeferredFrameEntry a, UrpDeferredFrameEntry b)
        {
            int q = a.RenderQueue.CompareTo(b.RenderQueue);
            return q != 0 ? q : a.MaterialIndex.CompareTo(b.MaterialIndex);
        }

        gbuffer.Sort(CompareEntries);
        forwardOnly.Sort(CompareEntries);
        forward.Sort(CompareEntries);

        return new UrpDeferredFramePlan(
            rendererMode,
            gbuffer.Count > 0,
            gbuffer,
            forwardOnly,
            forward,
            diagnostics);
    }
}

internal readonly record struct UrpMaterialInputWrapper(
    string MaterialName,
    string ShaderName,
    IReadOnlyList<UrpPassDescriptor> Passes,
    bool IsTransparent = false);
