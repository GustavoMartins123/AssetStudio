#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using SkiaSharp;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// On-demand, per-export GPU UV-space albedo baker for composite custom / Shader Graph materials
/// (channel-palette masks, multi-layer overlays, procedural Shader Graph composites).
/// Never runs during file loading or browsing; caches results only for the lifetime of a single export session.
/// </summary>
internal static class MaterialShaderBakeService
{
    internal const int DefaultBakeSize = 512;
    internal const int MaxBakeSize = 1024;

    internal static MaterialShaderBakeSession CreateSession(
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, Object?> resolveAsset,
        RenderPipelineKind? fallbackPipelineHint = null,
        int maxResolution = MaxBakeSize,
        CancellationToken token = default)
        => new(loadExternalSources, resolveAsset, fallbackPipelineHint, maxResolution, token);

    internal static ShaderPreviewScene PrepareFlatUvBakeScene(ShaderPreviewScene prepared, int bakeResolution)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        int clampedSize = Math.Clamp(bakeResolution, 128, MaxBakeSize);

        // Neutral unity-gain flat front lighting (ambient 0.50 + head-on directional 0.50 = 1.00)
        // so both PBR (SH ambient + NdotL) and stylized/toon shaders (which may rely on _MainLightColor * NdotL)
        // evaluate clean, shadow-free, non-clipped composite colors across the entire [0,1]x[0,1] UV plane.
        var neutralAmbient = new NumericsVector3(0.50f, 0.50f, 0.50f);
        var flatLights = new ShaderPreviewLight[]
        {
            new(new NumericsVector3(0f, 0f, 1f), new NumericsVector3(0.50f, 0.50f, 0.50f))
        };

