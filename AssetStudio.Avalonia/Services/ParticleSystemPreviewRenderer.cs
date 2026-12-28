#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public sealed class ParticleCameraState
{
    private const float Deg2Rad = MathF.PI / 180f;

    public float YawDeg { get; set; } = 35f;
    public float PitchDeg { get; set; } = 20f;
    public float Distance { get; set; } = 8f;
    public Vector3 Target { get; set; } = Vector3.Zero;
    public float FovDeg { get; set; } = 45f;

    public void FrameBounds(Vector3 center, float radius)
    {
        Target = center;
        YawDeg = 35f;
        PitchDeg = 20f;
        float safeRadius = Math.Clamp(radius, 0.12f, 5000f);
        float halfFovRad = Math.Clamp(FovDeg, 15f, 120f) * 0.5f * Deg2Rad;
        float fitDistance = safeRadius / MathF.Sin(halfFovRad);
        Distance = Math.Clamp(fitDistance * 0.95f, 0.45f, 15000f);
    }

    public void OrbitDelta(float dx, float dy)
    {
        YawDeg = (YawDeg + dx * 0.5f) % 360f;
        PitchDeg = Math.Clamp(PitchDeg + dy * 0.5f, -85f, 85f);
    }

    public void PanDelta(float dx, float dy)
    {
        GetBasis(out _, out var right, out var up, out _);
        float panScale = MathF.Max(0.002f, Distance * 0.0022f);
        Target += (-right * dx + up * dy) * panScale;
    }

    public void ZoomDelta(float wheelDelta)
    {
        if (!float.IsFinite(wheelDelta) || MathF.Abs(wheelDelta) < 1e-5f)
        {
            return;
        }
        float factor = MathF.Pow(0.88f, Math.Clamp(wheelDelta, -10f, 10f));
        Distance = Math.Clamp(Distance * factor, 0.15f, 25000f);
    }

    public void GetBasis(out Vector3 camPos, out Vector3 right, out Vector3 up, out Vector3 forward)
    {
        float yaw = YawDeg * Deg2Rad;
        float pitch = Math.Clamp(PitchDeg, -85f, 85f) * Deg2Rad;
        float cosP = MathF.Cos(pitch);
        float sinP = MathF.Sin(pitch);
        float sinY = MathF.Sin(yaw);
        float cosY = MathF.Cos(yaw);

        var offset = new Vector3(
            Distance * cosP * sinY,
            Distance * sinP,
            -Distance * cosP * cosY);

        camPos = Target + offset;
        forward = Vector3.Normalize(Target - camPos);
        var r = Vector3.Cross(Vector3.UnitY, forward);
        right = r.LengthSquared() > 1e-8f ? Vector3.Normalize(r) : Vector3.UnitX;
        up = Vector3.Cross(forward, right);
    }
}

public sealed class ParticleRenderOptions
{
    public bool ShowGrid { get; set; } = true;
    public bool ShowEmitterShapes { get; set; } = true;
    public ParticleBlendMode BlendOverride { get; set; } = ParticleBlendMode.Auto;
    public ParticleBackdropMode Backdrop { get; set; } = ParticleBackdropMode.Dark;
    public bool EnableLighting { get; set; } = true;
    public Vector3 LightDirectionToLight { get; set; } = Vector3.Normalize(new Vector3(0.35f, 0.78f, -0.52f));
    public Vector3 LightColorLinear { get; set; } = new Vector3(1.1f, 1.05f, 0.96f);
    public Vector3 AmbientSkyLinear { get; set; } = new Vector3(0.38f, 0.42f, 0.50f);
    public Vector3 AmbientGroundLinear { get; set; } = new Vector3(0.16f, 0.16f, 0.18f);
}

public sealed class ParticleSystemPreviewRenderer : IDisposable
{
    private const float NearClip = 0.05f;
    private const float Deg2Rad = MathF.PI / 180f;
    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    private static readonly SKColor[] EmitterGizmoPalette =
    {
        new SKColor(77, 208, 225, 135),  // Cyan
        new SKColor(255, 183, 77, 135),  // Orange
        new SKColor(179, 136, 255, 135), // Violet
        new SKColor(174, 213, 129, 135), // Lime
        new SKColor(244, 143, 177, 135), // Pink
        new SKColor(128, 203, 196, 135)  // Teal
    };

    private static readonly ushort[] QuadIndices = { 0, 1, 2, 0, 2, 3 };

    private readonly struct ProjectedParticle
    {
        public readonly int EmitterIndex;
        public readonly int ParticleIndex;
        public readonly uint SortingLayerID;
        public readonly int SortingOrder;
        public readonly float SortKey;
        public readonly float ViewZ;
        public readonly float ScreenX;
        public readonly float ScreenY;

        public ProjectedParticle(
            int emitterIndex,
            int particleIndex,
            uint sortingLayerId,
            int sortingOrder,
            float sortKey,
            float viewZ,
            float screenX,
            float screenY)
        {
            EmitterIndex = emitterIndex;
            ParticleIndex = particleIndex;
            SortingLayerID = sortingLayerId;
            SortingOrder = sortingOrder;
            SortKey = sortKey;
            ViewZ = viewZ;
            ScreenX = screenX;
            ScreenY = screenY;
        }
    }

    private sealed class TextureCacheEntry : IDisposable
    {
        public readonly SKBitmap Bitmap;
        public readonly SKImage Image;
        public readonly SKShader Shader;
        public readonly SKShader RepeatShader;

