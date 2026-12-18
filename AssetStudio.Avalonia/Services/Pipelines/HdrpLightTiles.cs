using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Matrix = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal readonly struct HdrpLightTiles
{
    // Matches the pixel grid in HdrpDeferredLighting.hlsl.
    internal const int TileSize = 16;
    private const float InvTileSize = 1f / TileSize;

    private readonly int _width;
    private readonly int _height;
    private readonly float _halfWidth;
    private readonly float _halfHeight;
    private readonly int _columns;
    private readonly int _rows;
    private readonly Matrix _viewProjection;
    private readonly Vec3 _clipRadius;
    private readonly float _planeLeftRadius;
    private readonly float _planeRightRadius;
    private readonly float _planeBottomRadius;
    private readonly float _planeTopRadius;
    private readonly float _planeZMinRadius;
    private readonly float _planeZMaxRadius;

    internal HdrpLightTiles(int width, int height, in Matrix viewProjection)
    {
        _width = width;
        _height = height;
        _halfWidth = width * 0.5f;
        _halfHeight = height * 0.5f;
        _columns = (width + TileSize - 1) / TileSize;
        _rows = (height + TileSize - 1) / TileSize;
        _viewProjection = viewProjection;

        var col0 = new Vec3(viewProjection.M11, viewProjection.M21, viewProjection.M31);
        var col1 = new Vec3(viewProjection.M12, viewProjection.M22, viewProjection.M32);
        var col2 = new Vec3(viewProjection.M13, viewProjection.M23, viewProjection.M33);
        var col3 = new Vec3(viewProjection.M14, viewProjection.M24, viewProjection.M34);

        _clipRadius = new(col0.Length(), col1.Length(), col3.Length());
        // Exact D3D11 [0, 1] clip-space frustum half-spaces (valid for both Reversed-Z and Forward-Z):
        // x + w >= 0, w - x >= 0, y + w >= 0, w - y >= 0, z >= 0, w - z >= 0.
        _planeLeftRadius = (col3 + col0).Length();
        _planeRightRadius = (col3 - col0).Length();
        _planeBottomRadius = (col3 + col1).Length();
        _planeTopRadius = (col3 - col1).Length();
        _planeZMinRadius = col2.Length();
        _planeZMaxRadius = (col3 - col2).Length();
    }

    internal readonly record struct Bounds(int Left, int Top, int Right, int Bottom);
    internal int Count => _columns * _rows;
    internal Bounds FullScreen => new(0, 0, _columns - 1, _rows - 1);

    internal static void ComputeLightBoundingSphere(
        int gpuLightType,
        Vec3 posLH,
        Vec3 forwardLH,
        float range,
        float shapeWidth,
        float shapeHeight,
        out Vec3 centerLH,
        out float radius)
    {
        float r = MathF.Max(range, 1e-4f);
        float w = MathF.Max(shapeWidth, 0f);
        float h = MathF.Max(shapeHeight, 0f);
        switch (gpuLightType)
        {
            case HdrpRenderPipelineProvider.HdrpLightTypeBoxSpot:
            {
                float halfZ = 0.5f * r;
                float halfX = 0.5f * w;
                float halfY = 0.5f * h;
                centerLH = posLH + halfZ * forwardLH;
                radius = MathF.Sqrt(halfX * halfX + halfY * halfY + halfZ * halfZ);
                break;
            }
            case HdrpRenderPipelineProvider.HdrpLightTypeTube:
                centerLH = posLH;
                radius = 0.5f * w + r;
                break;
            case HdrpRenderPipelineProvider.HdrpLightTypeRectangle:
            {
                float halfX = r + 0.5f * w;
                float halfY = r + 0.5f * h;
                float halfZ = 0.5f * r;
                centerLH = posLH + halfZ * forwardLH;
                radius = MathF.Sqrt(halfX * halfX + halfY * halfY + halfZ * halfZ);
                break;
            }
            case HdrpRenderPipelineProvider.HdrpLightTypeDisc:
            {
                float halfXY = r + 0.5f * w;
                float halfZ = 0.5f * r;
                centerLH = posLH + halfZ * forwardLH;
                radius = MathF.Sqrt(2f * halfXY * halfXY + halfZ * halfZ);
                break;
            }
            default:
                centerLH = posLH;
                radius = r;
                break;
        }
    }

    internal bool TryProject(Vec3 center, float radius, out Bounds bounds)
    {
        bounds = FullScreen;
        var clip = Vec4.Transform(new Vec4(center, 1f), _viewProjection);

        // Exact sphere vs 6 frustum planes using the already-transformed clip position.
        if (clip.X + clip.W + radius * _planeLeftRadius < 0f ||
            clip.W - clip.X + radius * _planeRightRadius < 0f ||
            clip.Y + clip.W + radius * _planeBottomRadius < 0f ||
            clip.W - clip.Y + radius * _planeTopRadius < 0f ||
            clip.Z + radius * _planeZMinRadius < 0f ||
            clip.W - clip.Z + radius * _planeZMaxRadius < 0f)
        {
            return false;
        }

        var delta = _clipRadius * radius;
        float minW = clip.W - delta.Z;
        float maxW = clip.W + delta.Z;
        if (!(maxW > 0f)) return false;
        if (!(minW > 0f)) return true; // The light sphere crosses the eye plane.

        float invMinW = 1f / minW;
        float invMaxW = 1f / maxW;
        if (!float.IsFinite(invMinW) || !float.IsFinite(invMaxW)) return true;

        // Bound x/w and -y/w over the entire sphere, including off-axis projections.
        if (!TryProjectAxis(clip.X, delta.X, _halfWidth, _width, _columns, invMinW, invMaxW, out int left, out int right) ||
            !TryProjectAxis(-clip.Y, delta.Y, _halfHeight, _height, _rows, invMinW, invMaxW, out int top, out int bottom))
        {
            return false;
        }

        bounds = new(left, top, right, bottom);
        return true;
    }

    private static bool TryProjectAxis(
        float center, float radius, float halfPixels, int pixels, int tiles,
        float invMinW, float invMaxW, out int minTile, out int maxTile)
    {
        float lo = center - radius;
        float hi = center + radius;
        float minPixel = (lo * (lo < 0f ? invMinW : invMaxW) + 1f) * halfPixels;
        float maxPixel = (hi * (hi > 0f ? invMinW : invMaxW) + 1f) * halfPixels;
        if (!float.IsFinite(minPixel) || !float.IsFinite(maxPixel))
        {
            minTile = 0;
            maxTile = tiles - 1;
            return true;
        }
        // Pad by one pixel for clip-space rounding at tile edges.
        if (maxPixel + 1f < 0f || minPixel - 1f >= pixels)
        {
            minTile = 0;
            maxTile = -1;
            return false;
        }
        minTile = (int)Math.Clamp((minPixel - 1f) * InvTileSize, 0f, tiles - 1);
        maxTile = (int)Math.Clamp((maxPixel + 1f) * InvTileSize, 0f, tiles - 1);
        return true;
    }

    internal void Include(Span<uint> words, Bounds bounds, uint bit)
    {
        int spanWidth = bounds.Right - bounds.Left + 1;
        if (spanWidth <= 0) return;

        int rowStart = bounds.Top * _columns + bounds.Left;
        int rowCount = bounds.Bottom - bounds.Top + 1;
        if (spanWidth == _columns)
        {
            BitwiseOr(words.Slice(rowStart, rowCount * _columns), bit);
            return;
        }

        for (int y = 0; y < rowCount; y++, rowStart += _columns)
        {
            BitwiseOr(words.Slice(rowStart, spanWidth), bit);
        }
    }

    private static void BitwiseOr(Span<uint> target, uint bit)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && target.Length >= Vector<uint>.Count)
        {
            var mask = new Vector<uint>(bit);
            var vectors = MemoryMarshal.Cast<uint, Vector<uint>>(target);
            for (int v = 0; v < vectors.Length; v++)
            {
                vectors[v] |= mask;
            }
            i = vectors.Length * Vector<uint>.Count;
        }
        for (; i < target.Length; i++)
        {
            target[i] |= bit;
        }
    }
}
