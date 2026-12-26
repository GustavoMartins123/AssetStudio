#nullable enable
using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia.Services.Viewport;

internal readonly record struct GlSamplerCapabilities(
    bool IsGles,
    bool SupportsAnisotropy,
    float MaxAnisotropy,
    bool SupportsMirrorClampToEdge)
{
    public static GlSamplerCapabilities Default { get; } = new(
        IsGles: false,
        SupportsAnisotropy: false,
        MaxAnisotropy: 1f,
        SupportsMirrorClampToEdge: false);
}

/// <summary>Exclusive owner of base GL texture names. Edited texture views borrow
/// these names and invalidate their cached index tables only when residency changes.</summary>
internal sealed class SceneGlTextureStore
{
    private const TextureParameterName GlTextureMaxAnisotropy = (TextureParameterName)0x84FE;
    private const GetPName GlMaxTextureMaxAnisotropy = (GetPName)0x84FF;
    private const TextureParameterName GlTextureLodBias = (TextureParameterName)0x8501;
    private const TextureWrapMode GlMirrorClampToEdge = (TextureWrapMode)0x8743;

    private struct TextureSlotMetadata
    {
        public int Width;
        public int Height;
        public int MipLevels;
        public PixelInternalFormat Format;
        public long ByteSize;
        public MaterialSamplerSettings AppliedSampler;
        public bool IsAlreadyLinear;
    }

    private readonly record struct SamplerObjectKey(
        int WrapU,
        int WrapV,
        int FilterMode,
        int AnisoLevel,
        int MipBiasBits,
        bool HasMipmaps,
        bool IsGles,
        bool SupportsAnisotropy,
        bool SupportsMirrorClampToEdge);

    private TextureSlotMetadata[]? _metadata;
    private readonly Dictionary<SamplerObjectKey, int> _samplerObjects = new();
    private bool _samplerObjectsUnavailable;
    private long _totalTextureBytes;
    private GlSamplerCapabilities _samplerCaps;
    private bool _samplerCapsInitialized;

    internal int[]? Ids { get; private set; }
    internal bool[]? Alpha { get; private set; }
    internal int Revision { get; private set; }
    internal long TotalTextureBytes => _totalTextureBytes;

    internal void ConfigureCapabilities(bool isGles)
    {
        _samplerCaps = QuerySamplerCapabilities(isGles);
        _samplerCapsInitialized = true;
    }

    internal GlSamplerCapabilities SamplerCapabilities => GetSamplerCapabilities();

    private GlSamplerCapabilities GetSamplerCapabilities()
    {
        if (!_samplerCapsInitialized)
        {
            _samplerCaps = QuerySamplerCapabilities(isGles: false);
            _samplerCapsInitialized = true;
        }
        return _samplerCaps;
    }