        var bakedOps = new List<ShaderPreviewOperation>(prepared.Operations.Count);
        for (int i = 0; i < prepared.Operations.Count; i++)
        {
            var op = prepared.Operations[i];
            if (op is ShaderPreviewDraw draw)
            {
                // Disable face culling & depth rejection so flat UV planes always rasterize regardless of shader winding.
                var flatState = draw.Pass.State with
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false
                };
                var flatPass = draw.Pass with { State = flatState };
                bakedOps.Add(draw with
                {
                    Pass = flatPass,
                    Geometry = ShaderPreviewGeometry.Plane
                });
            }
            else
            {
                bakedOps.Add(op);
            }
        }

        return prepared with
        {
            Geometry = ShaderPreviewGeometry.Plane,
            Operations = bakedOps,
            AmbientLinear = neutralAmbient,
            Lights = flatLights,
            FlatUvBake = true,
            OutputSizeOverride = clampedSize
        };
    }

    internal static int ChooseBakeResolution(Material material, int maxResolution)
    {
        int cap = Math.Clamp(maxResolution, 128, MaxBakeSize);
        int largest = 0;
        var texEnvs = material.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var texRef = texEnvs[i].Value?.m_Texture;
                if (texRef == null || texRef.IsNull)
                {
                    continue;
                }
                if (texRef.TryGetAssetsFile(out var sf) && sf != null && texRef.TryGet<Texture2D>(out var tex) && tex != null)
                {
                    int dim = Math.Max(tex.m_Width, tex.m_Height);
                    if (dim > largest)
                    {
                        largest = dim;
                    }
                }
            }
        }

        if (largest <= 0)
        {
            return Math.Min(DefaultBakeSize, cap);
        }

        int chosen = largest >= 1024 ? 1024 : (largest >= 512 ? 512 : 256);
        return Math.Clamp(chosen, 256, cap);
    }

    internal static byte[]? EncodeRgbaFrame(ShaderPreviewFrame frame, ImageFormat format)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.RgbaPixels.Length < frame.Width * frame.Height * 4)
        {
            return null;
        }

        var encodedFormat = format switch
        {
            ImageFormat.Jpeg => SKEncodedImageFormat.Jpeg,
            ImageFormat.Webp => SKEncodedImageFormat.Webp,
            ImageFormat.Bmp => SKEncodedImageFormat.Bmp,
            _ => SKEncodedImageFormat.Png
        };

        // Ensure opaque alpha when the shader output has fully zero alpha (common in opaque URP/HDRP shaders
        // whose fragment shader writes roughness/flags or 0 into RT0.a).
        var pixels = frame.RgbaPixels;
        bool hasNonZeroAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 2)
            {
                hasNonZeroAlpha = true;
                break;
            }
        }
        if (!hasNonZeroAlpha)
        {
            pixels = (byte[])pixels.Clone();
            for (int i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }
        }

        using var bitmap = new SKBitmap(frame.Width, frame.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        Marshal.Copy(pixels, 0, bitmap.GetPixels(), frame.Width * frame.Height * 4);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(encodedFormat, format == ImageFormat.Jpeg ? 95 : 100);
        return data?.ToArray();
    }

    internal static string FormatExtension(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => ".jpg",
        ImageFormat.Webp => ".webp",
        ImageFormat.Bmp => ".bmp",
        _ => ".png"
    };

    internal static string SanitizeFileStem(string? name, long pathId)
    {
        string raw = string.IsNullOrWhiteSpace(name) ? $"Material_{pathId}" : name.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == '.' || chars[i] == '/' || chars[i] == '\\')
            {
                chars[i] = '_';
            }
        }
        return new string(chars);
    }

    internal sealed class MaterialShaderBakeSession : IDisposable
    {
        private readonly Action<SerializedFile, CancellationToken> _loadExternalSources;
        private readonly Func<AssetHandle, Object?> _resolveAsset;
        private readonly RenderPipelineKind? _fallbackPipelineHint;
        private readonly int _maxResolution;
        private readonly CancellationToken _token;
        private readonly Dictionary<string, ImportedTexture?> _cache = new(StringComparer.Ordinal);
        private readonly HashSet<string> _failedShaders = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();
        private bool _disposed;

        internal MaterialShaderBakeSession(
            Action<SerializedFile, CancellationToken> loadExternalSources,
            Func<AssetHandle, Object?> resolveAsset,
            RenderPipelineKind? fallbackPipelineHint,
            int maxResolution,
            CancellationToken token)
        {
            _loadExternalSources = loadExternalSources ?? throw new ArgumentNullException(nameof(loadExternalSources));
            _resolveAsset = resolveAsset ?? throw new ArgumentNullException(nameof(resolveAsset));
            _fallbackPipelineHint = fallbackPipelineHint;
            _maxResolution = Math.Clamp(maxResolution, 128, MaxBakeSize);
            _token = token;
        }

        public ImportedTexture? BakeCompositeAlbedo(
            Material material,
            Shader shader,
            ShaderCompositeClassification composite,
            ImageFormat imageFormat)
        {
            if (_disposed || material == null || shader == null || !composite.IsComposite || !composite.CanBakeAlbedoOnGpu)
            {
                return null;
            }

            string matKey = $"{material.assetsFile?.fileName ?? string.Empty}#{material.m_PathID}|{imageFormat}";
            string shaderKey = $"{shader.assetsFile?.fileName ?? string.Empty}#{shader.m_PathID}";

            lock (_gate)
            {
                if (_cache.TryGetValue(matKey, out var cached))
                {
                    return cached;
                }

                if (_failedShaders.Contains(shaderKey))
                {
                    return null;
                }

                try
                {
                    _token.ThrowIfCancellationRequested();
                    var prepared = ShaderPreviewService.Prepare(
                        shader,
                        material,
                        _loadExternalSources,
                        _resolveAsset,
                        _token,
                        fallbackPipelineHint: _fallbackPipelineHint);

                    if (prepared.Operations.Count == 0)
                    {
                        _cache[matKey] = null;
                        return null;
                    }

                    int resolution = ChooseBakeResolution(material, _maxResolution);
                    var bakeScene = PrepareFlatUvBakeScene(prepared, resolution);

                    ShaderPreviewFrame frame;
                    using (var renderer = ShaderPreviewRendererFactory.Default.Create(bakeScene))
                    {
                        frame = renderer.Render(ShaderPreviewCamera.Default, _token);
                    }

                    var encoded = EncodeRgbaFrame(frame, imageFormat);
                    if (encoded == null || encoded.Length == 0)
                    {
                        _cache[matKey] = null;
                        return null;
                    }

                    string stem = SanitizeFileStem(material.m_Name, material.m_PathID);
                    string ext = FormatExtension(imageFormat);
                    string bakedName = $"{stem}_BakedAlbedo{ext}";
                    var result = new ImportedTexture(encoded, bakedName);
                    _cache[matKey] = result;
                    return result;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (NotSupportedException)
                {
                    _failedShaders.Add(shaderKey);
                    _cache[matKey] = null;
                    return null;
                }
                catch (Exception ex)
                {
                    Logger.Debug($"GPU composite albedo bake failed for '{material.m_Name}': {ex.Message}");
                    _cache[matKey] = null;
                    return null;
                }
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                lock (_gate)
                {
                    _cache.Clear();
                    _failedShaders.Clear();
                }
            }
        }
    }
}
