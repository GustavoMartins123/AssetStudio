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

public sealed record Scene3DShaderFrame(
    int Width,
    int Height,
    byte[] RgbaPixels,
    float[] Depth,
    IReadOnlySet<int> RenderedItemIndices,
    byte[]? TransparentRgbaPixels = null,
    float[]? TransparentDepth = null,
    nint SharedPresentHandle = 0,
    int PresentSlotIndex = -1,
    bool IsUnifiedSceneFrame = false)
{
    internal VulkanZeroCopyFramePacket? VulkanPresentPacket { get; init; }
    internal OpenGlPreviewDevice.PresentPacket? OpenGlPresentPacket { get; init; }
}

internal readonly record struct Scene3DShaderDraw(
    int ItemIndex,
    int MaterialKey,
    int MeshKey,
    NumericsMatrix4x4 WorldUnity,
    float ViewDepth,
    bool IsFallbackPbr = false,
    byte CastShadows = 1,
    byte ReceiveShadows = 1,
    int LightmapIndex = -1,
    NumericsVector4 LightmapScaleOffset = default,
    int ReflectionProbeIndex = -1,
    NumericsVector3 WorldCenterUnity = default,
    NumericsVector3 WorldBoundsExtentUnity = default,
    bool ShadowPassOnly = false,
    uint RenderingLayerMask = 1,
    Scene3DHeightFog? HeightFog = null,
    int SecondaryReflectionProbeIndex = -1,
    float ReflectionProbeBlendWeight = 1f,
    bool UseHdrpProbeVolumes = false);

internal readonly record struct Scene3DHdrpDecalProjectorDraw(
    int MaterialKey,
    Scene3DHdrpDecalProjectorInfo Projector);

internal readonly record struct Scene3DShaderRenderOptions(
    bool EnableShadows = true,
    bool EnableSkybox = true,
    bool EnableFog = true,
    bool UseSharedPresent = false,
    bool RequireCpuReadback = true,
    bool UnifiedMode = false,
    bool ReuseReadbackBuffer = false,
    bool EnableGpuOcclusionCulling = false,
    bool MeasureGpuTime = false)
{
    internal static Scene3DShaderRenderOptions LegacyDefault => new(
        EnableShadows: false,
        EnableSkybox: false,
        EnableFog: false,
        UseSharedPresent: false,
        RequireCpuReadback: true,
        UnifiedMode: false,
        ReuseReadbackBuffer: false,
        EnableGpuOcclusionCulling: false);

    internal static Scene3DShaderRenderOptions UnifiedDefault => new(
        EnableShadows: true,
        EnableSkybox: true,
        EnableFog: true,
        UseSharedPresent: false,
        RequireCpuReadback: true,
        UnifiedMode: true,
        ReuseReadbackBuffer: false,
        EnableGpuOcclusionCulling: false);
}

internal sealed record Scene3DLightmapGpuEntry(
    int Index,
    ShaderPreviewTexture? ColorLightmap,
    TextureFormat ColorFormat = TextureFormat.RGBAHalf,
    ShaderPreviewTexture? DirLightmap = null,
    ShaderPreviewTexture? ShadowMask = null);

internal sealed record Scene3DReflectionProbeGpuEntry(
    NumericsVector3 WorldPositionUnity,
    NumericsVector3 BoxMinUnity,
    NumericsVector3 BoxMaxUnity,
    float Intensity,
    float BlendDistance,
    bool BoxProjection,
    int Importance,
    bool IsHdr,
    ShaderPreviewTexture Cubemap,
    TextureFormat SourceFormat = TextureFormat.BC6H)
{
    public NumericsVector4 WorldToProbeRotationUnity { get; init; } = NumericsVector4.UnitW;
    public uint LightLayerMask { get; init; } = uint.MaxValue;
    public float ProbeWeight { get; init; } = 1f;
    public bool IsSphereInfluence { get; init; }
    public float SphereRadius { get; init; }
    public bool IsHdrpProbe { get; init; }
    public Scene3DReflectionProbeInfo? SourceProbeInfo { get; init; }
}

internal readonly record struct HdrpLitTexture(int Slot, bool Srgb, ShaderPreviewTexture? Texture, int TextureIndex);

internal sealed record FallbackPbrMaterialData(
    NumericsVector4 BaseColorLinear,
    NumericsVector4 EmissionColorLinear,
    NumericsVector4 UvScaleOffset,
    float Metallic = 0f,
    float Smoothness = 0.35f,
    float NormalScale = 1f,
    float OcclusionStrength = 1f,
    float AlphaCutoff = 0.5f,
    int AlphaMode = 0,
    FallbackMaskPackingMode MaskMode = FallbackMaskPackingMode.None,
    bool IsDoubleSided = false,
    bool IsUnlit = false,
    bool IsToon = false,
    bool IsWater = false,
    int RenderQueue = 2000,
    ShaderPreviewTexture? BaseMap = null,
    ShaderPreviewTexture? NormalMap = null,
    ShaderPreviewTexture? MaskMap = null,
    ShaderPreviewTexture? EmissionMap = null,
    bool UseVertexColor = false,
    bool AutoAlphaClip = false,
    int WrapU = -1,
    int WrapV = -1,
    int BaseMapTextureIndex = -1,
    int NormalMapTextureIndex = -1,
    int MaskMapTextureIndex = -1,
    int EmissionMapTextureIndex = -1)
{
    public bool IsUnityStandard { get; init; }
    public HdrpLitMaterial? HdrpLit { get; init; }
    public HdrpLitTexture[] HdrpMaps { get; init; } = [];

    public float ResolveMetallic(bool builtIn)
    {
        // Standard marks only the scalar _Metallic as [Gamma]. Texture samples are already linear.
        float value = Math.Clamp(Metallic, 0f, 1f);
        return builtIn && IsUnityStandard ? D3D11ShaderPreviewRenderer.SrgbToLinearChannel(value) : value;
    }
}

internal sealed class BitsetReadOnlySet : IReadOnlySet<int>
{
    private const int MaxDirectBitIndex = 1 << 20; // 1,048,576 items (128 KB max)
    private ulong[] _words = Array.Empty<ulong>();
    private int _usedWordCount;
    private int _bitCount;
    private HashSet<int>? _overflow;

    public int Count => _bitCount + (_overflow?.Count ?? 0);

    public void Reset()
    {
        if (_usedWordCount > 0)
        {
            Array.Clear(_words, 0, _usedWordCount);
            _usedWordCount = 0;
        }
        _bitCount = 0;
        _overflow?.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Add(int value)
    {
        if ((uint)value < MaxDirectBitIndex)
        {
            int wordIdx = value >> 6;
            if (wordIdx >= _words.Length)
            {
                GrowWords(wordIdx + 1);
            }
            ulong bit = 1UL << (value & 63);
            ulong old = _words[wordIdx];
            if ((old & bit) != 0UL)
            {
                return false;
            }
            _words[wordIdx] = old | bit;
            if (wordIdx + 1 > _usedWordCount)
            {
                _usedWordCount = wordIdx + 1;
            }
            _bitCount++;
            return true;
        }

        _overflow ??= new HashSet<int>();
        return _overflow.Add(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowWords(int minWords)
    {
        int newLen = Math.Min(MaxDirectBitIndex >> 6, Math.Max(16, (int)BitOperations.RoundUpToPowerOf2((uint)minWords)));
        if (newLen < minWords)
        {
            newLen = minWords;
        }
        Array.Resize(ref _words, newLen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int item)
    {
        if ((uint)item < MaxDirectBitIndex)
        {
            int wordIdx = item >> 6;
            return wordIdx < _usedWordCount && (_words[wordIdx] & (1UL << (item & 63))) != 0UL;
        }
        return _overflow != null && _overflow.Contains(item);
    }

    public IEnumerator<int> GetEnumerator()
    {
        int used = _usedWordCount;
        var words = _words;
        for (int w = 0; w < used; w++)
        {
            ulong bits = words[w];
            if (bits == 0UL)
            {
                continue;
            }
            int baseIdx = w << 6;
            while (bits != 0UL)
            {
                int tz = BitOperations.TrailingZeroCount(bits);
                yield return baseIdx + tz;
                bits &= bits - 1UL;
            }
        }
        if (_overflow is { Count: > 0 } overflow)
        {
            foreach (int item in overflow)
            {
                yield return item;
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Overlaps(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Count == 0)
        {
            return false;
        }
        foreach (int item in other)
        {
            if (Contains(item))
            {
                return true;
            }
        }
        return false;
    }

    public bool IsSupersetOf(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        foreach (int item in other)
        {
            if (!Contains(item))
            {
                return false;
            }
        }
        return true;
    }

    public bool IsProperSupersetOf(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int selfCount = Count;
        if (selfCount == 0)
        {
            return false;
        }
        int matched = CountUniqueMatches(other, out bool anyUnmatched);
        return !anyUnmatched && matched < selfCount;
    }

    public bool IsSubsetOf(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int selfCount = Count;
        if (selfCount == 0)
        {
            return true;
        }
        int matched = CountUniqueMatches(other, out _);
        return matched == selfCount;
    }

    public bool IsProperSubsetOf(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int selfCount = Count;
        int matched = CountUniqueMatches(other, out bool anyUnmatched);
        return matched == selfCount && anyUnmatched;
    }

    public bool SetEquals(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int selfCount = Count;
        int matched = CountUniqueMatches(other, out bool anyUnmatched);
        return !anyUnmatched && matched == selfCount;
    }

    private int CountUniqueMatches(IEnumerable<int> other, out bool anyUnmatched)
    {
        anyUnmatched = false;
        int selfCount = Count;
        if (selfCount == 0)
        {
            foreach (int _ in other)
            {
                anyUnmatched = true;
                break;
            }
            return 0;
        }

        if (other is IReadOnlySet<int> otherRoSet)
        {
            int matched = 0;
            foreach (int item in otherRoSet)
            {
                if (Contains(item))
                {
                    matched++;
                }
                else
                {
                    anyUnmatched = true;
                }
            }
            return matched;
        }

        var seen = new HashSet<int>();
        int uniqueMatched = 0;
        foreach (int item in other)
        {
            if (Contains(item))
            {
                if (seen.Add(item))
                {
                    uniqueMatched++;
                }
            }
            else
            {
                anyUnmatched = true;
            }
        }
        return uniqueMatched;
    }
}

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
            if (pass?.Vertex?.Bytecode is not { Length: > 0 } bytecode)
            {
                return false;
            }

            try
            {
                var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(bytecode, usesSecondaryUv: true, uiElements: false);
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
            || PassRequiresExtraAttributes(scene.HdrpDistortionDraw?.Pass))
        {
            return true;
        }

        return false;
    }

    private static bool TryExtractSceneDraws(
        ShaderPreviewScene scene,
        out List<ShaderPreviewDraw> draws,
        out HashSet<string> grabTextures,
        out bool isDeferredGBuffer,
        out string errorReason)
    {
        draws = [with(capacity: scene.Operations.Count)];
        grabTextures = [with(StringComparer.Ordinal)];
        isDeferredGBuffer = false;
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
            && allDraws[..^1].All(d => d.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase));
        bool bareDeferred = !deferredWithResolve
            && allDraws.Length >= 1
            && allDraws.All(d => d.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase));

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
                draws.Add(allDraws[i]);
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

    internal static bool SupportsSceneRendering(ShaderPreviewScene scene, out string reason)
    {
        bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
        if ((scene.CameraTextures.Count != 0 && !isSrp) || scene.ImageEffect != null || scene.StereoLayout != null || scene.DepthBlitSamples != 0
            || scene.NoiseSettings != null || scene.LightingPass != BuiltInLightingPass.None)
        {
            reason = "the shader needs camera or post-processing inputs";
            return false;
        }

        if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane
            or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
            or ShaderPreviewGeometry.Skybox))
        {
            reason = $"the shader draws {scene.Geometry} geometry";
            return false;
        }

        if (!TryExtractSceneDraws(scene, out var draws, out var grabTextures, out bool isDeferredGBuffer, out reason))
        {
            return false;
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
                        && !(isSrp && scene.CameraTextures.Contains(source)))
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

        reason = string.Empty;
        return false;
    }

    internal static bool HasColorBlending(ShaderPreviewState state) =>
        state.Blend && (state.Source != ShaderPreviewBlend.One
            || state.Destination != ShaderPreviewBlend.Zero
            || state.Operation != ShaderPreviewBlendOp.Add);

    internal static bool IsMirroredTransform(in NumericsMatrix4x4 world)
    {
        float det3 = world.M11 * (world.M22 * world.M33 - world.M23 * world.M32)
            - world.M12 * (world.M21 * world.M33 - world.M23 * world.M31)
            + world.M13 * (world.M21 * world.M32 - world.M22 * world.M31);
        return det3 < 0f;
    }

    internal static bool IsReversedZProjection(in NumericsMatrix4x4 projection) =>
        projection.M33 >= 0f && projection.M43 > 0f;

    internal static (float Near, float Far) ResolveProjectionNearFar(
        in NumericsMatrix4x4 projection,
        float? explicitNear = null,
        float? explicitFar = null)
    {
        bool hasExplicitNear = explicitNear.HasValue && float.IsFinite(explicitNear.Value) && explicitNear.Value > 0f;
        bool hasExplicitFar = explicitFar.HasValue && float.IsFinite(explicitFar.Value) && explicitFar.Value > 0f;
        if (hasExplicitNear && hasExplicitFar && explicitFar!.Value > explicitNear!.Value)
        {
            return (explicitNear.Value, explicitFar.Value);
        }

        if (PipelineUniformContext.IsOrthographic(projection))
        {
            double atZero = (double)projection.M43 / projection.M33;
            double atOne = ((double)projection.M43 - 1.0) / projection.M33;
            return ((float)Math.Min(atZero, atOne), (float)Math.Max(atZero, atOne));
        }

        double extractedNear;
        double extractedFar;
        if (IsReversedZProjection(in projection))
        {
            double m33Plus1 = (double)projection.M33 + 1.0;
            extractedNear = Math.Abs(m33Plus1) > 1e-9
                ? (double)projection.M43 / m33Plus1
                : ShaderPreviewCamera.Near;
            extractedFar = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : extractedNear * 10000.0;
        }
        else
        {
            extractedNear = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : ShaderPreviewCamera.Near;
            double m33Plus1 = (double)projection.M33 + 1.0;
            extractedFar = Math.Abs(m33Plus1) > 1e-7
                ? (double)projection.M43 / m33Plus1
                : extractedNear * 10000.0;
        }

        float near = hasExplicitNear
            ? explicitNear!.Value
            : (double.IsFinite(extractedNear) && extractedNear > 0.0 ? (float)extractedNear : ShaderPreviewCamera.Near);
        float far = hasExplicitFar
            ? explicitFar!.Value
            : (double.IsFinite(extractedFar) && extractedFar > near ? (float)extractedFar : MathF.Max(near * 1000f, ShaderPreviewCamera.Far));
        if (!float.IsFinite(far) || far <= near)
        {
            far = MathF.Max(near * 1000f, near + 1f);
        }

        return (near, far);
    }

    internal static NumericsMatrix4x4 ConvertProjectionToReversedZ(
        NumericsMatrix4x4 projection,
        float? cameraNear = null,
        float? cameraFar = null)
    {
        if (IsReversedZProjection(in projection))
        {
            return projection;
        }

        // For standard perspective projections with explicit (near, far), construct reversed-Z directly in double
        // precision to eliminate catastrophic cancellation in (-1 - M33) when far/near is very large.
        if (cameraNear.HasValue && cameraFar.HasValue
            && float.IsFinite(cameraNear.Value) && float.IsFinite(cameraFar.Value)
            && cameraNear.Value > 0f && cameraFar.Value > cameraNear.Value
            && MathF.Abs(projection.M34 + 1f) < 1e-5f
            && MathF.Abs(projection.M44) < 1e-5f
            && projection.M13 == 0f
            && projection.M23 == 0f)
        {
            double extractedNear = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : cameraNear.Value;
            if (Math.Abs(extractedNear - cameraNear.Value) <= Math.Max(1e-4, cameraNear.Value * 0.05))
            {
                double n = cameraNear.Value;
                double f = cameraFar.Value;
                double range = f - n;
                var exact = projection;
                exact.M33 = (float)(n / range);
                exact.M43 = (float)((n * f) / range);
                return exact;
            }
        }

        // General z_rev = w - z transform (column 3 becomes column 4 - column 3).
        var reversed = projection;
        reversed.M13 = (float)((double)projection.M14 - projection.M13);
        reversed.M23 = (float)((double)projection.M24 - projection.M23);
        reversed.M33 = (float)((double)projection.M34 - projection.M33);
        reversed.M43 = (float)((double)projection.M44 - projection.M43);
        return reversed;
    }

    internal static NumericsVector4 ReversedDepthParameters(float near, float far)
    {
        double n = Math.Max(1e-5, near);
        double f = Math.Max(n + 1e-4, far);
        double x = f / n - 1.0;
        return new NumericsVector4((float)x, 1f, (float)(x / f), (float)(1.0 / f));
    }

    internal static ShaderPreviewDepth InvertDepthTestForReversedZ(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Less => ShaderPreviewDepth.Greater,
        ShaderPreviewDepth.LEqual => ShaderPreviewDepth.GEqual,
        ShaderPreviewDepth.Greater => ShaderPreviewDepth.Less,
        ShaderPreviewDepth.GEqual => ShaderPreviewDepth.LEqual,
        _ => depth
    };

    internal static ShaderPreviewState AdaptStateForReversedZ(ShaderPreviewState state)
    {
        var invertedTest = InvertDepthTestForReversedZ(state.ZTest);
        float invertedFactor = state.OffsetFactor == 0f ? 0f : -state.OffsetFactor;
        int invertedUnits = -state.OffsetUnits;
        if (invertedTest == state.ZTest && invertedFactor == state.OffsetFactor && invertedUnits == state.OffsetUnits)
        {
            return state;
        }

        return state with
        {
            ZTest = invertedTest,
            OffsetFactor = invertedFactor,
            OffsetUnits = invertedUnits
        };
    }

    internal static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye) ConvertSceneCamera(
        NumericsMatrix4x4 viewRightHanded,
        NumericsMatrix4x4 openGlProjection,
        NumericsVector3 eyeRightHanded)
    {
        var mirror = NumericsMatrix4x4.CreateScale(-1f, 1f, 1f);
        var depthRemap = NumericsMatrix4x4.Identity;
        depthRemap.M33 = 0.5f;
        depthRemap.M43 = 0.5f;
        return (mirror * viewRightHanded, openGlProjection * depthRemap, new NumericsVector3(-eyeRightHanded.X, eyeRightHanded.Y, eyeRightHanded.Z));
    }