    internal static GlSamplerCapabilities QuerySamplerCapabilities(bool isGles)
    {
        bool supportsAniso = false;
        float maxAniso = 1f;
        bool supportsMirrorClamp = false;

        try
        {
            int major = 0;
            int minor = 0;
            try
            {
                major = GL.GetInteger(GetPName.MajorVersion);
                minor = GL.GetInteger(GetPName.MinorVersion);
            }
            catch
            {
            }

            if (!isGles && (major > 4 || (major == 4 && minor >= 4)))
            {
                supportsMirrorClamp = true;
            }
            if (!isGles && (major > 4 || (major == 4 && minor >= 6)))
            {
                supportsAniso = true;
            }

            if (!supportsAniso || !supportsMirrorClamp)
            {
                int extCount = 0;
                try { extCount = GL.GetInteger(GetPName.NumExtensions); } catch { }
                if (extCount > 0)
                {
                    for (int i = 0; i < extCount; i++)
                    {
                        string? ext = GL.GetString(StringNameIndexed.Extensions, i);
                        if (string.IsNullOrEmpty(ext)) continue;
                        if (string.Equals(ext, "GL_EXT_texture_filter_anisotropic", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(ext, "GL_ARB_texture_filter_anisotropic", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsAniso = true;
                        }
                        else if (string.Equals(ext, "GL_ARB_texture_mirror_clamp_to_edge", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(ext, "GL_EXT_texture_mirror_clamp_to_edge", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsMirrorClamp = true;
                        }
                    }
                }
                else
                {
                    string? extensions = null;
                    try { extensions = GL.GetString(StringName.Extensions); } catch { }
                    if (!string.IsNullOrEmpty(extensions))
                    {
                        if (extensions.Contains("GL_EXT_texture_filter_anisotropic", StringComparison.OrdinalIgnoreCase)
                            || extensions.Contains("GL_ARB_texture_filter_anisotropic", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsAniso = true;
                        }
                        if (extensions.Contains("GL_ARB_texture_mirror_clamp_to_edge", StringComparison.OrdinalIgnoreCase)
                            || extensions.Contains("GL_EXT_texture_mirror_clamp_to_edge", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsMirrorClamp = true;
                        }
                    }
                }
            }

            if (supportsAniso)
            {
                GL.GetFloat(GlMaxTextureMaxAnisotropy, out float queriedMax);
                if (float.IsFinite(queriedMax) && queriedMax >= 1f)
                {
                    maxAniso = queriedMax;
                }
                else
                {
                    supportsAniso = false;
                }
            }
        }
        catch
        {
            supportsAniso = false;
            maxAniso = 1f;
            supportsMirrorClamp = false;
        }

        DrainGlErrors();
        return new GlSamplerCapabilities(isGles, supportsAniso, maxAniso, supportsMirrorClamp);
    }

    internal static bool ShouldGenerateMipmaps(MaterialSamplerSettings? sampler)
        => sampler == null || !sampler.HasExplicitSettings || sampler.FilterMode != 0;

    internal static MaterialSamplerSettings NormalizeEffectiveSampler(MaterialSamplerSettings? sampler)
        => sampler != null && sampler.HasExplicitSettings
            ? sampler
            : new MaterialSamplerSettings(
                WrapU: 0,
                WrapV: 0,
                WrapW: 0,
                FilterMode: 2,
                AnisoLevel: 1,
                MipBias: 0f,
                HasExplicitSettings: false);

    internal static bool AreSamplersEqual(MaterialSamplerSettings? a, MaterialSamplerSettings? b)
    {
        var na = NormalizeEffectiveSampler(a);
        var nb = NormalizeEffectiveSampler(b);
        return na.WrapU == nb.WrapU
            && na.WrapV == nb.WrapV
            && na.WrapW == nb.WrapW
            && na.FilterMode == nb.FilterMode
            && na.AnisoLevel == nb.AnisoLevel
            && BitConverter.SingleToInt32Bits(na.MipBias) == BitConverter.SingleToInt32Bits(nb.MipBias)
            && na.HasExplicitSettings == nb.HasExplicitSettings;
    }

    internal static void ApplySamplerSettings(
        MaterialSamplerSettings? sampler,
        GlSamplerCapabilities caps,
        bool hasMipmaps)
    {
        var effective = NormalizeEffectiveSampler(sampler);
        static TextureWrapMode MapWrap(int wrapMode, bool allowMirrorClamp) => wrapMode switch
        {
            1 => TextureWrapMode.ClampToEdge,
            2 => TextureWrapMode.MirroredRepeat,
            3 => allowMirrorClamp ? GlMirrorClampToEdge : TextureWrapMode.ClampToEdge,
            _ => TextureWrapMode.Repeat
        };

        TextureWrapMode wrapS = MapWrap(effective.WrapU, caps.SupportsMirrorClampToEdge);
        TextureWrapMode wrapT = MapWrap(effective.WrapV, caps.SupportsMirrorClampToEdge);

        bool useAniso = caps.SupportsAnisotropy && effective.FilterMode > 0 && effective.AnisoLevel > 1;
        TextureMagFilter magFilter;
        TextureMinFilter minFilter;
        if (effective.FilterMode == 0)
        {
            magFilter = TextureMagFilter.Nearest;
            minFilter = hasMipmaps ? TextureMinFilter.NearestMipmapNearest : TextureMinFilter.Nearest;
        }
        else if (useAniso || effective.FilterMode >= 2)
        {
            magFilter = TextureMagFilter.Linear;
            minFilter = hasMipmaps ? TextureMinFilter.LinearMipmapLinear : TextureMinFilter.Linear;
        }
        else
        {
            magFilter = TextureMagFilter.Linear;
            minFilter = hasMipmaps ? TextureMinFilter.LinearMipmapNearest : TextureMinFilter.Linear;
        }

        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)minFilter);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)magFilter);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)wrapS);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)wrapT);

        if (!caps.IsGles && float.IsFinite(effective.MipBias))
        {
            GL.TexParameter(TextureTarget.Texture2D, GlTextureLodBias, effective.MipBias);
        }

        if (caps.SupportsAnisotropy)
        {
            float targetAniso = useAniso ? Math.Clamp(effective.AnisoLevel, 1f, caps.MaxAnisotropy) : 1f;
            GL.TexParameter(TextureTarget.Texture2D, GlTextureMaxAnisotropy, targetAniso);
        }
    }

    internal bool IsSlotAlreadyLinear(int textureIndex)
    {
        var metadata = _metadata;
        return metadata != null
            && (uint)textureIndex < (uint)metadata.Length
            && metadata[textureIndex].IsAlreadyLinear;
    }

    internal void ResetSamplerObjectsForContextLoss()
    {
        _samplerObjects.Clear();
        _samplerObjectsUnavailable = false;
    }

    internal bool TryBindSlotSamplerObject(
        int textureUnit,
        int textureIndex,
        MaterialSamplerSettings? sampler,
        out int boundSamplerId,
        out bool unboundTexture)
    {
        boundSamplerId = 0;
        unboundTexture = false;

        var ids = Ids;
        var metadata = _metadata;
        if (ids == null || metadata == null || (uint)textureIndex >= (uint)ids.Length)
        {
            return false;
        }

        int texId = ids[textureIndex];
        if (texId == 0)
        {
            return false;
        }

        var effective = NormalizeEffectiveSampler(sampler);
        ref var meta = ref metadata[textureIndex];
        bool needsMipmaps = ShouldGenerateMipmaps(effective) && meta.MipLevels <= 1 && meta.Width > 0 && meta.Height > 0;
        if (needsMipmaps)
        {
            GL.ActiveTexture(TextureUnit.Texture0 + textureUnit);
            GL.BindTexture(TextureTarget.Texture2D, texId);
            GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
            int fullMips = PreviewTextureFormatInfo.ComputeFullMipCount(meta.Width, meta.Height);
            long bpp = meta.Format switch
            {
                PixelInternalFormat.Rgba32f => 16L,
                PixelInternalFormat.Rgba16f => 8L,
                _ => 4L
            };
            long newBytes = EstimateMipChainBytes(meta.Width, meta.Height, fullMips, bpp);
            _totalTextureBytes = Math.Max(0L, SaturatingAdd(_totalTextureBytes - meta.ByteSize, newBytes));
            meta.MipLevels = fullMips;
            meta.ByteSize = newBytes;
            GL.BindTexture(TextureTarget.Texture2D, 0);
            unboundTexture = true;
        }

        if (_samplerObjectsUnavailable)
        {
            return false;
        }

        var caps = GetSamplerCapabilities();
        bool hasMipmaps = meta.MipLevels > 1;
        var key = new SamplerObjectKey(
            effective.WrapU,
            effective.WrapV,
            effective.FilterMode,
            effective.AnisoLevel,
            BitConverter.SingleToInt32Bits(float.IsFinite(effective.MipBias) ? effective.MipBias : 0f),
            hasMipmaps,
            caps.IsGles,
            caps.SupportsAnisotropy,
            caps.SupportsMirrorClampToEdge);

        if (!_samplerObjects.TryGetValue(key, out int samplerObj))
        {
            try
            {
                samplerObj = CreateSamplerObject(effective, caps, hasMipmaps);
                if (samplerObj == 0)
                {
                    _samplerObjectsUnavailable = true;
                    return false;
                }
                _samplerObjects[key] = samplerObj;
            }
            catch
            {
                _samplerObjectsUnavailable = true;
                return false;
            }
        }

        GL.BindSampler(textureUnit, samplerObj);
        boundSamplerId = samplerObj;
        return true;
    }

    private static int CreateSamplerObject(
        MaterialSamplerSettings effective,
        GlSamplerCapabilities caps,
        bool hasMipmaps)
    {
        static TextureWrapMode MapWrap(int wrapMode, bool allowMirrorClamp) => wrapMode switch
        {
            1 => TextureWrapMode.ClampToEdge,
            2 => TextureWrapMode.MirroredRepeat,
            3 => allowMirrorClamp ? GlMirrorClampToEdge : TextureWrapMode.ClampToEdge,
            _ => TextureWrapMode.Repeat
        };

        int samplerObj = GL.GenSampler();
        if (samplerObj == 0)
        {
            return 0;
        }

        try
        {
            TextureWrapMode wrapS = MapWrap(effective.WrapU, caps.SupportsMirrorClampToEdge);
            TextureWrapMode wrapT = MapWrap(effective.WrapV, caps.SupportsMirrorClampToEdge);
            bool useAniso = caps.SupportsAnisotropy && effective.FilterMode > 0 && effective.AnisoLevel > 1;
            TextureMagFilter magFilter;
            TextureMinFilter minFilter;
            if (effective.FilterMode == 0)
            {
                magFilter = TextureMagFilter.Nearest;
                minFilter = hasMipmaps ? TextureMinFilter.NearestMipmapNearest : TextureMinFilter.Nearest;
            }
            else if (useAniso || effective.FilterMode >= 2)
            {
                magFilter = TextureMagFilter.Linear;
                minFilter = hasMipmaps ? TextureMinFilter.LinearMipmapLinear : TextureMinFilter.Linear;
            }
            else
            {
                magFilter = TextureMagFilter.Linear;
                minFilter = hasMipmaps ? TextureMinFilter.LinearMipmapNearest : TextureMinFilter.Linear;
            }

            GL.SamplerParameter(samplerObj, SamplerParameterName.TextureMinFilter, (int)minFilter);
            GL.SamplerParameter(samplerObj, SamplerParameterName.TextureMagFilter, (int)magFilter);
            GL.SamplerParameter(samplerObj, SamplerParameterName.TextureWrapS, (int)wrapS);
            GL.SamplerParameter(samplerObj, SamplerParameterName.TextureWrapT, (int)wrapT);

            if (!caps.IsGles && float.IsFinite(effective.MipBias))
            {
                GL.SamplerParameter(samplerObj, SamplerParameterName.TextureLodBias, effective.MipBias);
            }

            if (caps.SupportsAnisotropy)
            {
                float targetAniso = useAniso ? Math.Clamp(effective.AnisoLevel, 1f, caps.MaxAnisotropy) : 1f;
                GL.SamplerParameter(samplerObj, SamplerParameterName.TextureMaxAnisotropyExt, targetAniso);
            }

            return samplerObj;
        }
        catch
        {
            try { GL.DeleteSampler(samplerObj); } catch { }
            throw;
        }
    }

    internal bool ApplySampler(int textureIndex, MaterialSamplerSettings? sampler)
    {
        var ids = Ids;
        var metadata = _metadata;
        if (ids == null || metadata == null || (uint)textureIndex >= (uint)ids.Length)
        {
            return false;
        }

        int texId = ids[textureIndex];
        if (texId == 0)
        {
            return false;
        }

        var effective = NormalizeEffectiveSampler(sampler);
        ref var meta = ref metadata[textureIndex];
        bool needsMipmaps = ShouldGenerateMipmaps(effective) && meta.MipLevels <= 1 && meta.Width > 0 && meta.Height > 0;
        if (!needsMipmaps && AreSamplersEqual(meta.AppliedSampler, effective))
        {
            return false;
        }

        GL.BindTexture(TextureTarget.Texture2D, texId);
        if (needsMipmaps)
        {
            GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
            int fullMips = PreviewTextureFormatInfo.ComputeFullMipCount(meta.Width, meta.Height);
            long bpp = meta.Format switch
            {
                PixelInternalFormat.Rgba32f => 16L,
                PixelInternalFormat.Rgba16f => 8L,
                _ => 4L
            };
            long newBytes = EstimateMipChainBytes(meta.Width, meta.Height, fullMips, bpp);
            _totalTextureBytes = Math.Max(0L, SaturatingAdd(_totalTextureBytes - meta.ByteSize, newBytes));
            meta.MipLevels = fullMips;
            meta.ByteSize = newBytes;
        }

        ApplySamplerSettings(effective, GetSamplerCapabilities(), meta.MipLevels > 1);
        meta.AppliedSampler = effective;
        GL.BindTexture(TextureTarget.Texture2D, 0);
        return true;
    }

    internal GpuMemoryCategoryBreakdown CaptureMemoryBreakdown() => new(TexturesBytes: _totalTextureBytes);

    internal void EnsureCapacity(int count)
    {
        if (count <= 0 || Ids is { } existing && existing.Length >= count) return;
        var ids = new int[count];
        var alpha = new bool[count];
        var metadata = new TextureSlotMetadata[count];
        if (Ids != null) Array.Copy(Ids, ids, Ids.Length);
        if (Alpha != null) Array.Copy(Alpha, alpha, Alpha.Length);
        if (_metadata != null) Array.Copy(_metadata, metadata, _metadata.Length);
        Ids = ids;
        Alpha = alpha;
        _metadata = metadata;
        Revision++;
    }

    public bool EvictTexture(int textureIndex)
    {
        var ids = Ids;
        var metadata = _metadata;
        if (ids == null || metadata == null || (uint)textureIndex >= (uint)ids.Length)
        {
            return false;
        }

        int texId = ids[textureIndex];
        long previousBytes = metadata[textureIndex].ByteSize;
        if (texId == 0 && previousBytes == 0L)
        {
            return false;
        }

        ids[textureIndex] = 0;
        if (Alpha != null)
        {
            Alpha[textureIndex] = false;
        }
        metadata[textureIndex] = default;
        _totalTextureBytes = Math.Max(0L, _totalTextureBytes - previousBytes);
        Revision++;
        if (texId != 0)
        {
            GL.DeleteTexture(texId);
        }
        return true;
    }

    public bool UpgradeTexture(
        int textureIndex,
        byte[] rgba,
        int width,
        int height,
        bool preserveAlpha,
        bool isSrgb = false,
        MaterialSamplerSettings? sampler = null)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (textureIndex < 0 || width <= 0 || height <= 0)
        {
            return false;
        }

        EnsureCapacity(textureIndex + 1);
        try
        {
            var internalFormat = isSrgb ? PixelInternalFormat.Srgb8Alpha8 : PixelInternalFormat.Rgba8;
            return UploadOrUpgradeSlot(textureIndex, rgba, width, height, preserveAlpha, rejectDowngrade: true, internalFormat, sampler);
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    public bool UpgradeFloatTexture(
        int textureIndex,
        Half[] rgba16,
        int width,
        int height,
        bool preserveAlpha,
        MaterialSamplerSettings? sampler = null)
    {
        ArgumentNullException.ThrowIfNull(rgba16);
        if (textureIndex < 0 || width <= 0 || height <= 0)
        {
            return false;
        }

        EnsureCapacity(textureIndex + 1);
        try
        {
            return UploadOrUpgradeFloatSlot(
                textureIndex,
                rgba16,
                width,
                height,
                preserveAlpha,
                PixelInternalFormat.Rgba16f,
                PixelType.HalfFloat,
                bytesPerPixel: 8L,
                sampler);
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    public bool UpgradeFloatTexture(
        int textureIndex,
        float[] rgba32,
        int width,
        int height,
        bool preserveAlpha,
        MaterialSamplerSettings? sampler = null)
    {
        ArgumentNullException.ThrowIfNull(rgba32);
        if (textureIndex < 0 || width <= 0 || height <= 0)
        {
            return false;
        }

        EnsureCapacity(textureIndex + 1);
        try
        {
            return UploadOrUpgradeFloatSlot(
                textureIndex,
                rgba32,
                width,
                height,
                preserveAlpha,
                PixelInternalFormat.Rgba32f,
                PixelType.Float,
                bytesPerPixel: 16L,
                sampler);
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    internal void Release()
    {
        var ids = Ids;
        Ids = null;
        Alpha = null;
        _metadata = null;
        _totalTextureBytes = 0L;
        if (_samplerObjects.Count > 0)
        {
            foreach (int samplerObj in _samplerObjects.Values)
            {
                if (samplerObj != 0)
                {
                    try { GL.DeleteSampler(samplerObj); } catch { }
                }
            }
            _samplerObjects.Clear();
        }
        _samplerObjectsUnavailable = false;
        if (ids == null) return;
        Revision++;
        foreach (int id in ids)
        {
            if (id != 0)
            {
                try { GL.DeleteTexture(id); } catch { }
            }
        }
    }

    internal void Upload(
        List<PendingScene3DTextureUpload> texBatch,
        int expectedTextureSlots,
        int currentLoadId,
        IReadOnlyList<Scene3DTextureRef>? uniqueTextures = null)
    {
        if (texBatch.Count == 0) return;
        int maxIdx = expectedTextureSlots;
        for (int i = 0; i < texBatch.Count; i++)
        {
            if (texBatch[i].LoadId == currentLoadId && texBatch[i].TextureIndex + 1 > maxIdx)
            {
                maxIdx = texBatch[i].TextureIndex + 1;
            }
        }
        EnsureCapacity(maxIdx);
        if (Ids == null || _metadata == null) return;
        try
        {
            for (int i = 0; i < texBatch.Count; i++)
            {
                var item = texBatch[i];
                if (item.LoadId != currentLoadId || (uint)item.TextureIndex >= (uint)Ids.Length)
                {
                    continue;
                }

                MaterialSamplerSettings? sampler = uniqueTextures != null && (uint)item.TextureIndex < (uint)uniqueTextures.Count
                    ? uniqueTextures[item.TextureIndex].Sampler
                    : null;

                if (item.HighPrecisionTexture is { } hpTex)
                {
                    if (TryConvertHighPrecisionToTopDownFloat(hpTex, out Half[]? halves, out float[]? floats))
                    {
                        if (halves != null)
                        {
                            UpgradeFloatTexture(item.TextureIndex, halves, hpTex.Width, hpTex.Height, item.PreserveAlpha, sampler);
                        }
                        else if (floats != null)
                        {
                            UpgradeFloatTexture(item.TextureIndex, floats, hpTex.Width, hpTex.Height, item.PreserveAlpha, sampler);
                        }
                    }
                    continue;
                }

                if (item.Width <= 0 || item.Height <= 0 || item.Rgba.Length < checked((long)item.Width * item.Height * 4L))
                {
                    continue;
                }

                UploadOrUpgradeSlot(item.TextureIndex, item.Rgba, item.Width, item.Height, item.PreserveAlpha, rejectDowngrade: false, PixelInternalFormat.Rgba8, sampler);
            }
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    internal static bool IsSupportedHighPrecisionFormat(PreviewTextureFormat format) =>
        PreviewTextureFormatInfo.IsUncompressedHighPrecisionFormat(format);

    internal static bool TryConvertHighPrecisionToTopDownFloat(
        ShaderPreviewTexture texture,
        out Half[]? rgba16,
        out float[]? rgba32)
    {
        rgba16 = null;
        rgba32 = null;
        if (texture.Width <= 0 || texture.Height <= 0 || texture.Pixels.Length == 0)
        {
            return false;
        }

        int width = texture.Width;
        int height = texture.Height;
        int pixelCount = checked(width * height);
        ReadOnlySpan<byte> bytes = texture.Pixels;

        switch (texture.Format)
        {
            case PreviewTextureFormat.Rgba32Float:
                if (bytes.Length < checked(pixelCount * 16)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.Slice(0, pixelCount * 16));
                    var dst = new float[checked(pixelCount * 4)];
                    int rowFloats = width * 4;
                    for (int y = 0; y < height; y++)
                    {
                        src.Slice((height - 1 - y) * rowFloats, rowFloats).CopyTo(dst.AsSpan(y * rowFloats, rowFloats));
                    }
                    rgba32 = dst;
                    return true;
                }
            case PreviewTextureFormat.R32Float:
                if (bytes.Length < checked(pixelCount * 4)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.Slice(0, pixelCount * 4));
                    var dst = new float[checked(pixelCount * 4)];
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int o = dstRow + x * 4;
                            dst[o] = src[srcRow + x];
                            dst[o + 3] = 1f;
                        }
                    }
                    rgba32 = dst;
                    return true;
                }
            case PreviewTextureFormat.Rgba16Float:
                if (bytes.Length < checked(pixelCount * 8)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes.Slice(0, pixelCount * 8));
                    var dst = new Half[checked(pixelCount * 4)];
                    int rowHalves = width * 4;
                    for (int y = 0; y < height; y++)
                    {
                        src.Slice((height - 1 - y) * rowHalves, rowHalves).CopyTo(dst.AsSpan(y * rowHalves, rowHalves));
                    }
                    rgba16 = dst;
                    return true;
                }
            case PreviewTextureFormat.Rg16Float:
                if (bytes.Length < checked(pixelCount * 4)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes.Slice(0, pixelCount * 4));
                    var dst = new Half[checked(pixelCount * 4)];
                    Half zero = (Half)0f;
                    Half one = (Half)1f;
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width * 2;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int s = srcRow + x * 2;
                            int o = dstRow + x * 4;
                            dst[o] = src[s];
                            dst[o + 1] = src[s + 1];
                            dst[o + 2] = zero;
                            dst[o + 3] = one;
                        }
                    }
                    rgba16 = dst;
                    return true;
                }
            case PreviewTextureFormat.R16Float:
                if (bytes.Length < checked(pixelCount * 2)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes.Slice(0, pixelCount * 2));
                    var dst = new Half[checked(pixelCount * 4)];
                    Half zero = (Half)0f;
                    Half one = (Half)1f;
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int o = dstRow + x * 4;
                            dst[o] = src[srcRow + x];
                            dst[o + 1] = zero;
                            dst[o + 2] = zero;
                            dst[o + 3] = one;
                        }
                    }
                    rgba16 = dst;
                    return true;
                }
            case PreviewTextureFormat.R16Unorm:
                if (bytes.Length < checked(pixelCount * 2)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(bytes.Slice(0, pixelCount * 2));
                    var dst = new Half[checked(pixelCount * 4)];
                    Half zero = (Half)0f;
                    Half one = (Half)1f;
                    const float inv65535 = 1f / 65535f;
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int o = dstRow + x * 4;
                            dst[o] = (Half)(src[srcRow + x] * inv65535);
                            dst[o + 1] = zero;
                            dst[o + 2] = zero;
                            dst[o + 3] = one;
                        }
                    }
                    rgba16 = dst;
                    return true;
                }
            case PreviewTextureFormat.R11G11B10Float:
                if (bytes.Length < checked(pixelCount * 4)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes.Slice(0, pixelCount * 4));
                    var dst = new Half[checked(pixelCount * 4)];
                    Half one = (Half)1f;
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            uint packed = src[srcRow + x];
                            int o = dstRow + x * 4;
                            dst[o] = (Half)UnpackUnsignedMiniFloat(packed & 0x7FFu, 6);
                            dst[o + 1] = (Half)UnpackUnsignedMiniFloat((packed >> 11) & 0x7FFu, 6);
                            dst[o + 2] = (Half)UnpackUnsignedMiniFloat((packed >> 22) & 0x3FFu, 5);
                            dst[o + 3] = one;
                        }
                    }
                    rgba16 = dst;
                    return true;
                }
            default:
                return false;
        }
    }

    private static float UnpackUnsignedMiniFloat(uint bits, int mantissaBits)
    {
        uint exp = (bits >> mantissaBits) & 0x1Fu;
        uint mant = bits & ((1u << mantissaBits) - 1u);
        if (exp == 0u)
        {
            return mant == 0u ? 0f : mant * MathF.ScaleB(1f, -14 - mantissaBits);
        }
        if (exp == 31u)
        {
            return mant == 0u ? float.PositiveInfinity : float.NaN;
        }
        uint f32Bits = ((exp + 112u) << 23) | (mant << (23 - mantissaBits));
        return BitConverter.UInt32BitsToSingle(f32Bits);
    }

    private bool UploadOrUpgradeSlot(
        int textureIndex,
        byte[] rgba,
        int width,
        int height,
        bool preserveAlpha,
        bool rejectDowngrade,
        PixelInternalFormat internalFormat = PixelInternalFormat.Rgba8,
        MaterialSamplerSettings? sampler = null)
    {
        if (Ids == null || _metadata == null || (uint)textureIndex >= (uint)Ids.Length)
        {
            return false;
        }

        var effectiveSampler = NormalizeEffectiveSampler(sampler);
        bool generateMips = ShouldGenerateMipmaps(effectiveSampler);
        int mipCount = generateMips ? PreviewTextureFormatInfo.ComputeFullMipCount(width, height) : 1;
        long estimatedBytes = EstimateMipChainBytes(width, height, mipCount, bytesPerPixel: 4L);
        int existingId = Ids[textureIndex];
        var existingMeta = _metadata[textureIndex];
        bool isAlreadyLinear = internalFormat == PixelInternalFormat.Srgb8Alpha8;

        if (rejectDowngrade && existingId != 0 && (width < existingMeta.Width || height < existingMeta.Height))
        {
            return false;
        }

        if (existingId != 0
            && existingMeta.Width == width
            && existingMeta.Height == height
            && existingMeta.MipLevels == mipCount
            && existingMeta.Format == internalFormat)
        {
            DrainGlErrors();
            GL.BindTexture(TextureTarget.Texture2D, existingId);
            GL.TexSubImage2D(
                TextureTarget.Texture2D,
                0,
                0,
                0,
                width,
                height,
                PixelFormat.Rgba,
                PixelType.UnsignedByte,
                rgba);
            if (generateMips)
            {
                GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
            }
            CheckGlError("SceneGlTextureStore.Upload.SubImage", estimatedBytes);

            if (!AreSamplersEqual(existingMeta.AppliedSampler, effectiveSampler))
            {
                ApplySamplerSettings(effectiveSampler, GetSamplerCapabilities(), generateMips);
                existingMeta.AppliedSampler = effectiveSampler;
                _metadata[textureIndex] = existingMeta;
            }

            Alpha![textureIndex] = preserveAlpha && MeshPreviewControl.HasTransparentPixels(rgba);
            Revision++;
            return true;
        }

        int texId = 0;
        try
        {
            ExecuteWithGlOomRetry(() =>
            {
                if (texId == 0)
                {
                    texId = GL.GenTexture();
                }
                DrainGlErrors();
                GL.BindTexture(TextureTarget.Texture2D, texId);
                GL.TexImage2D(
                    TextureTarget.Texture2D,
                    0,
                    internalFormat,
                    width,
                    height,
                    0,
                    PixelFormat.Rgba,
                    PixelType.UnsignedByte,
                    rgba);
                if (generateMips)
                {
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                }
                CheckGlError("SceneGlTextureStore.Upload", estimatedBytes);
            });

            ApplySamplerSettings(effectiveSampler, GetSamplerCapabilities(), generateMips);
            bool alpha = preserveAlpha && MeshPreviewControl.HasTransparentPixels(rgba);
            int previous = Ids[textureIndex];
            long previousBytes = existingMeta.ByteSize;
            Ids[textureIndex] = texId;
            Alpha![textureIndex] = alpha;
            _metadata[textureIndex] = new TextureSlotMetadata
            {
                Width = width,
                Height = height,
                MipLevels = mipCount,
                Format = internalFormat,
                ByteSize = estimatedBytes,
                AppliedSampler = effectiveSampler,
                IsAlreadyLinear = isAlreadyLinear
            };
            _totalTextureBytes = Math.Max(0L, SaturatingAdd(_totalTextureBytes - previousBytes, estimatedBytes));
            Revision++;
            texId = 0;
            if (previous != 0) GL.DeleteTexture(previous);
            return true;
        }
        finally
        {
            if (texId != 0) GL.DeleteTexture(texId);
        }
    }

    private bool UploadOrUpgradeFloatSlot<T>(
        int textureIndex,
        T[] pixels,
        int width,
        int height,
        bool preserveAlpha,
        PixelInternalFormat internalFormat,
        PixelType pixelType,
        long bytesPerPixel,
        MaterialSamplerSettings? sampler = null)
        where T : unmanaged
    {
        if (Ids == null || _metadata == null || (uint)textureIndex >= (uint)Ids.Length)
        {
            return false;
        }

        var effectiveSampler = NormalizeEffectiveSampler(sampler);
        bool generateMips = ShouldGenerateMipmaps(effectiveSampler);
        int mipCount = generateMips ? PreviewTextureFormatInfo.ComputeFullMipCount(width, height) : 1;
        long estimatedBytes = EstimateMipChainBytes(width, height, mipCount, bytesPerPixel);
        var existingMeta = _metadata[textureIndex];

        int texId = 0;
        try
        {
            ExecuteWithGlOomRetry(() =>
            {
                if (texId == 0)
                {
                    texId = GL.GenTexture();
                }
                DrainGlErrors();
                GL.BindTexture(TextureTarget.Texture2D, texId);
                GL.TexImage2D(
                    TextureTarget.Texture2D,
                    0,
                    internalFormat,
                    width,
                    height,
                    0,
                    PixelFormat.Rgba,
                    pixelType,
                    pixels);
                if (generateMips)
                {
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                }
                CheckGlError("SceneGlTextureStore.UploadFloat", estimatedBytes);
            });

            ApplySamplerSettings(effectiveSampler, GetSamplerCapabilities(), generateMips);
            int previous = Ids[textureIndex];
            long previousBytes = existingMeta.ByteSize;
            Ids[textureIndex] = texId;
            Alpha![textureIndex] = preserveAlpha;
            _metadata[textureIndex] = new TextureSlotMetadata
            {
                Width = width,
                Height = height,
                MipLevels = mipCount,
                Format = internalFormat,
                ByteSize = estimatedBytes,
                AppliedSampler = effectiveSampler,
                IsAlreadyLinear = true
            };
            _totalTextureBytes = Math.Max(0L, SaturatingAdd(_totalTextureBytes - previousBytes, estimatedBytes));
            Revision++;
            texId = 0;
            if (previous != 0) GL.DeleteTexture(previous);
            return true;
        }
        finally
        {
            if (texId != 0) GL.DeleteTexture(texId);
        }
    }

    private static long EstimateMipChainBytes(int width, int height, int mipLevels, long bytesPerPixel)
    {
        long total = 0L;
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        for (int mip = 0; mip < mipLevels; mip++)
        {
            total = SaturatingAdd(total, (long)w * h * bytesPerPixel);
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
        }
        return total;
    }

    private static long SaturatingAdd(long a, long b)
    {
        if (b <= 0L) return a;
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    private static void ExecuteWithGlOomRetry(Action action)
    {
        try
        {
            action();
        }
        catch (GpuMemoryAllocationException ex) when (ex.FailureKind == GpuAllocationFailureKind.OutOfDeviceMemory && !ex.RecoveryAttempted)
        {
            GL.Finish();
            DrainGlErrors();
            try
            {
                action();
            }
            catch (GpuMemoryAllocationException retryEx)
            {
                throw new GpuMemoryAllocationException(
                    retryEx.Message,
                    retryEx.FailureKind,
                    retryEx.BackendName,
                    requestedBytes: retryEx.RequestedBytes,
                    nativeErrorCode: retryEx.NativeErrorCode,
                    recoveryAttempted: true,
                    innerException: retryEx);
            }
        }
    }

    private static void DrainGlErrors()
    {
        for (int i = 0; i < 32 && GL.GetError() != ErrorCode.NoError; i++)
        {
        }
    }

    private static void CheckGlError(string operation, long requestedBytes = 0L)
    {
        ErrorCode firstError = ErrorCode.NoError;
        bool sawOom = false;
        for (int i = 0; i < 32; i++)
        {
            ErrorCode err = GL.GetError();
            if (err == ErrorCode.NoError)
            {
                break;
            }
            if (err == ErrorCode.OutOfMemory)
            {
                sawOom = true;
            }
            else if (firstError == ErrorCode.NoError)
            {
                firstError = err;
            }
        }

        if (sawOom)
        {
            throw new GpuMemoryAllocationException(
                $"OpenGL out of memory during {operation}.",
                GpuAllocationFailureKind.OutOfDeviceMemory,
                "OpenGL",
                requestedBytes: requestedBytes,
                nativeErrorCode: (int)ErrorCode.OutOfMemory);
        }
        if (firstError != ErrorCode.NoError)
        {
            throw new InvalidOperationException($"OpenGL error {firstError} during {operation}.");
        }
    }
}
