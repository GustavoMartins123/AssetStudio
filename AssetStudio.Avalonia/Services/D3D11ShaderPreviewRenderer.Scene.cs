#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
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
    bool IsUnifiedSceneFrame = false);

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
    float ReflectionProbeBlendWeight = 1f);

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
    bool EnableGpuOcclusionCulling = false)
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
    int EmissionMapTextureIndex = -1);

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
        draws = new List<ShaderPreviewDraw>(scene.Operations.Count);
        grabTextures = new HashSet<string>(StringComparer.Ordinal);
        isDeferredGBuffer = false;
        errorReason = string.Empty;

        // Material previews resolve each GBuffer separately. A scene resolves all its opaque materials together.
        bool hdrp = scene.PipelineKind == RenderPipelineKind.Hdrp;
        string resolveName = hdrp ? HdrpDeferredLighting.PassName : "URP Deferred Resolve";
        string gbufferMode = hdrp ? "GBuffer" : "UniversalGBuffer";
        var allDraws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
        bool hasOnlyDrawsAndGrabs = scene.Operations.All(static op => op is ShaderPreviewDraw or ShaderPreviewGrab);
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
                if (op is ShaderPreviewGrab grab)
                {
                    grabTextures.Add(grab.TextureName);
                }
            }
            for (int i = 0; i < drawLimit; i++)
            {
                draws.Add(allDraws[i]);
            }
            return true;
        }

        foreach (var operation in scene.Operations)
        {
            if (operation is ShaderPreviewGrab grab)
            {
                grabTextures.Add(grab.TextureName);
                continue;
            }
            if (operation is ShaderPreviewDraw draw)
            {
                draws.Add(draw);
            }
        }

        if (draws.Count == 0)
        {
            errorReason = "the shader has no forward pass";
            return false;
        }

        return true;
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
        private DrawSortEntry[] _sortEntriesA = Array.Empty<DrawSortEntry>();
        private DrawSortEntry[] _sortEntriesB = Array.Empty<DrawSortEntry>();
        private Scene3DShaderDraw[] _sortDrawScratch = Array.Empty<Scene3DShaderDraw>();

        // D3D11.1 / GL / Vulkan dynamic 4 MB per-draw CB ring buffer + reusable chunk scratch arrays.
        private const int CbRingCapacityBytes = 4 * 1024 * 1024;
        private const int CbRingMaxSliceBytes = 65536;
        private const int CbRingChunkMaxDraws = 512;

        private readonly record struct CbRingSlice(int ByteOffset, int ByteSize);

        private GpuBufferHandle _cbRingBuffer;
        private int _cbRingCapacity;
        private int _cbRingAlignment = 256;
        private int _cbRingOffset;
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
        private readonly ConditionalWeakTable<ShaderPreviewTexture, UploadedTextureRefEntry> _texturesByReference = new();
        private readonly Dictionary<SharedTextureKey, ShaderPreviewRenderer.GpuTexture> _sharedTextures = new();
        private readonly List<GpuTextureHandle> _targetTextures = new();
        private readonly List<GpuSamplerHandle> _targetSamplers = new();
        private readonly List<Scene3DShaderDraw> _visibleScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueDeferredScratch = new();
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
        private bool _linearTargets, _linearMaterials, _targetsUnified;
        private bool _disposed;
        private long _frameId;
        private float _lastFrameTime;
        private bool _hasLastFrameTime;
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
        private GpuBufferHandle _gbufferResolveCb;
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

        public readonly record struct SharedMeshSliceDesc(
            int MeshKey,
            int StartIndex,
            int IndexCount,
            NumericsVector3 LocalMin,
            NumericsVector3 LocalMax);

        private sealed class SharedGpuMeshBuffers(
            GpuBufferHandle stream0,
            GpuBufferHandle stream1,
            GpuBufferHandle stream2,
            GpuBufferHandle monolithicVertices,
            GpuBufferHandle sharedIndices,
            int initialRefCount)
        {
            private int _refCount = initialRefCount;

            public GpuBufferHandle Stream0 { get; } = stream0;
            public GpuBufferHandle Stream1 { get; } = stream1;
            public GpuBufferHandle Stream2 { get; } = stream2;
            public GpuBufferHandle MonolithicVertices { get; } = monolithicVertices;
            public GpuBufferHandle SharedIndices { get; } = sharedIndices;

            public bool ReleaseRef() => Interlocked.Decrement(ref _refCount) == 0;
        }

        private readonly record struct SceneMesh(
            GpuBufferHandle Stream0,
            GpuBufferHandle Stream1,
            GpuBufferHandle Stream2,
            GpuBufferHandle MonolithicVertices,
            bool IsExtended,
            bool HasUv0Zw,
            GpuBufferHandle Indices,
            int Count,
            NumericsVector3 LocalMin,
            NumericsVector3 LocalMax,
            int StartIndex = 0,
            bool IsIndex16 = false,
            SharedGpuMeshBuffers? SharedBuffers = null)
        {
            public ulong ShadowRevision { get; init; }
            public int IndexByteOffset => StartIndex * (IsIndex16 ? sizeof(ushort) : sizeof(uint));
        }

        private readonly record struct SceneGpuPass(
            GpuGraphicsPipelineHandle Pipeline,
            PreviewVertexAttribute[] VertexAttributes,
            ShaderPreviewParameter? UnusedVertexParameter,
            (int Slot, int Stride)[] VertexStructuredDecls,
            (int Slot, int Stride)[] FragmentStructuredDecls,
            (int Slot, int Stride)[] GeometryStructuredDecls,
            (int Slot, int Stride)[] HullStructuredDecls,
            (int Slot, int Stride)[] DomainStructuredDecls,
            PreviewTextureFormat[]? ColorTargetFormats = null,
            bool CanUseSplitDepth20 = false,
            PreviewVertexLayoutKind DefaultVertexLayout = PreviewVertexLayoutKind.Monolithic240,
            int PipelineSortId = 0);

        private enum BufferUpdateFrequency : byte
        {
            Static,
            PerFrame,
            PerDraw
        }

        private enum PerFramePassDomain : byte
        {
            Private = 0,
            MainCamera = 1,
            ShadowCaster = 2
        }

        private readonly record struct SharedBufferParamSpec(
            string Name,
            int Offset,
            int Type,
            int Rows,
            int Columns,
            bool IsMatrix,
            int ArraySize,
            bool IsCameraOrGrabTexParam);

        private sealed class SharedPerFrameBufferKey : IEquatable<SharedPerFrameBufferKey>
        {
            private readonly PerFramePassDomain _passDomain;
            private readonly string _bufferName;
            private readonly int _alignedByteSize;
            private readonly RenderPipelineKind _pipelineKind;
            private readonly Type? _providerType;
            private readonly ShaderPreviewGeometry _sceneGeometry;
            private readonly bool _universalPipeline;
            private readonly bool _isLinear;
            private readonly bool _serializedShader;
            private readonly bool _isForwardBase;
            private readonly bool _isForwardAdd;
            private readonly bool _allowSoft;
            private readonly NumericsVector3 _ambientLinear;
            private readonly ShaderPreviewLight _drawLight;
            private readonly ShaderPreviewLight[] _sceneLights;
            private readonly SharedBufferParamSpec[] _parameters;
            private readonly int _hashCode;

            public SharedPerFrameBufferKey(
                PerFramePassDomain passDomain,
                string bufferName,
                int alignedByteSize,
                RenderPipelineKind pipelineKind,
                Type? providerType,
                ShaderPreviewGeometry sceneGeometry,
                bool universalPipeline,
                bool isLinear,
                bool serializedShader,
                bool isForwardBase,
                bool isForwardAdd,
                bool allowSoft,
                NumericsVector3 ambientLinear,
                ShaderPreviewLight drawLight,
                ShaderPreviewLight[] sceneLights,
                SharedBufferParamSpec[] parameters)
            {
                _passDomain = passDomain;
                _bufferName = bufferName;
                _alignedByteSize = alignedByteSize;
                _pipelineKind = pipelineKind;
                _providerType = providerType;
                _sceneGeometry = sceneGeometry;
                _universalPipeline = universalPipeline;
                _isLinear = isLinear;
                _serializedShader = serializedShader;
                _isForwardBase = isForwardBase;
                _isForwardAdd = isForwardAdd;
                _allowSoft = allowSoft;
                _ambientLinear = ambientLinear;
                _drawLight = drawLight;
                _sceneLights = sceneLights;
                _parameters = parameters;

                var hc = new HashCode();
                hc.Add(_passDomain);
                hc.Add(_bufferName, StringComparer.Ordinal);
                hc.Add(_alignedByteSize);
                hc.Add(_pipelineKind);
                hc.Add(_providerType);
                hc.Add(_sceneGeometry);
                hc.Add(_universalPipeline);
                hc.Add(_isLinear);
                hc.Add(_serializedShader);
                hc.Add(_isForwardBase);
                hc.Add(_isForwardAdd);
                hc.Add(_allowSoft);
                hc.Add(_ambientLinear);
                hc.Add(_drawLight);
                hc.Add(_sceneLights.Length);
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    hc.Add(_sceneLights[i]);
                }
                hc.Add(_parameters.Length);
                for (int i = 0; i < _parameters.Length; i++)
                {
                    hc.Add(_parameters[i]);
                }
                _hashCode = hc.ToHashCode();
            }

            public bool Equals(SharedPerFrameBufferKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other is null || _hashCode != other._hashCode) return false;
                if (_passDomain != other._passDomain
                    || _alignedByteSize != other._alignedByteSize
                    || _pipelineKind != other._pipelineKind
                    || _providerType != other._providerType
                    || _sceneGeometry != other._sceneGeometry
                    || _universalPipeline != other._universalPipeline
                    || _isLinear != other._isLinear
                    || _serializedShader != other._serializedShader
                    || _isForwardBase != other._isForwardBase
                    || _isForwardAdd != other._isForwardAdd
                    || _allowSoft != other._allowSoft
                    || _ambientLinear != other._ambientLinear
                    || _drawLight != other._drawLight
                    || _sceneLights.Length != other._sceneLights.Length
                    || _parameters.Length != other._parameters.Length
                    || !string.Equals(_bufferName, other._bufferName, StringComparison.Ordinal))
                {
                    return false;
                }
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    if (_sceneLights[i] != other._sceneLights[i]) return false;
                }
                for (int i = 0; i < _parameters.Length; i++)
                {
                    if (_parameters[i] != other._parameters[i]) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is SharedPerFrameBufferKey other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class SharedPerDrawBucketKey : IEquatable<SharedPerDrawBucketKey>
        {
            private readonly PerFramePassDomain _passDomain;
            private readonly string _bufferName;
            private readonly int _alignedByteSize;
            private readonly RenderPipelineKind _pipelineKind;
            private readonly Type? _providerType;
            private readonly ShaderPreviewGeometry _sceneGeometry;
            private readonly bool _universalPipeline;
            private readonly bool _isLinear;
            private readonly bool _serializedShader;
            private readonly bool _isForwardBase;
            private readonly bool _isForwardAdd;
            private readonly bool _allowSoft;
            private readonly NumericsVector3 _ambientLinear;
            private readonly ShaderPreviewLight _drawLight;
            private readonly ShaderPreviewLight[] _sceneLights;
            private readonly int _hashCode;

            public SharedPerDrawBucketKey(
                PerFramePassDomain passDomain,
                string bufferName,
                int alignedByteSize,
                RenderPipelineKind pipelineKind,
                Type? providerType,
                ShaderPreviewGeometry sceneGeometry,
                bool universalPipeline,
                bool isLinear,
                bool serializedShader,
                bool isForwardBase,
                bool isForwardAdd,
                bool allowSoft,
                NumericsVector3 ambientLinear,
                ShaderPreviewLight drawLight,
                ShaderPreviewLight[] sceneLights)
            {
                _passDomain = passDomain;
                _bufferName = bufferName;
                _alignedByteSize = alignedByteSize;
                _pipelineKind = pipelineKind;
                _providerType = providerType;
                _sceneGeometry = sceneGeometry;
                _universalPipeline = universalPipeline;
                _isLinear = isLinear;
                _serializedShader = serializedShader;
                _isForwardBase = isForwardBase;
                _isForwardAdd = isForwardAdd;
                _allowSoft = allowSoft;
                _ambientLinear = ambientLinear;
                _drawLight = drawLight;
                _sceneLights = sceneLights;

                var hc = new HashCode();
                hc.Add(_passDomain);
                hc.Add(_bufferName, StringComparer.Ordinal);
                hc.Add(_alignedByteSize);
                hc.Add(_pipelineKind);
                hc.Add(_providerType);
                hc.Add(_sceneGeometry);
                hc.Add(_universalPipeline);
                hc.Add(_isLinear);
                hc.Add(_serializedShader);
                hc.Add(_isForwardBase);
                hc.Add(_isForwardAdd);
                hc.Add(_allowSoft);
                hc.Add(_ambientLinear);
                hc.Add(_drawLight);
                hc.Add(_sceneLights.Length);
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    hc.Add(_sceneLights[i]);
                }
                _hashCode = hc.ToHashCode();
            }

            public bool Equals(SharedPerDrawBucketKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other is null || _hashCode != other._hashCode) return false;
                if (_passDomain != other._passDomain
                    || _alignedByteSize != other._alignedByteSize
                    || _pipelineKind != other._pipelineKind
                    || _providerType != other._providerType
                    || _sceneGeometry != other._sceneGeometry
                    || _universalPipeline != other._universalPipeline
                    || _isLinear != other._isLinear
                    || _serializedShader != other._serializedShader
                    || _isForwardBase != other._isForwardBase
                    || _isForwardAdd != other._isForwardAdd
                    || _allowSoft != other._allowSoft
                    || _ambientLinear != other._ambientLinear
                    || _drawLight != other._drawLight
                    || _sceneLights.Length != other._sceneLights.Length
                    || !string.Equals(_bufferName, other._bufferName, StringComparison.Ordinal))
                {
                    return false;
                }
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    if (_sceneLights[i] != other._sceneLights[i]) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is SharedPerDrawBucketKey other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class SharedPerFrameBufferEntry(GpuBufferHandle gpuBuffer, byte[] scratchData)
        {
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public byte[] ScratchData { get; } = scratchData;
            public long LastUpdatedFrameId;
        }

        private readonly record struct SharedPerDrawParamEntry(
            SharedBufferParamSpec Spec,
            ShaderPreviewParameter Param,
            int Start,
            int End,
            PerDrawMatrixSlot? MatrixSlot,
            PerDrawVectorSlot? VectorSlot,
            FramePatchSlot? FramePatchSlot,
            bool IsFramePatched);

        private sealed class SharedPerDrawBufferEntry
        {
            private readonly string _bufferName;
            private readonly int _bufferSlot;
            private readonly int _alignedSize;
            private readonly List<SharedPerDrawParamEntry> _entries;

            public byte[] BaseData { get; }
            public byte[] ScratchData { get; }
            public GpuBufferHandle GpuBuffer { get; set; }
            public bool CanMerge { get; }
            public bool NeedsFrameRefresh;
            public long BaseLastUpdatedFrameId;
            public long LastUploadedDrawSeq;
            public ShaderPreviewBuffer MergedBuffer = null!;
            public ShaderPreviewBuffer? MergedUnifiedBindBuffer;
            public PerDrawMatrixSlot[]? MergedPerDrawMatrices;
            public PerDrawVectorSlot[]? MergedPerDrawVectors;
            public FramePatchSlot[]? MergedFramePatches;

            public SharedPerDrawBufferEntry(
                string bufferName,
                int bufferSlot,
                int alignedSize,
                byte[] baseData,
                byte[] scratchData,
                GpuBufferHandle gpuBuffer,
                bool canMerge,
                bool needsFrameRefresh,
                List<SharedPerDrawParamEntry> entries)
            {
                _bufferName = bufferName;
                _bufferSlot = bufferSlot;
                _alignedSize = alignedSize;
                BaseData = baseData;
                ScratchData = scratchData;
                GpuBuffer = gpuBuffer;
                CanMerge = canMerge;
                NeedsFrameRefresh = needsFrameRefresh;
                _entries = entries;
                RebuildMergedDescriptors();
            }

            public bool HasExactSpecs(IReadOnlyList<SharedPerDrawParamEntry> incoming)
            {
                if (_entries.Count != incoming.Count) return false;
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Spec != incoming[i].Spec) return false;
                }
                return true;
            }

            public bool IsCompatibleWith(IReadOnlyList<SharedPerDrawParamEntry> incoming)
            {
                if (!CanMerge) return false;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    for (int j = 0; j < _entries.Count; j++)
                    {
                        var ex = _entries[j];
                        if (inc.Start < ex.End && ex.Start < inc.End)
                        {
                            if (inc.Spec != ex.Spec
                                || inc.MatrixSlot != ex.MatrixSlot
                                || inc.VectorSlot != ex.VectorSlot
                                || inc.FramePatchSlot != ex.FramePatchSlot
                                || inc.IsFramePatched != ex.IsFramePatched)
                            {
                                return false;
                            }
                        }
                    }
                }
                return true;
            }

            public bool MergeFrom(IReadOnlyList<SharedPerDrawParamEntry> incoming, bool incomingNeedsFrameRefresh)
            {
                bool added = false;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    bool exists = false;
                    for (int j = 0; j < _entries.Count; j++)
                    {
                        if (_entries[j].Spec == inc.Spec)
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        _entries.Add(inc);
                        added = true;
                    }
                }
                bool refreshChanged = !NeedsFrameRefresh && incomingNeedsFrameRefresh;
                if (refreshChanged)
                {
                    NeedsFrameRefresh = true;
                }
                if (added)
                {
                    RebuildMergedDescriptors();
                }
                return added || refreshChanged;
            }

            private void RebuildMergedDescriptors()
            {
                var allParams = new ShaderPreviewParameter[_entries.Count];
                List<PerDrawMatrixSlot>? matrices = null;
                List<PerDrawVectorSlot>? vectors = null;
                List<FramePatchSlot>? patches = null;
                List<ShaderPreviewParameter>? unpatched = null;
                bool anyPatched = false;

                for (int i = 0; i < _entries.Count; i++)
                {
                    var e = _entries[i];
                    allParams[i] = e.Param;
                    if (e.MatrixSlot is { } ms)
                    {
                        matrices ??= [];
                        matrices.Add(ms);
                    }
                    if (e.VectorSlot is { } vs)
                    {
                        vectors ??= [];
                        vectors.Add(vs);
                    }
                    if (e.FramePatchSlot is { } fp)
                    {
                        patches ??= [];
                        patches.Add(fp);
                    }
                    if (e.IsFramePatched)
                    {
                        if (!anyPatched)
                        {
                            anyPatched = true;
                            unpatched = new List<ShaderPreviewParameter>(_entries.Count);
                            for (int prev = 0; prev < i; prev++)
                            {
                                unpatched.Add(_entries[prev].Param);
                            }
                        }
                    }
                    else if (anyPatched)
                    {
                        unpatched!.Add(e.Param);
                    }
                }

                MergedBuffer = new ShaderPreviewBuffer(_bufferName, _bufferSlot, _alignedSize, allParams);
                MergedUnifiedBindBuffer = anyPatched
                    ? new ShaderPreviewBuffer(_bufferName, _bufferSlot, _alignedSize,
                        unpatched!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatched.ToArray())
                    : null;
                MergedPerDrawMatrices = matrices?.ToArray();
                MergedPerDrawVectors = vectors?.ToArray();
                MergedFramePatches = patches?.ToArray();
            }
        }

        private readonly record struct CachedPerObjectLightIndices(
            NumericsVector3 WorldCenterLH,
            NumericsVector4 LightData,
            NumericsVector4 LightIndices0,
            NumericsVector4 LightIndices1);

        private sealed class SharedShadowLayerVariant(GpuBufferHandle gpuBuffer)
        {
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public long LastUploadedFrameId;
            public bool HasUploadedStaticState;
        }

        private sealed class SharedShadowLayerBufferGroup(byte[] baseData, byte[] scratchData)
        {
            public const int MaxCachedVariants = 16;
            public byte[] BaseData { get; } = baseData;
            public byte[] ScratchData { get; } = scratchData;
            public long BaseLastUpdatedFrameId;
            public Dictionary<(byte ShadowState, uint LayerMask), SharedShadowLayerVariant> Variants { get; } = new();
            public GpuBufferHandle FallbackGpuBuffer;
        }

        private sealed class SharedFrameValuesEntry(
            bool isLinear,
            string[] cameraAndGrabTextures,
            Dictionary<string, NumericsVector4> values)
        {
            public bool IsLinear { get; } = isLinear;
            public string[] CameraAndGrabTextures { get; } = cameraAndGrabTextures;
            public Dictionary<string, NumericsVector4> Values { get; } = values;
            public long LastUpdatedFrameId;
            public bool LastUnifiedMode;
        }

        [InlineArray(16)]
        private struct BoundCbSlots
        {
            private int _element0;
        }

        private enum PerDrawMatrixKind : byte
        {
            ObjectToWorld,
            WorldToObject,
            ModelView,
            ModelViewProjection,
            InverseTransposeModelView,
            WorldToLight,
            HdrpDecalNormalToWorld
        }

        private enum PerDrawVectorKind : byte
        {
            WorldTransformParams,
            MainLightShadowParams,
            RenderingLayer,
            LightmapST,
            LightmapHdr,
            LightData,
            LightIndices,
            SpecCube0Hdr,
            SpecCube0BoxMin,
            SpecCube0BoxMax,
            SpecCube0ProbePosition,
            SpecCube0Rotation,
            SpecCube1Hdr,
            SpecCube1BoxMin,
            SpecCube1BoxMax,
            SpecCube1ProbePosition,
            SpecCube1Rotation,
            BuiltIn4LightPosX0,
            BuiltIn4LightPosY0,
            BuiltIn4LightPosZ0,
            BuiltIn4LightAtten0,
            BuiltInLightColorArray,
            BuiltInLightColor0,
            BuiltInLightColor1,
            BuiltInLightColor2,
            BuiltInLightColor3,
            ForwardAddLightPos,
            ForwardAddLightColor,
            HdrpDecalLayerMask
        }

        private enum FramePatchKind : byte
        {
            MainLightWorldToShadow,
            BuiltInWorldToShadow,
            BuiltInWorld2Shadow0,
            MainLightLayerMask,
            AdditionalLightsPosition,
            AdditionalLightsColor,
            AdditionalLightsAttenuation,
            AdditionalLightsSpotDir,
            AdditionalLightsOcclusionProbes,
            AdditionalLightsLayerMasks,
            ForwardPlusZBins,
            ForwardPlusTiles,
            ProbeBoxMin,
            ProbeBoxMax,
            ProbePosition,
            ProbeMipScaleOffset,
            ProbeRotation,
            ProbeCount,
            FpParams0,
            FpParams1,
            FpParams2,
            HeightFog,
            HdrpDirectionalLightCount,
            HdrpWorldDirectionalLightCount,
            HdrpIndirectDiffuseMultiplier,
            HdrpIndirectDiffuseLayers,
            HdrpReflectionMultiplier,
            HdrpReflectionLayers,
            HdrpEnvLightSkyEnabled,
            HdrpEnableSkyReflection,
            HdrpCascadeShadowAtlasSize,
            HdrpShadowAtlasSize,
            HdrpCascadeShadowCount,
            HdrpDirectionalShadowIndex,
            HdrpEnableDecalLayers,
            HdrpFogEnabled,
            HdrpFogColorMode,
            HdrpFogColor,
            HdrpHeightFogBaseHeight,
            HdrpHeightFogExponents,
            HdrpHeightFogBaseExtinction,
            HdrpHeightFogBaseScattering,
            HdrpMaxFogDistance,
            HdrpMipFogParameters,
            HdrpShapeParamsAndMaxScatterDists,
            HdrpTransmissionTintsAndFresnel0,
            HdrpWorldScalesAndThicknessRemaps,
            HdrpDualLobeAndDiffusePower,
            HdrpDiffusionProfileHashTable,
            HdrpDiffusionProfileCount,
            HdrpTexturingModeFlags,
            HdrpTransmissionFlags,
            HdrpCookieAtlasSize,
            HdrpCookieAtlasData,
            HdrpAmbientOcclusionParam
        }

        private enum DynamicTextureKind : byte
        {
            None = 0,
            CameraOpaque = 1,
            CameraDepth = 2,
            MainLightShadowMap = 3,
            ScreenSpaceShadowMap = 4,
            SpecCube0 = 5,
            Lightmap = 6,
            LightmapDir = 7,
            ShadowMask = 8,
            GlossyEnvironmentCube = 9,
            ReflectionProbeAtlas = 10,
            DecalColor,
            DecalNormal,
            CameraDepthArray,
            HdrpDBuffer0, HdrpDBuffer1, HdrpDBuffer2, HdrpDBuffer3,
            HdrpExposure,
            HdrpSkyCubeArray,
            HdrpSkyCube,
            HdrpCascadeShadowAtlas,
            HdrpPunctualShadowAtlas,
            HdrpDecalPrepass,
            HdrpCookieAtlas,
            HdrpAmbientOcclusion,
            SpecCube1,
            UrpDBuffer0, UrpDBuffer1, UrpDBuffer2,
            UrpCameraNormals,
            UrpRenderingLayers,
            UrpScreenSpaceOcclusion
        }

        [Flags]
        private enum CameraDepthViews : byte { None = 0, Texture2D = 1, Texture2DArray = 2 }

        private enum DynamicStructuredKind : byte
        {
            None = 0,
            AdditionalLights = 1,
            ForwardPlusZBins = 2,
            ForwardPlusTiles = 3,
            HdrpDirectionalLights = 4,
            HdrpDirectionalShadowData = 5,
            HdrpShadowDatas = 6,
            HdrpPunctualLights = 7
        }

        private readonly record struct PerDrawMatrixSlot(int Offset, byte Rows, byte Columns, PerDrawMatrixKind Kind);
        private readonly record struct PerDrawVectorSlot(int Offset, byte Columns, int ArraySize, PerDrawVectorKind Kind);
        private readonly record struct FramePatchSlot(int Offset, byte Rows, byte Columns, int ArraySize, FramePatchKind Kind, int ParamType = 0, string? Name = null)
        {
            internal FramePatchSlot(ShaderPreviewParameter p, FramePatchKind kind) : this(p.Offset, (byte)p.Rows, (byte)p.Columns,
                p.ArraySize, kind, p.Type, kind == FramePatchKind.HeightFog ? p.Name : null) { }
        }

        private readonly record struct CompiledTextureBinding(
            int Slot,
            int SamplerSlot,
            DynamicTextureKind DynamicKind,
            ShaderPreviewRenderer.GpuTexture StaticTexture);

        private readonly record struct CompiledSamplerBinding(int Slot, GpuSamplerHandle Sampler);

        private readonly record struct CompiledStructuredBinding(
            int Slot,
            int DeclaredStride,
            DynamicStructuredKind DynamicKind,
            GpuBufferHandle StaticBuffer);

        private enum InstancedFieldKind : byte
        {
            ObjectToWorld,
            WorldToObject,
            ModelView,
            ModelViewProjection,
            InverseTransposeModelView,
            WorldTransformParams,
            RenderingLayer,
            LightmapST
        }

        private readonly record struct InstancedFieldSlot(
            int RelativeOffset,
            byte Rows,
            byte Columns,
            byte ParamType,
            InstancedFieldKind Kind);

        private sealed class CompiledInstancedArrayPlan(
            int baseOffset,
            int elementStride,
            int maxInstances,
            byte[] element0Template,
            bool fullyOverwritten,
            InstancedFieldSlot[] dynamicFields)
        {
            public int BaseOffset { get; } = baseOffset;
            public int ElementStride { get; } = elementStride;
            public int MaxInstances { get; } = maxInstances;
            public byte[] Element0Template { get; } = element0Template;
            public bool FullyOverwritten { get; } = fullyOverwritten;
            public InstancedFieldSlot[] DynamicFields { get; } = dynamicFields;
        }

        private readonly record struct DrawCallInstanceCountSlot(int Offset, byte ParamType);

        private sealed class CompiledConstantBuffer(
            ShaderPreviewBuffer buffer,
            int slot,
            BufferUpdateFrequency frequency,
            bool needsFrameRefresh,
            GpuBufferHandle gpuBuffer,
            byte[]? baseData,
            byte[]? scratchData,
            PerDrawMatrixSlot[]? perDrawMatrices,
            PerDrawVectorSlot[]? perDrawVectors,
            FramePatchSlot[]? framePatches,
            bool needsInverseWorld,
            bool needsModelView,
            bool needsInverseTransposeModelView,
            ShaderPreviewBuffer? unifiedBindBuffer = null,
            SharedPerFrameBufferEntry? sharedPerFrame = null,
            SharedPerDrawBufferEntry? sharedPerDraw = null,
            SharedShadowLayerBufferGroup? sharedShadowLayer = null,
            CompiledInstancedArrayPlan[]? instancedArrays = null,
            CompiledInstancedArrayPlan[]? uniformInstancedArrays = null,
            DrawCallInstanceCountSlot? instanceCountSlot = null,
            int instancedAlignedSize = 0,
            int instancedStaticPrefixEnd = 0,
            int maxBatchInstances = 0)
        {
            public ShaderPreviewBuffer Buffer { get; } = buffer;
            public ShaderPreviewBuffer? UnifiedBindBuffer { get; } = unifiedBindBuffer;
            public int Slot { get; } = slot;
            public BufferUpdateFrequency Frequency { get; } = frequency;
            public bool NeedsFrameRefresh { get; } = needsFrameRefresh;
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public byte[]? BaseData { get; } = baseData;
            public byte[]? ScratchData { get; } = scratchData;
            public PerDrawMatrixSlot[]? PerDrawMatrices { get; } = perDrawMatrices;
            public PerDrawVectorSlot[]? PerDrawVectors { get; } = perDrawVectors;
            public FramePatchSlot[]? FramePatches { get; } = framePatches;
            public SharedPerFrameBufferEntry? SharedPerFrame { get; } = sharedPerFrame;
            public SharedPerDrawBufferEntry? SharedPerDraw { get; } = sharedPerDraw;
            public SharedShadowLayerBufferGroup? SharedShadowLayer { get; } = sharedShadowLayer;
            public CompiledInstancedArrayPlan[]? InstancedArrays { get; } = instancedArrays;
            public CompiledInstancedArrayPlan[]? UniformInstancedArrays { get; } = uniformInstancedArrays;
            public DrawCallInstanceCountSlot? InstanceCountSlot { get; } = instanceCountSlot;
            public int InstancedAlignedSize { get; } = instancedAlignedSize;
            public int InstancedStaticPrefixEnd { get; } = instancedStaticPrefixEnd;
            public int MaxBatchInstances { get; } = maxBatchInstances;
            public bool HasInstancedDynamicArrays => InstancedArrays is { Length: > 0 };
            public bool HasUniformInstancedArrays => UniformInstancedArrays is { Length: > 0 };
            public bool HasInstancedBatchUpdates => HasInstancedDynamicArrays || InstanceCountSlot.HasValue;
            public bool NeedsInverseWorld { get; } = needsInverseWorld;
            public bool NeedsModelView { get; } = needsModelView;
            public bool NeedsInverseTransposeModelView { get; } = needsInverseTransposeModelView;
            public bool HasMainLightShadowParams { get; } =
                perDrawVectors != null && perDrawVectors.Any(static v => v.Kind == PerDrawVectorKind.MainLightShadowParams);
            public bool HasRenderingLayer { get; } =
                perDrawVectors != null && perDrawVectors.Any(static v => v.Kind == PerDrawVectorKind.RenderingLayer);
            public bool IsShadowOrLayerOnly { get; } =
                (perDrawMatrices == null || perDrawMatrices.Length == 0)
                && perDrawVectors is { Length: > 0 }
                && perDrawVectors.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
            public long LastUpdatedFrameId;
            public long LastUploadedStateFrameId;
            public byte LastUploadedShadowState;
            public uint LastUploadedRenderingLayerMask;
            public bool HasUploadedStaticState;
        }

        private sealed class CompiledStage(
            CompiledConstantBuffer[] buffers,
            CompiledConstantBuffer[] perDrawBuffers,
            CompiledTextureBinding[] textures,
            CompiledSamplerBinding[] inlineSamplers,
            CompiledStructuredBinding[] structuredBuffers,
            bool anyNeedsFrameRefresh,
            bool anyNeedsInverseWorld,
            bool anyNeedsModelView,
            bool anyNeedsInverseTransposeModelView,
            bool usesDynamicPerDrawTextures,
            bool usesForwardPlusBuffers)
        {
            public CompiledConstantBuffer[] Buffers { get; } = buffers;
            public CompiledConstantBuffer[] PerDrawBuffers { get; } = perDrawBuffers;
            public CompiledTextureBinding[] Textures { get; } = textures;
            public CompiledSamplerBinding[] InlineSamplers { get; } = inlineSamplers;
            public CompiledStructuredBinding[] StructuredBuffers { get; } = structuredBuffers;
            public bool AnyNeedsFrameRefresh { get; } = anyNeedsFrameRefresh;
            public bool AnyNeedsInverseWorld { get; } = anyNeedsInverseWorld;
            public bool AnyNeedsModelView { get; } = anyNeedsModelView;
            public bool AnyNeedsInverseTransposeModelView { get; } = anyNeedsInverseTransposeModelView;
            public bool UsesDynamicPerDrawTextures { get; } = usesDynamicPerDrawTextures;
            public bool UsesForwardPlusBuffers { get; } = usesForwardPlusBuffers;
        }

        private sealed class CompiledPass(
            ShaderPreviewDraw operation,
            ShaderPreviewDraw frameDraw,
            Dictionary<string, NumericsVector4>? ownValuesTarget,
            SceneGpuPass gpu,
            CompiledStage vertex,
            CompiledStage fragment,
            CompiledStage? geometry = null,
            CompiledStage? hull = null,
            CompiledStage? domain = null)
        {
            public ShaderPreviewDraw Operation { get; } = operation;
            public ShaderPreviewDraw FrameDraw { get; } = frameDraw;
            public Dictionary<string, NumericsVector4>? OwnValuesTarget { get; } = ownValuesTarget;
            public SceneGpuPass Gpu { get; } = gpu;
            public CompiledStage Vertex { get; } = vertex;
            public CompiledStage Fragment { get; } = fragment;
            public CompiledStage? Geometry { get; } = geometry;
            public CompiledStage? Hull { get; } = hull;
            public CompiledStage? Domain { get; } = domain;
            public bool HasTessellation => Hull != null && Domain != null;
            public bool AnyNeedsFrameRefresh { get; } = vertex.AnyNeedsFrameRefresh || fragment.AnyNeedsFrameRefresh
                || (geometry?.AnyNeedsFrameRefresh ?? false) || (hull?.AnyNeedsFrameRefresh ?? false) || (domain?.AnyNeedsFrameRefresh ?? false);
            public bool AnyNeedsInverseWorld { get; } = vertex.AnyNeedsInverseWorld || fragment.AnyNeedsInverseWorld
                || (geometry?.AnyNeedsInverseWorld ?? false) || (hull?.AnyNeedsInverseWorld ?? false) || (domain?.AnyNeedsInverseWorld ?? false);
            public bool AnyNeedsModelView { get; } = vertex.AnyNeedsModelView || fragment.AnyNeedsModelView
                || (geometry?.AnyNeedsModelView ?? false) || (hull?.AnyNeedsModelView ?? false) || (domain?.AnyNeedsModelView ?? false);
            public bool AnyNeedsInverseTransposeModelView { get; } = vertex.AnyNeedsInverseTransposeModelView || fragment.AnyNeedsInverseTransposeModelView
                || (geometry?.AnyNeedsInverseTransposeModelView ?? false) || (hull?.AnyNeedsInverseTransposeModelView ?? false) || (domain?.AnyNeedsInverseTransposeModelView ?? false);
            public bool UsesDynamicPerDrawTextures { get; } = vertex.UsesDynamicPerDrawTextures || fragment.UsesDynamicPerDrawTextures
                || (geometry?.UsesDynamicPerDrawTextures ?? false) || (hull?.UsesDynamicPerDrawTextures ?? false) || (domain?.UsesDynamicPerDrawTextures ?? false);
            public bool UsesForwardPlusBuffers { get; } = vertex.UsesForwardPlusBuffers || fragment.UsesForwardPlusBuffers
                || (geometry?.UsesForwardPlusBuffers ?? false) || (hull?.UsesForwardPlusBuffers ?? false) || (domain?.UsesForwardPlusBuffers ?? false);
            public bool UsesPerDrawSpecCube { get; } =
                StageUsesPerDrawSpecCube(vertex) || StageUsesPerDrawSpecCube(fragment)
                || (geometry != null && StageUsesPerDrawSpecCube(geometry))
                || (hull != null && StageUsesPerDrawSpecCube(hull))
                || (domain != null && StageUsesPerDrawSpecCube(domain));
            public bool UsesPerDrawLightmap { get; } =
                StageUsesPerDrawLightmap(vertex) || StageUsesPerDrawLightmap(fragment)
                || (geometry != null && StageUsesPerDrawLightmap(geometry))
                || (hull != null && StageUsesPerDrawLightmap(hull))
                || (domain != null && StageUsesPerDrawLightmap(domain));
            public bool UsesReceiveShadows { get; } =
                StageUsesReceiveShadows(vertex) || StageUsesReceiveShadows(fragment)
                || (geometry != null && StageUsesReceiveShadows(geometry))
                || (hull != null && StageUsesReceiveShadows(hull))
                || (domain != null && StageUsesReceiveShadows(domain));
            public CompiledPass? InstancedPass { get; set; }
            public int MaxBatchInstances { get; init; }
            public bool HasPerInstanceRenderingLayer { get; init; }
            public bool HasPerInstanceLightmapST { get; init; }
            public bool RequiresSameRenderingLayer { get; init; }
            public bool RequiresSameLightmapST { get; init; }
            public bool HasScalarUrpLightIndices { get; init; }
            public bool HasScalarBuiltInVertexLights { get; init; }

            private static bool StageUsesPerDrawSpecCube(CompiledStage stage)
            {
                var textures = stage.Textures;
                for (int i = 0; i < textures.Length; i++)
                {
                    if (textures[i].DynamicKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1) return true;
                }
                var perDraw = stage.PerDrawBuffers;
                for (int i = 0; i < perDraw.Length; i++)
                {
                    var vectors = perDraw[i].PerDrawVectors;
                    if (vectors == null) continue;
                    for (int v = 0; v < vectors.Length; v++)
                    {
                        if (vectors[v].Kind is PerDrawVectorKind.SpecCube0Hdr or PerDrawVectorKind.SpecCube0BoxMin
                            or PerDrawVectorKind.SpecCube0BoxMax or PerDrawVectorKind.SpecCube0ProbePosition
                            or PerDrawVectorKind.SpecCube0Rotation
                            or PerDrawVectorKind.SpecCube1Hdr or PerDrawVectorKind.SpecCube1BoxMin
                            or PerDrawVectorKind.SpecCube1BoxMax or PerDrawVectorKind.SpecCube1ProbePosition
                            or PerDrawVectorKind.SpecCube1Rotation)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            private static bool StageUsesPerDrawLightmap(CompiledStage stage)
            {
                var textures = stage.Textures;
                for (int i = 0; i < textures.Length; i++)
                {
                    if (textures[i].DynamicKind is DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                    {
                        return true;
                    }
                }
                var perDraw = stage.PerDrawBuffers;
                for (int i = 0; i < perDraw.Length; i++)
                {
                    var vectors = perDraw[i].PerDrawVectors;
                    if (vectors == null) continue;
                    for (int v = 0; v < vectors.Length; v++)
                    {
                        if (vectors[v].Kind is PerDrawVectorKind.LightmapST or PerDrawVectorKind.LightmapHdr)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            private static bool StageUsesReceiveShadows(CompiledStage stage)
            {
                var textures = stage.Textures;
                for (int i = 0; i < textures.Length; i++)
                {
                    if (textures[i].DynamicKind == DynamicTextureKind.ScreenSpaceShadowMap) return true;
                }
                var perDraw = stage.PerDrawBuffers;
                for (int i = 0; i < perDraw.Length; i++)
                {
                    if (perDraw[i].HasMainLightShadowParams) return true;
                }
                return false;
            }

            public bool AnyTextureHasKind(DynamicTextureKind kind) => AnyTextureHasKind(kind, kind);

            public bool AnyTextureHasKind(DynamicTextureKind first, DynamicTextureKind last)
            {
                return HasKind(Vertex) || HasKind(Fragment) || (Geometry != null && HasKind(Geometry)) ||
                    (Hull != null && HasKind(Hull)) || (Domain != null && HasKind(Domain));

                bool HasKind(CompiledStage stage)
                {
                    var textures = stage.Textures;
                    for (int i = 0; i < textures.Length; i++)
                    {
                        if (textures[i].DynamicKind >= first && textures[i].DynamicKind <= last) return true;
                    }
                    return false;
                }
            }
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
            public bool HasHdrpVolumeState;
            public EvaluatedHdrpVolumeState HdrpVolumeState;
            public float HdrpExposureMultiplier = 1f;
            public float HdrpInverseExposureMultiplier = 1f;
            public bool HasHdrpSky;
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

        private readonly record struct BytecodeDigest(int Length, ulong H0, ulong H1, ulong H2, ulong H3)
        {
            public static BytecodeDigest Compute(byte[]? bytecode)
            {
                if (bytecode == null || bytecode.Length == 0)
                {
                    return default;
                }

                Span<byte> digest = stackalloc byte[32];
                SHA256.TryHashData(bytecode, digest, out _);
                return new BytecodeDigest(
                    bytecode.Length,
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]));
            }
        }

        private readonly record struct PipelineCacheKey(
            ShaderPreviewState State,
            BytecodeDigest Vertex,
            BytecodeDigest Fragment,
            BytecodeDigest Geometry,
            BytecodeDigest Hull,
            BytecodeDigest Domain,
            bool DepthOnly,
            bool FrontCounterClockwise,
            PreviewTextureFormat[]? ColorTargetFormats,
            PreviewVertexLayoutKind VertexLayout = PreviewVertexLayoutKind.Monolithic240);

        private readonly record struct SharedTextureKey(
            string? AssetCacheKey,
            int Width,
            int Height,
            int MipCount,
            PreviewTextureFormat Format,
            int BytesPerBlock,
            bool BlockCompressed,
            int Filter,
            int Wrap,
            int WrapV,
            int WrapW,
            int Anisotropy,
            int MipBiasBits,
            int ArraySize,
            bool Comparison,
            int VolumeDepth,
            ShaderPreviewTextureDimension Dimension,
            bool Srgb,
            bool GenerateMips,
            int PixelByteLength,
            ulong ContentHash0,
            ulong ContentHash1,
            ulong ContentHash2,
            ulong ContentHash3)
        {
            public static SharedTextureKey Create(ShaderPreviewTexture texture, bool generateMips = false)
            {
                string? assetCacheKey = string.IsNullOrEmpty(texture.AssetCacheKey) ? null : texture.AssetCacheKey;
                ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0;
                if (assetCacheKey == null)
                {
                    Span<byte> digest = stackalloc byte[32];
                    SHA256.TryHashData(texture.Pixels, digest, out _);
                    h0 = BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]);
                    h1 = BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]);
                    h2 = BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]);
                    h3 = BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]);
                }

                return new SharedTextureKey(
                    AssetCacheKey: assetCacheKey,
                    Width: texture.Width,
                    Height: texture.Height,
                    MipCount: texture.MipCount,
                    Format: texture.Format,
                    BytesPerBlock: texture.BytesPerBlock,
                    BlockCompressed: texture.BlockCompressed,
                    Filter: texture.Filter,
                    Wrap: texture.Wrap,
                    WrapV: texture.EffectiveWrapV,
                    WrapW: texture.EffectiveWrapW,
                    Anisotropy: texture.Anisotropy,
                    MipBiasBits: BitConverter.SingleToInt32Bits(texture.MipBias),
                    ArraySize: texture.ArraySize,
                    Comparison: texture.Comparison,
                    VolumeDepth: texture.VolumeDepth,
                    Dimension: texture.Dimension,
                    Srgb: texture.Srgb,
                    GenerateMips: generateMips,
                    PixelByteLength: texture.Pixels.Length,
                    ContentHash0: h0,
                    ContentHash1: h1,
                    ContentHash2: h2,
                    ContentHash3: h3);
            }
        }

        private sealed class SceneMaterial
        {
            public SceneMaterial(
                ShaderPreviewScene scene,
                CompiledPass[] passes,
                CompiledPass? shadowCasterPass,
                Dictionary<string, NumericsVector4>? shadowCasterFrameValues,
                CompiledPass? forwardAddPass,
                bool transparent,
                bool isLinear,
                bool isDeferredGBuffer,
                bool usesScreenSpaceShadow,
                bool hasAlphaTestShadowFallback,
                ShaderPreviewRenderer.GpuTexture alphaTestShadowBaseMap,
                NumericsVector4 alphaTestShadowUvST,
                float alphaTestShadowCutoff,
                float alphaTestShadowAlphaScale,
                IReadOnlySet<string> grabTextures,
                SharedFrameValuesEntry sharedFrameValues,
                List<GpuBufferHandle> ownedConstantBuffers)
            {
                Scene = scene;
                Passes = passes;
                ShadowCasterPass = shadowCasterPass;
                ShadowCasterFrameValues = shadowCasterFrameValues;
                ForwardAddPass = forwardAddPass;
                Transparent = transparent;
                IsLinear = isLinear;
                IsDeferredGBuffer = isDeferredGBuffer;
                IsHdrpMeshDecal = scene.PipelineKind == RenderPipelineKind.Hdrp && passes[0].Operation.Pass.LightMode == "DBufferMesh";
                IsHdrpDecalProjector = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes[0].Operation.Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase);
                string primaryLightMode = passes[0].Operation.Pass.LightMode;
                IsUrpDBufferDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalDBufferProjector", StringComparison.OrdinalIgnoreCase));
                IsUrpScreenSpaceDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DecalScreenSpaceProjector", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalScreenSpaceProjector", StringComparison.OrdinalIgnoreCase));
                IsUrpEmissiveOnlyDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && primaryLightMode.Equals("DecalProjectorForwardEmissive", StringComparison.OrdinalIgnoreCase);
                IsUrpDecalProjector = IsUrpDBufferDecalProjector || IsUrpScreenSpaceDecalProjector || IsUrpEmissiveOnlyDecalProjector;
                UsesUrpCameraNormals = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpCameraNormals));
                UsesUrpScreenSpaceOcclusion = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpScreenSpaceOcclusion));
                UsesUrpDBuffer = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpDBuffer0, DynamicTextureKind.UrpDBuffer2));
                IsHdrpDistortionOnly = scene.PipelineKind == RenderPipelineKind.Hdrp && scene.IsHdrpDistortionOnly;
                UsesHdrpAmbientOcclusion = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.HdrpAmbientOcclusion, DynamicTextureKind.HdrpAmbientOcclusion));
                if (scene.HdrpSettings is { Decals: true } settings && (IsHdrpMeshDecal || IsHdrpDecalProjector ||
                    passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.HdrpDBuffer0, DynamicTextureKind.HdrpDBuffer3))))
                    HdrpDBufferSettings = settings;
                RequiresHdrpDepthPrepass = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes.Any(static p => p.Operation.Pass.State.ZTest == ShaderPreviewDepth.Equal);
                UsesScreenSpaceShadow = usesScreenSpaceShadow;
                HasAlphaTestShadowFallback = hasAlphaTestShadowFallback;
                AlphaTestShadowBaseMap = alphaTestShadowBaseMap;
                AlphaTestShadowUvST = alphaTestShadowUvST;
                AlphaTestShadowCutoff = alphaTestShadowCutoff;
                AlphaTestShadowAlphaScale = alphaTestShadowAlphaScale;
                GrabTextures = grabTextures;
                SharedFrameValues = sharedFrameValues;
                HasOwnPassValues = passes.Any(static p => p.OwnValuesTarget != null);
                OwnedConstantBuffers = ownedConstantBuffers;
                HasCameraTextures = scene.CameraTextures.Count > 0 || grabTextures.Count > 0;
                if (scene.CameraTextures.Count > 0)
                {
                    if (passes.Any(p => p.AnyTextureHasKind(DynamicTextureKind.CameraDepth))) DepthViews |= CameraDepthViews.Texture2D;
                    if (passes.Any(p => p.AnyTextureHasKind(DynamicTextureKind.CameraDepthArray))) DepthViews |= CameraDepthViews.Texture2DArray;
                }
                UsesDynamicPerDrawTextures = passes.Any(static p => p.UsesDynamicPerDrawTextures);
                UsesPerDrawSpecCube = passes.Any(static p => p.UsesPerDrawSpecCube);
                UsesPerDrawLightmap = passes.Any(static p => p.UsesPerDrawLightmap);
                UsesForwardPlusBuffers = passes.Any(static p => p.UsesForwardPlusBuffers);
                UsesProbeRotation = passes.Any(static p => p.Operation.Pass.Keywords.Contains("REFLECTION_PROBE_ROTATION", StringComparer.Ordinal));
                UsesProbeAtlas = passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.ReflectionProbeAtlas));
                PrimaryPipelineSortId = passes.Length > 0 ? passes[0].Gpu.PipelineSortId : 0;
                PrimaryCull = passes.Length > 0 ? passes[0].Operation.Pass.State.Cull : ShaderPreviewCull.Back;
                PrimaryTwoSided = PrimaryCull == ShaderPreviewCull.Off;
            }

            public ShaderPreviewScene Scene { get; }
            public int DenseSlot { get; set; }
            public ulong ShadowRevision { get; set; }
            public int PrimaryPipelineSortId { get; }
            public ShaderPreviewCull PrimaryCull { get; }
            public bool PrimaryTwoSided { get; }
            public CompiledPass[] Passes { get; }
            public CompiledPass? ShadowCasterPass { get; }
            public Dictionary<string, NumericsVector4>? ShadowCasterFrameValues { get; }
            public CompiledPass? ForwardAddPass { get; }
            public CompiledPass? HdrpDepthPass { get; init; }
            public CompiledPass? HdrpDecalBufferDepthPass { get; init; }
            public CompiledPass? HdrpDecalEmissivePass { get; init; }
            public CompiledPass? HdrpDistortionPass { get; init; }
            public CompiledPass? UrpDepthNormalsPass { get; init; }
            public bool UrpDepthNormalsWritesRenderingLayers { get; init; }
            public CompiledPass? UrpDecalEmissivePass { get; init; }
            public bool Transparent { get; }
            public bool IsLinear { get; }
            public bool IsDeferredGBuffer { get; }
            public bool IsHdrpMeshDecal { get; }
            public bool IsHdrpDecalProjector { get; }
            public bool IsUrpDecalProjector { get; }
            public bool IsUrpDBufferDecalProjector { get; }
            public bool IsUrpScreenSpaceDecalProjector { get; }
            public bool IsUrpEmissiveOnlyDecalProjector { get; }
            public bool UsesUrpCameraNormals { get; }
            public bool UsesUrpScreenSpaceOcclusion { get; }
            public bool UsesUrpDBuffer { get; }
            public bool IsHdrpDistortionOnly { get; }
            public bool UsesHdrpAmbientOcclusion { get; }
            public Scene3DHdrpFrameSettings? HdrpDBufferSettings { get; }
            public bool RequiresHdrpDepthPrepass { get; }
            public bool CanUseSinglePassHdrpGBuffer { get; init; }
            public bool HasCameraTextures { get; }
            public CameraDepthViews DepthViews { get; }
            public bool UsesScreenSpaceShadow { get; }
            public bool UsesProbeAtlas { get; }
            public bool UsesProbeRotation { get; }
            public bool UsesDynamicPerDrawTextures { get; }
            public bool UsesPerDrawSpecCube { get; }
            public bool UsesPerDrawLightmap { get; }
            public bool UsesForwardPlusBuffers { get; }
            public bool HasAlphaTestShadowFallback { get; }
            public ShaderPreviewRenderer.GpuTexture AlphaTestShadowBaseMap { get; }
            public NumericsVector4 AlphaTestShadowUvST { get; }
            public float AlphaTestShadowCutoff { get; }
            public float AlphaTestShadowAlphaScale { get; }
            public IReadOnlySet<string> GrabTextures { get; }
            public SharedFrameValuesEntry SharedFrameValues { get; }
            public Dictionary<string, NumericsVector4> FrameValues => SharedFrameValues.Values;
            public bool HasOwnPassValues { get; }
            public List<GpuBufferHandle> OwnedConstantBuffers { get; }
            public Dictionary<string, ShaderPreviewRenderer.GpuTexture> Textures { get; } = new(StringComparer.Ordinal);
            public long LastFrameValuesId;
            public long LastShadowFrameValuesId;
        }

        public SceneRenderer()
            : this(ShaderPreviewRendererFactory.Default.CreateDevice(), enableSharedPresent: false)
        {
        }

        public SceneRenderer(long? preferredAdapterLuid, bool enableSharedPresent = false)
            : this(ShaderPreviewRendererFactory.Default.CreateDevice(preferredAdapterLuid), enableSharedPresent)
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

        private byte[] AcquireReadbackBuffer(int width, int height)
        {
            int byteCount = checked(width * height * 4);
            int idx = _readbackRingCursor;
            _readbackRingCursor = (idx + 1) & (ReadbackRingSlotCount - 1);
            var existing = _readbackBufferRing[idx];
            if (existing == null || existing.Length != byteCount)
            {
                existing = new byte[byteCount];
                _readbackBufferRing[idx] = existing;
            }
            return existing;
        }

        private byte[] ReadPresentPixels(
            GpuTextureHandle source,
            int width,
            int height,
            PreviewTextureFormat format,
            bool reuseBuffer)
        {
            if (reuseBuffer && _device is D3D11PreviewDevice d3d11)
            {
                var buf = AcquireReadbackBuffer(width, height);
                d3d11.ReadPixelsInto(source, width, height, format, buf);
                return buf;
            }

            return _device.ReadPixels(source, width, height, format);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMaterialSlot(int key, out int slot)
        {
            if ((uint)key < DirectTableLimit)
            {
                slot = _materialDirectSlots[key];
                return slot >= 0;
            }
            return _materialOverflowSlots.TryGetValue(key, out slot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMaterial(int key, out SceneMaterial material)
        {
            if (TryGetMaterialSlot(key, out int slot))
            {
                material = _denseMaterials[slot]!;
                return true;
            }
            material = null!;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private SceneMaterial GetMaterialByKey(int key)
        {
            if ((uint)key < DirectTableLimit)
            {
                int slot = _materialDirectSlots[key];
                if (slot >= 0)
                {
                    return _denseMaterials[slot]!;
                }
            }
            else if (_materialOverflowSlots.TryGetValue(key, out int slot))
            {
                return _denseMaterials[slot]!;
            }
            throw new KeyNotFoundException($"Material key {key} was not found.");
        }

        private void SetMaterialEntry(int key, SceneMaterial material)
        {
            material.ShadowRevision = ++_shadowResourceRevision;
            if (TryGetMaterialSlot(key, out int existingSlot))
            {
                material.DenseSlot = existingSlot;
                _denseMaterials[existingSlot] = material;
                return;
            }

            int slot = _freeMaterialSlots.Count > 0 ? _freeMaterialSlots.Pop() : _materialSlotHighWater++;
            if (slot >= _denseMaterials.Length)
            {
                Array.Resize(ref _denseMaterials, _denseMaterials.Length * 2);
            }
            material.DenseSlot = slot;
            _denseMaterials[slot] = material;
            if ((uint)key < DirectTableLimit)
            {
                _materialDirectSlots[key] = slot;
            }
            else
            {
                _materialOverflowSlots[key] = slot;
            }
            _materialCount++;
        }

        private bool RemoveMaterialEntry(int key, out SceneMaterial previous)
        {
            int slot;
            if ((uint)key < DirectTableLimit)
            {
                slot = _materialDirectSlots[key];
                if (slot < 0)
                {
                    previous = null!;
                    return false;
                }
                _materialDirectSlots[key] = -1;
            }
            else if (!_materialOverflowSlots.Remove(key, out slot))
            {
                previous = null!;
                return false;
            }

            previous = _denseMaterials[slot]!;
            _denseMaterials[slot] = null;
            _freeMaterialSlots.Push(slot);
            _materialCount--;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMeshSlot(int key, out int slot)
        {
            if ((uint)key < DirectTableLimit)
            {
                slot = _meshDirectSlots[key];
                return slot >= 0;
            }
            return _meshOverflowSlots.TryGetValue(key, out slot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMesh(int key, out SceneMesh mesh)
        {
            if (TryGetMeshSlot(key, out int slot))
            {
                mesh = _denseMeshes[slot];
                return true;
            }
            mesh = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref readonly SceneMesh GetMeshByKey(int key)
        {
            if ((uint)key < DirectTableLimit)
            {
                int slot = _meshDirectSlots[key];
                if (slot >= 0)
                {
                    return ref _denseMeshes[slot];
                }
            }
            else if (_meshOverflowSlots.TryGetValue(key, out int slot))
            {
                return ref _denseMeshes[slot];
            }
            throw new KeyNotFoundException($"Mesh key {key} was not found.");
        }

        private void SetMeshEntry(int key, in SceneMesh mesh)
        {
            var entry = mesh with { ShadowRevision = ++_shadowResourceRevision };
            if (TryGetMeshSlot(key, out int existingSlot))
            {
                _denseMeshes[existingSlot] = entry;
                _denseMeshOccupied[existingSlot] = true;
                return;
            }

            int slot = _freeMeshSlots.Count > 0 ? _freeMeshSlots.Pop() : _meshSlotHighWater++;
            if (slot >= _denseMeshes.Length)
            {
                int newLen = _denseMeshes.Length * 2;
                Array.Resize(ref _denseMeshes, newLen);
                Array.Resize(ref _denseMeshOccupied, newLen);
            }
            _denseMeshes[slot] = entry;
            _denseMeshOccupied[slot] = true;
            if ((uint)key < DirectTableLimit)
            {
                _meshDirectSlots[key] = slot;
            }
            else
            {
                _meshOverflowSlots[key] = slot;
            }
            _meshCount++;
        }

        private bool RemoveMeshEntry(int key, out SceneMesh previous)
        {
            int slot;
            if ((uint)key < DirectTableLimit)
            {
                slot = _meshDirectSlots[key];
                if (slot < 0)
                {
                    previous = default;
                    return false;
                }
                _meshDirectSlots[key] = -1;
            }
            else if (!_meshOverflowSlots.Remove(key, out slot))
            {
                previous = default;
                return false;
            }

            previous = _denseMeshes[slot];
            _denseMeshes[slot] = default;
            _denseMeshOccupied[slot] = false;
            _freeMeshSlots.Push(slot);
            _meshCount--;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint FloatToSortableUInt(float value)
        {
            if (float.IsNaN(value))
            {
                return uint.MaxValue;
            }
            uint bits = BitConverter.SingleToUInt32Bits(value);
            uint mask = (uint)(-(int)(bits >> 31)) | 0x80000000u;
            return bits ^ mask;
        }

        internal static void RadixSortDrawKeys(Span<DrawSortEntry> keys, Span<DrawSortEntry> scratch)
        {
            int n = keys.Length;
            if (n <= 1)
            {
                return;
            }
            if (n <= 32)
            {
                for (int i = 1; i < n; i++)
                {
                    var cur = keys[i];
                    int j = i - 1;
                    while (j >= 0 && keys[j].Key > cur.Key)
                    {
                        keys[j + 1] = keys[j];
                        j--;
                    }
                    keys[j + 1] = cur;
                }
                return;
            }

            Span<int> counts = stackalloc int[256];
            var src = keys;
            var dst = scratch;
            bool swapped = false;

            for (int pass = 0; pass < 8; pass++)
            {
                int shift = pass << 3;
                counts.Clear();
                for (int i = 0; i < n; i++)
                {
                    counts[(int)((src[i].Key >> shift) & 0xFFUL)]++;
                }

                // Skip pass completely if every entry shares the same byte value.
                int firstBucket = (int)((src[0].Key >> shift) & 0xFFUL);
                if (counts[firstBucket] == n)
                {
                    continue;
                }

                int sum = 0;
                for (int b = 0; b < 256; b++)
                {
                    int c = counts[b];
                    counts[b] = sum;
                    sum += c;
                }

                for (int i = 0; i < n; i++)
                {
                    var entry = src[i];
                    int bucket = (int)((entry.Key >> shift) & 0xFFUL);
                    dst[counts[bucket]++] = entry;
                }

                var tmp = src;
                src = dst;
                dst = tmp;
                swapped = !swapped;
            }

            if (swapped)
            {
                src.CopyTo(keys);
            }
        }

        private ulong BuildOpaqueSortKey(in Scene3DShaderDraw draw, bool isShadowPass)
        {
            ulong isFallback = draw.IsFallbackPbr ? 1UL : 0UL;
            ulong frontCcw = IsMirroredTransform(draw.WorldUnity) ? 1UL : 0UL;
            ulong twoSided;
            ulong pipelineId;
            ulong materialSlot;

            if (draw.IsFallbackPbr)
            {
                var fb = GetFallbackMaterialByKey(draw.MaterialKey);
                twoSided = (isShadowPass
                    ? (draw.CastShadows == Renderer.ShadowCastingModeTwoSided || fb.DoubleSided)
                    : fb.DoubleSided) ? 1UL : 0UL;
                pipelineId = (fb.Transparent ? 2UL : 0UL) | twoSided;
                materialSlot = (ulong)(uint)fb.DenseSlot & 0x1FFFUL;
            }
            else
            {
                var mat = GetMaterialByKey(draw.MaterialKey);
                twoSided = (isShadowPass
                    ? (draw.CastShadows == Renderer.ShadowCastingModeTwoSided
                        || (mat.ShadowCasterPass?.Operation.Pass.State.Cull ?? mat.PrimaryCull) == ShaderPreviewCull.Off)
                    : mat.PrimaryTwoSided) ? 1UL : 0UL;
                pipelineId = (ulong)(uint)mat.PrimaryPipelineSortId & 0xFFFUL;
                materialSlot = (ulong)(uint)mat.DenseSlot & 0x1FFFUL;
            }

            ulong envKey = 0UL;
            if (!isShadowPass)
            {
                bool useLm = draw.IsFallbackPbr || GetMaterialByKey(draw.MaterialKey).UsesPerDrawLightmap;
                bool useProbe = draw.IsFallbackPbr || GetMaterialByKey(draw.MaterialKey).UsesPerDrawSpecCube;
                ulong lmBits = useLm ? ((ulong)(uint)(draw.LightmapIndex + 1) & 0x1FUL) : 0UL;
                ulong probeBits = useProbe ? ((ulong)(uint)(draw.ReflectionProbeIndex + 1) & 0x1FUL) : 0UL;
                envKey = (lmBits << 5) | probeBits;
            }
            ulong meshSlot = TryGetMeshSlot(draw.MeshKey, out int mSlot) ? ((ulong)(uint)mSlot & 0xFFFUL) : 0UL;
            ulong logDepth = (ulong)(FloatToSortableUInt(draw.ViewDepth) >> 18) & 0x3FFFUL;

            return (isFallback << 63)
                | (frontCcw << 62)
                | (twoSided << 61)
                | (pipelineId << 49)
                | (materialSlot << 36)
                | (envKey << 26)
                | (meshSlot << 14)
                | logDepth;
        }

        private void SortOpaqueDrawsRadix(List<Scene3DShaderDraw> list, bool isShadowPass = false)
        {
            int count = list.Count;
            if (count <= 1)
            {
                return;
            }

            if (_sortEntriesA.Length < count)
            {
                int cap = Math.Max(64, (int)BitOperations.RoundUpToPowerOf2((uint)count));
                _sortEntriesA = new DrawSortEntry[cap];
                _sortEntriesB = new DrawSortEntry[cap];
                _sortDrawScratch = new Scene3DShaderDraw[cap];
            }

            var span = CollectionsMarshal.AsSpan(list);
            var entries = _sortEntriesA.AsSpan(0, count);
            for (int i = 0; i < count; i++)
            {
                entries[i] = new DrawSortEntry(BuildOpaqueSortKey(in span[i], isShadowPass), i);
            }

            RadixSortDrawKeys(entries, _sortEntriesB.AsSpan(0, count));

            var copy = _sortDrawScratch.AsSpan(0, count);
            span.CopyTo(copy);
            for (int i = 0; i < count; i++)
            {
                span[i] = copy[entries[i].Index];
            }
        }

        public string BackendName => _device.BackendName;

        public ShaderPreviewBackendKind BackendKind => _device.BackendKind;

        public bool SupportsSharedPresent => _sharedPresentRequested && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;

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

        internal int Index16MeshCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].IsIndex16)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal int SharedBufferMeshCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].SharedBuffers != null)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal int DistinctSharedBufferGroupCount
        {
            get
            {
                HashSet<SharedGpuMeshBuffers>? groups = null;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].SharedBuffers is { } shared)
                    {
                        groups ??= new HashSet<SharedGpuMeshBuffers>(ReferenceEqualityComparer.Instance);
                        groups.Add(shared);
                    }
                }
                return groups?.Count ?? 0;
            }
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

        private bool EnsureCbRingBuffer()
        {
            if (!UsesCbRingBuffer)
            {
                return false;
            }
            if (_cbRingBuffer.IsValid)
            {
                return true;
            }

            try
            {
                int align = Math.Max(256, _device.Capabilities.ConstantBufferOffsetAlignment);
                align = (int)BitOperations.RoundUpToPowerOf2((uint)align);
                _cbRingAlignment = align;
                int capacity = ((CbRingCapacityBytes + align - 1) / align) * align;
                _cbRingCapacity = capacity;
                _cbRingBuffer = _device.CreateBuffer<byte>(new byte[capacity], PreviewBufferKind.Constant, mutable: true);
                _cbRingOffset = 0;
                return _cbRingBuffer.IsValid;
            }
            catch
            {
                _cbRingBuffer = default;
                ForceDisableCbRingBuffer = true;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int AlignCbRingSize(int byteLen) =>
            (byteLen + _cbRingAlignment - 1) & ~(_cbRingAlignment - 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanUseCbRingForBuffer(CompiledConstantBuffer cb) =>
            cb.SharedShadowLayer == null
            && !cb.IsShadowOrLayerOnly
            && cb.BaseData != null
            && cb.BaseData.Length > 0
            && AlignCbRingSize(cb.BaseData.Length) <= CbRingMaxSliceBytes;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanUseCbRingForInstancedBuffer(CompiledConstantBuffer cb) =>
            cb.HasInstancedDynamicArrays
            || (cb.InstanceCountSlot.HasValue && cb.BaseData != null && cb.BaseData.Length > 0 && AlignCbRingSize(cb.BaseData.Length) <= CbRingMaxSliceBytes)
            || CanUseCbRingForBuffer(cb);

        private int ComputeInstancedBufferSliceBytes(CompiledConstantBuffer cb, int instanceCount)
        {
            int maxEnd = cb.InstancedStaticPrefixEnd;
            if (cb.InstanceCountSlot is { } countSlot)
            {
                maxEnd = Math.Max(maxEnd, countSlot.Offset + sizeof(uint));
            }
            if (cb.InstancedArrays is { Length: > 0 } dynArrays)
            {
                for (int a = 0; a < dynArrays.Length; a++)
                {
                    var arr = dynArrays[a];
                    int end = arr.BaseOffset + instanceCount * arr.ElementStride;
                    if (end > maxEnd) maxEnd = end;
                }
            }
            if (cb.UniformInstancedArrays is { Length: > 0 } uniArrays)
            {
                for (int a = 0; a < uniArrays.Length; a++)
                {
                    var arr = uniArrays[a];
                    int end = arr.BaseOffset + instanceCount * arr.ElementStride;
                    if (end > maxEnd) maxEnd = end;
                }
            }
            int clamped = Math.Min(cb.InstancedAlignedSize, Math.Max(16, maxEnd));
            return Math.Min(CbRingMaxSliceBytes, AlignCbRingSize(clamped));
        }

        private static void ReplicateUniformInstancedArrays(Span<byte> dest, CompiledInstancedArrayPlan[] uniformArrays)
        {
            for (int a = 0; a < uniformArrays.Length; a++)
            {
                var arr = uniformArrays[a];
                int stride = arr.ElementStride;
                int baseOffset = arr.BaseOffset;
                if (baseOffset < 0 || stride <= 0 || baseOffset + stride > dest.Length)
                {
                    continue;
                }
                var elem0 = dest.Slice(baseOffset, stride);
                elem0.CopyTo(arr.Element0Template);
                int maxCopy = Math.Min(arr.MaxInstances, (dest.Length - baseOffset) / stride);
                for (int i = 1; i < maxCopy; i++)
                {
                    elem0.CopyTo(dest.Slice(baseOffset + i * stride, stride));
                }
            }
        }

        private void RefreshInstancedDynamicBufferBaseData(
            CompiledConstantBuffer cb,
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            IReadOnlySet<string> activeCaptures,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx)
        {
            var scratch = _instancedCompileScratch.AsSpan(0, cb.InstancedAlignedSize);
            PackConstantBufferForFrame(scratch, cb, scene, compiledPass.FrameDraw,
                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
            if (cb.InstancedStaticPrefixEnd > 0 && cb.BaseData != null)
            {
                scratch[..Math.Min(cb.InstancedStaticPrefixEnd, cb.BaseData.Length)].CopyTo(cb.BaseData);
            }
            if (cb.InstancedArrays is { Length: > 0 } dynArrays)
            {
                for (int a = 0; a < dynArrays.Length; a++)
                {
                    var arr = dynArrays[a];
                    scratch.Slice(arr.BaseOffset, arr.ElementStride).CopyTo(arr.Element0Template);
                }
            }
            if (cb.UniformInstancedArrays is { Length: > 0 } uniArrays)
            {
                for (int a = 0; a < uniArrays.Length; a++)
                {
                    var arr = uniArrays[a];
                    scratch.Slice(arr.BaseOffset, arr.ElementStride).CopyTo(arr.Element0Template);
                }
            }
            cb.LastUpdatedFrameId = frameId;
        }

        private int MeasureInstancedStageCbRingBytes(CompiledStage stage, int instanceCount)
        {
            var perDraw = stage.PerDrawBuffers;
            int total = 0;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays)
                {
                    total += ComputeInstancedBufferSliceBytes(cb, instanceCount);
                }
                else if (CanUseCbRingForInstancedBuffer(cb))
                {
                    total += AlignCbRingSize(cb.BaseData!.Length);
                }
            }
            return total;
        }

        private int MeasureInstancedPassCbRingBytes(CompiledPass instPass, bool includeFragment, int instanceCount)
        {
            int total = MeasureInstancedStageCbRingBytes(instPass.Vertex, instanceCount);
            if (includeFragment)
            {
                total += MeasureInstancedStageCbRingBytes(instPass.Fragment, instanceCount);
            }
            if (instPass.Geometry != null)
            {
                total += MeasureInstancedStageCbRingBytes(instPass.Geometry, instanceCount);
            }
            return total;
        }

        private void PopulateInstancedBatchMatrixCaches(
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            ReadOnlySpan<int> indexMap = default)
        {
            for (int i = 0; i < instanceCount; i++)
            {
                int itemIdx = indexMap.IsEmpty ? startIndex + i : indexMap[startIndex + i];
                _instancedBatchMatrixScratch[i] = new DrawMatrixCache
                {
                    World = items[itemIdx].WorldUnity,
                    IsMirrored = isMirrored
                };
            }
        }

        private void PackInstancedBufferInto(
            Span<byte> dest,
            CompiledConstantBuffer cb,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ReadOnlySpan<int> indexMap = default)
        {
            if (cb.InstancedStaticPrefixEnd > 0 && cb.BaseData != null)
            {
                int copyLen = Math.Min(cb.InstancedStaticPrefixEnd, Math.Min(cb.BaseData.Length, dest.Length));
                cb.BaseData.AsSpan(0, copyLen).CopyTo(dest);
            }
            else if (!cb.HasInstancedDynamicArrays && cb.BaseData != null)
            {
                int copyLen = Math.Min(cb.BaseData.Length, dest.Length);
                cb.BaseData.AsSpan(0, copyLen).CopyTo(dest);
            }

            if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
            {
                for (int s = 0; s < vectorSlots.Length; s++)
                {
                    PatchPerDrawVector(dest, in vectorSlots[s], in _instancedBatchMatrixScratch[0], frameCtx, ref firstDrawCtx, isLinear);
                }
            }

            if (cb.InstanceCountSlot is { } countSlot && countSlot.Offset >= 0 && countSlot.Offset + sizeof(uint) <= dest.Length)
            {
                if (countSlot.ParamType is 0 or 3)
                {
                    float fCount = instanceCount;
                    MemoryMarshal.Write(dest[countSlot.Offset..], in fCount);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(countSlot.Offset, sizeof(uint)), (uint)instanceCount);
                }
            }

            if (cb.UniformInstancedArrays is { Length: > 0 } uniArrays)
            {
                for (int a = 0; a < uniArrays.Length; a++)
                {
                    var arr = uniArrays[a];
                    var tmpl = arr.Element0Template.AsSpan();
                    int stride = arr.ElementStride;
                    for (int inst = 0; inst < instanceCount; inst++)
                    {
                        int elemOff = arr.BaseOffset + inst * stride;
                        if (elemOff + stride <= dest.Length)
                        {
                            tmpl.CopyTo(dest.Slice(elemOff, stride));
                        }
                    }
                }
            }

            if (cb.InstancedArrays is { Length: > 0 } dynArrays)
            {
                var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);
                var transformParams = new NumericsVector4(0f, 0f, 0f, isMirrored ? -1f : 1f);
                for (int a = 0; a < dynArrays.Length; a++)
                {
                    var arr = dynArrays[a];
                    int stride = arr.ElementStride;
                    bool copyTemplate = !arr.FullyOverwritten;
                    var tmpl = arr.Element0Template.AsSpan();
                    var fields = arr.DynamicFields;

                    for (int inst = 0; inst < instanceCount; inst++)
                    {
                        int elemOff = arr.BaseOffset + inst * stride;
                        if (elemOff + stride > dest.Length)
                        {
                            break;
                        }
                        if (copyTemplate)
                        {
                            tmpl.CopyTo(dest.Slice(elemOff, stride));
                        }

                        int itemIdx = indexMap.IsEmpty ? startIndex + inst : indexMap[startIndex + inst];
                        ref readonly var item = ref items[itemIdx];
                        ref var matCache = ref _instancedBatchMatrixScratch[inst];

                        for (int f = 0; f < fields.Length; f++)
                        {
                            var field = fields[f];
                            int fieldOff = elemOff + field.RelativeOffset;
                            switch (field.Kind)
                            {
                                case InstancedFieldKind.ObjectToWorld:
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in matCache.World);
                                    break;
                                case InstancedFieldKind.WorldToObject:
                                {
                                    var inv = ResolvePerDrawMatrix(PerDrawMatrixKind.WorldToObject, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in inv);
                                    break;
                                }
                                case InstancedFieldKind.ModelView:
                                {
                                    var mv = ResolvePerDrawMatrix(PerDrawMatrixKind.ModelView, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in mv);
                                    break;
                                }
                                case InstancedFieldKind.ModelViewProjection:
                                {
                                    var mvp = ResolvePerDrawMatrix(PerDrawMatrixKind.ModelViewProjection, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in mvp);
                                    break;
                                }
                                case InstancedFieldKind.InverseTransposeModelView:
                                {
                                    var itmv = ResolvePerDrawMatrix(PerDrawMatrixKind.InverseTransposeModelView, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in itmv);
                                    break;
                                }
                                case InstancedFieldKind.WorldTransformParams:
                                    WriteVectorRaw(dest, fieldOff, field.Columns, transformParams);
                                    break;
                                case InstancedFieldKind.RenderingLayer:
                                    WriteUInt32VectorRaw(dest, fieldOff, field.Columns, item.RenderingLayerMask);
                                    break;
                                case InstancedFieldKind.LightmapST:
                                {
                                    var st = item.LightmapScaleOffset;
                                    var lmSt = firstDrawCtx.Lightmap != null && !(st.X == 0f && st.Y == 0f)
                                        ? st
                                        : identitySt;
                                    WriteVectorRaw(dest, fieldOff, field.Columns, lmSt);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }

        private unsafe void PackInstancedStageToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledStage stage,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ReadOnlySpan<int> indexMap = default)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (!CanUseCbRingForInstancedBuffer(cb))
                {
                    continue;
                }

                int alignedLen = cb.HasInstancedDynamicArrays
                    ? ComputeInstancedBufferSliceBytes(cb, instanceCount)
                    : AlignCbRingSize(cb.BaseData!.Length);
                int offset = ringWriteOffset;
                ringWriteOffset += alignedLen;

                var dest = new Span<byte>((void*)(mappedBase + offset), alignedLen);
                PackInstancedBufferInto(dest, cb, items, startIndex, instanceCount, isMirrored,
                    view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);

                AppendChunkSlice(new CbRingSlice(offset, alignedLen));
                LastFrameCbRingSliceCount++;
            }
        }

        private void PackInstancedPassToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledPass instPass,
            bool includeFragment,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ReadOnlySpan<int> indexMap = default)
        {
            PopulateInstancedBatchMatrixCaches(items, startIndex, instanceCount, isMirrored, indexMap);
            if (instPass.Vertex.PerDrawBuffers.Length > 0)
            {
                PackInstancedStageToRing(mappedBase, ref ringWriteOffset, instPass.Vertex, items, startIndex, instanceCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);
            }
            if (includeFragment && instPass.Fragment.PerDrawBuffers.Length > 0)
            {
                PackInstancedStageToRing(mappedBase, ref ringWriteOffset, instPass.Fragment, items, startIndex, instanceCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);
            }
            if (instPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
            {
                PackInstancedStageToRing(mappedBase, ref ringWriteOffset, gs, items, startIndex, instanceCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);
            }
        }

        private void BindInstancedStagePerDrawBuffersFromRing(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref int sliceCursor,
            ref DrawMatrixCache firstCache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (CanUseCbRingForInstancedBuffer(cb))
                {
                    var slice = _chunkSlices[sliceCursor++];
                    _device.SetConstantBufferRange(kind, cb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
                    if (trackBindState && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11)
                    {
                        if (kind == ShaderPreviewProgramKind.Vertex && (uint)cb.Slot < 16u)
                        {
                            bindState.LastVsCbIds[cb.Slot] = -1;
                        }
                        else if (kind == ShaderPreviewProgramKind.Pixel && (uint)cb.Slot < 16u)
                        {
                            bindState.LastPsCbIds[cb.Slot] = -1;
                        }
                    }
                    continue;
                }

                UpdateSinglePerDrawBufferCore(cb, kind, ref firstCache, view, projection, rebindSlot, frameCtx, ref firstDrawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private void UpdateInstancedStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq,
            ReadOnlySpan<int> indexMap = default)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedBatchUpdates)
                {
                    int len = cb.HasInstancedDynamicArrays ? cb.InstancedAlignedSize : cb.BaseData!.Length;
                    _instancedFallbackPackScratch ??= new byte[CbRingMaxSliceBytes];
                    var dest = _instancedFallbackPackScratch.AsSpan(0, len);
                    PackInstancedBufferInto(dest, cb, items, startIndex, instanceCount, isMirrored,
                        view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);
                    _device.UpdateBuffer<byte>(cb.GpuBuffer, dest);
                    SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: rebindSlot);
                    continue;
                }

                UpdateSinglePerDrawBufferCore(cb, kind, ref _instancedBatchMatrixScratch[0], view, projection, rebindSlot, frameCtx, ref firstDrawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private int ResolveSpatialReflectionProbeIndex(in Scene3DShaderDraw draw)
        {
            if (draw.ReflectionProbeIndex >= 0 && draw.ReflectionProbeIndex < _reflectionProbes.Count)
            {
                return draw.ReflectionProbeIndex;
            }
            int count = _reflectionProbes.Count;
            if (count == 0)
            {
                return -1;
            }
            int bestIndex = -1;
            int bestImportance = int.MinValue;
            float bestDistSq = float.PositiveInfinity;
            var center = draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                ? draw.WorldCenterUnity
                : new NumericsVector3(draw.WorldUnity.M41, draw.WorldUnity.M42, draw.WorldUnity.M43);
            for (int i = 0; i < count; i++)
            {
                var probe = _reflectionProbes[i];
                var pad = new NumericsVector3(probe.BlendDistance);
                var min = probe.BoxMinUnity - pad;
                var max = probe.BoxMaxUnity + pad;
                if (center.X >= min.X && center.X <= max.X
                    && center.Y >= min.Y && center.Y <= max.Y
                    && center.Z >= min.Z && center.Z <= max.Z)
                {
                    float distSq = NumericsVector3.DistanceSquared(center, probe.WorldPositionUnity);
                    if (probe.Importance > bestImportance || (probe.Importance == bestImportance && distSq < bestDistSq))
                    {
                        bestImportance = probe.Importance;
                        bestDistSq = distSq;
                        bestIndex = i;
                    }
                }
            }
            return bestIndex;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanBatchRealColorItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            CompiledPass instPass,
            SceneFrameContext frameCtx)
        {
            if (candidate.IsFallbackPbr
                || candidate.MaterialKey != first.MaterialKey
                || candidate.MeshKey != first.MeshKey
                || first.HeightFog != null
                || candidate.HeightFog != null
                || IsMirroredTransform(candidate.WorldUnity) != firstIsMirrored)
            {
                return false;
            }
            if (instPass.UsesReceiveShadows && candidate.ReceiveShadows != first.ReceiveShadows)
            {
                return false;
            }
            if ((instPass.UsesPerDrawLightmap || instPass.HasPerInstanceLightmapST)
                && candidate.LightmapIndex != first.LightmapIndex
                && (_lightmaps.ContainsKey(first.LightmapIndex) || _lightmaps.ContainsKey(candidate.LightmapIndex)))
            {
                return false;
            }
            if (instPass.UsesPerDrawSpecCube)
            {
                if (candidate.ReflectionProbeIndex != first.ReflectionProbeIndex
                    || candidate.SecondaryReflectionProbeIndex != first.SecondaryReflectionProbeIndex
                    || MathF.Abs(candidate.ReflectionProbeBlendWeight - first.ReflectionProbeBlendWeight) > 1e-3f)
                {
                    return false;
                }
                if (first.ReflectionProbeIndex < 0 && _reflectionProbes.Count > 0)
                {
                    if (_reflectionProbes.Count > 1
                        || ResolveSpatialReflectionProbeIndex(in candidate) != ResolveSpatialReflectionProbeIndex(in first))
                    {
                        return false;
                    }
                }
            }
            if (instPass.RequiresSameRenderingLayer && candidate.RenderingLayerMask != first.RenderingLayerMask)
            {
                return false;
            }
            if (instPass.RequiresSameLightmapST
                && first.LightmapIndex >= 0
                && _lightmaps.ContainsKey(first.LightmapIndex)
                && candidate.LightmapScaleOffset != first.LightmapScaleOffset)
            {
                return false;
            }
            if (instPass.HasScalarUrpLightIndices && frameCtx.PackedAdditionalLinear.Count > 0)
            {
                var liFirst = ResolveUrpLightIndicesForBatch(in first, frameCtx);
                var liCand = ResolveUrpLightIndicesForBatch(in candidate, frameCtx);
                if (liFirst.LightData != liCand.LightData
                    || liFirst.LightIndices0 != liCand.LightIndices0
                    || liFirst.LightIndices1 != liCand.LightIndices1)
                {
                    return false;
                }
            }
            if (instPass.HasScalarBuiltInVertexLights && frameCtx.HasDynamicAdditionalLights)
            {
                var addLights = frameCtx.SceneLighting?.AdditionalLights;
                var cFirst = first.WorldBoundsExtentUnity != default || first.WorldCenterUnity != default
                    ? first.WorldCenterUnity
                    : new NumericsVector3(first.WorldUnity.M41, first.WorldUnity.M42, first.WorldUnity.M43);
                var cCand = candidate.WorldBoundsExtentUnity != default || candidate.WorldCenterUnity != default
                    ? candidate.WorldCenterUnity
                    : new NumericsVector3(candidate.WorldUnity.M41, candidate.WorldUnity.M42, candidate.WorldUnity.M43);
                var vlFirst = BuiltInRenderPipelineProvider.PackVertexLights(addLights, cFirst, linearColorSpace: true);
                var vlCand = BuiltInRenderPipelineProvider.PackVertexLights(addLights, cCand, linearColorSpace: true);
                if (vlFirst != vlCand)
                {
                    return false;
                }
            }
            return true;
        }

        private CachedPerObjectLightIndices ResolveUrpLightIndicesForBatch(in Scene3DShaderDraw draw, SceneFrameContext frameCtx)
        {
            var center = draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                ? draw.WorldCenterUnity
                : new NumericsVector3(draw.WorldUnity.M41, draw.WorldUnity.M42, draw.WorldUnity.M43);
            if (_perObjectLightIndicesCache.TryGetValue(draw.ItemIndex, out var cached)
                && cached.WorldCenterLH == center)
            {
                return cached;
            }

            UrpRenderPipelineProvider.ComputePerObjectLightIndices(
                frameCtx.PackedAdditionalLinear,
                center,
                out var lightData,
                out var lightIndices0,
                out var lightIndices1);
            var entry = new CachedPerObjectLightIndices(center, lightData, lightIndices0, lightIndices1);
            _perObjectLightIndicesCache[draw.ItemIndex] = entry;
            return entry;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanBatchRealDepthItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            CompiledPass instPass)
        {
            if (candidate.IsFallbackPbr
                || candidate.MaterialKey != first.MaterialKey
                || candidate.MeshKey != first.MeshKey
                || first.HeightFog != null
                || candidate.HeightFog != null
                || IsMirroredTransform(candidate.WorldUnity) != firstIsMirrored)
            {
                return false;
            }
            if (instPass.RequiresSameRenderingLayer && candidate.RenderingLayerMask != first.RenderingLayerMask)
            {
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanBatchRealShadowItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            bool firstTwoSided)
        {
            return !candidate.IsFallbackPbr
                && candidate.MaterialKey == first.MaterialKey
                && candidate.MeshKey == first.MeshKey
                && (candidate.CastShadows == Renderer.ShadowCastingModeTwoSided) == firstTwoSided
                && IsMirroredTransform(candidate.WorldUnity) == firstIsMirrored;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanBatchFallbackPbrItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored)
        {
            if (!candidate.IsFallbackPbr
                || candidate.MaterialKey != first.MaterialKey
                || candidate.MeshKey != first.MeshKey
                || candidate.ReceiveShadows != first.ReceiveShadows
                || candidate.LightmapIndex != first.LightmapIndex
                || candidate.ReflectionProbeIndex != first.ReflectionProbeIndex
                || first.HeightFog != null
                || candidate.HeightFog != null
                || IsMirroredTransform(candidate.WorldUnity) != firstIsMirrored)
            {
                return false;
            }
            if (first.ReflectionProbeIndex < 0 && _reflectionProbes.Count > 0
                && ResolveSpatialReflectionProbeIndex(in candidate) != ResolveSpatialReflectionProbeIndex(in first))
            {
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanBatchFallbackShadowItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            bool firstTwoSided)
        {
            return candidate.IsFallbackPbr == first.IsFallbackPbr
                && candidate.MaterialKey == first.MaterialKey
                && candidate.MeshKey == first.MeshKey
                && (candidate.CastShadows == Renderer.ShadowCastingModeTwoSided) == firstTwoSided
                && IsMirroredTransform(candidate.WorldUnity) == firstIsMirrored;
        }

        private static bool TryGetBatchableInstancedColorInfo(
            SceneMaterial material,
            out int maxBatchInstances)
        {
            maxBatchInstances = 0;
            if (material.Passes.Length == 0 || material.Transparent || material.IsHdrpMeshDecal || material.IsHdrpDistortionOnly)
            {
                return false;
            }
            int limit = 511;
            for (int i = 0; i < material.Passes.Length; i++)
            {
                var inst = material.Passes[i].InstancedPass;
                if (inst == null || inst.MaxBatchInstances < 2)
                {
                    return false;
                }
                if (inst.MaxBatchInstances < limit)
                {
                    limit = inst.MaxBatchInstances;
                }
            }
            maxBatchInstances = limit;
            return limit >= 2;
        }

        private bool CanBatchAllMaterialPasses(
            SceneMaterial material,
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            SceneFrameContext frameCtx)
        {
            for (int i = 0; i < material.Passes.Length; i++)
            {
                if (!CanBatchRealColorItems(in first, in candidate, firstIsMirrored, material.Passes[i].InstancedPass!, frameCtx))
                {
                    return false;
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AppendChunkSlice(CbRingSlice slice)
        {
            if (_chunkSliceCount >= _chunkSlices.Length)
            {
                Array.Resize(ref _chunkSlices, _chunkSlices.Length * 2);
            }
            _chunkSlices[_chunkSliceCount++] = slice;
        }

        private nint BeginCbRingChunkMap(int maxNeededBytes, out int startOffset)
        {
            bool noOverwrite = _cbRingOffset > 0
                && _cbRingOffset + maxNeededBytes <= _cbRingCapacity
                && _device.Capabilities.SupportsMapNoOverwriteCb;
            if (!noOverwrite)
            {
                _cbRingOffset = 0;
            }
            startOffset = _cbRingOffset;
            LastFrameCbRingMapCount++;
            return _device.MapDynamicBuffer(_cbRingBuffer, noOverwrite);
        }

        private void EnsureStagePerDrawBaseDataFresh(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            IReadOnlySet<string>? captures)
        {
            var perDraw = stage.PerDrawBuffers;
            if (perDraw.Length == 0)
            {
                return;
            }
            var activeCaptures = captures ?? NoCapturedTextures;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays)
                {
                    if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                    {
                        RefreshInstancedDynamicBufferBaseData(cb, scene, compiledPass, unusedVertexParameter,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameId, frameCtx);
                    }
                    continue;
                }
                if (!CanUseCbRingForInstancedBuffer(cb))
                {
                    continue;
                }
                if (cb.SharedPerDraw is { } sharedPerDraw)
                {
                    if (sharedPerDraw.NeedsFrameRefresh && sharedPerDraw.BaseLastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrameCore(sharedPerDraw.BaseData,
                            sharedPerDraw.MergedBuffer, sharedPerDraw.MergedUnifiedBindBuffer, sharedPerDraw.MergedFramePatches,
                            scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter: null);
                        sharedPerDraw.BaseLastUpdatedFrameId = frameId;
                    }
                }
                else if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                {
                    PackConstantBufferForFrame(cb.BaseData!, cb, scene, compiledPass.FrameDraw,
                        view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                    if (cb.HasUniformInstancedArrays)
                    {
                        ReplicateUniformInstancedArrays(cb.BaseData!, cb.UniformInstancedArrays!);
                    }
                    cb.LastUpdatedFrameId = frameId;
                }
            }
        }

        private void EnsurePassPerDrawBaseDataFresh(
            SceneMaterial material,
            CompiledPass compiledPass,
            bool includeFragment,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx)
        {
            EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Vertex, compiledPass.Gpu.UnusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            if (includeFragment)
            {
                EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Fragment, null,
                    view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            }
            if (compiledPass.Geometry != null)
            {
                EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Geometry, null,
                    view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            }
            if (compiledPass.Hull != null)
            {
                EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Hull, null,
                    view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            }
            if (compiledPass.Domain != null)
            {
                EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Domain, null,
                    view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            }
        }

        private int MeasureStageCbRingBytes(CompiledStage stage)
        {
            var perDraw = stage.PerDrawBuffers;
            int total = 0;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (CanUseCbRingForBuffer(cb))
                {
                    total += AlignCbRingSize(cb.BaseData!.Length);
                }
            }
            return total;
        }

        private int MeasurePassCbRingBytes(CompiledPass compiledPass, bool includeFragment)
        {
            int total = MeasureStageCbRingBytes(compiledPass.Vertex);
            if (includeFragment)
            {
                total += MeasureStageCbRingBytes(compiledPass.Fragment);
            }
            if (compiledPass.Geometry != null) total += MeasureStageCbRingBytes(compiledPass.Geometry);
            if (compiledPass.Hull != null) total += MeasureStageCbRingBytes(compiledPass.Hull);
            if (compiledPass.Domain != null) total += MeasureStageCbRingBytes(compiledPass.Domain);
            return total;
        }

        private unsafe void PackStagePerDrawBuffersToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledStage stage,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref int seenSharedCount)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (!CanUseCbRingForBuffer(cb))
                {
                    continue;
                }

                if (cb.SharedPerDraw is { } sharedPerDraw)
                {
                    int existingIdx = -1;
                    for (int s = 0; s < seenSharedCount; s++)
                    {
                        if (ReferenceEquals(_packSeenShared[s], sharedPerDraw))
                        {
                            existingIdx = s;
                            break;
                        }
                    }
                    if (existingIdx >= 0)
                    {
                        AppendChunkSlice(_packSeenSlices[existingIdx]);
                        continue;
                    }

                    int rawLen = sharedPerDraw.BaseData.Length;
                    int alignedLen = AlignCbRingSize(rawLen);
                    int offset = ringWriteOffset;
                    ringWriteOffset += alignedLen;

                    var spDest = new Span<byte>((void*)(mappedBase + offset), rawLen);
                    sharedPerDraw.BaseData.AsSpan().CopyTo(spDest);

                    if (sharedPerDraw.MergedPerDrawMatrices is { Length: > 0 } spMatrixSlots)
                    {
                        for (int s = 0; s < spMatrixSlots.Length; s++)
                        {
                            var slot = spMatrixSlots[s];
                            NumericsMatrix4x4 matrix = slot.Kind switch
                            {
                                PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                                PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                                _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                            };
                            WriteMatrixInto(spDest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                        }
                    }

                    if (sharedPerDraw.MergedPerDrawVectors is { Length: > 0 } spVectorSlots)
                    {
                        for (int s = 0; s < spVectorSlots.Length; s++)
                        {
                            PatchPerDrawVector(spDest, in spVectorSlots[s], in cache, frameCtx, ref drawCtx, isLinear);
                        }
                    }

                    var slice = new CbRingSlice(offset, alignedLen);
                    AppendChunkSlice(slice);
                    LastFrameCbRingSliceCount++;
                    if (seenSharedCount < _packSeenShared.Length)
                    {
                        _packSeenShared[seenSharedCount] = sharedPerDraw;
                        _packSeenSlices[seenSharedCount] = slice;
                        seenSharedCount++;
                    }
                    continue;
                }

                int privRawLen = cb.BaseData!.Length;
                int privAlignedLen = AlignCbRingSize(privRawLen);
                int privOffset = ringWriteOffset;
                ringWriteOffset += privAlignedLen;

                var dest = new Span<byte>((void*)(mappedBase + privOffset), privRawLen);
                cb.BaseData.AsSpan().CopyTo(dest);

                if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
                {
                    for (int s = 0; s < matrixSlots.Length; s++)
                    {
                        var slot = matrixSlots[s];
                        NumericsMatrix4x4 matrix = slot.Kind switch
                        {
                            PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                            PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                            _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                        };
                        WriteMatrixInto(dest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                    }
                }

                if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
                {
                    for (int s = 0; s < vectorSlots.Length; s++)
                    {
                        PatchPerDrawVector(dest, in vectorSlots[s], in cache, frameCtx, ref drawCtx, isLinear);
                    }
                }

                AppendChunkSlice(new CbRingSlice(privOffset, privAlignedLen));
                LastFrameCbRingSliceCount++;
            }
        }

        private void PackPassPerDrawToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledPass compiledPass,
            bool includeFragment,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref int seenSharedCount)
        {
            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, compiledPass.Vertex,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
            if (includeFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, compiledPass.Fragment,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, gs,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, hs,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, ds,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
        }

        private void BindStagePerDrawBuffersFromRing(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref int sliceCursor,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (CanUseCbRingForBuffer(cb))
                {
                    var slice = _chunkSlices[sliceCursor++];
                    _device.SetConstantBufferRange(kind, cb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
                    if (trackBindState && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11)
                    {
                        if (kind == ShaderPreviewProgramKind.Vertex && (uint)cb.Slot < 16u)
                        {
                            bindState.LastVsCbIds[cb.Slot] = -1;
                        }
                        else if (kind == ShaderPreviewProgramKind.Pixel && (uint)cb.Slot < 16u)
                        {
                            bindState.LastPsCbIds[cb.Slot] = -1;
                        }
                    }
                    continue;
                }

                UpdateSinglePerDrawBufferCore(cb, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private unsafe CbRingSlice PackStructToRing<T>(nint mappedBase, ref int ringWriteOffset, in T value) where T : unmanaged
        {
            int rawLen = Unsafe.SizeOf<T>();
            int alignedLen = AlignCbRingSize(rawLen);
            int offset = ringWriteOffset;
            ringWriteOffset += alignedLen;
            Unsafe.WriteUnaligned((void*)(mappedBase + offset), value);
            var slice = new CbRingSlice(offset, alignedLen);
            LastFrameCbRingSliceCount++;
            return slice;
        }

        private void EnsureDefaultVertexStreamBuffer()
        {
            if (!_defaultVertexStreamBuffer.IsValid)
            {
                _defaultVertexStreamBuffer = ShaderPreviewRenderer.CreateDefaultVertexStreamBuffer(_device);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static PreviewVertexLayoutKind ResolveMeshVertexLayout(in SceneMesh mesh, bool depthOrShadowPass, bool canUseSplitDepth20)
        {
            if (mesh.MonolithicVertices.IsValid)
            {
                return PreviewVertexLayoutKind.Monolithic240;
            }
            if (depthOrShadowPass && canUseSplitDepth20 && !mesh.HasUv0Zw)
            {
                return PreviewVertexLayoutKind.SplitDepth20;
            }
            return mesh.IsExtended ? PreviewVertexLayoutKind.SplitExtended240 : PreviewVertexLayoutKind.SplitCompact64;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ResolveDrawStartIndex(in SceneMesh mesh) =>
            _deviceSupportsIndexBufferOffset ? 0 : mesh.StartIndex;

        internal static bool CanPackIndices16(ReadOnlySpan<uint> indices, int vertexCount)
        {
            if (vertexCount <= 0 || vertexCount > 65535)
            {
                return false;
            }
            for (int i = 0; i < indices.Length; i++)
            {
                if (indices[i] >= 65535u)
                {
                    return false;
                }
            }
            return true;
        }

        private GpuBufferHandle CreateIndexBuffer(ReadOnlySpan<uint> indices, int vertexCount, out bool isIndex16)
        {
            if (UsesIndex16Buffers && CanPackIndices16(indices, vertexCount))
            {
                // Keep pooled scratch strictly below the 85 KB LOH threshold so large shared IBs never pin TLS pool buckets.
                const int MaxPooledIndex16Length = 32768;
                ushort[]? rented = indices.Length <= MaxPooledIndex16Length
                    ? ArrayPool<ushort>.Shared.Rent(indices.Length)
                    : null;
                var packed = rented ?? new ushort[indices.Length];
                try
                {
                    for (int i = 0; i < indices.Length; i++)
                    {
                        packed[i] = (ushort)indices[i];
                    }
                    isIndex16 = true;
                    return _device.CreateBuffer<ushort>(packed.AsSpan(0, indices.Length), PreviewBufferKind.Index16);
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<ushort>.Shared.Return(rented);
                    }
                }
            }

            isIndex16 = false;
            return _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
        }

        private void BindMeshGeometry(
            in SceneMesh mesh,
            PreviewVertexLayoutKind layout,
            PreviewPrimitiveTopology topology,
            ref PassBindState bindState)
        {
            var primaryVb = layout == PreviewVertexLayoutKind.Monolithic240 ? mesh.MonolithicVertices : mesh.Stream0;
            int indexByteOffset = _deviceSupportsIndexBufferOffset ? mesh.IndexByteOffset : 0;
            if (bindState.HasVertexBinding
                && bindState.LastVertexBuffer == primaryVb
                && bindState.LastIndexBuffer == mesh.Indices
                && bindState.LastIndexByteOffset == indexByteOffset
                && bindState.LastVertexLayout == layout
                && bindState.LastTopology == topology)
            {
                return;
            }

            if (layout == PreviewVertexLayoutKind.Monolithic240)
            {
                if (indexByteOffset == 0)
                {
                    _device.SetGeometry(mesh.MonolithicVertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
                }
                else
                {
                    _device.SetGeometry(mesh.MonolithicVertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology, indexByteOffset);
                }
            }
            else
            {
                EnsureDefaultVertexStreamBuffer();
                if (layout == PreviewVertexLayoutKind.SplitDepth20)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
                }
                else if (layout == PreviewVertexLayoutKind.SplitCompact64)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
                }
                else
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(mesh.Stream2, ShaderPreviewRenderer.ExtendedVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
                }
                _device.SetTopology(topology);
            }

            bindState.HasVertexBinding = true;
            bindState.LastVertexBuffer = primaryVb;
            bindState.LastIndexBuffer = mesh.Indices;
            bindState.LastIndexByteOffset = indexByteOffset;
            bindState.LastVertexLayout = layout;
            bindState.LastTopology = topology;
        }

        private SceneMesh CreateSceneMesh(ShaderPreviewRenderer.Vertex[] vertices, uint[] indices, NumericsVector3 min, NumericsVector3 max)
        {
            if (UsesSplitVertexStreams)
            {
                ShaderPreviewRenderer.PackSplitStreams(vertices, out var stream0, out var stream1, out var stream2, out bool isExtended);
                bool hasUv0Zw = false;
                if (isExtended)
                {
                    for (int i = 0; i < vertices.Length; i++)
                    {
                        var uv = vertices[i].Uv;
                        if (uv.Z != 0f || uv.W != 0f)
                        {
                            hasUv0Zw = true;
                            break;
                        }
                    }
                }
                var vb0 = _device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0, PreviewBufferKind.Vertex);
                var vb1 = _device.CreateBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1, PreviewBufferKind.Vertex);
                var vb2 = isExtended && stream2 != null
                    ? _device.CreateBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2, PreviewBufferKind.Vertex)
                    : default;
                var ib = CreateIndexBuffer(indices, stream0.Length, out bool isIndex16);
                return new SceneMesh(vb0, vb1, vb2, default, isExtended, hasUv0Zw, ib, indices.Length, min, max, StartIndex: 0, IsIndex16: isIndex16);
            }

            var monoIb = CreateIndexBuffer(indices, vertices.Length, out bool monoIsIndex16);
            return new SceneMesh(
                Stream0: default,
                Stream1: default,
                Stream2: default,
                MonolithicVertices: _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex),
                IsExtended: false,
                HasUv0Zw: false,
                Indices: monoIb,
                Count: indices.Length,
                LocalMin: min,
                LocalMax: max,
                StartIndex: 0,
                IsIndex16: monoIsIndex16);
        }

        private void ReleaseSceneMesh(in SceneMesh mesh)
        {
            if (mesh.SharedBuffers is { } shared)
            {
                if (mesh.Indices.IsValid && mesh.Indices != shared.SharedIndices)
                {
                    ReleaseBuffer(mesh.Indices);
                }
                if (shared.ReleaseRef())
                {
                    ReleaseBuffer(shared.Stream0);
                    ReleaseBuffer(shared.Stream1);
                    ReleaseBuffer(shared.Stream2);
                    ReleaseBuffer(shared.MonolithicVertices);
                    ReleaseBuffer(shared.SharedIndices);
                }
                return;
            }

            ReleaseBuffer(mesh.Stream0);
            ReleaseBuffer(mesh.Stream1);
            ReleaseBuffer(mesh.Stream2);
            ReleaseBuffer(mesh.MonolithicVertices);
            ReleaseBuffer(mesh.Indices);
        }

        public long DeviceAdapterLuid => _device is D3D11PreviewDevice d3d11 ? d3d11.AdapterLuid : 0L;

        public int MaterialCount => _materialCount;

        public int MeshCount => _meshCount;

        public int CachedTextureCount => _sharedTextures.Count;

        public int CachedPipelineCount => _pipelines.Count;

        internal int SharedPerFrameBufferCount => _sharedPerFrameBuffers.Count;

        internal int SharedPerDrawBaseCount => _sharedPerDrawBuffers.Values.Sum(static list => list.Count);

        internal int SharedShadowLayerGroupCount => _sharedShadowLayerGroups.Count;

        internal int SharedFrameValuesCacheCount => _sharedFrameValues.Count;

        internal int TotalOwnedMaterialConstantBufferCount
        {
            get
            {
                int total = 0;
                for (int s = 0; s < _materialSlotHighWater; s++)
                {
                    if (_denseMaterials[s] is { } mat)
                    {
                        total += mat.OwnedConstantBuffers.Count;
                    }
                }
                return total;
            }
        }

        public bool HasMaterial(int key) => TryGetMaterialSlot(key, out _);

        public bool HasMesh(int key) => TryGetMeshSlot(key, out _);

        internal bool UsesProbeRotation(int key) => TryGetMaterial(key, out var mat) && mat.UsesProbeRotation;

        internal bool IsMaterialTransparent(int key) => TryGetMaterial(key, out var mat) && mat.Transparent;

        private int GetDrawRenderQueue(in Scene3DShaderDraw draw)
        {
            if (draw.HeightFog != null) return draw.HeightFog.RenderQueue;
            if (draw.IsFallbackPbr)
            {
                return TryGetFallbackMaterial(draw.MaterialKey, out var fb) ? fb.RenderQueue : 3000;
            }
            return TryGetMaterial(draw.MaterialKey, out var mat) ? mat.Scene.RenderQueue : 3000;
        }

        public void AddMaterial(int key, ShaderPreviewScene scene)
        {
            ArgumentNullException.ThrowIfNull(scene);
            ObjectDisposedException.ThrowIf(_disposed, this);

            bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            if ((scene.CameraTextures.Count != 0 && !isSrp) || scene.ImageEffect != null || scene.StereoLayout != null
                || scene.DepthBlitSamples != 0 || scene.NoiseSettings != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                throw new NotSupportedException("the shader needs camera or post-processing inputs");
            }

            if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane
                or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
                or ShaderPreviewGeometry.Skybox))
            {
                throw new NotSupportedException($"the shader draws {scene.Geometry} geometry");
            }

            if (!TryExtractSceneDraws(scene, out var draws, out var grabTextures, out bool isDeferredGBuffer, out string extractReason))
            {
                throw new NotSupportedException(extractReason);
            }

            bool isLinear = isSrp || scene.LinearColorSpace;
            // Terrain paints extra layers additively over a surface that already wrote depth.
            bool blendedSurface = draws.Any(static d => !d.IsTerrainLayerAddPass && HasColorBlending(d.Pass.State));
            bool transparent = !isDeferredGBuffer && (blendedSurface || (isSrp ? scene.RenderQueue > 2500 : grabTextures.Count > 0));
            var sharedFrameValues = GetOrCreateSharedFrameValues(isLinear, scene.CameraTextures, grabTextures);
            var frameValues = sharedFrameValues.Values;
            _probeFrameValuesScratch.Clear();
            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
            var ownedConstantBuffers = new List<GpuBufferHandle>();
            var compiledPasses = new CompiledPass[draws.Count];
            var materialTextures = new Dictionary<string, ShaderPreviewRenderer.GpuTexture>(StringComparer.Ordinal);
            bool usesScreenSpaceShadow = false;
            CompiledPass? hdrpDepthPass = null;
            CompiledPass? hdrpDecalBufferDepthPass = null;
            CompiledPass? hdrpDecalEmissivePass = null;
            CompiledPass? hdrpDistortionPass = null;
            CompiledPass? urpDepthNormalsPass = null;
            bool urpDepthNormalsWritesRenderingLayers = false;
            CompiledPass? urpDecalEmissivePass = null;
            CompiledPass? shadowCasterPass = null;
            Dictionary<string, NumericsVector4>? shadowCasterFrameValues = null;
            CompiledPass? forwardAddPass = null;
            PreviewTextureFormat[]? targetFormats;
            if (isDeferredGBuffer)
            {
                targetFormats = scene.HdrpSettings is { LightLayers: true } ? HdrpLightLayerFormats : SceneGBufferFormats;
            }
            else if (scene.IsHdrpDistortionOnly)
            {
                targetFormats = HdrpDistortionFormats;
            }
            else if (scene.PipelineKind == RenderPipelineKind.Urp
                && (draws[0].Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("UniversalDecalDBufferProjector", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("UniversalDecalDBufferMesh", StringComparison.OrdinalIgnoreCase)))
            {
                int surfaceData = scene.UrpSettings?.DBufferSurfaceData ?? -1;
                if (surfaceData < 0)
                {
                    if (draws[0].Pass.Keywords.Contains("_DBUFFER_MRT3", StringComparer.Ordinal)) surfaceData = 2;
                    else if (draws[0].Pass.Keywords.Contains("_DBUFFER_MRT2", StringComparer.Ordinal)) surfaceData = 1;
                    else if (draws[0].Pass.State.ColorTargetBlends is { Count: >= 3 }) surfaceData = 2;
                    else if (draws[0].Pass.State.ColorTargetBlends is { Count: 2 }) surfaceData = 1;
                    else surfaceData = 0;
                }
                targetFormats = surfaceData switch
                {
                    2 => UrpDBuffer3Formats,
                    1 => UrpDBuffer2Formats,
                    _ => UrpDBuffer1Formats
                };
            }
            else if (draws[0].Pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                || draws[0].Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase))
            {
                targetFormats = scene.HdrpSettings is { DecalBufferCount: 3 or 4 } hdrp
                    ? DecalFormats(hdrp)
                    : draws[0].Pass.State.ColorTargetBlends?.Count == 3 ? Decal3 : Decal4;
            }
            else
            {
                targetFormats = null;
            }

            try
            {
                using (_device.EnterContextScope())
                {
                    for (int drawIndex = 0; drawIndex < draws.Count; drawIndex++)
                        compiledPasses[drawIndex] = CompileCameraPass(draws[drawIndex], depthOnly: false);
                    if (scene.IsHdrpDistortionOnly)
                    {
                        hdrpDistortionPass = compiledPasses[0];
                    }
                    else if (scene.HdrpDistortionDraw is { } distortionDraw)
                    {
                        try
                        {
                            hdrpDistortionPass = CompileCameraPass(distortionDraw, depthOnly: false, targetFormatsOverride: HdrpDistortionFormats);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDistortionPass = null;
                        }
                    }
                    if (scene.HdrpDepthDraw is { } depthDraw)
                        hdrpDepthPass = CompileCameraPass(depthDraw, depthOnly: true);
                    if (scene.HdrpDecalBufferDepthDraw is { } decalDepthDraw)
                    {
                        try
                        {
                            hdrpDecalBufferDepthPass = CompileCameraPass(decalDepthDraw, depthOnly: false, targetFormatsOverride: HdrpDecalPrepassFormats, forceColorWriteMask: true);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDecalBufferDepthPass = null;
                        }
                    }
                    if (scene.HdrpDecalEmissiveDraw is { } decalEmissiveDraw)
                    {
                        try
                        {
                            hdrpDecalEmissivePass = CompileCameraPass(decalEmissiveDraw, depthOnly: false, targetFormatsOverride: null, clearTargetFormats: true);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDecalEmissivePass = null;
                        }
                    }
                    if (scene.UrpDepthNormalsDraw is { } urpDepthNormalsDraw)
                    {
                        try
                        {
                            urpDepthNormalsWritesRenderingLayers =
                                urpDepthNormalsDraw.Pass.Keywords.Contains("_WRITE_RENDERING_LAYERS", StringComparer.Ordinal)
                                || scene.UrpSettings is { DecalLayers: true };
                            var dnFormats = urpDepthNormalsWritesRenderingLayers
                                ? UrpDepthNormalsWithLayersFormats
                                : UrpDepthNormalsFormats;
                            urpDepthNormalsPass = CompileCameraPass(urpDepthNormalsDraw, depthOnly: false, targetFormatsOverride: dnFormats);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            urpDepthNormalsPass = null;
                            urpDepthNormalsWritesRenderingLayers = false;
                        }
                    }
                    if (scene.UrpDecalEmissiveDraw is { } urpDecalEmissiveDraw)
                    {
                        try
                        {
                            urpDecalEmissivePass = CompileCameraPass(urpDecalEmissiveDraw, depthOnly: false, targetFormatsOverride: null, clearTargetFormats: true);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            urpDecalEmissivePass = null;
                        }
                    }

                    CompiledPass CompileCameraPass(ShaderPreviewDraw draw, bool depthOnly, PreviewTextureFormat[]? targetFormatsOverride = null, bool forceColorWriteMask = false, bool clearTargetFormats = false)
                    {
                        if ((!isDeferredGBuffer && draw.Output != null) || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                            || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                            || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0)
                        {
                            throw new NotSupportedException($"pass '{draw.Pass.PassName}' needs a special preview setup");
                        }

                        if (HasUnsupportedScenePassVariant(draw.Pass, out string variantReason))
                        {
                            throw new NotSupportedException(variantReason);
                        }

                        if (!isSrp && draw.Pass.Keywords.Contains("SHADOWS_SCREEN", StringComparer.Ordinal))
                        {
                            usesScreenSpaceShadow = true;
                        }
                        else if (isSrp && draw.Pass.Keywords.Contains("_MAIN_LIGHT_SHADOWS_SCREEN", StringComparer.Ordinal))
                        {
                            usesScreenSpaceShadow = true;
                        }

                        bool isForwardBase = draw.Pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase);
                        var effectiveFormats = clearTargetFormats ? null : (targetFormatsOverride != null || forceColorWriteMask ? targetFormatsOverride : targetFormats);
                        if (forceColorWriteMask && draw.Pass.State.ColorMask == 0)
                        {
                            draw = draw with { Pass = draw.Pass with { State = draw.Pass.State with { ColorMask = 15, Blend = false } } };
                        }
                        var gpu = depthOnly ? GetDepthPassMeta(draw.Pass) : GetPass(draw.Pass, effectiveFormats);
                        Dictionary<string, NumericsVector4>? ownValuesTarget = null;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues = frameValues;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveProbeValues = _probeFrameValuesScratch;
                        if (draw.Values is { Count: > 0 } ownValues)
                        {
                            ownValuesTarget = new Dictionary<string, NumericsVector4>(_probeFrameValuesScratch, StringComparer.Ordinal);
                            foreach (var (vName, vVal) in ownValues)
                            {
                                ownValuesTarget[vName] = vVal;
                            }
                            effectiveFrameValues = ownValuesTarget;
                            effectiveProbeValues = ownValuesTarget;
                        }

                        var frameDraw = draw with { Values = effectiveFrameValues };
                        var probeDraw = draw with { Values = effectiveProbeValues, Matrices = IdentityObjectMatrices };

                        var compiledVertex = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Vertex,
                            gpu.UnusedVertexParameter,
                            gpu.VertexStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase,
                            grabTextures: grabTextures,
                            stageKind: ShaderPreviewProgramKind.Vertex,
                            passDomain: PerFramePassDomain.MainCamera,
                            isLinear: isLinear);
                        var compiledFragment = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Fragment,
                            unusedVertexParameter: null,
                            gpu.FragmentStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase,
                            grabTextures: grabTextures,
                            stageKind: ShaderPreviewProgramKind.Pixel,
                            passDomain: PerFramePassDomain.MainCamera,
                            isLinear: isLinear);
                        var compiledGeometry = draw.Pass.Geometry != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Geometry, null, gpu.GeometryStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;
                        var compiledHull = draw.Pass.Hull != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Hull, null, gpu.HullStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;
                        var compiledDomain = draw.Pass.Domain != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Domain, null, gpu.DomainStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;

                        var mainPass = new CompiledPass(
                            draw,
                            frameDraw,
                            ownValuesTarget,
                            gpu,
                            compiledVertex,
                            compiledFragment,
                            compiledGeometry,
                            compiledHull,
                            compiledDomain);

                        if (!transparent
                            && !scene.IsHdrpDistortionOnly
                            && targetFormatsOverride != HdrpDistortionFormats
                            && draw.InstancedPass is { } rawInstPass
                            && !HasUnsupportedScenePassVariant(rawInstPass, out _))
                        {
                            var instPassToCompile = forceColorWriteMask && rawInstPass.State.ColorMask == 0
                                ? rawInstPass with { State = rawInstPass.State with { ColorMask = 15, Blend = false } }
                                : rawInstPass;
                            mainPass.InstancedPass = TryCompileInstancedCompanionPass(
                                scene,
                                draw,
                                instPassToCompile,
                                ownValuesTarget,
                                effectiveFrameValues,
                                effectiveProbeValues,
                                materialTextures,
                                ownedConstantBuffers,
                                isSrp,
                                isForwardBase,
                                isForwardAdd: false,
                                isLinear,
                                depthOnly,
                                effectiveFormats,
                                grabTextures,
                                PerFramePassDomain.MainCamera);
                        }

                        return mainPass;
                    }

                    // Optional real ShadowCasterDraw pass compilation (best-effort; falls back to built-in ShadowCaster if unsupported).
                    if (scene.ShadowCasterDraw is { } rawShadowDraw
                        && !HasUnsupportedScenePassVariant(rawShadowDraw.Pass, out _))
                    {
                        var shadowCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, Array.Empty<string>(), isLinear, ShadowMapSize, ShadowMapSize, 0.5f, 1000f, sceneLighting: null);
                            var scFrameValues = scene.PipelineKind == RenderPipelineKind.Hdrp
                                ? _sharedHdrpShadowCasterFrameValues
                                : _sharedShadowCasterFrameValues;
                            var shadowFrameDraw = rawShadowDraw with { Values = scFrameValues };
                            var shadowProbeDraw = rawShadowDraw with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var shadowGpu = GetDepthPassMeta(rawShadowDraw.Pass);
                            var sv = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Vertex,
                                shadowGpu.UnusedVertexParameter, shadowGpu.VertexStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sf = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Fragment,
                                null, shadowGpu.FragmentStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sg = rawShadowDraw.Pass.Geometry != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Geometry, null, shadowGpu.GeometryStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sh = rawShadowDraw.Pass.Hull != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Hull, null, shadowGpu.HullStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sd = rawShadowDraw.Pass.Domain != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Domain, null, shadowGpu.DomainStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            shadowCasterPass = new CompiledPass(rawShadowDraw, shadowFrameDraw, null, shadowGpu, sv, sf, sg, sh, sd);
                            if (rawShadowDraw.InstancedPass is { } rawInstShadow
                                && !HasUnsupportedScenePassVariant(rawInstShadow, out _))
                            {
                                shadowCasterPass.InstancedPass = TryCompileInstancedCompanionPass(
                                    scene,
                                    rawShadowDraw,
                                    rawInstShadow,
                                    ownValuesTarget: null,
                                    scFrameValues,
                                    _probeFrameValuesScratch,
                                    materialTextures,
                                    shadowCbs,
                                    isSrp,
                                    isForwardBase: false,
                                    isForwardAdd: false,
                                    isLinear,
                                    depthOnly: true,
                                    effectiveFormats: null,
                                    grabTextures: null,
                                    PerFramePassDomain.ShadowCaster);
                            }
                            shadowCasterFrameValues = scFrameValues;
                            ownedConstantBuffers.AddRange(shadowCbs);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            foreach (var cb in shadowCbs) ReleaseBuffer(cb);
                            shadowCasterPass = null;
                            shadowCasterFrameValues = null;
                        }
                    }

                    // Optional Built-in ForwardAddDraw pass compilation (best-effort for up to 4 nearest punctual lights).
                    if (!isSrp && scene.ForwardAddDraw is { } rawAddDraw
                        && !HasUnsupportedScenePassVariant(rawAddDraw.Pass, out _))
                    {
                        var addCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
                            var addFrameDraw = rawAddDraw with { Values = frameValues };
                            var addProbeDraw = rawAddDraw with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var addGpu = GetPass(rawAddDraw.Pass);
                            var av = CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Vertex,
                                addGpu.UnusedVertexParameter, addGpu.VertexStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                            var af = CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Fragment,
                                null, addGpu.FragmentStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                            var ag = rawAddDraw.Pass.Geometry != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Geometry, null, addGpu.GeometryStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var ah = rawAddDraw.Pass.Hull != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Hull, null, addGpu.HullStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var ad = rawAddDraw.Pass.Domain != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Domain, null, addGpu.DomainStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            forwardAddPass = new CompiledPass(rawAddDraw, addFrameDraw, null, addGpu, av, af, ag, ah, ad);
                            if (rawAddDraw.InstancedPass is { } rawInstAdd
                                && !HasUnsupportedScenePassVariant(rawInstAdd, out _))
                            {
                                forwardAddPass.InstancedPass = TryCompileInstancedCompanionPass(
                                    scene,
                                    rawAddDraw,
                                    rawInstAdd,
                                    ownValuesTarget: null,
                                    frameValues,
                                    _probeFrameValuesScratch,
                                    materialTextures,
                                    addCbs,
                                    isSrp: false,
                                    isForwardBase: false,
                                    isForwardAdd: true,
                                    isLinear,
                                    depthOnly: false,
                                    effectiveFormats: null,
                                    grabTextures: grabTextures,
                                    PerFramePassDomain.MainCamera);
                            }
                            ownedConstantBuffers.AddRange(addCbs);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            foreach (var cb in addCbs) ReleaseBuffer(cb);
                            forwardAddPass = null;
                        }
                    }

                    if (TryGetMaterial(key, out var previousMaterial))
                    {
                        foreach (var oldCb in previousMaterial.OwnedConstantBuffers)
                        {
                            ReleaseBuffer(oldCb);
                        }
                    }
                }
            }
            catch
            {
                using (_device.EnterContextScope())
                {
                    foreach (var cb in ownedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                }
                throw;
            }

            // Detect cutout fallback metadata for built-in shadow caster if ShadowCasterPass is unavailable.
            bool hasAlphaTest = draws.Any(static d =>
                d.Pass.Keywords.Contains("_ALPHATEST_ON", StringComparer.Ordinal));
            ShaderPreviewRenderer.GpuTexture alphaTestTex = default;
            var alphaTestUvSt = new NumericsVector4(1f, 1f, 0f, 0f);
            float alphaTestCutoff = 0.5f;
            float alphaTestAlphaScale = 1f;
            if (hasAlphaTest)
            {
                if (materialTextures.TryGetValue("_BaseMap", out var baseMapTex))
                {
                    alphaTestTex = baseMapTex;
                    if (scene.Values.TryGetValue("_BaseMap_ST", out var st)) alphaTestUvSt = st;
                }
                else if (materialTextures.TryGetValue("_MainTex", out var mainTex))
                {
                    alphaTestTex = mainTex;
                    if (scene.Values.TryGetValue("_MainTex_ST", out var st)) alphaTestUvSt = st;
                }
                if (scene.Values.TryGetValue("_Cutoff", out var cut)) alphaTestCutoff = Math.Clamp(cut.X, 0f, 1f);
                if (scene.Values.TryGetValue("_BaseColor", out var bc) && bc.W > 0f) alphaTestAlphaScale = bc.W;
                else if (scene.Values.TryGetValue("_Color", out var c) && c.W > 0f) alphaTestAlphaScale = c.W;
            }

            var strippedScene = StripUploadedTexturePixels(scene);
            bool requiresHdrpDepthPrepass = strippedScene.PipelineKind == RenderPipelineKind.Hdrp
                && compiledPasses.Any(static p => p.Operation.Pass.State.ZTest == ShaderPreviewDepth.Equal);
            var material = new SceneMaterial(
                strippedScene,
                compiledPasses,
                shadowCasterPass,
                shadowCasterFrameValues,
                forwardAddPass,
                transparent,
                isLinear,
                isDeferredGBuffer,
                usesScreenSpaceShadow,
                hasAlphaTest,
                alphaTestTex,
                alphaTestUvSt,
                alphaTestCutoff,
                alphaTestAlphaScale,
                grabTextures,
                sharedFrameValues,
                ownedConstantBuffers)
            {
                HdrpDepthPass = hdrpDepthPass,
                HdrpDecalBufferDepthPass = hdrpDecalBufferDepthPass,
                HdrpDecalEmissivePass = hdrpDecalEmissivePass,
                HdrpDistortionPass = hdrpDistortionPass,
                UrpDepthNormalsPass = urpDepthNormalsPass,
                UrpDepthNormalsWritesRenderingLayers = urpDepthNormalsWritesRenderingLayers,
                UrpDecalEmissivePass = urpDecalEmissivePass,
                CanUseSinglePassHdrpGBuffer = ComputeCanUseSinglePassHdrpGBuffer(
                    isDeferredGBuffer,
                    requiresHdrpDepthPrepass,
                    compiledPasses,
                    hdrpDepthPass)
            };
            foreach (var kv in materialTextures)
            {
                material.Textures.Add(kv.Key, kv.Value);
            }

            SetMaterialEntry(key, material);
            _linearMaterials |= isLinear;
        }

        private static bool ComputeCanUseSinglePassHdrpGBuffer(
            bool isDeferredGBuffer,
            bool requiresHdrpDepthPrepass,
            CompiledPass[] passes,
            CompiledPass? hdrpDepthPass)
        {
            if (!isDeferredGBuffer || !requiresHdrpDepthPrepass || hdrpDepthPass == null || passes.Length != 1)
            {
                return false;
            }

            var gbufPass = passes[0].Operation.Pass;
            var depthPass = hdrpDepthPass.Operation.Pass;
            var gbufState = gbufPass.State;
            var depthState = depthPass.State;

            if (!gbufState.ZWrite
                || !depthState.ZWrite
                || depthState.ZTest is not (ShaderPreviewDepth.LEqual or ShaderPreviewDepth.Less)
                || gbufState.Cull != depthState.Cull
                || gbufState.ZClip != depthState.ZClip
                || gbufState.OffsetFactor != depthState.OffsetFactor
                || gbufState.OffsetUnits != depthState.OffsetUnits
                || gbufState.AlphaToMask != depthState.AlphaToMask)
            {
                return false;
            }

            // If DepthOnly performs fragment discard, custom depth output, or UAV writes,
            // GBuffer must also perform fragment discard/depth logic to match the authored depth mask.
            if (ShaderPreviewRenderer.NeedsFragmentInDepthPass(depthPass.Fragment.Bytecode)
                && !ShaderPreviewRenderer.NeedsFragmentInDepthPass(gbufPass.Fragment.Bytecode))
            {
                return false;
            }

            if (passes[0].InstancedPass is { } instGbuf && hdrpDepthPass.InstancedPass is { } instDepth
                && ShaderPreviewRenderer.NeedsFragmentInDepthPass(instDepth.Operation.Pass.Fragment.Bytecode)
                && !ShaderPreviewRenderer.NeedsFragmentInDepthPass(instGbuf.Operation.Pass.Fragment.Bytecode))
            {
                return false;
            }

            return true;
        }

        public void RemoveMaterial(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (RemoveMaterialEntry(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    foreach (var cb in previous.OwnedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                }
                InvalidateGpuOcclusionHistory();
            }
        }

        public void AddMesh(int key, float[] interleavedRightHanded, int[] indicesRightHanded)
        {
            ArgumentNullException.ThrowIfNull(interleavedRightHanded);
            ArgumentNullException.ThrowIfNull(indicesRightHanded);
            ObjectDisposedException.ThrowIf(_disposed, this);

            int vertexCount = interleavedRightHanded.Length / 8;
            var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * 8;
                vertices[v] = new ShaderPreviewRenderer.Vertex(
                    new NumericsVector4(-interleavedRightHanded[o], interleavedRightHanded[o + 1], interleavedRightHanded[o + 2], 1f),
                    new NumericsVector4(-interleavedRightHanded[o + 3], interleavedRightHanded[o + 4], interleavedRightHanded[o + 5], 0f),
                    new NumericsVector4(1f, 0f, 0f, 1f),
                    NumericsVector4.One,
                    new NumericsVector4(interleavedRightHanded[o + 6], interleavedRightHanded[o + 7], 0f, 0f),
                    BlendWeights: NumericsVector4.UnitX);
            }

            var indices = ConvertSceneIndices(indicesRightHanded);
            SynthesizeUvSpaceTangents(vertices, indices);
            AddMesh(key, vertices, indices);
        }

        public void AddMesh(int key, ShaderPreviewRenderer.Vertex[] vertices, uint[] indices)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (vertices.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }

            var min = new NumericsVector3(float.PositiveInfinity);
            var max = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < vertices.Length; i++)
            {
                var p = vertices[i].Position;
                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                {
                    var v = new NumericsVector3(p.X, p.Y, p.Z);
                    min = NumericsVector3.Min(min, v);
                    max = NumericsVector3.Max(max, v);
                }
            }
            if (!float.IsFinite(min.X) || !float.IsFinite(max.X))
            {
                min = new NumericsVector3(-0.5f);
                max = new NumericsVector3(0.5f);
            }

            using (_device.EnterContextScope())
            {
                var mesh = CreateSceneMesh(vertices, indices, min, max);
                bool replacing = TryGetMesh(key, out var previous);
                SetMeshEntry(key, in mesh);
                if (replacing)
                {
                    ReleaseSceneMesh(in previous);
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        public void AddPrepackedMesh(
            int key,
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ShaderPreviewRenderer.ShadingVertex[] stream1,
            ShaderPreviewRenderer.ExtendedVertex[]? stream2,
            uint[] indices,
            NumericsVector3 localMin,
            NumericsVector3 localMax)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(stream0);
            ArgumentNullException.ThrowIfNull(stream1);
            ArgumentNullException.ThrowIfNull(indices);
            if (stream0.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }
            if (stream1.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 1 vertex count must match stream 0 vertex count.", nameof(stream1));
            }
            if (stream2 != null && stream2.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 2 vertex count must match stream 0 vertex count.", nameof(stream2));
            }

            if (!float.IsFinite(localMin.X) || !float.IsFinite(localMin.Y) || !float.IsFinite(localMin.Z)
                || !float.IsFinite(localMax.X) || !float.IsFinite(localMax.Y) || !float.IsFinite(localMax.Z))
            {
                localMin = new NumericsVector3(float.PositiveInfinity);
                localMax = new NumericsVector3(float.NegativeInfinity);
                for (int i = 0; i < stream0.Length; i++)
                {
                    var p = stream0[i].Position;
                    if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                    {
                        localMin = NumericsVector3.Min(localMin, p);
                        localMax = NumericsVector3.Max(localMax, p);
                    }
                }
                if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
                {
                    localMin = new NumericsVector3(-0.5f);
                    localMax = new NumericsVector3(0.5f);
                }
            }

            using (_device.EnterContextScope())
            {
                SceneMesh mesh;
                if (UsesSplitVertexStreams)
                {
                    bool isExtended = stream2 != null;
                    bool hasUv0Zw = false;
                    if (isExtended)
                    {
                        for (int i = 0; i < stream2!.Length; i++)
                        {
                            var uv = stream2[i].Uv0Ext;
                            if (uv.Z != 0f || uv.W != 0f)
                            {
                                hasUv0Zw = true;
                                break;
                            }
                        }
                    }
                    var vb0 = _device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0, PreviewBufferKind.Vertex);
                    var vb1 = _device.CreateBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1, PreviewBufferKind.Vertex);
                    var vb2 = isExtended
                        ? _device.CreateBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2!, PreviewBufferKind.Vertex)
                        : default;
                    var ib = CreateIndexBuffer(indices, stream0.Length, out bool isIndex16);
                    mesh = new SceneMesh(vb0, vb1, vb2, default, isExtended, hasUv0Zw, ib, indices.Length, localMin, localMax, StartIndex: 0, IsIndex16: isIndex16);
                }
                else
                {
                    var vertices = UnpackSplitStreamsToMonolithic(stream0, stream1, stream2);
                    mesh = CreateSceneMesh(vertices, indices, localMin, localMax);
                }

                bool replacing = TryGetMesh(key, out var previous);
                SetMeshEntry(key, in mesh);
                if (replacing)
                {
                    ReleaseSceneMesh(in previous);
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        public void AddSharedVertexMeshSlices(
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ShaderPreviewRenderer.ShadingVertex[] stream1,
            ShaderPreviewRenderer.ExtendedVertex[]? stream2,
            uint[] combinedIndices,
            IReadOnlyList<SharedMeshSliceDesc> slices)
        {
            ArgumentNullException.ThrowIfNull(stream0);
            ArgumentNullException.ThrowIfNull(stream1);
            ArgumentNullException.ThrowIfNull(combinedIndices);
            AddSharedVertexMeshSlices(
                stream0.AsSpan(),
                stream1.AsSpan(),
                stream2 != null ? stream2.AsSpan() : ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex>.Empty,
                combinedIndices.AsSpan(),
                slices);
        }

        internal void AddSharedVertexMeshSlices(
            ReadOnlySpan<ShaderPreviewRenderer.PositionUv0Vertex> stream0,
            ReadOnlySpan<ShaderPreviewRenderer.ShadingVertex> stream1,
            ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex> stream2,
            ReadOnlySpan<uint> combinedIndices,
            IReadOnlyList<SharedMeshSliceDesc> slices)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(slices);
            if (stream0.Length == 0 || combinedIndices.Length < 3 || slices.Count == 0)
            {
                throw new InvalidDataException("The shared scene mesh has no triangles.");
            }
            if (stream1.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 1 vertex count must match stream 0 vertex count.", nameof(stream1));
            }
            bool hasStream2 = !stream2.IsEmpty;
            if (hasStream2 && stream2.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 2 vertex count must match stream 0 vertex count.", nameof(stream2));
            }

            for (int i = 0; i < slices.Count; i++)
            {
                var s = slices[i];
                if (s.StartIndex < 0 || s.IndexCount < 3 || (long)s.StartIndex + s.IndexCount > combinedIndices.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(slices),
                        $"Slice {i} range [{s.StartIndex}, {s.StartIndex + s.IndexCount}) is outside combined index buffer length {combinedIndices.Length}.");
                }
            }

            using (_device.EnterContextScope())
            {
                GpuBufferHandle vb0 = default;
                GpuBufferHandle vb1 = default;
                GpuBufferHandle vb2 = default;
                GpuBufferHandle monolithicVb = default;
                bool isExtended = false;
                bool hasUv0Zw = false;

                if (UsesSplitVertexStreams)
                {
                    isExtended = hasStream2;
                    if (isExtended)
                    {
                        for (int i = 0; i < stream2.Length; i++)
                        {
                            var uv = stream2[i].Uv0Ext;
                            if (uv.Z != 0f || uv.W != 0f)
                            {
                                hasUv0Zw = true;
                                break;
                            }
                        }
                    }
                    vb0 = _device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0, PreviewBufferKind.Vertex);
                    vb1 = _device.CreateBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1, PreviewBufferKind.Vertex);
                    vb2 = isExtended
                        ? _device.CreateBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2, PreviewBufferKind.Vertex)
                        : default;
                }
                else
                {
                    var vertices = UnpackSplitStreamsToMonolithic(stream0, stream1, stream2);
                    monolithicVb = _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex);
                }

                bool canShareIndexBuffer = _deviceSupportsIndexBufferOffset || !_deviceSupportsIndirectDrawing;
                GpuBufferHandle sharedIb = default;
                bool sharedIsIndex16 = false;
                if (canShareIndexBuffer)
                {
                    sharedIb = CreateIndexBuffer(combinedIndices, stream0.Length, out sharedIsIndex16);
                }

                var sharedGroup = new SharedGpuMeshBuffers(vb0, vb1, vb2, monolithicVb, sharedIb, initialRefCount: slices.Count);

                for (int i = 0; i < slices.Count; i++)
                {
                    var slice = slices[i];
                    var localMin = slice.LocalMin;
                    var localMax = slice.LocalMax;
                    if (!float.IsFinite(localMin.X) || !float.IsFinite(localMin.Y) || !float.IsFinite(localMin.Z)
                        || !float.IsFinite(localMax.X) || !float.IsFinite(localMax.Y) || !float.IsFinite(localMax.Z))
                    {
                        localMin = new NumericsVector3(float.PositiveInfinity);
                        localMax = new NumericsVector3(float.NegativeInfinity);
                        int end = slice.StartIndex + slice.IndexCount;
                        for (int idx = slice.StartIndex; idx < end; idx++)
                        {
                            uint vi = combinedIndices[idx];
                            if (vi < (uint)stream0.Length)
                            {
                                var p = stream0[(int)vi].Position;
                                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                                {
                                    localMin = NumericsVector3.Min(localMin, p);
                                    localMax = NumericsVector3.Max(localMax, p);
                                }
                            }
                        }
                        if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
                        {
                            localMin = new NumericsVector3(-0.5f);
                            localMax = new NumericsVector3(0.5f);
                        }
                    }

                    GpuBufferHandle sliceIb;
                    int sliceStart;
                    bool sliceIsIndex16;
                    if (canShareIndexBuffer)
                    {
                        sliceIb = sharedIb;
                        sliceStart = slice.StartIndex;
                        sliceIsIndex16 = sharedIsIndex16;
                    }
                    else
                    {
                        sliceIb = CreateIndexBuffer(combinedIndices.Slice(slice.StartIndex, slice.IndexCount), stream0.Length, out sliceIsIndex16);
                        sliceStart = 0;
                    }

                    var mesh = new SceneMesh(
                        Stream0: vb0,
                        Stream1: vb1,
                        Stream2: vb2,
                        MonolithicVertices: monolithicVb,
                        IsExtended: isExtended,
                        HasUv0Zw: hasUv0Zw,
                        Indices: sliceIb,
                        Count: slice.IndexCount,
                        LocalMin: localMin,
                        LocalMax: localMax,
                        StartIndex: sliceStart,
                        IsIndex16: sliceIsIndex16,
                        SharedBuffers: sharedGroup);

                    bool replacing = TryGetMesh(slice.MeshKey, out var previous);
                    SetMeshEntry(slice.MeshKey, in mesh);
                    if (replacing)
                    {
                        ReleaseSceneMesh(in previous);
                    }
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        private static ShaderPreviewRenderer.Vertex[] UnpackSplitStreamsToMonolithic(
            ReadOnlySpan<ShaderPreviewRenderer.PositionUv0Vertex> stream0,
            ReadOnlySpan<ShaderPreviewRenderer.ShadingVertex> stream1,
            ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex> stream2)
        {
            const float inv255 = 1f / 255f;
            bool hasStream2 = !stream2.IsEmpty;
            var vertices = new ShaderPreviewRenderer.Vertex[stream0.Length];
            for (int i = 0; i < stream0.Length; i++)
            {
                ref readonly var s0 = ref stream0[i];
                ref readonly var s1 = ref stream1[i];
                if (hasStream2)
                {
                    ref readonly var s2 = ref stream2[i];
                    var bi = s2.BoneIndices;
                    var blendIndicesBits = new NumericsVector4(
                        BitConverter.UInt32BitsToSingle(bi.X),
                        BitConverter.UInt32BitsToSingle(bi.Y),
                        BitConverter.UInt32BitsToSingle(bi.Z),
                        BitConverter.UInt32BitsToSingle(bi.W));
                    var blendIndicesFloat = new NumericsVector4(bi.X, bi.Y, bi.Z, bi.W);
                    vertices[i] = new ShaderPreviewRenderer.Vertex(
                        new NumericsVector4(s0.Position, 1f),
                        new NumericsVector4(s1.Normal, 0f),
                        s1.Tangent,
                        s2.ColorHdr,
                        s2.Uv0Ext,
                        s2.Uv1Ext,
                        s2.Uv2,
                        s2.Uv3,
                        s2.Uv4,
                        s2.Uv5,
                        s2.Uv6,
                        s2.Uv7,
                        s2.BoneWeights,
                        blendIndicesBits,
                        blendIndicesFloat);
                }
                else
                {
                    uint rgba = s1.ColorRgba8;
                    var color = new NumericsVector4(
                        (rgba & 0xFFu) * inv255,
                        ((rgba >> 8) & 0xFFu) * inv255,
                        ((rgba >> 16) & 0xFFu) * inv255,
                        ((rgba >> 24) & 0xFFu) * inv255);
                    vertices[i] = new ShaderPreviewRenderer.Vertex(
                        new NumericsVector4(s0.Position, 1f),
                        new NumericsVector4(s1.Normal, 0f),
                        s1.Tangent,
                        color,
                        new NumericsVector4(s0.Uv0.X, s0.Uv0.Y, 0f, 0f),
                        new NumericsVector4(s1.Uv1.X, s1.Uv1.Y, 0f, 0f),
                        BlendWeights: NumericsVector4.UnitX);
                }
            }
            return vertices;
        }

        public void RemoveMesh(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (RemoveMeshEntry(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    ReleaseSceneMesh(in previous);
                }
                InvalidateGpuOcclusionHistory();
            }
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
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            _renderCallSeq++;
            LastFrameCbRingMapCount = 0;
            LastFrameCbRingSliceCount = 0;
            LastFrameDrawCallCount = 0;
            LastFrameInstancedDrawCallCount = 0;
            LastFrameInstancedInstanceCount = 0;
            LastGpuHiZBuildActive = false;
            LastIndirectDrawCount = 0;
            LastGpuPhase2RescueDispatched = false;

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
                ctx.HdrpDeferredIblCube = default;
                ctx.HdrpDeferredIblIntensity = 0f;
            }

            // Resolve Fog, L2 SH, Environment Reflection, and bake Skybox Cubemap IBL if needed.
            ResolveFrameEnvironmentAndBakeIbl(ctx, token);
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
                ReadOnlySpan<byte> initial = data;
                if (capacityLen != data.Length)
                {
                    var padded = new byte[capacityLen];
                    data.CopyTo(padded);
                    initial = padded;
                }
                var replacement = _device.CreateBuffer(initial, PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: safeStride);
                ReleaseBuffer(handle);
                handle = replacement;
                currentByteLen = capacityLen;
                return;
            }
            if (targetLen != data.Length)
            {
                var padded = new byte[targetLen];
                data.CopyTo(padded);
                data = padded;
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
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                EnsureTargets(width, height, unifiedMode: true);
                long frameId = ++_frameId;

                var (near, far) = ResolveProjectionNearFar(in projection, cameraNear, cameraFar);
                var renderProjection = ConvertProjectionToReversedZ(projection, near, far);

                _visibleScratch.Clear();
                _shadowCastersScratch.Clear();
                _hdrpShadowCastersScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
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
                bool needsProbeAtlas = false;
                bool anyFallbackDraw = false;

                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    if (!TryGetMeshSlot(d.MeshKey, out _))
                    {
                        continue;
                    }

                    if (d.IsFallbackPbr)
                    {
                        if (!TryGetFallbackMaterial(d.MaterialKey, out var fbMat))
                        {
                            continue;
                        }

                        if (d.CastShadows != 0 && (!fbMat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                        {
                            _shadowCastersScratch.Add(d);
                        }

                        if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                        {
                            continue;
                        }

                        anyFallbackDraw = true;
                        _visibleScratch.Add(d);
                        if (fbMat.Transparent)
                        {
                            _transparentScratch.Add(d);
                        }
                        else
                        {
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
                        else if (d.CastShadows != 0 && (!mat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                        {
                            _shadowCastersScratch.Add(d);
                        }

                        if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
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

                        _visibleScratch.Add(d);
                        anyForwardPlusMaterial |= mat.UsesForwardPlusBuffers;
                        anyHdrpMaterial |= mat.Scene.PipelineKind == RenderPipelineKind.Hdrp;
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
                                (mat.Scene.PipelineKind == RenderPipelineKind.Hdrp ? _hdrpDeferredScratch : _opaqueDeferredScratch).Add(d);
                                if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                            }
                            else if (mat.IsLinear)
                            {
                                _opaqueLinearScratch.Add(d);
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
                SortOpaqueDrawsRadix(_opaqueLinearScratch);
                SortOpaqueDrawsRadix(_opaqueDeferredScratch);
                SortOpaqueDrawsRadix(_hdrpDeferredScratch);
                SortOpaqueDrawsRadix(_opaqueGammaScratch);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                float deltaTime = ComputeFrameDeltaTime(time);
                var frameCtx = _frameContext;
                PopulateSceneFrameContext(frameCtx, frameId, view, renderProjection, eye, width, height, near, far, time, deltaTime,
                    sceneLighting, options, anyForwardPlusMaterial, anyHdrpMaterial, needsProbeAtlas, token);

                var rendered = AcquireRenderedSet();

                // 1. Real-Time Shadow Pass (HDRP CSM + Punctual Atlases vs URP/Built-in 2048x2048 D32F)
                if (frameCtx.IsHdrpScene)
                {
                    ExecuteHdrpShadowPass(frameCtx, rendered, token);
                }
                else
                {
                    ExecuteDirectionalShadowPass(frameCtx, rendered, token);
                }

                // 2. Clear Depth (& Color, or draw skybox early only if an opaque material samples _CameraOpaqueTexture)
                _device.ClearBindings();
                _device.ClearDepth(_depthTexture, 0f, clearStencil: true);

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

                // If SSAO is active and an opaque ForwardOnly material reads _AmbientOcclusionTexture,
                // populate opaque depth first so ForwardOnly opaques receive live SSAO too.
                if (anyHdrpForwardAo && IsHdrpSsaoActive(frameCtx))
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
                    RenderHdrpSsao(frameCtx);
                }

                // 4. Unified Opaque Linear Pass (Real URP/SRP + Native Fallback PBR co-rendered into _hdrTarget + _depthTexture)
                if (_opaqueLinearScratch.Count > 0)
                {
                    if (gpuCullActive)
                    {
                        DrawOpaqueListGpuCulled(_target, _opaqueLinearScratch, frameCtx, rendered, token);
                    }
                    else
                    {
                        DrawUnifiedList(_target, _opaqueLinearScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                    }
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

                // 7.6 HDRP / URP Shared 5-Level Bloom Pyramid & GPU Auto-Exposure (HDRP)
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
                    if (urpEvaluatedColor is { HasExtendedPostFx: true } urpExt)
                    {
                        useUrpExtendedPostFx = true;
                        RenderUrpBloom(frameCtx, urpExt.Bloom);
                    }
                }

                // Resolve the camera color after transparents into the shared or readback present target.
                byte[] presentPixels = frameCtx.HasHdrpVolumeState
                    ? ExecuteGpuHdrpTonemapAndPresent(
                        _target,
                        width,
                        height,
                        frameId,
                        options,
                        frameCtx,
                        out nint sharedHandle,
                        out int presentSlotIndex)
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
                            urpEvaluatedColor,
                            out sharedHandle,
                            out presentSlotIndex);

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
                    IsUnifiedSceneFrame: true);
            }
        }

        private void DrawUnifiedList(
            GpuTextureHandle colorTarget,
            List<Scene3DShaderDraw> list,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool unifiedTransparentPass,
            CancellationToken token)
        {
            if (list.Count == 0)
            {
                return;
            }

            if (EnsureCbRingBuffer())
            {
                DrawUnifiedListRingBuffered(colorTarget, list, frameCtx, rendered, unifiedTransparentPass, token);
                return;
            }

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            bool allowInstancing = UsesInstancedDrawing && !unifiedTransparentPass;
            var span = CollectionsMarshal.AsSpan(list);

            for (int i = 0; i < span.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[i];
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);

                if (item.IsFallbackPbr)
                {
                    var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                    if (allowInstancing)
                    {
                        bool firstMirrored = IsMirroredTransform(item.WorldUnity);
                        int batchCount = 1;
                        while (i + batchCount < span.Length
                            && batchCount < FallbackInstanceData.MaxInstances
                            && CanBatchFallbackPbrItems(in item, in span[i + batchCount], firstMirrored))
                        {
                            batchCount++;
                        }
                        if (batchCount >= 2)
                        {
                            DrawFallbackPbrInstancedBatch(colorTarget, span, i, batchCount, fbMat, in mesh, frameCtx, in drawCtx, ref bindState, default, default);
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[i + b].ItemIndex);
                            }
                            i += batchCount - 1;
                            continue;
                        }
                    }

                    DrawFallbackPbrObject(colorTarget, in item, fbMat, in mesh, frameCtx, in drawCtx, ref bindState);
                    rendered.Add(item.ItemIndex);
                    continue;
                }

                var material = GetMaterialByKey(item.MaterialKey);

                // Built-in gamma transparent shaders output sRGB; render contiguous non-GrabPass runs into
                // _builtinGammaTarget and merge them via premultiplied sRGB-to-linear alpha blending so they are never
                // double-gamma-encoded. Materials that sample camera/grab textures (_opaqueCopy is linear HDR) render
                // directly into linear colorTarget to avoid double-linearizing refracted backgrounds.
                if (unifiedTransparentPass && !material.IsLinear && !material.HasCameraTextures)
                {
                    EnsureBuiltinGammaTarget(frameCtx.Width, frameCtx.Height);
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                    var gammaBindState = default(PassBindState);
                    gammaBindState.LastLightmapIndex = int.MinValue;
                    gammaBindState.LastFallbackMaterialKey = int.MinValue;

                    int runEnd = i;
                    while (runEnd < list.Count)
                    {
                        token.ThrowIfCancellationRequested();
                        var runItem = list[runEnd];
                        if (runItem.IsFallbackPbr)
                        {
                            break;
                        }
                        var runMat = GetMaterialByKey(runItem.MaterialKey);
                        if (runMat.IsLinear || runMat.HasCameraTextures)
                        {
                            break;
                        }

                        ref readonly var runMesh = ref GetMeshByKey(runItem.MeshKey);
                        var runDrawCtx = default(DrawContext);
                        ResolvePerDrawEnvironment(in runItem, frameCtx, ref runDrawCtx);
                        var runMatrixCache = new DrawMatrixCache
                        {
                            World = runItem.WorldUnity,
                            IsMirrored = IsMirroredTransform(runItem.WorldUnity)
                        };
                        bool runDrawn = false;
                        long runDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < runMat.Passes.Length; passIdx++)
                        {
                            var compiledPass = runMat.Passes[passIdx];
                            try
                            {
                                DrawRealObject(
                                    _builtinGammaTarget,
                                    runMat,
                                    compiledPass,
                                    in runMesh,
                                    ref runMatrixCache,
                                    ref gammaBindState,
                                    frameCtx,
                                    ref runDrawCtx,
                                    useOverlayTransparentBlend: true,
                                    rebindPerDrawCbSlot,
                                    drawSeq: runDrawSeq);
                                runDrawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                gammaBindState = default;
                                gammaBindState.LastLightmapIndex = int.MinValue;
                                gammaBindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((runItem.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (runDrawn)
                        {
                            rendered.Add(runItem.ItemIndex);
                        }
                        runEnd++;
                    }

                    ExecuteBuiltinGammaTransparentMergePass(colorTarget, frameCtx.Width, frameCtx.Height);
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    i = runEnd - 1;
                    continue;
                }

                if (bindState.IsFallbackBound)
                {
                    bindState.IsFallbackBound = false;
                    bindState.InvalidateConstantBuffers();
                }

                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                if (allowInstancing && TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                {
                    int batchCount = 1;
                    while (i + batchCount < span.Length
                        && batchCount < maxBatch
                        && CanBatchAllMaterialPasses(material, in item, in span[i + batchCount], isMirrored, frameCtx))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        bool batchDrawn = false;
                        long batchDrawSeq = ++_drawSeq;
                        int unusedSlice = 0;
                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var instPass = material.Passes[passIdx].InstancedPass!;
                            try
                            {
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instPass,
                                    in mesh,
                                    span,
                                    i,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: default,
                                    additionalColorTargets: null,
                                    drawSeq: batchDrawSeq,
                                    depthOnly: false,
                                    useRingSlices: false,
                                    ref unusedSlice);
                                batchDrawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (batchDrawn && !material.IsLinear && material.ForwardAddPass is { } batchAddPass
                            && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } batchAddLights)
                        {
                            DrawBuiltInForwardAddBatch(colorTarget, material, batchAddPass, span, i, batchCount, isMirrored, in mesh, ref bindState, frameCtx, batchAddLights, rebindPerDrawCbSlot);
                        }

                        if (batchDrawn)
                        {
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[i + b].ItemIndex);
                            }
                        }
                        i += batchCount - 1;
                        continue;
                    }
                }

                bool drawn = false;
                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = isMirrored
                };

                long itemDrawSeq = ++_drawSeq;
                for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                {
                    var compiledPass = material.Passes[passIdx];
                    try
                    {
                        DrawRealObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            drawSeq: itemDrawSeq);
                        drawn = true;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                // Built-in ForwardAdd additive passes for up to 4 nearest point/spot lights.
                if (drawn && !unifiedTransparentPass && !material.IsLinear && material.ForwardAddPass is { } forwardAddPass
                    && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } addLights)
                {
                    DrawBuiltInForwardAddPasses(colorTarget, material, forwardAddPass, in item, in mesh, ref matrixCache, ref bindState, frameCtx, addLights, rebindPerDrawCbSlot);
                }

                if (drawn)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawUnifiedListRingBuffered(
            GpuTextureHandle colorTarget,
            List<Scene3DShaderDraw> list,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool unifiedTransparentPass,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            bool allowInstancing = UsesInstancedDrawing && !unifiedTransparentPass;
            int fbSliceAlignedBytes = AlignCbRingSize(Unsafe.SizeOf<FallbackObjectCb>());
            var span = CollectionsMarshal.AsSpan(list);
            int totalCount = span.Length;
            int cursor = 0;

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();

                // Check if starting a contiguous built-in gamma transparent run (renders into _builtinGammaTarget + merge).
                bool isGammaTransparentRun = false;
                if (unifiedTransparentPass && !span[cursor].IsFallbackPbr)
                {
                    var firstMat = GetMaterialByKey(span[cursor].MaterialKey);
                    isGammaTransparentRun = !firstMat.IsLinear && !firstMat.HasCameraTextures;
                }

                int chunkCount = 0;
                int chunkNeededBytes = 0;
                while (cursor < totalCount && chunkCount < CbRingChunkMaxDraws)
                {
                    ref readonly var item = ref span[cursor];
                    bool itemIsGammaTrans = false;
                    SceneMaterial? mat = null;
                    if (!item.IsFallbackPbr)
                    {
                        mat = GetMaterialByKey(item.MaterialKey);
                        itemIsGammaTrans = unifiedTransparentPass && !mat.IsLinear && !mat.HasCameraTextures;
                    }
                    if (itemIsGammaTrans != isGammaTransparentRun)
                    {
                        break;
                    }

                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    int itemBytes;

                    if (item.IsFallbackPbr)
                    {
                        if (allowInstancing)
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < FallbackInstanceData.MaxInstances
                                && CanBatchFallbackPbrItems(in item, in span[cursor + batchCount], isMirrored))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        itemBytes = isInstancedBatch
                            ? fbSliceAlignedBytes + MeasureFallbackInstancesCbRingBytes(batchCount)
                            : fbSliceAlignedBytes;
                    }
                    else
                    {
                        if (allowInstancing && TryGetBatchableInstancedColorInfo(mat!, out int maxBatch))
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < maxBatch
                                && CanBatchAllMaterialPasses(mat!, in item, in span[cursor + batchCount], isMirrored, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }

                        itemBytes = 0;
                        for (int p = 0; p < mat!.Passes.Length; p++)
                        {
                            itemBytes += isInstancedBatch
                                ? MeasureInstancedPassCbRingBytes(mat.Passes[p].InstancedPass!, includeFragment: true, batchCount)
                                : MeasurePassCbRingBytes(mat.Passes[p], includeFragment: true);
                        }
                    }

                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > _cbRingCapacity)
                    {
                        break;
                    }

                    _chunkItemIndices[chunkCount] = cursor;
                    _chunkBatchCounts[chunkCount] = batchCount;
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                    _chunkDrawContexts[chunkCount] = drawCtx;
                    _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };

                    byte flags = isInstancedBatch ? ChunkFlagInstanced : (byte)0;
                    if (item.IsFallbackPbr)
                    {
                        flags |= ChunkFlagFallback;
                        var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                        _chunkFallbackCbs[chunkCount] = BuildFallbackObjectCb(in item, fbMat, frameCtx, in _chunkDrawContexts[chunkCount], isMirrored);
                    }
                    else
                    {
                        EnsureMaterialFrameValues(mat!, frameCtx);
                        for (int p = 0; p < mat!.Passes.Length; p++)
                        {
                            var cp = isInstancedBatch ? mat.Passes[p].InstancedPass! : mat.Passes[p];
                            try
                            {
                                EnsurePassPerDrawBaseDataFresh(mat, cp, includeFragment: true,
                                    frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx);
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                flags |= ChunkFlagSkipped;
                                if (_warnedPassErrors.Add((item.MaterialKey, cp.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{cp.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }
                    }

                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += (flags & ChunkFlagSkipped) == 0 ? itemBytes : 0;
                    chunkCount++;
                    cursor += batchCount;
                }

                // Pack all per-draw and instanced CB slices for this chunk in ONE Map/Unmap.
                _chunkSliceCount = 0;
                if (chunkNeededBytes > 0)
                {
                    nint mappedBase = BeginCbRingChunkMap(chunkNeededBytes, out int startOffset);
                    int writeOffset = startOffset;
                    try
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            _chunkFirstSlice[k] = _chunkSliceCount;
                            byte flags = _chunkDrawFlags[k];
                            if ((flags & ChunkFlagSkipped) != 0)
                            {
                                continue;
                            }
                            int firstIdx = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            if ((flags & ChunkFlagFallback) != 0)
                            {
                                AppendChunkSlice(PackStructToRing(mappedBase, ref writeOffset, in _chunkFallbackCbs[k]));
                                if (isInstanced)
                                {
                                    AppendChunkSlice(PackFallbackInstancesToRing(mappedBase, ref writeOffset, span, firstIdx, batchCount, frameCtx));
                                }
                            }
                            else
                            {
                                ref readonly var item = ref span[firstIdx];
                                var mat = GetMaterialByKey(item.MaterialKey);
                                if (isInstanced)
                                {
                                    bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                                    for (int p = 0; p < mat.Passes.Length; p++)
                                    {
                                        PackInstancedPassToRing(mappedBase, ref writeOffset, mat.Passes[p].InstancedPass!, includeFragment: true,
                                            span, firstIdx, batchCount, isMirrored, frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref _chunkDrawContexts[k], mat.IsLinear);
                                    }
                                }
                                else
                                {
                                    int seenShared = 0;
                                    for (int p = 0; p < mat.Passes.Length; p++)
                                    {
                                        PackPassPerDrawToRing(mappedBase, ref writeOffset, mat.Passes[p], includeFragment: true,
                                            ref _chunkMatrixCaches[k], frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref seenShared);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        _device.UnmapDynamicBuffer(_cbRingBuffer);
                        _cbRingOffset = writeOffset;
                    }
                }
                else
                {
                    for (int k = 0; k < chunkCount; k++)
                    {
                        _chunkFirstSlice[k] = 0;
                    }
                }

                // Issue draws for this chunk.
                if (isGammaTransparentRun)
                {
                    EnsureBuiltinGammaTarget(frameCtx.Width, frameCtx.Height);
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                    var gammaBindState = default(PassBindState);
                    gammaBindState.LastLightmapIndex = int.MinValue;
                    gammaBindState.LastFallbackMaterialKey = int.MinValue;

                    for (int k = 0; k < chunkCount; k++)
                    {
                        token.ThrowIfCancellationRequested();
                        if ((_chunkDrawFlags[k] & ChunkFlagSkipped) != 0) continue;
                        ref readonly var runItem = ref span[_chunkItemIndices[k]];
                        var runMat = GetMaterialByKey(runItem.MaterialKey);
                        ref readonly var runMesh = ref GetMeshByKey(runItem.MeshKey);
                        int sliceCursor = _chunkFirstSlice[k];
                        bool runDrawn = false;
                        long runDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < runMat.Passes.Length; passIdx++)
                        {
                            var compiledPass = runMat.Passes[passIdx];
                            try
                            {
                                DrawRealObjectCore(
                                    _builtinGammaTarget,
                                    runMat,
                                    compiledPass,
                                    in runMesh,
                                    ref _chunkMatrixCaches[k],
                                    ref gammaBindState,
                                    frameCtx,
                                    ref _chunkDrawContexts[k],
                                    useOverlayTransparentBlend: true,
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: default,
                                    additionalColorTargets: null,
                                    drawSeq: runDrawSeq,
                                    depthOnly: false,
                                    useRingSlices: true,
                                    ref sliceCursor);
                                runDrawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                gammaBindState = default;
                                gammaBindState.LastLightmapIndex = int.MinValue;
                                gammaBindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((runItem.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }
                        if (runDrawn)
                        {
                            rendered.Add(runItem.ItemIndex);
                        }
                    }

                    ExecuteBuiltinGammaTransparentMergePass(colorTarget, frameCtx.Width, frameCtx.Height);
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    continue;
                }

                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    if ((flags & ChunkFlagSkipped) != 0) continue;
                    int firstIdx = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref span[firstIdx];
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    int sliceCursor = _chunkFirstSlice[k];

                    if ((flags & ChunkFlagFallback) != 0)
                    {
                        var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                        var objSlice = _chunkSlices[sliceCursor];
                        if (isInstanced)
                        {
                            var instSlice = _chunkSlices[sliceCursor + 1];
                            DrawFallbackPbrInstancedBatch(colorTarget, span, firstIdx, batchCount, fbMat, in mesh, frameCtx, in _chunkDrawContexts[k], ref bindState, objSlice, instSlice);
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[firstIdx + b].ItemIndex);
                            }
                        }
                        else
                        {
                            DrawFallbackPbrObject(colorTarget, in item, fbMat, in mesh, frameCtx, in _chunkDrawContexts[k], ref bindState, objSlice);
                            rendered.Add(item.ItemIndex);
                        }
                        continue;
                    }

                    var material = GetMaterialByKey(item.MaterialKey);
                    if (bindState.IsFallbackBound)
                    {
                        bindState.IsFallbackBound = false;
                        bindState.InvalidateConstantBuffers();
                    }

                    bool drawn = false;
                    long itemDrawSeq = ++_drawSeq;
                    if (isInstanced)
                    {
                        bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var instPass = material.Passes[passIdx].InstancedPass!;
                            try
                            {
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instPass,
                                    in mesh,
                                    span,
                                    firstIdx,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref _chunkDrawContexts[k],
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: default,
                                    additionalColorTargets: null,
                                    drawSeq: itemDrawSeq,
                                    depthOnly: false,
                                    useRingSlices: true,
                                    ref sliceCursor);
                                drawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn && !unifiedTransparentPass && !material.IsLinear && material.ForwardAddPass is { } batchAddPass
                            && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } batchAddLights)
                        {
                            DrawBuiltInForwardAddBatch(colorTarget, material, batchAddPass, span, firstIdx, batchCount, isMirrored, in mesh, ref bindState, frameCtx, batchAddLights, rebindPerDrawCbSlot);
                        }

                        if (drawn)
                        {
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[firstIdx + b].ItemIndex);
                            }
                        }
                        continue;
                    }

                    for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                    {
                        var compiledPass = material.Passes[passIdx];
                        try
                        {
                            DrawRealObjectCore(
                                colorTarget,
                                material,
                                compiledPass,
                                in mesh,
                                ref _chunkMatrixCaches[k],
                                ref bindState,
                                frameCtx,
                                ref _chunkDrawContexts[k],
                                useOverlayTransparentBlend: false,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: default,
                                additionalColorTargets: null,
                                drawSeq: itemDrawSeq,
                                depthOnly: false,
                                useRingSlices: true,
                                ref sliceCursor);
                            drawn = true;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }

                    if (drawn && !unifiedTransparentPass && !material.IsLinear && material.ForwardAddPass is { } forwardAddPass
                        && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } addLights)
                    {
                        DrawBuiltInForwardAddPasses(colorTarget, material, forwardAddPass, in item, in mesh, ref _chunkMatrixCaches[k], ref bindState, frameCtx, addLights, rebindPerDrawCbSlot);
                    }

                    if (drawn)
                    {
                        rendered.Add(item.ItemIndex);
                    }
                }
            }
        }

        private void DrawDepthPrePassForBuiltIn(
            List<Scene3DShaderDraw> builtInOpaques,
            SceneFrameContext frameCtx,
            CancellationToken token,
            bool skipUrpDepthNormals = false)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            bool allowInstancing = UsesInstancedDrawing;
            var span = CollectionsMarshal.AsSpan(builtInOpaques);

            for (int i = 0; i < span.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[i];
                if (item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                if (skipUrpDepthNormals && material.UrpDepthNormalsPass != null) continue;
                if (material.Passes.Length == 0) continue;
                var compiledPass = material.Passes[0];
                var pass = compiledPass.Operation.Pass;
                if (!pass.State.ZWrite) continue;

                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);

                if (allowInstancing && compiledPass.InstancedPass is { MaxBatchInstances: >= 2 } instPass)
                {
                    int batchCount = 1;
                    while (i + batchCount < span.Length
                        && batchCount < instPass.MaxBatchInstances
                        && CanBatchRealDepthItems(in item, in span[i + batchCount], isMirrored, instPass))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        var instLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, instPass.Gpu.CanUseSplitDepth20);
                        var instDepthPipe = GetDepthOnlyPipeline(instPass.Operation.Pass, instPass.Gpu, frontCounterClockwise: !isMirrored, instLayout);
                        if (!bindState.HasPipeline || bindState.LastPipeline != instDepthPipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _depthTexture,
                                Pipeline: instDepthPipe,
                                ViewportX: 0,
                                ViewportY: 0,
                                ViewportWidth: frameCtx.Width,
                                ViewportHeight: frameCtx.Height));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = instDepthPipe;
                        }
                        BindMeshGeometry(in mesh, instLayout, PreviewPrimitiveTopology.TriangleList, ref bindState);

                        var instDummyCtx = default(DrawContext);
                        if (!ReferenceEquals(bindState.LastMaterialPass, instPass))
                        {
                            EnsureMaterialFrameValues(material, frameCtx);
                            BindCompiledStageResources(material, instPass, instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                instPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in instDummyCtx, ref bindState);
                            if (instPass.Geometry != null)
                            {
                                BindCompiledStageResources(material, instPass, instPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in instDummyCtx, ref bindState);
                            }
                            bindState.LastMaterialPass = instPass;
                        }

                        PopulateInstancedBatchMatrixCaches(span, i, batchCount, isMirrored);
                        long instDepthSeq = ++_drawSeq;
                        if (instPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex, span, i, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref instDummyCtx, material.IsLinear, ref bindState, trackBindState: true, instDepthSeq);
                        }
                        if (instPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                        {
                            UpdateInstancedStagePerDrawBuffers(igs, ShaderPreviewProgramKind.Geometry, span, i, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref instDummyCtx, material.IsLinear, ref bindState, trackBindState: true, instDepthSeq);
                        }

                        _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                        LastFrameDrawCallCount++;
                        LastFrameInstancedDrawCallCount++;
                        LastFrameInstancedInstanceCount += batchCount;
                        i += batchCount - 1;
                        continue;
                    }
                }

                var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, compiledPass.Gpu.CanUseSplitDepth20);
                var depthPipe = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise: !isMirrored, layout);

                if (!bindState.HasPipeline || bindState.LastPipeline != depthPipe)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: default,
                        DepthTarget: _depthTexture,
                        Pipeline: depthPipe,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: frameCtx.Width,
                        ViewportHeight: frameCtx.Height));
                    bindState.HasPipeline = true;
                    bindState.LastPipeline = depthPipe;
                }

                var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                BindMeshGeometry(in mesh, layout, topology, ref bindState);

                var dummyDrawCtx = default(DrawContext);
                if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                {
                    EnsureMaterialFrameValues(material, frameCtx);
                    BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    if (compiledPass.Hull != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    if (compiledPass.Domain != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    if (compiledPass.Geometry != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    bindState.LastMaterialPass = compiledPass;
                }

                if (compiledPass.Vertex.PerDrawBuffers.Length > 0
                    || (compiledPass.Hull?.PerDrawBuffers.Length > 0)
                    || (compiledPass.Domain?.PerDrawBuffers.Length > 0)
                    || (compiledPass.Geometry?.PerDrawBuffers.Length > 0))
                {
                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };
                    long depthDrawSeq = ++_drawSeq;
                    if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hullStage)
                    {
                        UpdateStagePerDrawBuffers(hullStage, ShaderPreviewProgramKind.Hull,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } domainStage)
                    {
                        UpdateStagePerDrawBuffers(domainStage, ShaderPreviewProgramKind.Domain,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } geometryStage)
                    {
                        UpdateStagePerDrawBuffers(geometryStage, ShaderPreviewProgramKind.Geometry,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                }

                _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                LastFrameDrawCallCount++;
            }
        }

        private void DrawBuiltInForwardAddBatch(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass forwardAddPass,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int batchCount,
            bool isMirrored,
            in SceneMesh mesh,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DLightInfo> additionalLights,
            bool rebindPerDrawCbSlot)
        {
            if (UsesInstancedDrawing
                && forwardAddPass.InstancedPass is { MaxBatchInstances: >= 2 } instAddPass
                && batchCount <= instAddPass.MaxBatchInstances
                && additionalLights.Count <= MaxBuiltInForwardAddLightsPerDraw)
            {
                bool canBatchAllLights = true;
                int activeLightCount = 0;
                for (int li = 0; li < additionalLights.Count; li++)
                {
                    var light = additionalLights[li];
                    if (light == null || !light.IsRealtimeContributor || light.Kind is not (LightType.Point or LightType.Spot)
                        || !float.IsFinite(light.Intensity) || light.Intensity <= 1e-5f)
                    {
                        continue;
                    }
                    var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                    float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                    int inRangeCount = 0;
                    for (int b = 0; b < batchCount; b++)
                    {
                        ComputeDrawWorldAabb(in items[startIndex + b], out var minW, out var maxW);
                        float dist = NumericsVector3.Distance(0.5f * (minW + maxW), posLH);
                        if (dist <= range + 0.5f * NumericsVector3.Distance(minW, maxW))
                        {
                            inRangeCount++;
                        }
                    }
                    if (inRangeCount != 0 && inRangeCount != batchCount)
                    {
                        canBatchAllLights = false;
                        break;
                    }
                    if (inRangeCount == batchCount) activeLightCount++;
                }

                if (canBatchAllLights)
                {
                    if (activeLightCount == 0) return;

                    var addLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, instAddPass.Gpu.CanUseSplitDepth20);
                    var addPipe = GetForwardAddPipeline(instAddPass.Operation.Pass, instAddPass.Gpu, frontCounterClockwise: !isMirrored, addLayout);
                    if (!bindState.HasPipeline || bindState.LastPipeline != addPipe || bindState.LastStencilRef != 0)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: colorTarget,
                            DepthTarget: _depthTexture,
                            Pipeline: addPipe,
                            ViewportX: 0,
                            ViewportY: 0,
                            ViewportWidth: frameCtx.Width,
                            ViewportHeight: frameCtx.Height));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = addPipe;
                        bindState.LastStencilRef = 0;
                    }
                    BindMeshGeometry(in mesh, addLayout, PreviewPrimitiveTopology.TriangleList, ref bindState);

                    var drawCtx = default(DrawContext);
                    drawCtx.IsForwardAddPass = true;
                    if (!ReferenceEquals(bindState.LastMaterialPass, instAddPass))
                    {
                        EnsureMaterialFrameValues(material, frameCtx);
                        BindCompiledStageResources(material, instAddPass, instAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            instAddPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                        BindCompiledStageResources(material, instAddPass, instAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                        if (instAddPass.Geometry != null)
                        {
                            BindCompiledStageResources(material, instAddPass, instAddPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                        }
                        bindState.LastMaterialPass = instAddPass;
                    }

                    PopulateInstancedBatchMatrixCaches(items, startIndex, batchCount, isMirrored);
                    for (int li = 0; li < additionalLights.Count; li++)
                    {
                        var light = additionalLights[li];
                        if (light == null || !light.IsRealtimeContributor || light.Kind is not (LightType.Point or LightType.Spot)
                            || !float.IsFinite(light.Intensity) || light.Intensity <= 1e-5f)
                        {
                            continue;
                        }
                        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                        ComputeDrawWorldAabb(in items[startIndex], out var minW0, out var maxW0);
                        if (NumericsVector3.Distance(0.5f * (minW0 + maxW0), posLH) > range + 0.5f * NumericsVector3.Distance(minW0, maxW0))
                        {
                            continue;
                        }

                        float intensity = Math.Clamp(light.Intensity, 0f, 16f);
                        drawCtx.ForwardAddLightPos = new NumericsVector4(posLH, 1f);
                        drawCtx.ForwardAddLightColor = new NumericsVector4(light.EffectiveColorRgb * intensity, 1f);
                        drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(light);
                        long addSeq = ++_drawSeq;

                        if (instAddPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instAddPass.Vertex, ShaderPreviewProgramKind.Vertex, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, trackBindState: true, addSeq);
                        }
                        if (instAddPass.Fragment.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instAddPass.Fragment, ShaderPreviewProgramKind.Pixel, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, trackBindState: true, addSeq);
                        }
                        if (instAddPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                        {
                            UpdateInstancedStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, trackBindState: true, addSeq);
                        }

                        _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                        LastFrameDrawCallCount++;
                        LastFrameInstancedDrawCallCount++;
                        LastFrameInstancedInstanceCount += batchCount;
                    }
                    return;
                }
            }

            for (int b = 0; b < batchCount; b++)
            {
                ref readonly var addItem = ref items[startIndex + b];
                var matCache = new DrawMatrixCache
                {
                    World = addItem.WorldUnity,
                    IsMirrored = isMirrored
                };
                DrawBuiltInForwardAddPasses(colorTarget, material, forwardAddPass, in addItem, in mesh, ref matCache, ref bindState, frameCtx, additionalLights, rebindPerDrawCbSlot);
            }
        }

        private void DrawBuiltInForwardAddPasses(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass forwardAddPass,
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DLightInfo> additionalLights,
            bool rebindPerDrawCbSlot,
            GpuIndirectBufferHandle indirectArgs = default,
            int argByteOffset = 0)
        {
            ComputeDrawWorldAabb(in item, out var minW, out var maxW);
            var centerLH = 0.5f * (minW + maxW);
            float drawRadius = 0.5f * NumericsVector3.Distance(minW, maxW);

            _forwardAddLightsScratch.Clear();
            Span<float> bestScores = stackalloc float[MaxBuiltInForwardAddLightsPerDraw];
            for (int i = 0; i < additionalLights.Count; i++)
            {
                var light = additionalLights[i];
                if (light == null || !light.IsRealtimeContributor || light.Kind is not (LightType.Point or LightType.Spot)
                    || !float.IsFinite(light.Intensity) || light.Intensity <= 1e-5f)
                {
                    continue;
                }

                var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                float dist = NumericsVector3.Distance(centerLH, posLH);
                if (dist > range + drawRadius)
                {
                    continue;
                }

                float score = light.Intensity / (1f + dist * dist);
                if (_forwardAddLightsScratch.Count < MaxBuiltInForwardAddLightsPerDraw)
                {
                    int insertAt = _forwardAddLightsScratch.Count;
                    _forwardAddLightsScratch.Add(light);
                    while (insertAt > 0 && bestScores[insertAt - 1] < score)
                    {
                        bestScores[insertAt] = bestScores[insertAt - 1];
                        _forwardAddLightsScratch[insertAt] = _forwardAddLightsScratch[insertAt - 1];
                        insertAt--;
                    }
                    bestScores[insertAt] = score;
                    _forwardAddLightsScratch[insertAt] = light;
                }
                else if (score > bestScores[MaxBuiltInForwardAddLightsPerDraw - 1])
                {
                    int insertAt = MaxBuiltInForwardAddLightsPerDraw - 1;
                    while (insertAt > 0 && bestScores[insertAt - 1] < score)
                    {
                        bestScores[insertAt] = bestScores[insertAt - 1];
                        _forwardAddLightsScratch[insertAt] = _forwardAddLightsScratch[insertAt - 1];
                        insertAt--;
                    }
                    bestScores[insertAt] = score;
                    _forwardAddLightsScratch[insertAt] = light;
                }
            }

            if (_forwardAddLightsScratch.Count == 0)
            {
                return;
            }

            var addLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, forwardAddPass.Gpu.CanUseSplitDepth20);
            var addPipe = GetForwardAddPipeline(forwardAddPass.Operation.Pass, forwardAddPass.Gpu, frontCounterClockwise: !matrixCache.IsMirrored, addLayout);
            if (!bindState.HasPipeline || bindState.LastPipeline != addPipe || bindState.LastStencilRef != 0)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: addPipe,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                bindState.HasPipeline = true;
                bindState.LastPipeline = addPipe;
                bindState.LastStencilRef = 0;
            }

            var topology = forwardAddPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            BindMeshGeometry(in mesh, addLayout, topology, ref bindState);

            var drawCtx = default(DrawContext);
            drawCtx.IsForwardAddPass = true;
            if (!ReferenceEquals(bindState.LastMaterialPass, forwardAddPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    forwardAddPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                if (forwardAddPass.Geometry != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (forwardAddPass.Hull != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (forwardAddPass.Domain != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                bindState.LastMaterialPass = forwardAddPass;
            }

            for (int li = 0; li < _forwardAddLightsScratch.Count; li++)
            {
                var light = _forwardAddLightsScratch[li];
                var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                float intensity = Math.Clamp(light.Intensity, 0f, 16f);
                drawCtx.ForwardAddLightPos = new NumericsVector4(posLH, 1f);
                drawCtx.ForwardAddLightColor = new NumericsVector4(light.EffectiveColorRgb * intensity, 1f);
                drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(light);
                long addDrawSeq = ++_drawSeq;

                if (forwardAddPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                {
                    UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                {
                    UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                {
                    UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }

                if (indirectArgs.IsValid)
                {
                    _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
                    LastIndirectDrawCount++;
                }
                else
                {
                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                }
                LastFrameDrawCallCount++;
            }
        }

        private Scene3DShaderFrame RenderLegacyOverlay(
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
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                EnsureTargets(width, height, unifiedMode: false);
                long frameId = ++_frameId;

                var (near, far) = ResolveProjectionNearFar(in projection, cameraNear, cameraFar);
                var renderProjection = ConvertProjectionToReversedZ(projection, near, far);
                bool useHdrTarget = _linearTargets && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;

                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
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
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();

                bool anyOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyBuiltinOpaque = false;
                bool anyHdrpMaterial = false;
                var depthViews = CameraDepthViews.None;

                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    if (!d.IsFallbackPbr && TryGetMaterial(d.MaterialKey, out var mat) && TryGetMeshSlot(d.MeshKey, out _))
                    {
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
                        _visibleScratch.Add(d);
                        anyHdrpMaterial |= mat.Scene.PipelineKind == RenderPipelineKind.Hdrp;
                        depthViews |= mat.DepthViews;
                        if (!mat.Transparent && mat.RequiresHdrpDepthPrepass)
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
                    if (mat.HdrpDistortionPass != null) _hdrpDistortionScratch.Add(d);
                    if (mat.IsHdrpMeshDecal)
                        _hdrpDecals.Add(d);
                    else if (mat.Transparent)
                    {
                        _transparentScratch.Add(d);
                        if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                    }
                    else if (mat.IsDeferredGBuffer)
                    {
                        (mat.Scene.PipelineKind == RenderPipelineKind.Hdrp ? _hdrpDeferredScratch : _opaqueDeferredScratch).Add(d);
                        if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                    }
                    else
                    {
                        _opaqueScratch.Add(d);
                        if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                        if (!mat.IsLinear) anyBuiltinOpaque = true;
                    }
                }
                    }
                }

                SortOpaqueDrawsRadix(_opaqueScratch);
                SortOpaqueDrawsRadix(_opaqueDeferredScratch);
                SortOpaqueDrawsRadix(_hdrpDeferredScratch);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                float deltaTime = ComputeFrameDeltaTime(time);
                var frameCtx = _frameContext;
                frameCtx.FrameId = frameId;
                frameCtx.Width = width;
                frameCtx.Height = height;
                frameCtx.Near = near;
                frameCtx.Far = far;
                frameCtx.Time = time;
                frameCtx.DeltaTime = deltaTime;
                frameCtx.View = view;
                frameCtx.RenderProjection = renderProjection;
                frameCtx.ViewProj = view * renderProjection;
                frameCtx.Eye = eye;
                frameCtx.SceneLighting = sceneLighting;
                frameCtx.HeightFog = options.EnableFog ? (sceneLighting?.Environment?.HeightFog?.SelectVolume(eye) ?? default) : default;
                frameCtx.Options = options;
                frameCtx.ShadowActive = false;
                frameCtx.ScreenSpaceShadowReady = false;
                frameCtx.HasDynamicAdditionalLights = false;
                frameCtx.ReflectionAtlas = null;
                frameCtx.PackedAdditionalLinear = SceneFrameContext.EmptyUrpLights;
                frameCtx.MainLightDirLH = sceneLighting != null
                    ? NormalizeDirectionOrDefault(
                        new NumericsVector3(-sceneLighting.KeyLightDirection.X, sceneLighting.KeyLightDirection.Y, sceneLighting.KeyLightDirection.Z),
                        NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f)))
                    : NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f));
                frameCtx.MainLightColorLinear = sceneLighting != null
                    ? SanitizeColor(sceneLighting.KeyLightColor * (sceneLighting.UsingSceneLights ? 1f : 0.55f), maxChannel: 4f)
                    : new NumericsVector3(1.1f, 1.06f, 0.98f);
                frameCtx.AmbientEquatorLinear = sceneLighting != null
                    ? SanitizeColor(sceneLighting.AmbientColor, maxChannel: 2f)
                    : new NumericsVector3(0.28f, 0.30f, 0.34f);

                bool isHdrp = anyHdrpMaterial || sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
                frameCtx.IsHdrpScene = isHdrp;
                if (isHdrp)
                {
                    PrepareHdrpDirectionalLights(frameCtx);
                    ResolveHdrpFrameEnvironment(frameCtx, token);
                }
                else
                {
                    frameCtx.HdrpDirectionalLightCount = 0;
                    frameCtx.HasHdrpVolumeState = false;
                    frameCtx.HdrpExposureMultiplier = 1f;
                    frameCtx.HdrpInverseExposureMultiplier = 1f;
                    frameCtx.HasHdrpSky = false;
                    frameCtx.HdrpDeferredIblCube = default;
                    frameCtx.HdrpDeferredIblIntensity = 0f;
                }

                _device.ClearBindings();
                _device.ClearDepth(_depthTexture, 0f, clearStencil: true);

                bool drawSkyBackdrop = (anyTransparentSamplesCamera || anyOpaqueSamplesCamera)
                    && sceneLighting?.Environment?.ActiveRenderPipeline != PlayerRenderPipelineSettings.HighDefinition;
                if (drawSkyBackdrop)
                {
                    DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, _linearTargets);
                }
                else
                {
                    _device.ClearColor(_target, new NumericsVector4(0.20f, 0.22f, 0.26f, 0f));
                }
                if (anyOpaqueSamplesCamera)
                {
                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    CopyCameraDepth(depthViews);
                }

                var rendered = AcquireRenderedSet();
                RenderHdrpPrepass(_opaqueScratch, frameCtx, rendered, token);
                byte[] opaqueColors;
                float[] opaqueDepth;

                if (useHdrTarget && anyBuiltinOpaque)
                {
                    for (int i = 0; i < _opaqueScratch.Count; i++)
                    {
                        var d = _opaqueScratch[i];
                        if (GetMaterialByKey(d.MaterialKey).IsLinear) _opaqueLinearScratch.Add(d);
                        else _opaqueGammaScratch.Add(d);
                    }

                    DrawLegacyList(_opaqueLinearScratch, transparentPass: false);
                    DrawDeferredOpaques(frameCtx, rendered, token);
                    _device.ClearBindings();

                    int pixelCount = checked(width * height);
                    var srpHdr = ReadRawHdrPixelsCopy(_target, width, height);
                    var srpDepth = ReadDepthPixels(_depthTexture, width, height);
                    opaqueColors = ResolveHdrToRgba8(srpHdr, pixelCount, transparent: false);

                    _device.ClearColor(_target, NumericsVector4.Zero);
                    DrawLegacyList(_opaqueGammaScratch, transparentPass: false);
                    _device.ClearBindings();

                    var builtinHdr = ReadRawHdrPixelsView(_target, width, height);
                    opaqueDepth = ReadDepthPixels(_depthTexture, width, height);

                    for (int i = 0; i < pixelCount; i++)
                    {
                        if (opaqueDepth[i] < srpDepth[i] - 1e-6f)
                        {
                            int o = i * 4;
                            float r = Math.Clamp((float)builtinHdr[o], 0f, 1f);
                            float g = Math.Clamp((float)builtinHdr[o + 1], 0f, 1f);
                            float b = Math.Clamp((float)builtinHdr[o + 2], 0f, 1f);
                            float a = Math.Clamp((float)builtinHdr[o + 3], 0f, 1f);
                            opaqueColors[o] = ToByte(r);
                            opaqueColors[o + 1] = ToByte(g);
                            opaqueColors[o + 2] = ToByte(b);
                            opaqueColors[o + 3] = ToByte(a);

                            if (anyTransparentSamplesCamera)
                            {
                                srpHdr[o] = (Half)SrgbToLinearChannel(r);
                                srpHdr[o + 1] = (Half)SrgbToLinearChannel(g);
                                srpHdr[o + 2] = (Half)SrgbToLinearChannel(b);
                                srpHdr[o + 3] = (Half)1f;
                            }
                        }
                    }

                    if (anyTransparentSamplesCamera)
                    {
                        _device.UpdateTexture2D(_opaqueCopy.Image, MemoryMarshal.AsBytes(srpHdr.AsSpan()), checked(width * 8));
                        CopyCameraDepth(depthViews);
                    }

                    if (_transparentScratch.Count == 0)
                    {
                        return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered);
                    }
                }
                else
                {
                    DrawLegacyList(_opaqueScratch, transparentPass: false);
                    DrawDeferredOpaques(frameCtx, rendered, token);
                    _device.ClearBindings();

                    if (_transparentScratch.Count == 0)
                    {
                        var colors = useHdrTarget
                            ? ReadHdrColorPixels(_target, width, height, transparent: false)
                            : _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                        var depth = ReadDepthPixels(_depthTexture, width, height);
                        return new Scene3DShaderFrame(width, height, colors, depth, rendered);
                    }

                    if (anyTransparentSamplesCamera)
                    {
                        _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                        CopyCameraDepth(depthViews);
                    }

                    opaqueColors = useHdrTarget
                        ? ReadHdrColorPixels(_target, width, height, transparent: false)
                        : _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                    opaqueDepth = ReadDepthPixels(_depthTexture, width, height);
                }

                _device.ClearBindings();
                _device.ClearColor(_target, NumericsVector4.Zero);
                DrawLegacyList(_transparentScratch, transparentPass: true);

                byte[]? transparentColors = null;
                float[]? transparentDepth = null;
                if (_drawnTransparentsScratch.Count > 0)
                {
                    bool anyLinearTransparent = false;
                    bool anyUnblendedSkipsDepth = false;
                    bool anyTransparentSkipsDepth = false;

                    for (int i = 0; i < _drawnTransparentsScratch.Count; i++)
                    {
                        var entry = _drawnTransparentsScratch[i];
                        var state = entry.Pass.Operation.Pass.State;
                        bool skipsDepth = state.ZTest is ShaderPreviewDepth.Always or ShaderPreviewDepth.Off;
                        anyLinearTransparent |= entry.Material.IsLinear;
                        anyTransparentSkipsDepth |= skipsDepth;

                        if (!HasColorBlending(state))
                        {
                            _drawnUnblendedTransparentsScratch.Add(entry);
                            anyUnblendedSkipsDepth |= skipsDepth;
                        }
                        else
                        {
                            _drawnBlendedTransparentsScratch.Add(entry);
                        }
                    }

                    _device.ClearBindings();
                    _device.ClearDepth(_transparentDepthTexture, 0f);

                    float[]? unblendedDepth = null;
                    if (_drawnUnblendedTransparentsScratch.Count > 0)
                    {
                        DrawTransparentDepthOnly(_drawnUnblendedTransparentsScratch);
                        _device.ClearBindings();
                        unblendedDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                        if (!anyUnblendedSkipsDepth) CullOccludedTransparentDepth(unblendedDepth, opaqueDepth);

                        if (_drawnBlendedTransparentsScratch.Count > 0)
                        {
                            DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                            _device.ClearBindings();
                            transparentDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                            if (!anyTransparentSkipsDepth) CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                        }
                        else
                        {
                            transparentDepth = unblendedDepth;
                        }
                    }
                    else
                    {
                        DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                        _device.ClearBindings();
                        transparentDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                        if (!anyTransparentSkipsDepth) CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                    }

                    if (useHdrTarget)
                    {
                        if (anyLinearTransparent)
                        {
                            transparentColors = ReadHdrColorPixels(_target, width, height, transparent: true, unblendedDepth: unblendedDepth);
                        }
                        else
                        {
                            var gammaHdr = ReadRawHdrPixelsView(_target, width, height);
                            int pixelCount = checked(width * height);
                            transparentColors = new byte[checked(pixelCount * 4)];
                            for (int i = 0; i < pixelCount; i++)
                            {
                                int o = i * 4;
                                transparentColors[o] = ToByte((float)gammaHdr[o]);
                                transparentColors[o + 1] = ToByte((float)gammaHdr[o + 1]);
                                transparentColors[o + 2] = ToByte((float)gammaHdr[o + 2]);
                                transparentColors[o + 3] = ToByte((float)gammaHdr[o + 3]);
                            }
                            if (unblendedDepth != null) PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                        }
                    }
                    else
                    {
                        transparentColors = _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                        if (unblendedDepth != null) PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                    }
                }

                return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered, transparentColors, transparentDepth);

                void DrawLegacyList(List<Scene3DShaderDraw> list, bool transparentPass)
                {
                    var bindState = default(PassBindState);
                    bindState.LastLightmapIndex = int.MinValue;
                    bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;

                    for (int i = 0; i < list.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = list[i];
                        var material = GetMaterialByKey(item.MaterialKey);
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        bool drawn = false;
                        var matrixCache = new DrawMatrixCache
                        {
                            World = item.WorldUnity,
                            IsMirrored = IsMirroredTransform(item.WorldUnity)
                        };
                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        drawCtx.LightmapST = new NumericsVector4(1f, 1f, 0f, 0f);

                        long legacyDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var compiledPass = material.Passes[passIdx];
                            try
                            {
                                DrawRealObject(
                                    _target,
                                    material,
                                    compiledPass,
                                    in mesh,
                                    ref matrixCache,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    useOverlayTransparentBlend: transparentPass,
                                    rebindPerDrawCbSlot,
                                    drawSeq: legacyDrawSeq);
                                drawn = true;
                                if (transparentPass)
                                {
                                    _drawnTransparentsScratch.Add((item, material, compiledPass));
                                }
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn)
                        {
                            rendered.Add(item.ItemIndex);
                        }
                    }
                }

                void DrawTransparentDepthOnly(List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> drawnOperations)
                {
                    var bindState = default(PassBindState);
                    bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;

                    for (int i = 0; i < drawnOperations.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var (item, material, compiledPass) = drawnOperations[i];
                        var pass = compiledPass.Operation.Pass;
                        bool isMirrored = IsMirroredTransform(item.WorldUnity);
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        var depthLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, compiledPass.Gpu.CanUseSplitDepth20);
                        var depthPipeline = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise: !isMirrored, depthLayout);

                        if (!bindState.HasPipeline || bindState.LastPipeline != depthPipeline)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _transparentDepthTexture,
                                Pipeline: depthPipeline,
                                ViewportX: 0,
                                ViewportY: 0,
                                ViewportWidth: width,
                                ViewportHeight: height));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = depthPipeline;
                        }

                        var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, depthLayout, topology, ref bindState);

                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                        {
                            EnsureMaterialFrameValues(material, frameCtx);
                            BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                compiledPass.Gpu.UnusedVertexParameter, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            if (compiledPass.Hull != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            if (compiledPass.Domain != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            if (compiledPass.Geometry != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            bindState.LastMaterialPass = compiledPass;
                        }

                        if (compiledPass.Vertex.PerDrawBuffers.Length > 0
                            || (compiledPass.Hull?.PerDrawBuffers.Length > 0)
                            || (compiledPass.Domain?.PerDrawBuffers.Length > 0)
                            || (compiledPass.Geometry?.PerDrawBuffers.Length > 0))
                        {
                            var matrixCache = new DrawMatrixCache
                            {
                                World = item.WorldUnity,
                                IsMirrored = isMirrored
                            };
                            long transDepthDrawSeq = ++_drawSeq;
                            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                            {
                                UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                            {
                                UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                            {
                                UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                        }

                        _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    }
                }
            }
        }

        private ReadOnlySpan<Half> ReadRawHdrPixelsView(GpuTextureHandle colorTarget, int width, int height)
        {
            int halfCount = checked(width * height * 4);
            if (_device is D3D11PreviewDevice d3d11)
            {
                if (_hdrReadbackScratch == null || _hdrReadbackScratch.Length < halfCount)
                {
                    _hdrReadbackScratch = new Half[halfCount];
                }
                var span = _hdrReadbackScratch.AsSpan(0, halfCount);
                d3d11.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(span));
                return span;
            }

            var bytes = _device.ReadPixels(colorTarget, width, height, PreviewTextureFormat.Rgba16Float);
            return MemoryMarshal.Cast<byte, Half>(bytes);
        }

        private Half[] ReadRawHdrPixelsCopy(GpuTextureHandle colorTarget, int width, int height)
        {
            int halfCount = checked(width * height * 4);
            var copy = new Half[halfCount];
            if (_device is D3D11PreviewDevice d3d11)
            {
                d3d11.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(copy.AsSpan()));
                return copy;
            }

            var bytes = _device.ReadPixels(colorTarget, width, height, PreviewTextureFormat.Rgba16Float);
            MemoryMarshal.Cast<byte, Half>(bytes).CopyTo(copy);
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
            float[] depth;
            if (_device is D3D11PreviewDevice d3d11)
            {
                depth = new float[checked(width * height)];
                d3d11.ReadPixelsInto(depthTarget, width, height, PreviewTextureFormat.Depth32Float, MemoryMarshal.AsBytes(depth.AsSpan()));
            }
            else
            {
                var depthBytes = _device.ReadPixels(depthTarget, width, height, PreviewTextureFormat.Depth32Float);
                depth = MemoryMarshal.Cast<byte, float>(depthBytes).ToArray();
            }

            for (int i = 0; i < depth.Length; i++)
            {
                float rev = depth[i];
                depth[i] = float.IsFinite(rev) ? Math.Clamp(1f - rev, 0f, 1f) : 1f;
            }

            return depth;
        }

        private SharedFrameValuesEntry GetOrCreateSharedFrameValues(
            bool isLinear,
            IReadOnlySet<string> cameraTextures,
            IReadOnlySet<string>? grabTextures)
        {
            string key;
            string[] names;
            if (cameraTextures.Count == 0 && (grabTextures == null || grabTextures.Count == 0))
            {
                key = isLinear ? "L" : "G";
                names = Array.Empty<string>();
            }
            else
            {
                var set = new HashSet<string>(cameraTextures, StringComparer.Ordinal);
                if (grabTextures != null)
                {
                    set.UnionWith(grabTextures);
                }
                names = set.ToArray();
                Array.Sort(names, StringComparer.Ordinal);
                key = (isLinear ? "L\0" : "G\0") + string.Join('\0', names);
            }

            if (!_sharedFrameValues.TryGetValue(key, out var entry))
            {
                var values = new Dictionary<string, NumericsVector4>(64 + names.Length * 2, StringComparer.Ordinal);
                PopulateLegacyFrameValuesFromNames(values, names, isLinear, ProbeTargetSize, ProbeTargetSize,
                    ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
                entry = new SharedFrameValuesEntry(isLinear, names, values);
                _sharedFrameValues.Add(key, entry);
            }

            return entry;
        }

        private static void PopulateLegacyFrameValues(
            Dictionary<string, NumericsVector4> values,
            ShaderPreviewScene scene,
            bool isLinear,
            int width,
            int height,
            float near,
            float far,
            Scene3DEffectiveLighting? sceneLighting,
            IReadOnlySet<string>? grabTextures = null)
        {
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, near, far, 1f / far);
            values["_ZBufferParams"] = ReversedDepthParameters(near, far);
            foreach (string name in scene.CameraTextures)
            {
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }
            if (grabTextures != null)
            {
                foreach (string name in grabTextures)
                {
                    values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                    values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
                }
            }

            if (sceneLighting != null)
            {
                ApplyLegacyDynamicLightingValues(values, sceneLighting, isLinear);
            }
            else
            {
                for (int i = 0; i < DynamicLightingKeys.Length; i++)
                {
                    values.Remove(DynamicLightingKeys[i]);
                }
            }
        }

        private static void PopulateLegacyFrameValuesFromNames(
            Dictionary<string, NumericsVector4> values,
            string[] cameraAndGrabTextures,
            bool isLinear,
            int width,
            int height,
            float near,
            float far,
            Scene3DEffectiveLighting? sceneLighting)
        {
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, near, far, 1f / far);
            values["_ZBufferParams"] = ReversedDepthParameters(near, far);
            for (int i = 0; i < cameraAndGrabTextures.Length; i++)
            {
                string name = cameraAndGrabTextures[i];
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            if (sceneLighting != null)
            {
                ApplyLegacyDynamicLightingValues(values, sceneLighting, isLinear);
            }
            else
            {
                for (int i = 0; i < DynamicLightingKeys.Length; i++)
                {
                    values.Remove(DynamicLightingKeys[i]);
                }
            }
        }

        private static void PopulateUnifiedFrameValuesFromNames(
            Dictionary<string, NumericsVector4> values,
            string[] cameraAndGrabTextures,
            bool isLinear,
            SceneFrameContext frameCtx)
        {
            int width = frameCtx.Width;
            int height = frameCtx.Height;
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, frameCtx.Near, frameCtx.Far, 1f / frameCtx.Far);
            values["_ZBufferParams"] = ReversedDepthParameters(frameCtx.Near, frameCtx.Far);
            for (int i = 0; i < cameraAndGrabTextures.Length; i++)
            {
                string name = cameraAndGrabTextures[i];
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            var mainColor = isLinear ? frameCtx.MainLightColorLinear : frameCtx.MainLightColorGamma;
            var mainInfo = frameCtx.SceneLighting?.MainLightInfo;
            values["_MainLightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_MainLightColor"] = new NumericsVector4(mainColor, mainInfo?.IsSubtractive == true ? 0f : 1f);
            var mainOcc = mainInfo != null && mainInfo.OcclusionMaskChannel >= 0 && mainInfo.OcclusionProbeChannels != NumericsVector4.Zero
                ? mainInfo.OcclusionProbeChannels
                : UrpRenderPipelineProvider.DefaultOcclusionProbeChannel;
            values["_MainLightOcclusionProbes"] = mainOcc;
            values["_MainLightOcclusionProbesChannel"] = mainOcc;
            values["_WorldSpaceLightPos0"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_LightColor0"] = new NumericsVector4(mainColor, 1f);

            // Real L2/Trilight/Flat/Studio SH
            var sh = frameCtx.AmbientSh;
            values["unity_SHAr"] = sh.ShAr;
            values["unity_SHAg"] = sh.ShAg;
            values["unity_SHAb"] = sh.ShAb;
            values["unity_SHBr"] = sh.ShBr;
            values["unity_SHBg"] = sh.ShBg;
            values["unity_SHBb"] = sh.ShBb;
            values["unity_SHC"] = sh.ShC;

            var skyUniform = isLinear ? frameCtx.AmbientSkyLinear : ToSrgbVector(frameCtx.AmbientSkyLinear);
            var eqUniform = isLinear ? frameCtx.AmbientEquatorLinear : ToSrgbVector(frameCtx.AmbientEquatorLinear);
            var gndUniform = isLinear ? frameCtx.AmbientGroundLinear : ToSrgbVector(frameCtx.AmbientGroundLinear);
            values["unity_AmbientSky"] = new NumericsVector4(skyUniform, 1f);
            values["unity_AmbientEquator"] = new NumericsVector4(eqUniform, 1f);
            values["unity_AmbientGround"] = new NumericsVector4(gndUniform, 1f);
            values["glstate_lightmodel_ambient"] = new NumericsVector4(eqUniform, 1f);
            values["UNITY_LIGHTMODEL_AMBIENT"] = new NumericsVector4(eqUniform, 1f);
            values["_GlossyEnvironmentColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);
            values["glossyEnvironmentColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);
            values["unity_IndirectSpecColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);

            // Fog
            values["unity_FogParams"] = isLinear ? frameCtx.FogParamsLinear : frameCtx.FogParamsGamma;
            values["unity_FogColor"] = isLinear ? frameCtx.FogColorLinear : frameCtx.FogColorGamma;

            // Main light shadows & single-cascade split sphere
            var ps = frameCtx.PackedShadows;
            values["_MainLightShadowParams"] = frameCtx.ShadowActive ? ps.ShadowParams : NumericsVector4.Zero;
            values["_MainLightShadowmapSize"] = ps.ShadowmapSize;
            values["_MainLightShadowOffset0"] = ps.ShadowOffset0;
            values["_MainLightShadowOffset1"] = ps.ShadowOffset1;
            values["_MainLightShadowOffset2"] = ps.ShadowOffset2;
            values["_MainLightShadowOffset3"] = ps.ShadowOffset3;
            values["_CascadeShadowSplitSpheres0"] = ps.CascadeSplitSphere0;
            values["_CascadeShadowSplitSpheres1"] = ps.CascadeSplitSphere1;
            values["_CascadeShadowSplitSpheres2"] = ps.CascadeSplitSphere2;
            values["_CascadeShadowSplitSpheres3"] = ps.CascadeSplitSphere3;
            values["_CascadeShadowSplitSphereRadii"] = ps.CascadeSplitSphereRadii;

            // Built-in shadow data: _LightShadowData.x = 1 - shadowStrength
            float biShadowUnshadowed = frameCtx.ShadowActive ? Math.Clamp(1f - frameCtx.MainLightShadowStrength, 0f, 1f) : 1f;
            values["_LightShadowData"] = new NumericsVector4(biShadowUnshadowed, 0f, 0f, 0f);
            values["unity_ShadowFadeCenterAndType"] = NumericsVector4.Zero;
            values["_LightSplitsNear"] = new NumericsVector4(frameCtx.Near, frameCtx.Far, frameCtx.Far, frameCtx.Far);
            values["_LightSplitsFar"] = new NumericsVector4(frameCtx.Far, 0f, 0f, 0f);
            if (frameCtx.SceneLighting?.Environment is { HasRenderSettings: true } env)
            {
                var sub = isLinear ? SrgbVectorToLinear(env.SubtractiveShadowColor) : env.SubtractiveShadowColor;
                values["_SubtractiveShadowColor"] = new NumericsVector4(sub, 1f);
            }
            else
            {
                values.Remove("_SubtractiveShadowColor");
            }

            // Additional lights count + Forward+ params
            values["_AdditionalLightsCount"] = new NumericsVector4(
                Math.Min(frameCtx.PackedAdditionalLinear.Count, UrpRenderPipelineProvider.MaxPerObjectAdditionalLights), 0f, 0f, 0f);
            values["_FPParams0"] = frameCtx.PackedAdditionalLinear.FpParams0;
            values["_FPParams1"] = frameCtx.PackedAdditionalLinear.FpParams1;
            values["_FPParams2"] = frameCtx.PackedAdditionalLinear.FpParams2;

            // Default environment SpecCube HDR (per-draw probe overrides via PerDrawVectorKind.SpecCube0Hdr/SpecCube1Hdr when declared per-draw)
            var defaultSpecHdr = isLinear ? frameCtx.DefaultSpecCubeHdrLinear : frameCtx.DefaultSpecCubeHdrGamma;
            values["unity_SpecCube0_HDR"] = defaultSpecHdr;
            values["unity_SpecCube1_HDR"] = defaultSpecHdr;
            values["_GlossyEnvironmentCubeMap_HDR"] = isLinear ? frameCtx.DefaultSpecCubeHdrLinear : frameCtx.DefaultSpecCubeHdrGamma;
        }

        private static void ApplyLegacyDynamicLightingValues(
            Dictionary<string, NumericsVector4> values,
            Scene3DEffectiveLighting lighting,
            bool isLinear)
        {
            var keyDirUnity = NormalizeDirectionOrDefault(
                new NumericsVector3(-lighting.KeyLightDirection.X, lighting.KeyLightDirection.Y, lighting.KeyLightDirection.Z),
                NumericsVector3.Normalize(new NumericsVector3(-0.50f, 0.78f, 0.38f)));
            var fillDirUnity = NormalizeDirectionOrDefault(
                new NumericsVector3(-lighting.FillLightDirection.X, lighting.FillLightDirection.Y, lighting.FillLightDirection.Z),
                NumericsVector3.Normalize(new NumericsVector3(0.62f, 0.45f, -0.58f)));

            float keyScale = lighting.UsingSceneLights ? 1f : 0.55f;
            var mainLightColor = SanitizeColor(lighting.KeyLightColor * keyScale, maxChannel: 4f);
            var fillColor = SanitizeColor(lighting.FillLightColor * 0.55f, maxChannel: 2f);
            var ambient = SanitizeColor(lighting.AmbientColor, maxChannel: 2f);

            var skyLinear = ambient * new NumericsVector3(1.05f, 1.15f, 1.32f);
            var groundLinear = ambient * new NumericsVector3(0.55f, 0.52f, 0.48f);
            var equatorLinear = (skyLinear + groundLinear) * 0.5f;
            var shL0 = equatorLinear;
            var shL1Y = (skyLinear - groundLinear) * 0.5f;
            var fillSh = fillColor * 0.18f;

            values["_MainLightPosition"] = new NumericsVector4(keyDirUnity, 0f);
            values["_MainLightColor"] = new NumericsVector4(mainLightColor, 1f);
            values["_WorldSpaceLightPos0"] = new NumericsVector4(keyDirUnity, 0f);
            values["_LightColor0"] = new NumericsVector4(mainLightColor, 1f);

            values["unity_SHAr"] = new NumericsVector4(fillDirUnity.X * fillSh.X, shL1Y.X + fillDirUnity.Y * fillSh.X, fillDirUnity.Z * fillSh.X, shL0.X + fillSh.X);
            values["unity_SHAg"] = new NumericsVector4(fillDirUnity.X * fillSh.Y, shL1Y.Y + fillDirUnity.Y * fillSh.Y, fillDirUnity.Z * fillSh.Y, shL0.Y + fillSh.Y);
            values["unity_SHAb"] = new NumericsVector4(fillDirUnity.X * fillSh.Z, shL1Y.Z + fillDirUnity.Y * fillSh.Z, fillDirUnity.Z * fillSh.Z, shL0.Z + fillSh.Z);
            values["unity_SHBr"] = NumericsVector4.Zero;
            values["unity_SHBg"] = NumericsVector4.Zero;
            values["unity_SHBb"] = NumericsVector4.Zero;
            values["unity_SHC"] = NumericsVector4.Zero;

            var skyUniform = isLinear ? skyLinear : ToSrgbVector(skyLinear);
            var equatorUniform = isLinear ? equatorLinear : ToSrgbVector(equatorLinear);
            var groundUniform = isLinear ? groundLinear : ToSrgbVector(groundLinear);

            values["unity_AmbientSky"] = new NumericsVector4(skyUniform, 1f);
            values["unity_AmbientEquator"] = new NumericsVector4(equatorUniform, 1f);
            values["unity_AmbientGround"] = new NumericsVector4(groundUniform, 1f);
            values["glstate_lightmodel_ambient"] = new NumericsVector4(equatorUniform, 1f);
            values["UNITY_LIGHTMODEL_AMBIENT"] = new NumericsVector4(equatorUniform, 1f);
            values["_GlossyEnvironmentColor"] = new NumericsVector4(equatorLinear, 1f);
            values["glossyEnvironmentColor"] = new NumericsVector4(equatorLinear, 1f);
            values["unity_IndirectSpecColor"] = new NumericsVector4(equatorLinear, 1f);
        }

        private static NumericsVector3 NormalizeDirectionOrDefault(NumericsVector3 dir, NumericsVector3 fallback)
        {
            float lenSq = dir.LengthSquared();
            if (!float.IsFinite(lenSq) || lenSq <= 1e-8f)
            {
                return fallback;
            }
            return dir / MathF.Sqrt(lenSq);
        }

        private static NumericsVector3 SanitizeColor(NumericsVector3 color, float maxChannel) => new(
            float.IsFinite(color.X) ? Math.Clamp(color.X, 0f, maxChannel) : 0f,
            float.IsFinite(color.Y) ? Math.Clamp(color.Y, 0f, maxChannel) : 0f,
            float.IsFinite(color.Z) ? Math.Clamp(color.Z, 0f, maxChannel) : 0f);

        private static NumericsVector3 ToSrgbVector(NumericsVector3 linear) => new(
            LinearToSrgbChannel(linear.X),
            LinearToSrgbChannel(linear.Y),
            LinearToSrgbChannel(linear.Z));

        private static void EnsureMaterialFrameValues(SceneMaterial material, SceneFrameContext frameCtx)
        {
            var shared = material.SharedFrameValues;
            bool unified = frameCtx.Options.UnifiedMode;
            if (shared.LastUpdatedFrameId != frameCtx.FrameId || shared.LastUnifiedMode != unified)
            {
                shared.LastUpdatedFrameId = frameCtx.FrameId;
                shared.LastUnifiedMode = unified;
                if (unified)
                {
                    PopulateUnifiedFrameValuesFromNames(shared.Values, shared.CameraAndGrabTextures, shared.IsLinear, frameCtx);
                }
                else
                {
                    PopulateLegacyFrameValuesFromNames(shared.Values, shared.CameraAndGrabTextures, shared.IsLinear,
                        frameCtx.Width, frameCtx.Height, frameCtx.Near, frameCtx.Far, frameCtx.SceneLighting);
                }
            }

            if (!material.HasOwnPassValues || material.LastFrameValuesId == frameCtx.FrameId)
            {
                return;
            }

            material.LastFrameValuesId = frameCtx.FrameId;
            for (int i = 0; i < material.Passes.Length; i++)
            {
                var compiledPass = material.Passes[i];
                if (compiledPass.OwnValuesTarget is { } ownTarget)
                {
                    ownTarget.Clear();
                    foreach (var (k, v) in shared.Values)
                    {
                        ownTarget[k] = v;
                    }
                    if (compiledPass.Operation.Values is { Count: > 0 } ownValues)
                    {
                        foreach (var (vName, vVal) in ownValues)
                        {
                            ownTarget[vName] = vVal;
                        }
                    }
                }
            }
        }

        private void DrawRealObject(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass compiledPass,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool useOverlayTransparentBlend,
            bool rebindPerDrawCbSlot,
            GpuTextureHandle secondaryColorTarget = default,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets = null,
            long drawSeq = 0, bool depthOnly = false)
        {
            int unusedCursor = 0;
            DrawRealObjectCore(
                colorTarget, material, compiledPass, in mesh, ref matrixCache, ref bindState, frameCtx, ref drawCtx,
                useOverlayTransparentBlend, rebindPerDrawCbSlot, secondaryColorTarget, additionalColorTargets,
                drawSeq, depthOnly, useRingSlices: false, ref unusedCursor);
        }

        private void DrawRealObjectCore(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass compiledPass,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool useOverlayTransparentBlend,
            bool rebindPerDrawCbSlot,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool useRingSlices,
            ref int ringSliceCursor)
        {
            var pass = compiledPass.Operation.Pass;
            bool frontCounterClockwise = !matrixCache.IsMirrored;
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: depthOnly, compiledPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(compiledPass, frontCounterClockwise, layout);
            }
            else if (!useOverlayTransparentBlend
                && _hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = useOverlayTransparentBlend
                    ? GetTransparentPipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout)
                    : GetOpaquePipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: secondaryColorTarget,
                    AdditionalColorTargets: additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            BindMeshGeometry(in mesh, layout, topology, ref bindState);

            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);

                BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                if (bindFragment)
                    BindCompiledStageResources(material, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                if (compiledPass.Geometry != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                }
                if (compiledPass.Hull != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                }
                if (compiledPass.Domain != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                }
                bindState.LastMaterialPass = compiledPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = drawCtx.SpecCube1.Image;
            }
            else if (compiledPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx
                    || bindState.LastSpecCubeImage != drawCtx.SpecCube.Image
                    || bindState.LastSpecCube1Image != drawCtx.SpecCube1.Image))
            {
                RebindDynamicPerDrawTextures(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in drawCtx);
                if (bindFragment)
                    RebindDynamicPerDrawTextures(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in drawCtx);
                if (compiledPass.Geometry != null) RebindDynamicPerDrawTextures(compiledPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in drawCtx);
                if (compiledPass.Hull != null) RebindDynamicPerDrawTextures(compiledPass.Hull, ShaderPreviewProgramKind.Hull, frameCtx, in drawCtx);
                if (compiledPass.Domain != null) RebindDynamicPerDrawTextures(compiledPass.Domain, ShaderPreviewProgramKind.Domain, frameCtx, in drawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = drawCtx.SpecCube1.Image;
            }

            if (useRingSlices)
            {
                if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    BindStagePerDrawBuffersFromRing(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (bindFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    BindStagePerDrawBuffersFromRing(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } rgs)
                {
                    BindStagePerDrawBuffersFromRing(rgs, ShaderPreviewProgramKind.Geometry, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } rhs)
                {
                    BindStagePerDrawBuffersFromRing(rhs, ShaderPreviewProgramKind.Hull, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } rds)
                {
                    BindStagePerDrawBuffersFromRing(rds, ShaderPreviewProgramKind.Domain, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
            }
            else
            {
                if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
                if (bindFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
                if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                {
                    UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
                if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                {
                    UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
                if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                {
                    UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
            }

            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
            LastFrameDrawCallCount++;
        }

        private void DrawInstancedRealBatchCore(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass instPass,
            in SceneMesh mesh,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool rebindPerDrawCbSlot,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool useRingSlices,
            ref int ringSliceCursor,
            ReadOnlySpan<int> indexMap = default)
        {
            var pass = instPass.Operation.Pass;
            bool frontCounterClockwise = !isMirrored;
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: depthOnly, instPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(instPass, frontCounterClockwise, layout);
            }
            else if (_hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = GetOpaquePipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: secondaryColorTarget,
                    AdditionalColorTargets: additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, instPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);

                BindCompiledStageResources(material, instPass, instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    instPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, useRingSlices);
                if (bindFragment)
                {
                    BindCompiledStageResources(material, instPass, instPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, useRingSlices);
                }
                if (instPass.Geometry != null)
                {
                    BindCompiledStageResources(material, instPass, instPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, useRingSlices);
                }
                bindState.LastMaterialPass = instPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = firstDrawCtx.SpecCube1.Image;
            }
            else if (instPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx
                    || bindState.LastSpecCubeImage != firstDrawCtx.SpecCube.Image
                    || bindState.LastSpecCube1Image != firstDrawCtx.SpecCube1.Image))
            {
                RebindDynamicPerDrawTextures(instPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in firstDrawCtx);
                if (bindFragment)
                {
                    RebindDynamicPerDrawTextures(instPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in firstDrawCtx);
                }
                if (instPass.Geometry != null) RebindDynamicPerDrawTextures(instPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in firstDrawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = firstDrawCtx.SpecCube1.Image;
            }

            if (useRingSlices)
            {
                var firstMatrixCache = new DrawMatrixCache
                {
                    World = items[indexMap.IsEmpty ? startIndex : indexMap[startIndex]].WorldUnity,
                    IsMirrored = isMirrored
                };
                if (instPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    BindInstancedStagePerDrawBuffersFromRing(instPass.Vertex, ShaderPreviewProgramKind.Vertex, ref ringSliceCursor,
                        ref firstMatrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (bindFragment && instPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    BindInstancedStagePerDrawBuffersFromRing(instPass.Fragment, ShaderPreviewProgramKind.Pixel, ref ringSliceCursor,
                        ref firstMatrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (instPass.Geometry is { PerDrawBuffers.Length: > 0 } rgs)
                {
                    BindInstancedStagePerDrawBuffersFromRing(rgs, ShaderPreviewProgramKind.Geometry, ref ringSliceCursor,
                        ref firstMatrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
            }
            else
            {
                PopulateInstancedBatchMatrixCaches(items, startIndex, instanceCount, isMirrored, indexMap);
                if (instPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateInstancedStagePerDrawBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex, items, startIndex, instanceCount, isMirrored,
                        frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap);
                }
                if (bindFragment && instPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateInstancedStagePerDrawBuffers(instPass.Fragment, ShaderPreviewProgramKind.Pixel, items, startIndex, instanceCount, isMirrored,
                        frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap);
                }
                if (instPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                {
                    UpdateInstancedStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry, items, startIndex, instanceCount, isMirrored,
                        frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap);
                }
            }

            _device.DrawIndexedInstanced(mesh.Count, instanceCount, ResolveDrawStartIndex(in mesh), 0, 0);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += instanceCount;
        }

        private GpuGraphicsPipelineHandle GetOpaquePipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            if (frontCounterClockwise && vertexLayout == gpu.DefaultVertexLayout && gpu.Pipeline.IsValid)
            {
                return gpu.Pipeline;
            }

            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_opaquePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _opaquePipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetSinglePassHdrpGBufferPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_singlePassHdrpGBufferPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var singlePassState = pass.State with
            {
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, singlePassState, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _singlePassHdrpGBufferPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetTransparentPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_transparentPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var adjusted = AdjustTransparentOverlayBlend(pass.State);
            var pipeline = frontCounterClockwise && vertexLayout == gpu.DefaultVertexLayout && adjusted == pass.State && gpu.Pipeline.IsValid
                ? gpu.Pipeline
                : GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, adjusted, gpu.VertexAttributes,
                    depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                    geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                    targetFormats: gpu.ColorTargetFormats,
                    vertexLayout: vertexLayout);
            _transparentPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetForwardAddPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_forwardAddPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = pass.State with
            {
                ZWrite = false,
                ZTest = ShaderPreviewDepth.LEqual,
                Blend = true,
                Source = HasColorBlending(pass.State) ? pass.State.Source : ShaderPreviewBlend.One,
                Destination = HasColorBlending(pass.State) ? pass.State.Destination : ShaderPreviewBlend.One,
                Operation = ShaderPreviewBlendOp.Add
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, state, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                vertexLayout: vertexLayout);
            _forwardAddPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetDepthOnlyPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_depthOnlyPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var depthState = new ShaderPreviewState
            {
                Cull = pass.State.Cull,
                ZWrite = true,
                ZTest = ShaderPreviewDepth.LEqual,
                ZClip = pass.State.ZClip,
                OffsetFactor = pass.State.OffsetFactor,
                OffsetUnits = pass.State.OffsetUnits
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, fragment: null, depthState, gpu.VertexAttributes,
                depthOnly: true, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                vertexLayout: vertexLayout);
            _depthOnlyPipelines.Add(key, pipeline);
            return pipeline;
        }

        private void SetConstantBufferTracked(
            ref PassBindState bindState,
            bool trackBindState,
            ShaderPreviewProgramKind kind,
            int slot,
            GpuBufferHandle handle,
            bool forceRebind = false)
        {
            if (trackBindState && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11)
            {
                int id = handle.Id;
                if (kind == ShaderPreviewProgramKind.Vertex && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastVsCbIds[slot] == id)
                    {
                        return;
                    }
                    bindState.LastVsCbIds[slot] = id;
                }
                else if (kind == ShaderPreviewProgramKind.Pixel && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastPsCbIds[slot] == id)
                    {
                        return;
                    }
                    bindState.LastPsCbIds[slot] = id;
                }
            }
            _device.SetConstantBuffer(kind, slot, handle);
        }

        private static void PackConstantBufferForFrame(
            Span<byte> dest,
            CompiledConstantBuffer cb,
            ShaderPreviewScene scene,
            ShaderPreviewDraw frameDraw,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            IReadOnlySet<string> activeCaptures,
            float time,
            float deltaTime,
            SceneFrameContext frameCtx,
            ShaderPreviewParameter? unusedVertexParameter)
        {
            PackConstantBufferForFrameCore(dest, cb.Buffer, cb.UnifiedBindBuffer, cb.FramePatches, scene, frameDraw,
                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
        }

        private static void PackConstantBufferForFrameCore(
            Span<byte> dest,
            ShaderPreviewBuffer buffer,
            ShaderPreviewBuffer? unifiedBindBuffer,
            FramePatchSlot[]? framePatches,
            ShaderPreviewScene scene,
            ShaderPreviewDraw frameDraw,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            IReadOnlySet<string> activeCaptures,
            float time,
            float deltaTime,
            SceneFrameContext frameCtx,
            ShaderPreviewParameter? unusedVertexParameter)
        {
            bool unified = frameCtx.Options.UnifiedMode;
            var targetBuffer = unified && unifiedBindBuffer != null ? unifiedBindBuffer : buffer;
            if (targetBuffer.Parameters.Length > 0)
            {
                ShaderPreviewService.BindConstantsInto(
                    dest,
                    scene,
                    frameDraw,
                    targetBuffer,
                    view,
                    projection,
                    eye,
                    width,
                    height,
                    activeCaptures,
                    time,
                    deltaTime,
                    null,
                    null,
                    null,
                    null,
                    unusedVertexParameter);
            }
            else
            {
                dest.Clear();
            }

            if (unified && framePatches is { Length: > 0 })
            {
                ApplyFramePatches(dest, framePatches, frameCtx);
            }
        }

        private void BindCompiledStageResources(
            SceneMaterial material,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool skipRingPerDrawBind = false)
        {
            var unusedBindState = default(PassBindState);
            BindCompiledStageResourcesCore(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, material.GrabTextures,
                ref unusedBindState, trackBindState: false, skipRingPerDrawBind: skipRingPerDrawBind);
        }

        private void BindCompiledStageResources(
            SceneMaterial material,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            ref PassBindState bindState,
            bool skipRingPerDrawBind = false) =>
            BindCompiledStageResourcesCore(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, material.GrabTextures,
                ref bindState, trackBindState: true, skipRingPerDrawBind: skipRingPerDrawBind);

        private void BindCompiledStageResourcesRaw(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            IReadOnlySet<string>? captures = null)
        {
            var unusedBindState = default(PassBindState);
            BindCompiledStageResourcesCore(scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, captures,
                ref unusedBindState, trackBindState: false);
        }

        private void BindCompiledStageResourcesCore(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            IReadOnlySet<string>? captures,
            ref PassBindState bindState,
            bool trackBindState,
            bool skipRingPerDrawBind = false)
        {
            var activeCaptures = captures ?? NoCapturedTextures;
            var buffers = stage.Buffers;
            for (int i = 0; i < buffers.Length; i++)
            {
                var cb = buffers[i];
                if (cb.Frequency == BufferUpdateFrequency.PerFrame)
                {
                    if (cb.SharedPerFrame is { } shared)
                    {
                        if (shared.LastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrame(shared.ScratchData, cb, scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                            _device.UpdateBuffer<byte>(shared.GpuBuffer, shared.ScratchData);
                            shared.LastUpdatedFrameId = frameId;
                        }
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, shared.GpuBuffer);
                        continue;
                    }

                    if (cb.LastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrame(cb.ScratchData!, cb, scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                        if (cb.HasUniformInstancedArrays)
                        {
                            ReplicateUniformInstancedArrays(cb.ScratchData!, cb.UniformInstancedArrays!);
                        }
                        _device.UpdateBuffer<byte>(cb.GpuBuffer, cb.ScratchData!);
                        cb.LastUpdatedFrameId = frameId;
                    }
                }
                else if (cb.Frequency == BufferUpdateFrequency.PerDraw)
                {
                    if (cb.HasInstancedDynamicArrays)
                    {
                        if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                        {
                            RefreshInstancedDynamicBufferBaseData(cb, scene, compiledPass, unusedVertexParameter,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameId, frameCtx);
                        }
                        if (skipRingPerDrawBind)
                        {
                            continue;
                        }
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer);
                        continue;
                    }

                    if (cb.SharedShadowLayer is { } slGroup)
                    {
                        if (cb.NeedsFrameRefresh && slGroup.BaseLastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrame(slGroup.BaseData, cb, scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                            slGroup.BaseLastUpdatedFrameId = frameId;
                        }
                        // Bound in UpdateStagePerDrawBuffers once the draw's (shadowState, renderingLayerMask) variant is selected.
                        continue;
                    }

                    if (cb.SharedPerDraw is { } sharedPerDraw)
                    {
                        if (sharedPerDraw.NeedsFrameRefresh && sharedPerDraw.BaseLastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrameCore(sharedPerDraw.BaseData,
                                sharedPerDraw.MergedBuffer, sharedPerDraw.MergedUnifiedBindBuffer, sharedPerDraw.MergedFramePatches,
                                scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter: null);
                            sharedPerDraw.BaseLastUpdatedFrameId = frameId;
                        }
                    }
                    else if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrame(cb.BaseData!, cb, scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                        if (cb.HasUniformInstancedArrays)
                        {
                            ReplicateUniformInstancedArrays(cb.BaseData!, cb.UniformInstancedArrays!);
                        }
                        cb.LastUpdatedFrameId = frameId;
                    }

                    if (skipRingPerDrawBind && CanUseCbRingForInstancedBuffer(cb))
                    {
                        // Will be bound directly from the dynamic ring buffer via SetConstantBufferRange.
                        continue;
                    }
                }

                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer);
            }

            var structured = stage.StructuredBuffers;
            for (int i = 0; i < structured.Length; i++)
            {
                var sb = structured[i];
                var handle = ResolveStructuredBuffer(sb, frameCtx);
                _device.SetStructuredBuffer(kind, sb.Slot, handle);
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                var gpu = ResolveCompiledTexture(in tex, frameCtx, in drawCtx);
                _device.SetTexture(kind, tex.Slot, gpu.Image);
                if (tex.SamplerSlot >= 0)
                {
                    _device.SetSampler(kind, tex.SamplerSlot, gpu.Sampler);
                }
            }

            var samplers = stage.InlineSamplers;
            for (int i = 0; i < samplers.Length; i++)
            {
                var sampler = samplers[i];
                _device.SetSampler(kind, sampler.Slot, sampler.Sampler);
            }
        }

        private void RebindDynamicPerDrawTextures(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            if (!stage.UsesDynamicPerDrawTextures)
            {
                return;
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                if (tex.DynamicKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                    or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                {
                    var gpu = ResolveCompiledTexture(in tex, frameCtx, in drawCtx);
                    _device.SetTexture(kind, tex.Slot, gpu.Image);
                    if (tex.SamplerSlot >= 0)
                    {
                        _device.SetSampler(kind, tex.SamplerSlot, gpu.Sampler);
                    }
                }
            }
        }

        private GpuBufferHandle ResolveStructuredBuffer(in CompiledStructuredBinding sb, SceneFrameContext frameCtx)
        {
            if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalLights
                && _hdrpDirectionalLightsBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.DirectionalLightDataStride or HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17)
            {
                return GetOrUpdateHdrpDirectionalLightsBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalShadowData
                && _hdrpDirectionalShadowDataBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.DirectionalShadowDataStride or HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14)
            {
                return GetOrUpdateHdrpDirectionalShadowDataBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpShadowDatas
                && _hdrpShadowDatasBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.HdShadowDataStride or HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17)
            {
                return GetOrUpdateHdrpShadowDatasBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpPunctualLights
                && frameCtx.IsHdrpScene
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.PunctualLightDataStride)
            {
                return GetOrUpdateHdrpForwardLightDatasBuffer(frameCtx);
            }

            if (frameCtx.Options.UnifiedMode || frameCtx.HasDynamicAdditionalLights)
            {
                switch (sb.DynamicKind)
                {
                    case DynamicStructuredKind.AdditionalLights
                        when sb.DeclaredStride == 0 || sb.DeclaredStride >= UrpRenderPipelineProvider.AdditionalLightBufferStride:
                        return GetOrUpdateDynamicAdditionalLightsBuffer(frameCtx, sb.DeclaredStride);
                    case DynamicStructuredKind.ForwardPlusZBins
                        when _dynamicForwardPlusZBinSb.IsValid
                             && (sb.DeclaredStride == 0 || sb.DeclaredStride == 16):
                        return _dynamicForwardPlusZBinSb;
                    case DynamicStructuredKind.ForwardPlusTiles
                        when _dynamicForwardPlusTileSb.IsValid
                             && (sb.DeclaredStride == 0 || sb.DeclaredStride == 16):
                        return _dynamicForwardPlusTileSb;
                }
            }

            return sb.StaticBuffer;
        }

        private ShaderPreviewRenderer.GpuTexture ResolveCompiledTexture(
            in CompiledTextureBinding tex,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            switch (tex.DynamicKind)
            {
                case DynamicTextureKind.CameraOpaque:
                    return _opaqueCopy;
                case DynamicTextureKind.CameraDepth:
                    return _depthCopy;
                case DynamicTextureKind.CameraDepthArray:
                    return new(_depthArrayCopy, _depthCopy.Sampler);
                case >= DynamicTextureKind.HdrpDBuffer0 and <= DynamicTextureKind.HdrpDBuffer3:
                    return new(_hdrpDBuffer[(int)tex.DynamicKind - (int)DynamicTextureKind.HdrpDBuffer0], _depthCopy.Sampler);
                case DynamicTextureKind.DecalColor:
                case DynamicTextureKind.DecalNormal:
                    return new(_decalTargets[tex.DynamicKind], _depthCopy.Sampler);
                case DynamicTextureKind.MainLightShadowMap:
                    return frameCtx.ShadowActive && _shadowMap.IsValid
                        ? ShadowMapTextureWithComparisonSampler
                        : tex.StaticTexture;
                case DynamicTextureKind.ScreenSpaceShadowMap:
                    return frameCtx.ScreenSpaceShadowReady && _screenSpaceShadowTarget.IsValid
                        ? ScreenSpaceShadowTexture
                        : tex.StaticTexture;
                case DynamicTextureKind.ReflectionProbeAtlas:
                    return frameCtx.ReflectionAtlas?.Texture ?? tex.StaticTexture;
                case DynamicTextureKind.GlossyEnvironmentCube:
                    return frameCtx.DefaultSpecCube.Image.IsValid ? frameCtx.DefaultSpecCube : tex.StaticTexture;
                case DynamicTextureKind.SpecCube0:
                    if (drawCtx.SpecCube.Image.IsValid) return drawCtx.SpecCube;
                    if (frameCtx.DefaultSpecCube.Image.IsValid) return frameCtx.DefaultSpecCube;
                    return tex.StaticTexture;
                case DynamicTextureKind.SpecCube1:
                    if (drawCtx.SpecCube1.Image.IsValid) return drawCtx.SpecCube1;
                    if (drawCtx.SpecCube.Image.IsValid) return drawCtx.SpecCube;
                    if (frameCtx.DefaultSpecCube.Image.IsValid) return frameCtx.DefaultSpecCube;
                    return tex.StaticTexture;
                case >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2:
                {
                    int idx = (int)tex.DynamicKind - (int)DynamicTextureKind.UrpDBuffer0;
                    if (idx < _urpDBufferCount && _urpDBuffer[idx].IsValid)
                        return new(_urpDBuffer[idx], _depthCopy.Sampler);
                    if (_decalTargets.TryGetValue(tex.DynamicKind, out var fallbackDb) && fallbackDb.IsValid)
                        return new(fallbackDb, _depthCopy.Sampler);
                    return tex.StaticTexture;
                }
                case DynamicTextureKind.UrpCameraNormals:
                    return frameCtx.UrpDepthNormalsReady && _urpCameraNormalsTexture.IsValid
                        ? new(_urpCameraNormalsTexture, _depthCopy.Sampler)
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : _urpCameraNormalsTexture.IsValid
                                ? new(_urpCameraNormalsTexture, _depthCopy.Sampler)
                                : new(EnsureHdrpWhite2D(), _depthCopy.Sampler);
                case DynamicTextureKind.UrpRenderingLayers:
                    return frameCtx.UrpRenderingLayersReady && _urpRenderingLayersTexture.IsValid
                        ? new(_urpRenderingLayersTexture, _depthCopy.Sampler)
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureHdrpWhite2D(), _depthCopy.Sampler);
                case DynamicTextureKind.UrpScreenSpaceOcclusion:
                    return frameCtx.UrpSsaoReady && _urpAoTexture.IsValid
                        ? new(_urpAoTexture, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureHdrpWhite2D(), EnsureLinearClampSampler());
                case DynamicTextureKind.Lightmap:
                    return drawCtx.Lightmap is { Color.Image.IsValid: true } lmColor
                        ? lmColor.Color
                        : tex.StaticTexture;
                case DynamicTextureKind.LightmapDir:
                    return drawCtx.Lightmap is { Dir.Image.IsValid: true } lmDir
                        ? lmDir.Dir
                        : tex.StaticTexture;
                case DynamicTextureKind.ShadowMask:
                    return drawCtx.Lightmap is { ShadowMask.Image.IsValid: true } lmMask
                        ? lmMask.ShadowMask
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpExposure:
                    return _hdrpExposureTexture.IsValid
                        ? new(_hdrpExposureTexture, _hdrpPointClampSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpSkyCubeArray:
                    return frameCtx.HdrpSkyCubeArray.IsValid
                        ? new(frameCtx.HdrpSkyCubeArray, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpSkyCube:
                    return frameCtx.HdrpSkyCube.IsValid
                        ? new(frameCtx.HdrpSkyCube, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCascadeShadowAtlas:
                    return frameCtx.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                        ? new(_hdrpCascadeShadowAtlas, _hdrpShadowComparisonSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpPunctualShadowAtlas:
                    return frameCtx.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                        ? new(_hdrpPunctualShadowAtlas, _hdrpShadowComparisonSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpDecalPrepass:
                    return frameCtx.HdrpDecalPrepassActive && _hdrpDecalPrepassTexture.IsValid
                        ? new(_hdrpDecalPrepassTexture, _depthCopy.Sampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCookieAtlas:
                    return _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                        ? new(_hdrpCookieAtlas, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpAmbientOcclusion:
                    return frameCtx.HdrpSsaoReady && _hdrpAoTexture.IsValid
                        ? new(_hdrpAoTexture, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                default:
                    return tex.StaticTexture;
            }
        }

        private static void ApplyFramePatches(Span<byte> dest, FramePatchSlot[] patches, SceneFrameContext frameCtx)
        {
            var packedAdd = frameCtx.PackedAdditionalLinear;
            var defaultPos = new NumericsVector4(0f, 1f, 0f, 0f);
            var defaultColor = NumericsVector4.Zero;
            var defaultAtten = new NumericsVector4(0f, 1f, 0f, 1f);
            var defaultSpot = new NumericsVector4(0f, 0f, 1f, 0f);
            var defaultOcc = new NumericsVector4(-1f, 0f, 0f, 0f);
            var defaultLayerMask = new NumericsVector4(BitConverter.UInt32BitsToSingle(uint.MaxValue), 0f, 0f, 0f);

            for (int i = 0; i < patches.Length; i++)
            {
                var p = patches[i];
                switch (p.Kind)
                {
                    case FramePatchKind.HeightFog:
                    {
                        string name = p.Name!;
                        if (!frameCtx.Options.EnableFog && name == "AHF_FogIntensity")
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, NumericsVector4.Zero);
                            break;
                        }
                        var value = frameCtx.SceneLighting!.Environment!.ShaderVectors[name];
                        if (frameCtx.HeightFog.Volume?.Values.TryGetValue(name, out var local) == true)
                            value = NumericsVector4.Lerp(value, local, frameCtx.HeightFog.Weight);
                        WriteVectorRaw(dest, p.Offset, p.Columns, value);
                        break;
                    }
                    case FramePatchKind.MainLightWorldToShadow:
                    case FramePatchKind.BuiltInWorldToShadow:
                    {
                        var m0 = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : default;
                        int stride = p.Rows * 16;
                        for (int elem = 0; elem < p.ArraySize; elem++)
                        {
                            var mat = elem == 0 ? m0 : default;
                            WriteMatrixInto(dest, p.Offset + elem * stride, p.Rows, p.Columns, in mat);
                        }
                        break;
                    }
                    case FramePatchKind.BuiltInWorld2Shadow0:
                    {
                        var m0 = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : default;
                        WriteMatrixInto(dest, p.Offset, p.Rows, p.Columns, in m0);
                        break;
                    }
                    case FramePatchKind.MainLightLayerMask:
                    {
                        uint mask = frameCtx.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? uint.MaxValue;
                        WriteUInt32VectorRaw(dest, p.Offset, p.Columns, mask);
                        break;
                    }
                    case FramePatchKind.AdditionalLightsPosition:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Positions, defaultPos);
                        break;
                    case FramePatchKind.AdditionalLightsColor:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Colors, defaultColor);
                        break;
                    case FramePatchKind.AdditionalLightsAttenuation:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Attenuations, defaultAtten);
                        break;
                    case FramePatchKind.AdditionalLightsSpotDir:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.SpotDirections, defaultSpot);
                        break;
                    case FramePatchKind.AdditionalLightsOcclusionProbes:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.OcclusionProbes, defaultOcc);
                        break;
                    case FramePatchKind.AdditionalLightsLayerMasks:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.LayerMasks, defaultLayerMask);
                        break;
                    case FramePatchKind.ForwardPlusZBins:
                    {
                        int maxBytes = Math.Min(p.ArraySize * 16, dest.Length - p.Offset);
                        if (maxBytes > 0)
                        {
                            dest.Slice(p.Offset, maxBytes).Clear();
                            int copyLen = Math.Min(maxBytes, packedAdd.ZBinBufferBytes.Length);
                            packedAdd.ZBinBufferBytes.AsSpan(0, copyLen).CopyTo(dest.Slice(p.Offset, copyLen));
                        }
                        break;
                    }
                    case FramePatchKind.ForwardPlusTiles:
                    {
                        int maxBytes = Math.Min(p.ArraySize * 16, dest.Length - p.Offset);
                        if (maxBytes > 0)
                        {
                            dest.Slice(p.Offset, maxBytes).Clear();
                            int copyLen = Math.Min(maxBytes, packedAdd.TileBufferBytes.Length);
                            packedAdd.TileBufferBytes.AsSpan(0, copyLen).CopyTo(dest.Slice(p.Offset, copyLen));
                        }
                        break;
                    }
                    case FramePatchKind.ProbeBoxMin:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.BoxMin ?? [], default);
                        break;
                    case FramePatchKind.ProbeBoxMax:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.BoxMax ?? [], default);
                        break;
                    case FramePatchKind.ProbePosition:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.Position ?? [], default);
                        break;
                    case FramePatchKind.ProbeMipScaleOffset:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.ScaleOffsets ?? [], default);
                        break;
                    case FramePatchKind.ProbeRotation:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.Rotation ?? [], NumericsVector4.UnitW);
                        break;
                    case FramePatchKind.ProbeCount:
                    {
                        int probeCount = frameCtx.ReflectionAtlas?.Position.Length ?? 0;
                        if (p.ParamType is 0 or 3)
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(probeCount, 0f, 0f, 0f));
                        }
                        else
                        {
                            WriteUInt32VectorRaw(dest, p.Offset, p.Columns, (uint)probeCount);
                        }
                        break;
                    }
                    case FramePatchKind.FpParams0:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams0);
                        break;
                    case FramePatchKind.FpParams1:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams1);
                        break;
                    case FramePatchKind.FpParams2:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams2);
                        break;
                    case FramePatchKind.HdrpDirectionalLightCount:
                    case FramePatchKind.HdrpWorldDirectionalLightCount:
                        if (p.ParamType is 0 or 3)
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpDirectionalLightCount, 0f, 0f, 0f));
                        }
                        else
                        {
                            WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDirectionalLightCount);
                        }
                        break;
                    case FramePatchKind.HdrpIndirectDiffuseMultiplier:
                    {
                        float mult = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.IndirectDiffuseMultiplier
                            : 1f;
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mult, 0f, 0f, 0f));
                        break;
                    }
                    case FramePatchKind.HdrpIndirectDiffuseLayers:
                    {
                        uint layers = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.IndirectDiffuseLayers
                            : 255u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(layers, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, layers);
                        break;
                    }
                    case FramePatchKind.HdrpReflectionMultiplier:
                    {
                        float mult = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLightingMultiplier
                            : 1f;
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mult, 0f, 0f, 0f));
                        break;
                    }
                    case FramePatchKind.HdrpReflectionLayers:
                    {
                        uint layers = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLayers
                            : 255u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(layers, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, layers);
                        break;
                    }
                    case FramePatchKind.HdrpEnvLightSkyEnabled:
                    {
                        uint enabled = frameCtx.HasHdrpSky ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpEnableSkyReflection:
                    {
                        uint enabled = frameCtx.HasHdrpSky ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpCascadeShadowAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCascadeShadowAtlasSize);
                        break;
                    case FramePatchKind.HdrpShadowAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpShadowAtlasSize);
                        break;
                    case FramePatchKind.HdrpCascadeShadowCount:
                    {
                        uint count = frameCtx.HdrpDirectionalShadowActive ? frameCtx.HdrpCascadeShadowCount : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(count, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, count);
                        break;
                    }
                    case FramePatchKind.HdrpDirectionalShadowIndex:
                    {
                        int idx = frameCtx.HdrpDirectionalShadowActive ? frameCtx.HdrpDirectionalShadowIndex : -1;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(idx, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, unchecked((uint)idx));
                        break;
                    }
                    case FramePatchKind.HdrpEnableDecalLayers:
                    {
                        uint enabled = frameCtx.HdrpDecalPrepassActive ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpFogEnabled:
                    {
                        uint enabled = frameCtx.HdrpFog.Enabled ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpFogColorMode:
                    {
                        int mode = frameCtx.HdrpFog.ColorMode;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mode, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, unchecked((uint)mode));
                        break;
                    }
                    case FramePatchKind.HdrpFogColor:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.FogColor);
                        break;
                    case FramePatchKind.HdrpHeightFogBaseHeight:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.HeightFogBaseHeightRWS, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpHeightFogExponents:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.HeightFogExponents);
                        break;
                    case FramePatchKind.HdrpHeightFogBaseExtinction:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.HeightFogBaseExtinction, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpHeightFogBaseScattering:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.HeightFogBaseScattering);
                        break;
                    case FramePatchKind.HdrpMaxFogDistance:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.MaxFogDistance, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpMipFogParameters:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.MipFogParameters);
                        break;
                    case FramePatchKind.HdrpShapeParamsAndMaxScatterDists:
                        if (frameCtx.HdrpDpShapeParams != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpShapeParams, new NumericsVector4(16777216f, 16777216f, 16777216f, 0f));
                        break;
                    case FramePatchKind.HdrpTransmissionTintsAndFresnel0:
                        if (frameCtx.HdrpDpTransmissionTints != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpTransmissionTints, new NumericsVector4(0f, 0f, 0f, 0.04f));
                        break;
                    case FramePatchKind.HdrpWorldScalesAndThicknessRemaps:
                        if (frameCtx.HdrpDpWorldScales != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpWorldScales, new NumericsVector4(1f, 0f, 0f, 1f));
                        break;
                    case FramePatchKind.HdrpDualLobeAndDiffusePower:
                        if (frameCtx.HdrpDpDualLobe != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpDualLobe, new NumericsVector4(1f, 1f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpDiffusionProfileHashTable:
                        if (frameCtx.HdrpDpHashTable != null)
                            WriteUInt32Array(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpHashTable);
                        break;
                    case FramePatchKind.HdrpDiffusionProfileCount:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpDpCount, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpCount);
                        break;
                    case FramePatchKind.HdrpTexturingModeFlags:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(BitConverter.UInt32BitsToSingle(frameCtx.HdrpDpTexturingModeFlags), 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpTexturingModeFlags);
                        break;
                    case FramePatchKind.HdrpTransmissionFlags:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(BitConverter.UInt32BitsToSingle(frameCtx.HdrpDpTransmissionFlags), 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpTransmissionFlags);
                        break;
                    case FramePatchKind.HdrpCookieAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCookieAtlasSize);
                        break;
                    case FramePatchKind.HdrpCookieAtlasData:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCookieAtlasData);
                        break;
                    case FramePatchKind.HdrpAmbientOcclusionParam:
                    {
                        float directStrength = frameCtx.IsHdrpScene
                            ? (frameCtx.HdrpSsaoReady && frameCtx.HasHdrpVolumeState
                                ? Math.Clamp(frameCtx.HdrpVolumeState.AmbientOcclusion.DirectLightingStrength, 0f, 1f)
                                : 0f)
                            : (frameCtx.UrpSsaoReady
                                ? Math.Clamp(frameCtx.UrpSsaoDirectLightingStrength, 0f, 1f)
                                : 0f);
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(0f, 0f, 0f, directStrength));
                        break;
                    }
                }
            }
        }

        private static void WriteUInt32Array(Span<byte> dest, int offset, byte columns, int arraySize, uint[] source)
        {
            if (offset < 0 || offset >= dest.Length || arraySize <= 0 || columns == 0)
            {
                return;
            }
            int elemBytes = columns * sizeof(uint);
            for (int elem = 0; elem < arraySize; elem++)
            {
                int pos = offset + elem * 16;
                if (pos + elemBytes > dest.Length) break;
                dest.Slice(pos, elemBytes).Clear();
                uint val = (uint)elem < (uint)source.Length ? source[elem] : 0u;
                BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(pos, sizeof(uint)), val);
            }
        }

        private static void WriteUInt32VectorRaw(Span<byte> dest, int offset, byte columns, uint x)
        {
            int byteLength = columns * sizeof(uint);
            if (offset >= 0 && offset + byteLength <= dest.Length && columns >= 1)
            {
                dest.Slice(offset, byteLength).Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(offset, sizeof(uint)), x);
            }
        }

        internal static void WriteVectorArray(
            Span<byte> dest,
            int offset,
            byte columns,
            int arraySize,
            NumericsVector4[] source,
            NumericsVector4 fallback)
        {
            if (offset < 0 || offset >= dest.Length || arraySize <= 0 || columns == 0)
            {
                return;
            }

            if (columns == 4)
            {
                int maxElems = Math.Min(arraySize, (dest.Length - offset) >> 4);
                if (maxElems <= 0)
                {
                    return;
                }

                int copyElems = Math.Min(maxElems, source.Length);
                if (copyElems > 0)
                {
                    MemoryMarshal.AsBytes(source.AsSpan(0, copyElems)).CopyTo(dest.Slice(offset, copyElems << 4));
                }

                int tailElems = maxElems - copyElems;
                if (tailElems > 0)
                {
                    var tailBytes = dest.Slice(offset + (copyElems << 4), tailElems << 4);
                    if (fallback == NumericsVector4.Zero)
                    {
                        tailBytes.Clear();
                    }
                    else
                    {
                        MemoryMarshal.Cast<byte, NumericsVector4>(tailBytes).Fill(fallback);
                    }
                }
                return;
            }

            int byteLength = columns * sizeof(float);
            for (int elem = 0; elem < arraySize; elem++)
            {
                int pos = offset + (elem << 4);
                if (pos + byteLength > dest.Length) break;
                var v = elem < source.Length ? source[elem] : fallback;
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in v, 1))[..byteLength].CopyTo(dest.Slice(pos, byteLength));
            }
        }

        private static void WriteVectorRaw(Span<byte> dest, int offset, byte columns, NumericsVector4 value)
        {
            int byteLength = columns * sizeof(float);
            if (offset >= 0 && offset + byteLength <= dest.Length)
            {
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in value, 1))[..byteLength].CopyTo(dest.Slice(offset, byteLength));
            }
        }

        private static void WriteMatrixInto(Span<byte> dest, int offset, byte rows, byte columns, in NumericsMatrix4x4 matrix)
        {
            if (offset < 0 || offset + rows * 16 > dest.Length)
            {
                return;
            }
            if (rows == 4 && columns == 4)
            {
                MemoryMarshal.Write(dest[offset..], in matrix);
            }
            else
            {
                var matrixBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in matrix, 1));
                int rowBytes = columns * sizeof(float);
                for (int r = 0; r < rows; r++)
                {
                    matrixBytes.Slice(r * 16, rowBytes).CopyTo(dest.Slice(offset + r * 16, rowBytes));
                }
            }
        }

        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            var unusedBindState = default(PassBindState);
            UpdateStagePerDrawBuffersCore(stage, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear,
                ref unusedBindState, trackBindState: false, drawSeq: 0);
        }

        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            long drawSeq = 0) =>
            UpdateStagePerDrawBuffersCore(stage, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear,
                ref bindState, trackBindState: true, drawSeq: drawSeq);

        private void UpdateStagePerDrawBuffersCore(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                UpdateSinglePerDrawBufferCore(perDraw[i], kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private void UpdateSinglePerDrawBufferCore(
            CompiledConstantBuffer cb,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            if (cb.SharedShadowLayer is { } slGroup)
            {
                byte shadowState = cb.HasMainLightShadowParams
                    ? (!frameCtx.Options.UnifiedMode
                        ? (byte)0
                        : (frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0 ? (byte)2 : (byte)1))
                    : (byte)0;
                uint layerMask = cb.HasRenderingLayer ? drawCtx.Draw.RenderingLayerMask : 0u;
                bool requiresPerFrame = cb.NeedsFrameRefresh || cb.HasMainLightShadowParams;
                var variantKey = (shadowState, layerMask);
                GpuBufferHandle boundHandle;
                bool uploaded = false;

                if (slGroup.Variants.TryGetValue(variantKey, out var variant))
                {
                    bool valid = requiresPerFrame
                        ? variant.LastUploadedFrameId == frameCtx.FrameId
                        : variant.HasUploadedStaticState;
                    if (!valid)
                    {
                        var slDest = slGroup.ScratchData.AsSpan();
                        slGroup.BaseData.AsSpan().CopyTo(slDest);
                        if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                        {
                            for (int s = 0; s < slVectors.Length; s++)
                            {
                                PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                            }
                        }
                        _device.UpdateBuffer<byte>(variant.GpuBuffer, slDest);
                        variant.LastUploadedFrameId = frameCtx.FrameId;
                        variant.HasUploadedStaticState = true;
                        uploaded = true;
                    }
                    boundHandle = variant.GpuBuffer;
                }
                else if (slGroup.Variants.Count < SharedShadowLayerBufferGroup.MaxCachedVariants)
                {
                    var slDest = slGroup.ScratchData.AsSpan();
                    slGroup.BaseData.AsSpan().CopyTo(slDest);
                    if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                    {
                        for (int s = 0; s < slVectors.Length; s++)
                        {
                            PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                        }
                    }
                    var gpuBuf = _device.CreateBuffer<byte>(slDest, PreviewBufferKind.Constant, mutable: true);
                    var created = new SharedShadowLayerVariant(gpuBuf)
                    {
                        LastUploadedFrameId = frameCtx.FrameId,
                        HasUploadedStaticState = true
                    };
                    slGroup.Variants.Add(variantKey, created);
                    boundHandle = gpuBuf;
                    uploaded = true;
                }
                else
                {
                    var slDest = slGroup.ScratchData.AsSpan();
                    slGroup.BaseData.AsSpan().CopyTo(slDest);
                    if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                    {
                        for (int s = 0; s < slVectors.Length; s++)
                        {
                            PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                        }
                    }
                    if (!slGroup.FallbackGpuBuffer.IsValid)
                    {
                        slGroup.FallbackGpuBuffer = _device.CreateBuffer<byte>(slDest, PreviewBufferKind.Constant, mutable: true);
                    }
                    else
                    {
                        _device.UpdateBuffer<byte>(slGroup.FallbackGpuBuffer, slDest);
                    }
                    boundHandle = slGroup.FallbackGpuBuffer;
                    uploaded = true;
                }

                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, boundHandle, forceRebind: rebindSlot && uploaded);
                return;
            }

            if (cb.SharedPerDraw is { } sharedPerDraw)
            {
                if (drawSeq != 0 && sharedPerDraw.LastUploadedDrawSeq == drawSeq)
                {
                    if (rebindSlot)
                    {
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, sharedPerDraw.GpuBuffer, forceRebind: true);
                    }
                    return;
                }

                var spDest = sharedPerDraw.ScratchData.AsSpan();
                sharedPerDraw.BaseData.AsSpan().CopyTo(spDest);

                if (sharedPerDraw.MergedPerDrawMatrices is { Length: > 0 } spMatrixSlots)
                {
                    for (int s = 0; s < spMatrixSlots.Length; s++)
                    {
                        var slot = spMatrixSlots[s];
                        NumericsMatrix4x4 matrix = slot.Kind switch
                        {
                            PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                            PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                            _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                        };
                        WriteMatrixInto(spDest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                    }
                }

                if (sharedPerDraw.MergedPerDrawVectors is { Length: > 0 } spVectorSlots)
                {
                    for (int s = 0; s < spVectorSlots.Length; s++)
                    {
                        PatchPerDrawVector(spDest, in spVectorSlots[s], in cache, frameCtx, ref drawCtx, isLinear);
                    }
                }

                _device.UpdateBuffer<byte>(sharedPerDraw.GpuBuffer, spDest);
                sharedPerDraw.LastUploadedDrawSeq = drawSeq;
                if (rebindSlot)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, sharedPerDraw.GpuBuffer, forceRebind: true);
                }
                return;
            }

            if (cb.IsShadowOrLayerOnly)
            {
                byte shadowState = (cb.HasMainLightShadowParams && frameCtx.Options.UnifiedMode && frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0)
                    ? (byte)2
                    : (byte)1;
                uint layerMask = cb.HasRenderingLayer ? drawCtx.Draw.RenderingLayerMask : 0u;
                bool frameValid = !(cb.NeedsFrameRefresh || cb.HasMainLightShadowParams)
                    ? cb.HasUploadedStaticState
                    : cb.LastUploadedStateFrameId == frameCtx.FrameId;
                if (frameValid
                    && (!cb.HasMainLightShadowParams || cb.LastUploadedShadowState == shadowState)
                    && (!cb.HasRenderingLayer || cb.LastUploadedRenderingLayerMask == layerMask))
                {
                    if (rebindSlot)
                    {
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: true);
                    }
                    return;
                }
                cb.HasUploadedStaticState = true;
                cb.LastUploadedStateFrameId = frameCtx.FrameId;
                cb.LastUploadedShadowState = shadowState;
                cb.LastUploadedRenderingLayerMask = layerMask;
            }

            var dest = cb.ScratchData!.AsSpan();
            cb.BaseData!.AsSpan().CopyTo(dest);

            if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
            {
                for (int s = 0; s < matrixSlots.Length; s++)
                {
                    var slot = matrixSlots[s];
                    NumericsMatrix4x4 matrix = slot.Kind switch
                    {
                        PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                        PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                        _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                    };
                    WriteMatrixInto(dest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                }
            }

            if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
            {
                for (int s = 0; s < vectorSlots.Length; s++)
                {
                    var slot = vectorSlots[s];
                    PatchPerDrawVector(dest, in slot, in cache, frameCtx, ref drawCtx, isLinear);
                }
            }

            _device.UpdateBuffer<byte>(cb.GpuBuffer, dest);
            if (rebindSlot)
            {
                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: true);
            }
        }

        private void PatchPerDrawVector(
            Span<byte> dest,
            in PerDrawVectorSlot slot,
            in DrawMatrixCache cache,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            switch (slot.Kind)
            {
                case PerDrawVectorKind.MainLightShadowParams:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        var shadowParams = frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0
                            ? frameCtx.PackedShadows.ShadowParams
                            : NumericsVector4.Zero;
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, shadowParams);
                    }
                    break;
                case PerDrawVectorKind.RenderingLayer:
                    WriteUInt32VectorRaw(dest, slot.Offset, slot.Columns, drawCtx.Draw.RenderingLayerMask);
                    break;
                case PerDrawVectorKind.WorldTransformParams:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, new NumericsVector4(0f, 0f, 0f, cache.IsMirrored ? -1f : 1f));
                    break;
                case PerDrawVectorKind.LightmapST:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.LightmapST);
                    break;
                case PerDrawVectorKind.LightmapHdr:
                    if (drawCtx.Lightmap != null)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.Lightmap.HdrLinear : drawCtx.Lightmap.HdrGamma);
                    }
                    break;
                case PerDrawVectorKind.LightData:
                    EnsureUrpPerObjectLightIndices(frameCtx, ref drawCtx);
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.UrpLightData);
                    break;
                case PerDrawVectorKind.LightIndices:
                    EnsureUrpPerObjectLightIndices(frameCtx, ref drawCtx);
                    if (slot.ArraySize >= 1) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.UrpLightIndices0);
                    if (slot.ArraySize >= 2) WriteVectorRaw(dest, slot.Offset + 16, slot.Columns, drawCtx.UrpLightIndices1);
                    break;
                case PerDrawVectorKind.SpecCube0Hdr:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.SpecCubeHdrLinear : drawCtx.SpecCubeHdrGamma);
                    }
                    break;
                case PerDrawVectorKind.SpecCube0BoxMin:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeBoxMin);
                    break;
                case PerDrawVectorKind.SpecCube0BoxMax:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeBoxMax);
                    break;
                case PerDrawVectorKind.SpecCube0ProbePosition:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeProbePos);
                    break;
                case PerDrawVectorKind.SpecCube0Rotation:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeRotation);
                    break;
                case PerDrawVectorKind.SpecCube1Hdr:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.SpecCube1HdrLinear : drawCtx.SpecCube1HdrGamma);
                    }
                    break;
                case PerDrawVectorKind.SpecCube1BoxMin:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1BoxMin);
                    break;
                case PerDrawVectorKind.SpecCube1BoxMax:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1BoxMax);
                    break;
                case PerDrawVectorKind.SpecCube1ProbePosition:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1ProbePos);
                    break;
                case PerDrawVectorKind.SpecCube1Rotation:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1Rotation);
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosX0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosX0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosY0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosY0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosZ0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosZ0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightAtten0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightAtten0);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColorArray:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        var vl = drawCtx.BuiltInVertexLights;
                        if (slot.ArraySize >= 1) WriteVectorRaw(dest, slot.Offset, slot.Columns, vl.LightColor0);
                        if (slot.ArraySize >= 2) WriteVectorRaw(dest, slot.Offset + 16, slot.Columns, vl.LightColor1);
                        if (slot.ArraySize >= 3) WriteVectorRaw(dest, slot.Offset + 32, slot.Columns, vl.LightColor2);
                        if (slot.ArraySize >= 4) WriteVectorRaw(dest, slot.Offset + 48, slot.Columns, vl.LightColor3);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor0:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor0);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor1:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor1);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor2:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor2);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor3:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor3);
                    }
                    break;
                case PerDrawVectorKind.ForwardAddLightPos:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddLightPos);
                    break;
                case PerDrawVectorKind.ForwardAddLightColor:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddLightColor);
                    break;
                case PerDrawVectorKind.HdrpDecalLayerMask:
                    WriteUInt32VectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HdrpDecalLayerMask);
                    break;
            }
        }

        private void EnsureUrpPerObjectLightIndices(SceneFrameContext frameCtx, ref DrawContext drawCtx)
        {
            if (drawCtx.HasUrpLightIndices) return;
            if (frameCtx.PackedAdditionalLinear.Count <= 0 || !drawCtx.SpecCube.Image.IsValid)
            {
                drawCtx.UrpLightData = new NumericsVector4(0f, 0f, 1f, 0f);
                drawCtx.UrpLightIndices0 = NumericsVector4.Zero;
                drawCtx.UrpLightIndices1 = NumericsVector4.Zero;
                drawCtx.HasUrpLightIndices = true;
                return;
            }

            int itemIndex = drawCtx.Draw.ItemIndex;
            if (_perObjectLightIndicesCache.TryGetValue(itemIndex, out var cached)
                && cached.WorldCenterLH == drawCtx.WorldCenterLH)
            {
                drawCtx.UrpLightData = cached.LightData;
                drawCtx.UrpLightIndices0 = cached.LightIndices0;
                drawCtx.UrpLightIndices1 = cached.LightIndices1;
                drawCtx.HasUrpLightIndices = true;
                return;
            }

            UrpRenderPipelineProvider.ComputePerObjectLightIndices(
                frameCtx.PackedAdditionalLinear,
                drawCtx.WorldCenterLH,
                out drawCtx.UrpLightData,
                out drawCtx.UrpLightIndices0,
                out drawCtx.UrpLightIndices1);
            _perObjectLightIndicesCache[itemIndex] = new CachedPerObjectLightIndices(
                drawCtx.WorldCenterLH,
                drawCtx.UrpLightData,
                drawCtx.UrpLightIndices0,
                drawCtx.UrpLightIndices1);
            drawCtx.HasUrpLightIndices = true;
        }

        private static void EnsureBuiltInVertexLights(SceneFrameContext frameCtx, ref DrawContext drawCtx, bool isLinear)
        {
            if (drawCtx.HasBuiltInVertexLights) return;
            drawCtx.BuiltInVertexLights = BuiltInRenderPipelineProvider.PackVertexLights(
                frameCtx.SceneLighting?.AdditionalLights,
                drawCtx.WorldCenterLH,
                linearColorSpace: isLinear);
            drawCtx.HasBuiltInVertexLights = true;
        }

        private static NumericsMatrix4x4 ResolvePerDrawMatrix(
            PerDrawMatrixKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection)
        {
            switch (kind)
            {
                case PerDrawMatrixKind.ObjectToWorld:
                    return cache.World;
                case PerDrawMatrixKind.WorldToObject:
                    if (!cache.HasInverseWorld)
                    {
                        cache.InverseWorld = NumericsMatrix4x4.Invert(cache.World, out var inv) ? inv : NumericsMatrix4x4.Identity;
                        cache.HasInverseWorld = true;
                    }
                    return cache.InverseWorld;
                case PerDrawMatrixKind.ModelView:
                    if (!cache.HasModelView)
                    {
                        cache.ModelView = cache.World * view;
                        cache.HasModelView = true;
                    }
                    return cache.ModelView;
                case PerDrawMatrixKind.ModelViewProjection:
                    if (!cache.HasModelViewProjection)
                    {
                        if (!cache.HasModelView)
                        {
                            cache.ModelView = cache.World * view;
                            cache.HasModelView = true;
                        }
                        cache.ModelViewProjection = cache.ModelView * projection;
                        cache.HasModelViewProjection = true;
                    }
                    return cache.ModelViewProjection;
                case PerDrawMatrixKind.InverseTransposeModelView:
                    if (!cache.HasInverseTransposeModelView)
                    {
                        if (!cache.HasModelView)
                        {
                            cache.ModelView = cache.World * view;
                            cache.HasModelView = true;
                        }
                        var invMv = NumericsMatrix4x4.Invert(cache.ModelView, out var inv) ? inv : NumericsMatrix4x4.Identity;
                        cache.InverseTransposeModelView = NumericsMatrix4x4.Transpose(invMv);
                        cache.HasInverseTransposeModelView = true;
                    }
                    return cache.InverseTransposeModelView;
                default:
                    return NumericsMatrix4x4.Identity;
            }
        }

        private static bool TryGetParamByteRange(in SharedBufferParamSpec spec, int alignedSize, out int start, out int end)
        {
            start = spec.Offset;
            if (start < 0 || spec.ArraySize < 1 || spec.Columns is < 1 or > 4 || spec.Rows is < 1 or > 4)
            {
                end = start;
                return false;
            }

            if (spec.IsMatrix)
            {
                int strideBytes = spec.Rows * 16;
                long lastByte = (long)start + (long)strideBytes * (spec.ArraySize - 1) + (spec.Rows - 1) * 16L + spec.Columns * 4L;
                if (lastByte > alignedSize)
                {
                    end = alignedSize;
                    return false;
                }
                end = (int)lastByte;
                return true;
            }

            long vecEnd = (long)start + 16L * (spec.ArraySize - 1) + spec.Columns * 4L;
            if (vecEnd > alignedSize)
            {
                end = alignedSize;
                return false;
            }
            end = (int)vecEnd;
            return true;
        }

        private static bool TryExtractPureGlobalSpecs(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            PerFramePassDomain passDomain,
            IReadOnlySet<string>? grabTextures,
            out SharedBufferParamSpec[] specs,
            out bool hasCameraOrGrabTexParam,
            out bool hasUnusedVertexParam)
        {
            specs = Array.Empty<SharedBufferParamSpec>();
            hasCameraOrGrabTexParam = false;
            hasUnusedVertexParam = false;

            if (passDomain == PerFramePassDomain.Private)
            {
                return false;
            }
            if (draw.Matrices is { Count: > 0 }
                || draw.Values is { Count: > 0 }
                || draw.VectorArrays is { Count: > 0 }
                || draw.Inputs is { Count: > 0 }
                || draw.Output != null
                || draw.Geometry != null
                || scene.NoiseSettings != null
                || scene.ImageEffect != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                return false;
            }

            var parameters = buffer.Parameters;
            var specList = new List<SharedBufferParamSpec>(parameters.Length);
            for (int i = 0; i < parameters.Length; i++)
            {
                var param = parameters[i];
                if (ReferenceEquals(param, unusedVertexParameter))
                {
                    hasUnusedVertexParam = true;
                    continue;
                }

                ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out _);
                if (scene.Values.ContainsKey(param.Name) || scene.Values.ContainsKey(canonicalName))
                {
                    return false;
                }

                if (canonicalName is "_TextureSampleAdd" or "_HalfOverCutoff" or "_WaveScale4" or "_WaveOffset" or "_EnvMatrix")
                {
                    return false;
                }

                bool isCamOrGrabTexParam = false;
                if (canonicalName.EndsWith("_TexelSize", StringComparison.Ordinal))
                {
                    string slot = canonicalName[..^"_TexelSize".Length];
                    string texName = draw.TextureSource(slot);
                    isCamOrGrabTexParam = scene.CameraTextures.Contains(texName)
                        || (grabTextures != null && grabTextures.Contains(texName));
                    if (!isCamOrGrabTexParam)
                    {
                        return false;
                    }
                }
                else if (canonicalName.EndsWith("_ST", StringComparison.Ordinal))
                {
                    string baseName = canonicalName[..^3];
                    isCamOrGrabTexParam = scene.CameraTextures.Contains(baseName)
                        || (grabTextures != null && grabTextures.Contains(baseName));
                    if (!isCamOrGrabTexParam && scene.Textures.ContainsKey(baseName))
                    {
                        return false;
                    }
                }
                else if (canonicalName.EndsWith("_HDR", StringComparison.Ordinal)
                    && canonicalName is not ("unity_SpecCube0_HDR" or "unity_SpecCube1_HDR" or "_GlossyEnvironmentCubeMap_HDR" or "unity_Lightmap_HDR"))
                {
                    string baseName = canonicalName[..^4];
                    if (scene.Textures.ContainsKey(baseName))
                    {
                        return false;
                    }
                }

                hasCameraOrGrabTexParam |= isCamOrGrabTexParam;
                specList.Add(new SharedBufferParamSpec(
                    param.Name,
                    param.Offset,
                    param.Type,
                    param.Rows,
                    param.Columns,
                    param.IsMatrix,
                    param.ArraySize,
                    isCamOrGrabTexParam));
            }

            specs = specList.ToArray();
            return true;
        }

        private static SharedPerFrameBufferKey? TryBuildPureGlobalKey(
            ShaderPreviewBuffer buffer,
            int alignedSize,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            PerFramePassDomain passDomain,
            bool isLinear,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            IReadOnlySet<string>? grabTextures)
        {
            if (!TryExtractPureGlobalSpecs(buffer, scene, draw, unusedVertexParameter, passDomain, grabTextures,
                out var specs, out _, out _))
            {
                return null;
            }

            var lightsArray = scene.Lights.Count == 0
                ? Array.Empty<ShaderPreviewLight>()
                : scene.Lights as ShaderPreviewLight[] ?? scene.Lights.ToArray();

            return new SharedPerFrameBufferKey(
                passDomain,
                buffer.Name,
                alignedSize,
                scene.PipelineKind,
                scene.PipelineProvider?.GetType(),
                scene.Geometry,
                scene.UniversalPipeline,
                isLinear,
                scene.SerializedShader,
                isForwardBase,
                isForwardAdd,
                allowSoft,
                scene.AmbientLinear,
                draw.Light,
                lightsArray,
                specs);
        }

        private GpuBufferHandle GetOrCreateSharedDynamicPerDrawBuffer(ShaderPreviewProgramKind stageKind, int slot, int alignedSize)
        {
            var key = (stageKind, slot, alignedSize);
            if (!_sharedDynamicPerDrawBuffers.TryGetValue(key, out var handle))
            {
                handle = _device.CreateBuffer<byte>(new byte[alignedSize], PreviewBufferKind.Constant, mutable: true);
                _sharedDynamicPerDrawBuffers.Add(key, handle);
            }
            return handle;
        }

        private struct InstancedPassAnalysis
        {
            public int MaxBatchInstances;
            public bool VertexHasInstancedTransform;
            public bool Rejected;
            public bool HasPerInstanceRenderingLayer;
            public bool HasPerInstanceLightmapST;
            public bool HasScalarRenderingLayer;
            public bool HasScalarLightmapST;
            public bool HasScalarUrpLightIndices;
            public bool HasScalarBuiltInVertexLights;
        }

        private CompiledPass? TryCompileInstancedCompanionPass(
            ShaderPreviewScene scene,
            ShaderPreviewDraw baseDraw,
            LegacyShaderPreviewPass instPassDef,
            Dictionary<string, NumericsVector4>? ownValuesTarget,
            IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues,
            IReadOnlyDictionary<string, NumericsVector4> effectiveProbeValues,
            Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures,
            List<GpuBufferHandle> parentOwnedCbs,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool isLinear,
            bool depthOnly,
            PreviewTextureFormat[]? effectiveFormats,
            IReadOnlySet<string>? grabTextures,
            PerFramePassDomain passDomain)
        {
            if (instPassDef.Hull != null || instPassDef.Domain != null)
            {
                return null;
            }

            var instCbs = new List<GpuBufferHandle>();
            try
            {
                instPassDef = ExpandInstancedPassBytecode(instPassDef);
                var instDraw = baseDraw with { Pass = instPassDef };
                var instFrameDraw = instDraw with { Values = effectiveFrameValues };
                var instProbeDraw = instDraw with { Values = effectiveProbeValues, Matrices = IdentityObjectMatrices };
                var instGpu = depthOnly ? GetDepthPassMeta(instPassDef) : GetPass(instPassDef, effectiveFormats);

                var analysis = new InstancedPassAnalysis { MaxBatchInstances = 511 };
                var iv = CompileInstancedStage(
                    scene, instDraw, instProbeDraw, instPassDef.Vertex, instGpu.UnusedVertexParameter,
                    instGpu.VertexStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                    grabTextures, ShaderPreviewProgramKind.Vertex, passDomain, isLinear, ref analysis);
                if (analysis.Rejected || !analysis.VertexHasInstancedTransform || analysis.MaxBatchInstances < 2)
                {
                    foreach (var cb in instCbs) ReleaseBuffer(cb);
                    return null;
                }

                var ip = CompileInstancedStage(
                    scene, instDraw, instProbeDraw, instPassDef.Fragment, null,
                    instGpu.FragmentStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                    grabTextures, ShaderPreviewProgramKind.Pixel, passDomain, isLinear, ref analysis);
                if (analysis.Rejected || analysis.MaxBatchInstances < 2)
                {
                    foreach (var cb in instCbs) ReleaseBuffer(cb);
                    return null;
                }

                CompiledStage? ig = null;
                if (instPassDef.Geometry != null)
                {
                    ig = CompileInstancedStage(
                        scene, instDraw, instProbeDraw, instPassDef.Geometry, null,
                        instGpu.GeometryStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                        grabTextures, ShaderPreviewProgramKind.Geometry, passDomain, isLinear, ref analysis);
                    if (analysis.Rejected || analysis.MaxBatchInstances < 2)
                    {
                        foreach (var cb in instCbs) ReleaseBuffer(cb);
                        return null;
                    }
                }

                parentOwnedCbs.AddRange(instCbs);
                return new CompiledPass(instDraw, instFrameDraw, ownValuesTarget, instGpu, iv, ip, ig)
                {
                    MaxBatchInstances = analysis.MaxBatchInstances,
                    HasPerInstanceRenderingLayer = analysis.HasPerInstanceRenderingLayer,
                    HasPerInstanceLightmapST = analysis.HasPerInstanceLightmapST,
                    RequiresSameRenderingLayer = analysis.HasScalarRenderingLayer,
                    RequiresSameLightmapST = analysis.HasScalarLightmapST,
                    HasScalarUrpLightIndices = analysis.HasScalarUrpLightIndices,
                    HasScalarBuiltInVertexLights = analysis.HasScalarBuiltInVertexLights
                };
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                foreach (var cb in instCbs) ReleaseBuffer(cb);
                return null;
            }
        }

        private LegacyShaderPreviewPass ExpandInstancedPassBytecode(LegacyShaderPreviewPass pass)
        {
            if (_expandedInstancedPasses.TryGetValue(pass, out var cached))
            {
                return cached;
            }

            var v = ExpandInstancedStageBytecode(pass.Vertex);
            var f = ExpandInstancedStageBytecode(pass.Fragment);
            var g = pass.Geometry != null ? ExpandInstancedStageBytecode(pass.Geometry) : null;
            var result = ReferenceEquals(v, pass.Vertex) && ReferenceEquals(f, pass.Fragment) && ReferenceEquals(g, pass.Geometry)
                ? pass
                : pass with { Vertex = v, Fragment = f, Geometry = g };
            _expandedInstancedPasses.Add(pass, result);
            return result;
        }

        private ShaderPreviewStage ExpandInstancedStageBytecode(ShaderPreviewStage stage)
        {
            if (_expandedInstancedStages.TryGetValue(stage, out var cached))
            {
                return cached;
            }

            var expanded = TryExpandInstancedStageBytecodeCore(stage);
            _expandedInstancedStages.Add(stage, expanded);
            return expanded;
        }

        /// <summary>
        /// Unity's D3D11 shader compiler emits dynamic-indexed instanced constant buffers with a small default
        /// array bound (typically UNITY_INSTANCED_ARRAY_SIZE = 2) and expands the DXBC declaration up to the
        /// 4096-vector hardware CB limit at load time. When a CB ends with a single 16-byte-aligned instanced
        /// array whose DXBC declaration is <c>dcl_constantbuffer CBx[N], dynamicIndexed</c>, expand both the
        /// DXBC declaration (recomputing the DXBC MD5 checksum) and the buffer metadata up to 511 instances
        /// within 65536 bytes so large batches draw in a single <c>DrawIndexedInstanced</c> call.
        /// </summary>
        internal static ShaderPreviewStage TryExpandInstancedStageBytecodeCore(ShaderPreviewStage stage)
        {
            var buffers = stage.Buffers;
            var bytecode = stage.Bytecode;
            if (buffers.Length == 0 || bytecode.Length < 32)
            {
                return stage;
            }

            // Collect single-array tail CBs eligible for safe expansion.
            List<(int BufferIndex, int Slot, int ExpandedMax, int ExpandedSize, int NewVecs)>? candidates = null;
            for (int i = 0; i < buffers.Length; i++)
            {
                var cb = buffers[i];
                if (cb.InstancedArrays is not { Length: 1 })
                {
                    continue;
                }

                var arr = cb.InstancedArrays[0];
                int alignedSize = (cb.Size + 15) & ~15;
                if (arr.BaseOffset < 0 || arr.ElementStride < 16 || (arr.ElementStride & 15) != 0 || arr.MaxInstances < 2)
                {
                    continue;
                }

                long arrEnd = arr.BaseOffset + (long)arr.MaxInstances * arr.ElementStride;
                if (arrEnd != alignedSize)
                {
                    continue;
                }

                bool hasTrailingParam = false;
                var parameters = cb.Parameters;
                for (int p = 0; p < parameters.Length; p++)
                {
                    if (parameters[p].Offset >= arrEnd)
                    {
                        hasTrailingParam = true;
                        break;
                    }
                }
                if (hasTrailingParam)
                {
                    continue;
                }

                int expandedMax = Math.Min(511, (CbRingMaxSliceBytes - arr.BaseOffset) / arr.ElementStride);
                if (expandedMax <= arr.MaxInstances)
                {
                    continue;
                }

                int expandedSize = arr.BaseOffset + expandedMax * arr.ElementStride;
                int newVecs = (expandedSize + 15) / 16;
                if (newVecs is < 1 or > 4096)
                {
                    continue;
                }

                candidates ??= new List<(int, int, int, int, int)>(2);
                candidates.Add((i, cb.Slot, expandedMax, expandedSize, newVecs));
            }

            if (candidates == null)
            {
                return stage;
            }

            // Validate DXBC container header and locate SHDR/SHEX chunk (SM 4.x / 5.0).
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(0, 4)) != 0x43425844u) // "DXBC"
            {
                return stage;
            }
            uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(24, 4));
            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(28, 4));
            if (totalSize != (uint)bytecode.Length || chunkCount == 0 || 32L + (long)chunkCount * 4 > bytecode.Length)
            {
                return stage;
            }

            int shaderPayloadOffset = -1;
            int shaderPayloadLength = 0;
            for (uint c = 0; c < chunkCount; c++)
            {
                uint chunkOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)(32 + c * 4), 4));
                if ((long)chunkOffset + 8 > bytecode.Length)
                {
                    return stage;
                }
                uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)chunkOffset, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)chunkOffset + 4, 4));
                if ((long)chunkOffset + 8 + chunkSize > bytecode.Length)
                {
                    return stage;
                }
                if (fourCc is 0x52444853u or 0x58454853u) // "SHDR" or "SHEX"
                {
                    shaderPayloadOffset = (int)chunkOffset + 8;
                    shaderPayloadLength = (int)chunkSize;
                    break;
                }
            }

            if (shaderPayloadOffset < 0 || shaderPayloadLength < 8)
            {
                return stage;
            }

            uint versionToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(shaderPayloadOffset, 4));
            uint majorVersion = (versionToken >> 4) & 0xFu;
            uint minorVersion = versionToken & 0xFu;
            if (majorVersion != 4u && !(majorVersion == 5u && minorVersion == 0u))
            {
                return stage;
            }

            uint tokenCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(shaderPayloadOffset + 4, 4));
            if (tokenCount < 2u || (long)tokenCount * 4 > shaderPayloadLength)
            {
                return stage;
            }

            Span<bool> verified = stackalloc bool[candidates.Count];
            List<(int ByteOffset, uint NewVecs)>? patches = null;
            int verifiedCount = 0;

            int tokenIndex = 2;
            int totalTokens = (int)tokenCount;
            while (tokenIndex < totalTokens)
            {
                int opByteOffset = shaderPayloadOffset + tokenIndex * 4;
                uint opToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset, 4));
                uint opcode = opToken & 0x7FFu;
                int instLen;
                if (opcode == 53u) // D3D10_SB_OPCODE_CUSTOMDATA (0x35, e.g. dcl_immediateConstantBuffer)
                {
                    if (tokenIndex + 1 >= totalTokens)
                    {
                        break;
                    }
                    instLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 4, 4));
                    if (instLen < 2 || tokenIndex + instLen > totalTokens)
                    {
                        break;
                    }
                }
                else
                {
                    instLen = (int)((opToken >> 24) & 0x7Fu);
                    if (instLen <= 0 || tokenIndex + instLen > totalTokens)
                    {
                        break;
                    }
                }

                if (opcode == 89u && instLen == 4) // D3D10_SB_OPCODE_DCL_CONSTANT_BUFFER
                {
                    bool isDynamicIndexed = ((opToken >> 11) & 1u) != 0;
                    if (isDynamicIndexed)
                    {
                        uint operandToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 4, 4));
                        bool extended = (operandToken & 0x80000000u) != 0;
                        uint operandType = (operandToken >> 12) & 0xFFu;
                        uint indexDim = (operandToken >> 20) & 0x3u;
                        uint idx0Rep = (operandToken >> 22) & 0x7u;
                        uint idx1Rep = (operandToken >> 25) & 0x7u;
                        if (!extended && operandType == 8u && indexDim == 2u && idx0Rep == 0u && idx1Rep == 0u)
                        {
                            uint cbSlot = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 8, 4));
                            uint declaredVecs = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 12, 4));
                            for (int c = 0; c < candidates.Count; c++)
                            {
                                if (verified[c] || (uint)candidates[c].Slot != cbSlot)
                                {
                                    continue;
                                }
                                verified[c] = true;
                                verifiedCount++;
                                if (declaredVecs < (uint)candidates[c].NewVecs)
                                {
                                    patches ??= new List<(int, uint)>(2);
                                    patches.Add((opByteOffset + 12, (uint)candidates[c].NewVecs));
                                }
                                break;
                            }
                        }
                    }
                }

                tokenIndex += instLen;
            }

            if (verifiedCount == 0)
            {
                return stage;
            }

            byte[] patchedBytecode = bytecode;
            if (patches is { Count: > 0 })
            {
                patchedBytecode = (byte[])bytecode.Clone();
                for (int i = 0; i < patches.Count; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(patchedBytecode.AsSpan(patches[i].ByteOffset, 4), patches[i].NewVecs);
                }
                UrpRenderPipelineProvider.ComputeDxbcChecksum(patchedBytecode, patchedBytecode.AsSpan(4, 16));
            }

            var updatedBuffers = (ShaderPreviewBuffer[])buffers.Clone();
            for (int c = 0; c < candidates.Count; c++)
            {
                if (!verified[c])
                {
                    continue;
                }
                var cand = candidates[c];
                var oldBuf = buffers[cand.BufferIndex];
                var oldArr = oldBuf.InstancedArrays[0];
                updatedBuffers[cand.BufferIndex] = oldBuf with
                {
                    Size = cand.ExpandedSize,
                    InstancedArrays = [oldArr with { MaxInstances = cand.ExpandedMax }]
                };
            }

            return stage with
            {
                Bytecode = patchedBytecode,
                Buffers = updatedBuffers
            };
        }

        private static bool IsParamInsideInstancedArrays(ShaderPreviewParameter param, ShaderPreviewInstancedArray[] arrays)
        {
            for (int a = 0; a < arrays.Length; a++)
            {
                var arr = arrays[a];
                long start = arr.BaseOffset;
                long end = start + (long)arr.MaxInstances * arr.ElementStride;
                if (param.Offset >= start && param.Offset < end)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsHandledDynamicInstancedParam(ShaderPreviewParameter param, List<CompiledInstancedArrayPlan>? dynamicArrayPlans)
        {
            if (dynamicArrayPlans == null)
            {
                return false;
            }
            for (int a = 0; a < dynamicArrayPlans.Count; a++)
            {
                var plan = dynamicArrayPlans[a];
                long start = plan.BaseOffset;
                long end = start + (long)plan.MaxInstances * plan.ElementStride;
                if (param.Offset < start || param.Offset >= end)
                {
                    continue;
                }
                int relOff = (param.Offset - plan.BaseOffset) % plan.ElementStride;
                var fields = plan.DynamicFields;
                for (int f = 0; f < fields.Length; f++)
                {
                    if (fields[f].RelativeOffset == relOff)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private CompiledStage CompileInstancedStage(
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewDraw probeDraw,
            ShaderPreviewStage stage,
            ShaderPreviewParameter? unusedVertexParameter,
            (int Slot, int Stride)[] declaredStructured,
            bool isSrp,
            Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures,
            List<GpuBufferHandle> ownedConstantBuffers,
            bool isForwardBase,
            bool isForwardAdd,
            IReadOnlySet<string>? grabTextures,
            ShaderPreviewProgramKind stageKind,
            PerFramePassDomain passDomain,
            bool isLinear,
            ref InstancedPassAnalysis analysis)
        {
            if (stage.StructuredBuffers.Length != 0 && !isSrp)
            {
                analysis.Rejected = true;
                return null!;
            }

            var activeCaptures = grabTextures ?? NoCapturedTextures;
            var compiledBuffers = new CompiledConstantBuffer[stage.Buffers.Length];
            var perDrawList = new List<CompiledConstantBuffer>();
            bool anyNeedsFrameRefresh = false;
            bool anyNeedsInverseWorld = false;
            bool anyNeedsModelView = false;
            bool anyNeedsItmv = false;
            bool allowSoft = scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;

            for (int i = 0; i < stage.Buffers.Length; i++)
            {
                var buffer = stage.Buffers[i];
                int alignedSize = (buffer.Size + 15) & ~15;
                var rawInstArrays = buffer.InstancedArrays;
                bool hasRawInstArrays = rawInstArrays is { Length: > 0 };

                if (hasRawInstArrays && alignedSize > CbRingMaxSliceBytes)
                {
                    analysis.Rejected = true;
                    return null!;
                }

                List<CompiledInstancedArrayPlan>? dynamicArrayPlans = null;
                List<CompiledInstancedArrayPlan>? uniformArrayPlans = null;
                bool cbNeedsInverseWorld = false;
                bool cbNeedsModelView = false;
                bool cbNeedsItmv = false;
                int cbMaxBatch = 511;

                if (hasRawInstArrays)
                {
                    for (int a = 0; a < rawInstArrays.Length; a++)
                    {
                        var arr = rawInstArrays[a];
                        if (arr.BaseOffset < 0 || arr.ElementStride <= 0 || arr.MaxInstances < 2 || arr.BaseOffset + arr.ElementStride > alignedSize)
                        {
                            analysis.Rejected = true;
                            return null!;
                        }

                        int maxForArr = Math.Min(511, Math.Min(arr.MaxInstances, (Math.Min(alignedSize, CbRingMaxSliceBytes) - arr.BaseOffset) / arr.ElementStride));
                        if (maxForArr < 2)
                        {
                            analysis.Rejected = true;
                            return null!;
                        }
                        if (maxForArr < cbMaxBatch) cbMaxBatch = maxForArr;

                        List<InstancedFieldSlot>? fields = null;
                        int coveredBytes = 0;
                        bool contiguousCoverage = true;
                        int expectedNextOffset = 0;

                        for (int m = 0; m < arr.Members.Length; m++)
                        {
                            var member = arr.Members[m];
                            ShaderPreviewService.TryUnwrapInstancedParameterName(member.Name, out string canonical, out _);

                            if (member.IsMatrix)
                            {
                                InstancedFieldKind matKind;
                                switch (canonical)
                                {
                                    case "_Object2World":
                                    case "unity_ObjectToWorld":
                                    case "unity_MatrixPreviousM":
                                        matKind = InstancedFieldKind.ObjectToWorld;
                                        break;
                                    case "_World2Object":
                                    case "unity_WorldToObject":
                                    case "unity_MatrixPreviousMI":
                                        matKind = InstancedFieldKind.WorldToObject;
                                        cbNeedsInverseWorld = true;
                                        break;
                                    case "glstate_matrix_modelview0":
                                    case "unity_MatrixMV":
                                        matKind = InstancedFieldKind.ModelView;
                                        cbNeedsModelView = true;
                                        break;
                                    case "glstate_matrix_mvp":
                                    case "unity_MatrixMVP":
                                        matKind = InstancedFieldKind.ModelViewProjection;
                                        cbNeedsModelView = true;
                                        break;
                                    case "glstate_matrix_invtrans_modelview0":
                                    case "unity_MatrixITMV":
                                        matKind = InstancedFieldKind.InverseTransposeModelView;
                                        cbNeedsModelView = true;
                                        cbNeedsItmv = true;
                                        break;
                                    default:
                                        analysis.Rejected = true;
                                        return null!;
                                }

                                if (member.ArraySize != 1 || member.Type is not (0 or 3)
                                    || member.Rows is < 1 or > 4 || member.Columns is < 1 or > 4
                                    || (!allowSoft && (member.Rows != 4 || member.Columns != 4))
                                    || member.RelativeOffset < 0 || member.RelativeOffset + member.Rows * 16 > arr.ElementStride)
                                {
                                    analysis.Rejected = true;
                                    return null!;
                                }

                                if (stageKind == ShaderPreviewProgramKind.Vertex)
                                {
                                    analysis.VertexHasInstancedTransform = true;
                                }

                                fields ??= [];
                                fields.Add(new InstancedFieldSlot(member.RelativeOffset, (byte)member.Rows, (byte)member.Columns, (byte)member.Type, matKind));
                                if (member.RelativeOffset == expectedNextOffset && member.Columns == 4)
                                {
                                    int sz = member.Rows * 16;
                                    coveredBytes += sz;
                                    expectedNextOffset += sz;
                                }
                                else
                                {
                                    contiguousCoverage = false;
                                }
                            }
                            else
                            {
                                if (canonical is "unity_LightData" or "unity_LightIndices"
                                    or "unity_4LightPosX0" or "unity_4LightPosY0" or "unity_4LightPosZ0" or "unity_4LightAtten0"
                                    or "unity_LightColor" or "unity_LightColor0" or "unity_LightColor1" or "unity_LightColor2" or "unity_LightColor3"
                                    or "unity_SpecCube0_HDR" or "unity_SpecCube0_BoxMin" or "unity_SpecCube0_BoxMax"
                                    or "unity_SpecCube0_ProbePosition" or "unity_SpecCube0_Rotation" or "unity_SpecCube0_ProbeRotation"
                                    or "unity_SpecCube1_HDR" or "unity_SpecCube1_BoxMin" or "unity_SpecCube1_BoxMax"
                                    or "unity_SpecCube1_ProbePosition" or "unity_SpecCube1_Rotation" or "unity_SpecCube1_ProbeRotation"
                                    or "unity_Lightmap_HDR" or "_MainLightShadowParams"
                                    or HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform
                                    or "_WorldSpaceLightPos0" or "_LightColor0")
                                {
                                    analysis.Rejected = true;
                                    return null!;
                                }

                                InstancedFieldKind? vecKind = canonical switch
                                {
                                    "unity_WorldTransformParams" => InstancedFieldKind.WorldTransformParams,
                                    "unity_RenderingLayer" when isSrp => InstancedFieldKind.RenderingLayer,
                                    "unity_LightmapST" => InstancedFieldKind.LightmapST,
                                    _ => null
                                };

                                if (vecKind is { } vk)
                                {
                                    if (member.ArraySize != 1 || member.Rows != 1 || member.Columns is < 1 or > 4
                                        || member.RelativeOffset < 0 || member.RelativeOffset + member.Columns * 4 > arr.ElementStride)
                                    {
                                        analysis.Rejected = true;
                                        return null!;
                                    }

                                    if (vk == InstancedFieldKind.RenderingLayer) analysis.HasPerInstanceRenderingLayer = true;
                                    else if (vk == InstancedFieldKind.LightmapST) analysis.HasPerInstanceLightmapST = true;

                                    fields ??= [];
                                    fields.Add(new InstancedFieldSlot(member.RelativeOffset, 1, (byte)member.Columns, (byte)member.Type, vk));
                                    if (member.RelativeOffset == expectedNextOffset && member.Columns == 4)
                                    {
                                        coveredBytes += 16;
                                        expectedNextOffset += 16;
                                    }
                                    else
                                    {
                                        contiguousCoverage = false;
                                    }
                                }
                                else
                                {
                                    contiguousCoverage = false;
                                }
                            }
                        }

                        var template = new byte[arr.ElementStride];
                        if (fields is { Count: > 0 })
                        {
                            bool fullyOverwritten = contiguousCoverage && coveredBytes == arr.ElementStride;
                            dynamicArrayPlans ??= [];
                            dynamicArrayPlans.Add(new CompiledInstancedArrayPlan(
                                arr.BaseOffset, arr.ElementStride, maxForArr, template, fullyOverwritten, fields.ToArray()));
                        }
                        else
                        {
                            uniformArrayPlans ??= [];
                            uniformArrayPlans.Add(new CompiledInstancedArrayPlan(
                                arr.BaseOffset, arr.ElementStride, maxForArr, template, fullyOverwritten: false, Array.Empty<InstancedFieldSlot>()));
                        }
                    }

                    if (cbMaxBatch < analysis.MaxBatchInstances)
                    {
                        analysis.MaxBatchInstances = cbMaxBatch;
                    }
                }

                List<PerDrawMatrixSlot>? matrixSlots = null;
                List<PerDrawVectorSlot>? vectorSlots = null;
                List<FramePatchSlot>? framePatchSlots = null;
                List<ShaderPreviewParameter>? unpatchedParams = null;
                DrawCallInstanceCountSlot? instanceCountSlot = null;
                bool anyPatched = false;
                bool needsFrameRefresh = false;
                int staticPrefixEnd = 0;

                var bufferParams = buffer.Parameters;
                for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
                {
                    var param = bufferParams[pIdx];
                    if (ReferenceEquals(param, unusedVertexParameter))
                    {
                        continue;
                    }

                    if (hasRawInstArrays && IsParamInsideInstancedArrays(param, rawInstArrays))
                    {
                        if (!IsHandledDynamicInstancedParam(param, dynamicArrayPlans)
                            && IsFrameDependentParameter(param, scene, draw, grabTextures))
                        {
                            needsFrameRefresh = true;
                        }
                        if (anyPatched) unpatchedParams!.Add(param);
                        continue;
                    }

                    int paramEnd = param.Offset + (param.IsMatrix ? param.Rows * 16 * param.ArraySize : 16 * (param.ArraySize - 1) + param.Columns * 4);
                    if (paramEnd > staticPrefixEnd) staticPrefixEnd = Math.Min(alignedSize, paramEnd);

                    if (param.Name == "unity_InstanceCount" && !param.IsMatrix && param.ArraySize == 1 && param.Offset >= 0 && param.Offset + 4 <= alignedSize)
                    {
                        instanceCountSlot = new DrawCallInstanceCountSlot(param.Offset, (byte)param.Type);
                        if (anyPatched) unpatchedParams!.Add(param);
                        continue;
                    }

                    bool isFramePatched = false;
                    if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var matrixKind))
                    {
                        if (matrixKind != PerDrawMatrixKind.WorldToLight)
                        {
                            // A non-instanced live per-object transform matrix in any stage would read instance 0 for all instances.
                            analysis.Rejected = true;
                            return null!;
                        }
                        matrixSlots ??= [];
                        matrixSlots.Add(new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, matrixKind));
                    }
                    else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vectorKind))
                    {
                        vectorSlots ??= [];
                        vectorSlots.Add(new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vectorKind));
                        switch (vectorKind)
                        {
                            case PerDrawVectorKind.RenderingLayer:
                                analysis.HasScalarRenderingLayer = true;
                                break;
                            case PerDrawVectorKind.LightmapST:
                                analysis.HasScalarLightmapST = true;
                                break;
                            case PerDrawVectorKind.LightData:
                            case PerDrawVectorKind.LightIndices:
                                analysis.HasScalarUrpLightIndices = true;
                                break;
                            case PerDrawVectorKind.BuiltIn4LightPosX0:
                            case PerDrawVectorKind.BuiltIn4LightPosY0:
                            case PerDrawVectorKind.BuiltIn4LightPosZ0:
                            case PerDrawVectorKind.BuiltIn4LightAtten0:
                            case PerDrawVectorKind.BuiltInLightColorArray:
                            case PerDrawVectorKind.BuiltInLightColor0:
                            case PerDrawVectorKind.BuiltInLightColor1:
                            case PerDrawVectorKind.BuiltInLightColor2:
                            case PerDrawVectorKind.BuiltInLightColor3:
                                analysis.HasScalarBuiltInVertexLights = true;
                                break;
                        }
                    }
                    else
                    {
                        if (TryClassifyFramePatch(param, alignedSize, scene, out var patchKind))
                        {
                            framePatchSlots ??= [];
                            framePatchSlots.Add(new FramePatchSlot(param, patchKind));
                            needsFrameRefresh = true;
                            isFramePatched = true;
                        }
                        else if (IsFrameDependentParameter(param, scene, draw, grabTextures))
                        {
                            needsFrameRefresh = true;
                        }
                    }

                    if (isFramePatched)
                    {
                        if (!anyPatched)
                        {
                            anyPatched = true;
                            unpatchedParams = new List<ShaderPreviewParameter>(bufferParams.Length);
                            for (int prev = 0; prev < pIdx; prev++)
                            {
                                if (!ReferenceEquals(bufferParams[prev], unusedVertexParameter))
                                {
                                    unpatchedParams.Add(bufferParams[prev]);
                                }
                            }
                        }
                    }
                    else if (anyPatched)
                    {
                        unpatchedParams!.Add(param);
                    }
                }

                ShaderPreviewBuffer? unifiedBindBuffer = anyPatched
                    ? buffer with { Parameters = unpatchedParams!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatchedParams.ToArray() }
                    : null;

                var dynArrs = dynamicArrayPlans?.ToArray();
                var uniArrs = uniformArrayPlans?.ToArray();
                var matSlotArr = matrixSlots?.ToArray();
                var vecSlotArr = vectorSlots?.ToArray();
                var patchSlotArr = framePatchSlots?.ToArray();

                CompiledConstantBuffer compiled;
                if (dynArrs is { Length: > 0 })
                {
                    byte[]? prefixBase = staticPrefixEnd > 0 ? new byte[staticPrefixEnd] : null;
                    if (!needsFrameRefresh)
                    {
                        var scratch = _instancedCompileScratch.AsSpan(0, alignedSize);
                        ShaderPreviewService.BindConstantsInto(
                            scratch, scene, probeDraw, buffer,
                            NumericsMatrix4x4.Identity, ProbeProjection, NumericsVector3.Zero, ProbeTargetSize,
                            activeCaptures, 0f, 0f, null, null, null, null, unusedVertexParameter);
                        if (prefixBase != null)
                        {
                            scratch[..staticPrefixEnd].CopyTo(prefixBase);
                        }
                        for (int a = 0; a < dynArrs.Length; a++)
                        {
                            scratch.Slice(dynArrs[a].BaseOffset, dynArrs[a].ElementStride).CopyTo(dynArrs[a].Element0Template);
                        }
                        if (uniArrs != null)
                        {
                            for (int a = 0; a < uniArrs.Length; a++)
                            {
                                scratch.Slice(uniArrs[a].BaseOffset, uniArrs[a].ElementStride).CopyTo(uniArrs[a].Element0Template);
                            }
                        }
                    }

                    var gpuBuf = GetOrCreateSharedDynamicPerDrawBuffer(stageKind, buffer.Slot, alignedSize);
                    compiled = new CompiledConstantBuffer(
                        buffer, buffer.Slot, BufferUpdateFrequency.PerDraw, needsFrameRefresh,
                        gpuBuf, prefixBase, scratchData: null, matSlotArr, vecSlotArr, patchSlotArr,
                        cbNeedsInverseWorld, cbNeedsModelView, cbNeedsItmv, unifiedBindBuffer,
                        instancedArrays: dynArrs, uniformInstancedArrays: uniArrs,
                        instanceCountSlot: instanceCountSlot, instancedAlignedSize: alignedSize,
                        instancedStaticPrefixEnd: staticPrefixEnd, maxBatchInstances: cbMaxBatch);
                    perDrawList.Add(compiled);
                }
                else if (instanceCountSlot.HasValue || matSlotArr is { Length: > 0 } || vecSlotArr is { Length: > 0 })
                {
                    var baseData = new byte[alignedSize];
                    if (!needsFrameRefresh)
                    {
                        ShaderPreviewService.BindConstantsInto(
                            baseData, scene, probeDraw, buffer,
                            NumericsMatrix4x4.Identity, ProbeProjection, NumericsVector3.Zero, ProbeTargetSize,
                            activeCaptures, 0f, 0f, null, null, null, null, unusedVertexParameter);
                        if (uniArrs != null)
                        {
                            ReplicateUniformInstancedArrays(baseData, uniArrs);
                        }
                    }
                    var gpuBuf = GetOrCreateSharedDynamicPerDrawBuffer(stageKind, buffer.Slot, alignedSize);
                    compiled = new CompiledConstantBuffer(
                        buffer, buffer.Slot, BufferUpdateFrequency.PerDraw, needsFrameRefresh,
                        gpuBuf, baseData, new byte[alignedSize], matSlotArr, vecSlotArr, patchSlotArr,
                        cbNeedsInverseWorld, cbNeedsModelView, cbNeedsItmv, unifiedBindBuffer,
                        uniformInstancedArrays: uniArrs, instanceCountSlot: instanceCountSlot,
                        instancedAlignedSize: alignedSize, instancedStaticPrefixEnd: alignedSize, maxBatchInstances: cbMaxBatch);
                    perDrawList.Add(compiled);
                }
                else if (needsFrameRefresh)
                {
                    var pureGlobalKey = uniArrs == null
                        ? TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                            passDomain, isLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures)
                        : null;
                    if (pureGlobalKey != null)
                    {
                        if (!_sharedPerFrameBuffers.TryGetValue(pureGlobalKey, out var sharedEntry))
                        {
                            var scratchData = new byte[alignedSize];
                            var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                            sharedEntry = new SharedPerFrameBufferEntry(gpuBuf, scratchData);
                            _sharedPerFrameBuffers.Add(pureGlobalKey, sharedEntry);
                        }
                        compiled = new CompiledConstantBuffer(
                            buffer, buffer.Slot, BufferUpdateFrequency.PerFrame, needsFrameRefresh: true,
                            sharedEntry.GpuBuffer, baseData: null, sharedEntry.ScratchData,
                            null, null, patchSlotArr, false, false, false, unifiedBindBuffer,
                            sharedPerFrame: sharedEntry);
                    }
                    else
                    {
                        var scratchData = new byte[alignedSize];
                        var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                        ownedConstantBuffers.Add(gpuBuf);
                        compiled = new CompiledConstantBuffer(
                            buffer, buffer.Slot, BufferUpdateFrequency.PerFrame, needsFrameRefresh: true,
                            gpuBuf, baseData: null, scratchData,
                            null, null, patchSlotArr, false, false, false, unifiedBindBuffer,
                            uniformInstancedArrays: uniArrs, instancedAlignedSize: alignedSize);
                    }
                }
                else
                {
                    var staticData = ShaderPreviewService.BindConstants(
                        scene, probeDraw, buffer,
                        NumericsMatrix4x4.Identity, ProbeProjection, NumericsVector3.Zero, ProbeTargetSize,
                        activeCaptures, 0f, 0f, null, null, null, null, unusedVertexParameter);
                    if (uniArrs != null)
                    {
                        ReplicateUniformInstancedArrays(staticData, uniArrs);
                    }
                    var gpuBuf = _device.CreateBuffer<byte>(staticData, PreviewBufferKind.Constant, mutable: false);
                    ownedConstantBuffers.Add(gpuBuf);
                    compiled = new CompiledConstantBuffer(
                        buffer, buffer.Slot, BufferUpdateFrequency.Static, needsFrameRefresh: false,
                        gpuBuf, null, null, null, null, null, false, false, false,
                        uniformInstancedArrays: uniArrs, instancedAlignedSize: alignedSize);
                }

                compiledBuffers[i] = compiled;
                anyNeedsFrameRefresh |= needsFrameRefresh;
                anyNeedsInverseWorld |= cbNeedsInverseWorld;
                anyNeedsModelView |= cbNeedsModelView;
                anyNeedsItmv |= cbNeedsItmv;
            }

            // Compile texture, inline sampler, and structured buffer bindings identically to CompileStage.
            bool usesDynamicPerDrawTextures = false;
            var compiledTextures = new CompiledTextureBinding[stage.Textures.Length];
            for (int i = 0; i < stage.Textures.Length; i++)
            {
                var binding = stage.Textures[i];
                string name = draw.TextureSource(binding.Name);
                if (grabTextures != null && grabTextures.Contains(name))
                {
                    compiledTextures[i] = new CompiledTextureBinding(binding.Slot, binding.SamplerSlot, DynamicTextureKind.CameraOpaque, default);
                }
                else if (scene.CameraTextures.Contains(name))
                {
                    if (!isSrp) { analysis.Rejected = true; return null!; }
                    var kind = !ShaderPreviewService.IsCameraDepthInput(name) ? DynamicTextureKind.CameraOpaque
                        : binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray ? DynamicTextureKind.CameraDepthArray
                        : DynamicTextureKind.CameraDepth;
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.HdrpSettings is { Decals: true } && binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray
                    && name is "_DBufferTexture0" or "_DBufferTexture1" or "_DBufferTexture2" or "_DBufferTexture3")
                {
                    var kind = (DynamicTextureKind)((int)DynamicTextureKind.HdrpDBuffer0 + name[^1] - '0');
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.UniversalPipeline && TryMapUrpStageTexture(name, binding.Dimension, out var urpDynKind))
                {
                    if (urpDynKind is >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2)
                    {
                        _decalInputs.Add(urpDynKind);
                        compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, urpDynKind, default);
                    }
                    else
                    {
                        ShaderPreviewRenderer.GpuTexture gpuTex = default;
                        if (materialTextures.TryGetValue(name, out var existingTex))
                        {
                            gpuTex = existingTex;
                        }
                        else if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        if (urpDynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1)
                        {
                            usesDynamicPerDrawTextures = true;
                        }
                        compiledTextures[i] = new CompiledTextureBinding(binding.Slot, binding.SamplerSlot, urpDynKind, gpuTex);
                    }
                }
                else
                {
                    var dynKind = ClassifyDynamicTexture(name, binding.Dimension, scene.PipelineKind);
                    ShaderPreviewRenderer.GpuTexture gpuTex = default;
                    if (!materialTextures.TryGetValue(name, out gpuTex))
                    {
                        if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        else if (dynKind is not DynamicTextureKind.SpecCube1)
                        {
                            analysis.Rejected = true;
                            return null!;
                        }
                    }
                    if (dynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                        or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                    {
                        usesDynamicPerDrawTextures = true;
                    }
                    compiledTextures[i] = new CompiledTextureBinding(binding.Slot, binding.SamplerSlot, dynKind, gpuTex);
                }
            }

            var compiledSamplers = new CompiledSamplerBinding[stage.InlineSamplers.Length];
            for (int i = 0; i < stage.InlineSamplers.Length; i++)
            {
                var binding = stage.InlineSamplers[i];
                var settings = (binding.Filter, binding.Wrap, binding.IsComparison);
                if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                {
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(
                        binding.Filter, binding.Wrap,
                        Comparison: binding.IsComparison,
                        ComparisonFunc: binding.IsComparison ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.LEqual,
                        BorderZero: binding.IsComparison));
                    _inlineSamplers.Add(settings, sampler);
                }
                compiledSamplers[i] = new CompiledSamplerBinding(binding.Slot, sampler);
            }

            bool usesForwardPlusBuffers = false;
            var structuredList = new List<CompiledStructuredBinding>(stage.StructuredBuffers.Length + declaredStructured.Length);
            HashSet<int>? boundSbSlots = null;
            for (int i = 0; i < stage.StructuredBuffers.Length; i++)
            {
                var binding = stage.StructuredBuffers[i];
                boundSbSlots ??= [];
                if (!boundSbSlots.Add(binding.Slot)) continue;

                int declaredStride = FindStructuredStride(declaredStructured, binding.Slot);
                GpuBufferHandle sbHandle;
                if ((draw.StructuredBuffers?.TryGetValue(binding.Name, out var sbData) == true ||
                     scene.StructuredBuffers?.TryGetValue(binding.Name, out sbData) == true) &&
                    sbData != null)
                {
                    sbHandle = GetOrCreateNamedStructuredBuffer(binding.Name, sbData, declaredStride);
                }
                else
                {
                    sbHandle = GetOrCreateDefaultStructuredBuffer(declaredStride > 0 ? declaredStride : 16);
                }

                var dynSbKind = ClassifyDynamicStructuredBuffer(binding.Name, scene.PipelineKind, declaredStride);
                if (dynSbKind is DynamicStructuredKind.AdditionalLights
                    or DynamicStructuredKind.ForwardPlusZBins
                    or DynamicStructuredKind.ForwardPlusTiles)
                {
                    usesForwardPlusBuffers = true;
                }
                structuredList.Add(new CompiledStructuredBinding(binding.Slot, declaredStride, dynSbKind, sbHandle));
            }

            if (isSrp && declaredStructured.Length > 0)
            {
                for (int i = 0; i < declaredStructured.Length; i++)
                {
                    var decl = declaredStructured[i];
                    boundSbSlots ??= [];
                    if (boundSbSlots.Add(decl.Slot))
                    {
                        structuredList.Add(new CompiledStructuredBinding(
                            decl.Slot, decl.Stride, DynamicStructuredKind.None,
                            GetOrCreateDefaultStructuredBuffer(decl.Stride > 0 ? decl.Stride : 16)));
                    }
                }
            }

            return new CompiledStage(
                compiledBuffers, perDrawList.ToArray(), compiledTextures, compiledSamplers,
                structuredList.ToArray(), anyNeedsFrameRefresh, anyNeedsInverseWorld,
                anyNeedsModelView, anyNeedsItmv, usesDynamicPerDrawTextures, usesForwardPlusBuffers);
        }

        private CompiledStage CompileStage(
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewDraw probeDraw,
            ShaderPreviewStage stage,
            ShaderPreviewParameter? unusedVertexParameter,
            (int Slot, int Stride)[] declaredStructured,
            bool isSrp,
            Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures,
            List<GpuBufferHandle> ownedConstantBuffers,
            bool isForwardBase,
            bool isForwardAdd = false,
            IReadOnlySet<string>? grabTextures = null,
            ShaderPreviewProgramKind stageKind = ShaderPreviewProgramKind.Vertex,
            PerFramePassDomain passDomain = PerFramePassDomain.Private,
            bool? isLinear = null)
        {
            if (stage.StructuredBuffers.Length != 0 && !isSrp)
            {
                throw new NotSupportedException($"pass '{draw.Pass.PassName}' reads structured buffers");
            }

            bool effectiveLinear = isLinear ?? (isSrp || scene.LinearColorSpace);
            var activeCaptures = grabTextures ?? NoCapturedTextures;
            var compiledBuffers = new CompiledConstantBuffer[stage.Buffers.Length];
            var perDrawList = new List<CompiledConstantBuffer>();
            bool anyNeedsFrameRefresh = false;
            bool anyNeedsInverseWorld = false;
            bool anyNeedsModelView = false;
            bool anyNeedsItmv = false;
            bool allowSoft = scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;

            for (int i = 0; i < stage.Buffers.Length; i++)
            {
                var buffer = stage.Buffers[i];
                int alignedSize = (buffer.Size + 15) & ~15;
                List<PerDrawMatrixSlot>? matrixSlots = null;
                List<PerDrawVectorSlot>? vectorSlots = null;
                List<FramePatchSlot>? framePatchSlots = null;
                List<ShaderPreviewParameter>? unpatchedParams = null;
                bool anyPatched = false;
                bool needsFrameRefresh = false;
                bool needsInverseWorld = false;
                bool needsModelView = false;
                bool needsItmv = false;

                var bufferParams = buffer.Parameters;
                for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
                {
                    var param = bufferParams[pIdx];
                    if (ReferenceEquals(param, unusedVertexParameter))
                    {
                        continue;
                    }

                    bool isFramePatched = false;
                    if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var matrixKind))
                    {
                        matrixSlots ??= [];
                        matrixSlots.Add(new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, matrixKind));
                        needsInverseWorld |= matrixKind == PerDrawMatrixKind.WorldToObject;
                        needsModelView |= matrixKind is PerDrawMatrixKind.ModelView or PerDrawMatrixKind.ModelViewProjection or PerDrawMatrixKind.InverseTransposeModelView;
                        needsItmv |= matrixKind == PerDrawMatrixKind.InverseTransposeModelView;
                    }
                    else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vectorKind))
                    {
                        vectorSlots ??= [];
                        vectorSlots.Add(new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vectorKind));
                    }
                    else
                    {
                        if (TryClassifyFramePatch(param, alignedSize, scene, out var patchKind))
                        {
                            framePatchSlots ??= [];
                            framePatchSlots.Add(new FramePatchSlot(param, patchKind));
                            needsFrameRefresh = true;
                            isFramePatched = true;
                        }
                        else if (IsFrameDependentParameter(param, scene, draw, grabTextures))
                        {
                            needsFrameRefresh = true;
                        }
                    }

                    if (isFramePatched)
                    {
                        if (!anyPatched)
                        {
                            anyPatched = true;
                            unpatchedParams = new List<ShaderPreviewParameter>(bufferParams.Length);
                            for (int prev = 0; prev < pIdx; prev++)
                            {
                                if (!ReferenceEquals(bufferParams[prev], unusedVertexParameter))
                                {
                                    unpatchedParams.Add(bufferParams[prev]);
                                }
                            }
                        }
                    }
                    else if (anyPatched)
                    {
                        unpatchedParams!.Add(param);
                    }
                }

                ShaderPreviewBuffer? unifiedBindBuffer = anyPatched
                    ? buffer with { Parameters = unpatchedParams!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatchedParams.ToArray() }
                    : null;

                CompiledConstantBuffer compiled;
                if (matrixSlots is { Count: > 0 } || vectorSlots is { Count: > 0 })
                {
                    var matrixSlotArray = matrixSlots?.ToArray();
                    var vectorSlotArray = vectorSlots?.ToArray();
                    var framePatchArray = framePatchSlots?.ToArray();
                    bool isShadowOrLayerOnly = (matrixSlotArray == null || matrixSlotArray.Length == 0)
                        && vectorSlotArray is { Length: > 0 }
                        && vectorSlotArray.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
                    var pureGlobalKey = isShadowOrLayerOnly
                        ? TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                            passDomain, effectiveLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures)
                        : null;

                    if (isShadowOrLayerOnly && pureGlobalKey != null)
                    {
                        if (!_sharedShadowLayerGroups.TryGetValue(pureGlobalKey, out var slGroup))
                        {
                            var slBase = new byte[alignedSize];
                            var slScratch = new byte[alignedSize];
                            if (!needsFrameRefresh)
                            {
                                ShaderPreviewService.BindConstantsInto(
                                    slBase,
                                    scene,
                                    probeDraw,
                                    buffer,
                                    NumericsMatrix4x4.Identity,
                                    ProbeProjection,
                                    NumericsVector3.Zero,
                                    ProbeTargetSize,
                                    activeCaptures,
                                    0f,
                                    0f,
                                    null,
                                    null,
                                    null,
                                    null,
                                    unusedVertexParameter);
                            }
                            slGroup = new SharedShadowLayerBufferGroup(slBase, slScratch);
                            _sharedShadowLayerGroups.Add(pureGlobalKey, slGroup);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            gpuBuffer: default,
                            slGroup.BaseData,
                            slGroup.ScratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer,
                            sharedShadowLayer: slGroup);
                        perDrawList.Add(compiled);
                    }
                    else if (!isShadowOrLayerOnly && TryExtractPureGlobalSpecs(buffer, scene, draw, unusedVertexParameter, passDomain, grabTextures,
                        out var spSpecs, out bool spHasCamOrGrabTex, out bool spHasUnusedVertex))
                    {
                        var lightsArray = scene.Lights.Count == 0
                            ? Array.Empty<ShaderPreviewLight>()
                            : scene.Lights as ShaderPreviewLight[] ?? scene.Lights.ToArray();
                        var bucketKey = new SharedPerDrawBucketKey(
                            passDomain,
                            buffer.Name,
                            alignedSize,
                            scene.PipelineKind,
                            scene.PipelineProvider?.GetType(),
                            scene.Geometry,
                            scene.UniversalPipeline,
                            effectiveLinear,
                            scene.SerializedShader,
                            isForwardBase,
                            isForwardAdd,
                            allowSoft,
                            scene.AmbientLinear,
                            draw.Light,
                            lightsArray);

                        bool canMergeSubsets = !spHasCamOrGrabTex && !spHasUnusedVertex;
                        var paramEntries = new List<SharedPerDrawParamEntry>(spSpecs.Length);
                        int specIdx = 0;
                        for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
                        {
                            var param = bufferParams[pIdx];
                            if (ReferenceEquals(param, unusedVertexParameter))
                            {
                                continue;
                            }
                            var spec = spSpecs[specIdx++];
                            if (!TryGetParamByteRange(in spec, alignedSize, out int pStart, out int pEnd))
                            {
                                canMergeSubsets = false;
                            }
                            PerDrawMatrixSlot? pMatrix = null;
                            PerDrawVectorSlot? pVector = null;
                            FramePatchSlot? pPatch = null;
                            bool pIsPatched = false;
                            if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var mKind))
                            {
                                pMatrix = new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, mKind);
                            }
                            else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vKind))
                            {
                                pVector = new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vKind);
                            }
                            else if (TryClassifyFramePatch(param, alignedSize, scene, out var fpKind))
                            {
                                pPatch = new FramePatchSlot(param, fpKind);
                                pIsPatched = true;
                            }

                            if (canMergeSubsets)
                            {
                                for (int prev = 0; prev < paramEntries.Count; prev++)
                                {
                                    var prevEntry = paramEntries[prev];
                                    if (pStart < prevEntry.End && prevEntry.Start < pEnd && spec != prevEntry.Spec)
                                    {
                                        canMergeSubsets = false;
                                        break;
                                    }
                                }
                            }
                            paramEntries.Add(new SharedPerDrawParamEntry(spec, param, pStart, pEnd, pMatrix, pVector, pPatch, pIsPatched));
                        }

                        if (!_sharedPerDrawBuffers.TryGetValue(bucketKey, out var bucketList))
                        {
                            bucketList = [];
                            _sharedPerDrawBuffers.Add(bucketKey, bucketList);
                        }

                        SharedPerDrawBufferEntry? sharedPerDraw = null;
                        if (canMergeSubsets)
                        {
                            for (int bIdx = 0; bIdx < bucketList.Count; bIdx++)
                            {
                                if (bucketList[bIdx].IsCompatibleWith(paramEntries))
                                {
                                    sharedPerDraw = bucketList[bIdx];
                                    break;
                                }
                            }
                        }
                        else
                        {
                            for (int bIdx = 0; bIdx < bucketList.Count; bIdx++)
                            {
                                if (!bucketList[bIdx].CanMerge && bucketList[bIdx].HasExactSpecs(paramEntries))
                                {
                                    sharedPerDraw = bucketList[bIdx];
                                    break;
                                }
                            }
                        }

                        if (sharedPerDraw != null)
                        {
                            if (canMergeSubsets && sharedPerDraw.MergeFrom(paramEntries, needsFrameRefresh))
                            {
                                sharedPerDraw.LastUploadedDrawSeq = 0;
                                if (sharedPerDraw.NeedsFrameRefresh)
                                {
                                    sharedPerDraw.BaseLastUpdatedFrameId = 0;
                                }
                                else
                                {
                                    ShaderPreviewService.BindConstantsInto(
                                        sharedPerDraw.BaseData,
                                        scene,
                                        probeDraw,
                                        sharedPerDraw.MergedBuffer,
                                        NumericsMatrix4x4.Identity,
                                        ProbeProjection,
                                        NumericsVector3.Zero,
                                        ProbeTargetSize,
                                        activeCaptures,
                                        0f,
                                        0f,
                                        null,
                                        null,
                                        null,
                                        null,
                                        unusedVertexParameter: null);
                                }
                            }
                        }
                        else
                        {
                            var spBase = new byte[alignedSize];
                            var spScratch = new byte[alignedSize];
                            sharedPerDraw = new SharedPerDrawBufferEntry(
                                buffer.Name,
                                buffer.Slot,
                                alignedSize,
                                spBase,
                                spScratch,
                                gpuBuffer: default,
                                canMergeSubsets,
                                needsFrameRefresh,
                                paramEntries);
                            if (!needsFrameRefresh)
                            {
                                ShaderPreviewService.BindConstantsInto(
                                    spBase,
                                    scene,
                                    probeDraw,
                                    sharedPerDraw.MergedBuffer,
                                    NumericsMatrix4x4.Identity,
                                    ProbeProjection,
                                    NumericsVector3.Zero,
                                    ProbeTargetSize,
                                    activeCaptures,
                                    0f,
                                    0f,
                                    null,
                                    null,
                                    null,
                                    null,
                                    unusedVertexParameter: null);
                            }
                            sharedPerDraw.GpuBuffer = _device.CreateBuffer<byte>(spBase, PreviewBufferKind.Constant, mutable: true);
                            bucketList.Add(sharedPerDraw);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            sharedPerDraw.GpuBuffer,
                            sharedPerDraw.BaseData,
                            sharedPerDraw.ScratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer,
                            sharedPerDraw: sharedPerDraw);
                        perDrawList.Add(compiled);
                    }
                    else
                    {
                        var baseData = new byte[alignedSize];
                        if (!needsFrameRefresh)
                        {
                            ShaderPreviewService.BindConstantsInto(
                                baseData,
                                scene,
                                probeDraw,
                                buffer,
                                NumericsMatrix4x4.Identity,
                                ProbeProjection,
                                NumericsVector3.Zero,
                                ProbeTargetSize,
                                activeCaptures,
                                0f,
                                0f,
                                null,
                                null,
                                null,
                                null,
                                unusedVertexParameter);
                        }

                        var scratchData = new byte[alignedSize];
                        bool isPureRenderingLayerOnly = !needsFrameRefresh
                            && (matrixSlotArray == null || matrixSlotArray.Length == 0)
                            && vectorSlotArray is { Length: > 0 }
                            && vectorSlotArray.All(static v => v.Kind == PerDrawVectorKind.RenderingLayer);
                        if (isPureRenderingLayerOnly)
                        {
                            for (int s = 0; s < vectorSlotArray!.Length; s++)
                            {
                                WriteUInt32VectorRaw(baseData, vectorSlotArray[s].Offset, vectorSlotArray[s].Columns, 1u);
                            }
                        }

                        GpuBufferHandle gpuBuf;
                        if (!isShadowOrLayerOnly && passDomain != PerFramePassDomain.Private)
                        {
                            gpuBuf = GetOrCreateSharedDynamicPerDrawBuffer(stageKind, buffer.Slot, alignedSize);
                        }
                        else
                        {
                            gpuBuf = _device.CreateBuffer<byte>(baseData, PreviewBufferKind.Constant, mutable: true);
                            ownedConstantBuffers.Add(gpuBuf);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            gpuBuf,
                            baseData,
                            scratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer);
                        if (isPureRenderingLayerOnly)
                        {
                            compiled.HasUploadedStaticState = true;
                            compiled.LastUploadedRenderingLayerMask = 1u;
                        }
                        perDrawList.Add(compiled);
                    }
                }
                else if (needsFrameRefresh)
                {
                    var pureGlobalKey = TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                        passDomain, effectiveLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures);
                    if (pureGlobalKey != null)
                    {
                        if (!_sharedPerFrameBuffers.TryGetValue(pureGlobalKey, out var sharedEntry))
                        {
                            var scratchData = new byte[alignedSize];
                            var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                            sharedEntry = new SharedPerFrameBufferEntry(gpuBuf, scratchData);
                            _sharedPerFrameBuffers.Add(pureGlobalKey, sharedEntry);
                        }
                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerFrame,
                            needsFrameRefresh: true,
                            sharedEntry.GpuBuffer,
                            baseData: null,
                            sharedEntry.ScratchData,
                            perDrawMatrices: null,
                            perDrawVectors: null,
                            framePatchSlots?.ToArray(),
                            needsInverseWorld: false,
                            needsModelView: false,
                            needsInverseTransposeModelView: false,
                            unifiedBindBuffer,
                            sharedPerFrame: sharedEntry);
                    }
                    else
                    {
                        var scratchData = new byte[alignedSize];
                        var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                        ownedConstantBuffers.Add(gpuBuf);
                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerFrame,
                            needsFrameRefresh: true,
                            gpuBuf,
                            baseData: null,
                            scratchData,
                            perDrawMatrices: null,
                            perDrawVectors: null,
                            framePatchSlots?.ToArray(),
                            needsInverseWorld: false,
                            needsModelView: false,
                            needsInverseTransposeModelView: false,
                            unifiedBindBuffer);
                    }
                }
                else
                {
                    var staticData = ShaderPreviewService.BindConstants(
                        scene,
                        probeDraw,
                        buffer,
                        NumericsMatrix4x4.Identity,
                        ProbeProjection,
                        NumericsVector3.Zero,
                        ProbeTargetSize,
                        activeCaptures,
                        0f,
                        0f,
                        null,
                        null,
                        null,
                        null,
                        unusedVertexParameter);
                    var gpuBuf = _device.CreateBuffer<byte>(staticData, PreviewBufferKind.Constant, mutable: false);
                    ownedConstantBuffers.Add(gpuBuf);
                    compiled = new CompiledConstantBuffer(
                        buffer,
                        buffer.Slot,
                        BufferUpdateFrequency.Static,
                        needsFrameRefresh: false,
                        gpuBuf,
                        baseData: null,
                        scratchData: null,
                        perDrawMatrices: null,
                        perDrawVectors: null,
                        framePatches: null,
                        needsInverseWorld: false,
                        needsModelView: false,
                        needsInverseTransposeModelView: false);
                }

                compiledBuffers[i] = compiled;
                anyNeedsFrameRefresh |= needsFrameRefresh;
                anyNeedsInverseWorld |= needsInverseWorld;
                anyNeedsModelView |= needsModelView;
                anyNeedsItmv |= needsItmv;
            }

            bool usesDynamicPerDrawTextures = false;
            var compiledTextures = new CompiledTextureBinding[stage.Textures.Length];
            for (int i = 0; i < stage.Textures.Length; i++)
            {
                var binding = stage.Textures[i];
                string name = draw.TextureSource(binding.Name);
                if (grabTextures != null && grabTextures.Contains(name))
                {
                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        DynamicTextureKind.CameraOpaque,
                        StaticTexture: default);
                }
                else if (scene.CameraTextures.Contains(name))
                {
                    if (!isSrp)
                    {
                        throw new NotSupportedException($"texture '{binding.Name}' is provided by the camera");
                    }
                    var kind = !ShaderPreviewService.IsCameraDepthInput(name) ? DynamicTextureKind.CameraOpaque
                        : binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray ? DynamicTextureKind.CameraDepthArray
                        : DynamicTextureKind.CameraDepth;
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.HdrpSettings is { Decals: true } && binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray
                    && name is "_DBufferTexture0" or "_DBufferTexture1" or "_DBufferTexture2" or "_DBufferTexture3")
                {
                    var kind = (DynamicTextureKind)((int)DynamicTextureKind.HdrpDBuffer0 + name[^1] - '0');
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.UniversalPipeline && TryMapUrpStageTexture(name, binding.Dimension, out var urpDynKind))
                {
                    if (urpDynKind is >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2)
                    {
                        _decalInputs.Add(urpDynKind);
                        compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, urpDynKind, default);
                    }
                    else
                    {
                        ShaderPreviewRenderer.GpuTexture gpuTex = default;
                        if (materialTextures.TryGetValue(name, out var existingTex))
                        {
                            gpuTex = existingTex;
                        }
                        else if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        if (urpDynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1)
                        {
                            usesDynamicPerDrawTextures = true;
                        }
                        compiledTextures[i] = new CompiledTextureBinding(
                            binding.Slot,
                            binding.SamplerSlot,
                            urpDynKind,
                            StaticTexture: gpuTex);
                    }
                }
                else
                {
                    var dynKind = ClassifyDynamicTexture(name, binding.Dimension, scene.PipelineKind);
                    ShaderPreviewRenderer.GpuTexture gpuTex = default;
                    if (!materialTextures.TryGetValue(name, out gpuTex))
                    {
                        if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        else if (dynKind is not DynamicTextureKind.SpecCube1)
                        {
                            throw new InvalidDataException($"Texture '{binding.Name}' is unavailable in the scene.");
                        }
                    }

                    if (dynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                        or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                    {
                        usesDynamicPerDrawTextures = true;
                    }

                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        dynKind,
                        StaticTexture: gpuTex);
                }
            }

            var compiledSamplers = new CompiledSamplerBinding[stage.InlineSamplers.Length];
            for (int i = 0; i < stage.InlineSamplers.Length; i++)
            {
                var binding = stage.InlineSamplers[i];
                var settings = (binding.Filter, binding.Wrap, binding.IsComparison);
                if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                {
                    // Reversed-Z scene rendering requires GEqual + BorderZero for shadow comparison samplers.
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(
                        binding.Filter,
                        binding.Wrap,
                        Comparison: binding.IsComparison,
                        ComparisonFunc: binding.IsComparison ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.LEqual,
                        BorderZero: binding.IsComparison));
                    _inlineSamplers.Add(settings, sampler);
                }
                compiledSamplers[i] = new CompiledSamplerBinding(binding.Slot, sampler);
            }

            bool usesForwardPlusBuffers = false;
            var structuredList = new List<CompiledStructuredBinding>(stage.StructuredBuffers.Length + declaredStructured.Length);
            HashSet<int>? boundSbSlots = null;
            for (int i = 0; i < stage.StructuredBuffers.Length; i++)
            {
                var binding = stage.StructuredBuffers[i];
                boundSbSlots ??= [];
                if (!boundSbSlots.Add(binding.Slot))
                {
                    continue;
                }

                int declaredStride = FindStructuredStride(declaredStructured, binding.Slot);
                GpuBufferHandle sbHandle;
                if ((draw.StructuredBuffers?.TryGetValue(binding.Name, out var sbData) == true ||
                     scene.StructuredBuffers?.TryGetValue(binding.Name, out sbData) == true) &&
                    sbData != null)
                {
                    sbHandle = GetOrCreateNamedStructuredBuffer(binding.Name, sbData, declaredStride);
                }
                else
                {
                    sbHandle = GetOrCreateDefaultStructuredBuffer(declaredStride > 0 ? declaredStride : 16);
                }

                var dynSbKind = ClassifyDynamicStructuredBuffer(binding.Name, scene.PipelineKind, declaredStride);
                if (dynSbKind is DynamicStructuredKind.AdditionalLights
                    or DynamicStructuredKind.ForwardPlusZBins
                    or DynamicStructuredKind.ForwardPlusTiles)
                {
                    usesForwardPlusBuffers = true;
                }

                structuredList.Add(new CompiledStructuredBinding(binding.Slot, declaredStride, dynSbKind, sbHandle));
            }

            if (isSrp && declaredStructured.Length > 0)
            {
                for (int i = 0; i < declaredStructured.Length; i++)
                {
                    var decl = declaredStructured[i];
                    boundSbSlots ??= [];
                    if (boundSbSlots.Add(decl.Slot))
                    {
                        structuredList.Add(new CompiledStructuredBinding(
                            decl.Slot,
                            decl.Stride,
                            DynamicStructuredKind.None,
                            GetOrCreateDefaultStructuredBuffer(decl.Stride > 0 ? decl.Stride : 16)));
                    }
                }
            }

            return new CompiledStage(
                compiledBuffers,
                perDrawList.ToArray(),
                compiledTextures,
                compiledSamplers,
                structuredList.ToArray(),
                anyNeedsFrameRefresh,
                anyNeedsInverseWorld,
                anyNeedsModelView,
                anyNeedsItmv,
                usesDynamicPerDrawTextures,
                usesForwardPlusBuffers);
        }

        private static bool TryMapUrpStageTexture(
            string name,
            ShaderPreviewTextureDimension dimension,
            out DynamicTextureKind kind)
        {
            kind = ShaderPreviewService.ClassifyUrpDynamicTexture(name, dimension) switch
            {
                UrpDynamicTextureKind.UrpDBuffer0 => DynamicTextureKind.UrpDBuffer0,
                UrpDynamicTextureKind.UrpDBuffer1 => DynamicTextureKind.UrpDBuffer1,
                UrpDynamicTextureKind.UrpDBuffer2 => DynamicTextureKind.UrpDBuffer2,
                UrpDynamicTextureKind.CameraNormalsTexture => DynamicTextureKind.UrpCameraNormals,
                UrpDynamicTextureKind.RenderingLayersTexture => DynamicTextureKind.UrpRenderingLayers,
                UrpDynamicTextureKind.ScreenSpaceOcclusion => DynamicTextureKind.UrpScreenSpaceOcclusion,
                UrpDynamicTextureKind.SpecCube0 => DynamicTextureKind.SpecCube0,
                UrpDynamicTextureKind.SpecCube1 => DynamicTextureKind.SpecCube1,
                UrpDynamicTextureKind.GlossyEnvironmentCube => DynamicTextureKind.GlossyEnvironmentCube,
                UrpDynamicTextureKind.ReflectionProbeAtlas => DynamicTextureKind.ReflectionProbeAtlas,
                _ => DynamicTextureKind.None
            };
            return kind != DynamicTextureKind.None;
        }

        private static DynamicTextureKind ClassifyDynamicTexture(
            string name,
            ShaderPreviewTextureDimension dimension,
            RenderPipelineKind pipelineKind)
        {
            if (pipelineKind == RenderPipelineKind.Hdrp)
            {
                if (dimension == ShaderPreviewTextureDimension.Texture2D
                    && name is "_ExposureTexture" or "_PrevExposureTexture")
                {
                    return DynamicTextureKind.HdrpExposure;
                }
                if (dimension == ShaderPreviewTextureDimension.TextureCubeArray
                    && name is "_SkyTexture" or "_EnvCubemapTextures")
                {
                    return DynamicTextureKind.HdrpSkyCubeArray;
                }
                if (dimension == ShaderPreviewTextureDimension.Cube && name == "_SkyTexture")
                {
                    return DynamicTextureKind.HdrpSkyCube;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_ShadowmapCascadeAtlas")
                {
                    return DynamicTextureKind.HdrpCascadeShadowAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_ShadowmapAtlas")
                {
                    return DynamicTextureKind.HdrpPunctualShadowAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2DArray && name == HdrpRenderPipelineProvider.DecalPrepassTextureName)
                {
                    return DynamicTextureKind.HdrpDecalPrepass;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_CookieAtlas")
                {
                    return DynamicTextureKind.HdrpCookieAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2DArray && name == "_AmbientOcclusionTexture")
                {
                    return DynamicTextureKind.HdrpAmbientOcclusion;
                }
            }
            else if (pipelineKind == RenderPipelineKind.Urp && TryMapUrpStageTexture(name, dimension, out var urpKind))
            {
                return urpKind;
            }

            if (dimension == ShaderPreviewTextureDimension.Cube)
            {
                return name switch
                {
                    "unity_SpecCube0" => DynamicTextureKind.SpecCube0,
                    "unity_SpecCube1" => DynamicTextureKind.SpecCube1,
                    "_GlossyEnvironmentCubeMap" => DynamicTextureKind.GlossyEnvironmentCube,
                    _ => DynamicTextureKind.None
                };
            }

            if (dimension == ShaderPreviewTextureDimension.Texture2D)
            {
                return name switch
                {
                    "urp_ReflProbes_Atlas" => DynamicTextureKind.ReflectionProbeAtlas,
                    "_MainLightShadowmapTexture" => DynamicTextureKind.MainLightShadowMap,
                    "_ShadowMapTexture" or "_ScreenSpaceShadowmapTexture" => DynamicTextureKind.ScreenSpaceShadowMap,
                    "unity_Lightmap" => DynamicTextureKind.Lightmap,
                    "unity_LightmapInd" => DynamicTextureKind.LightmapDir,
                    "unity_ShadowMask" => DynamicTextureKind.ShadowMask,
                    _ => DynamicTextureKind.None
                };
            }

            return DynamicTextureKind.None;
        }

        private static DynamicStructuredKind ClassifyDynamicStructuredBuffer(
            string name,
            RenderPipelineKind pipelineKind,
            int declaredStride) => name switch
        {
            "_AdditionalLightsBuffer" => DynamicStructuredKind.AdditionalLights,
            "urp_ZBinBuffer" => DynamicStructuredKind.ForwardPlusZBins,
            "urp_TileBuffer" => DynamicStructuredKind.ForwardPlusTiles,
            "_DirectionalLightDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.DirectionalLightDataStride or HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17
                => DynamicStructuredKind.HdrpDirectionalLights,
            "_HDDirectionalShadowData" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.DirectionalShadowDataStride or HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14
                => DynamicStructuredKind.HdrpDirectionalShadowData,
            "_HDShadowDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.HdShadowDataStride or HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17
                => DynamicStructuredKind.HdrpShadowDatas,
            "_LightDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.PunctualLightDataStride
                => DynamicStructuredKind.HdrpPunctualLights,
            _ => DynamicStructuredKind.None
        };

        private static bool TryClassifyPerDrawMatrix(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            bool allowSoft,
            bool isForwardAdd,
            out PerDrawMatrixKind kind)
        {
            kind = default;
            if (!param.IsMatrix || param.ArraySize < 1 || param.Type is not (0 or 3))
            {
                return false;
            }
            if (param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4 ||
                (!allowSoft && (param.Rows != 4 || param.Columns != 4)))
            {
                return false;
            }
            int strideBytes = param.Rows * 16;
            if (param.Offset < 0 || param.Offset > alignedBufferSize - strideBytes)
            {
                return false;
            }

            // Support both non-instanced per-draw matrices and 1-instance INSTANCING_ON arrays / unfolded structs at element [0].
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out bool isStructElement0);
            if (!isStructElement0)
            {
                return false;
            }

            switch (canonicalName)
            {
                case "_Object2World":
                case "unity_ObjectToWorld":
                case "unity_MatrixPreviousM":
                    kind = PerDrawMatrixKind.ObjectToWorld;
                    return true;
                case "_World2Object":
                case "unity_WorldToObject":
                case "unity_MatrixPreviousMI":
                    kind = PerDrawMatrixKind.WorldToObject;
                    return true;
                case "glstate_matrix_modelview0":
                case "unity_MatrixMV":
                    kind = PerDrawMatrixKind.ModelView;
                    return true;
                case "glstate_matrix_mvp":
                case "unity_MatrixMVP":
                    kind = PerDrawMatrixKind.ModelViewProjection;
                    return true;
                case "glstate_matrix_invtrans_modelview0":
                case "unity_MatrixITMV":
                    kind = PerDrawMatrixKind.InverseTransposeModelView;
                    return true;
                case "unity_WorldToLight" when isForwardAdd && param.ArraySize == 1:
                case "_LightMatrix0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawMatrixKind.WorldToLight;
                    return true;
                case HdrpRenderPipelineProvider.NormalToWorldUniform when param.ArraySize == 1:
                    kind = PerDrawMatrixKind.HdrpDecalNormalToWorld;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryClassifyPerDrawVector(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            out PerDrawVectorKind kind)
        {
            kind = default;
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out bool isStructElement0);
            if (!isStructElement0)
            {
                return false;
            }

            bool isRenderingLayer = canonicalName is "unity_RenderingLayer" or HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform;
            if (param.IsMatrix || (param.Type is not (0 or 3) && !(isRenderingLayer && param.Type is 1 or 5))
                || param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            int byteLength = param.Columns * sizeof(float);
            if (param.Offset < 0 || param.ArraySize < 1 || param.Offset + byteLength > alignedBufferSize)
            {
                return false;
            }

            if (param.ArraySize > 1)
            {
                if (isSrp && canonicalName == "unity_LightIndices" && param.ArraySize == 2
                    && param.Offset + (param.ArraySize - 1) * 16 + byteLength <= alignedBufferSize)
                {
                    kind = PerDrawVectorKind.LightIndices;
                    return true;
                }
                if (!isSrp && isForwardBase && canonicalName == "unity_LightColor" && param.ArraySize >= 4
                    && param.Offset + 3 * 16 + byteLength <= alignedBufferSize)
                {
                    kind = PerDrawVectorKind.BuiltInLightColorArray;
                    return true;
                }
            }

            // Element [0] per-draw vectors (covers scalar params and INSTANCING_ON arrays at index 0).
            switch (canonicalName)
            {
                case "_MainLightShadowParams" when isSrp && param.ArraySize == 1:
                    kind = PerDrawVectorKind.MainLightShadowParams;
                    return true;
                case "unity_RenderingLayer" when isSrp:
                    kind = PerDrawVectorKind.RenderingLayer;
                    return true;
                case HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform when isSrp:
                    kind = PerDrawVectorKind.HdrpDecalLayerMask;
                    return true;
                case "unity_WorldTransformParams":
                    kind = PerDrawVectorKind.WorldTransformParams;
                    return true;
                case "unity_LightmapST":
                    kind = PerDrawVectorKind.LightmapST;
                    return true;
                case "unity_Lightmap_HDR":
                    kind = PerDrawVectorKind.LightmapHdr;
                    return true;
                case "unity_LightData" when isSrp:
                    kind = PerDrawVectorKind.LightData;
                    return true;
                case "unity_SpecCube0_HDR":
                    kind = PerDrawVectorKind.SpecCube0Hdr;
                    return true;
                case "unity_SpecCube0_BoxMin":
                    kind = PerDrawVectorKind.SpecCube0BoxMin;
                    return true;
                case "unity_SpecCube0_BoxMax":
                    kind = PerDrawVectorKind.SpecCube0BoxMax;
                    return true;
                case "unity_SpecCube0_ProbePosition":
                    kind = PerDrawVectorKind.SpecCube0ProbePosition;
                    return true;
                case "unity_SpecCube0_Rotation":
                case "unity_SpecCube0_ProbeRotation":
                    kind = PerDrawVectorKind.SpecCube0Rotation;
                    return true;
                case "unity_SpecCube1_HDR":
                    kind = PerDrawVectorKind.SpecCube1Hdr;
                    return true;
                case "unity_SpecCube1_BoxMin":
                    kind = PerDrawVectorKind.SpecCube1BoxMin;
                    return true;
                case "unity_SpecCube1_BoxMax":
                    kind = PerDrawVectorKind.SpecCube1BoxMax;
                    return true;
                case "unity_SpecCube1_ProbePosition":
                    kind = PerDrawVectorKind.SpecCube1ProbePosition;
                    return true;
                case "unity_SpecCube1_Rotation":
                case "unity_SpecCube1_ProbeRotation":
                    kind = PerDrawVectorKind.SpecCube1Rotation;
                    return true;
                case "unity_4LightPosX0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosX0;
                    return true;
                case "unity_4LightPosY0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosY0;
                    return true;
                case "unity_4LightPosZ0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosZ0;
                    return true;
                case "unity_4LightAtten0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightAtten0;
                    return true;
                case "unity_LightColor0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor0;
                    return true;
                case "unity_LightColor1" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor1;
                    return true;
                case "unity_LightColor2" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor2;
                    return true;
                case "unity_LightColor3" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor3;
                    return true;
                case "_WorldSpaceLightPos0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawVectorKind.ForwardAddLightPos;
                    return true;
                case "_LightColor0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawVectorKind.ForwardAddLightColor;
                    return true;
            }

            return false;
        }

        private static bool TryClassifyFramePatch(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            ShaderPreviewScene scene,
            out FramePatchKind kind)
        {
            kind = default;
            if (param.Offset < 0 || param.ArraySize < 1)
            {
                return false;
            }

            if (param.IsMatrix)
            {
                if (param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4)
                {
                    return false;
                }
                int totalBytes = param.ArraySize * param.Rows * 16;
                if (param.Offset + totalBytes > alignedBufferSize)
                {
                    return false;
                }

                switch (param.Name)
                {
                    case "_MainLightWorldToShadow":
                        kind = FramePatchKind.MainLightWorldToShadow;
                        return true;
                    case "unity_WorldToShadow":
                        kind = FramePatchKind.BuiltInWorldToShadow;
                        return true;
                    case "unity_World2Shadow0" when param.ArraySize == 1:
                        kind = FramePatchKind.BuiltInWorld2Shadow0;
                        return true;
                    default:
                        return false;
                }
            }

            if (param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            int vecBytes = (param.ArraySize - 1) * 16 + param.Columns * sizeof(float);
            if (param.Offset + vecBytes > alignedBufferSize)
            {
                return false;
            }

            switch (param.Name)
            {
                case var name when scene.HasHeightFogVolumes && param.ArraySize == 1 && name.StartsWith("AHF_", StringComparison.Ordinal):
                    kind = FramePatchKind.HeightFog;
                    return true;
                case "_MainLightLayerMask" when param.ArraySize == 1:
                    kind = FramePatchKind.MainLightLayerMask;
                    return true;
                case "_AdditionalLightsPosition" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsPosition;
                    return true;
                case "_AdditionalLightsColor" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsColor;
                    return true;
                case "_AdditionalLightsAttenuation" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsAttenuation;
                    return true;
                case "_AdditionalLightsSpotDir" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsSpotDir;
                    return true;
                case "_AdditionalLightsOcclusionProbes" when param.ArraySize > 1:
                case "_AdditionalLightsOcclusionProbeChannels" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsOcclusionProbes;
                    return true;
                case "_AdditionalLightsLayerMasks" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsLayerMasks;
                    return true;
                case "urp_ZBins" when param.ArraySize > 1:
                case "URP_ZBins" when param.ArraySize > 1:
                    kind = FramePatchKind.ForwardPlusZBins;
                    return true;
                case "urp_Tiles" when param.ArraySize > 1:
                    kind = FramePatchKind.ForwardPlusTiles;
                    return true;
                case "urp_ReflProbes_BoxMin":
                    kind = FramePatchKind.ProbeBoxMin;
                    return true;
                case "urp_ReflProbes_BoxMax":
                    kind = FramePatchKind.ProbeBoxMax;
                    return true;
                case "urp_ReflProbes_ProbePosition":
                    kind = FramePatchKind.ProbePosition;
                    return true;
                case "urp_ReflProbes_MipScaleOffset":
                    kind = FramePatchKind.ProbeMipScaleOffset;
                    return true;
                case "urp_ReflProbes_Rotation":
                    kind = FramePatchKind.ProbeRotation;
                    return true;
                case "urp_ReflProbes_Count" when param.ArraySize == 1:
                    kind = FramePatchKind.ProbeCount;
                    return true;
                case "_FPParams0" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams0;
                    return true;
                case "_FPParams1" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams1;
                    return true;
                case "_FPParams2" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams2;
                    return true;
                case "_DirectionalLightCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDirectionalLightCount;
                    return true;
                case "_WorldDirectionalLightCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpWorldDirectionalLightCount;
                    return true;
                case "_IndirectDiffuseLightingMultiplier" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpIndirectDiffuseMultiplier;
                    return true;
                case "_IndirectDiffuseLightingLayers" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpIndirectDiffuseLayers;
                    return true;
                case "_ReflectionLightingMultiplier" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpReflectionMultiplier;
                    return true;
                case "_ReflectionLightingLayers" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpReflectionLayers;
                    return true;
                case "_EnvLightSkyEnabled" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnvLightSkyEnabled;
                    return true;
                case "_EnableSkyReflection" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnableSkyReflection;
                    return true;
                case HdrpRenderPipelineProvider.CascadeShadowAtlasSizeUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCascadeShadowAtlasSize;
                    return true;
                case HdrpRenderPipelineProvider.ShadowAtlasSizeUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpShadowAtlasSize;
                    return true;
                case HdrpRenderPipelineProvider.CascadeShadowCountUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCascadeShadowCount;
                    return true;
                case HdrpRenderPipelineProvider.DirectionalShadowIndexUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDirectionalShadowIndex;
                    return true;
                case HdrpRenderPipelineProvider.EnableDecalLayersUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnableDecalLayers;
                    return true;
                case "_FogEnabled" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogEnabled;
                    return true;
                case "_FogColorMode" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogColorMode;
                    return true;
                case "_FogColor" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogColor;
                    return true;
                case "_HeightFogBaseHeight" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseHeight;
                    return true;
                case "_HeightFogExponents" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogExponents;
                    return true;
                case "_HeightFogBaseExtinction" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseExtinction;
                    return true;
                case "_HeightFogBaseScattering" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseScattering;
                    return true;
                case "_MaxFogDistance" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpMaxFogDistance;
                    return true;
                case "_MipFogParameters" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpMipFogParameters;
                    return true;
                case "_ShapeParamsAndMaxScatterDists" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpShapeParamsAndMaxScatterDists;
                    return true;
                case "_TransmissionTintsAndFresnel0" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpTransmissionTintsAndFresnel0;
                    return true;
                case "_WorldScalesAndFilterRadiiAndThicknessRemaps" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpWorldScalesAndThicknessRemaps;
                    return true;
                case "_DualLobeAndDiffusePower" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpDualLobeAndDiffusePower;
                    return true;
                case "_DiffusionProfileHashTable" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpDiffusionProfileHashTable;
                    return true;
                case "_DiffusionProfileCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDiffusionProfileCount;
                    return true;
                case "_TexturingModeFlags" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpTexturingModeFlags;
                    return true;
                case "_TransmissionFlags" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpTransmissionFlags;
                    return true;
                case "_CookieAtlasSize" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCookieAtlasSize;
                    return true;
                case "_CookieAtlasData" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCookieAtlasData;
                    return true;
                case "_AmbientOcclusionParam" when scene.PipelineKind is RenderPipelineKind.Hdrp or RenderPipelineKind.Urp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpAmbientOcclusionParam;
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsFrameDependentParameter(
            ShaderPreviewParameter param,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            IReadOnlySet<string>? grabTextures = null)
        {
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string name, out _);
            if (param.IsMatrix)
            {
                return name is not (
                    "unity_ProbeVolumeWorldToObject"
                    or "_MainLightWorldToLight"
                    or "_MainLightCookieMatrix"
                    or "_GUIClipTextureMatrix"
                    or "unity_GUIClipTextureMatrix"
                    or "unity_MatrixPreviousM"
                    or "unity_MatrixPreviousMI");
            }

            if (name is
                "_WorldSpaceCameraPos"
                or "_ScreenParams"
                or "_ScaledScreenParams"
                or "_ScreenSize"
                or "_ProjectionParams"
                or "_ZBufferParams"
                or "unity_OrthoParams"
                or "_MainLightPosition"
                or "_MainLightColor"
                or "_MainLightLayerMask"
                or "_MainLightOcclusionProbes"
                or "_MainLightOcclusionProbesChannel"
                or "_MainLightShadowParams"
                or "_MainLightShadowmapSize"
                or "_MainLightShadowOffset0"
                or "_MainLightShadowOffset1"
                or "_MainLightShadowOffset2"
                or "_MainLightShadowOffset3"
                or "_CascadeShadowSplitSpheres0"
                or "_CascadeShadowSplitSpheres1"
                or "_CascadeShadowSplitSpheres2"
                or "_CascadeShadowSplitSpheres3"
                or "_CascadeShadowSplitSphereRadii"
                or "_ShadowBias"
                or "_LightDirection"
                or "_LightPosition"
                or "unity_LightShadowBias"
                or "_LightShadowData"
                or "unity_ShadowFadeCenterAndType"
                or "_LightSplitsNear"
                or "_LightSplitsFar"
                or "_SubtractiveShadowColor"
                or "_AdditionalLightsCount"
                or "_AdditionalLightsPosition"
                or "_AdditionalLightsColor"
                or "_AdditionalLightsAttenuation"
                or "_AdditionalLightsSpotDir"
                or "_AdditionalLightsOcclusionProbes"
                or "_AdditionalLightsOcclusionProbeChannels"
                or "_AdditionalLightsLayerMasks"
                or "_FPParams0"
                or "_FPParams1"
                or "_FPParams2"
                or "urp_ZBins"
                or "URP_ZBins"
                or "urp_Tiles"
                or "urp_ReflProbes_BoxMin"
                or "urp_ReflProbes_BoxMax"
                or "urp_ReflProbes_ProbePosition"
                or "urp_ReflProbes_MipScaleOffset"
                or "urp_ReflProbes_Rotation"
                or "urp_ReflProbes_Count"
                or "unity_RenderingLayer"
                or "unity_LightData"
                or "unity_LightIndices"
                or "unity_4LightPosX0"
                or "unity_4LightPosY0"
                or "unity_4LightPosZ0"
                or "unity_4LightAtten0"
                or "unity_FogParams"
                or "unity_FogColor"
                or "unity_SpecCube0_HDR"
                or "unity_SpecCube0_BoxMin"
                or "unity_SpecCube0_BoxMax"
                or "unity_SpecCube0_ProbePosition"
                or "unity_SpecCube0_Rotation"
                or "unity_SpecCube0_ProbeRotation"
                or "unity_SpecCube1_HDR"
                or "unity_SpecCube1_BoxMin"
                or "unity_SpecCube1_BoxMax"
                or "unity_SpecCube1_ProbePosition"
                or "unity_SpecCube1_Rotation"
                or "unity_SpecCube1_ProbeRotation"
                or "_GlossyEnvironmentCubeMap_HDR"
                or "unity_Lightmap_HDR"
                or "unity_LightmapST"
                or "unity_LightmapFade"
                or "_WorldSpaceLightPos0"
                or "_LightColor0"
                or "unity_SHAr"
                or "unity_SHAg"
                or "unity_SHAb"
                or "unity_SHBr"
                or "unity_SHBg"
                or "unity_SHBb"
                or "unity_SHC"
                or "unity_AmbientSky"
                or "unity_AmbientEquator"
                or "unity_AmbientGround"
                or "glstate_lightmodel_ambient"
                or "UNITY_LIGHTMODEL_AMBIENT"
                or "_GlossyEnvironmentColor"
                or "glossyEnvironmentColor"
                or "unity_IndirectSpecColor"
                or "_Time"
                or "_TimeParameters"
                or "_LastTimeParameters"
                or "_SinTime"
                or "_CosTime"
                or "unity_DeltaTime"
                or "_WaveOffset"
                or "_WaveAndDistance"
                or "_CameraPosition"
                or "_CameraDirection"
                or "_CameraRight"
                or "_CameraUp"
                or "_TreeBillboardCameraRight"
                or "_TreeBillboardCameraUp"
                or "_TreeBillboardCameraFront"
                or "_TreeBillboardCameraPos"
                or "_CameraWS"
                or "_HeightParams"
                or "_SunPosition"
                or "_SunColor"
                or "_CurveParams"
                or "_Screen"
                or "_Phase"
                or "_ProjInfo"
                or "_PixelsPerMeterAtOneMeter"
                or "CameraFoward")
            {
                return true;
            }

            if (name.StartsWith("unity_LightPosition", StringComparison.Ordinal)
                || name.StartsWith("unity_LightColor", StringComparison.Ordinal))
            {
                return true;
            }

            if (scene.PipelineKind is RenderPipelineKind.Hdrp or RenderPipelineKind.Urp && name == "_AmbientOcclusionParam")
            {
                return true;
            }

            if (scene.PipelineKind == RenderPipelineKind.Hdrp && name is
                "_ViewForward"
                or "_FrustumPlanes"
                or "_ShadowFrustumPlanes"
                or "_DirectionalLightCount"
                or "_WorldDirectionalLightCount"
                or "_IndirectDiffuseLightingMultiplier"
                or "_IndirectDiffuseLightingLayers"
                or "_ReflectionLightingMultiplier"
                or "_ReflectionLightingLayers"
                or "_EnvLightSkyEnabled"
                or "_EnableSkyReflection"
                or HdrpRenderPipelineProvider.CascadeShadowAtlasSizeUniform
                or HdrpRenderPipelineProvider.ShadowAtlasSizeUniform
                or HdrpRenderPipelineProvider.CascadeShadowCountUniform
                or HdrpRenderPipelineProvider.DirectionalShadowIndexUniform
                or HdrpRenderPipelineProvider.EnableDecalLayersUniform
                or "_FogEnabled"
                or "_FogColorMode"
                or "_FogColor"
                or "_HeightFogBaseHeight"
                or "_HeightFogExponents"
                or "_HeightFogBaseExtinction"
                or "_HeightFogBaseScattering"
                or "_MaxFogDistance"
                or "_MipFogParameters"
                or "_ShapeParamsAndMaxScatterDists"
                or "_TransmissionTintsAndFresnel0"
                or "_WorldScalesAndFilterRadiiAndThicknessRemaps"
                or "_DualLobeAndDiffusePower"
                or "_DiffusionProfileHashTable"
                or "_DiffusionProfileCount"
                or "_TexturingModeFlags"
                or "_TransmissionFlags"
                or "_CookieAtlasSize"
                or "_CookieAtlasData"
                or "_NumTileFtplX"
                or "_NumTileFtplY"
                or "_NumTileClusteredX"
                or "_NumTileClusteredY"
                or "_PostProcessScreenSize"
                or "_CoarseStencilBufferSize")
            {
                return true;
            }

            if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
            {
                string slot = name[..^"_TexelSize".Length];
                string textureName = draw.TextureSource(slot);
                if (scene.CameraTextures.Contains(textureName) || (grabTextures != null && grabTextures.Contains(textureName)))
                {
                    return true;
                }
            }

            if (name.EndsWith("_ST", StringComparison.Ordinal))
            {
                string baseName = name[..^3];
                if (scene.CameraTextures.Contains(baseName) || (grabTextures != null && grabTextures.Contains(baseName)))
                {
                    return true;
                }
            }

            if (scene.PipelineKind is RenderPipelineKind.CustomSrp or RenderPipelineKind.Hdrp &&
                !scene.Values.ContainsKey(name) &&
                (name.Contains("Camera", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("EyePos", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("ViewPos", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Screen", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Resolution", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Time", StringComparison.OrdinalIgnoreCase)
                 || name.EndsWith("_TexelSize", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        private static (int Slot, int Stride)[] ExtractStructuredBufferStrides(byte[] bytecode)
        {
            ReadOnlySpan<byte> span = bytecode;
            if (span.Length < 32 || !span[..4].SequenceEqual("DXBC"u8))
            {
                return [];
            }

            uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(span[24..]);
            if (totalSize != (uint)span.Length)
            {
                return [];
            }

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(span[28..]);
            if (count > 64 || count * 4 > (uint)(span.Length - 32))
            {
                return [];
            }

            ReadOnlySpan<byte> program = default;
            for (uint i = 0; i < count; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(span[(int)(32 + i * 4)..]);
                if (offset < 32 + count * 4 || offset > (uint)(span.Length - 8))
                {
                    return [];
                }
                var chunk = span[(int)offset..];
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                if (len > (uint)(chunk.Length - 8))
                {
                    return [];
                }
                if (chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
                {
                    program = chunk.Slice(8, (int)len);
                    break;
                }
            }

            if (program.Length < 8 || (program.Length & 3) != 0)
            {
                return [];
            }

            List<(int Slot, int Stride)>? decls = null;
            int pos = 8;
            while (pos + 4 <= program.Length)
            {
                uint token = BinaryPrimitives.ReadUInt32LittleEndian(program[pos..]);
                uint opcode = token & 0x7FFu;
                uint words = opcode == 53u
                    ? (pos + 8 <= program.Length ? BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]) : 0u)
                    : (token >> 24) & 0x7Fu;
                if (words == 0 || words > (uint)((program.Length - pos) / 4))
                {
                    break;
                }

                if (opcode == 162u && words == 4u && (token & 0x80000000u) == 0)
                {
                    uint operand = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]);
                    if (((operand >> 20) & 3u) == 1u && (operand & 0x9FC00000u) == 0)
                    {
                        uint slot = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 8)..]);
                        uint stride = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 12)..]);
                        if (slot < 128u && stride is >= 4u and <= 4096u && (stride & 3u) == 0)
                        {
                            decls ??= [];
                            decls.Add(((int)slot, (int)stride));
                        }
                    }
                }

                pos += (int)words * 4;
            }

            return decls is { Count: > 0 } ? decls.ToArray() : [];
        }

        private static int FindStructuredStride((int Slot, int Stride)[] decls, int slot)
        {
            for (int i = 0; i < decls.Length; i++)
            {
                if (decls[i].Slot == slot)
                {
                    return decls[i].Stride;
                }
            }
            return 0;
        }

        private static ShaderPreviewScene StripUploadedTexturePixels(ShaderPreviewScene scene)
        {
            if (scene.Textures.Count == 0)
            {
                return scene;
            }

            bool anyPixels = false;
            foreach (var tex in scene.Textures.Values)
            {
                if (tex.Pixels.Length > 0)
                {
                    anyPixels = true;
                    break;
                }
            }
            if (!anyPixels)
            {
                return scene;
            }

            var stripped = new Dictionary<string, ShaderPreviewTexture>(scene.Textures.Count, StringComparer.Ordinal);
            foreach (var (name, tex) in scene.Textures)
            {
                stripped[name] = tex.Pixels.Length > 0 ? tex with { Pixels = Array.Empty<byte>() } : tex;
            }
            return scene with { Textures = stripped };
        }

        private ShaderPreviewRenderer.GpuTexture GetOrUploadSharedTexture(
            ShaderPreviewTexture texture,
            string name,
            bool generateMips = false,
            bool retainReferenceCache = true)
        {
            bool effectiveGenMips = generateMips
                && texture.Dimension == ShaderPreviewTextureDimension.Texture2D
                && texture.MipCount == 1
                && !texture.BlockCompressed
                && texture.Width > 1
                && texture.Height > 1;
            UploadedTextureRefEntry? refEntry = null;
            if (retainReferenceCache && _texturesByReference.TryGetValue(texture, out refEntry))
            {
                if (effectiveGenMips && refEntry.HasGenerateMips)
                {
                    return refEntry.GenerateMips;
                }
                if (!effectiveGenMips && refEntry.HasDirect)
                {
                    return refEntry.Direct;
                }
            }

            var key = SharedTextureKey.Create(texture, effectiveGenMips);
            if (!_sharedTextures.TryGetValue(key, out var gpu))
            {
                gpu = ShaderPreviewRenderer.UploadTexture(_device, texture, name, mutable: false, generateMips: effectiveGenMips);
                _sharedTextures.Add(key, gpu);
            }

            if (retainReferenceCache)
            {
                refEntry ??= _texturesByReference.GetOrCreateValue(texture);
                if (effectiveGenMips)
                {
                    refEntry.GenerateMips = gpu;
                    refEntry.HasGenerateMips = true;
                }
                else
                {
                    refEntry.Direct = gpu;
                    refEntry.HasDirect = true;
                }
            }
            return gpu;
        }

        private GpuBufferHandle GetOrCreateNamedStructuredBuffer(string name, ShaderPreviewStructuredBufferData data, int declaredStride)
        {
            int stride = declaredStride > 0 ? declaredStride : Math.Max(4, data.Stride);
            string key = $"{name}@{stride}";
            if (!_namedStructuredBuffers.TryGetValue(key, out var handle))
            {
                byte[] payload = data.Data;
                if (payload.Length == 0 || payload.Length % stride != 0)
                {
                    int alignedBytes = Math.Max(stride, ((payload.Length + stride - 1) / stride) * stride);
                    var padded = new byte[alignedBytes];
                    payload.AsSpan(0, Math.Min(payload.Length, alignedBytes)).CopyTo(padded);
                    payload = padded;
                }
                handle = _device.CreateBuffer(payload, PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: stride);
                _namedStructuredBuffers.Add(key, handle);
            }
            return handle;
        }

        private GpuBufferHandle GetOrCreateDefaultStructuredBuffer(int stride)
        {
            int normalizedStride = Math.Max(4, (stride + 3) & ~3);
            if (!_defaultStructuredBuffers.TryGetValue(normalizedStride, out var handle))
            {
                handle = _device.CreateBuffer(new byte[checked(64 * normalizedStride)], PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: normalizedStride);
                _defaultStructuredBuffers.Add(normalizedStride, handle);
            }
            return handle;
        }

        private SceneGpuPass GetPass(LegacyShaderPreviewPass pass, PreviewTextureFormat[]? targetFormats = null)
        {
            var defaultLayout = UsesSplitVertexStreams
                ? PreviewVertexLayoutKind.SplitCompact64
                : PreviewVertexLayoutKind.Monolithic240;
            if (_passes.TryGetValue(pass, out var gpu) && gpu.ColorTargetFormats == targetFormats && gpu.Pipeline.IsValid && gpu.DefaultVertexLayout == defaultLayout)
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                pass.State,
                attributes,
                depthOnly: false,
                frontCounterClockwise: true,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                targetFormats: targetFormats,
                vertexLayout: defaultLayout);
            if (!_pipelineSortIds.TryGetValue(pipeline.Id, out int sortId))
            {
                sortId = _nextPipelineSortId++;
                _pipelineSortIds.Add(pipeline.Id, sortId);
            }
            var vertexDecls = ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            var geometryDecls = pass.Geometry != null ? ExtractStructuredBufferStrides(pass.Geometry.Bytecode) : [];
            var hullDecls = pass.Hull != null ? ExtractStructuredBufferStrides(pass.Hull.Bytecode) : [];
            var domainDecls = pass.Domain != null ? ExtractStructuredBufferStrides(pass.Domain.Bytecode) : [];
            gpu = new SceneGpuPass(
                pipeline,
                attributes,
                ShaderPreviewRenderer.FindUnusedVertexTransform(pass),
                vertexDecls,
                fragmentDecls,
                geometryDecls,
                hullDecls,
                domainDecls,
                targetFormats,
                CanUseSplitDepth20: ShaderPreviewRenderer.CanUseSplitDepth20(attributes),
                DefaultVertexLayout: defaultLayout,
                PipelineSortId: sortId);
            _passes[pass] = gpu;
            return gpu;
        }

        private SceneGpuPass GetDepthPassMeta(LegacyShaderPreviewPass pass)
        {
            if (_passes.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var vertexDecls = ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            var geometryDecls = pass.Geometry != null ? ExtractStructuredBufferStrides(pass.Geometry.Bytecode) : [];
            var hullDecls = pass.Hull != null ? ExtractStructuredBufferStrides(pass.Hull.Bytecode) : [];
            var domainDecls = pass.Domain != null ? ExtractStructuredBufferStrides(pass.Domain.Bytecode) : [];
            gpu = new SceneGpuPass(
                default,
                attributes,
                ShaderPreviewRenderer.FindUnusedVertexTransform(pass),
                vertexDecls,
                fragmentDecls,
                geometryDecls,
                hullDecls,
                domainDecls,
                CanUseSplitDepth20: ShaderPreviewRenderer.CanUseSplitDepth20(attributes));
            _passes.Add(pass, gpu);
            return gpu;
        }

        private GpuGraphicsPipelineHandle GetOrCreateGraphicsPipeline(
            ShaderPreviewStage vertex,
            ShaderPreviewStage? fragment,
            ShaderPreviewState state,
            PreviewVertexAttribute[] attributes,
            bool depthOnly,
            bool frontCounterClockwise = true,
            bool keepFragmentForDepthOnly = false,
            ShaderPreviewStage? geometry = null,
            ShaderPreviewStage? hull = null,
            ShaderPreviewStage? domain = null,
            PreviewTextureFormat[]? targetFormats = null,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var reversedState = AdaptStateForReversedZ(state);
            bool includeFragment = !depthOnly || (keepFragmentForDepthOnly && fragment != null);
            var key = new PipelineCacheKey(
                reversedState,
                BytecodeDigest.Compute(vertex.Bytecode),
                includeFragment ? BytecodeDigest.Compute(fragment?.Bytecode) : default,
                BytecodeDigest.Compute(geometry?.Bytecode),
                BytecodeDigest.Compute(hull?.Bytecode),
                BytecodeDigest.Compute(domain?.Bytecode),
                depthOnly,
                frontCounterClockwise,
                targetFormats,
                vertexLayout);
            if (_pipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vertex,
                Fragment: includeFragment ? fragment : null,
                State: reversedState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                Geometry: geometry,
                Hull: hull,
                Domain: domain,
                DepthOnly: depthOnly,
                ColorTargetCount: depthOnly ? 0 : targetFormats?.Length ?? 1,
                ColorTargetFormats: targetFormats,
                ColorTargetBlends: depthOnly ? null : state.ColorTargetBlends,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _pipelines.Add(key, pipeline);
            return pipeline;
        }

        private readonly GpuTextureHandle[] _gbufferExtraTargets = new GpuTextureHandle[2];

        private void EnsureGBufferTargets(int width, int height, bool lightLayers)
        {
            if (_gbuffer0.IsValid && _gbufferWidth == width && _gbufferHeight == height)
            {
                if (lightLayers && !_hdrpLightLayerTarget.IsValid) AllocateLightLayerTarget(width, height);
                return;
            }

            ReleaseGBufferTargets();
            var usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource;
            _gbuffer0 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[0], usage));
            _gbuffer1 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[1], usage));
            _gbuffer2 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[2], usage));
            _gbuffer3 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[3], usage));
            _gbufferExtraTargets[0] = _gbuffer2;
            _gbufferExtraTargets[1] = _gbuffer3;
            if (lightLayers) AllocateLightLayerTarget(width, height);
            _gbufferWidth = width;
            _gbufferHeight = height;
        }

        private void ReleaseGBufferTargets()
        {
            ReleaseTexture(_gbuffer0);
            ReleaseTexture(_gbuffer1);
            ReleaseTexture(_gbuffer2);
            ReleaseTexture(_gbuffer3);
            ReleaseTexture(_hdrpLightLayerTarget);
            _hdrpLightLayerTarget = default;
            _gbuffer0 = default;
            _gbuffer1 = default;
            _gbuffer2 = default;
            _gbuffer3 = default;
            _gbufferExtraTargets[0] = default;
            _gbufferExtraTargets[1] = default;
            _gbufferWidth = 0;
            _gbufferHeight = 0;
        }

        private void EnsureSceneDeferredResolveResources()
        {
            if (_gbufferResolveInitialized)
            {
                return;
            }

            _gbufferResolvePipeline = CreateDeferredResolvePipeline(SceneRendererBuiltinShaders.CreateStage(SceneDeferredResolvePsBytecode.Value));
            _gbufferResolveCb = _device.CreateBuffer<NumericsVector4>([default, default, default], PreviewBufferKind.Constant, mutable: true);
            _gbufferResolveSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            _gbufferResolveInitialized = true;
        }

        private GpuGraphicsPipelineHandle CreateDeferredResolvePipeline(ShaderPreviewStage fragment) =>
            _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: fragment,
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

        private void DrawDeferredOpaques(SceneFrameContext frame, BitsetReadOnlySet rendered, CancellationToken token)
        {
            if (_opaqueDeferredScratch.Count > 0)
            {
                DrawDeferredGBufferList(_opaqueDeferredScratch, frame, rendered, token);
                ResolveUrpGBuffer(frame);
            }
            if (_hdrpDeferredScratch.Count > 0)
            {
                bool prevSsaoReady = frame.HdrpSsaoReady;
                frame.HdrpSsaoReady = false;
                DrawDeferredGBufferList(_hdrpDeferredScratch, frame, rendered, token);
                frame.HdrpSsaoReady = prevSsaoReady;
                if (IsHdrpSsaoActive(frame) && !frame.HdrpSsaoReady)
                {
                    RenderHdrpSsao(frame);
                }
                ResolveHdrpGBuffer(frame);
            }
        }

        private void DrawDeferredGBufferList(
            List<Scene3DShaderDraw> deferredOpaques,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token)
        {
            bool layers = ReferenceEquals(deferredOpaques, _hdrpDeferredScratch) &&
                GetMaterialByKey(deferredOpaques[0].MaterialKey).Scene.HdrpSettings is { LightLayers: true };
            EnsureGBufferTargets(frameCtx.Width, frameCtx.Height, layers);
            _device.ClearBindings();
            _device.ClearColor(_gbuffer0, NumericsVector4.Zero);
            _device.ClearColor(_gbuffer1, NumericsVector4.Zero);
            // Both lighting passes discard untouched pixels marked in the floating-point RT2.
            _device.ClearColor(_gbuffer2, new NumericsVector4(-2f, -2f, -2f, -2f));
            _device.ClearColor(_gbuffer3, NumericsVector4.Zero);
            if (layers)
            {
                bool isHdrp17 = ResolveHdrpGeneration(frameCtx) >= 17;
                _device.ClearColor(_hdrpLightLayerTarget, isHdrp17
                    ? new NumericsVector4(0f, 1f / 255f, 0.5f, 0.5f)
                    : new NumericsVector4(0f, 0f, 0f, 1f / 255f));
            }
            if (IsGpuOcclusionCullingActive(frameCtx.Options))
            {
                DrawOpaqueListGpuCulled(_gbuffer0, deferredOpaques, frameCtx, rendered, token,
                    secondary: _gbuffer1, extra: layers ? _hdrpGBufferExtra : _gbufferExtraTargets);
            }
            else
            {
                DrawGeometryList(deferredOpaques, frameCtx, rendered, token, _gbuffer0, _gbuffer1,
                    layers ? _hdrpGBufferExtra : _gbufferExtraTargets);
            }
        }

        private void DrawGeometryList(List<Scene3DShaderDraw> items, SceneFrameContext frameCtx, BitsetReadOnlySet rendered,
            CancellationToken token, GpuTextureHandle colorTarget, GpuTextureHandle secondary = default,
            IReadOnlyList<GpuTextureHandle>? extra = null, bool depthOnly = false)
        {
            if (items.Count == 0)
            {
                return;
            }

            if (EnsureCbRingBuffer())
            {
                DrawGeometryListRingBuffered(items, frameCtx, rendered, token, colorTarget, secondary, extra, depthOnly);
                return;
            }

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            bool allowInstancing = UsesInstancedDrawing;
            var span = CollectionsMarshal.AsSpan(items);

            for (int i = 0; i < span.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[i];
                if (depthOnly && item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                if (depthOnly && !ShouldDrawHdrpDepthPrepassItem(in item, material, frameCtx)) continue;
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);

                if (allowInstancing)
                {
                    if (depthOnly)
                    {
                        if (material.HdrpDepthPass?.InstancedPass is { MaxBatchInstances: >= 2 } instDepthPass)
                        {
                            int batchCount = 1;
                            while (i + batchCount < span.Length
                                && batchCount < instDepthPass.MaxBatchInstances
                                && !span[i + batchCount].IsFallbackPbr
                                && CanBatchRealDepthItems(in item, in span[i + batchCount], isMirrored, instDepthPass)
                                && ShouldDrawHdrpDepthPrepassItem(in span[i + batchCount], material, frameCtx))
                            {
                                batchCount++;
                            }
                            if (batchCount >= 2)
                            {
                                int unusedSlice = 0;
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instDepthPass,
                                    in mesh,
                                    span,
                                    i,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: secondary,
                                    additionalColorTargets: extra,
                                    drawSeq: ++_drawSeq,
                                    depthOnly: true,
                                    useRingSlices: false,
                                    ref unusedSlice);
                                i += batchCount - 1;
                                continue;
                            }
                        }
                    }
                    else if (TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                    {
                        int batchCount = 1;
                        while (i + batchCount < span.Length
                            && batchCount < maxBatch
                            && CanBatchAllMaterialPasses(material, in item, in span[i + batchCount], isMirrored, frameCtx))
                        {
                            batchCount++;
                        }
                        if (batchCount >= 2)
                        {
                            bool batchDrawn = false;
                            long batchSeq = ++_drawSeq;
                            int unusedSlice = 0;
                            for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                            {
                                var instPass = material.Passes[passIdx].InstancedPass!;
                                try
                                {
                                    DrawInstancedRealBatchCore(
                                        colorTarget,
                                        material,
                                        instPass,
                                        in mesh,
                                        span,
                                        i,
                                        batchCount,
                                        isMirrored,
                                        ref bindState,
                                        frameCtx,
                                        ref drawCtx,
                                        rebindPerDrawCbSlot,
                                        secondaryColorTarget: secondary,
                                        additionalColorTargets: extra,
                                        drawSeq: batchSeq,
                                        depthOnly: false,
                                        useRingSlices: false,
                                        ref unusedSlice);
                                    batchDrawn = true;
                                }
                                catch (Exception ex) when (!material.IsHdrpMeshDecal &&
                                    ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                                {
                                    bindState = default;
                                    bindState.LastLightmapIndex = int.MinValue;
                                    bindState.LastFallbackMaterialKey = int.MinValue;
                                    if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                    {
                                        Logger.Warning($"Scene deferred pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                    }
                                }
                            }
                            if (batchDrawn)
                            {
                                for (int b = 0; b < batchCount; b++)
                                {
                                    rendered.Add(span[i + b].ItemIndex);
                                }
                            }
                            i += batchCount - 1;
                            continue;
                        }
                    }
                }

                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = isMirrored
                };

                bool drawn = false;
                long deferredDrawSeq = ++_drawSeq;
                int passCount = depthOnly ? 1 : material.Passes.Length;
                for (int passIdx = 0; passIdx < passCount; passIdx++)
                {
                    var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx];
                    try
                    {
                        DrawRealObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            secondaryColorTarget: secondary,
                            additionalColorTargets: extra,
                            drawSeq: deferredDrawSeq, depthOnly: depthOnly);
                        drawn = true;
                    }
                    catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                        ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene deferred pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                if (drawn && !depthOnly)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawGeometryListRingBuffered(
            List<Scene3DShaderDraw> items,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token,
            GpuTextureHandle colorTarget,
            GpuTextureHandle secondary,
            IReadOnlyList<GpuTextureHandle>? extra,
            bool depthOnly)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            bool allowInstancing = UsesInstancedDrawing;
            var span = CollectionsMarshal.AsSpan(items);
            int totalCount = span.Length;
            int cursor = 0;

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();
                int chunkCount = 0;
                int chunkNeededBytes = 0;

                while (cursor < totalCount && chunkCount < CbRingChunkMaxDraws)
                {
                    ref readonly var item = ref span[cursor];
                    if (depthOnly && item.IsFallbackPbr)
                    {
                        cursor++;
                        continue;
                    }
                    var material = GetMaterialByKey(item.MaterialKey);
                    if (depthOnly && !ShouldDrawHdrpDepthPrepassItem(in item, material, frameCtx))
                    {
                        cursor++;
                        continue;
                    }

                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    int passCount = depthOnly ? 1 : material.Passes.Length;
                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    bool includeFrag = true;
                    int itemBytes = 0;

                    if (depthOnly)
                    {
                        var depthPass = material.HdrpDepthPass!;
                        if (allowInstancing && depthPass.InstancedPass is { MaxBatchInstances: >= 2 } instDepthPass)
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < instDepthPass.MaxBatchInstances
                                && !span[cursor + batchCount].IsFallbackPbr
                                && CanBatchRealDepthItems(in item, in span[cursor + batchCount], isMirrored, instDepthPass)
                                && ShouldDrawHdrpDepthPrepassItem(in span[cursor + batchCount], material, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        var targetPass = isInstancedBatch ? depthPass.InstancedPass! : depthPass;
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, targetPass.Gpu.CanUseSplitDepth20);
                        (_, includeFrag) = GetHdrpDepthPipeline(targetPass, !isMirrored, layout);
                        itemBytes = isInstancedBatch
                            ? MeasureInstancedPassCbRingBytes(targetPass, includeFrag, batchCount)
                            : MeasurePassCbRingBytes(targetPass, includeFrag);
                    }
                    else
                    {
                        if (allowInstancing && TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < maxBatch
                                && CanBatchAllMaterialPasses(material, in item, in span[cursor + batchCount], isMirrored, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        for (int p = 0; p < passCount; p++)
                        {
                            itemBytes += isInstancedBatch
                                ? MeasureInstancedPassCbRingBytes(material.Passes[p].InstancedPass!, includeFragment: true, batchCount)
                                : MeasurePassCbRingBytes(material.Passes[p], includeFragment: true);
                        }
                    }

                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > _cbRingCapacity)
                    {
                        break;
                    }

                    _chunkItemIndices[chunkCount] = cursor;
                    _chunkBatchCounts[chunkCount] = batchCount;
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                    _chunkDrawContexts[chunkCount] = drawCtx;
                    _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };

                    byte flags = (byte)((includeFrag ? ChunkFlagIncludeFragment : 0) | (isInstancedBatch ? ChunkFlagInstanced : 0));
                    EnsureMaterialFrameValues(material, frameCtx);
                    for (int p = 0; p < passCount; p++)
                    {
                        var baseCp = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                        var cp = isInstancedBatch ? baseCp.InstancedPass! : baseCp;
                        try
                        {
                            EnsurePassPerDrawBaseDataFresh(material, cp, includeFrag,
                                frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx);
                        }
                        catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                            ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            flags |= ChunkFlagSkipped;
                            if (_warnedPassErrors.Add((item.MaterialKey, cp.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene deferred pass '{cp.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }

                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += (flags & ChunkFlagSkipped) == 0 ? itemBytes : 0;
                    chunkCount++;
                    cursor += batchCount;
                }

                if (chunkCount == 0)
                {
                    break;
                }

                _chunkSliceCount = 0;
                if (chunkNeededBytes > 0)
                {
                    nint mappedBase = BeginCbRingChunkMap(chunkNeededBytes, out int startOffset);
                    int writeOffset = startOffset;
                    try
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            _chunkFirstSlice[k] = _chunkSliceCount;
                            byte flags = _chunkDrawFlags[k];
                            if ((flags & ChunkFlagSkipped) != 0) continue;
                            int firstIdx = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            ref readonly var item = ref span[firstIdx];
                            var material = GetMaterialByKey(item.MaterialKey);
                            bool includeFrag = (flags & ChunkFlagIncludeFragment) != 0;
                            int passCount = depthOnly ? 1 : material.Passes.Length;
                            if (isInstanced)
                            {
                                bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                                for (int p = 0; p < passCount; p++)
                                {
                                    var instCp = (depthOnly ? material.HdrpDepthPass! : material.Passes[p]).InstancedPass!;
                                    PackInstancedPassToRing(mappedBase, ref writeOffset, instCp, includeFrag,
                                        span, firstIdx, batchCount, isMirrored, frameCtx.View, frameCtx.RenderProjection,
                                        frameCtx, ref _chunkDrawContexts[k], material.IsLinear);
                                }
                            }
                            else
                            {
                                int seenShared = 0;
                                for (int p = 0; p < passCount; p++)
                                {
                                    var cp = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                                    PackPassPerDrawToRing(mappedBase, ref writeOffset, cp, includeFrag,
                                        ref _chunkMatrixCaches[k], frameCtx.View, frameCtx.RenderProjection,
                                        frameCtx, ref _chunkDrawContexts[k], material.IsLinear, ref seenShared);
                                }
                            }
                        }
                    }
                    finally
                    {
                        _device.UnmapDynamicBuffer(_cbRingBuffer);
                        _cbRingOffset = writeOffset;
                    }
                }
                else
                {
                    for (int k = 0; k < chunkCount; k++)
                    {
                        _chunkFirstSlice[k] = 0;
                    }
                }

                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    if ((flags & ChunkFlagSkipped) != 0) continue;
                    int firstIdx = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref span[firstIdx];
                    var material = GetMaterialByKey(item.MaterialKey);
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    int sliceCursor = _chunkFirstSlice[k];
                    bool drawn = false;
                    long deferredDrawSeq = ++_drawSeq;
                    int passCount = depthOnly ? 1 : material.Passes.Length;

                    if (isInstanced)
                    {
                        bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                        for (int passIdx = 0; passIdx < passCount; passIdx++)
                        {
                            var instPass = (depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx]).InstancedPass!;
                            try
                            {
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instPass,
                                    in mesh,
                                    span,
                                    firstIdx,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref _chunkDrawContexts[k],
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: secondary,
                                    additionalColorTargets: extra,
                                    drawSeq: deferredDrawSeq,
                                    depthOnly: depthOnly,
                                    useRingSlices: true,
                                    ref sliceCursor);
                                drawn = true;
                            }
                            catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                                ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene deferred pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn && !depthOnly)
                        {
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[firstIdx + b].ItemIndex);
                            }
                        }
                        continue;
                    }

                    for (int passIdx = 0; passIdx < passCount; passIdx++)
                    {
                        var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx];
                        try
                        {
                            DrawRealObjectCore(
                                colorTarget,
                                material,
                                compiledPass,
                                in mesh,
                                ref _chunkMatrixCaches[k],
                                ref bindState,
                                frameCtx,
                                ref _chunkDrawContexts[k],
                                useOverlayTransparentBlend: false,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: secondary,
                                additionalColorTargets: extra,
                                drawSeq: deferredDrawSeq,
                                depthOnly: depthOnly,
                                useRingSlices: true,
                                ref sliceCursor);
                            drawn = true;
                        }
                        catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                            ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene deferred pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }

                    if (drawn && !depthOnly)
                    {
                        rendered.Add(item.ItemIndex);
                    }
                }
            }
        }

        private void ResolveUrpGBuffer(SceneFrameContext frame)
        {
            EnsureSceneDeferredResolveResources();
            ReadOnlySpan<NumericsVector4> cb =
                [new(frame.MainLightDirLH, 0), new(frame.MainLightColorLinear, 1), new(frame.AmbientEquatorLinear, 1)];
            _device.UpdateBuffer<NumericsVector4>(_gbufferResolveCb, cb);
            DrawDeferredResolve(frame, _gbufferResolvePipeline, _gbufferResolveCb,
                [_gbuffer0, _gbuffer2, _gbuffer3], _gbufferResolveSampler);
        }

        private GpuTextureHandle _hdrpLtcLutImage;
        private GpuTextureHandle _hdrpFgdLutImage;

        private void ResolveHdrpGBuffer(SceneFrameContext frame)
        {
            var lightColor = frame.MainLightColorLinear;
            if (frame.SceneLighting is { UseSceneLights: true } lighting)
            {
                lightColor = lighting.MainLightInfo is { Kind: LightType.Directional, IsRealtimeContributor: true } sun
                    ? SrgbVectorToLinear(sun.EffectiveColorRgb) * sun.Intensity : NumericsVector3.Zero;
            }
            Span<NumericsVector4> cb = stackalloc NumericsVector4[HdrpDeferredLighting.SceneConstantVectorCount];
            cb.Clear();
            cb[0] = new(frame.MainLightDirLH, 0);
            cb[1] = new(lightColor, 1);
            HdrpDeferredLighting.WriteCamera(cb, frame.View, frame.RenderProjection, frame.Width, frame.Height);
            bool layers = GetMaterialByKey(_hdrpDeferredScratch[0].MaterialKey).Scene.HdrpSettings is { LightLayers: true };
            int hdrpGen = ResolveHdrpGeneration(frame);
            if (!_hdrpResolvePipeline.IsValid)
                _hdrpResolvePipeline = CreateDeferredResolvePipeline(HdrpDeferredLighting.SceneFragment.Value);
            uint lightMask = frame.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? 0xFFFFu;
            uint tileWords = PrepareHdrpLightTiles(frame);
            cb[8] = new(Bits(lightMask & 0xFFFFu), Bits(tileWords), Bits(layers ? 1u : 0u), Bits(HdrpLobes(frame.SceneLighting?.MainLightInfo?.Hdrp)));
            bool hasIbl = frame.HdrpDeferredIblCube.IsValid && frame.HdrpDeferredIblIntensity > 0f;
            cb[9] = new(
                frame.HdrpAutoExposureActive ? -1f : frame.HdrpExposureMultiplier,
                hasIbl ? frame.HdrpDeferredIblIntensity : 0f,
                hasIbl ? frame.HdrpDeferredIblMaxMip : 0f,
                Bits(frame.HdrpDeferredIblLayers & 0xFFFFu));
            cb[10] = frame.HdrpCascadeShadowAtlasSize;
            cb[11] = frame.HdrpShadowAtlasSize;
            cb[12] = new(frame.HdrpDirectionalShadowTintLinear, frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowDimmer : 0f);
            cb[13] = new(
                Bits(unchecked((uint)(frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowIndex : -1))),
                Bits(frame.HdrpDirectionalShadowActive ? frame.HdrpCascadeShadowCount : 0u),
                frame.HdrpDirectionalShadowPenumbraTint,
                Bits((uint)hdrpGen));
            var camHdrp = frame.SceneLighting?.Camera?.Hdrp;
            FillHdrpFogAndExtraResolveCb(cb, frame, skyOnlyPass: false,
                skySolidColor: camHdrp?.ClearColorMode == Scene3DHdrpClearColorMode.Color,
                skyBackgroundHdr: camHdrp?.BackgroundColorHdr ?? NumericsVector4.Zero);

            if (!_hdrpResolveCb.IsValid)
                _hdrpResolveCb = _device.CreateBuffer<NumericsVector4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<NumericsVector4>(_hdrpResolveCb, cb);

            EnsureCubemapBakeResources();
            EnsureHdrpShadowBaseResources();
            if (!_hdrpDiffusionProfilesCb.IsValid)
                UpdateHdrpDiffusionProfiles(frame.SceneLighting?.Environment?.HdrpVolumes?.DiffusionProfiles, frame);
            if (!_hdrpLtcLutImage.IsValid)
                _hdrpLtcLutImage = GetOrUploadSharedTexture(HdrpLtcLut.Texture, "__hdrp_ltc_lut").Image;
            if (!_hdrpFgdLutImage.IsValid)
                _hdrpFgdLutImage = GetOrUploadSharedTexture(HdrpDeferredLighting.PreintegratedFgd, "__hdrp_fgd_lut").Image;

            var envCube = hasIbl ? frame.HdrpDeferredIblCube : EnsureHdrpBlackCube();
            var cascadeAtlas = frame.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                ? _hdrpCascadeShadowAtlas : _hdrpShadowDummyDepth;
            var punctualAtlas = frame.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                ? _hdrpPunctualShadowAtlas : _hdrpShadowDummyDepth;
            var cookieAtlas = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                ? _hdrpCookieAtlas : EnsureHdrpWhite2D();
            var probeCubes = frame.HdrpActiveProbeCount > 0 && _hdrpActiveProbeCubeArray.IsValid
                ? _hdrpActiveProbeCubeArray : EnsureHdrpBlackCubeArray();
            var aoTex = frame.HdrpSsaoReady && _hdrpAoTexture.IsValid
                ? _hdrpAoTexture : EnsureHdrpBlack2DArray();
            var expTex = _hdrpExposureTexture.IsValid
                ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();

            ReadOnlySpan<GpuTextureHandle> inputs = [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, _hdrpLightLayerTarget];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structuredAll =
                [(6, _hdrpLightBuffer), (7, _hdrpTileBuffer), (11, _hdrpDirectionalShadowDataBuffer), (12, _hdrpShadowDatasBuffer), (16, _hdrpActiveProbesBuffer)];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured = tileWords == 0 ? structuredAll[2..] : structuredAll;
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures =
                [(8, envCube), (9, cascadeAtlas), (10, punctualAtlas), (13, _hdrpLtcLutImage), (14, _hdrpFgdLutImage), (15, cookieAtlas), (17, probeCubes), (18, aoTex), (19, expTex)];
            DrawDeferredResolve(frame, _hdrpResolvePipeline, _hdrpResolveCb, layers ? inputs : inputs[..5],
                sampler: _cubemapLinearClampSampler,
                structuredInputs: structured,
                extraTextures: extraTextures,
                secondarySampler: _hdrpShadowComparisonSampler,
                secondaryConstants: _hdrpDiffusionProfilesCb);
        }

        private void DrawDeferredResolve(SceneFrameContext frame, GpuGraphicsPipelineHandle pipeline, GpuBufferHandle constants,
            ReadOnlySpan<GpuTextureHandle> inputs, GpuSamplerHandle sampler = default,
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structuredInputs = default,
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures = default,
            GpuSamplerHandle secondarySampler = default,
            GpuBufferHandle secondaryConstants = default)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: pipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frame.Width,
                ViewportHeight: frame.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, constants);
            if (secondaryConstants.IsValid)
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, secondaryConstants);
            for (int slot = 0; slot < inputs.Length; slot++)
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, inputs[slot]);
            foreach (var (slot, texture) in extraTextures)
            {
                if (texture.IsValid) _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, texture);
            }
            foreach (var (slot, buffer) in structuredInputs)
            {
                if (buffer.IsValid) _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, slot, buffer);
            }
            if (sampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            if (secondarySampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, secondarySampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private static byte[] BuildSceneDeferredResolvePsDxbc()
        {
            // Pixel shader matching SceneRendererBuiltinShaders.FullscreenVs output (SV_Position + TEXCOORD0 float2):
            //   r1 = sample(t1, s0, v1.xy)          // GBuffer2 (normal; cleared to -2 sentinel)
            //   r3.x = lt(r1.x, -1.5)
            //   discard_nz r3.x                      // preserve skybox & forward opaques
            //   r0 = sample(t0, s0, v1.xy)          // GBuffer0 (albedo)
            //   r2 = sample(t2, s0, v1.xy)          // GBuffer3 (GI / emission)
            //   r3.x = dp3(r1.xyz, cb0[0].xyz)      // NdotL
            //   r3.x = max(r3.x, 0.0)
            //   r3.xyz = mad(cb0[1].xyz, r3.xxx, cb0[2].xyz) // MainLightColor * NdotL + Ambient
            //   o0.xyz = mad(r0.xyz, r3.xyz, r2.xyz)
            //   o0.w = mov(1.0)
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint neg1p5F = BitConverter.SingleToUInt32Bits(-1.5f);

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                // dcl_constantbuffer cb0[3], immediateIndexed
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 3u,
                // dcl_sampler s0, mode_default
                (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
                // dcl_resource_texture2d (float,float,float,float) t0, t1, t2
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 2u, 0x5555u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 4
                (2u << 24) | 104u, 4u,
                // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
                // lt r3.x, r1.x, l(-1.5)
                (7u << 24) | 49u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 1u, (1u << 0) | (4u << 12), neg1p5F,
                // discard_nz r3.x
                (3u << 24) | (1u << 18) | 13u, EncodeSelect1(0, 0), 3u,
                // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
                // sample r2.xyzw, v1.xyxx, t2.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 2u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 2u, (1u << 20) | (6u << 12), 0u,
                // dp3 r3.x, r1.xyzx, cb0[0].xyzx
                (8u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeCbSrc(0x24), 0u, 0u,
                // max r3.x, r3.x, l(0.0)
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), zeroF,
                // mad r3.xyz, cb0[1].xyzx, r3.xxxx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeCbSrc(0x24), 0u, 1u, EncodeSrc(0, 0x00), 3u, EncodeCbSrc(0x24), 0u, 2u,
                // mad o0.xyz, r0.xyzx, r3.xyzx, r2.xyzx
                (9u << 24) | 50u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 3u, EncodeSrc(0, 0x24), 2u,
                // mov o0.w, l(1.0)
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                // ret
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            return PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static uint EncodeSelect1(uint regType, uint comp) =>
                (1u << 20) | (regType << 12) | (comp << 4) | (2u << 2) | 2u;

            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }

        private void CopyCameraDepth(CameraDepthViews views)
        {
            if ((views & CameraDepthViews.Texture2D) != 0)
                _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
            if ((views & CameraDepthViews.Texture2DArray) == 0) return;

            if (!_depthArrayCopy.IsValid)
            {
                _depthArrayCopy = _device.CreateTexture(new PreviewTextureDesc(_targetWidth, _targetHeight,
                    PreviewTextureFormat.Depth32Float, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray, IncludeStencil: _device.BackendKind == ShaderPreviewBackendKind.Direct3D11));
                _targetTextures.Add(_depthArrayCopy);
            }
            _device.CopyColor(_depthTexture, _depthArrayCopy, resolveMultisample: false);
        }

        private void EnsureTargets(int width, int height, bool unifiedMode)
        {
            bool effectiveLinear = unifiedMode || _linearMaterials;
            if (width == _targetWidth && height == _targetHeight && _linearTargets == effectiveLinear
                && _targetsUnified == unifiedMode && _target.IsValid)
            {
                EnsureDecalTargets();
                return;
            }

            foreach (var texture in _targetTextures)
            {
                ReleaseTexture(texture);
            }
            foreach (var sampler in _targetSamplers)
            {
                ReleaseSampler(sampler);
            }

            _targetTextures.Clear();
            _depthArrayCopy = default;
            _decalTargets.Clear();
            _targetSamplers.Clear();
            InvalidateGpuOcclusionHistory();
            _targetWidth = width;
            _targetHeight = height;
            _linearTargets = effectiveLinear;
            _targetsUnified = unifiedMode;

            bool isD3D11 = _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            bool useHdrTarget = unifiedMode || (_linearTargets && isD3D11);
            var colorFormat = useHdrTarget ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba8Unorm;
            bool colorSrgb = _linearTargets && !useHdrTarget;

            var colorUsage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource
                | (unifiedMode ? PreviewTextureUsage.ShaderResource : PreviewTextureUsage.None);

            _target = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: colorUsage,
                Srgb: colorSrgb)));
            _depthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource,
                IncludeStencil: isD3D11)));

            if (!unifiedMode)
            {
                _transparentDepthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource)));
            }
            else
            {
                _transparentDepthTexture = default;
            }

            var opaque = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                Srgb: colorSrgb)));
            _opaqueCopy = new ShaderPreviewRenderer.GpuTexture(opaque, TrackSampler(_device.CreateSampler(new PreviewSamplerDesc(1, 1, 1, 0))));

            var depthCopy = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                IncludeStencil: isD3D11)));
            _depthCopy = new ShaderPreviewRenderer.GpuTexture(depthCopy, TrackSampler(_device.CreateSampler(new PreviewSamplerDesc(0, 1, 1, 0))));
            EnsureDecalTargets();

            GpuTextureHandle TrackTexture(GpuTextureHandle handle)
            {
                _targetTextures.Add(handle);
                return handle;
            }

            GpuSamplerHandle TrackSampler(GpuSamplerHandle handle)
            {
                _targetSamplers.Add(handle);
                return handle;
            }
        }

        private void EnsureDecalTargets()
        {
            // URP loads its DBuffer at integer screen coordinates. Untouched pixels retain
            // the render pass clear values, even when the frame contains no decal draws.
            int maxUrpDBufferCount = 0;
            foreach (var kind in _decalInputs)
            {
                if (kind is >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2)
                {
                    int required = (int)kind - (int)DynamicTextureKind.UrpDBuffer0 + 1;
                    if (required > maxUrpDBufferCount)
                    {
                        maxUrpDBufferCount = required;
                    }
                    continue;
                }
                if (_decalTargets.ContainsKey(kind)) continue;
                var image = _device.CreateTexture(new PreviewTextureDesc(_targetWidth, _targetHeight,
                    PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget));
                _targetTextures.Add(image);
                _device.ClearColor(image, kind == DynamicTextureKind.DecalNormal
                    ? new NumericsVector4(0.5f, 0.5f, 0.5f, 1) : NumericsVector4.UnitW);
                _decalTargets.Add(kind, image);
            }

            if (maxUrpDBufferCount > 0)
            {
                EnsureUrpDBuffer(_targetWidth, _targetHeight, Math.Max(_urpDBufferCount, maxUrpDBufferCount));
            }
        }

        private void EnsureSkyBackdropResources()
        {
            if (_skyInitialized)
            {
                return;
            }

            var (vsBytes, psBytes) = SkyBackdropBytecode.Value;
            var vsStage = new ShaderPreviewStage(vsBytes, [], []);
            var psStage = new ShaderPreviewStage(psBytes, [], []);
            var state = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            };
            PreviewVertexAttribute[] attributes =
            [
                new("POSITION", 0, 0, 4),
                new("TEXCOORD", 0, 64, 4)
            ];

            _skyPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vsStage,
                Fragment: psStage,
                State: state,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));
            var depthState = state with { ZTest = ShaderPreviewDepth.GEqual };
            _skyDepthPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vsStage,
                Fragment: psStage,
                State: depthState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));

            ShaderPreviewRenderer.Vertex[] vertices =
            [
                new(new(-1f, -1f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(-1f, -1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
                new(new(3f, -1f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(3f, -1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
                new(new(-1f, 3f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(-1f, 3f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
            ];
            uint[] indices = [0, 1, 2];
            _skyVertexBuffer = _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex);
            _skyIndexBuffer = _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
            _skyConstantBuffer = _device.CreateBuffer<NumericsVector4>(stackalloc NumericsVector4[5], PreviewBufferKind.Constant, mutable: true);
            _skyInitialized = true;
        }

        private void DrawSkyBackdrop(
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            int width,
            int height,
            Scene3DEffectiveLighting? sceneLighting,
            bool linearOutput,
            GpuTextureHandle depthTarget = default)
        {
            EnsureSkyBackdropResources();

            float invM11 = MathF.Abs(projection.M11) > 1e-5f ? 1f / projection.M11 : 1f;
            float invM22 = MathF.Abs(projection.M22) > 1e-5f ? 1f / projection.M22 : 1f;

            var ambientTint = sceneLighting != null
                ? SanitizeColor(sceneLighting.AmbientColor, maxChannel: 1.5f)
                : new NumericsVector3(0.34f, 0.38f, 0.44f);
            float ambientScale = Math.Clamp((ambientTint.X + ambientTint.Y + ambientTint.Z) / 1.16f, 0.55f, 1.45f);
            var zenith = new NumericsVector3(0.14f, 0.30f, 0.62f) * ambientScale;
            var horizon = new NumericsVector3(0.48f, 0.58f, 0.72f) * ambientScale;
            var ground = new NumericsVector3(0.14f, 0.16f, 0.19f) * ambientScale;

            if (!linearOutput)
            {
                zenith = ToSrgbVector(new NumericsVector3(AcesToneMap(zenith.X), AcesToneMap(zenith.Y), AcesToneMap(zenith.Z)));
                horizon = ToSrgbVector(new NumericsVector3(AcesToneMap(horizon.X), AcesToneMap(horizon.Y), AcesToneMap(horizon.Z)));
                ground = ToSrgbVector(new NumericsVector3(AcesToneMap(ground.X), AcesToneMap(ground.Y), AcesToneMap(ground.Z)));
            }

            Span<NumericsVector4> cb = stackalloc NumericsVector4[5];
            cb[0] = new NumericsVector4(invM11, invM22, 0f, 0f);
            cb[1] = new NumericsVector4(view.M21, view.M22, view.M23, 0f);
            cb[2] = new NumericsVector4(horizon, 1f);
            cb[3] = new NumericsVector4(zenith - horizon, 0f);
            cb[4] = new NumericsVector4(ground - horizon, 0f);

            _device.UpdateBuffer<NumericsVector4>(_skyConstantBuffer, cb);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: depthTarget,
                Pipeline: depthTarget.IsValid ? _skyDepthPipeline : _skyPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetGeometry(_skyVertexBuffer, _skyIndexBuffer, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _skyConstantBuffer);
            _device.DrawVertices(3);
        }

        private static (byte[] Vertex, byte[] Pixel) BuildSkyBackdropDxbc()
        {
            byte[] vsIsgn = BuildSkySignatureChunk([("POSITION", 0, 0, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            byte[] vsOsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            uint[] vsWords =
            [
                ((uint)ShaderPreviewProgramKind.Vertex << 16) | 0x0040u, 0u,
                (3u << 24) | 95u, EncodeDst(1, 0xF), 0u,
                (3u << 24) | 95u, EncodeDst(1, 0xF), 1u,
                (4u << 24) | 103u, EncodeDst(2, 0xF), 0u, 1u,
                (3u << 24) | 101u, EncodeDst(2, 0xF), 1u,
                (5u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeSrc(1, 0xE4), 0u,
                (5u << 24) | 54u, EncodeDst(2, 0xF), 1u, EncodeSrc(1, 0xE4), 1u,
                (1u << 24) | 62u
            ];
            vsWords[1] = (uint)vsWords.Length;
            byte[] vs = PackSkyDxbc([("ISGN", vsIsgn), ("OSGN", vsOsgn), ("SHDR", ToBytes(vsWords))]);

            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint negOneF = BitConverter.SingleToUInt32Bits(-1.0f);
            uint skyScaleF = BitConverter.SingleToUInt32Bits(1.6f);
            uint gndScaleF = BitConverter.SingleToUInt32Bits(-2.2f);
            const uint satBit = 1u << 13;

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 5u,
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                (2u << 24) | 104u, 4u,
                (8u << 24) | 56u, EncodeDst(0, 0x3), 0u, EncodeSrc(1, 0x04), 1u, EncodeCbSrc(0x04), 0u, 0u,
                (5u << 24) | 54u, EncodeDst(0, 0x4), 0u, (1u << 0) | (4u << 12), negOneF,
                (7u << 24) | 16u, EncodeDst(0, 0x1), 1u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 0u,
                (5u << 24) | 68u, EncodeDst(0, 0x1), 1u, EncodeSrc(0, 0x00), 1u,
                (8u << 24) | 16u, EncodeDst(0, 0x2), 1u, EncodeSrc(0, 0x24), 0u, EncodeCbSrc(0x24), 0u, 1u,
                (7u << 24) | 56u, EncodeDst(0, 0x2), 1u, EncodeSrc(0, 0x55), 1u, EncodeSrc(0, 0x00), 1u,
                (7u << 24) | satBit | 56u, EncodeDst(0, 0x4), 1u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), skyScaleF,
                (7u << 24) | satBit | 56u, EncodeDst(0, 0x8), 1u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), gndScaleF,
                (11u << 24) | 50u, EncodeDst(0, 0x7), 2u, EncodeSrc(0, 0xAA), 1u, EncodeCbSrc(0x24), 0u, 3u, EncodeCbSrc(0x24), 0u, 2u,
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeSrc(0, 0xFF), 1u, EncodeCbSrc(0x24), 0u, 4u, EncodeCbSrc(0x24), 0u, 2u,
                (7u << 24) | 29u, EncodeDst(0, 0x1), 0u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), zeroF,
                (9u << 24) | 55u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x00), 0u, EncodeSrc(0, 0x24), 2u, EncodeSrc(0, 0x24), 3u,
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            byte[] ps = PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            return (vs, ps);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }

        private static byte[] BuildSkySignatureChunk((string Semantic, uint Index, uint SysVal, uint CompType, uint Reg, byte Mask)[] entries)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write((uint)entries.Length);
            bw.Write(8u);
            int stringBase = 8 + entries.Length * 24;
            var strings = new List<byte>();
            var offsets = new uint[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                offsets[i] = (uint)(stringBase + strings.Count);
                strings.AddRange(Encoding.ASCII.GetBytes(entries[i].Semantic));
                strings.Add(0);
            }
            for (int i = 0; i < entries.Length; i++)
            {
                bw.Write(offsets[i]);
                bw.Write(entries[i].Index);
                bw.Write(entries[i].SysVal);
                bw.Write(entries[i].CompType);
                bw.Write(entries[i].Reg);
                bw.Write(entries[i].Mask);
                bw.Write(entries[i].Mask);
                bw.Write((ushort)0);
            }
            bw.Write(strings.ToArray());
            while (ms.Length % 4 != 0)
            {
                bw.Write((byte)0);
            }
            return ms.ToArray();
        }

        private static byte[] PackSkyDxbc((string FourCc, byte[] Data)[] chunks)
        {
            int headerSize = 32 + chunks.Length * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Data.Length);
            var bytes = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", bytes.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)chunks.Length);
            int offset = headerSize;
            for (int i = 0; i < chunks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 + i * 4), (uint)offset);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, bytes.AsSpan(offset, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), (uint)chunks[i].Data.Length);
                chunks[i].Data.CopyTo(bytes.AsSpan(offset + 8));
                offset += 8 + chunks[i].Data.Length;
            }
            UrpRenderPipelineProvider.ComputeDxbcChecksum(bytes, bytes.AsSpan(4, 16));
            return bytes;
        }

        private void ReleaseBuffer(GpuBufferHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyBuffer(handle);
            }
        }

        private void ReleaseTexture(GpuTextureHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyTexture(handle);
            }
        }

        private void ReleaseSampler(GpuSamplerHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroySampler(handle);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                using (_device.EnterContextScope())
                {
                    DisposeShadowResources();
                    DisposeEnvironmentResources();
                    DisposeFallbackPbrResources();
                    DisposeGpuCullingResources();
                    ReleaseGBufferTargets();
                    ReleaseHdrpDBuffer();
                    ReleaseBuffer(_gbufferResolveCb);
                    ReleaseBuffer(_hdrpResolveCb);
                    ReleaseBuffer(_hdrpLightBuffer);
                    ReleaseBuffer(_hdrpTileBuffer);
                    ReleaseHdrpDirectionalLights();
                    DisposeHdrpShadowAndDecalProjectorResources();
                    DisposeHdrpSkyAndPostResources();
                    _hdrpLtcLutImage = default;
                    _hdrpFgdLutImage = default;
                    ReleaseSampler(_gbufferResolveSampler);

                    foreach (var entry in _dynamicAdditionalLightsByStride.Values)
                    {
                        ReleaseBuffer(entry.Handle);
                    }
                    ReleaseBuffer(_dynamicForwardPlusZBinSb);
                    ReleaseBuffer(_dynamicForwardPlusTileSb);
                    ReleaseBuffer(_skyVertexBuffer);
                    ReleaseBuffer(_skyIndexBuffer);
                    ReleaseBuffer(_skyConstantBuffer);

                    foreach (var gpu in _sharedTextures.Values)
                    {
                        ReleaseTexture(gpu.Image);
                        ReleaseSampler(gpu.Sampler);
                    }
                    ReleaseBuffer(_defaultVertexStreamBuffer);
                    _defaultVertexStreamBuffer = default;
                    ReleaseBuffer(_cbRingBuffer);
                    _cbRingBuffer = default;
                    _cbRingOffset = 0;
                    _cbRingCapacity = 0;
                    for (int s = 0; s < _meshSlotHighWater; s++)
                    {
                        if (_denseMeshOccupied[s])
                        {
                            ReleaseSceneMesh(in _denseMeshes[s]);
                        }
                    }
                    for (int s = 0; s < _materialSlotHighWater; s++)
                    {
                        if (_denseMaterials[s] is { } material)
                        {
                            foreach (var cb in material.OwnedConstantBuffers)
                            {
                                ReleaseBuffer(cb);
                            }
                        }
                    }
                    foreach (var sharedCb in _sharedPerFrameBuffers.Values)
                    {
                        ReleaseBuffer(sharedCb.GpuBuffer);
                    }
                    foreach (var bucket in _sharedPerDrawBuffers.Values)
                    {
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            ReleaseBuffer(bucket[i].GpuBuffer);
                        }
                    }
                    foreach (var slGroup in _sharedShadowLayerGroups.Values)
                    {
                        foreach (var variant in slGroup.Variants.Values)
                        {
                            ReleaseBuffer(variant.GpuBuffer);
                        }
                        ReleaseBuffer(slGroup.FallbackGpuBuffer);
                    }
                    foreach (var dynCb in _sharedDynamicPerDrawBuffers.Values)
                    {
                        ReleaseBuffer(dynCb);
                    }
                    foreach (var sb in _namedStructuredBuffers.Values)
                    {
                        ReleaseBuffer(sb);
                    }
                    foreach (var sb in _defaultStructuredBuffers.Values)
                    {
                        ReleaseBuffer(sb);
                    }
                    foreach (var sampler in _inlineSamplers.Values)
                    {
                        ReleaseSampler(sampler);
                    }
                    foreach (var texture in _targetTextures)
                    {
                        ReleaseTexture(texture);
                    }
                    foreach (var sampler in _targetSamplers)
                    {
                        ReleaseSampler(sampler);
                    }
                }
            }
            finally
            {
                _sharedTextures.Clear();
                _texturesByReference.Clear();
                Array.Clear(_denseMaterials, 0, _materialSlotHighWater);
                Array.Fill(_materialDirectSlots, -1);
                _materialOverflowSlots.Clear();
                _freeMaterialSlots.Clear();
                _materialSlotHighWater = 0;
                _materialCount = 0;
                Array.Clear(_denseMeshes, 0, _meshSlotHighWater);
                Array.Clear(_denseMeshOccupied, 0, _meshSlotHighWater);
                Array.Fill(_meshDirectSlots, -1);
                _meshOverflowSlots.Clear();
                _freeMeshSlots.Clear();
                _meshSlotHighWater = 0;
                _meshCount = 0;
                for (int i = 0; i < _renderedSetRing.Length; i++)
                {
                    _renderedSetRing[i].Reset();
                }
                Array.Clear(_readbackBufferRing, 0, _readbackBufferRing.Length);
                _instancedFallbackPackScratch = null;
                _sortEntriesA = Array.Empty<DrawSortEntry>();
                _sortEntriesB = Array.Empty<DrawSortEntry>();
                _sortDrawScratch = Array.Empty<Scene3DShaderDraw>();
                _passes.Clear();
                _expandedInstancedStages.Clear();
                _expandedInstancedPasses.Clear();
                _pipelines.Clear();
                _pipelineSortIds.Clear();
                _opaquePipelines.Clear();
                _singlePassHdrpGBufferPipelines.Clear();
                _transparentPipelines.Clear();
                _depthOnlyPipelines.Clear();
                _forwardAddPipelines.Clear();
                _inlineSamplers.Clear();
                _sharedPerFrameBuffers.Clear();
                _sharedPerDrawBuffers.Clear();
                _sharedShadowLayerGroups.Clear();
                _sharedDynamicPerDrawBuffers.Clear();
                _sharedFrameValues.Clear();
                _probeFrameValuesScratch.Clear();
                _sharedShadowCasterFrameValues.Clear();
                _perObjectLightIndicesCache.Clear();
                _cachedAdditionalLightsSource = null;
                _cachedAdditionalLightsProbeCount = -1;
                _cachedPackedAdditionalLinear = null;
                _namedStructuredBuffers.Clear();
                _defaultStructuredBuffers.Clear();
                _targetTextures.Clear();
                _targetSamplers.Clear();
                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _opaqueGammaScratch.Clear();
                _dynamicAdditionalLightsByStride.Clear();
                _gbufferResolveCb = default;
                _gbufferResolveSampler = default;
                _gbufferResolveInitialized = false;
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();
                _forwardAddLightsScratch.Clear();
                _warnedPassErrors.Clear();
                _hdrReadbackScratch = null;
                _device.Dispose();
            }
        }
    }
}