    internal static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye) ConvertSceneCameraReversedZ(
        NumericsMatrix4x4 viewRightHanded,
        NumericsMatrix4x4 openGlProjection,
        NumericsVector3 eyeRightHanded,
        float? cameraNear = null,
        float? cameraFar = null)
    {
        var (view, forwardProjection, eye) = ConvertSceneCamera(viewRightHanded, openGlProjection, eyeRightHanded);
        return (view, ConvertProjectionToReversedZ(forwardProjection, cameraNear, cameraFar), eye);
    }

    internal static float AcesToneMap(float x)
    {
        if (!float.IsFinite(x) || x <= 0f)
        {
            return 0f;
        }
        float mapped = (x * (2.51f * x + 0.03f)) / MathF.Max(x * (2.43f * x + 0.59f) + 0.14f, 1e-5f);
        return Math.Clamp(mapped, 0f, 1f);
    }

    internal static float LinearToSrgbChannel(float linear)
    {
        if (!float.IsFinite(linear) || linear <= 0f)
        {
            return 0f;
        }
        if (linear >= 1f)
        {
            return 1f;
        }
        return linear <= 0.0031308f
            ? 12.92f * linear
            : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    internal static float SrgbToLinearChannel(float srgb)
    {
        if (!float.IsFinite(srgb) || srgb <= 0f)
        {
            return 0f;
        }
        return srgb <= 0.04045f
            ? srgb / 12.92f
            : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
    }

    internal static byte[] ResolveHdrToRgba8(
        ReadOnlySpan<Half> hdrRgba,
        int pixelCount,
        bool transparent,
        ReadOnlySpan<float> unblendedDepth = default)
    {
        var output = new byte[checked(pixelCount * 4)];
        int count = Math.Min(pixelCount, hdrRgba.Length / 4);
        bool hasUnblendedMask = transparent && unblendedDepth.Length >= count;

        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            float r = (float)hdrRgba[o];
            float g = (float)hdrRgba[o + 1];
            float b = (float)hdrRgba[o + 2];
            float a = (float)hdrRgba[o + 3];
            if (!float.IsFinite(r)) r = 0f;
            if (!float.IsFinite(g)) g = 0f;
            if (!float.IsFinite(b)) b = 0f;
            if (!float.IsFinite(a)) a = 0f;

            if (!transparent)
            {
                output[o] = ToByte(LinearToSrgbChannel(AcesToneMap(r)));
                output[o + 1] = ToByte(LinearToSrgbChannel(AcesToneMap(g)));
                output[o + 2] = ToByte(LinearToSrgbChannel(AcesToneMap(b)));
                output[o + 3] = ToByte(Math.Clamp(a, 0f, 1f));
                continue;
            }

            bool isUnblendedPixel = hasUnblendedMask && unblendedDepth[i] < 1f
                && (r > 1e-6f || g > 1e-6f || b > 1e-6f || a > 1e-6f);
            if (isUnblendedPixel)
            {
                output[o] = ToByte(LinearToSrgbChannel(AcesToneMap(r)));
                output[o + 1] = ToByte(LinearToSrgbChannel(AcesToneMap(g)));
                output[o + 2] = ToByte(LinearToSrgbChannel(AcesToneMap(b)));
                output[o + 3] = 255;
            }
            else if (a > 1e-4f)
            {
                float alphaClamped = Math.Clamp(a, 0f, 1f);
                float invA = 1f / alphaClamped;
                float sr = LinearToSrgbChannel(AcesToneMap(r * invA)) * alphaClamped;
                float sg = LinearToSrgbChannel(AcesToneMap(g * invA)) * alphaClamped;
                float sb = LinearToSrgbChannel(AcesToneMap(b * invA)) * alphaClamped;
                output[o] = ToByte(sr);
                output[o + 1] = ToByte(sg);
                output[o + 2] = ToByte(sb);
                output[o + 3] = ToByte(alphaClamped);
            }
            else if (r > 1e-6f || g > 1e-6f || b > 1e-6f)
            {
                output[o] = ToByte(LinearToSrgbChannel(AcesToneMap(r)));
                output[o + 1] = ToByte(LinearToSrgbChannel(AcesToneMap(g)));
                output[o + 2] = ToByte(LinearToSrgbChannel(AcesToneMap(b)));
                output[o + 3] = 0;
            }
        }

        return output;
    }

    private static byte ToByte(float value) =>
        (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);

    internal static Dictionary<string, NumericsMatrix4x4> BuildObjectMatrices(NumericsMatrix4x4 world, NumericsMatrix4x4 view, NumericsMatrix4x4 projection)
    {
        var modelView = world * view;
        var modelViewProjection = modelView * projection;
        if (!NumericsMatrix4x4.Invert(world, out var inverseWorld))
        {
            inverseWorld = NumericsMatrix4x4.Identity;
        }

        if (!NumericsMatrix4x4.Invert(modelView, out var inverseModelView))
        {
            inverseModelView = NumericsMatrix4x4.Identity;
        }

        var inverseTransposeModelView = NumericsMatrix4x4.Transpose(inverseModelView);
        return new Dictionary<string, NumericsMatrix4x4>(StringComparer.Ordinal)
        {
            ["glstate_matrix_mvp"] = modelViewProjection,
            ["unity_MatrixMVP"] = modelViewProjection,
            ["glstate_matrix_modelview0"] = modelView,
            ["unity_MatrixMV"] = modelView,
            ["glstate_matrix_invtrans_modelview0"] = inverseTransposeModelView,
            ["unity_MatrixITMV"] = inverseTransposeModelView,
            ["_Object2World"] = world,
            ["unity_ObjectToWorld"] = world,
            ["_World2Object"] = inverseWorld,
            ["unity_WorldToObject"] = inverseWorld
        };
    }

    internal static uint[] ConvertSceneIndices(int[] indicesRightHanded)
    {
        var indices = new uint[indicesRightHanded.Length / 3 * 3];
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = (uint)indicesRightHanded[i];
        }

        return indices;
    }

    internal static PreparedScene3DShaderMesh BuildSceneMeshVertices(
        Mesh mesh,
        int firstSubMesh = 0,
        int subMeshCount = 0,
        float[]? positionOverride = null,
        float[]? normalOverride = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(
            mesh,
            firstSubMesh,
            subMeshCount,
            positionOverride,
            normalOverride,
            deformedFrame: positionOverride != null,
            out var sourceVertexIndices);
        if (!payload.IsValid)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        var interleaved = payload.InterleavedPosNormUv;
        int vertexCount = interleaved.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
        int meshVertexCount = mesh.m_VertexCount;
        var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];

        var tangents = mesh.m_Tangents;
        bool hasTangents = tangents != null && meshVertexCount > 0 && tangents.Length >= meshVertexCount * 4;
        var colors = mesh.m_Colors;
        bool hasColors = colors != null && meshVertexCount > 0 && colors.Length >= meshVertexCount * 4;
        var channels = new (float[]? Values, int Stride)[8];
        if (meshVertexCount > 0)
        {
            for (int channel = 0; channel < channels.Length; channel++)
            {
                var values = mesh.GetUV(channel);
                if (values == null || values.Length == 0)
                {
                    continue;
                }
                if (values.Length % meshVertexCount != 0)
                {
                    continue;
                }
                int stride = values.Length / meshVertexCount;
                if (stride is < 1 or > 4)
                {
                    continue;
                }
                channels[channel] = (values, stride);
            }
        }

        Span<NumericsVector4> uv = stackalloc NumericsVector4[8];
        bool[]? validAuthoredTangents = hasTangents ? new bool[vertexCount] : null;
        bool anyMissingTangent = !hasTangents;

        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
            int srcV = sourceVertexIndices != null && v < sourceVertexIndices.Length ? sourceVertexIndices[v] : v;
            bool validSource = (uint)srcV < (uint)meshVertexCount;
            var position = new NumericsVector4(-interleaved[o], interleaved[o + 1], interleaved[o + 2], 1f);
            var normal = new NumericsVector4(-interleaved[o + 3], interleaved[o + 4], interleaved[o + 5], 0f);

            var tangent = new NumericsVector4(1f, 0f, 0f, 1f);
            if (hasTangents && validSource)
            {
                int to = srcV * 4;
                float tx = tangents![to], ty = tangents[to + 1], tz = tangents[to + 2], tw = tangents[to + 3];
                if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) && float.IsFinite(tw)
                    && (tx * tx + ty * ty + tz * tz) > 1e-8f)
                {
                    tangent = new NumericsVector4(tx, ty, tz, tw == 0f ? 1f : tw);
                    validAuthoredTangents![v] = true;
                }
                else
                {
                    anyMissingTangent = true;
                }
            }

            var color = NumericsVector4.One;
            if (hasColors && validSource)
            {
                int co = srcV * 4;
                float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                {
                    color = new NumericsVector4(cr, cg, cb, ca);
                }
            }

            for (int channel = 0; channel < channels.Length; channel++)
            {
                var (values, stride) = channels[channel];
                NumericsVector4 coordinate = default;
                if (values != null && validSource)
                {
                    int baseIdx = srcV * stride;
                    for (int c = 0; c < stride; c++)
                    {
                        float val = values[baseIdx + c];
                        coordinate[c] = float.IsFinite(val) ? val : 0f;
                    }
                }
                else if (channel == 0)
                {
                    coordinate = new NumericsVector4(interleaved[o + 6], interleaved[o + 7], 0f, 0f);
                }
                uv[channel] = coordinate;
            }

            NumericsVector4 weights = NumericsVector4.UnitX;
            NumericsVector4 indicesAsUint = default;
            NumericsVector4 indicesAsFloat = default;
            if (validSource && mesh.m_Skin is { } skin && srcV < skin.Length && skin[srcV] is { } bones
                && bones.weight != null && bones.boneIndex != null)
            {
                int count = Math.Min(4, Math.Min(bones.weight.Length, bones.boneIndex.Length));
                if (count > 0)
                {
                    weights = default;
                    for (int c = 0; c < count; c++)
                    {
                        float bw = bones.weight[c];
                        weights[c] = float.IsFinite(bw) ? bw : 0f;
                        int bi = bones.boneIndex[c];
                        indicesAsFloat[c] = bi;
                        indicesAsUint[c] = BitConverter.Int32BitsToSingle(bi);
                    }
                }
            }

            vertices[v] = new ShaderPreviewRenderer.Vertex(
                position, normal, tangent, color,
                uv[0], uv[1], uv[2], uv[3], uv[4], uv[5], uv[6], uv[7],
                weights, indicesAsUint, indicesAsFloat);
        }

        var indices = ConvertSceneIndices(payload.Indices);
        if (vertices.Length == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        if (anyMissingTangent)
        {
            SynthesizeUvSpaceTangents(vertices, indices, validAuthoredTangents);
        }

        return new PreparedScene3DShaderMesh(vertices, indices) { Occluder = payload.OccluderMesh };
    }

    internal static void SynthesizeUvSpaceTangents(
        ShaderPreviewRenderer.Vertex[] vertices,
        ReadOnlySpan<uint> indices,
        bool[]? preserveAuthored = null)
    {
        int vertexCount = vertices.Length;
        if (vertexCount == 0)
        {
            return;
        }

        var tan1 = new NumericsVector3[vertexCount];
        var tan2 = new NumericsVector3[vertexCount];

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint ui0 = indices[i];
            uint ui1 = indices[i + 1];
            uint ui2 = indices[i + 2];
            if (ui0 >= (uint)vertexCount || ui1 >= (uint)vertexCount || ui2 >= (uint)vertexCount)
            {
                continue;
            }

            int i0 = (int)ui0;
            int i1 = (int)ui1;
            int i2 = (int)ui2;

            var p0 = vertices[i0].Position;
            var p1 = vertices[i1].Position;
            var p2 = vertices[i2].Position;
            var w0 = vertices[i0].Uv;
            var w1 = vertices[i1].Uv;
            var w2 = vertices[i2].Uv;

            float x1 = p1.X - p0.X, y1 = p1.Y - p0.Y, z1 = p1.Z - p0.Z;
            float x2 = p2.X - p0.X, y2 = p2.Y - p0.Y, z2 = p2.Z - p0.Z;
            float s1 = w1.X - w0.X, t1 = w1.Y - w0.Y;
            float s2 = w2.X - w0.X, t2 = w2.Y - w0.Y;

            float det = s1 * t2 - s2 * t1;
            if (!float.IsFinite(det) || MathF.Abs(det) <= 1e-12f)
            {
                continue;
            }

            float r = 1f / det;
            var sdir = new NumericsVector3((t2 * x1 - t1 * x2) * r, (t2 * y1 - t1 * y2) * r, (t2 * z1 - t1 * z2) * r);
            var tdir = new NumericsVector3((s1 * x2 - s2 * x1) * r, (s1 * y2 - s2 * y1) * r, (s1 * z2 - s2 * z1) * r);
            if (!float.IsFinite(sdir.X) || !float.IsFinite(sdir.Y) || !float.IsFinite(sdir.Z)
                || !float.IsFinite(tdir.X) || !float.IsFinite(tdir.Y) || !float.IsFinite(tdir.Z))
            {
                continue;
            }

            tan1[i0] += sdir;
            tan1[i1] += sdir;
            tan1[i2] += sdir;
            tan2[i0] += tdir;
            tan2[i1] += tdir;
            tan2[i2] += tdir;
        }

        for (int v = 0; v < vertexCount; v++)
        {
            if (preserveAuthored != null && preserveAuthored[v])
            {
                continue;
            }

            var nv = vertices[v].Normal;
            var n = new NumericsVector3(nv.X, nv.Y, nv.Z);
            float nLenSq = n.LengthSquared();
            n = float.IsFinite(nLenSq) && nLenSq > 1e-12f ? n / MathF.Sqrt(nLenSq) : NumericsVector3.UnitY;

            var t = tan1[v] - n * NumericsVector3.Dot(n, tan1[v]);
            float tLenSq = t.LengthSquared();
            NumericsVector4 synthesized;
            if (float.IsFinite(tLenSq) && tLenSq > 1e-10f)
            {
                t /= MathF.Sqrt(tLenSq);
                float handedness = NumericsVector3.Dot(NumericsVector3.Cross(n, t), tan2[v]) < 0f ? -1f : 1f;
                synthesized = new NumericsVector4(t, handedness);
            }
            else
            {
                var refAxis = MathF.Abs(n.Y) < 0.99f ? NumericsVector3.UnitY : NumericsVector3.UnitX;
                t = NumericsVector3.Normalize(NumericsVector3.Cross(refAxis, n));
                synthesized = new NumericsVector4(t, 1f);
            }

            vertices[v] = vertices[v] with { Tangent = synthesized };
        }
    }

    internal static ShaderPreviewState AdjustTransparentOverlayBlend(ShaderPreviewState state)
    {
        if (!state.Blend || state.Operation != ShaderPreviewBlendOp.Add)
        {
            return state;
        }

        if (state.Source == ShaderPreviewBlend.SrcAlpha && state.Destination == ShaderPreviewBlend.OneMinusSrcAlpha)
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        if (state.Destination == ShaderPreviewBlend.One)
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.Zero,
                DestinationAlpha = ShaderPreviewBlend.One,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        return state;
    }

    internal static void PromoteUnblendedTransparentAlpha(byte[] rgbaPixels, float[] transparentDepth) =>
        PromoteUnblendedTransparentAlpha(rgbaPixels, transparentDepth, promotePartialAlpha: false);

    internal static void PromoteUnblendedTransparentAlpha(byte[] rgbaPixels, float[] transparentDepth, bool promotePartialAlpha)
    {
        int pixelCount = Math.Min(rgbaPixels.Length / 4, transparentDepth.Length);
        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 4;
            if (transparentDepth[i] < 1f
                && (promotePartialAlpha ? rgbaPixels[o + 3] < 255 : rgbaPixels[o + 3] == 0)
                && (rgbaPixels[o] != 0 || rgbaPixels[o + 1] != 0 || rgbaPixels[o + 2] != 0 || (promotePartialAlpha && rgbaPixels[o + 3] != 0)))
            {
                rgbaPixels[o + 3] = 255;
            }
        }
    }

    internal static void CullOccludedTransparentDepth(float[] transparentDepth, float[] opaqueDepth)
    {
        int pixelCount = Math.Min(transparentDepth.Length, opaqueDepth.Length);
        for (int i = 0; i < pixelCount; i++)
        {
            float td = transparentDepth[i];
            if (td < 1f && td > opaqueDepth[i] + 1e-5f)
            {
                transparentDepth[i] = 1f;
            }
        }
    }

    internal sealed partial class SceneRenderer : IDisposable
    {
        private const int ProbeTargetSize = 128;
        private const int MaxBuiltInForwardAddLightsPerDraw = 4;
        private static readonly NumericsMatrix4x4 ProbeProjection = ConvertProjectionToReversedZ(
            NumericsMatrix4x4.CreatePerspectiveFieldOfView(1f, 1f, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far),
            ShaderPreviewCamera.Near,
            ShaderPreviewCamera.Far);
        private static readonly IReadOnlyDictionary<string, NumericsMatrix4x4> IdentityObjectMatrices =
            BuildObjectMatrices(NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity);
        private static readonly Lazy<(byte[] Vertex, byte[] Pixel)> SkyBackdropBytecode = new(BuildSkyBackdropDxbc);
        private static readonly Lazy<byte[]> SceneDeferredResolvePsBytecode = new(BuildSceneDeferredResolvePsDxbc);
        private static readonly Lazy<byte[]> BuiltInSceneDeferredResolvePsBytecode = new(BuildBuiltInSceneDeferredResolvePsDxbc);
        private static readonly PreviewTextureFormat[] SceneGBufferFormats =
        [
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.Rgba16Float
        ];
        private static readonly PreviewTextureFormat[] HdrpLightLayerFormats = [.. SceneGBufferFormats, PreviewTextureFormat.Rgba8Unorm];
        private static readonly string[] DynamicLightingKeys =
        [
            "_MainLightPosition",
            "_MainLightColor",
            "_MainLightOcclusionProbes",
            "_MainLightOcclusionProbesChannel",
            "_MainLightLayerMask",
            "_WorldSpaceLightPos0",
            "_LightColor0",
            "unity_SHAr",
            "unity_SHAg",
            "unity_SHAb",
            "unity_SHBr",
            "unity_SHBg",
            "unity_SHBb",
            "unity_SHC",
            "unity_AmbientSky",
            "unity_AmbientEquator",
            "unity_AmbientGround",
            "glstate_lightmodel_ambient",
            "UNITY_LIGHTMODEL_AMBIENT",
            "_GlossyEnvironmentColor",
            "glossyEnvironmentColor",
            "unity_IndirectSpecColor",
            "unity_FogParams",
            "unity_FogColor",
            "_MainLightShadowParams",
            "_MainLightShadowmapSize",
            "_MainLightShadowOffset0",
            "_MainLightShadowOffset1",
            "_MainLightShadowOffset2",
            "_MainLightShadowOffset3",
            "_CascadeShadowSplitSpheres0",
            "_CascadeShadowSplitSpheres1",
            "_CascadeShadowSplitSpheres2",
            "_CascadeShadowSplitSpheres3",
            "_CascadeShadowSplitSphereRadii",
            "_AdditionalLightsCount",
            "_FPParams0",
            "_FPParams1",
            "_FPParams2",
            "_LightShadowData",
            "unity_ShadowFadeCenterAndType",
            "_LightSplitsNear",
            "_LightSplitsFar",
            "_SubtractiveShadowColor",
            "unity_SpecCube0_HDR",
            "unity_SpecCube1_HDR",
            "_GlossyEnvironmentCubeMap_HDR"
        ];

        private const int DirectTableLimit = 4096;

        internal readonly record struct DrawSortEntry(ulong Key, int Index);

        private readonly IShaderPreviewDevice _device;
        private readonly bool _sharedPresentRequested;
        private GpuTextureHandle _externalPresentTarget;
        private readonly bool _deviceSupportsSplitStreams;
        private readonly bool _deviceSupportsCbRing;
        private readonly bool _deviceSupportsInstancedDrawing;
        private readonly bool _deviceSupportsIndirectDrawing;
        private readonly bool _deviceSupportsIndex16;
        private readonly bool _deviceSupportsIndexBufferOffset;

        // Dense slot tables with O(1) direct index fast path and overflow dictionary for out-of-range keys.
        private SceneMaterial?[] _denseMaterials = new SceneMaterial?[256];
        private readonly int[] _materialDirectSlots = new int[DirectTableLimit];
        private readonly Dictionary<int, int> _materialOverflowSlots = new();
        private readonly Stack<int> _freeMaterialSlots = new();
        private int _materialSlotHighWater;
        private int _materialCount;

        private SceneMesh[] _denseMeshes = new SceneMesh[256];
        private bool[] _denseMeshOccupied = new bool[256];
        private readonly int[] _meshDirectSlots = new int[DirectTableLimit];
        private readonly Dictionary<int, int> _meshOverflowSlots = new();
        private readonly Stack<int> _freeMeshSlots = new();
        private int _meshSlotHighWater;
        private int _meshCount;
        private ulong _shadowResourceRevision;

        private readonly BitsetReadOnlySet[] _renderedSetRing = [new(), new(), new(), new()];
        private int _renderedSetRingCursor;
        private const int ReadbackRingSlotCount = 4;
        private readonly byte[]?[] _readbackBufferRing = new byte[]?[ReadbackRingSlotCount];
        private int _readbackRingCursor;
        private int _readbackWidth;
        private int _readbackHeight;
        private DrawSortEntry[] _sortEntriesA = Array.Empty<DrawSortEntry>();
        private DrawSortEntry[] _sortEntriesB = Array.Empty<DrawSortEntry>();

        // D3D11.1 / GL / Vulkan dynamic 4 MB per-draw CB ring buffer + reusable chunk scratch arrays.
        private const int CbRingCapacityBytes = 4 * 1024 * 1024;
        private const int CbRingMaxSliceBytes = 65536;
        private const int CbRingChunkMaxDraws = 512;

        private readonly record struct CbRingSlice(int ByteOffset, int ByteSize);

        private GpuBufferHandle _cbRingBuffer;
        private int _cbRingCapacity;
        private int _cbRingAllocatedBytes;
        private int _cbRingAlignment = 256;
        private int _cbRingOffset;
        internal double LastFrameCpuMilliseconds { get; private set; }
        internal double LastFramePreparationMilliseconds { get; private set; }
        internal double LastFrameDrawMilliseconds { get; private set; }
        internal double LastFramePostProcessingMilliseconds { get; private set; }
        internal double LastFrameFinalCopyMilliseconds { get; private set; }
        private GpuFrameProfiler? _gpuProfiler;
        internal GpuFrameMetrics? LastFrameGpuMetrics { get; private set; }
        internal int LastFrameCbRingMapCount { get; private set; }
        internal int LastFrameCbRingSliceCount { get; private set; }
        internal int LastFrameDrawCallCount { get; private set; }
        internal int LastFrameInstancedDrawCallCount { get; private set; }
        internal int LastFrameInstancedInstanceCount { get; private set; }

        private const byte ChunkFlagFallback = 1;
        private const byte ChunkFlagIncludeFragment = 2;
        private const byte ChunkFlagSkipped = 4;
        private const byte ChunkFlagInstanced = 8;

        private readonly int[] _chunkItemIndices = new int[CbRingChunkMaxDraws];
        private readonly int[] _chunkBatchCounts = new int[CbRingChunkMaxDraws];
        private readonly DrawContext[] _chunkDrawContexts = new DrawContext[CbRingChunkMaxDraws];
        private readonly DrawMatrixCache[] _chunkMatrixCaches = new DrawMatrixCache[CbRingChunkMaxDraws];
        private readonly DrawMatrixCache[] _instancedBatchMatrixScratch = new DrawMatrixCache[512];
        private readonly byte[] _instancedCompileScratch = new byte[CbRingMaxSliceBytes];
        private byte[]? _instancedFallbackPackScratch;
        private readonly Dictionary<ShaderPreviewStage, ShaderPreviewStage> _expandedInstancedStages = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<LegacyShaderPreviewPass, LegacyShaderPreviewPass> _expandedInstancedPasses = new(ReferenceEqualityComparer.Instance);
        private readonly int[] _chunkFirstSlice = new int[CbRingChunkMaxDraws];
        private readonly byte[] _chunkDrawFlags = new byte[CbRingChunkMaxDraws];
        private readonly FallbackObjectCb[] _chunkFallbackCbs = new FallbackObjectCb[CbRingChunkMaxDraws];
        private readonly ShadowCasterCb[] _chunkShadowCbs = new ShadowCasterCb[CbRingChunkMaxDraws];
        private CbRingSlice[] _chunkSlices = new CbRingSlice[CbRingChunkMaxDraws * 4];
        private int _chunkSliceCount;
        private readonly SharedPerDrawBufferEntry?[] _packSeenShared = new SharedPerDrawBufferEntry?[16];
        private readonly CbRingSlice[] _packSeenSlices = new CbRingSlice[16];

        private readonly Dictionary<LegacyShaderPreviewPass, SceneGpuPass> _passes = new();
        private readonly Dictionary<PipelineCacheKey, GpuGraphicsPipelineHandle> _pipelines = new();
        private readonly Dictionary<int, int> _pipelineSortIds = new();
        private int _nextPipelineSortId = 1;
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _opaquePipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _singlePassHdrpGBufferPipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _transparentPipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _depthOnlyPipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _forwardAddPipelines = new();
        private GpuBufferHandle _defaultVertexStreamBuffer;
        private readonly Dictionary<(int Filter, int Wrap, bool Comparison), GpuSamplerHandle> _inlineSamplers = new();
        private readonly Dictionary<string, GpuBufferHandle> _namedStructuredBuffers = new(StringComparer.Ordinal);
        private readonly Dictionary<int, GpuBufferHandle> _defaultStructuredBuffers = new();
        private readonly Dictionary<SharedPerFrameBufferKey, SharedPerFrameBufferEntry> _sharedPerFrameBuffers = new();
        private readonly Dictionary<SharedPerDrawBucketKey, List<SharedPerDrawBufferEntry>> _sharedPerDrawBuffers = new();
        private readonly Dictionary<SharedPerFrameBufferKey, SharedShadowLayerBufferGroup> _sharedShadowLayerGroups = new();
        private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot, int ByteSize), GpuBufferHandle> _sharedDynamicPerDrawBuffers = new();
        private readonly Dictionary<string, SharedFrameValuesEntry> _sharedFrameValues = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NumericsVector4> _probeFrameValuesScratch = new(64, StringComparer.Ordinal);
        private readonly Dictionary<string, NumericsVector4> _sharedShadowCasterFrameValues = new(16, StringComparer.Ordinal);
        private readonly Dictionary<int, CachedPerObjectLightIndices> _perObjectLightIndicesCache = new();
        private Scene3DLightInfo[]? _cachedAdditionalLightsSource;
        private int _cachedAdditionalLightsProbeCount = -1;
        private ForwardPlusClusterCamera? _cachedAdditionalLightsClusterCamera;
        private ProbeAtlas? _cachedAdditionalLightsClusterAtlas;
        private PackedUrpAdditionalLights? _cachedPackedAdditionalLinear;
        private long _packedAdditionalGeneration;
        private long _drawSeq;
        private static readonly ShaderPreviewTextureDimension[] ResidentStubProbeDimensions =
        [
            ShaderPreviewTextureDimension.Texture2D,
            ShaderPreviewTextureDimension.Cube,
            ShaderPreviewTextureDimension.Texture2DArray,
            ShaderPreviewTextureDimension.Texture3D,
            ShaderPreviewTextureDimension.TextureCubeArray
        ];

        private readonly ConditionalWeakTable<ShaderPreviewTexture, UploadedTextureRefEntry> _texturesByReference = new();
        private readonly Dictionary<SharedTextureKey, ShaderPreviewRenderer.GpuTexture> _sharedTextures = new();
        private readonly ConcurrentDictionary<(string AssetCacheKey, bool Srgb, ShaderPreviewTextureDimension Dimension), ShaderPreviewTexture> _residentTextureStubs = new();
        private readonly List<GpuTextureHandle> _targetTextures = new();
        private readonly List<GpuSamplerHandle> _targetSamplers = new();
        private readonly List<Scene3DShaderDraw> _visibleScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _builtinDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _hdrpDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaScratch = new();
        private readonly List<Scene3DShaderDraw> _transparentScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnTransparentsScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnUnblendedTransparentsScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnBlendedTransparentsScratch = new();
        private readonly List<Scene3DLightInfo> _forwardAddLightsScratch = new(MaxBuiltInForwardAddLightsPerDraw);
        private readonly HashSet<(int MaterialKey, string PassName)> _warnedPassErrors = new();
        private readonly Comparison<Scene3DShaderDraw> _transparentSortComparison;
        private readonly SceneFrameContext _frameContext = new();
        private Half[]? _hdrReadbackScratch;
        private int _targetWidth, _targetHeight;
        private bool _linearTargets, _linearMaterials, _targetsUnified, _depthTargetHasStencil;
        private int _stencilMaterialCount;
        internal bool LastDepthTargetHasStencil => _depthTargetHasStencil;
        private volatile bool _disposed;
        private long _frameId;
        private float _lastFrameTime;
        private bool _hasLastFrameTime;
        private AdvancedPostFxVolumeStack? _advancedPostFxStack;
        private EvaluatedAdvancedPostFxState? _advancedPostFxOverride;
        private NumericsMatrix4x4 _prevFrameViewProj;
        private NumericsVector3 _prevFrameEye;
        private bool _hasPrevFrameViewProj;
        private GpuTextureHandle _target, _depthTexture, _transparentDepthTexture;
        private ShaderPreviewRenderer.GpuTexture _opaqueCopy, _depthCopy;
        private GpuTextureHandle _depthArrayCopy;
        private readonly HashSet<DynamicTextureKind> _decalInputs = new();
        private readonly Dictionary<DynamicTextureKind, GpuTextureHandle> _decalTargets = new();
        private GpuGraphicsPipelineHandle _skyPipeline;
        private GpuGraphicsPipelineHandle _skyDepthPipeline;
        private GpuBufferHandle _skyVertexBuffer, _skyIndexBuffer, _skyConstantBuffer;
        private bool _skyInitialized;

        // Reuse the geometry attachments between pipeline-specific lighting passes.
        private GpuTextureHandle _gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3;
        private int _gbufferWidth, _gbufferHeight;
        private GpuGraphicsPipelineHandle _gbufferResolvePipeline;
        private GpuGraphicsPipelineHandle _builtinGbufferResolvePipeline;
        private GpuBufferHandle _gbufferResolveCb;
        private GpuBufferHandle _builtinGbufferResolveCb;
        private GpuGraphicsPipelineHandle _hdrpResolvePipeline;
        private GpuBufferHandle _hdrpResolveCb;
        private GpuSamplerHandle _gbufferResolveSampler;
        private bool _gbufferResolveInitialized;

        // Dynamic mutable Forward+ structured buffers (lazily allocated per shader-declared LightData stride: 80B / 84B / etc.)
        private sealed class DynamicAdditionalLightsBufferEntry
        {
            public GpuBufferHandle Handle;
            public int ByteLen;
            public long LastUpdatedFrameId;
        }
        private readonly Dictionary<int, DynamicAdditionalLightsBufferEntry> _dynamicAdditionalLightsByStride = new();
        private GpuBufferHandle _dynamicForwardPlusZBinSb;
        private int _dynamicForwardPlusZBinSbByteLen;
        private GpuBufferHandle _dynamicForwardPlusTileSb;
        private int _dynamicForwardPlusTileSbByteLen;

        private sealed class UploadedTextureRefEntry
        {
            public bool HasDirect;
            public ShaderPreviewRenderer.GpuTexture Direct;
            public bool HasGenerateMips;
            public ShaderPreviewRenderer.GpuTexture GenerateMips;
        }

        private struct PassBindState
        {
            public GpuGraphicsPipelineHandle LastPipeline;
            public byte LastStencilRef;
            public GpuBufferHandle LastVertexBuffer;
            public GpuBufferHandle LastIndexBuffer;
            public int LastIndexByteOffset;
            public PreviewVertexLayoutKind LastVertexLayout;
            public PreviewPrimitiveTopology LastTopology;
            public bool HasVertexBinding;
            public CompiledPass? LastMaterialPass;
            public bool HasPipeline;
            public bool IsFallbackBound;
            public int LastFallbackMaterialKey;
            public GpuSamplerHandle LastFallbackSampler;
            public int LastLightmapIndex;
            public GpuTextureHandle LastSpecCubeImage;
            public GpuTextureHandle LastSpecCube1Image;
            public CompiledReflectionProbe? HdrpFirstProbe;
            public CompiledReflectionProbe? HdrpSecondProbe;
            public BoundCbSlots LastVsCbIds;
            public BoundCbSlots LastPsCbIds;

            public void InvalidateConstantBuffers()
            {
                LastVsCbIds = default;
                LastPsCbIds = default;
            }
        }

        private struct DrawMatrixCache
        {
            public NumericsMatrix4x4 World;
            public NumericsMatrix4x4 InverseWorld;
            public NumericsMatrix4x4 ModelView;
            public NumericsMatrix4x4 ModelViewProjection;
            public NumericsMatrix4x4 InverseTransposeModelView;
            public bool IsMirrored;
            public bool HasInverseWorld;
            public bool HasModelView;
            public bool HasModelViewProjection;
            public bool HasInverseTransposeModelView;
        }

        private sealed class SceneFrameContext
        {
            public long FrameId;
            public int Width;
            public int Height;
            public float Near;
            public float Far;
            public float Time;
            public float DeltaTime;
            public NumericsMatrix4x4 View;
            public NumericsMatrix4x4 RenderProjection;
            public NumericsMatrix4x4 ViewProj;
            public NumericsMatrix4x4 InvViewProj;
            public NumericsVector3 Eye;
            public Scene3DEffectiveLighting? SceneLighting;
            public (Scene3DHeightFogVolume? Volume, float Weight) HeightFog;
            public Scene3DShaderRenderOptions Options;

            public NumericsVector3 MainLightDirLH;
            public NumericsVector3 MainLightColorLinear;
            public NumericsVector3 MainLightColorGamma;
            public float MainLightShadowStrength;
            public bool MainLightSoftShadows;
            public float MainLightShadowBias;
            public float MainLightShadowNormalBias;

            public bool ShadowActive;
            public bool ScreenSpaceShadowReady;
            public NumericsMatrix4x4 LightView;
            public NumericsMatrix4x4 LightOrthoRev;
            public NumericsMatrix4x4 LightViewProj;
            public NumericsMatrix4x4 WorldToShadow0;
            public NumericsVector4 ShadowBiasUrp;
            public NumericsVector4 ShadowBiasBuiltIn;
            public PackedMainLightShadowUniforms PackedShadows;

            internal static readonly PackedUrpAdditionalLights EmptyUrpLights = UrpRenderPipelineProvider.PackAdditionalLights(null);
            public PackedUrpAdditionalLights PackedAdditionalLinear = EmptyUrpLights;
            public bool HasDynamicAdditionalLights;
            public uint HdrpDirectionalLightCount;
            public bool IsHdrpScene;
            public bool UseBuiltInStandard;
            public bool HasHdrpVolumeState;
            public EvaluatedHdrpVolumeState HdrpVolumeState;
            public float HdrpExposureMultiplier = 1f;
            public float HdrpInverseExposureMultiplier = 1f;
            public bool HasHdrpSky;
            public bool HasHdrpLightingIbl;
            public GpuTextureHandle HdrpSkyCube;
            public GpuTextureHandle HdrpSkyCubeArray;
            public GpuTextureHandle HdrpDeferredIblCube;
            public float HdrpDeferredIblMaxMip;
            public float HdrpDeferredIblIntensity;
            public uint HdrpDeferredIblLayers = 255u;
            public bool HdrpDirectionalShadowActive;
            public bool HdrpPunctualShadowActive;
            public uint HdrpCascadeShadowCount;
            public int HdrpDirectionalShadowIndex = -1;
            public NumericsVector4 HdrpCascadeShadowAtlasSize = NumericsVector4.One;
            public NumericsVector4 HdrpShadowAtlasSize = NumericsVector4.One;
            public NumericsVector3 HdrpDirectionalShadowTintLinear;
            public float HdrpDirectionalShadowDimmer;
            public float HdrpDirectionalShadowPenumbraTint;
            public bool HdrpDecalPrepassActive;
            public uint HdrpActiveProbeCount;
            public bool HasHdrpLitDraws;
            public bool HasHdrpLitLightTiles;
            public bool InstanceByMaterial;
            public bool HdrpLitScreenActive;
            public bool HdrpLitSsr;
            public bool HdrpSubsurfaceActive;
            public int HdrpSubsurfaceSamples;
            public bool HdrpLitApv;
            public bool HdrpLitContactShadows;
            public bool HasHdrpMaterials;
            public ShaderPreviewRenderer.GpuTexture HdrpSceneReflection;
            public NumericsVector4 HdrpSceneReflectionParams;
            public HdrpRenderPipelineProvider.HdrpFogShaderParams HdrpFog;
            public NumericsVector4[]? HdrpDpShapeParams;
            public NumericsVector4[]? HdrpDpTransmissionTints;
            public NumericsVector4[]? HdrpDpWorldScales;
            public NumericsVector4[]? HdrpDpDualLobe;
            public uint[]? HdrpDpHashTable;
            public uint HdrpDpCount = 1u;
            public uint HdrpDpTexturingModeFlags;
            public uint HdrpDpTransmissionFlags;
            public NumericsVector4 HdrpCookieAtlasSize = NumericsVector4.One;
            public NumericsVector4 HdrpCookieAtlasData = new(1f, 1f, 0f, 0f);
            public bool HdrpSsaoReady;
            public bool HdrpAutoExposureActive;
            public bool HdrpAutoExposureSnapImmediate;
            public float HdrpAutoExposureDeltaTime;
            public GpuTextureHandle HdrpAutoExposureStateTex;
            public GpuTextureHandle HdrpBloomTexture;
            public bool UrpDepthNormalsReady;
            public bool UrpRenderingLayersReady;
            public bool UrpSsaoReady;
            public float UrpSsaoDirectLightingStrength;

            public NumericsVector4 FogParamsLinear;
            public NumericsVector4 FogColorLinear;
            public NumericsVector4 FogParamsGamma;
            public NumericsVector4 FogColorGamma;
            public int ActiveFogMode;
            public UnityShaderShVectors AmbientSh;
            public NumericsVector3 AmbientSkyLinear;
            public NumericsVector3 AmbientEquatorLinear;
            public NumericsVector3 AmbientGroundLinear;
            public float ReflectionIntensity = 1f;
            public ProbeAtlas? ReflectionAtlas;

            public ShaderPreviewRenderer.GpuTexture DefaultSpecCube;
            public NumericsVector4 DefaultSpecCubeHdrLinear;
            public NumericsVector4 DefaultSpecCubeHdrGamma;
            public NumericsVector4 DefaultSpecCubeHdrFallback;

            public EvaluatedAdvancedPostFxState AdvancedPostFx;
            public bool HasAdvancedPostFx;
            public bool PlanarReflectionReady;
            public NumericsMatrix4x4 PlanarReflViewProj;
            public Scene3DPlanarReflectionProbe? ActivePlanarProbe;
            public bool ApvActive;
            public UnityShaderShVectors ApvBaseSh;
        }

        private struct DrawContext
        {
            public Scene3DShaderDraw Draw;
            public NumericsVector3 WorldCenterLH;
            public NumericsVector4 LightmapST;
            public CompiledLightmap? Lightmap;
            public ShaderPreviewRenderer.GpuTexture SpecCube;
            public NumericsVector4 SpecCubeHdrLinear;
            public NumericsVector4 SpecCubeHdrGamma;
            public NumericsVector4 SpecCubeHdrFallback;
            public CompiledReflectionProbe? HdrpFirstProbe;
            public CompiledReflectionProbe? HdrpSecondProbe;
            public NumericsVector4 SpecCubeBoxMin;
            public NumericsVector4 SpecCubeBoxMax;
            public NumericsVector4 SpecCubeProbePos;
            public NumericsVector4 SpecCubeRotation;
            public ShaderPreviewRenderer.GpuTexture SpecCube1;
            public NumericsVector4 SpecCube1HdrLinear;
            public NumericsVector4 SpecCube1HdrGamma;
            public NumericsVector4 SpecCube1BoxMin;
            public NumericsVector4 SpecCube1BoxMax;
            public NumericsVector4 SpecCube1ProbePos;
            public NumericsVector4 SpecCube1Rotation;
            public bool HasUrpLightIndices;
            public NumericsVector4 UrpLightData;
            public NumericsVector4 UrpLightIndices0;
            public NumericsVector4 UrpLightIndices1;
            public bool HasBuiltInVertexLights;
            public PackedBuiltInVertexLights BuiltInVertexLights;
            public NumericsMatrix4x4 ForwardAddWorldToLight;
            public NumericsVector4 ForwardAddLightPos;
            public NumericsVector4 ForwardAddLightColor;
            public bool IsForwardAddPass;
            public NumericsMatrix4x4 HdrpDecalNormalToWorld;
            public uint HdrpDecalLayerMask;
        }

        public SceneRenderer()
            : this(ShaderPreviewRendererFactory.Default.CreateDevice(), enableSharedPresent: false)
        {
        }

        public SceneRenderer(long? preferredAdapterLuid, bool enableSharedPresent = false, bool singleThreaded = false)
            : this(ShaderPreviewRendererFactory.Default.CreateDevice(preferredAdapterLuid, singleThreaded), enableSharedPresent)
        {
        }

        public SceneRenderer(IShaderPreviewDevice device)
            : this(device, enableSharedPresent: false)
        {
        }

        public SceneRenderer(IShaderPreviewDevice device, bool enableSharedPresent)
        {
            ArgumentNullException.ThrowIfNull(device);
            _device = device;
            _sharedPresentRequested = enableSharedPresent;
            var deviceType = device.GetType();
            _deviceSupportsSplitStreams = ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.SetVertexStreams), expectedParameterCount: 2);
            _deviceSupportsCbRing = device.Capabilities.SupportsConstantBufferRange
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.MapDynamicBuffer))
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.UnmapDynamicBuffer))
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.SetConstantBufferRange));
            _deviceSupportsInstancedDrawing = device.Capabilities.SupportsInstancedDrawing
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.DrawIndexedInstanced));
            _deviceSupportsIndirectDrawing = device.Capabilities.SupportsIndirectDrawing
                && device.Capabilities.SupportsCompute
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.DrawIndexedInstancedIndirect))
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.CreateIndirectArgumentsBuffer))
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.SetTextureMip))
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.SetComputeOutputMip));
            _deviceSupportsIndex16 = device.Capabilities.SupportsIndex16;
            _deviceSupportsIndexBufferOffset = device.Capabilities.SupportsIndexBufferOffset
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.SetGeometry), expectedParameterCount: 5)
                && ImplementsDeviceMethod(deviceType, nameof(IShaderPreviewDevice.SetVertexStreams), expectedParameterCount: 3);
            Array.Fill(_materialDirectSlots, -1);
            Array.Fill(_meshDirectSlots, -1);
            InitFallbackDenseTables();
            _decalSortComparison = CompareDecals;
            _transparentSortComparison = (a, b) =>
            {
                int qa = GetDrawRenderQueue(in a);
                int qb = GetDrawRenderQueue(in b);
                int cmp = qa.CompareTo(qb);
                return cmp != 0 ? cmp : b.ViewDepth.CompareTo(a.ViewDepth);
            };
        }

        private BitsetReadOnlySet AcquireRenderedSet()
        {
            int idx = _renderedSetRingCursor;
            _renderedSetRingCursor = (idx + 1) & 3;
            var set = _renderedSetRing[idx];
            set.Reset();
            return set;
        }

        private void UpdateReadbackStorage(int width, int height, Scene3DShaderRenderOptions options)
        {
            bool readback = !options.UnifiedMode || options.RequireCpuReadback;
            if (_readbackWidth != 0 && (!readback || _readbackWidth != width || _readbackHeight != height))
            {
                if (_device is D3D11PreviewDevice dx11)
                    dx11.ReleaseReadback();
                else if (_device is VulkanPreviewDevice vulkan)
                    vulkan.ReleaseReadback();
                _hdrReadbackScratch = null;
                Array.Clear(_readbackBufferRing);
                _readbackRingCursor = 0;
            }
            _readbackWidth = readback ? width : 0;
            _readbackHeight = readback ? height : 0;
        }

        private byte[] AcquireReadbackBuffer(int width, int height)
        {
            int byteCount = checked(width * height * 4);
            int idx = _readbackRingCursor;
            _readbackRingCursor = (idx + 1) & (ReadbackRingSlotCount - 1);
            var existing = _readbackBufferRing[idx];
            if (existing == null || existing.Length != byteCount)
            {
                existing = GC.AllocateUninitializedArray<byte>(byteCount);
                _readbackBufferRing[idx] = existing;
            }
            return existing;
        }

        private byte[] ReadPresentPixels(
            GpuTextureHandle source,
            int width,
            int height,
            bool reuseBuffer)
        {
            if (reuseBuffer)
            {
                var buf = AcquireReadbackBuffer(width, height);
                _device.ReadPixelsInto(source, width, height, PreviewTextureFormat.Rgba8Unorm, buf);
                return buf;
            }

            return _device.ReadPixels(source, width, height, PreviewTextureFormat.Rgba8Unorm);
        }

        public string BackendName => _device.BackendName;

        public ShaderPreviewBackendKind BackendKind => _device.BackendKind;

        public bool SupportsSharedPresent => _sharedPresentRequested &&
            (_device.BackendKind == ShaderPreviewBackendKind.Direct3D11 || _device is OpenGlPreviewDevice { SharesViewport: true });

        internal bool HasExternalPresentTarget => _externalPresentTarget.IsValid;

        internal void SetExternalPresentTarget(GpuTextureHandle target)
        {
            if (!target.IsValid)
            {
                throw new ArgumentException("The external present target is invalid.", nameof(target));
            }

            if (_device.BackendKind != ShaderPreviewBackendKind.Vulkan && _device is not OpenGlPreviewDevice { SharesViewport: true })
            {
                throw new NotSupportedException("External present targets require Vulkan or a shared OpenGL context.");
            }

            _externalPresentTarget = target;
        }

        internal void ClearExternalPresentTarget() => _externalPresentTarget = default;

        internal GpuTextureHandle ExternalPresentTarget => _externalPresentTarget;

        internal bool ForceMonolithicVertexLayout { get; set; }
        internal bool ForceHdrpDepthPrepass { get; set; }
        internal bool ForceDisableCbRingBuffer { get; set; }
        internal bool ForceDisableShadowCache { get; set; }
        internal bool ForceBruteForceShadowCulling { get; set; }
        internal bool ForceDisableInstancing { get; set; }
        internal bool ForceDisableIndex16 { get; set; }
        internal bool UsesSplitVertexStreams => _deviceSupportsSplitStreams && !ForceMonolithicVertexLayout;
        internal bool UsesCbRingBuffer => _deviceSupportsCbRing && !ForceDisableCbRingBuffer;
        internal bool UsesInstancedDrawing => _deviceSupportsInstancedDrawing && !ForceDisableInstancing;
        internal bool UsesIndex16Buffers => _deviceSupportsIndex16 && !ForceDisableIndex16;
        internal bool UsesIndexBufferOffsets => _deviceSupportsIndexBufferOffset;

        internal void SetAdvancedPostFxStack(AdvancedPostFxVolumeStack? stack)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _advancedPostFxStack = stack;
        }

        internal void SetAdvancedPostFxState(EvaluatedAdvancedPostFxState? state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _advancedPostFxOverride = state;
        }

        internal void ResetMotionBlurHistory()
        {
            _hasPrevFrameViewProj = false;
        }

        private static bool ImplementsDeviceMethod(Type deviceType, string methodName, int expectedParameterCount = -1)
        {
            var map = deviceType.GetInterfaceMap(typeof(IShaderPreviewDevice));
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                var ifaceMethod = map.InterfaceMethods[i];
                if (ifaceMethod.Name == methodName
                    && (expectedParameterCount < 0 || ifaceMethod.GetParameters().Length == expectedParameterCount))
                {
                    if (map.TargetMethods[i].DeclaringType != typeof(IShaderPreviewDevice))
                    {
                        return true;
                    }
                    if (expectedParameterCount >= 0)
                    {
                        return false;
                    }
                }
            }
            return false;
        }

        public Scene3DShaderFrame Render(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting = null,
            float? cameraNear = null,
            float? cameraFar = null) =>
            RenderCore(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar,
                Scene3DShaderRenderOptions.LegacyDefault);

        public Scene3DShaderFrame Render(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DShaderRenderOptions options,
            Scene3DEffectiveLighting? sceneLighting = null,
            float? cameraNear = null,
            float? cameraFar = null) =>
            RenderCore(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options);

        private Scene3DShaderFrame RenderCore(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options)
        {
            LastFrameGpuMetrics = null;
            long start = Stopwatch.GetTimestamp();
            try
            {
                return RenderCoreUnmeasured(draws, view, projection, eye, width, height, time, token,
                    sceneLighting, cameraNear, cameraFar, options);
            }
            finally
            {
                if (_device is OpenGlPreviewDevice) ClearExternalPresentTarget();
                LastFrameCpuMilliseconds = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            }
        }

        private Scene3DShaderFrame RenderCoreUnmeasured(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            _renderCallSeq++;
            LastFrameCbRingMapCount = 0;
            LastFrameCbRingSliceCount = 0;
            LastFrameDrawCallCount = 0;
            LastFrameInstancedDrawCallCount = 0;
            LastFrameInstancedInstanceCount = 0;
            LastFramePreparationMilliseconds = 0;
            LastFrameDrawMilliseconds = 0;
            LastFramePostProcessingMilliseconds = 0;
            LastFrameFinalCopyMilliseconds = 0;
            if (options.MeasureGpuTime && (!options.UnifiedMode || !options.RequireCpuReadback ||
                options.UseSharedPresent || HasExternalPresentTarget))
                throw new NotSupportedException("GPU measurements require a unified frame with direct CPU readback.");
            if (options.UseSharedPresent && !HasExternalPresentTarget &&
                _device.BackendKind != ShaderPreviewBackendKind.Direct3D11 &&
                _device is not OpenGlPreviewDevice { SharesViewport: true })
                throw new NotSupportedException($"{_device.BackendName} requires a shared viewport target for presentation.");
            LastGpuHiZBuildActive = false;
            LastIndirectDrawCount = 0;
            LastGpuPhase2RescueDispatched = false;
            LastFrameAdvancedPostFxPassCount = 0;
            LastFramePlanarReflectionActive = false;
            LastFrameVolumetricFogActive = false;
            LastFrameVolumetricFogUsedCompute = false;
            LastFrameSsrActive = false;
            LastFrameApvActive = false;

            if (!options.UnifiedMode)
            {
                InvalidateGpuOcclusionHistory();
                return RenderLegacyOverlay(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options);
            }

            return RenderUnifiedScene(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options);
        }

        private float ComputeFrameDeltaTime(float time)
        {
            if (!_hasLastFrameTime || !float.IsFinite(time))
            {
                _hasLastFrameTime = float.IsFinite(time);
                _lastFrameTime = float.IsFinite(time) ? time : 0f;
                return 1f / 60f;
            }

            float dt = time - _lastFrameTime;
            _lastFrameTime = time;
            return float.IsFinite(dt) && dt > 0f
                ? Math.Clamp(dt, 1e-4f, 0.25f)
                : 1f / 60f;
        }

        private void PopulateSceneFrameContext(
            SceneFrameContext ctx,
            long frameId,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 renderProjection,
            NumericsVector3 eye,
            int width,
            int height,
            float near,
            float far,
            float time,
            float deltaTime,
            Scene3DEffectiveLighting? sceneLighting,
            Scene3DShaderRenderOptions options,
            bool anyForwardPlusMaterial,
            bool anyHdrpMaterial,
            bool needsProbeAtlas,
            CancellationToken token)
        {
            ctx.FrameId = frameId;
            ctx.Width = width;
            ctx.Height = height;
            ctx.Near = near;
            ctx.Far = far;
            ctx.Time = time;
            ctx.DeltaTime = deltaTime;
            ctx.View = view;
            ctx.RenderProjection = renderProjection;
            ctx.ViewProj = view * renderProjection;
            ctx.InvViewProj = NumericsMatrix4x4.Invert(ctx.ViewProj, out var invVp) ? invVp : NumericsMatrix4x4.Identity;
            ctx.Eye = eye;
            ctx.SceneLighting = sceneLighting;
            ctx.HeightFog = options.EnableFog ? (sceneLighting?.Environment?.HeightFog?.SelectVolume(eye) ?? default) : default;
            ctx.Options = options;
            ctx.ShadowActive = false;
            ctx.ScreenSpaceShadowReady = false;
            ctx.ReflectionAtlas = null;

            // Main directional light resolution (RH -> Unity LH -X)
            var fallbackLightDirLH = NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f));
            if (sceneLighting?.MainLightInfo is { IsEnabled: true } mainInfo)
            {
                var forwardLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(mainInfo.EffectiveDirectionRH, -fallbackLightDirLH);
                ctx.MainLightDirLH = -forwardLH;
                if (mainInfo.IsRealtimeContributor)
                {
                    float intensity = float.IsFinite(mainInfo.Intensity) ? Math.Clamp(mainInfo.Intensity, 0f, 16f) : 1f;
                    var srgbRgb = mainInfo.EffectiveColorRgb;
                    var linRgb = SrgbVectorToLinear(srgbRgb);
                    ctx.MainLightColorLinear = SanitizeColor(linRgb * intensity, maxChannel: 16f);
                    ctx.MainLightColorGamma = SanitizeColor(srgbRgb * intensity, maxChannel: 16f);
                    ctx.MainLightShadowStrength = mainInfo.ShadowType != 0
                        ? Math.Clamp(float.IsFinite(mainInfo.ShadowStrength) ? mainInfo.ShadowStrength : 1f, 0f, 1f)
                        : 0f;
                    ctx.MainLightSoftShadows = mainInfo.ShadowType >= 2;
                    ctx.MainLightShadowBias = float.IsFinite(mainInfo.ShadowBias) ? mainInfo.ShadowBias : 0.05f;
                    ctx.MainLightShadowNormalBias = float.IsFinite(mainInfo.ShadowNormalBias) ? mainInfo.ShadowNormalBias : 0.4f;
                }
                else
                {
                    // Baked-only or zero-intensity main light contributes zero realtime direct illumination and casts no realtime shadow.
                    ctx.MainLightColorLinear = NumericsVector3.Zero;
                    ctx.MainLightColorGamma = NumericsVector3.Zero;
                    ctx.MainLightShadowStrength = 0f;
                    ctx.MainLightSoftShadows = false;
                    ctx.MainLightShadowBias = 0.05f;
                    ctx.MainLightShadowNormalBias = 0.4f;
                }
            }
            else if (sceneLighting != null)
            {
                ctx.MainLightDirLH = NormalizeDirectionOrDefault(
                    new NumericsVector3(-sceneLighting.KeyLightDirection.X, sceneLighting.KeyLightDirection.Y, sceneLighting.KeyLightDirection.Z),
                    fallbackLightDirLH);
                float keyScale = sceneLighting.UsingSceneLights ? 1f : 0.55f;
                ctx.MainLightColorLinear = SanitizeColor(sceneLighting.KeyLightColor * keyScale, maxChannel: 16f);
                ctx.MainLightColorGamma = ToSrgbVector(SanitizeColor(ctx.MainLightColorLinear, maxChannel: 1f));
                ctx.MainLightShadowStrength = ctx.MainLightColorLinear.LengthSquared() > 1e-6f ? 0.85f : 0f;
                ctx.MainLightSoftShadows = true;
                ctx.MainLightShadowBias = 0.05f;
                ctx.MainLightShadowNormalBias = 0.4f;
            }
            else
            {
                ctx.MainLightDirLH = fallbackLightDirLH;
                ctx.MainLightColorLinear = new NumericsVector3(1.1f, 1.06f, 0.98f);
                ctx.MainLightColorGamma = new NumericsVector3(1f, 0.98f, 0.95f);
                ctx.MainLightShadowStrength = 0.85f;
                ctx.MainLightSoftShadows = true;
                ctx.MainLightShadowBias = 0.05f;
                ctx.MainLightShadowNormalBias = 0.4f;
            }

            var urpSettings = sceneLighting?.Environment?.UrpSettings;
            var additionalLights = sceneLighting?.AdditionalLights;
            bool isHdrpEnv = sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
            bool urpForwardPlusActive = !isHdrpEnv
                && (anyForwardPlusMaterial
                    || urpSettings is { IsForwardPlus: true }
                    || (additionalLights?.Count ?? 0) > UrpRenderPipelineProvider.MaxPerObjectAdditionalLights
                    || _reflectionProbes.Count > 2);

            if ((needsProbeAtlas || (urpForwardPlusActive && _reflectionProbes.Count > 0)) && options.UnifiedMode)
            {
                ctx.ReflectionAtlas = GetProbeAtlas(token);
            }

            // Pack additional lights (URP Forward + Forward+ with Z-bin/tile clustering and probe bounds), cached across unchanged frames
            int probeCount = ctx.ReflectionAtlas?.Position.Length ?? 0;
            ForwardPlusClusterCamera? clusterCam = null;
            if (urpForwardPlusActive && ((additionalLights?.Count ?? 0) + probeCount) > UrpRenderPipelineProvider.MaxPerObjectAdditionalLights)
            {
                clusterCam = new ForwardPlusClusterCamera(
                    ViewLH: view,
                    ProjectionLH: renderProjection,
                    NearClip: near,
                    FarClip: far,
                    IsOrthographic: PipelineUniformContext.IsOrthographic(renderProjection),
                    FlipScreenY: true);
            }
            ctx.PackedAdditionalLinear = isHdrpEnv
                ? SceneFrameContext.EmptyUrpLights
                : GetOrPackAdditionalLights(additionalLights, probeCount, clusterCam, ctx.ReflectionAtlas);
            ctx.HasDynamicAdditionalLights = ctx.PackedAdditionalLinear.Count > 0;

            if ((anyForwardPlusMaterial || urpForwardPlusActive) && (options.UnifiedMode || ctx.HasDynamicAdditionalLights))
            {
                UploadForwardPlusStructuredBuffers(ctx.PackedAdditionalLinear);
            }

            bool isHdrp = anyHdrpMaterial || sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
            ctx.IsHdrpScene = isHdrp;
            ctx.HasHdrpLitDraws &= isHdrp;
            ctx.HasHdrpLitLightTiles = false;
            ctx.HdrpLitScreenActive = false;
            ctx.HdrpLitSsr = false;
            ctx.HdrpSubsurfaceActive = false;
            ctx.HdrpSubsurfaceSamples = sceneLighting?.Camera?.Hdrp is { } camera
                ? camera.SubsurfaceSampleBudget
                : sceneLighting?.Environment?.HdrpSettings?.SubsurfaceSampleBudget ?? 0;
            ctx.HdrpLitApv = false;
            ctx.HdrpLitContactShadows = false;
            ctx.HasHdrpMaterials = anyHdrpMaterial;
            ctx.HdrpDirectionalShadowActive = false;
            ctx.HdrpPunctualShadowActive = false;
            ctx.HdrpCascadeShadowCount = 0;
            ctx.HdrpDirectionalShadowIndex = -1;
            ctx.HdrpCascadeShadowAtlasSize = NumericsVector4.One;
            ctx.HdrpShadowAtlasSize = NumericsVector4.One;
            ctx.HdrpDirectionalShadowTintLinear = default;
            ctx.HdrpDirectionalShadowDimmer = 0f;
            ctx.HdrpDirectionalShadowPenumbraTint = 0f;
            ctx.HdrpDecalPrepassActive = false;
            ctx.HdrpSsaoReady = false;
            ctx.HdrpAutoExposureActive = false;
            ctx.HdrpAutoExposureSnapImmediate = false;
            ctx.HdrpAutoExposureDeltaTime = 0f;
            ctx.HdrpAutoExposureStateTex = default;
            ctx.HdrpBloomTexture = default;
            if (isHdrp)
            {
                if (!options.UnifiedMode)
                {
                    PrepareHdrpDirectionalLights(ctx);
                }
            }
            else
            {
                ctx.HdrpDirectionalLightCount = 0;
                ctx.HasHdrpVolumeState = false;
                ctx.HdrpExposureMultiplier = 1f;
                ctx.HdrpInverseExposureMultiplier = 1f;
                ctx.HasHdrpSky = false;
                ctx.HasHdrpLightingIbl = false;
                ctx.HdrpDeferredIblCube = default;
                ctx.HdrpDeferredIblIntensity = 0f;
            }

            // Resolve Fog, L2 SH, Environment Reflection, and bake Skybox Cubemap IBL if needed.
            ResolveFrameEnvironmentAndBakeIbl(ctx, token);

            // Evaluate optional advanced post-processing & rendering overrides (zero cost when none active).
            ctx.PlanarReflectionReady = false;
            ctx.ActivePlanarProbe = null;
            ctx.PlanarReflViewProj = NumericsMatrix4x4.Identity;
            if (_advancedPostFxOverride.HasValue)
            {
                var ov = _advancedPostFxOverride.Value;
                if (!options.EnableFog && ov.HasVolumetricFog)
                {
                    ov = ov with { VolumetricFog = EvaluatedAdvancedVolumetricFog.Default };
                }
                ctx.AdvancedPostFx = ov;
            }
            else if (_advancedPostFxStack != null
                || (ctx.HasHdrpVolumeState && options.EnableFog && ctx.HdrpVolumeState.Fog.Enabled && ctx.HdrpVolumeState.Fog.EnableVolumetricFog))
            {
                var hdrpFog = ctx.HdrpVolumeState.Fog;
                var evaluatedAdv = HdrpVolumeSettings.EvaluateAdvancedPostFx(
                    _advancedPostFxStack,
                    eye,
                    sceneLighting?.Camera,
                    in hdrpFog,
                    ctx.HasHdrpVolumeState && options.EnableFog);
                if (!options.EnableFog && evaluatedAdv.HasVolumetricFog)
                {
                    evaluatedAdv = evaluatedAdv with { VolumetricFog = EvaluatedAdvancedVolumetricFog.Default };
                }
                ctx.AdvancedPostFx = evaluatedAdv;
            }
            else
            {
                ctx.AdvancedPostFx = EvaluatedAdvancedPostFxState.Disabled;
            }
            ctx.HasAdvancedPostFx = ctx.AdvancedPostFx.HasAnyActiveEffect;
        }

        private PackedUrpAdditionalLights GetOrPackAdditionalLights(
            IReadOnlyList<Scene3DLightInfo>? additionalLights,
            int reflectionProbeCount,
            ForwardPlusClusterCamera? clusterCamera = null,
            ProbeAtlas? reflectionAtlas = null)
        {
            int count = additionalLights?.Count ?? 0;
            if (_cachedPackedAdditionalLinear != null
                && _cachedAdditionalLightsProbeCount == reflectionProbeCount
                && Nullable.Equals(_cachedAdditionalLightsClusterCamera, clusterCamera)
                && ReferenceEquals(_cachedAdditionalLightsClusterAtlas, clusterCamera.HasValue ? reflectionAtlas : null)
                && AdditionalLightsEqual(_cachedAdditionalLightsSource, additionalLights, count))
            {
                return _cachedPackedAdditionalLinear;
            }

            ReadOnlySpan<ForwardPlusProbeBounds> probeBounds = reflectionAtlas != null
                ? reflectionAtlas.ClusterBounds
                : default;
            var packed = UrpRenderPipelineProvider.PackAdditionalLights(
                additionalLights,
                linearColorSpace: true,
                reflectionProbeCount: reflectionProbeCount,
                additionalLightStride: UrpRenderPipelineProvider.AdditionalLightBufferStride,
                clusterCamera: clusterCamera,
                probeBounds: probeBounds);

            if (count == 0)
            {
                _cachedAdditionalLightsSource = Array.Empty<Scene3DLightInfo>();
            }
            else
            {
                var snapshot = new Scene3DLightInfo[count];
                for (int i = 0; i < count; i++)
                {
                    snapshot[i] = additionalLights![i];
                }
                _cachedAdditionalLightsSource = snapshot;
            }
            _cachedAdditionalLightsProbeCount = reflectionProbeCount;
            _cachedAdditionalLightsClusterCamera = clusterCamera;
            _cachedAdditionalLightsClusterAtlas = clusterCamera.HasValue ? reflectionAtlas : null;
            _cachedPackedAdditionalLinear = packed;
            _packedAdditionalGeneration++;
            _perObjectLightIndicesCache.Clear();
            return packed;
        }

        private static bool AdditionalLightsEqual(Scene3DLightInfo[]? cached, IReadOnlyList<Scene3DLightInfo>? current, int currentCount)
        {
            if (cached?.Length != currentCount) return false;
            for (int i = 0; i < currentCount; i++)
            {
                if (!Equals(cached[i], current![i])) return false;
            }
            return true;
        }

        private void UploadForwardPlusStructuredBuffers(PackedUrpAdditionalLights packed)
        {
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicForwardPlusZBinSb,
                ref _dynamicForwardPlusZBinSbByteLen,
                packed.ZBinBufferBytes,
                stride: 16);
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicForwardPlusTileSb,
                ref _dynamicForwardPlusTileSbByteLen,
                packed.TileBufferBytes,
                stride: 16);
        }

        private GpuBufferHandle GetOrUpdateDynamicAdditionalLightsBuffer(SceneFrameContext frameCtx, int declaredStride)
        {
            int stride = declaredStride >= UrpRenderPipelineProvider.AdditionalLightBufferStride
                ? declaredStride
                : UrpRenderPipelineProvider.AdditionalLightBufferStride;
            if (!_dynamicAdditionalLightsByStride.TryGetValue(stride, out var entry))
            {
                entry = new DynamicAdditionalLightsBufferEntry();
                _dynamicAdditionalLightsByStride.Add(stride, entry);
            }

            if (entry.LastUpdatedFrameId != frameCtx.FrameId || !entry.Handle.IsValid)
            {
                byte[] data = frameCtx.PackedAdditionalLinear.GetStructuredBufferBytesForStride(stride);
                UploadOrResizeMutableStructuredBuffer(ref entry.Handle, ref entry.ByteLen, data, stride);
                entry.LastUpdatedFrameId = frameCtx.FrameId;
            }

            return entry.Handle;
        }

        private void UploadOrResizeMutableStructuredBuffer(ref GpuBufferHandle handle, ref int currentByteLen, ReadOnlySpan<byte> data, int stride)
        {
            int safeStride = Math.Max(4, stride);
            int targetLen = Math.Max(safeStride, ((data.Length + safeStride - 1) / safeStride) * safeStride);
            if (!handle.IsValid || currentByteLen < targetLen)
            {
                long grown = currentByteLen > 0 ? Math.Max((long)targetLen, (long)currentByteLen * 2L) : targetLen;
                int capacityLen = checked((int)(((grown + safeStride - 1) / safeStride) * safeStride));
                byte[]? rented = null;
                try
                {
                    ReadOnlySpan<byte> initial = data;
                    if (capacityLen != data.Length)
                    {
                        rented = ArrayPool<byte>.Shared.Rent(capacityLen);
                        data.CopyTo(rented);
                        rented.AsSpan(data.Length, capacityLen - data.Length).Clear();
                        initial = rented.AsSpan(0, capacityLen);
                    }
                    var replacement = _device.CreateBuffer(initial, PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: safeStride);
                    ReleaseBuffer(handle);
                    handle = replacement;
                    currentByteLen = capacityLen;
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
                return;
            }
            if (targetLen != data.Length)
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(targetLen);
                try
                {
                    data.CopyTo(rented);
                    rented.AsSpan(data.Length, targetLen - data.Length).Clear();
                    _device.UpdateBuffer(handle, rented.AsSpan(0, targetLen));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
                return;
            }
            _device.UpdateBuffer(handle, data);
        }

        private Scene3DShaderFrame RenderUnifiedScene(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options)
        {
            using (_device.EnterContextScope())
            {
                long preparationStart = Stopwatch.GetTimestamp();
                GpuFrameProfiler? profiler = options.MeasureGpuTime
                    ? (_gpuProfiler ??= GpuFrameProfiler.Create(_device)).Begin()
                    : null;
                using var measurement = new FrameMeasurement(profiler);
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                UpdateReadbackStorage(width, height, options);
                EnsureTargets(width, height, unifiedMode: true);
                long frameId = ++_frameId;

                var (near, far) = ResolveProjectionNearFar(in projection, cameraNear, cameraFar);
                var renderProjection = ConvertProjectionToReversedZ(projection, near, far);

                _visibleScratch.Clear();
                _shadowCastersScratch.Clear();
                _hdrpShadowCastersScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _builtinDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _hdrpDecals.Clear();
                _hdrpDistortionScratch.Clear();
                _hdrpDecalSettings = null;
                _hasHdrpForwardDepthEqual = false;
                _hasHdrpDeferredDepthEqual = false;
                _hasHdrpDeferredRequiresPrepass = false;
                _hdrpSinglePassGBufferActive = false;
                LastFrameSkippedHdrpDepthPrepass = false;
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();

                bool anyOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyBuiltInScreenSpaceShadow = false;
                bool anyHdrpForwardAo = false;
                bool anyUrpDepthNormalsMaterial = false;
                bool anyUrpSamplesCameraNormals = false;
                var depthViews = CameraDepthViews.None;
                bool anyForwardPlusMaterial = false;
                bool anyHdrpMaterial = false;
                bool anySrpMaterial = false;
                bool needsProbeAtlas = false;
                bool anyFallbackDraw = false;
                bool anyLitDraw = false;
                bool anyOpaqueLit = false;
                int nativeLinearCount = 0;
                bool canInstanceByMaterial = UsesVulkanMdi && UsesInstancedDrawing && !options.EnableGpuOcclusionCulling;
                int firstPbrMeshSlot = -1;
                int visiblePbrMaterials = 0;
                bool hasSharedGeometry = false;
                bool multiplePbrMeshes = false;

                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    if (!TryGetMeshSlot(d.MeshKey, out int meshSlot))
                    {
                        continue;
                    }

                    if (d.IsFallbackPbr)
                    {
                        if (!TryGetFallbackMaterial(d.MaterialKey, out var fbMat))
                        {
                            continue;
                        }

                        if (options.EnableShadows && d.CastShadows != 0 && (!fbMat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                        {
                            _shadowCastersScratch.Add(d);
                        }

                        if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                        {
                            continue;
                        }

                        anyFallbackDraw = true;
                        anyLitDraw |= fbMat.IsLit;
                        if (options.EnableShadows && d.ReceiveShadows != 0)
                            _visibleScratch.Add(d);
                        if (fbMat.Transparent)
                        {
                            _transparentScratch.Add(d);
                        }
                        else
                        {
                            if (canInstanceByMaterial)
                            {
                                if (fbMat.LastOpaqueFrame != frameId)
                                {
                                    fbMat.LastOpaqueFrame = frameId;
                                    visiblePbrMaterials++;
                                }
                                if (firstPbrMeshSlot < 0)
                                    firstPbrMeshSlot = meshSlot;
                                multiplePbrMeshes |= firstPbrMeshSlot != meshSlot;
                                hasSharedGeometry |= _denseMeshes[meshSlot].SharedBuffers != null;
                                canInstanceByMaterial = !multiplePbrMeshes || !hasSharedGeometry;
                            }
                            anyOpaqueLit |= fbMat.IsLit;
                            _opaqueLinearScratch.Add(d);
                        }
                    }
                    else
                    {
                        if (!TryGetMaterial(d.MaterialKey, out var mat))
                        {
                            continue;
                        }

                        if (mat.Scene.PipelineKind == RenderPipelineKind.Hdrp)
                        {
                            if (options.EnableShadows
                                && mat.ShadowCasterPass != null
                                && d.CastShadows != 0
                                && (!mat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                            {
                                _hdrpShadowCastersScratch.Add(d);
                            }
                        }
                        else if (options.EnableShadows && d.CastShadows != 0 && (!mat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                        {
                            _shadowCastersScratch.Add(d);
                        }

                        if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                        {
                            continue;
                        }

                        if (mat.IsUnconfiguredVolumetricFogProxy)
                        {
                            continue;
                        }

                        if (d.HeightFog != null)
                        {
                            if (!options.EnableFog)
                            {
                                continue;
                            }
                            if (d.HeightFog.CameraRelativeBasis is { } fogBasis)
                            {
                                d = PlaceHeightFog(in d, fogBasis, eye, far);
                            }
                        }
                        else if (mat.RequiresHeightFogController)
                        {
                            continue;
                        }

                        if (options.EnableShadows && d.ReceiveShadows != 0)
                            _visibleScratch.Add(d);
                        anyForwardPlusMaterial |= mat.UsesForwardPlusBuffers;
                        anyHdrpMaterial |= mat.Scene.PipelineKind == RenderPipelineKind.Hdrp;
                        anySrpMaterial |= mat.Scene.UniversalPipeline || mat.Scene.PipelineKind != RenderPipelineKind.BuiltIn;
                        anyUrpDepthNormalsMaterial |= !mat.Transparent && mat.UrpDepthNormalsPass != null;
                        anyUrpSamplesCameraNormals |= mat.UsesUrpCameraNormals;
                        depthViews |= mat.DepthViews;
                        needsProbeAtlas |= mat.UsesProbeAtlas;
                        if (!mat.IsHdrpDistortionOnly && !mat.Transparent && mat.RequiresHdrpDepthPrepass)
                        {
                            if (mat.CanUseSinglePassHdrpGBuffer)
                                _hasHdrpDeferredDepthEqual = true;
                            else if (mat.IsDeferredGBuffer)
                                _hasHdrpDeferredRequiresPrepass = true;
                            else
                                _hasHdrpForwardDepthEqual = true;
                        }
                        _hdrpDecalSettings ??= mat.HdrpDBufferSettings;
                        if (mat.IsHdrpDistortionOnly)
                        {
                            _hdrpDistortionScratch.Add(d);
                        }
                        else
                        {
                            if (mat.HdrpDistortionPass != null)
                            {
                                _hdrpDistortionScratch.Add(d);
                            }
                            if (mat.IsHdrpMeshDecal)
                                _hdrpDecals.Add(d);
                            else if (mat.Transparent)
                            {
                                _transparentScratch.Add(d);
                                if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                            }
                            else if (mat.IsDeferredGBuffer)
                            {
                                var deferredTargetList = mat.Scene.PipelineKind == RenderPipelineKind.Hdrp
                                    ? _hdrpDeferredScratch
                                    : mat.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                                        ? _builtinDeferredScratch
                                        : _opaqueDeferredScratch;
                                deferredTargetList.Add(d);
                                if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                            }
                            else if (mat.IsLinear)
                            {
                                _opaqueLinearScratch.Add(d);
                                nativeLinearCount++;
                                anyHdrpForwardAo |= mat.UsesHdrpAmbientOcclusion;
                                if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                            }
                            else
                            {
                                _opaqueGammaScratch.Add(d);
                                if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                                if (mat.UsesScreenSpaceShadow) anyBuiltInScreenSpaceShadow = true;
                            }
                        }
                    }
                }

                SortOpaqueDrawsRadix(_shadowCastersScratch, isShadowPass: true);
                SortOpaqueDrawsRadix(_hdrpShadowCastersScratch, isShadowPass: true);
                // Compare per-object data with the transform table and one constant buffer per material.
                long opaqueCount = _opaqueLinearScratch.Count - nativeLinearCount;
                bool instanceByMaterial = canInstanceByMaterial &&
                    opaqueCount * (FallbackMdiDrawData.SizeInBytes - FallbackInstanceData.SizeInBytes) >
                    (long)visiblePbrMaterials * AlignCbRingSize(FallbackObjectCb.SizeInBytes);
                SortOpaqueDrawsRadix(_opaqueLinearScratch, instanceByMaterial: instanceByMaterial && !multiplePbrMeshes);
                SortOpaqueDrawsRadix(_opaqueDeferredScratch);
                SortOpaqueDrawsRadix(_builtinDeferredScratch);
                SortOpaqueDrawsRadix(_hdrpDeferredScratch);
                SortOpaqueDrawsRadix(_opaqueGammaScratch);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                float deltaTime = ComputeFrameDeltaTime(time);
                var frameCtx = _frameContext;
                frameCtx.HasHdrpLitDraws = anyLitDraw && sceneLighting is { UseSceneLights: true };
                frameCtx.InstanceByMaterial = instanceByMaterial;
                PopulateSceneFrameContext(frameCtx, frameId, view, renderProjection, eye, width, height, near, far, time, deltaTime,
                    sceneLighting, options, anyForwardPlusMaterial, anyHdrpMaterial, needsProbeAtlas, token);
                var environment = sceneLighting?.Environment;
                frameCtx.UseBuiltInStandard = !anySrpMaterial && environment?.UsesUniversalPipeline != true
                    && environment?.HdrpSettings == null
                    && (string.IsNullOrWhiteSpace(environment?.ActiveRenderPipeline)
                        || (RenderPipelineDetector.TryParseProjectPipelineHint(environment.ActiveRenderPipeline, out var kind)
                            && kind == RenderPipelineKind.BuiltIn));
                LastFramePreparationMilliseconds = Stopwatch.GetElapsedTime(preparationStart).TotalMilliseconds;

                var rendered = AcquireRenderedSet();
                long drawStart = Stopwatch.GetTimestamp();
                profiler?.BeginDraw();

                // 1. Real-Time Shadow Pass (HDRP CSM + Punctual Atlases vs URP/Built-in 2048x2048 D32F)
                if (frameCtx.IsHdrpScene)
                {
                    ExecuteHdrpShadowPass(frameCtx, rendered, token);
                }
                else
                {
                    ExecuteDirectionalShadowPass(frameCtx, rendered, token);
                }

                // 1.5 Optional Planar Reflection Probe Mirrored Camera Pass (0 cost when no planar probes exist)
                if (HasAnyPlanarReflectionProbe())
                {
                    RenderPlanarReflectionPass(frameCtx, token);
                }

                // 2. Clear Depth (& Color, or draw skybox early only if an opaque material samples _CameraOpaqueTexture)
                _device.ClearDepth(_depthTexture, 0f, clearStencil: _depthTargetHasStencil);

                bool drawSkyboxEarly = anyOpaqueSamplesCamera;
                if (drawSkyboxEarly)
                {
                    bool skyRendered = false;
                    if (frameCtx.IsHdrpScene)
                    {
                        skyRendered = DrawHdrpSkyBackdrop(_target, default, frameCtx);
                    }
                    else
                    {
                        if (options.EnableSkybox && _skyboxMaterial != null)
                        {
                            skyRendered = DrawRealSkybox(_target, default, frameCtx, token);
                        }
                        if (!skyRendered)
                        {
                            DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, linearOutput: true, depthTarget: default);
                            skyRendered = true;
                        }
                    }
                    if (!skyRendered)
                    {
                        _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                    }

                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    CopyCameraDepth(depthViews);
                }
                else
                {
                    _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                }

                // 3. Prepare Fallback PBR Frame CB once if any fallback draw exists
                if (anyFallbackDraw)
                {
                    PrepareFallbackSceneFrameCb(frameCtx);
                }

                bool gpuCullActive = IsGpuOcclusionCullingActive(options);
                if (gpuCullActive)
                {
                    BeginGpuOcclusionFrame(frameCtx);
                }
                else
                {
                    InvalidateGpuOcclusionHistory();
                }

                if (frameCtx.IsHdrpScene)
                {
                    RenderHdrpPrepass(_opaqueLinearScratch, frameCtx, rendered, token);
                }
                else
                {
                    RenderUrpPrepass(_opaqueLinearScratch, _opaqueDeferredScratch, frameCtx,
                        anyUrpDepthNormalsMaterial, anyUrpSamplesCameraNormals, token);
                }

                bool litAo = frameCtx.HasHdrpLitDraws && IsHdrpSsaoActive(frameCtx);
                frameCtx.HdrpLitContactShadows = frameCtx.HasHdrpLitDraws && options.EnableShadows
                    && frameCtx.HasHdrpVolumeState
                    && frameCtx.HdrpVolumeState.ContactShadows is { Enable: true, Opacity: > 1e-4f, Length: > 1e-4f };
                bool forwardAo = litAo || (anyHdrpForwardAo && IsHdrpSsaoActive(frameCtx));
                if (forwardAo || frameCtx.HdrpLitContactShadows)
                {
                    bool prevFullPrepass = _hdrpDecalFullPrepass;
                    _hdrpDecalFullPrepass = true;
                    if (gpuCullActive)
                    {
                        DrawOpaqueListGpuCulled(default, _opaqueLinearScratch, frameCtx, rendered, token, depthOnly: true);
                        DrawOpaqueListGpuCulled(default, _hdrpDeferredScratch, frameCtx, rendered, token, depthOnly: true);
                    }
                    else
                    {
                        DrawGeometryList(_opaqueLinearScratch, frameCtx, rendered, token, default, depthOnly: true);
                        DrawGeometryList(_hdrpDeferredScratch, frameCtx, rendered, token, default, depthOnly: true);
                    }
                    _hdrpDecalFullPrepass = prevFullPrepass;
                    if (frameCtx.HasHdrpLitDraws)
                        DrawHdrpLitDepth(frameCtx, token);
                    if (forwardAo)
                        RenderHdrpSsao(frameCtx);
                    if (frameCtx.HdrpLitContactShadows)
                    {
                        _device.ClearBindings();
                        CopyCameraDepth(CameraDepthViews.Texture2D);
                    }
                }
                frameCtx.HdrpLitSsr = anyOpaqueLit && frameCtx.HasHdrpLitDraws && frameCtx.AdvancedPostFx.HasSsr;
                if (frameCtx.HdrpLitSsr)
                    PrepareLitSsr(frameCtx);
                else if (_litSsrTargets != null)
                    ReleaseLitSsrTargets();
                if (litAo || frameCtx.HdrpLitContactShadows || (frameCtx.HasHdrpLitDraws &&
                    (frameCtx.HdrpFog.Enabled || frameCtx.HdrpAutoExposureActive || frameCtx.PlanarReflectionReady || frameCtx.HdrpLitSsr)))
                    PrepareHdrpLitScreen(frameCtx);

                // Finish native opaque shading before Lit so that a surface receives each effect once.
                bool hasNativeOpaque = nativeLinearCount != 0 || _hdrpDeferredScratch.Count != 0
                    || _opaqueDeferredScratch.Count != 0 || _builtinDeferredScratch.Count != 0 || _opaqueGammaScratch.Count != 0;
                bool separateLit = hasNativeOpaque && (frameCtx.HdrpLitApv || frameCtx.HdrpLitSsr ||
                    (frameCtx.HasHdrpLitDraws && frameCtx.PlanarReflectionReady));
                int linearCount = separateLit ? nativeLinearCount : _opaqueLinearScratch.Count;
                if (linearCount > 0)
                {
                    if (gpuCullActive)
                        DrawOpaqueListGpuCulled(_target, _opaqueLinearScratch, frameCtx, rendered, token, range: ..linearCount);
                    else
                        DrawUnifiedList(_target, _opaqueLinearScratch, frameCtx, rendered, unifiedTransparentPass: false, token, ..linearCount);
                }

                // Deferred opaque materials share scene depth with forward opaque materials.
                DrawDeferredOpaques(frameCtx, rendered, token);

                if (IsHdrpSsaoActive(frameCtx) && !frameCtx.HdrpSsaoReady)
                {
                    RenderHdrpSsao(frameCtx);
                }

                // 5. Built-in Gamma Opaque Pass (+ optional Screen-Space Shadow Collector + ForwardAdd + GPU Merge into _hdrTarget)
                if (_opaqueGammaScratch.Count > 0)
                {
                    if (gpuCullActive)
                    {
                        bool ranBuiltInDepthPrePass = false;
                        if (frameCtx.ShadowActive && anyBuiltInScreenSpaceShadow)
                        {
                            DrawOpaqueListGpuCulled(default, _opaqueGammaScratch, frameCtx, rendered, token, isBuiltInDepthPrePass: true);
                            BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height,
                                IsReversedZProjection(in frameCtx.RenderProjection));
                            ExecuteScreenSpaceShadowCollector(frameCtx);
                            ranBuiltInDepthPrePass = true;
                        }

                        EnsureBuiltinGammaTarget(width, height);
                        _device.ClearBindings();
                        _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                        DrawOpaqueListGpuCulled(_builtinGammaTarget, _opaqueGammaScratch, frameCtx, rendered, token,
                            useCurrentDepthHiZSinglePass: ranBuiltInDepthPrePass);
                        ExecuteBuiltinGammaMergePass(_target, width, height);
                    }
                    else
                    {
                        if (frameCtx.ShadowActive && anyBuiltInScreenSpaceShadow)
                        {
                            DrawDepthPrePassForBuiltIn(_opaqueGammaScratch, frameCtx, token);
                            ExecuteScreenSpaceShadowCollector(frameCtx);
                        }

                        EnsureBuiltinGammaTarget(width, height);
                        _device.ClearBindings();
                        _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                        DrawUnifiedList(_builtinGammaTarget, _opaqueGammaScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                        ExecuteBuiltinGammaMergePass(_target, width, height);
                    }
                }

                if (separateLit)
                {
                    _device.ClearBindings();
                    CopyCameraDepth(CameraDepthViews.Texture2D);
                    if (frameCtx.HdrpLitApv)
                        RenderAdaptiveProbeVolumePass(frameCtx);
                    if (frameCtx.PlanarReflectionReady)
                        RenderPlanarReflectionCompositePass(frameCtx);
                    if (frameCtx.HdrpLitSsr)
                        RenderAdvancedSsrPass(frameCtx);
                    if (gpuCullActive)
                        DrawOpaqueListGpuCulled(_target, _opaqueLinearScratch, frameCtx, rendered, token, range: nativeLinearCount..);
                    else
                        DrawUnifiedList(_target, _opaqueLinearScratch, frameCtx, rendered, unifiedTransparentPass: false, token, nativeLinearCount..);
                }

                if (gpuCullActive)
                {
                    EndGpuOcclusionOpaquePasses(frameCtx);
                }

                // 5.5 Render Real Scene Skybox (or gradient backdrop) AFTER opaques with Reversed-Z GEqual + ZWrite=false
                // so hardware early-Z rejects every pixel covered by opaque geometry.
                if (!drawSkyboxEarly)
                {
                    if (frameCtx.IsHdrpScene)
                    {
                        DrawHdrpSkyBackdrop(_target, _depthTexture, frameCtx);
                    }
                    else
                    {
                        bool skyRendered = false;
                        if (options.EnableSkybox && _skyboxMaterial != null)
                        {
                            skyRendered = DrawRealSkybox(_target, _depthTexture, frameCtx, token);
                        }
                        if (!skyRendered)
                        {
                            DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, linearOutput: true, depthTarget: _depthTexture);
                        }
                    }
                }

                // 5.6 HDRP / URP Post-Opaque Decal passes (HDRP ForwardEmissive; URP Screen-Space + ForwardEmissive)
                if (frameCtx.IsHdrpScene)
                {
                    DrawHdrpDecalProjectorEmissive(frameCtx, token);
                }
                else
                {
                    RenderUrpPostOpaqueDecals(frameCtx, token);
                }

                if (frameCtx.HdrpSubsurfaceActive)
                    RenderHdrpSubsurface(frameCtx);
                else if (_subsurfaceTargets != null)
                    ReleaseSubsurfaceTargets();

                // 5.7 Optional Post-Opaque Advanced Effects: APV Spatial SH, Planar Reflection Composite, SSR, Volumetric Fog
                bool needPostOpaqueApv = frameCtx.ApvActive && !frameCtx.HdrpLitApv && _adaptiveProbeVolume is { IsValid: true, HasSpatialVariation: true };
                bool needPostOpaquePlanar = frameCtx.PlanarReflectionReady && !frameCtx.HasHdrpLitDraws;
                bool needPostOpaqueSsr = frameCtx.AdvancedPostFx.HasSsr;
                bool needPostOpaqueVolumetricFog = frameCtx.AdvancedPostFx.HasVolumetricFog && options.EnableFog;
                bool copiedDepthForAdvanced = false;
                if (needPostOpaqueApv || needPostOpaquePlanar || needPostOpaqueSsr || needPostOpaqueVolumetricFog)
                {
                    _device.ClearBindings();
                    if (needPostOpaqueApv || needPostOpaquePlanar || (needPostOpaqueSsr && !frameCtx.HdrpLitSsr) || needPostOpaqueVolumetricFog)
                    {
                        CopyCameraDepth(CameraDepthViews.Texture2D);
                        copiedDepthForAdvanced = true;
                    }
                    if (needPostOpaqueApv)
                    {
                        RenderAdaptiveProbeVolumePass(frameCtx);
                    }
                    if (needPostOpaquePlanar)
                    {
                        RenderPlanarReflectionCompositePass(frameCtx);
                    }
                    if (needPostOpaqueSsr)
                    {
                        if (frameCtx.HdrpLitSsr)
                            RenderLitSsr(frameCtx);
                        else
                            RenderAdvancedSsrPass(frameCtx);
                    }
                    if (needPostOpaqueVolumetricFog)
                    {
                        RenderVolumetricFogPass(frameCtx);
                    }
                }

                // 6. Optional single GPU-to-GPU copy for refractive transparents/water (now contains Real Shaders + Fallback PBR + Skybox!)
                if (anyTransparentSamplesCamera)
                {
                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    CopyCameraDepth(depthViews);
                }

                // 7. Unified Transparent Pass (ALL real transparents + Fallback PBR transparents sorted back-to-front directly into _hdrTarget)
                if (_transparentScratch.Count > 0)
                {
                    DrawUnifiedList(_target, _transparentScratch, frameCtx, rendered, unifiedTransparentPass: true, token);
                }

                // 7.5 HDRP DistortionVectors (AccumulateDistortion + ApplyDistortion)
                if (frameCtx.IsHdrpScene)
                {
                    RenderHdrpDistortion(frameCtx, rendered, token);
                }

                LastFrameDrawMilliseconds = Stopwatch.GetElapsedTime(drawStart).TotalMilliseconds;
                long postProcessingStart = Stopwatch.GetTimestamp();
                profiler?.BeginPostProcessing();

                // 7.55 Optional Post-Transparent Advanced HDR PostFX: Depth of Field & Camera Motion Blur
                if (frameCtx.AdvancedPostFx.HasDof || frameCtx.AdvancedPostFx.HasMotionBlur)
                {
                    if (!copiedDepthForAdvanced || _transparentScratch.Count > 0)
                    {
                        _device.ClearBindings();
                        CopyCameraDepth(CameraDepthViews.Texture2D);
                    }
                    if (frameCtx.AdvancedPostFx.HasDof)
                    {
                        RenderAdvancedDofPass(frameCtx);
                    }
                    if (frameCtx.AdvancedPostFx.HasMotionBlur)
                    {
                        RenderAdvancedMotionBlurPass(frameCtx);
                    }
                }

                // 7.6 HDRP / URP Bloom Pyramid & GPU Auto-Exposure (HDRP)
                Scene3DCameraColor? urpEvaluatedColor = null;
                bool useUrpExtendedPostFx = false;
                if (frameCtx.HasHdrpVolumeState)
                {
                    RenderHdrpAutoExposure(frameCtx);
                    RenderHdrpBloom(frameCtx);
                }
                else
                {
                    urpEvaluatedColor = sceneLighting?.Environment?.EvaluateCameraColor(eye, sceneLighting.Camera);
                    if (frameCtx.AdvancedPostFx.HasHdrpExtendedColorGrading)
                    {
                        var baseColor = urpEvaluatedColor ?? new Scene3DCameraColor(0f, 0f, 0f, Scene3DTonemapping.Aces, HdrGrading: true);
                        urpEvaluatedColor = baseColor with
                        {
                            WhiteBalanceState = frameCtx.AdvancedPostFx.WhiteBalance ?? baseColor.WhiteBalanceState,
                            LiftGammaGainState = frameCtx.AdvancedPostFx.LiftGammaGain ?? baseColor.LiftGammaGainState,
                            ShadowsMidtonesHighlightsState = frameCtx.AdvancedPostFx.ShadowsMidtonesHighlights ?? baseColor.ShadowsMidtonesHighlightsState
                        };
                    }
                    if (urpEvaluatedColor is { HasExtendedPostFx: true } urpExt)
                    {
                        useUrpExtendedPostFx = true;
                        RenderUrpBloom(frameCtx, urpExt.Bloom, urpExt.HdrGrading);
                    }
                }

                // 7.65 Optional Split Toning (URP + HDRP parity, HDR space prior to tonemap)
                if (frameCtx.AdvancedPostFx.HasSplitToning)
                {
                    RenderAdvancedSplitToningPass(frameCtx);
                }

                LastFramePostProcessingMilliseconds = Stopwatch.GetElapsedTime(postProcessingStart).TotalMilliseconds;
                long finalCopyStart = Stopwatch.GetTimestamp();
                profiler?.BeginOutput();

                OpenGlPreviewDevice.PresentSlot? openGlSlot = null;
                if (options.UseSharedPresent && _device is OpenGlPreviewDevice gl)
                {
                    if (options.RequireCpuReadback)
                        throw new InvalidOperationException("Shared OpenGL presentation cannot request a CPU copy.");
                    openGlSlot = gl.AcquirePresentation(width, height);
                    SetExternalPresentTarget(openGlSlot.Target);
                }

                // Resolve the camera color after transparents into the shared or readback present target.
                nint sharedHandle;
                int presentSlotIndex;
                byte[] presentPixels;
                if (frameCtx.AdvancedPostFx.HasFinalUberPostFx)
                {
                    presentPixels = ExecuteGpuTonemapWithFinalPostFxAndPresent(
                        _target,
                        width,
                        height,
                        frameId,
                        options,
                        frameCtx,
                        useUrpExtendedPostFx,
                        urpEvaluatedColor,
                        out sharedHandle,
                        out presentSlotIndex);
                }
                else
                {
                    presentPixels = frameCtx.HasHdrpVolumeState
                        ? ExecuteGpuHdrpTonemapAndPresent(
                            _target,
                            width,
                            height,
                            frameId,
                            options,
                            frameCtx,
                            out sharedHandle,
                            out presentSlotIndex)
                        : useUrpExtendedPostFx
                            ? ExecuteGpuUrpPostFxTonemapAndPresent(
                                _target,
                                width,
                                height,
                                frameId,
                                options,
                                frameCtx,
                                urpEvaluatedColor!.Value,
                                out sharedHandle,
                                out presentSlotIndex)
                            : ExecuteGpuAcesTonemapAndPresent(
                                _target,
                                width,
                                height,
                                frameId,
                                options,
                                frameCtx,
                                urpEvaluatedColor,
                                out sharedHandle,
                                out presentSlotIndex);
                }
                var openGlPacket = openGlSlot?.Publish();
                // Readback and shared presentation already submit the frame to the driver.
                if (!options.RequireCpuReadback && !options.UseSharedPresent && !HasExternalPresentTarget)
                {
                    if (_device is D3D11PreviewDevice d3d11 && LastFrameInstancedInstanceCount > FallbackInstanceData.MaxInstances)
                        d3d11.Flush();
                    else if (_device is VulkanPreviewDevice vulkan)
                        vulkan.SubmitOffscreenFrame();
                }
                LastFrameFinalCopyMilliseconds = Stopwatch.GetElapsedTime(finalCopyStart).TotalMilliseconds;
                LastFrameGpuMetrics = profiler?.Complete();

                _prevFrameViewProj = frameCtx.ViewProj;
                _prevFrameEye = frameCtx.Eye;
                _hasPrevFrameViewProj = true;

                return new Scene3DShaderFrame(
                    Width: width,
                    Height: height,
                    RgbaPixels: presentPixels,
                    Depth: Array.Empty<float>(),
                    RenderedItemIndices: rendered,
                    TransparentRgbaPixels: null,
                    TransparentDepth: null,
                    SharedPresentHandle: sharedHandle,
                    PresentSlotIndex: presentSlotIndex,
                    IsUnifiedSceneFrame: true)
                {
                    OpenGlPresentPacket = openGlPacket
                };
            }
        }

        private readonly struct FrameMeasurement(GpuFrameProfiler? profiler) : IDisposable
        {
            public void Dispose() => profiler?.Abort();
        }

        private ReadOnlySpan<Half> ReadRawHdrPixelsView(GpuTextureHandle colorTarget, int width, int height)
        {
            int halfCount = checked(width * height * 4);
            if (_hdrReadbackScratch == null || _hdrReadbackScratch.Length < halfCount)
                _hdrReadbackScratch = GC.AllocateUninitializedArray<Half>(halfCount);
            var span = _hdrReadbackScratch.AsSpan(0, halfCount);
            _device.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(span));
            return span;
        }

        private Half[] ReadRawHdrPixelsCopy(GpuTextureHandle colorTarget, int width, int height)
        {
            int halfCount = checked(width * height * 4);
            var copy = GC.AllocateUninitializedArray<Half>(halfCount);
            _device.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(copy.AsSpan()));
            return copy;
        }

        private byte[] ReadHdrColorPixels(
            GpuTextureHandle colorTarget,
            int width,
            int height,
            bool transparent,
            float[]? unblendedDepth = null)
        {
            var hdr = ReadRawHdrPixelsView(colorTarget, width, height);
            return ResolveHdrToRgba8(hdr, checked(width * height), transparent, unblendedDepth);
        }

        private float[] ReadDepthPixels(GpuTextureHandle depthTarget, int width, int height)
        {
            var depth = GC.AllocateUninitializedArray<float>(checked(width * height));
            _device.ReadPixelsInto(depthTarget, width, height, PreviewTextureFormat.Depth32Float, MemoryMarshal.AsBytes(depth.AsSpan()));

            for (int i = 0; i < depth.Length; i++)
            {
                float rev = depth[i];
                depth[i] = float.IsFinite(rev) ? Math.Clamp(1f - rev, 0f, 1f) : 1f;
            }

            return depth;
        }
    }
}