        public TextureCacheEntry(SKBitmap bitmap)
        {
            Bitmap = bitmap;
            Image = SKImage.FromBitmap(bitmap);
            Shader = Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, LinearSampling);
            RepeatShader = Image.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, LinearSampling);
        }

        public void Dispose()
        {
            RepeatShader.Dispose();
            Shader.Dispose();
            Image.Dispose();
        }
    }

    private readonly SKBitmap _fallbackGlowBitmap;
    private readonly TextureCacheEntry _fallbackGlowEntry;
    private readonly SKBitmap _fallbackRibbonBitmap;
    private readonly TextureCacheEntry _fallbackRibbonEntry;
    private readonly Dictionary<string, TextureCacheEntry> _textureCache = new(StringComparer.Ordinal);
    private readonly List<ProjectedParticle> _drawList = new(512);
    // Reusable scratch buffers for batched GPU quad rendering and low-churn CPU blitting
    private readonly List<SKPoint> _batchPositions = new(1024);
    private readonly List<SKPoint> _batchTexCoords = new(1024);
    private readonly List<SKColor> _batchColors = new(1024);
    private readonly List<ushort> _batchIndices = new(1536);
    private readonly List<SimulatedTrailVertex> _trailVertScratch = new(64);
    private readonly List<Vector4> _trailColorScratch = new(64);
    private readonly List<SKPoint> _trailScreenScratch = new(64);
    private readonly List<float> _trailZScratch = new(64);
    private readonly List<float> _trailArcScratch = new(64);
    private readonly SKPaint _sharedPaint = new() { IsAntialias = true };
    private readonly SKPaint _spritePaint = new() { IsAntialias = false };
    private readonly SKPaint _backdropPaint = new() { IsAntialias = false, Style = SKPaintStyle.Fill, BlendMode = SKBlendMode.Src };
    private SKColor _cachedModulateColor;
    private SKColorFilter? _cachedModulateFilter;
    private ParticleEffectDocument? _cachedDocument;
    private bool _disposed;

    public ParticleSystemPreviewRenderer()
    {
        _fallbackGlowBitmap = CreateSoftGlowBitmap(128);
        _fallbackGlowEntry = new TextureCacheEntry(_fallbackGlowBitmap);
        _fallbackRibbonBitmap = CreateSoftRibbonBitmap(64, 64);
        _fallbackRibbonEntry = new TextureCacheEntry(_fallbackRibbonBitmap);
    }

    public SKBitmap RenderFrame(
        ParticleSystemSimulator simulator,
        ParticleCameraState camera,
        ParticleRenderOptions options,
        int width,
        int height)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(options);

        width = Math.Max(1, width);
        height = Math.Max(1, height);

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        RenderToCanvas(canvas, simulator, camera, options, width, height);
        return bitmap;
    }

    public void RenderToCanvas(
        SKCanvas canvas,
        ParticleSystemSimulator simulator,
        ParticleCameraState camera,
        ParticleRenderOptions options,
        int width,
        int height,
        bool isGpuCanvas = false)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(simulator);
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(options);

        if (_disposed)
        {
            return;
        }

        EnsureTextureCache(simulator.Document);
        DrawBackdrop(canvas, options.Backdrop, width, height);

        camera.GetBasis(out var camPos, out var camRight, out var camUp, out var camForward);
        float halfFovRad = Math.Clamp(camera.FovDeg, 15f, 120f) * 0.5f * Deg2Rad;
        float focal = (height * 0.5f) / MathF.Tan(halfFovRad);
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;

        if (options.ShowGrid)
        {
            DrawGroundGridAndAxes(canvas, camPos, camRight, camUp, camForward, focal, halfW, halfH, camera.Distance);
        }

        if (options.ShowEmitterShapes)
        {
            DrawEmitterShapes(canvas, simulator, camPos, camRight, camUp, camForward, focal, halfW, halfH);
        }

        // Render active particle trails (ribbons) for all enabled emitters (including RenderMode == None trail-only emitters)
        DrawParticleTrails(canvas, simulator, camPos, camRight, camUp, camForward, focal, halfW, halfH, height, options, isGpuCanvas);

        // Gather all alive particles from enabled emitters and project their centers
        _drawList.Clear();
        var emitters = simulator.Document.Emitters;
        for (int e = 0; e < emitters.Count; e++)
        {
            if (!simulator.IsEmitterEnabled(e))
            {
                continue;
            }

            var spec = emitters[e];
            if (spec.RenderMode == ParticleRenderMode.None)
            {
                continue;
            }

            var particles = simulator.GetEmitterParticles(e);
            for (int p = 0; p < particles.Length; p++)
            {
                ref readonly var part = ref particles[p];
                if (!part.Alive)
                {
                    continue;
                }

                var rel = part.Position - camPos;
                float vz = Vector3.Dot(rel, camForward);
                var meshCandidate = spec.RenderMode == ParticleRenderMode.Mesh
                    ? ResolveParticleMesh(spec, part.MeshIndex)
                    : null;
                bool isMesh = meshCandidate is { TriangleIndices.Length: >= 3 };
                float sortKey = spec.SortMode switch
                {
                    ParticleSortMode.Depth => vz + spec.SortingFudge,
                    ParticleSortMode.OldestInFront => -part.Age,
                    ParticleSortMode.YoungestInFront => part.Age,
                    _ => rel.Length() + spec.SortingFudge
                };
                if (isMesh)
                {
                    float maxDim = MathF.Max(MathF.Abs(part.Size.X), MathF.Max(MathF.Abs(part.Size.Y), MathF.Abs(part.Size.Z)));
                    float meshBound = maxDim * meshCandidate!.BoundsRadius;
                    if (vz + meshBound <= NearClip)
                    {
                        continue;
                    }
                    float safeZ = MathF.Max(NearClip, vz);
                    float sx = halfW + (Vector3.Dot(rel, camRight) / safeZ) * focal;
                    float sy = halfH - (Vector3.Dot(rel, camUp) / safeZ) * focal;
                    _drawList.Add(new ProjectedParticle(e, p, spec.SortingLayerID, spec.SortingOrder, sortKey, safeZ, sx, sy));
                    continue;
                }

                if (vz <= NearClip)
                {
                    continue;
                }

                float vx = Vector3.Dot(rel, camRight);
                float vy = Vector3.Dot(rel, camUp);
                float sx2 = halfW + (vx / vz) * focal;
                float sy2 = halfH - (vy / vz) * focal;

                // Quick off-screen cull with generous margin for large particles
                float margin = MathF.Max(width, height) * 0.75f;
                if (sx2 < -margin || sx2 > width + margin || sy2 < -margin || sy2 > height + margin)
                {
                    continue;
                }

                _drawList.Add(new ProjectedParticle(e, p, spec.SortingLayerID, spec.SortingOrder, sortKey, vz, sx2, sy2));
            }
        }

        // Depth-sort back-to-front by SortingLayerID, SortingOrder, then emitter SortMode / SortingFudge key.
        _drawList.Sort(static (a, b) =>
        {
            int layerCmp = a.SortingLayerID.CompareTo(b.SortingLayerID);
            if (layerCmp != 0) return layerCmp;
            int sortCmp = a.SortingOrder.CompareTo(b.SortingOrder);
            if (sortCmp != 0) return sortCmp;
            return b.SortKey.CompareTo(a.SortKey);
        });

        TextureCacheEntry? activeBatchTex = null;
        SKBlendMode activeBatchBlend = SKBlendMode.SrcOver;
        _batchPositions.Clear();
        _batchTexCoords.Clear();
        _batchColors.Clear();
        _batchIndices.Clear();

        void FlushBatch()
        {
            if (_batchIndices.Count == 0 || activeBatchTex == null)
            {
                return;
            }

            using var verts = SKVertices.CreateCopy(
                SKVertexMode.Triangles,
                _batchPositions.ToArray(),
                _batchTexCoords.ToArray(),
                _batchColors.ToArray(),
                _batchIndices.ToArray());
            _spritePaint.ColorFilter = null;
            _spritePaint.Shader = activeBatchTex.Shader;
            _spritePaint.BlendMode = activeBatchBlend;
            _spritePaint.Color = SKColors.White;
            canvas.DrawVertices(verts, SKBlendMode.Modulate, _spritePaint);
            _spritePaint.Shader = null;

            _batchPositions.Clear();
            _batchTexCoords.Clear();
            _batchColors.Clear();
            _batchIndices.Clear();
        }

        for (int i = 0; i < _drawList.Count; i++)
        {
            var item = _drawList[i];
            var spec = emitters[item.EmitterIndex];
            var particles = simulator.GetEmitterParticles(item.EmitterIndex);
            ref readonly var part = ref particles[item.ParticleIndex];

            var effectiveBlend = options.BlendOverride == ParticleBlendMode.Auto
                ? spec.DetectedBlendMode
                : options.BlendOverride;

            var skBlend = effectiveBlend switch
            {
                ParticleBlendMode.Additive => SKBlendMode.Plus,
                ParticleBlendMode.Multiply => SKBlendMode.Modulate,
                ParticleBlendMode.PremultipliedAlpha => SKBlendMode.SrcOver,
                _ => SKBlendMode.SrcOver
            };

            var particleColor = part.CurrentColor;
            if (spec.IsDistortionOnly && particleColor.W > 0.002f)
            {
                // Distortion shaders store UV offset strength (often 0.02..0.08) in vertex alpha rather than opacity;
                // remap non-zero distortion strength to a visible translucent refraction response.
                particleColor.W = Math.Clamp(MathF.Sqrt(Math.Clamp(particleColor.W, 0f, 1f)), 0.40f, 1f);
            }
            var combinedColor = particleColor * spec.MaterialTint;
            float alpha = Math.Clamp(combinedColor.W, 0f, 1f);
            if (alpha <= 0.002f)
            {
                float maxRgb = MathF.Max(combinedColor.X, MathF.Max(combinedColor.Y, combinedColor.Z));
                if (effectiveBlend == ParticleBlendMode.PremultipliedAlpha && maxRgb > 0.002f)
                {
                    // Unity PremultipliedAlpha (Blend One OneMinusSrcAlpha) with vertex alpha == 0 and RGB > 0
                    // is the standard Unity VFX pure-additive mode (dst + srcRGB * 1). In Skia, Modulate with
                    // vertex alpha == 0 zeroes RGB under SrcOver, so promote to SKBlendMode.Plus with alpha = 1.
                    skBlend = SKBlendMode.Plus;
                    combinedColor.W = 1f;
                    effectiveBlend = ParticleBlendMode.Additive;
                }
                else
                {
                    continue;
                }
            }

            TextureCacheEntry texEntry;
            SKRect srcRect;
            SKRect nextSrcRect;
            float frameBlend = part.FrameBlend;
            bool hasFlipbookBlend;
            bool isSpritesMode = spec.TextureSheetAnimation.Enabled
                && spec.TextureSheetAnimation.Mode == ParticleUvMode.Sprites
                && spec.TextureSheetAnimation.Sprites.Count > 0;
            if (isSpritesMode)
            {
                var sprites = spec.TextureSheetAnimation.Sprites;
                var s0 = sprites[Math.Abs(part.CurrentTileIndex) % sprites.Count];
                var s1 = sprites[Math.Abs(part.NextTileIndex) % sprites.Count];
                bool hasKey0 = !string.IsNullOrEmpty(s0.TextureKey);
                bool hasKey1 = !string.IsNullOrEmpty(s1.TextureKey);
                var tex0 = hasKey0 ? GetTextureEntry(s0.TextureKey) : _fallbackGlowEntry;
                var tex1 = hasKey1 ? GetTextureEntry(s1.TextureKey) : _fallbackGlowEntry;
                bool valid0 = hasKey0 && !ReferenceEquals(tex0, _fallbackGlowEntry);
                bool valid1 = hasKey1 && !ReferenceEquals(tex1, _fallbackGlowEntry);
                if (valid0 && valid1 && ReferenceEquals(tex0, tex1))
                {
                    texEntry = tex0;
                    srcRect = ComputeSourceRect(spec, part.CurrentTileIndex, texEntry.Bitmap.Width, texEntry.Bitmap.Height, false);
                    hasFlipbookBlend = frameBlend > 1e-3f && part.NextTileIndex != part.CurrentTileIndex;
                    nextSrcRect = hasFlipbookBlend
                        ? ComputeSourceRect(spec, part.NextTileIndex, texEntry.Bitmap.Width, texEntry.Bitmap.Height, false)
                        : srcRect;
                }
                else if (valid0 && valid1)
                {
                    // Keep nearest sprite frame intact instead of blending incompatible texture atlases.
                    int chosenTile = frameBlend >= 0.5f ? part.NextTileIndex : part.CurrentTileIndex;
                    texEntry = frameBlend >= 0.5f ? tex1 : tex0;
                    srcRect = ComputeSourceRect(spec, chosenTile, texEntry.Bitmap.Width, texEntry.Bitmap.Height, false);
                    nextSrcRect = srcRect;
                    hasFlipbookBlend = false;
                    frameBlend = 0f;
                }
                else if (valid0 || valid1)
                {
                    // Preserve whichever sprite frame decoded cleanly rather than switching to fallback glow.
                    int chosenTile = valid0 ? part.CurrentTileIndex : part.NextTileIndex;
                    texEntry = valid0 ? tex0 : tex1;
                    srcRect = ComputeSourceRect(spec, chosenTile, texEntry.Bitmap.Width, texEntry.Bitmap.Height, false);
                    nextSrcRect = srcRect;
                    hasFlipbookBlend = false;
                    frameBlend = 0f;
                }
                else
                {
                    texEntry = GetTextureEntry(spec.TextureKey);
                    srcRect = new SKRect(0f, 0f, texEntry.Bitmap.Width, texEntry.Bitmap.Height);
                    nextSrcRect = srcRect;
                    hasFlipbookBlend = false;
                    frameBlend = 0f;
                }
            }
            else
            {
                texEntry = GetTextureEntry(spec.TextureKey);
                bool isFallbackTexture = ReferenceEquals(texEntry, _fallbackGlowEntry);
                srcRect = ComputeSourceRect(spec, part.CurrentTileIndex, texEntry.Bitmap.Width, texEntry.Bitmap.Height, isFallbackTexture);
                hasFlipbookBlend = !isFallbackTexture
                    && spec.TextureSheetAnimation.Enabled
                    && frameBlend > 1e-3f
                    && part.NextTileIndex != part.CurrentTileIndex;
                nextSrcRect = hasFlipbookBlend
                    ? ComputeSourceRect(spec, part.NextTileIndex, texEntry.Bitmap.Width, texEntry.Bitmap.Height, isFallbackTexture)
                    : srcRect;
            }
            if (spec.TextureSheetAnimation.Enabled && (spec.TextureSheetAnimation.FlipU > 0f || spec.TextureSheetAnimation.FlipV > 0f))
            {
                if (spec.TextureSheetAnimation.FlipU > 0f && part.UvRand < spec.TextureSheetAnimation.FlipU)
                {
                    srcRect = new SKRect(srcRect.Right, srcRect.Top, srcRect.Left, srcRect.Bottom);
                    nextSrcRect = new SKRect(nextSrcRect.Right, nextSrcRect.Top, nextSrcRect.Left, nextSrcRect.Bottom);
                }
                if (spec.TextureSheetAnimation.FlipV > 0f && ((part.UvRand * 7.13f) % 1f) < spec.TextureSheetAnimation.FlipV)
                {
                    srcRect = new SKRect(srcRect.Left, srcRect.Bottom, srcRect.Right, srcRect.Top);
                    nextSrcRect = new SKRect(nextSrcRect.Left, nextSrcRect.Bottom, nextSrcRect.Right, nextSrcRect.Top);
                }
            }

            if (options.EnableLighting && spec.IsLitMaterial)
            {
                var toCam = camPos - part.Position;
                var faceN = toCam.LengthSquared() > 1e-8f ? Vector3.Normalize(toCam) : -camForward;
                var lightDir = options.LightDirectionToLight.LengthSquared() > 1e-8f
                    ? Vector3.Normalize(options.LightDirectionToLight)
                    : Vector3.UnitY;
                float ndl = Math.Clamp(Vector3.Dot(faceN, lightDir) * 0.5f + 0.5f, 0f, 1f);
                float hemi = Math.Clamp(faceN.Y * 0.5f + 0.5f, 0f, 1f);
                var ambient = Vector3.Lerp(options.AmbientGroundLinear, options.AmbientSkyLinear, hemi);
                var lit = ambient + options.LightColorLinear * ndl;
                var litRgb = Vector3.Lerp(new Vector3(combinedColor.X, combinedColor.Y, combinedColor.Z), new Vector3(combinedColor.X, combinedColor.Y, combinedColor.Z) * lit, Math.Clamp(1f - spec.NormalDirection * 0.25f, 0.25f, 1f));
                combinedColor = new Vector4(litRgb, combinedColor.W);
            }

            var meshToDraw = spec.RenderMode == ParticleRenderMode.Mesh
                ? ResolveParticleMesh(spec, part.MeshIndex)
                : null;

            if (isGpuCanvas)
            {
                bool isMesh = meshToDraw is { TriangleIndices.Length: >= 3 };
                if (isMesh)
                {
                    FlushBatch();
                    DrawMeshParticle(canvas, _sharedPaint, spec, meshToDraw!, in part, camPos, camRight, camUp, camForward, focal, halfW, halfH, texEntry, srcRect, combinedColor, skBlend, effectiveBlend);
                    continue;
                }

                // Multi-chunk flush respects Skia SKVertices ushort index capacity with zero silent drops.
                if (!ReferenceEquals(activeBatchTex, texEntry) || activeBatchBlend != skBlend || _batchPositions.Count + 16 > ushort.MaxValue)
                {
                    FlushBatch();
                    activeBatchTex = texEntry;
                    activeBatchBlend = skBlend;
                }

                void EmitQuadPass(in SimulatedParticle pSnap, SKRect rect, Vector4 col)
                {
                    switch (spec.RenderMode)
                    {
                        case ParticleRenderMode.Stretch:
                            AppendStretchedQuadToBatch(spec, in pSnap, item.ScreenX, item.ScreenY, item.ViewZ, camPos, camRight, camUp, camForward, focal, halfW, halfH, height, rect, col, effectiveBlend);
                            break;

                        case ParticleRenderMode.HorizontalBillboard:
                            AppendOrientedQuadToBatch(spec, in pSnap, camPos, camRight, camUp, camForward, focal, halfW, halfH, rect, col, horizontal: true);
                            break;

                        case ParticleRenderMode.VerticalBillboard:
                            AppendOrientedQuadToBatch(spec, in pSnap, camPos, camRight, camUp, camForward, focal, halfW, halfH, rect, col, horizontal: false);
                            break;

                        default:
                            if (spec.RenderAlignment is ParticleRenderAlignment.World or ParticleRenderAlignment.Local or ParticleRenderAlignment.Facing or ParticleRenderAlignment.Velocity)
                            {
                                AppendAlignedQuadToBatch(spec, in pSnap, camPos, camRight, camUp, camForward, focal, halfW, halfH, rect, col);
                            }
                            else
                            {
                                AppendBillboardQuadToBatch(spec, in pSnap, item.ScreenX, item.ScreenY, item.ViewZ, focal, height, rect, col, effectiveBlend);
                            }
                            break;
                    }
                }

                if (hasFlipbookBlend)
                {
                    float w1 = Math.Clamp(frameBlend, 0f, 1f);
                    float w0 = 1f - w1;
                    EmitQuadPass(in part, srcRect, new Vector4(combinedColor.X, combinedColor.Y, combinedColor.Z, combinedColor.W * w0));
                    EmitQuadPass(in part, nextSrcRect, new Vector4(combinedColor.X, combinedColor.Y, combinedColor.Z, combinedColor.W * w1));
                }
                else
                {
                    EmitQuadPass(in part, srcRect, combinedColor);
                }
                continue;
            }

            void DrawCpuPass(in SimulatedParticle pSnap, SKRect rect, Vector4 col)
            {
                switch (spec.RenderMode)
                {
                    case ParticleRenderMode.Billboard:
                        if (spec.RenderAlignment is ParticleRenderAlignment.World or ParticleRenderAlignment.Local or ParticleRenderAlignment.Facing or ParticleRenderAlignment.Velocity)
                        {
                            DrawAlignedQuadParticle(canvas, _spritePaint, spec, in pSnap, camPos, camRight, camUp, camForward, focal, halfW, halfH, texEntry, rect, col, skBlend);
                        }
                        else
                        {
                            DrawBillboardParticle(canvas, _spritePaint, spec, in pSnap, item.ScreenX, item.ScreenY, item.ViewZ, focal, height, texEntry, rect, col, skBlend, effectiveBlend);
                        }
                        break;

                    case ParticleRenderMode.Stretch:
                        DrawStretchedParticle(canvas, _spritePaint, spec, in pSnap, item.ScreenX, item.ScreenY, item.ViewZ, camPos, camRight, camUp, camForward, focal, halfW, halfH, height, texEntry, rect, col, skBlend, effectiveBlend);
                        break;

                    case ParticleRenderMode.HorizontalBillboard:
                        DrawOrientedQuadParticle(canvas, _spritePaint, spec, in pSnap, camPos, camRight, camUp, camForward, focal, halfW, halfH, texEntry, rect, col, skBlend, horizontal: true);
                        break;

                    case ParticleRenderMode.VerticalBillboard:
                        DrawOrientedQuadParticle(canvas, _spritePaint, spec, in pSnap, camPos, camRight, camUp, camForward, focal, halfW, halfH, texEntry, rect, col, skBlend, horizontal: false);
                        break;

                    case ParticleRenderMode.Mesh:
                        if (meshToDraw is { TriangleIndices.Length: >= 3 })
                        {
                            DrawMeshParticle(canvas, _sharedPaint, spec, meshToDraw, in pSnap, camPos, camRight, camUp, camForward, focal, halfW, halfH, texEntry, rect, col, skBlend, effectiveBlend);
                        }
                        else
                        {
                            DrawBillboardParticle(canvas, _spritePaint, spec, in pSnap, item.ScreenX, item.ScreenY, item.ViewZ, focal, height, texEntry, rect, col, skBlend, effectiveBlend);
                        }
                        break;
                }
            }

            if (hasFlipbookBlend && spec.RenderMode != ParticleRenderMode.Mesh)
            {
                float w1 = Math.Clamp(frameBlend, 0f, 1f);
                float w0 = 1f - w1;
                DrawCpuPass(in part, srcRect, new Vector4(combinedColor.X, combinedColor.Y, combinedColor.Z, combinedColor.W * w0));
                DrawCpuPass(in part, nextSrcRect, new Vector4(combinedColor.X, combinedColor.Y, combinedColor.Z, combinedColor.W * w1));
            }
            else
            {
                DrawCpuPass(in part, srcRect, combinedColor);
            }
        }

        FlushBatch();
    }

    private void DrawBackdrop(SKCanvas canvas, ParticleBackdropMode backdrop, int width, int height)
    {
        switch (backdrop)
        {
            case ParticleBackdropMode.Midnight:
                _backdropPaint.Color = new SKColor(7, 9, 14, 255);
                canvas.DrawRect(0f, 0f, width, height, _backdropPaint);
                break;

            case ParticleBackdropMode.Slate:
                _backdropPaint.Color = new SKColor(36, 41, 52, 255);
                canvas.DrawRect(0f, 0f, width, height, _backdropPaint);
                break;

            case ParticleBackdropMode.Checker:
            {
                _backdropPaint.Color = new SKColor(28, 32, 40, 255);
                canvas.DrawRect(0f, 0f, width, height, _backdropPaint);
                _backdropPaint.Color = new SKColor(38, 43, 54, 255);
                const int cell = 24;
                for (int y = 0; y < height; y += cell)
                {
                    int row = y / cell;
                    for (int x = (row & 1) * cell; x < width; x += cell * 2)
                    {
                        canvas.DrawRect(x, y, cell, cell, _backdropPaint);
                    }
                }
                break;
            }

            default: // Dark
                _backdropPaint.Color = new SKColor(16, 19, 26, 255);
                canvas.DrawRect(0f, 0f, width, height, _backdropPaint);
                break;
        }
    }

    private static void DrawGroundGridAndAxes(
        SKCanvas canvas,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        float camDistance)
    {
        float step = camDistance > 300f ? 50f
            : camDistance > 100f ? 20f
            : camDistance > 30f ? 5f
            : camDistance > 14f ? 2f
            : 1f;
        int halfCells = 8;
        float extent = step * halfCells;

        using var minorPaint = new SKPaint { Color = new SKColor(48, 56, 74, 115), StrokeWidth = 1f, IsAntialias = true };
        using var majorPaint = new SKPaint { Color = new SKColor(68, 79, 102, 165), StrokeWidth = 1.25f, IsAntialias = true };

        for (int i = -halfCells; i <= halfCells; i++)
        {
            float coord = i * step;
            var p = i == 0 ? majorPaint : minorPaint;
            DrawProjectedLine(canvas, new Vector3(coord, 0f, -extent), new Vector3(coord, 0f, extent), camPos, camRight, camUp, camForward, focal, halfW, halfH, p);
            DrawProjectedLine(canvas, new Vector3(-extent, 0f, coord), new Vector3(extent, 0f, coord), camPos, camRight, camUp, camForward, focal, halfW, halfH, p);
        }

        float axisLen = Math.Clamp(step * 1.6f, 0.75f, 80f);
        using var axisX = new SKPaint { Color = new SKColor(224, 90, 90, 215), StrokeWidth = 1.8f, IsAntialias = true };
        using var axisY = new SKPaint { Color = new SKColor(84, 196, 120, 215), StrokeWidth = 1.8f, IsAntialias = true };
        using var axisZ = new SKPaint { Color = new SKColor(90, 156, 230, 215), StrokeWidth = 1.8f, IsAntialias = true };

        DrawProjectedLine(canvas, Vector3.Zero, new Vector3(axisLen, 0f, 0f), camPos, camRight, camUp, camForward, focal, halfW, halfH, axisX);
        DrawProjectedLine(canvas, Vector3.Zero, new Vector3(0f, axisLen, 0f), camPos, camRight, camUp, camForward, focal, halfW, halfH, axisY);
        DrawProjectedLine(canvas, Vector3.Zero, new Vector3(0f, 0f, axisLen), camPos, camRight, camUp, camForward, focal, halfW, halfH, axisZ);
    }

    private static void DrawEmitterShapes(
        SKCanvas canvas,
        ParticleSystemSimulator simulator,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH)
    {
        var emitters = simulator.Document.Emitters;
        using var paint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1.25f, IsAntialias = true };

        for (int i = 0; i < emitters.Count; i++)
        {
            if (!simulator.IsEmitterEnabled(i))
            {
                continue;
            }

            var spec = emitters[i];
            paint.Color = EmitterGizmoPalette[i % EmitterGizmoPalette.Length];

            var shapeRot = ParticleSystemSimulator.CreateUnityEulerQuaternion(spec.ShapeRotationDegrees);
            var shapeToWorld = Matrix4x4.CreateScale(spec.ShapeScale)
                * Matrix4x4.CreateFromQuaternion(shapeRot)
                * Matrix4x4.CreateTranslation(spec.ShapePosition)
                * spec.WorldMatrix;

            if (!spec.ShapeEnabled)
            {
                float s = 0.25f;
                var o = Vector3.Transform(Vector3.Zero, spec.WorldMatrix);
                DrawProjectedLine(canvas, o - Vector3.UnitX * s, o + Vector3.UnitX * s, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                DrawProjectedLine(canvas, o - Vector3.UnitY * s, o + Vector3.UnitY * s, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                DrawProjectedLine(canvas, o - Vector3.UnitZ * s, o + Vector3.UnitZ * s, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                continue;
            }

            float radius = MathF.Max(0.05f, spec.Radius);
            float arcRad = Math.Clamp(spec.ArcDegrees, 5f, 360f) * Deg2Rad;

            switch (spec.ShapeType)
            {
                case ParticleShapeType.Cone:
                case ParticleShapeType.ConeShell:
                case ParticleShapeType.ConeVolume:
                case ParticleShapeType.ConeVolumeShell:
                {
                    float angleRad = Math.Clamp(spec.AngleDegrees, 0f, 89f) * Deg2Rad;
                    bool isVolume = spec.ShapeType is ParticleShapeType.ConeVolume or ParticleShapeType.ConeVolumeShell;
                    float len = isVolume
                        ? Math.Clamp(spec.Length, 0.2f, 20f)
                        : Math.Clamp(spec.Length, 0.15f, MathF.Max(0.35f, radius * 2.5f));
                    float topRadius = radius + len * MathF.Tan(angleRad);
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, radius, arcRad, 28, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawWireArc(canvas, shapeToWorld, new Vector3(0f, 0f, len), Vector3.UnitX, Vector3.UnitY, topRadius, arcRad, 28, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);

                    for (int k = 0; k < 4; k++)
                    {
                        float a = (arcRad >= MathF.Tau - 0.01f ? k * (MathF.PI * 0.5f) : k * (arcRad / 3f));
                        float c = MathF.Cos(a);
                        float s = MathF.Sin(a);
                        var p0 = Vector3.Transform(new Vector3(c * radius, s * radius, 0f), shapeToWorld);
                        var p1 = Vector3.Transform(new Vector3(c * topRadius, s * topRadius, len), shapeToWorld);
                        DrawProjectedLine(canvas, p0, p1, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    }
                    break;
                }

                case ParticleShapeType.Sphere:
                case ParticleShapeType.SphereShell:
                case ParticleShapeType.Mesh:
                case ParticleShapeType.MeshRenderer:
                case ParticleShapeType.SkinnedMeshRenderer:
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, radius, MathF.Tau, 28, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, radius, MathF.Tau, 28, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, radius, MathF.Tau, 28, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    break;

                case ParticleShapeType.Hemisphere:
                case ParticleShapeType.HemisphereShell:
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, radius, MathF.Tau, 28, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, radius, MathF.PI, 16, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, radius, MathF.PI, 16, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    break;

                case ParticleShapeType.Box:
                case ParticleShapeType.BoxShell:
                case ParticleShapeType.BoxEdge:
                    DrawWireBox(canvas, shapeToWorld, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    break;

                case ParticleShapeType.Circle:
                case ParticleShapeType.CircleEdge:
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, radius, arcRad, 32, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    break;

                case ParticleShapeType.SingleSidedEdge:
                {
                    var p0 = Vector3.Transform(new Vector3(-radius, 0f, 0f), shapeToWorld);
                    var p1 = Vector3.Transform(new Vector3(radius, 0f, 0f), shapeToWorld);
                    DrawProjectedLine(canvas, p0, p1, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    var mid = Vector3.Transform(Vector3.Zero, shapeToWorld);
                    var tip = Vector3.Transform(new Vector3(0f, MathF.Min(0.5f, radius), 0f), shapeToWorld);
                    DrawProjectedLine(canvas, mid, tip, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    break;
                }

                case ParticleShapeType.Donut:
                {
                    float tube = MathF.Max(0.02f, spec.DonutRadius);
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, radius, arcRad, 32, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, radius + tube, arcRad, 32, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    if (radius > tube)
                    {
                        DrawWireArc(canvas, shapeToWorld, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, radius - tube, arcRad, 28, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    }
                    break;
                }

                case ParticleShapeType.Rectangle:
                case ParticleShapeType.Sprite:
                case ParticleShapeType.SpriteRenderer:
                {
                    var c0 = Vector3.Transform(new Vector3(-0.5f, -0.5f, 0f), shapeToWorld);
                    var c1 = Vector3.Transform(new Vector3(0.5f, -0.5f, 0f), shapeToWorld);
                    var c2 = Vector3.Transform(new Vector3(0.5f, 0.5f, 0f), shapeToWorld);
                    var c3 = Vector3.Transform(new Vector3(-0.5f, 0.5f, 0f), shapeToWorld);
                    DrawProjectedLine(canvas, c0, c1, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawProjectedLine(canvas, c1, c2, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawProjectedLine(canvas, c2, c3, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    DrawProjectedLine(canvas, c3, c0, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
                    break;
                }
            }
        }
    }

    private static void DrawWireArc(
        SKCanvas canvas,
        Matrix4x4 transform,
        Vector3 center,
        Vector3 axisA,
        Vector3 axisB,
        float radius,
        float arcRadians,
        int segments,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        SKPaint paint)
    {
        Vector3 prev = Vector3.Transform(center + axisA * radius, transform);
        for (int s = 1; s <= segments; s++)
        {
            float a = arcRadians * (s / (float)segments);
            Vector3 curr = Vector3.Transform(center + (axisA * MathF.Cos(a) + axisB * MathF.Sin(a)) * radius, transform);
            DrawProjectedLine(canvas, prev, curr, camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
            prev = curr;
        }
    }

    private static void DrawWireBox(
        SKCanvas canvas,
        Matrix4x4 transform,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        SKPaint paint)
    {
        Span<Vector3> c = stackalloc Vector3[8];
        c[0] = Vector3.Transform(new Vector3(-0.5f, -0.5f, -0.5f), transform);
        c[1] = Vector3.Transform(new Vector3(0.5f, -0.5f, -0.5f), transform);
        c[2] = Vector3.Transform(new Vector3(0.5f, 0.5f, -0.5f), transform);
        c[3] = Vector3.Transform(new Vector3(-0.5f, 0.5f, -0.5f), transform);
        c[4] = Vector3.Transform(new Vector3(-0.5f, -0.5f, 0.5f), transform);
        c[5] = Vector3.Transform(new Vector3(0.5f, -0.5f, 0.5f), transform);
        c[6] = Vector3.Transform(new Vector3(0.5f, 0.5f, 0.5f), transform);
        c[7] = Vector3.Transform(new Vector3(-0.5f, 0.5f, 0.5f), transform);

        DrawProjectedLine(canvas, c[0], c[1], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[1], c[2], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[2], c[3], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[3], c[0], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);

        DrawProjectedLine(canvas, c[4], c[5], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[5], c[6], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[6], c[7], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[7], c[4], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);

        DrawProjectedLine(canvas, c[0], c[4], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[1], c[5], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[2], c[6], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
        DrawProjectedLine(canvas, c[3], c[7], camPos, camRight, camUp, camForward, focal, halfW, halfH, paint);
    }

    private static void DrawProjectedLine(
        SKCanvas canvas,
        Vector3 worldA,
        Vector3 worldB,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        SKPaint paint)
    {
        var relA = worldA - camPos;
        var relB = worldB - camPos;
        float az = Vector3.Dot(relA, camForward);
        float bz = Vector3.Dot(relB, camForward);

        if (az <= NearClip && bz <= NearClip)
        {
            return;
        }

        float ax = Vector3.Dot(relA, camRight);
        float ay = Vector3.Dot(relA, camUp);
        float bx = Vector3.Dot(relB, camRight);
        float by = Vector3.Dot(relB, camUp);

        if (az <= NearClip)
        {
            float t = (NearClip - az) / (bz - az);
            ax += (bx - ax) * t;
            ay += (by - ay) * t;
            az = NearClip;
        }
        else if (bz <= NearClip)
        {
            float t = (NearClip - bz) / (az - bz);
            bx += (ax - bx) * t;
            by += (ay - by) * t;
            bz = NearClip;
        }

        float sx0 = halfW + (ax / az) * focal;
        float sy0 = halfH - (ay / az) * focal;
        float sx1 = halfW + (bx / bz) * focal;
        float sy1 = halfH - (by / bz) * focal;
        canvas.DrawLine(sx0, sy0, sx1, sy1, paint);
    }

    private void DrawBillboardParticle(
        SKCanvas canvas,
        SKPaint paint,
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        float sx,
        float sy,
        float viewZ,
        float focal,
        int viewportHeight,
        TextureCacheEntry texEntry,
        SKRect srcRect,
        Vector4 combinedColor,
        SKBlendMode skBlend,
        ParticleBlendMode effectiveBlend)
    {
        float pxPerUnit = focal / viewZ;
        float minPx = MathF.Max(3.0f, spec.MinParticleSize * viewportHeight);
        float maxPx = MathF.Max(minPx, MathF.Min(viewportHeight * 0.90f, spec.MaxParticleSize * viewportHeight));

        float drawW = Math.Clamp(MathF.Abs(part.Size.X) * pxPerUnit, minPx, maxPx);
        float drawH = Math.Clamp(MathF.Abs(part.Size.Y) * pxPerUnit, minPx, maxPx);

        float pivotX = -spec.Pivot.X * drawW;
        float pivotY = spec.Pivot.Y * drawH;
        float rotRad = spec.AllowRoll ? -part.RotationZRad : 0f;

        if (MathF.Abs(rotRad) <= 1e-4f)
        {
            var dstRect = new SKRect(
                sx - drawW * 0.5f + pivotX,
                sy - drawH * 0.5f + pivotY,
                sx + drawW * 0.5f + pivotX,
                sy + drawH * 0.5f + pivotY);
            DrawTintedSprite(canvas, paint, texEntry.Image, srcRect, dstRect, combinedColor, skBlend, effectiveBlend);
            return;
        }

        var localRect = new SKRect(
            -drawW * 0.5f + pivotX,
            -drawH * 0.5f + pivotY,
            drawW * 0.5f + pivotX,
            drawH * 0.5f + pivotY);

        canvas.Save();
        canvas.Translate(sx, sy);
        canvas.RotateRadians(rotRad);
        DrawTintedSprite(canvas, paint, texEntry.Image, srcRect, localRect, combinedColor, skBlend, effectiveBlend);
        canvas.Restore();
    }

    private void DrawStretchedParticle(
        SKCanvas canvas,
        SKPaint paint,
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        float sx,
        float sy,
        float viewZ,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        int viewportHeight,
        TextureCacheEntry texEntry,
        SKRect srcRect,
        Vector4 combinedColor,
        SKBlendMode skBlend,
        ParticleBlendMode effectiveBlend)
    {
        float pxPerUnit = focal / viewZ;
        float minPx = MathF.Max(3.0f, spec.MinParticleSize * viewportHeight);
        float maxPx = MathF.Max(minPx, MathF.Min(viewportHeight * 0.85f, spec.MaxParticleSize * viewportHeight));
        float baseW = Math.Clamp(MathF.Abs(part.Size.X) * pxPerUnit, minPx, maxPx);
        float baseH = Math.Clamp(MathF.Abs(part.Size.Y) * pxPerUnit, minPx, maxPx);

        float angleRad = 0f;
        float screenSpeedPx = 0f;

        var stretchVel = part.EffectiveVelocity.LengthSquared() > 1e-10f
            ? part.EffectiveVelocity
            : part.Velocity;
        if (spec.FreeformStretching && stretchVel.LengthSquared() > 1e-10f)
        {
            var dir3 = Vector3.Normalize(stretchVel);
            var toCam = camPos - part.Position;
            var right3 = Vector3.Cross(toCam.LengthSquared() > 1e-8f ? Vector3.Normalize(toCam) : -camForward, dir3);
            right3 = right3.LengthSquared() > 1e-8f ? Vector3.Normalize(right3) : camRight;
            float speed3 = stretchVel.Length();
            float worldLen = MathF.Abs(part.Size.Y) * MathF.Abs(spec.LengthScale) + speed3 * MathF.Abs(spec.VelocityScale);
            float worldW = MathF.Abs(part.Size.X);
            if (spec.LengthScale < 0f) dir3 = -dir3;
            var center3 = part.Position - right3 * (spec.Pivot.X * worldW) - dir3 * (spec.Pivot.Y * worldLen);
            Span<Vector3> fc = stackalloc Vector3[4];
            fc[0] = center3 - right3 * (worldW * 0.5f) + dir3 * (worldLen * 0.5f);
            fc[1] = center3 + right3 * (worldW * 0.5f) + dir3 * (worldLen * 0.5f);
            fc[2] = center3 + right3 * (worldW * 0.5f) - dir3 * (worldLen * 0.5f);
            fc[3] = center3 - right3 * (worldW * 0.5f) - dir3 * (worldLen * 0.5f);
            var fScreen = new SKPoint[4];
            bool allVisible = true;
            for (int k = 0; k < 4; k++)
            {
                var rel = fc[k] - camPos;
                float vz = Vector3.Dot(rel, camForward);
                if (vz <= NearClip) { allVisible = false; break; }
                fScreen[k] = new SKPoint(halfW + (Vector3.Dot(rel, camRight) / vz) * focal, halfH - (Vector3.Dot(rel, camUp) / vz) * focal);
            }
            if (allVisible)
            {
                float fx = spec.Flip.X >= 0.5f ? -1f : 1f;
                float fy = spec.Flip.Y >= 0.5f ? -1f : 1f;
                var fRect = new SKRect(fx < 0f ? srcRect.Right : srcRect.Left, fy < 0f ? srcRect.Bottom : srcRect.Top, fx < 0f ? srcRect.Left : srcRect.Right, fy < 0f ? srcRect.Top : srcRect.Bottom);
                var fTex = new[] { new SKPoint(fRect.Left, fRect.Top), new SKPoint(fRect.Right, fRect.Top), new SKPoint(fRect.Right, fRect.Bottom), new SKPoint(fRect.Left, fRect.Bottom) };
                var fTint = ToSkColor(combinedColor);
                using var fv = SKVertices.CreateCopy(SKVertexMode.Triangles, fScreen, fTex, new[] { fTint, fTint, fTint, fTint }, QuadIndices);
                paint.ColorFilter = null;
                paint.Shader = texEntry.Shader;
                paint.BlendMode = skBlend;
                paint.Color = SKColors.White;
                canvas.DrawVertices(fv, SKBlendMode.Modulate, paint);
                paint.Shader = null;
                return;
            }
        }

        if (stretchVel.LengthSquared() > 1e-10f)
        {
            float speed = stretchVel.Length();
            var dir = stretchVel / speed;
            // Project a stable finite ray along velocity direction so tiny orientation-only velocities
            // (e.g. VelocityOverLifetime.y = 0.001 used to keep flames upright) align accurately.
            float probeDist = MathF.Max(0.25f, viewZ * 0.05f);
            var tipWorld = part.Position + dir * probeDist;
            var tipRel = tipWorld - camPos;
            float tipZ = MathF.Max(NearClip, Vector3.Dot(tipRel, camForward));
            float tipSx = halfW + (Vector3.Dot(tipRel, camRight) / tipZ) * focal;
            float tipSy = halfH - (Vector3.Dot(tipRel, camUp) / tipZ) * focal;
            float dx = tipSx - sx;
            float dy = tipSy - sy;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist > 0.01f)
            {
                angleRad = MathF.Atan2(dy, dx) - MathF.PI * 0.5f;
                if (spec.LengthScale < 0f)
                {
                    angleRad += MathF.PI;
                }
                screenSpeedPx = (dist / probeDist) * speed;
            }
        }

        float stretchLen = baseH * MathF.Abs(spec.LengthScale) + screenSpeedPx * MathF.Abs(spec.VelocityScale) * 0.12f;
        stretchLen = Math.Clamp(stretchLen, baseH * 0.45f, viewportHeight * 0.90f);
        if (!spec.RotateWithStretchDirection)
        {
            angleRad = 0f;
        }
        float flipX = spec.Flip.X >= 0.5f ? -1f : 1f;
        float flipY = spec.Flip.Y >= 0.5f ? -1f : 1f;
        if (flipX < 0f || flipY < 0f)
        {
            srcRect = new SKRect(
                flipX < 0f ? srcRect.Right : srcRect.Left,
                flipY < 0f ? srcRect.Bottom : srcRect.Top,
                flipX < 0f ? srcRect.Left : srcRect.Right,
                flipY < 0f ? srcRect.Top : srcRect.Bottom);
        }

        float pivotX = -spec.Pivot.X * baseW;
        float pivotY = spec.Pivot.Y * stretchLen;
        var dstRect = new SKRect(
            -baseW * 0.5f + pivotX,
            -stretchLen * 0.5f + pivotY,
            baseW * 0.5f + pivotX,
            stretchLen * 0.5f + pivotY);

        canvas.Save();
        canvas.Translate(sx, sy);
        if (MathF.Abs(angleRad) > 1e-4f)
        {
            canvas.RotateRadians(angleRad);
        }

        DrawTintedSprite(canvas, paint, texEntry.Image, srcRect, dstRect, combinedColor, skBlend, effectiveBlend);
        canvas.Restore();
    }

    private static void DrawOrientedQuadParticle(
        SKCanvas canvas,
        SKPaint paint,
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        TextureCacheEntry texEntry,
        SKRect srcRect,
        Vector4 combinedColor,
        SKBlendMode skBlend,
        bool horizontal)
    {
        Vector3 basisRight;
        Vector3 basisUp;

        if (horizontal)
        {
            float c = MathF.Cos(part.RotationZRad);
            float s = MathF.Sin(part.RotationZRad);
            basisRight = new Vector3(c, 0f, -s);
            basisUp = new Vector3(s, 0f, c);
        }
        else
        {
            // VerticalBillboard: faces camera horizontally, stays upright along +Y
            var flatForward = new Vector3(camForward.X, 0f, camForward.Z);
            if (flatForward.LengthSquared() < 1e-6f) flatForward = Vector3.UnitZ;
            flatForward = Vector3.Normalize(flatForward);
            basisRight = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, flatForward));
            basisUp = Vector3.UnitY;
        }

        float hw = MathF.Abs(part.Size.X) * 0.5f;
        float hh = MathF.Abs(part.Size.Y) * 0.5f;
        var center = part.Position
            - basisRight * (spec.Pivot.X * part.Size.X)
            - basisUp * (spec.Pivot.Y * part.Size.Y);

        Span<Vector3> corners = stackalloc Vector3[4];
        corners[0] = center - basisRight * hw + basisUp * hh;
        corners[1] = center + basisRight * hw + basisUp * hh;
        corners[2] = center + basisRight * hw - basisUp * hh;
        corners[3] = center - basisRight * hw - basisUp * hh;

        var screenPts = new SKPoint[4];
        for (int k = 0; k < 4; k++)
        {
            var rel = corners[k] - camPos;
            float vz = Vector3.Dot(rel, camForward);
            if (vz <= NearClip)
            {
                return;
            }
            screenPts[k] = new SKPoint(
                halfW + (Vector3.Dot(rel, camRight) / vz) * focal,
                halfH - (Vector3.Dot(rel, camUp) / vz) * focal);
        }

        var texPts = new[]
        {
            new SKPoint(srcRect.Left, srcRect.Top),
            new SKPoint(srcRect.Right, srcRect.Top),
            new SKPoint(srcRect.Right, srcRect.Bottom),
            new SKPoint(srcRect.Left, srcRect.Bottom)
        };

        var tint = ToSkColor(combinedColor);
        var colors = new[] { tint, tint, tint, tint };

        using var vertices = SKVertices.CreateCopy(SKVertexMode.Triangles, screenPts, texPts, colors, QuadIndices);
        paint.ColorFilter = null;
        paint.Shader = texEntry.Shader;
        paint.BlendMode = skBlend;
        paint.Color = SKColors.White;
        canvas.DrawVertices(vertices, SKBlendMode.Modulate, paint);
        paint.Shader = null;
    }

    private static void DrawMeshParticle(
        SKCanvas canvas,
        SKPaint paint,
        ParticleEmitterSpec spec,
        ParticleMeshWireframe mesh,
        in SimulatedParticle part,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        TextureCacheEntry texEntry,
        SKRect srcRect,
        Vector4 combinedColor,
        SKBlendMode skBlend,
        ParticleBlendMode effectiveBlend)
    {
        var verts = mesh.Vertices;
        var indices = mesh.TriangleIndices;
        var uvs = mesh.UVs;
        int vertCount = verts.Length;
        if (vertCount == 0 || indices.Length < 3)
        {
            return;
        }

        var localRot = spec.Rotation3D
            ? Quaternion.CreateFromYawPitchRoll(part.RotationYRad, part.RotationXRad, part.RotationZRad)
            : Quaternion.CreateFromAxisAngle(Vector3.UnitZ, part.RotationZRad);
        var rot = localRot;
        if (!spec.WorldSimulationSpace && Matrix4x4.Decompose(spec.WorldMatrix, out _, out var worldRot, out _) && worldRot.LengthSquared() > 1e-8f)
        {
            rot = Quaternion.Normalize(Quaternion.Multiply(Quaternion.Normalize(worldRot), localRot));
        }

        var scale = part.Size;
        if (spec.Flip.X >= 0.5f) scale.X = -scale.X;
        if (spec.Flip.Y >= 0.5f) scale.Y = -scale.Y;
        if (spec.Flip.Z >= 0.5f) scale.Z = -scale.Z;
        var model = Matrix4x4.CreateTranslation(-spec.Pivot)
            * Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateFromQuaternion(rot)
            * Matrix4x4.CreateTranslation(part.Position);

        var viewPos = new Vector3[vertCount];
        var texPtsBase = new SKPoint[vertCount];

        int texW = texEntry.Bitmap.Width;
        int texH = texEntry.Bitmap.Height;
        bool useSubRect = spec.TextureSheetAnimation.Enabled
            && (spec.TextureSheetAnimation.TilesX > 1 || spec.TextureSheetAnimation.TilesY > 1);
        var baseColor = ToSkColor(new Vector4(
            Math.Clamp(combinedColor.X, 0f, 1f),
            Math.Clamp(combinedColor.Y, 0f, 1f),
            Math.Clamp(combinedColor.Z, 0f, 1f),
            Math.Clamp(combinedColor.W, 0f, 1f)));

        for (int i = 0; i < vertCount; i++)
        {
            var wp = Vector3.Transform(verts[i], model);
            var rel = wp - camPos;
            viewPos[i] = new Vector3(
                Vector3.Dot(rel, camRight),
                Vector3.Dot(rel, camUp),
                Vector3.Dot(rel, camForward));

            if (i < uvs.Length)
            {
                if (useSubRect)
                {
                    float ux = uvs[i].X;
                    float uy = uvs[i].Y;
                    float u = ux >= 0f && ux <= 1f ? ux : (ux > 0f && ux == MathF.Floor(ux) ? 1f : ux - MathF.Floor(ux));
                    float vy = uy >= 0f && uy <= 1f ? uy : (uy > 0f && uy == MathF.Floor(uy) ? 1f : uy - MathF.Floor(uy));
                    float v = 1f - vy;
                    texPtsBase[i] = new SKPoint(
                        srcRect.Left + u * srcRect.Width,
                        srcRect.Top + v * srcRect.Height);
                }
                else
                {
                    float u = uvs[i].X * spec.TextureScale.X + spec.TextureOffset.X;
                    float v = 1f - (uvs[i].Y * spec.TextureScale.Y + spec.TextureOffset.Y);
                    texPtsBase[i] = new SKPoint(u * texW, v * texH);
                }
            }
        }

        int triCount = indices.Length / 3;
        var outPositions = new List<SKPoint>(triCount * 3);
        var outTexCoords = new List<SKPoint>(triCount * 3);
        var sortedTris = new List<(float AvgZ, SKPoint P0, SKPoint P1, SKPoint P2, SKPoint T0, SKPoint T1, SKPoint T2)>(triCount);

        static SKPoint ProjectViewPoint(in Vector3 vp, float focalVal, float hw, float hh)
        {
            float z = MathF.Max(NearClip, vp.Z);
            return new SKPoint(hw + (vp.X / z) * focalVal, hh - (vp.Y / z) * focalVal);
        }

        Span<Vector3> polyV = stackalloc Vector3[4];
        Span<SKPoint> polyT = stackalloc SKPoint[4];
        Span<Vector3> triV = stackalloc Vector3[3];
        Span<SKPoint> triT = stackalloc SKPoint[3];

        for (int t = 0; t < triCount; t++)
        {
            int i0 = indices[t * 3];
            int i1 = indices[t * 3 + 1];
            int i2 = indices[t * 3 + 2];
            if ((uint)i0 >= (uint)vertCount || (uint)i1 >= (uint)vertCount || (uint)i2 >= (uint)vertCount)
            {
                continue;
            }

            Vector3 v0 = viewPos[i0];
            Vector3 v1 = viewPos[i1];
            Vector3 v2 = viewPos[i2];
            bool in0 = v0.Z > NearClip;
            bool in1 = v1.Z > NearClip;
            bool in2 = v2.Z > NearClip;

            if (!in0 && !in1 && !in2)
            {
                continue;
            }

            if (in0 && in1 && in2)
            {
                float avgZ = (v0.Z + v1.Z + v2.Z) * (1f / 3f);
                sortedTris.Add((
                    avgZ,
                    ProjectViewPoint(in v0, focal, halfW, halfH),
                    ProjectViewPoint(in v1, focal, halfW, halfH),
                    ProjectViewPoint(in v2, focal, halfW, halfH),
                    texPtsBase[i0],
                    texPtsBase[i1],
                    texPtsBase[i2]));
                continue;
            }

            // Clip triangle against near plane (Z = NearClip) so large 3D mesh particles stay visible near the camera
            triV[0] = v0; triV[1] = v1; triV[2] = v2;
            triT[0] = texPtsBase[i0]; triT[1] = texPtsBase[i1]; triT[2] = texPtsBase[i2];
            int polyCount = 0;
            for (int eIdx = 0; eIdx < 3; eIdx++)
            {
                int nextIdx = (eIdx + 1) % 3;
                var a = triV[eIdx];
                var b = triV[nextIdx];
                var ta = triT[eIdx];
                var tb = triT[nextIdx];
                bool aIn = a.Z > NearClip;
                bool bIn = b.Z > NearClip;

                if (aIn)
                {
                    polyV[polyCount] = a;
                    polyT[polyCount] = ta;
                    polyCount++;
                }

                if (aIn != bIn)
                {
                    float frac = (NearClip - a.Z) / (b.Z - a.Z);
                    polyV[polyCount] = Vector3.Lerp(a, b, frac);
                    polyV[polyCount].Z = NearClip;
                    polyT[polyCount] = new SKPoint(
                        ta.X + (tb.X - ta.X) * frac,
                        ta.Y + (tb.Y - ta.Y) * frac);
                    polyCount++;
                }
            }

            for (int k = 1; k + 1 < polyCount; k++)
            {
                float avgZ = (polyV[0].Z + polyV[k].Z + polyV[k + 1].Z) * (1f / 3f);
                sortedTris.Add((
                    avgZ,
                    ProjectViewPoint(in polyV[0], focal, halfW, halfH),
                    ProjectViewPoint(in polyV[k], focal, halfW, halfH),
                    ProjectViewPoint(in polyV[k + 1], focal, halfW, halfH),
                    polyT[0],
                    polyT[k],
                    polyT[k + 1]));
            }
        }

        if (sortedTris.Count == 0)
        {
            return;
        }

        // Back-to-front painter's sort so overlapping 3D mesh particle faces compose cleanly
        sortedTris.Sort(static (a, b) => b.AvgZ.CompareTo(a.AvgZ));
        var colors = new SKColor[sortedTris.Count * 3];
        float minSx = float.PositiveInfinity;
        float maxSx = float.NegativeInfinity;
        float minSy = float.PositiveInfinity;
        float maxSy = float.NegativeInfinity;
        for (int t = 0; t < sortedTris.Count; t++)
        {
            var tri = sortedTris[t];
            outPositions.Add(tri.P0);
            outPositions.Add(tri.P1);
            outPositions.Add(tri.P2);
            if (tri.P0.X < minSx) minSx = tri.P0.X;
            if (tri.P0.X > maxSx) maxSx = tri.P0.X;
            if (tri.P0.Y < minSy) minSy = tri.P0.Y;
            if (tri.P0.Y > maxSy) maxSy = tri.P0.Y;
            if (tri.P1.X < minSx) minSx = tri.P1.X;
            if (tri.P1.X > maxSx) maxSx = tri.P1.X;
            if (tri.P1.Y < minSy) minSy = tri.P1.Y;
            if (tri.P1.Y > maxSy) maxSy = tri.P1.Y;
            if (tri.P2.X < minSx) minSx = tri.P2.X;
            if (tri.P2.X > maxSx) maxSx = tri.P2.X;
            if (tri.P2.Y < minSy) minSy = tri.P2.Y;
            if (tri.P2.Y > maxSy) maxSy = tri.P2.Y;
            outTexCoords.Add(tri.T0);
            outTexCoords.Add(tri.T1);
            outTexCoords.Add(tri.T2);
            int ci = t * 3;
            colors[ci] = baseColor;
            colors[ci + 1] = baseColor;
            colors[ci + 2] = baseColor;
        }

        // Keep sub-pixel 3D mesh particles (e.g. tiny splashes scattered across large fields) visible
        // instead of vanishing between pixel centers during triangle rasterization.
        float projectedSpan = MathF.Max(maxSx - minSx, maxSy - minSy);
        const float minMeshSpanPx = 4.0f;
        if (projectedSpan > 1e-4f && projectedSpan < minMeshSpanPx && outPositions.Count > 0)
        {
            float cx = (minSx + maxSx) * 0.5f;
            float cy = (minSy + maxSy) * 0.5f;
            float expand = minMeshSpanPx / projectedSpan;
            for (int i = 0; i < outPositions.Count; i++)
            {
                var p = outPositions[i];
                outPositions[i] = new SKPoint(cx + (p.X - cx) * expand, cy + (p.Y - cy) * expand);
            }
        }

        using var skVerts = SKVertices.CreateCopy(
            SKVertexMode.Triangles,
            outPositions.ToArray(),
            outTexCoords.ToArray(),
            colors);

        paint.ColorFilter = null;
        paint.Shader = spec.TextureKey != null
            ? (useSubRect ? texEntry.Shader : texEntry.RepeatShader)
            : null;
        paint.BlendMode = skBlend;
        paint.Color = SKColors.White;
        canvas.DrawVertices(skVerts, SKBlendMode.Modulate, paint);
        paint.Shader = null;
    }

    private static ParticleMeshWireframe? ResolveParticleMesh(ParticleEmitterSpec spec, int meshIndex)
    {
        if (spec.Meshes.Count > 0)
        {
            return spec.Meshes[Math.Clamp(meshIndex, 0, spec.Meshes.Count - 1)];
        }
        return spec.MeshPreview;
    }

    private static void DrawAlignedQuadParticle(
        SKCanvas canvas,
        SKPaint paint,
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        TextureCacheEntry texEntry,
        SKRect srcRect,
        Vector4 combinedColor,
        SKBlendMode skBlend)
    {
        ComputeAlignedBasis(spec, in part, camPos, camRight, camUp, camForward, out var basisRight, out var basisUp, out _);
        float hw = MathF.Abs(part.Size.X) * 0.5f;
        float hh = MathF.Abs(part.Size.Y) * 0.5f;
        var center = part.Position
            - basisRight * (spec.Pivot.X * part.Size.X)
            - basisUp * (spec.Pivot.Y * part.Size.Y);

        Span<Vector3> corners = stackalloc Vector3[4];
        corners[0] = center - basisRight * hw + basisUp * hh;
        corners[1] = center + basisRight * hw + basisUp * hh;
        corners[2] = center + basisRight * hw - basisUp * hh;
        corners[3] = center - basisRight * hw - basisUp * hh;

        var screenPts = new SKPoint[4];
        for (int k = 0; k < 4; k++)
        {
            var rel = corners[k] - camPos;
            float vz = Vector3.Dot(rel, camForward);
            if (vz <= NearClip) return;
            screenPts[k] = new SKPoint(
                halfW + (Vector3.Dot(rel, camRight) / vz) * focal,
                halfH - (Vector3.Dot(rel, camUp) / vz) * focal);
        }

        float fx = spec.Flip.X >= 0.5f ? -1f : 1f;
        float fy = spec.Flip.Y >= 0.5f ? -1f : 1f;
        var rect = new SKRect(
            fx < 0f ? srcRect.Right : srcRect.Left,
            fy < 0f ? srcRect.Bottom : srcRect.Top,
            fx < 0f ? srcRect.Left : srcRect.Right,
            fy < 0f ? srcRect.Top : srcRect.Bottom);
        var texPts = new[]
        {
            new SKPoint(rect.Left, rect.Top),
            new SKPoint(rect.Right, rect.Top),
            new SKPoint(rect.Right, rect.Bottom),
            new SKPoint(rect.Left, rect.Bottom)
        };
        var tint = ToSkColor(combinedColor);
        using var verts = SKVertices.CreateCopy(SKVertexMode.Triangles, screenPts, texPts, new[] { tint, tint, tint, tint }, QuadIndices);
        paint.ColorFilter = null;
        paint.Shader = texEntry.Shader;
        paint.BlendMode = skBlend;
        paint.Color = SKColors.White;
        canvas.DrawVertices(verts, SKBlendMode.Modulate, paint);
        paint.Shader = null;
    }

    private static void ComputeAlignedBasis(
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        out Vector3 basisRight,
        out Vector3 basisUp,
        out Vector3 normal)
    {
        switch (spec.RenderAlignment)
        {
            case ParticleRenderAlignment.Local:
                Matrix4x4.Decompose(spec.WorldMatrix, out _, out var wRot, out _);
                wRot = wRot.LengthSquared() > 1e-8f ? Quaternion.Normalize(wRot) : Quaternion.Identity;
                basisRight = Vector3.Transform(Vector3.UnitX, wRot);
                basisUp = Vector3.Transform(Vector3.UnitY, wRot);
                normal = Vector3.Transform(Vector3.UnitZ, wRot);
                break;
            case ParticleRenderAlignment.Facing:
                var toCam = camPos - part.Position;
                normal = toCam.LengthSquared() > 1e-8f ? Vector3.Normalize(toCam) : -camForward;
                var crF = Vector3.Cross(normal, Vector3.UnitY);
                basisRight = crF.LengthSquared() > 1e-8f ? Vector3.Normalize(crF) : camRight;
                basisUp = Vector3.Cross(basisRight, normal);
                break;
            case ParticleRenderAlignment.Velocity:
                var vel = part.EffectiveVelocity.LengthSquared() > 1e-10f ? part.EffectiveVelocity : part.Velocity;
                normal = vel.LengthSquared() > 1e-8f ? Vector3.Normalize(vel) : camForward;
                var crV = Vector3.Cross(normal, Vector3.UnitY);
                basisRight = crV.LengthSquared() > 1e-8f ? Vector3.Normalize(crV) : camRight;
                basisUp = Vector3.Cross(basisRight, normal);
                break;
            default:
                basisRight = Vector3.UnitX;
                basisUp = Vector3.UnitY;
                normal = Vector3.UnitZ;
                break;
        }

        if (spec.AllowRoll && MathF.Abs(part.RotationZRad) > 1e-5f)
        {
            var roll = Quaternion.CreateFromAxisAngle(normal, -part.RotationZRad);
            basisRight = Vector3.Transform(basisRight, roll);
            basisUp = Vector3.Transform(basisUp, roll);
        }
    }

    private void AppendAlignedQuadToBatch(
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        SKRect srcRect,
        Vector4 combinedColor)
    {
        ComputeAlignedBasis(spec, in part, camPos, camRight, camUp, camForward, out var basisRight, out var basisUp, out _);

        float hw = MathF.Abs(part.Size.X) * 0.5f;
        float hh = MathF.Abs(part.Size.Y) * 0.5f;
        var center = part.Position
            - basisRight * (spec.Pivot.X * part.Size.X)
            - basisUp * (spec.Pivot.Y * part.Size.Y);

        Span<Vector3> corners = stackalloc Vector3[4];
        corners[0] = center - basisRight * hw + basisUp * hh;
        corners[1] = center + basisRight * hw + basisUp * hh;
        corners[2] = center + basisRight * hw - basisUp * hh;
        corners[3] = center - basisRight * hw - basisUp * hh;

        Span<SKPoint> screenPts = stackalloc SKPoint[4];
        for (int k = 0; k < 4; k++)
        {
            var rel = corners[k] - camPos;
            float vz = Vector3.Dot(rel, camForward);
            if (vz <= NearClip)
            {
                return;
            }
            screenPts[k] = new SKPoint(
                halfW + (Vector3.Dot(rel, camRight) / vz) * focal,
                halfH - (Vector3.Dot(rel, camUp) / vz) * focal);
        }

        float fx = spec.Flip.X >= 0.5f ? -1f : 1f;
        float fy = spec.Flip.Y >= 0.5f ? -1f : 1f;
        var rect = new SKRect(
            fx < 0f ? srcRect.Right : srcRect.Left,
            fy < 0f ? srcRect.Bottom : srcRect.Top,
            fx < 0f ? srcRect.Left : srcRect.Right,
            fy < 0f ? srcRect.Top : srcRect.Bottom);

        int baseIdx = _batchPositions.Count;
        var tint = ToSkColor(combinedColor);
        for (int k = 0; k < 4; k++)
        {
            _batchPositions.Add(screenPts[k]);
            _batchColors.Add(tint);
        }
        _batchTexCoords.Add(new SKPoint(rect.Left, rect.Top));
        _batchTexCoords.Add(new SKPoint(rect.Right, rect.Top));
        _batchTexCoords.Add(new SKPoint(rect.Right, rect.Bottom));
        _batchTexCoords.Add(new SKPoint(rect.Left, rect.Bottom));
        _batchIndices.Add((ushort)(baseIdx + 0));
        _batchIndices.Add((ushort)(baseIdx + 1));
        _batchIndices.Add((ushort)(baseIdx + 2));
        _batchIndices.Add((ushort)(baseIdx + 0));
        _batchIndices.Add((ushort)(baseIdx + 2));
        _batchIndices.Add((ushort)(baseIdx + 3));
    }

    private void AppendRotatedQuad(
        float cx,
        float cy,
        float left,
        float top,
        float right,
        float bottom,
        float angleRad,
        SKRect srcRect,
        SKColor color)
    {
        int baseIdx = _batchPositions.Count;
        if (baseIdx + 4 > ushort.MaxValue)
        {
            return;
        }

        if (MathF.Abs(angleRad) <= 1e-4f)
        {
            _batchPositions.Add(new SKPoint(cx + left, cy + top));
            _batchPositions.Add(new SKPoint(cx + right, cy + top));
            _batchPositions.Add(new SKPoint(cx + right, cy + bottom));
            _batchPositions.Add(new SKPoint(cx + left, cy + bottom));
        }
        else
        {
            float c = MathF.Cos(angleRad);
            float s = MathF.Sin(angleRad);
            _batchPositions.Add(new SKPoint(cx + (left * c - top * s), cy + (left * s + top * c)));
            _batchPositions.Add(new SKPoint(cx + (right * c - top * s), cy + (right * s + top * c)));
            _batchPositions.Add(new SKPoint(cx + (right * c - bottom * s), cy + (right * s + bottom * c)));
            _batchPositions.Add(new SKPoint(cx + (left * c - bottom * s), cy + (left * s + bottom * c)));
        }

        _batchTexCoords.Add(new SKPoint(srcRect.Left, srcRect.Top));
        _batchTexCoords.Add(new SKPoint(srcRect.Right, srcRect.Top));
        _batchTexCoords.Add(new SKPoint(srcRect.Right, srcRect.Bottom));
        _batchTexCoords.Add(new SKPoint(srcRect.Left, srcRect.Bottom));

        _batchColors.Add(color);
        _batchColors.Add(color);
        _batchColors.Add(color);
        _batchColors.Add(color);

        _batchIndices.Add((ushort)(baseIdx + 0));
        _batchIndices.Add((ushort)(baseIdx + 1));
        _batchIndices.Add((ushort)(baseIdx + 2));
        _batchIndices.Add((ushort)(baseIdx + 0));
        _batchIndices.Add((ushort)(baseIdx + 2));
        _batchIndices.Add((ushort)(baseIdx + 3));
    }

    private void AppendBillboardQuadToBatch(
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        float sx,
        float sy,
        float viewZ,
        float focal,
        int viewportHeight,
        SKRect srcRect,
        Vector4 combinedColor,
        ParticleBlendMode effectiveBlend)
    {
        float pxPerUnit = focal / viewZ;
        float minPx = MathF.Max(3.0f, spec.MinParticleSize * viewportHeight);
        float maxPx = MathF.Max(minPx, MathF.Min(viewportHeight * 0.90f, spec.MaxParticleSize * viewportHeight));

        float drawW = Math.Clamp(MathF.Abs(part.Size.X) * pxPerUnit, minPx, maxPx);
        float drawH = Math.Clamp(MathF.Abs(part.Size.Y) * pxPerUnit, minPx, maxPx);

        float pivotX = -spec.Pivot.X * drawW;
        float pivotY = spec.Pivot.Y * drawH;
        float left = -drawW * 0.5f + pivotX;
        float top = -drawH * 0.5f + pivotY;
        float right = drawW * 0.5f + pivotX;
        float bottom = drawH * 0.5f + pivotY;

        var baseColor = ToSkColor(new Vector4(
            Math.Clamp(combinedColor.X, 0f, 1f),
            Math.Clamp(combinedColor.Y, 0f, 1f),
            Math.Clamp(combinedColor.Z, 0f, 1f),
            Math.Clamp(combinedColor.W, 0f, 1f)));
        float rotRad = spec.AllowRoll ? -part.RotationZRad : 0f;
        AppendRotatedQuad(sx, sy, left, top, right, bottom, rotRad, srcRect, baseColor);

        if (effectiveBlend == ParticleBlendMode.Additive && TryComputeHdrOverbrightColor(combinedColor, out var overColor))
        {
            AppendRotatedQuad(sx, sy, left, top, right, bottom, rotRad, srcRect, overColor);
        }
    }

    private void AppendStretchedQuadToBatch(
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        float sx,
        float sy,
        float viewZ,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        int viewportHeight,
        SKRect srcRect,
        Vector4 combinedColor,
        ParticleBlendMode effectiveBlend)
    {
        float pxPerUnit = focal / viewZ;
        float minPx = MathF.Max(3.0f, spec.MinParticleSize * viewportHeight);
        float maxPx = MathF.Max(minPx, MathF.Min(viewportHeight * 0.85f, spec.MaxParticleSize * viewportHeight));
        float baseW = Math.Clamp(MathF.Abs(part.Size.X) * pxPerUnit, minPx, maxPx);
        float baseH = Math.Clamp(MathF.Abs(part.Size.Y) * pxPerUnit, minPx, maxPx);

        float angleRad = 0f;
        float screenSpeedPx = 0f;
        var stretchVel = part.EffectiveVelocity.LengthSquared() > 1e-10f
            ? part.EffectiveVelocity
            : part.Velocity;
        if (spec.FreeformStretching && stretchVel.LengthSquared() > 1e-10f)
        {
            var dir3 = Vector3.Normalize(stretchVel);
            var toCam = camPos - part.Position;
            var right3 = Vector3.Cross(toCam.LengthSquared() > 1e-8f ? Vector3.Normalize(toCam) : -camForward, dir3);
            right3 = right3.LengthSquared() > 1e-8f ? Vector3.Normalize(right3) : camRight;
            float speed3 = stretchVel.Length();
            float worldLen = MathF.Abs(part.Size.Y) * MathF.Abs(spec.LengthScale) + speed3 * MathF.Abs(spec.VelocityScale);
            float worldW = MathF.Abs(part.Size.X);
            if (spec.LengthScale < 0f) dir3 = -dir3;
            var center3 = part.Position - right3 * (spec.Pivot.X * worldW) - dir3 * (spec.Pivot.Y * worldLen);
            Span<Vector3> fc = stackalloc Vector3[4];
            fc[0] = center3 - right3 * (worldW * 0.5f) + dir3 * (worldLen * 0.5f);
            fc[1] = center3 + right3 * (worldW * 0.5f) + dir3 * (worldLen * 0.5f);
            fc[2] = center3 + right3 * (worldW * 0.5f) - dir3 * (worldLen * 0.5f);
            fc[3] = center3 - right3 * (worldW * 0.5f) - dir3 * (worldLen * 0.5f);
            var fScreen = new SKPoint[4];
            bool allVisible = true;
            for (int k = 0; k < 4; k++)
            {
                var rel = fc[k] - camPos;
                float vz = Vector3.Dot(rel, camForward);
                if (vz <= NearClip) { allVisible = false; break; }
                fScreen[k] = new SKPoint(halfW + (Vector3.Dot(rel, camRight) / vz) * focal, halfH - (Vector3.Dot(rel, camUp) / vz) * focal);
            }
            if (allVisible)
            {
                float fx = spec.Flip.X >= 0.5f ? -1f : 1f;
                float fy = spec.Flip.Y >= 0.5f ? -1f : 1f;
                var fRect = new SKRect(fx < 0f ? srcRect.Right : srcRect.Left, fy < 0f ? srcRect.Bottom : srcRect.Top, fx < 0f ? srcRect.Left : srcRect.Right, fy < 0f ? srcRect.Top : srcRect.Bottom);
                int fBase = _batchPositions.Count;
                var fTint = ToSkColor(combinedColor);
                for (int k = 0; k < 4; k++)
                {
                    _batchPositions.Add(fScreen[k]);
                    _batchColors.Add(fTint);
                }
                _batchTexCoords.Add(new SKPoint(fRect.Left, fRect.Top));
                _batchTexCoords.Add(new SKPoint(fRect.Right, fRect.Top));
                _batchTexCoords.Add(new SKPoint(fRect.Right, fRect.Bottom));
                _batchTexCoords.Add(new SKPoint(fRect.Left, fRect.Bottom));
                _batchIndices.Add((ushort)(fBase + 0));
                _batchIndices.Add((ushort)(fBase + 1));
                _batchIndices.Add((ushort)(fBase + 2));
                _batchIndices.Add((ushort)(fBase + 0));
                _batchIndices.Add((ushort)(fBase + 2));
                _batchIndices.Add((ushort)(fBase + 3));
                return;
            }
        }

        if (stretchVel.LengthSquared() > 1e-10f)
        {
            float speed = stretchVel.Length();
            var dir = stretchVel / speed;
            float probeDist = MathF.Max(0.25f, viewZ * 0.05f);
            var tipWorld = part.Position + dir * probeDist;
            var tipRel = tipWorld - camPos;
            float tipZ = MathF.Max(NearClip, Vector3.Dot(tipRel, camForward));
            float tipSx = halfW + (Vector3.Dot(tipRel, camRight) / tipZ) * focal;
            float tipSy = halfH - (Vector3.Dot(tipRel, camUp) / tipZ) * focal;
            float dx = tipSx - sx;
            float dy = tipSy - sy;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist > 0.01f)
            {
                angleRad = MathF.Atan2(dy, dx) - MathF.PI * 0.5f;
                if (spec.LengthScale < 0f)
                {
                    angleRad += MathF.PI;
                }
                screenSpeedPx = (dist / probeDist) * speed;
            }
        }

        float stretchLen = baseH * MathF.Abs(spec.LengthScale) + screenSpeedPx * MathF.Abs(spec.VelocityScale) * 0.12f;
        stretchLen = Math.Clamp(stretchLen, baseH * 0.45f, viewportHeight * 0.90f);
        if (!spec.RotateWithStretchDirection)
        {
            angleRad = 0f;
        }
        float flipX = spec.Flip.X >= 0.5f ? -1f : 1f;
        float flipY = spec.Flip.Y >= 0.5f ? -1f : 1f;
        if (flipX < 0f || flipY < 0f)
        {
            srcRect = new SKRect(
                flipX < 0f ? srcRect.Right : srcRect.Left,
                flipY < 0f ? srcRect.Bottom : srcRect.Top,
                flipX < 0f ? srcRect.Left : srcRect.Right,
                flipY < 0f ? srcRect.Top : srcRect.Bottom);
        }

        float pivotX = -spec.Pivot.X * baseW;
        float pivotY = spec.Pivot.Y * stretchLen;
        float left = -baseW * 0.5f + pivotX;
        float top = -stretchLen * 0.5f + pivotY;
        float right = baseW * 0.5f + pivotX;
        float bottom = stretchLen * 0.5f + pivotY;

        var baseColor = ToSkColor(new Vector4(
            Math.Clamp(combinedColor.X, 0f, 1f),
            Math.Clamp(combinedColor.Y, 0f, 1f),
            Math.Clamp(combinedColor.Z, 0f, 1f),
            Math.Clamp(combinedColor.W, 0f, 1f)));
        AppendRotatedQuad(sx, sy, left, top, right, bottom, angleRad, srcRect, baseColor);

        if (effectiveBlend == ParticleBlendMode.Additive && TryComputeHdrOverbrightColor(combinedColor, out var overColor))
        {
            AppendRotatedQuad(sx, sy, left, top, right, bottom, angleRad, srcRect, overColor);
        }
    }

    private void AppendOrientedQuadToBatch(
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        SKRect srcRect,
        Vector4 combinedColor,
        bool horizontal)
    {
        int baseIdx = _batchPositions.Count;
        if (baseIdx + 4 > ushort.MaxValue)
        {
            return;
        }

        Vector3 basisRight;
        Vector3 basisUp;
        if (horizontal)
        {
            float c = MathF.Cos(part.RotationZRad);
            float s = MathF.Sin(part.RotationZRad);
            basisRight = new Vector3(c, 0f, -s);
            basisUp = new Vector3(s, 0f, c);
        }
        else
        {
            var flatForward = new Vector3(camForward.X, 0f, camForward.Z);
            if (flatForward.LengthSquared() < 1e-6f) flatForward = Vector3.UnitZ;
            flatForward = Vector3.Normalize(flatForward);
            basisRight = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, flatForward));
            basisUp = Vector3.UnitY;
        }

        float hw = MathF.Abs(part.Size.X) * 0.5f;
        float hh = MathF.Abs(part.Size.Y) * 0.5f;
        var center = part.Position
            - basisRight * (spec.Pivot.X * part.Size.X)
            - basisUp * (spec.Pivot.Y * part.Size.Y);

        Span<Vector3> corners = stackalloc Vector3[4];
        corners[0] = center - basisRight * hw + basisUp * hh;
        corners[1] = center + basisRight * hw + basisUp * hh;
        corners[2] = center + basisRight * hw - basisUp * hh;
        corners[3] = center - basisRight * hw - basisUp * hh;

        Span<SKPoint> screenPts = stackalloc SKPoint[4];
        for (int k = 0; k < 4; k++)
        {
            var rel = corners[k] - camPos;
            float vz = Vector3.Dot(rel, camForward);
            if (vz <= NearClip)
            {
                return;
            }
            screenPts[k] = new SKPoint(
                halfW + (Vector3.Dot(rel, camRight) / vz) * focal,
                halfH - (Vector3.Dot(rel, camUp) / vz) * focal);
        }

        var tint = ToSkColor(combinedColor);
        for (int k = 0; k < 4; k++)
        {
            _batchPositions.Add(screenPts[k]);
            _batchColors.Add(tint);
        }
        _batchTexCoords.Add(new SKPoint(srcRect.Left, srcRect.Top));
        _batchTexCoords.Add(new SKPoint(srcRect.Right, srcRect.Top));
        _batchTexCoords.Add(new SKPoint(srcRect.Right, srcRect.Bottom));
        _batchTexCoords.Add(new SKPoint(srcRect.Left, srcRect.Bottom));

        _batchIndices.Add((ushort)(baseIdx + 0));
        _batchIndices.Add((ushort)(baseIdx + 1));
        _batchIndices.Add((ushort)(baseIdx + 2));
        _batchIndices.Add((ushort)(baseIdx + 0));
        _batchIndices.Add((ushort)(baseIdx + 2));
        _batchIndices.Add((ushort)(baseIdx + 3));
    }

    private static bool TryComputeHdrOverbrightColor(Vector4 combinedColor, out SKColor overColor)
    {
        float overR = MathF.Max(0f, combinedColor.X - 1f);
        float overG = MathF.Max(0f, combinedColor.Y - 1f);
        float overB = MathF.Max(0f, combinedColor.Z - 1f);
        float overPeak = MathF.Max(overR, MathF.Max(overG, overB));
        if (overPeak <= 0.05f)
        {
            overColor = SKColors.Transparent;
            return false;
        }

        float hotDesat = Math.Clamp(overPeak * 0.22f, 0f, 0.28f);
        float or = Math.Clamp(overR * 0.65f + hotDesat, 0f, 1f);
        float og = Math.Clamp(overG * 0.65f + hotDesat * 0.90f, 0f, 1f);
        float ob = Math.Clamp(overB * 0.65f + hotDesat * 0.65f, 0f, 1f);
        float oa = Math.Clamp(Math.Clamp(combinedColor.W, 0f, 1f) * 0.45f, 0f, 1f);
        overColor = ToSkColor(new Vector4(or, og, ob, oa));
        return true;
    }

    private SKColorFilter GetOrCreateModulateFilter(SKColor tintColor)
    {
        if (_cachedModulateFilter != null && _cachedModulateColor == tintColor)
        {
            return _cachedModulateFilter;
        }
        _cachedModulateFilter?.Dispose();
        _cachedModulateColor = tintColor;
        _cachedModulateFilter = SKColorFilter.CreateBlendMode(tintColor, SKBlendMode.Modulate);
        return _cachedModulateFilter;
    }

    private void DrawTintedSprite(
        SKCanvas canvas,
        SKPaint paint,
        SKImage image,
        SKRect srcRect,
        SKRect dstRect,
        Vector4 combinedColor,
        SKBlendMode skBlend,
        ParticleBlendMode effectiveBlend)
    {
        var tint = ToSkColor(new Vector4(
            Math.Clamp(combinedColor.X, 0f, 1f),
            Math.Clamp(combinedColor.Y, 0f, 1f),
            Math.Clamp(combinedColor.Z, 0f, 1f),
            Math.Clamp(combinedColor.W, 0f, 1f)));

        paint.Shader = null;
        paint.BlendMode = skBlend;
        if (tint.Red == 255 && tint.Green == 255 && tint.Blue == 255)
        {
            // Fast alpha-only blitter path (no ColorFilter required when tint RGB is white)
            paint.ColorFilter = null;
            paint.Color = new SKColor(255, 255, 255, tint.Alpha);
        }
        else
        {
            // BlendMode.Modulate on Premul texture with paint.Color=White scales RGB and Alpha cleanly
            // without allocating float[20] ColorMatrix filters per particle.
            paint.Color = SKColors.White;
            paint.ColorFilter = GetOrCreateModulateFilter(tint);
        }
        canvas.DrawImage(image, srcRect, dstRect, LinearSampling, paint);

        if (effectiveBlend == ParticleBlendMode.Additive && TryComputeHdrOverbrightColor(combinedColor, out var overColor))
        {
            paint.Color = SKColors.White;
            paint.ColorFilter = GetOrCreateModulateFilter(overColor);
            canvas.DrawImage(image, srcRect, dstRect, LinearSampling, paint);
        }

        paint.ColorFilter = null;
    }

    internal static SKRect ComputeSourceRect(ParticleEmitterSpec spec, int tileIndex, int texW, int texH, bool isFallbackTexture = false)
    {
        if (isFallbackTexture)
        {
            return new SKRect(0f, 0f, texW, texH);
        }

        var uv = spec.TextureSheetAnimation;
        if (uv.Enabled && uv.Mode == ParticleUvMode.Sprites && uv.Sprites.Count > 0)
        {
            var spr = uv.Sprites[Math.Abs(tileIndex) % uv.Sprites.Count];
            var r = spr.UvRect;
            return new SKRect(r.X * texW, r.Y * texH, r.Z * texW, r.W * texH);
        }
        if (uv.Enabled && (uv.TilesX > 1 || uv.TilesY > 1))
        {
            int tilesX = Math.Max(1, uv.TilesX);
            int tilesY = Math.Max(1, uv.TilesY);

            // Apply material UV tiling against UVModule cell size (uv_tex = uv_particle * tiling):
            // e.g. 8x8 UVModule with _Alpha_Tiling_Offset=(4,4) samples exact 2x2 cells (4/8 = 0.5).
            float scaleX = float.IsFinite(spec.TextureScale.X) && MathF.Abs(spec.TextureScale.X) > 1e-3f
                ? MathF.Abs(spec.TextureScale.X)
                : 1f;
            float scaleY = float.IsFinite(spec.TextureScale.Y) && MathF.Abs(spec.TextureScale.Y) > 1e-3f
                ? MathF.Abs(spec.TextureScale.Y)
                : 1f;

            int effTilesX = tilesX;
            int effTilesY = tilesY;
            if (scaleX > 1.01f && scaleX <= tilesX + 0.01f)
            {
                float spanU = scaleX / tilesX;
                effTilesX = Math.Max(1, (int)MathF.Round(1f / spanU));
            }
            if (scaleY > 1.01f && scaleY <= tilesY + 0.01f)
            {
                float spanV = scaleY / tilesY;
                effTilesY = Math.Max(1, (int)MathF.Round(1f / spanV));
            }

            int totalCells = Math.Max(1, effTilesX * effTilesY);
            int safeTile = Math.Abs(tileIndex) % totalCells;
            int col = safeTile % effTilesX;
            int row = safeTile / effTilesX;
            float tw = texW / (float)effTilesX;
            float th = texH / (float)effTilesY;

            // Inset flipbook sub-rects slightly to avoid linear filtering bleed from neighboring tiles
            float insetX = effTilesX > 1 ? MathF.Min(0.75f, tw * 0.03f) : 0f;
            float insetY = effTilesY > 1 ? MathF.Min(0.75f, th * 0.03f) : 0f;
            return new SKRect(
                col * tw + insetX,
                row * th + insetY,
                (col + 1) * tw - insetX,
                (row + 1) * th - insetY);
        }

        if (spec.TextureScale.X > 0.01f && spec.TextureScale.X <= 1f
            && spec.TextureScale.Y > 0.01f && spec.TextureScale.Y <= 1f
            && (MathF.Abs(spec.TextureScale.X - 1f) > 1e-3f || MathF.Abs(spec.TextureScale.Y - 1f) > 1e-3f))
        {
            float u0 = spec.TextureOffset.X - MathF.Floor(spec.TextureOffset.X);
            float v0 = spec.TextureOffset.Y - MathF.Floor(spec.TextureOffset.Y);
            float left = Math.Clamp(u0, 0f, 1f) * texW;
            float right = Math.Clamp(u0 + spec.TextureScale.X, 0f, 1f) * texW;
            // Convert Unity bottom-up V to Skia top-down Y
            float bottom = (1f - Math.Clamp(v0, 0f, 1f)) * texH;
            float top = (1f - Math.Clamp(v0 + spec.TextureScale.Y, 0f, 1f)) * texH;
            if (right - left >= 1f && bottom - top >= 1f)
            {
                return new SKRect(left, top, right, bottom);
            }
        }

        return new SKRect(0f, 0f, texW, texH);
    }

    private static SKColor ToSkColor(Vector4 rgba)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(rgba.X * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(rgba.Y * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(rgba.Z * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)MathF.Round(rgba.W * 255f), 0, 255);
        return new SKColor(r, g, b, a);
    }

    private void EnsureTextureCache(ParticleEffectDocument doc)
    {
        if (ReferenceEquals(_cachedDocument, doc))
        {
            return;
        }

        ClearTextureCache();
        _cachedDocument = doc;
        foreach (var kv in doc.Textures)
        {
            if (kv.Value != null)
            {
                _textureCache[kv.Key] = new TextureCacheEntry(kv.Value);
            }
        }
    }

    private TextureCacheEntry GetTextureEntry(string? textureKey)
    {
        if (!string.IsNullOrEmpty(textureKey) && _textureCache.TryGetValue(textureKey, out var entry))
        {
            return entry;
        }
        return _fallbackGlowEntry;
    }

    public void ClearTextureCache()
    {
        foreach (var kv in _textureCache)
        {
            kv.Value.Dispose();
        }
        _textureCache.Clear();
        _cachedDocument = null;
    }

    private static int CopyTrailDynamic(
        ParticleSystemSimulator simulator,
        int emitterIndex,
        int trailIndex,
        List<SimulatedTrailVertex> outVerts,
        List<Vector4> outColors,
        out SimulatedTrailMetadata meta)
    {
        outVerts.Clear();
        outColors.Clear();
        int cap = 64;
        while (true)
        {
            var vBuf = ArrayPool<SimulatedTrailVertex>.Shared.Rent(cap);
            var cBuf = ArrayPool<Vector4>.Shared.Rent(cap);
            try
            {
                int count = simulator.CopyTrailVerticesWithColors(
                    emitterIndex,
                    trailIndex,
                    vBuf.AsSpan(0, cap),
                    cBuf.AsSpan(0, cap),
                    out meta);
                if (count < cap)
                {
                    for (int i = 0; i < count; i++)
                    {
                        outVerts.Add(vBuf[i]);
                        outColors.Add(cBuf[i]);
                    }
                    return count;
                }
                cap *= 2;
            }
            finally
            {
                ArrayPool<SimulatedTrailVertex>.Shared.Return(vBuf);
                ArrayPool<Vector4>.Shared.Return(cBuf);
            }
        }
    }

    private void DrawParticleTrails(
        SKCanvas canvas,
        ParticleSystemSimulator simulator,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        float focal,
        float halfW,
        float halfH,
        int viewportHeight,
        ParticleRenderOptions options,
        bool isGpuCanvas)
    {
        var emitters = simulator.Document.Emitters;
        bool anyTrails = false;
        for (int e = 0; e < emitters.Count; e++)
        {
            if (simulator.IsEmitterEnabled(e) && emitters[e].Trails.Enabled)
            {
                anyTrails = true;
                break;
            }
        }
        if (!anyTrails)
        {
            return;
        }

        TextureCacheEntry? activeTex = null;
        SKBlendMode activeBlend = SKBlendMode.SrcOver;
        bool activeRepeat = false;
        _batchPositions.Clear();
        _batchTexCoords.Clear();
        _batchColors.Clear();
        _batchIndices.Clear();

        void FlushTrailBatch()
        {
            if (_batchIndices.Count == 0 || activeTex == null)
            {
                return;
            }

            using var verts = SKVertices.CreateCopy(
                SKVertexMode.Triangles,
                _batchPositions.ToArray(),
                _batchTexCoords.ToArray(),
                _batchColors.ToArray(),
                _batchIndices.ToArray());
            _spritePaint.ColorFilter = null;
            _spritePaint.Shader = activeRepeat ? activeTex.RepeatShader : activeTex.Shader;
            _spritePaint.BlendMode = activeBlend;
            _spritePaint.Color = SKColors.White;
            canvas.DrawVertices(verts, SKBlendMode.Modulate, _spritePaint);
            _spritePaint.Shader = null;

            _batchPositions.Clear();
            _batchTexCoords.Clear();
            _batchColors.Clear();
            _batchIndices.Clear();
        }

        for (int e = 0; e < emitters.Count; e++)
        {
            if (!simulator.IsEmitterEnabled(e))
            {
                continue;
            }

            var spec = emitters[e];
            var trails = spec.Trails;
            if (!trails.Enabled)
            {
                continue;
            }

            int trailCap = simulator.GetEmitterTrailCapacity(e);
            if (trailCap <= 0)
            {
                continue;
            }

            var effectiveBlend = options.BlendOverride != ParticleBlendMode.Auto
                ? options.BlendOverride
                : (trails.HasTrailMaterial ? trails.TrailBlendMode : spec.DetectedBlendMode);

            var skBlend = effectiveBlend switch
            {
                ParticleBlendMode.Additive => SKBlendMode.Plus,
                ParticleBlendMode.Multiply => SKBlendMode.Modulate,
                ParticleBlendMode.PremultipliedAlpha => SKBlendMode.SrcOver,
                _ => SKBlendMode.SrcOver
            };

            var trailTint = trails.HasTrailMaterial ? trails.TrailMaterialTint : spec.MaterialTint;
            TextureCacheEntry texEntry;
            if (trails.HasTrailMaterial && !string.IsNullOrEmpty(trails.TrailTextureKey) && _textureCache.TryGetValue(trails.TrailTextureKey, out var dedicatedTex))
            {
                texEntry = dedicatedTex;
            }
            else if (!trails.HasTrailMaterial && !string.IsNullOrEmpty(spec.TextureKey) && _textureCache.TryGetValue(spec.TextureKey, out var fallbackPrimaryTex))
            {
                texEntry = fallbackPrimaryTex;
            }
            else
            {
                texEntry = _fallbackRibbonEntry;
            }

            bool useRepeat = trails.TextureMode == 1 || trails.TextureMode == 3
                || MathF.Abs(trails.TextureScale.X - 1f) > 1e-3f
                || (trails.HasTrailMaterial && MathF.Abs(trails.TrailTextureScale.X - 1f) > 1e-3f);

            if (!isGpuCanvas || !ReferenceEquals(activeTex, texEntry) || activeBlend != skBlend || activeRepeat != useRepeat || _batchPositions.Count + 16 > ushort.MaxValue)
            {
                FlushTrailBatch();
                activeTex = texEntry;
                activeBlend = skBlend;
                activeRepeat = useRepeat;
            }

            int texW = texEntry.Bitmap.Width;
            int texH = texEntry.Bitmap.Height;
            float uScale = trails.TextureScale.X * (trails.HasTrailMaterial ? trails.TrailTextureScale.X : 1f);
            if (!float.IsFinite(uScale) || MathF.Abs(uScale) < 1e-3f)
            {
                uScale = 1f;
            }

            for (int t = 0; t < trailCap; t++)
            {
                int count = CopyTrailDynamic(simulator, e, t, _trailVertScratch, _trailColorScratch, out var meta);
                if (count < 2)
                {
                    continue;
                }

                bool hasPerVertexColors = trails.Mode == 1 && trails.InheritParticleColor && _trailColorScratch.Count == count;

                int runStart = 0;
                while (runStart < count)
                {
                    _trailScreenScratch.Clear();
                    _trailZScratch.Clear();
                    _trailArcScratch.Clear();
                    int idx = runStart;
                    while (idx < count)
                    {
                        var rel = _trailVertScratch[idx].Position - camPos;
                        float vz = Vector3.Dot(rel, camForward);
                        if (vz <= NearClip)
                        {
                            break;
                        }
                        _trailZScratch.Add(vz);
                        _trailScreenScratch.Add(new SKPoint(
                            halfW + (Vector3.Dot(rel, camRight) / vz) * focal,
                            halfH - (Vector3.Dot(rel, camUp) / vz) * focal));
                        if (_trailArcScratch.Count == 0)
                        {
                            _trailArcScratch.Add(0f);
                        }
                        else
                        {
                            _trailArcScratch.Add(_trailArcScratch[^1]
                                + (_trailVertScratch[idx].Position - _trailVertScratch[idx - 1].Position).Length());
                        }
                        idx++;
                    }

                    int runLen = _trailScreenScratch.Count;
                    if (runLen >= 2)
                    {
                        var vertSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_trailVertScratch).Slice(runStart, runLen);
                        var perVertSpan = hasPerVertexColors
                            ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_trailColorScratch).Slice(runStart, runLen)
                            : ReadOnlySpan<Vector4>.Empty;
                        var screenSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_trailScreenScratch);
                        var zSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_trailZScratch);
                        var arcSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_trailArcScratch);

                        bool isPremulAdditiveRun = effectiveBlend == ParticleBlendMode.PremultipliedAlpha
                            && IsPremulAdditiveTrailRun(trails, in meta, perVertSpan, trailTint);
                        var runBlend = isPremulAdditiveRun ? SKBlendMode.Plus : skBlend;

                        // Split long runs cleanly into Skia ushort-indexed chunks instead of dropping vertices.
                        int chunkVertLimit = (ushort.MaxValue - 4) / 2;
                        int offset = 0;
                        while (offset < runLen - 1)
                        {
                            int availVerts = (ushort.MaxValue - _batchPositions.Count) / 2;
                            if (availVerts < 2 || !ReferenceEquals(activeTex, texEntry) || activeBlend != runBlend || activeRepeat != useRepeat)
                            {
                                FlushTrailBatch();
                                activeTex = texEntry;
                                activeBlend = runBlend;
                                activeRepeat = useRepeat;
                                availVerts = chunkVertLimit;
                            }

                            int take = Math.Min(runLen - offset, Math.Min(availVerts, chunkVertLimit));
                            float globalTotalArc = arcSpan[^1];
                            AppendTrailRibbonRun(
                                trails,
                                in meta,
                                vertSpan.Slice(offset, take),
                                perVertSpan.IsEmpty ? ReadOnlySpan<Vector4>.Empty : perVertSpan.Slice(offset, take),
                                screenSpan.Slice(offset, take),
                                zSpan.Slice(offset, take),
                                arcSpan.Slice(offset, take),
                                globalTotalArc,
                                focal,
                                viewportHeight,
                                texW,
                                texH,
                                uScale,
                                trailTint,
                                isPremulAdditiveRun);

                            if (!isGpuCanvas)
                            {
                                FlushTrailBatch();
                            }

                            if (offset + take >= runLen)
                            {
                                break;
                            }
                            offset += take - 1;
                        }
                    }

                    runStart = idx + 1;
                }
            }
        }

        FlushTrailBatch();
    }

    private static bool IsPremulAdditiveTrailRun(
        ParticleTrailModule trails,
        in SimulatedTrailMetadata meta,
        ReadOnlySpan<Vector4> perVertexParticleColors,
        Vector4 trailTint)
    {
        Vector4 baseColor = trails.ColorOverLifetime.Evaluate(meta.ParticleLifeT, meta.TrailRand) * trailTint;
        if (perVertexParticleColors.Length > 0)
        {
            bool anyAdditive = false;
            for (int i = 0; i < perVertexParticleColors.Length; i++)
            {
                var c = baseColor * perVertexParticleColors[i];
                if (c.W > 0.002f)
                {
                    return false;
                }
                if (MathF.Max(c.X, MathF.Max(c.Y, c.Z)) > 0.002f)
                {
                    anyAdditive = true;
                }
            }
            return anyAdditive;
        }

        if (trails.InheritParticleColor)
        {
            baseColor *= meta.ParticleColor;
        }
        return baseColor.W <= 0.002f && MathF.Max(baseColor.X, MathF.Max(baseColor.Y, baseColor.Z)) > 0.002f;
    }

    private void AppendTrailRibbonRun(
        ParticleTrailModule trails,
        in SimulatedTrailMetadata meta,
        ReadOnlySpan<SimulatedTrailVertex> runVerts,
        ReadOnlySpan<Vector4> perVertexParticleColors,
        ReadOnlySpan<SKPoint> screenPts,
        ReadOnlySpan<float> viewZs,
        ReadOnlySpan<float> arcLengths,
        float globalTotalArc,
        float focal,
        int viewportHeight,
        int texW,
        int texH,
        float uScale,
        Vector4 trailTint,
        bool isPremulAdditiveRun)
    {
        int runLen = runVerts.Length;
        int baseVertIndex = _batchPositions.Count;
        if (baseVertIndex + runLen * 2 > ushort.MaxValue)
        {
            return;
        }

        float totalArc = globalTotalArc;
        bool useArcFraction = totalArc > 1e-4f;
        bool usePerVertexColor = perVertexParticleColors.Length == runLen;
        Vector4 baseLifeColor = trails.ColorOverLifetime.Evaluate(meta.ParticleLifeT, meta.TrailRand) * trailTint;
        if (trails.InheritParticleColor && !usePerVertexColor)
        {
            baseLifeColor *= meta.ParticleColor;
        }

        float prevDirX = 1f;
        float prevDirY = 0f;

        for (int k = 0; k < runLen; k++)
        {
            // Unity convention: trailT = 0 at head (newest vertex, k = runLen - 1), trailT = 1 at tail (oldest vertex, k = 0)
            float progressHead = useArcFraction
                ? arcLengths[k] / totalArc
                : k / (float)(runLen - 1);
            float trailT = Math.Clamp(1f - progressHead, 0f, 1f);

            // Compute smooth mitered screen-space tangent & perpendicular normal
            float dirX = 0f;
            float dirY = 0f;
            if (k > 0)
            {
                float dx0 = screenPts[k].X - screenPts[k - 1].X;
                float dy0 = screenPts[k].Y - screenPts[k - 1].Y;
                float len0 = MathF.Sqrt(dx0 * dx0 + dy0 * dy0);
                if (len0 > 1e-4f)
                {
                    dirX += dx0 / len0;
                    dirY += dy0 / len0;
                }
            }
            if (k + 1 < runLen)
            {
                float dx1 = screenPts[k + 1].X - screenPts[k].X;
                float dy1 = screenPts[k + 1].Y - screenPts[k].Y;
                float len1 = MathF.Sqrt(dx1 * dx1 + dy1 * dy1);
                if (len1 > 1e-4f)
                {
                    dirX += dx1 / len1;
                    dirY += dy1 / len1;
                }
            }

            float dirLen = MathF.Sqrt(dirX * dirX + dirY * dirY);
            if (dirLen > 1e-4f)
            {
                dirX /= dirLen;
                dirY /= dirLen;
                prevDirX = dirX;
                prevDirY = dirY;
            }
            else
            {
                dirX = prevDirX;
                dirY = prevDirY;
            }

            float perpX = -dirY;
            float perpY = dirX;

            float widthCurve = MathF.Max(0f, trails.WidthOverTrail.Evaluate(trailT, meta.TrailRand));
            float worldWidth = trails.SizeAffectsWidth
                ? MathF.Max(0.01f, meta.ParticleSize) * widthCurve
                : widthCurve;
            float halfWidthPx = widthCurve <= 1e-4f
                ? 0f
                : Math.Clamp((worldWidth * 0.5f) * (focal / viewZs[k]), 1.25f, viewportHeight * 0.35f);

            Vector4 vertBaseColor = usePerVertexColor
                ? baseLifeColor * perVertexParticleColors[k]
                : baseLifeColor;
            Vector4 vertColor = vertBaseColor * trails.ColorOverTrail.Evaluate(trailT, meta.TrailRand);
            bool promotePremulAdditive = isPremulAdditiveRun
                && vertColor.W <= 0.002f
                && MathF.Max(vertColor.X, MathF.Max(vertColor.Y, vertColor.Z)) > 0.002f;
            if (promotePremulAdditive)
            {
                vertColor.W = 1f;
            }
            // Smooth fade on the oldest 10% of vertex lifetime so expiring tail segments never pop harshly
            if (runVerts[k].Lifetime > 1e-4f)
            {
                float vLifeT = runVerts[k].Age / runVerts[k].Lifetime;
                if (vLifeT > 0.90f)
                {
                    float tailFade = Math.Clamp((1f - vLifeT) * 10f, 0f, 1f);
                    if (promotePremulAdditive)
                    {
                        vertColor.X *= tailFade;
                        vertColor.Y *= tailFade;
                        vertColor.Z *= tailFade;
                    }
                    else
                    {
                        vertColor.W *= tailFade;
                    }
                }
            }

            var skColor = ToSkColor(new Vector4(
                Math.Clamp(vertColor.X, 0f, 1f),
                Math.Clamp(vertColor.Y, 0f, 1f),
                Math.Clamp(vertColor.Z, 0f, 1f),
                Math.Clamp(vertColor.W, 0f, 1f)));

            float uCoord;
            if (trails.TextureMode == 1 || trails.TextureMode == 3)
            {
                float tileWidth = MathF.Max(0.05f, worldWidth);
                uCoord = (arcLengths[k] / tileWidth) * uScale * texW;
            }
            else
            {
                uCoord = trailT * uScale * texW;
            }

            float sx = screenPts[k].X;
            float sy = screenPts[k].Y;
            _batchPositions.Add(new SKPoint(sx + perpX * halfWidthPx, sy + perpY * halfWidthPx));
            _batchPositions.Add(new SKPoint(sx - perpX * halfWidthPx, sy - perpY * halfWidthPx));
            _batchTexCoords.Add(new SKPoint(uCoord, 0f));
            _batchTexCoords.Add(new SKPoint(uCoord, texH));
            _batchColors.Add(skColor);
            _batchColors.Add(skColor);
        }

        for (int k = 0; k < runLen - 1; k++)
        {
            ushort v0L = (ushort)(baseVertIndex + k * 2);
            ushort v0R = (ushort)(v0L + 1);
            ushort v1L = (ushort)(v0L + 2);
            ushort v1R = (ushort)(v0L + 3);

            _batchIndices.Add(v0L);
            _batchIndices.Add(v0R);
            _batchIndices.Add(v1R);
            _batchIndices.Add(v0L);
            _batchIndices.Add(v1R);
            _batchIndices.Add(v1L);
        }
    }

    private static SKBitmap CreateSoftRibbonBitmap(int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bmp = new SKBitmap(info);
        var span = bmp.GetPixelSpan();
        int rowBytes = bmp.RowBytes;

        // Horizontal solid white core with smooth vertical soft edges across ribbon width (V = 0..1)
        for (int y = 0; y < height; y++)
        {
            float v = (y + 0.5f) / height;
            float edgeDist = MathF.Abs(v - 0.5f) * 2f; // 0 at center, 1 at top/bottom edge
            float falloff = Math.Clamp(1f - edgeDist * edgeDist, 0f, 1f);
            byte a = (byte)Math.Clamp((int)MathF.Round(falloff * 255f), 0, 255);
            int row = y * rowBytes;
            for (int x = 0; x < width; x++)
            {
                int i = row + x * 4;
                span[i] = a;
                span[i + 1] = a;
                span[i + 2] = a;
                span[i + 3] = a;
            }
        }
        return bmp;
    }

    private static SKBitmap CreateSoftGlowBitmap(int size)
    {
        var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bmp = new SKBitmap(info);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);

        float c = size * 0.5f;
        var colors = new[]
        {
            new SKColor(255, 255, 255, 255),
            new SKColor(255, 255, 255, 200),
            new SKColor(255, 255, 255, 85),
            new SKColor(255, 255, 255, 0)
        };
        var stops = new[] { 0f, 0.25f, 0.62f, 1f };

        using var shader = SKShader.CreateRadialGradient(
            new SKPoint(c, c),
            c,
            colors,
            stops,
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader, IsAntialias = true };
        canvas.DrawCircle(c, c, c, paint);
        return bmp;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _cachedModulateFilter?.Dispose();
        _cachedModulateFilter = null;
        _sharedPaint.Dispose();
        _spritePaint.Dispose();
        _backdropPaint.Dispose();
        ClearTextureCache();
        _fallbackRibbonEntry.Dispose();
        _fallbackRibbonBitmap.Dispose();
        _fallbackGlowEntry.Dispose();
        _fallbackGlowBitmap.Dispose();
    }
}
