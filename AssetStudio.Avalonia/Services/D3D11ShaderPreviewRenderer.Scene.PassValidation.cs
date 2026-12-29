#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    private static readonly IReadOnlySet<string> NoCapturedTextures = new HashSet<string>(StringComparer.Ordinal);
    private static readonly HashSet<string> UnsupportedScenePassKeywords = new(StringComparer.Ordinal)
    {
        "DOTS_INSTANCING_ON",
        "PROCEDURAL_INSTANCING_ON",
        "STEREO_INSTANCING_ON",
        "STEREO_MULTIVIEW_ON",
        "UNITY_SINGLE_PASS_STEREO"
    };

    internal static bool IsSceneCompatiblePass(LegacyShaderPreviewPass pass) =>
        !HasUnsupportedScenePassVariant(pass, out _);

    internal static bool SupportsScenePassVariant(LegacyShaderPreviewPass pass) =>
        pass.Vertex?.Bytecode is { Length: > 0 }
        && pass.Fragment?.Bytecode is { Length: > 0 }
        && IsSceneCompatiblePass(pass)
        && !pass.Keywords.Any(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains);

    internal static bool SceneRequiresFullMeshAttributes(ShaderPreviewScene? scene)
    {
        if (scene == null)
        {
            return false;
        }

        static bool PassRequiresExtraAttributes(LegacyShaderPreviewPass? pass)
        {
            if (pass?.Vertex?.Bytecode is not { Length: > 0 })
            {
                return false;
            }

            try
            {
                var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex, usesSecondaryUv: true, uiElements: false);
                for (int i = 0; i < attrs.Length; i++)
                {
                    var attr = attrs[i];
                    string name = attr.SemanticName;
                    if (name.Equals("COLOR", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("TANGENT", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("BLENDWEIGHT", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("BLENDWEIGHTS", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("BLENDINDICES", StringComparison.OrdinalIgnoreCase)
                        || (name.Equals("TEXCOORD", StringComparison.OrdinalIgnoreCase) && attr.SemanticIndex >= 2))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                return true;
            }

            return false;
        }

        if (scene.Operations != null)
        {
            for (int i = 0; i < scene.Operations.Count; i++)
            {
                if (scene.Operations[i] is ShaderPreviewDraw draw && PassRequiresExtraAttributes(draw.Pass))
                {
                    return true;
                }
            }
        }

        if (PassRequiresExtraAttributes(scene.ShadowCasterDraw?.Pass)
            || PassRequiresExtraAttributes(scene.ForwardAddDraw?.Pass)
            || PassRequiresExtraAttributes(scene.ForwardAddSpotDraw?.Pass)
            || PassRequiresExtraAttributes(scene.ForwardAddDirectionalDraw?.Pass)
            || PassRequiresExtraAttributes(scene.DepthNormalsDraw?.Pass)
            || PassRequiresExtraAttributes(scene.DepthOnlyDraw?.Pass)
            || PassRequiresExtraAttributes(scene.HdrpDistortionDraw?.Pass))
        {
            return true;
        }
        if (scene.AdditionalForwardAddDraws is { Count: > 0 } extraAdd)
        {
            for (int i = 0; i < extraAdd.Count; i++)
            {
                if (PassRequiresExtraAttributes(extraAdd[i].Pass)) return true;
            }
        }
        if (scene.AdditionalShadowCasterDraws is { Count: > 0 } extraShadow)
        {
            for (int i = 0; i < extraShadow.Count; i++)
            {
                if (PassRequiresExtraAttributes(extraShadow[i].Pass)) return true;
            }
        }

        return false;
    }

    private static bool TryExtractSceneDraws(
        ShaderPreviewScene scene,
        out List<ShaderPreviewDraw> draws,
        out HashSet<string> grabTextures,
        out bool isDeferredGBuffer,
        out string errorReason) =>
        TryExtractSceneDraws(scene, out draws, out grabTextures, out isDeferredGBuffer, out _, out errorReason);

    private static bool TryExtractSceneDraws(
        ShaderPreviewScene scene,
        out List<ShaderPreviewDraw> draws,
        out HashSet<string> grabTextures,
        out bool isDeferredGBuffer,
        out List<ShaderPreviewDraw>? deferredAddPasses,
        out string errorReason)
    {
        draws = [with(capacity: scene.Operations.Count)];
        grabTextures = [with(StringComparer.Ordinal)];
        isDeferredGBuffer = false;
        deferredAddPasses = null;
        errorReason = string.Empty;

        // Material previews resolve each GBuffer separately. A scene resolves all its opaque materials together.
        bool hdrp = scene.PipelineKind == RenderPipelineKind.Hdrp;
        bool builtIn = scene.PipelineKind == RenderPipelineKind.BuiltIn;
        string resolveName = hdrp ? HdrpDeferredLighting.PassName
            : builtIn ? BuiltInRenderPipelineProvider.DeferredResolvePassName
            : "URP Deferred Resolve";
        string gbufferMode = hdrp ? "GBuffer"
            : builtIn ? "Deferred"
            : "UniversalGBuffer";
        var allDraws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
        bool hasOnlyDrawsAndGrabs = scene.Operations.All(static op => op switch
        {
            ShaderPreviewDraw or ShaderPreviewGrab => true,
            ShaderPreviewDispatch or ShaderPreviewCopyMip or ShaderPreviewPresentSlice => false
        });
        if (!hasOnlyDrawsAndGrabs)
        {
            errorReason = "the shader uses compute or copy passes";
            return false;
        }

        bool deferredWithResolve = allDraws.Length >= 2
            && allDraws[^1].Pass.PassName.Equals(resolveName, StringComparison.Ordinal)
            && allDraws[^1].Geometry == ShaderPreviewGeometry.ScreenQuad
            && allDraws[..^1].Any(d => d.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase))
            && allDraws[..^1].All(d => d.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase)
                || (!hdrp && !builtIn && d.IsTerrainLayerAddPass));
        bool bareDeferred = !deferredWithResolve
            && allDraws.Length >= 1
            && allDraws.Any(d => d.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase))
            && allDraws.All(d => d.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase)
                || (!hdrp && !builtIn && d.IsTerrainLayerAddPass));

        if (deferredWithResolve || bareDeferred)
        {
            isDeferredGBuffer = true;
            int drawLimit = deferredWithResolve ? allDraws.Length - 1 : allDraws.Length;
            foreach (var op in scene.Operations)
            {
                _ = op switch
                {
                    ShaderPreviewGrab grab => AddGrab(grabTextures, grab.TextureName),
                    ShaderPreviewDraw or ShaderPreviewDispatch or ShaderPreviewCopyMip or ShaderPreviewPresentSlice => false
                };
            }
            for (int i = 0; i < drawLimit; i++)
            {
                var candidate = allDraws[i];
                if (!hdrp && !builtIn && candidate.IsTerrainLayerAddPass
                    && !candidate.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase))
                {
                    (deferredAddPasses ??= []).Add(candidate);
                }
                else
                {
                    draws.Add(candidate);
                }
            }
            return true;
        }

        foreach (var operation in scene.Operations)
        {
            bool supported = operation switch
            {
                ShaderPreviewGrab grab => AddGrab(grabTextures, grab.TextureName),
                ShaderPreviewDraw draw => AddDraw(draws, draw),
                ShaderPreviewDispatch or ShaderPreviewCopyMip or ShaderPreviewPresentSlice => false
            };
            if (!supported)
            {
                errorReason = "the shader uses compute or copy passes";
                return false;
            }
        }

        if (draws.Count == 0)
        {
            errorReason = "the shader has no forward pass";
            return false;
        }

        return true;

        static bool AddGrab(HashSet<string> set, string textureName)
        {
            set.Add(textureName);
            return true;
        }

        static bool AddDraw(List<ShaderPreviewDraw> list, ShaderPreviewDraw draw)
        {
            list.Add(draw);
            return true;
        }
    }

    private static bool IsSupportedBuiltInCameraTexture(string name) =>
        name is "_CameraDepthTexture" or "_CameraDepthNormalsTexture" or "_CameraOpaqueTexture";

    internal static bool SupportsSceneRendering(ShaderPreviewScene scene, out string reason)
    {
        bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
        if (scene.ImageEffect != null || scene.StereoLayout != null || scene.DepthBlitSamples != 0
            || scene.NoiseSettings != null || scene.LightingPass != BuiltInLightingPass.None)
        {
            reason = "the shader needs camera or post-processing inputs";
            return false;
        }

        if (!isSrp && scene.CameraTextures.Count != 0)
        {
            foreach (string camTex in scene.CameraTextures)
            {
                if (!IsSupportedBuiltInCameraTexture(camTex))
                {
                    reason = "the shader needs camera or post-processing inputs";
                    return false;
                }
            }
        }

        if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane
            or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
            or ShaderPreviewGeometry.Skybox))
        {
            reason = $"the shader draws {scene.Geometry} geometry";
            return false;
        }

        if (!TryExtractSceneDraws(scene, out var draws, out var grabTextures, out bool isDeferredGBuffer, out var deferredAddPasses, out reason))
        {
            return false;
        }

        if (deferredAddPasses is { Count: > 0 })
        {
            draws.AddRange(deferredAddPasses);
        }

        for (int i = 0; i < draws.Count; i++)
        {
            var draw = draws[i];
            if ((!isDeferredGBuffer && draw.Output != null) || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0)
            {
                reason = $"pass '{draw.Pass.PassName}' needs a special preview setup";
                return false;
            }

            if (HasUnsupportedScenePassVariant(draw.Pass, out string variantReason))
            {
                reason = variantReason;
                return false;
            }

            foreach (var stage in draw.Pass.Stages)
            {
                if (stage.StructuredBuffers.Length != 0 && !isSrp)
                {
                    reason = $"pass '{draw.Pass.PassName}' reads structured buffers";
                    return false;
                }

                foreach (var binding in stage.Textures)
                {
                    string source = draw.TextureSource(binding.Name);
                    if (!scene.Textures.ContainsKey(source)
                        && !grabTextures.Contains(source)
                        && !(scene.CameraTextures.Contains(source)
                            && (isSrp || IsSupportedBuiltInCameraTexture(source))))
                    {
                        reason = $"texture '{binding.Name}' is provided by the camera";
                        return false;
                    }
                }
            }
        }

        reason = string.Empty;
        return true;
    }

    private static bool HasUnsupportedScenePassVariant(LegacyShaderPreviewPass pass, out string reason)
    {
        if ((pass.Hull != null) != (pass.Domain != null))
        {
            reason = $"pass '{pass.PassName}' has an incomplete hull/domain tessellation stage pair";
            return true;
        }

        foreach (string keyword in pass.Keywords)
        {
            if (UnsupportedScenePassKeywords.Contains(keyword))
            {
                reason = $"pass '{pass.PassName}' requires unsupported variant keyword '{keyword}'";
                return true;
            }
        }

        if (pass.Vertex != null && pass.Fragment != null &&
            (PreviewSpirv.IsModule(pass.Vertex.Bytecode) || PreviewSpirv.IsModule(pass.Fragment.Bytecode)))
        {
            try
            {
                PreviewSpirv.ValidatePass(pass);
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                reason = $"pass '{pass.PassName}' cannot use its SPIR-V interface. {error.Message}";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }
}
