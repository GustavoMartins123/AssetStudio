#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;

/// <summary>
/// Fast CPU software Hi-Z occlusion culler + distant small-feature culler for large 3D scenes.
/// Stores inverse-W (<c>1 / clip.w</c>) reverse-Z depth in a lightweight software buffer and a
/// conservative min-pyramid so depth precision stays uniform from near plane to kilometers away,
/// and silhouette/doorway edges never suffer false culling.
/// </summary>
public sealed class Scene3DOcclusionCuller
{
    public const int DefaultWidth = 160;
    public const int DefaultHeight = 90;
    public const int DefaultTriangleBudget = 12_000;
    public const int DefaultMaxOccluders = 96;
    public const int DefaultMaxTrianglesPerOccluder = 6_144;
    public const float DefaultSmallFeaturePixelThreshold = 1.5f;
    public const float DefaultRelativeDepthBias = 0.002f;

    private const byte OutLeft = 1;
    private const byte OutRight = 2;
    private const byte OutBottom = 4;
    private const byte OutTop = 8;
    private const byte OutNear = 16;
    private const byte OutFar = 32;

    private readonly struct OccluderCandidate
    {
        public OccluderCandidate(int candidateIndex, int meshIndex, int triangleCount, float score)
        {
            CandidateIndex = candidateIndex;
            MeshIndex = meshIndex;
            TriangleCount = triangleCount;
            Score = score;
        }

        public int CandidateIndex { get; }
        public int MeshIndex { get; }
        public int TriangleCount { get; }
        public float Score { get; }
    }

    private readonly float[][] _mipBuffers;
    private readonly int[] _mipWidths;
    private readonly int[] _mipHeights;
    private readonly int _mipCount;

    private Matrix4x4 _viewProj;
    private System.Numerics.Vector3 _cameraPos;
    private float _nearPlane = 0.1f;
    private float _viewportWidth = 1280f;
    private float _viewportHeight = 720f;
    private float _relativeDepthBias = DefaultRelativeDepthBias;

    private System.Numerics.Vector4[] _clipVertsScratch = Array.Empty<System.Numerics.Vector4>();
    private byte[] _clipOutcodesScratch = Array.Empty<byte>();
    private OccluderCandidate[] _candidateHeap = new OccluderCandidate[DefaultMaxOccluders];
    private int[] _occluderItemStamps = Array.Empty<int>();
    private HashSet<int>? _occluderItemFallback;
    private int _frameStamp;
    private int[] _drawnItemStamps = Array.Empty<int>();
    private HashSet<int>? _drawnItemFallback;
    private int _drawnStamp;

    public Scene3DOcclusionCuller(int width = DefaultWidth, int height = DefaultHeight)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);

        var widths = new List<int>(10);
        var heights = new List<int>(10);
        int w = Width;
        int h = Height;
        while (true)
        {
            widths.Add(w);
            heights.Add(h);
            if (w == 1 && h == 1) break;
            w = Math.Max(1, (w + 1) >> 1);
            h = Math.Max(1, (h + 1) >> 1);
        }

        _mipCount = widths.Count;
        _mipWidths = widths.ToArray();
        _mipHeights = heights.ToArray();
        _mipBuffers = new float[_mipCount][];
        for (int m = 0; m < _mipCount; m++)
        {
            _mipBuffers[m] = new float[_mipWidths[m] * _mipHeights[m]];
        }
    }

    public int Width { get; }
    public int Height { get; }
    public int MipCount => _mipCount;
    public int RasterizedTriangleCount { get; private set; }
    public int RasterizedOccluderCount { get; private set; }
    public bool HasOccluders => RasterizedTriangleCount > 0;
    public float SmallFeaturePixelThreshold { get; set; } = DefaultSmallFeaturePixelThreshold;

    public static bool IsEligibleOccluder(Scene3DRenderItem item, bool[]? textureHasAlpha = null)
    {
        if (item == null
            || item.AlphaMode != 0
            || item.PreserveAlpha
            || item.IsCollider
            || item.IsShadowsOnly
            || !item.IsActive
            || item.Tint.W < 0.99f)
        {
            return false;
        }

        if (textureHasAlpha != null
            && (uint)item.TextureIndex < (uint)textureHasAlpha.Length
            && textureHasAlpha[item.TextureIndex])
        {
            return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeUpper3x3Determinant(in Matrix4x4 m)
    {
        return m.M11 * (m.M22 * m.M33 - m.M23 * m.M32)
             - m.M12 * (m.M21 * m.M33 - m.M23 * m.M31)
             + m.M13 * (m.M21 * m.M32 - m.M22 * m.M31);
    }

    public void BeginFrame(
        in Matrix4x4 viewProj,
        System.Numerics.Vector3 cameraPos,
        float nearPlane,
        float viewportWidth,
        float viewportHeight,
        float relativeDepthBias = DefaultRelativeDepthBias)
    {
        _viewProj = viewProj;
        _cameraPos = cameraPos;
        _nearPlane = MathF.Max(0.01f, nearPlane);
        _viewportWidth = MathF.Max(1f, viewportWidth);
        _viewportHeight = MathF.Max(1f, viewportHeight);
        _relativeDepthBias = Math.Clamp(relativeDepthBias, 0f, 0.05f);

        Array.Clear(_mipBuffers[0], 0, _mipBuffers[0].Length);
        RasterizedTriangleCount = 0;
        RasterizedOccluderCount = 0;

        _frameStamp++;
        if (_frameStamp == int.MaxValue)
        {
            Array.Clear(_occluderItemStamps, 0, _occluderItemStamps.Length);
            _frameStamp = 1;
        }
        _occluderItemFallback?.Clear();
    }

    public int ComputeRecommendedTriangleBudget()
    {
        double areaScale = Math.Max(1.0, (Width * (double)Height) / (DefaultWidth * (double)DefaultHeight));
        return (int)Math.Min(int.MaxValue / 2, Math.Ceiling(DefaultTriangleBudget * areaScale));
    }

    public int ComputeRecommendedMaxOccluders()
    {
        double areaScale = Math.Max(1.0, (Width * (double)Height) / (DefaultWidth * (double)DefaultHeight));
        return (int)Math.Min(int.MaxValue / 2, Math.Ceiling(DefaultMaxOccluders * areaScale));
    }

    public int ComputeRecommendedMaxTrianglesPerOccluder(int triangleBudget)
    {
        if (triangleBudget <= 0)
        {
            return 0;
        }
        return Math.Max(DefaultMaxTrianglesPerOccluder, triangleBudget >> 1);
    }

    /// <summary>
    /// Selects top-N nearest large solid opaque meshes up to <paramref name="triangleBudget"/>,
    /// rasterizes them into the software depth buffer, and builds the Hi-Z pyramid.
    /// Pass <c>-1</c> for any budget argument to derive soft defaults from the Hi-Z buffer size.
    /// </summary>
    public void RasterizeOccluders(
        IReadOnlyList<Scene3DRenderItem> candidates,
        IReadOnlyList<Scene3DOccluderMesh?> occluderMeshes,
        bool[]? textureHasAlpha = null,
        int triangleBudget = -1,
        int maxOccluders = -1,
        int maxTrianglesPerOccluder = -1,
        IReadOnlySet<int>? drawnItems = null)
    {
        if (candidates == null || candidates.Count == 0 || occluderMeshes == null || occluderMeshes.Count == 0)
        {
            return;
        }

        int effectiveTriangleBudget = triangleBudget < 0 ? ComputeRecommendedTriangleBudget() : triangleBudget;
        int effectiveMaxOccluders = maxOccluders < 0 ? ComputeRecommendedMaxOccluders() : maxOccluders;
        int effectiveMaxTrisPerOccluder = maxTrianglesPerOccluder < 0
            ? ComputeRecommendedMaxTrianglesPerOccluder(effectiveTriangleBudget)
            : maxTrianglesPerOccluder;

        if (effectiveTriangleBudget <= 0 || effectiveMaxOccluders <= 0 || effectiveMaxTrisPerOccluder <= 0)
        {
            return;
        }

        bool hasDrawnFilter = false;
        bool hasDrawnFallback = false;
        int drawnStamp = 0;
        if (drawnItems != null)
        {
            if (drawnItems.Count == 0)
            {
                return;
            }
            hasDrawnFilter = true;
            drawnStamp = PopulateDrawnItemLookup(drawnItems, candidates.Count, out hasDrawnFallback);
        }

        if (_candidateHeap.Length < effectiveMaxOccluders)
        {
            _candidateHeap = new OccluderCandidate[effectiveMaxOccluders];
        }

        int heapCount = 0;
        int meshCount = occluderMeshes.Count;
        var camPos = _cameraPos;

        for (int i = 0; i < candidates.Count; i++)
        {
            var item = candidates[i];
            if (!IsEligibleOccluder(item, textureHasAlpha))
            {
                continue;
            }
            if (hasDrawnFilter && !IsItemDrawn(item.Index, drawnStamp, hasDrawnFallback))
            {
                continue;
            }

            int meshIdx = item.MeshIndex;
            if ((uint)meshIdx >= (uint)meshCount)
            {
                continue;
            }

            var occMesh = occluderMeshes[meshIdx];
            if (occMesh == null || !occMesh.IsValid)
            {
                continue;
            }

            int triCount = occMesh.TriangleCount;
            if (triCount <= 0 || triCount > effectiveMaxTrisPerOccluder)
            {
                continue;
            }

            var ext = item.WorldMax - item.WorldMin;
            float dx = MathF.Max(0f, ext.X);
            float dy = MathF.Max(0f, ext.Y);
            float dz = MathF.Max(0f, ext.Z);
            // Half surface area works reliably for both flat walls and volumetric buildings/props
            float faceArea = dx * dy + dy * dz + dz * dx;
            if (faceArea < 0.05f)
            {
                continue;
            }

            var closest = System.Numerics.Vector3.Clamp(camPos, item.WorldMin, item.WorldMax);
            float distSq = System.Numerics.Vector3.DistanceSquared(camPos, closest);
            float effDistSq = MathF.Max(0.25f, distSq);
            float score = faceArea / effDistSq;
            if (score < 0.015f)
            {
                continue;
            }

            if (heapCount < effectiveMaxOccluders)
            {
                HeapPush(_candidateHeap, ref heapCount, new OccluderCandidate(i, meshIdx, triCount, score));
            }
            else if (score > _candidateHeap[0].Score)
            {
                _candidateHeap[0] = new OccluderCandidate(i, meshIdx, triCount, score);
                HeapSiftDown(_candidateHeap, heapCount, 0);
            }
        }

        if (heapCount == 0)
        {
            return;
        }

        // Sort selected top-K candidates descending by projected screen-area score
        Array.Sort(_candidateHeap, 0, heapCount, CandidateScoreDescendingComparer.Instance);

        int remainingBudget = effectiveTriangleBudget;
        for (int k = 0; k < heapCount && remainingBudget > 0; k++)
        {
            var cand = _candidateHeap[k];
            if (cand.TriangleCount > remainingBudget && RasterizedOccluderCount > 0)
            {
                continue;
            }
            if (cand.TriangleCount > effectiveTriangleBudget)
            {
                continue;
            }

            var item = candidates[cand.CandidateIndex];
            var occMesh = occluderMeshes[cand.MeshIndex]!;
            RasterizeMesh(occMesh, item.WorldMatrix, item.Index);
            remainingBudget -= cand.TriangleCount;
        }

        if (RasterizedTriangleCount > 0)
        {
            BuildHiZPyramid();
        }
    }

    public void RasterizeMesh(Scene3DOccluderMesh mesh, in Matrix4x4 worldMatrix, int itemIndex = -1)
    {
        if (mesh == null || !mesh.IsValid)
        {
            return;
        }

        int vCount = mesh.VertexCount;
        if (_clipVertsScratch.Length < vCount)
        {
            int newSize = Math.Max(vCount, Math.Max(256, _clipVertsScratch.Length * 2));
            _clipVertsScratch = new System.Numerics.Vector4[newSize];
            _clipOutcodesScratch = new byte[newSize];
        }

        var mvp = worldMatrix * _viewProj;
        bool flipWinding = ComputeUpper3x3Determinant(worldMatrix) < 0f;
        var positions = mesh.Positions;
        var clipVerts = _clipVertsScratch;
        var outcodes = _clipOutcodesScratch;

        float m11 = mvp.M11, m12 = mvp.M12, m13 = mvp.M13, m14 = mvp.M14;
        float m21 = mvp.M21, m22 = mvp.M22, m23 = mvp.M23, m24 = mvp.M24;
        float m31 = mvp.M31, m32 = mvp.M32, m33 = mvp.M33, m34 = mvp.M34;
        float m41 = mvp.M41, m42 = mvp.M42, m43 = mvp.M43, m44 = mvp.M44;

        for (int v = 0; v < vCount; v++)
        {
            int po = v * 3;
            float x = positions[po];
            float y = positions[po + 1];
            float z = positions[po + 2];

            float cx = x * m11 + y * m21 + z * m31 + m41;
            float cy = x * m12 + y * m22 + z * m32 + m42;
            float cz = x * m13 + y * m23 + z * m33 + m43;
            float cw = x * m14 + y * m24 + z * m34 + m44;

            clipVerts[v] = new System.Numerics.Vector4(cx, cy, cz, cw);

            byte code = 0;
            if (cx < -cw) code |= OutLeft;
            if (cx > cw) code |= OutRight;
            if (cy < -cw) code |= OutBottom;
            if (cy > cw) code |= OutTop;
            if (cz < -cw || cw <= 1e-6f) code |= OutNear;
            if (cz > cw) code |= OutFar;
            outcodes[v] = code;
        }

        var indices = mesh.Indices;
        int triLimit = (indices.Length / 3) * 3;
        int rasterizedThisMesh = 0;

        for (int i = 0; i < triLimit; i += 3)
        {
            int i0 = indices[i];
            int i1 = indices[i + 1];
            int i2 = indices[i + 2];

            byte o0 = outcodes[i0];
            byte o1 = outcodes[i1];
            byte o2 = outcodes[i2];

            if ((o0 & o1 & o2) != 0)
            {
                continue;
            }

            var c0 = clipVerts[i0];
            var c1 = clipVerts[i1];
            var c2 = clipVerts[i2];
            if (flipWinding)
            {
                (c1, c2) = (c2, c1);
                (o1, o2) = (o2, o1);
            }

            if (((o0 | o1 | o2) & OutNear) == 0)
            {
                RasterizeClippedTriangle(c0, c1, c2);
            }
            else
            {
                ClipNearAndRasterize(c0, c1, c2);
            }

            rasterizedThisMesh++;
        }

        if (rasterizedThisMesh > 0)
        {
            RasterizedTriangleCount += rasterizedThisMesh;
            RasterizedOccluderCount++;
            if (itemIndex >= 0)
            {
                MarkItemAsOccluder(itemIndex);
            }
        }
    }

    public void BuildHiZPyramid()
    {
        for (int m = 1; m < _mipCount; m++)
        {
            var src = _mipBuffers[m - 1];
            var dst = _mipBuffers[m];
            int prevW = _mipWidths[m - 1];
            int prevH = _mipHeights[m - 1];
            int curW = _mipWidths[m];
            int curH = _mipHeights[m];

            for (int y = 0; y < curH; y++)
            {
                int sy0 = y << 1;
                int sy1 = sy0 + 1 < prevH ? sy0 + 1 : sy0;
                int row0 = sy0 * prevW;
                int row1 = sy1 * prevW;
                int dstRow = y * curW;

                for (int x = 0; x < curW; x++)
                {
                    int sx0 = x << 1;
                    int sx1 = sx0 + 1 < prevW ? sx0 + 1 : sx0;

                    float z00 = src[row0 + sx0];
                    float z10 = src[row0 + sx1];
                    float z01 = src[row1 + sx0];
                    float z11 = src[row1 + sx1];

                    float min0 = z00 < z10 ? z00 : z10;
                    float min1 = z01 < z11 ? z01 : z11;
                    dst[dstRow + x] = min0 < min1 ? min0 : min1;
                }
            }
        }
    }

    public bool IsOccluded(Scene3DRenderItem item, bool enableSmallFeatureCulling = true)
    {
        if (item == null)
        {
            return false;
        }

        // Occluders rasterized into this frame's Z-buffer must never self-occlude
        if (item.Index >= 0 && (uint)item.Index < (uint)_occluderItemStamps.Length && _occluderItemStamps[item.Index] == _frameStamp)
        {
            return false;
        }
        if (_occluderItemFallback != null && _occluderItemFallback.Count > 0 && _occluderItemFallback.Contains(item.Index))
        {
            return false;
        }

        return IsAabbOccluded(item.WorldMin, item.WorldMax, enableSmallFeatureCulling);
    }

    public bool IsAabbOccluded(
        System.Numerics.Vector3 worldMin,
        System.Numerics.Vector3 worldMax,
        bool enableSmallFeatureCulling = true)
    {
        if (!HasOccluders && !enableSmallFeatureCulling)
        {
            return false;
        }

        // Never cull objects whose AABB encloses or touches the camera near neighborhood
        float nearPad = MathF.Max(_nearPlane * 1.5f, 0.25f);
        var cam = _cameraPos;
        if (cam.X >= worldMin.X - nearPad && cam.X <= worldMax.X + nearPad
            && cam.Y >= worldMin.Y - nearPad && cam.Y <= worldMax.Y + nearPad
            && cam.Z >= worldMin.Z - nearPad && cam.Z <= worldMax.Z + nearPad)
        {
            return false;
        }

        // Factored 8-corner clip-space projection (1 mat4-vec4 + 3 scaled basis vectors + 7 adds)
        var vp = _viewProj;
        var c000 = new System.Numerics.Vector4(
            worldMin.X * vp.M11 + worldMin.Y * vp.M21 + worldMin.Z * vp.M31 + vp.M41,
            worldMin.X * vp.M12 + worldMin.Y * vp.M22 + worldMin.Z * vp.M32 + vp.M42,
            worldMin.X * vp.M13 + worldMin.Y * vp.M23 + worldMin.Z * vp.M33 + vp.M43,
            worldMin.X * vp.M14 + worldMin.Y * vp.M24 + worldMin.Z * vp.M34 + vp.M44);

        float sx = worldMax.X - worldMin.X;
        float sy = worldMax.Y - worldMin.Y;
        float sz = worldMax.Z - worldMin.Z;
        var dx = new System.Numerics.Vector4(vp.M11 * sx, vp.M12 * sx, vp.M13 * sx, vp.M14 * sx);
        var dy = new System.Numerics.Vector4(vp.M21 * sy, vp.M22 * sy, vp.M23 * sy, vp.M24 * sy);
        var dz = new System.Numerics.Vector4(vp.M31 * sz, vp.M32 * sz, vp.M33 * sz, vp.M34 * sz);

        var c100 = c000 + dx;
        var c010 = c000 + dy;
        var c110 = c100 + dy;
        var c001 = c000 + dz;
        var c101 = c100 + dz;
        var c011 = c010 + dz;
        var c111 = c110 + dz;

        // Conservative near-plane guard: any corner touching/crossing the near plane -> NEVER cull
        if (c000.W <= 1e-4f || c000.Z + c000.W <= 0f
            || c100.W <= 1e-4f || c100.Z + c100.W <= 0f
            || c010.W <= 1e-4f || c010.Z + c010.W <= 0f
            || c110.W <= 1e-4f || c110.Z + c110.W <= 0f
            || c001.W <= 1e-4f || c001.Z + c001.W <= 0f
            || c101.W <= 1e-4f || c101.Z + c101.W <= 0f
            || c011.W <= 1e-4f || c011.Z + c011.W <= 0f
            || c111.W <= 1e-4f || c111.Z + c111.W <= 0f)
        {
            return false;
        }

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        float maxInvW = 0f;

        AccumulateProjectedCorner(c000, ref minX, ref maxX, ref minY, ref maxY, ref maxInvW);
        AccumulateProjectedCorner(c100, ref minX, ref maxX, ref minY, ref maxY, ref maxInvW);
        AccumulateProjectedCorner(c010, ref minX, ref maxX, ref minY, ref maxY, ref maxInvW);
        AccumulateProjectedCorner(c110, ref minX, ref maxX, ref minY, ref maxY, ref maxInvW);
        AccumulateProjectedCorner(c001, ref minX, ref maxX, ref minY, ref maxY, ref maxInvW);
        AccumulateProjectedCorner(c101, ref minX, ref maxX, ref minY, ref maxY, ref maxInvW);
        AccumulateProjectedCorner(c011, ref minX, ref maxX, ref minY, ref maxY, ref maxInvW);
        AccumulateProjectedCorner(c111, ref minX, ref maxX, ref minY, ref maxY, ref maxInvW);

        // If completely outside viewport NDC, leave visibility decision to Frustum Culling
        if (maxX < -1f || minX > 1f || maxY < -1f || minY > 1f)
        {
            return false;
        }

        // Screen-space small-feature culling for distant sub-pixel clutter
        if (enableSmallFeatureCulling && _viewportWidth > 16f && _viewportHeight > 16f && SmallFeaturePixelThreshold > 0f)
        {
            float pxW = (maxX - minX) * 0.5f * _viewportWidth;
            float pxH = (maxY - minY) * 0.5f * _viewportHeight;
            if (pxW < SmallFeaturePixelThreshold && pxH < SmallFeaturePixelThreshold)
            {
                var closest = System.Numerics.Vector3.Clamp(cam, worldMin, worldMax);
                if (System.Numerics.Vector3.DistanceSquared(cam, closest) > 9f)
                {
                    return true;
                }
            }
        }

        if (!HasOccluders)
        {
            return false;
        }

        // Conservative Hi-Z query (expand screen rect by 1 low-res pixel on all sides so doorways/edges stay 100% safe)
        float clampedMinX = minX < -1f ? -1f : minX;
        float clampedMaxX = maxX > 1f ? 1f : maxX;
        float clampedMinY = minY < -1f ? -1f : minY;
        float clampedMaxY = maxY > 1f ? 1f : maxY;

        int x0 = (int)MathF.Floor((clampedMinX * 0.5f + 0.5f) * Width) - 1;
        int x1 = (int)MathF.Floor((clampedMaxX * 0.5f + 0.5f) * Width) + 1;
        int y0 = (int)MathF.Floor((clampedMinY * 0.5f + 0.5f) * Height) - 1;
        int y1 = (int)MathF.Floor((clampedMaxY * 0.5f + 0.5f) * Height) + 1;

        if (x0 < 0) x0 = 0;
        if (y0 < 0) y0 = 0;
        if (x1 >= Width) x1 = Width - 1;
        if (y1 >= Height) y1 = Height - 1;

        float hiZMinInvW = SampleHiZMinInvW(x0, y0, x1, y1);
        return maxInvW < hiZMinInvW * (1f - _relativeDepthBias);
    }

    internal float SampleDepthBufferForTests(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return 0f;
        return _mipBuffers[0][y * Width + x];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleHiZMinInvW(int x0, int y0, int x1, int y1)
    {
        // Choose finest mip level where covered span is at most 4x4 texels (tight near wall edges, still O(1))
        int mip = 0;
        int tx0 = x0, tx1 = x1, ty0 = y0, ty1 = y1;
        while (mip + 1 < _mipCount && (tx1 - tx0 > 3 || ty1 - ty0 > 3))
        {
            mip++;
            tx0 >>= 1;
            tx1 >>= 1;
            ty0 >>= 1;
            ty1 >>= 1;
        }

        var buf = _mipBuffers[mip];
        int w = _mipWidths[mip];
        float minInvW = float.PositiveInfinity;
        for (int ty = ty0; ty <= ty1; ty++)
        {
            int row = ty * w;
            for (int tx = tx0; tx <= tx1; tx++)
            {
                float v = buf[row + tx];
                if (v < minInvW)
                {
                    minInvW = v;
                    if (minInvW <= 0f)
                    {
                        return 0f; // Fast early-out: unoccluded sky pixel found in footprint!
                    }
                }
            }
        }

        return minInvW;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateProjectedCorner(
        in System.Numerics.Vector4 c,
        ref float minX,
        ref float maxX,
        ref float minY,
        ref float maxY,
        ref float maxInvW)
    {
        float invW = 1f / c.W;
        float nx = c.X * invW;
        float ny = c.Y * invW;
        if (nx < minX) minX = nx;
        if (nx > maxX) maxX = nx;
        if (ny < minY) minY = ny;
        if (ny > maxY) maxY = ny;
        if (invW > maxInvW) maxInvW = invW;
    }

    private void ClipNearAndRasterize(
        in System.Numerics.Vector4 c0,
        in System.Numerics.Vector4 c1,
        in System.Numerics.Vector4 c2)
    {
        // Near plane in OpenGL clip space: d = z + w >= 0 (guarantees w >= near > 0)
        float d0 = c0.Z + c0.W;
        float d1 = c1.Z + c1.W;
        float d2 = c2.Z + c2.W;

        bool in0 = d0 >= 0f && c0.W > 1e-6f;
        bool in1 = d1 >= 0f && c1.W > 1e-6f;
        bool in2 = d2 >= 0f && c2.W > 1e-6f;

        int insideCount = (in0 ? 1 : 0) + (in1 ? 1 : 0) + (in2 ? 1 : 0);
        if (insideCount == 0)
        {
            return;
        }

        if (insideCount == 3)
        {
            RasterizeClippedTriangle(c0, c1, c2);
            return;
        }

        if (insideCount == 1)
        {
            if (in0)
            {
                RasterizeClippedTriangle(c0, IntersectNear(c0, c1, d0, d1), IntersectNear(c0, c2, d0, d2));
            }
            else if (in1)
            {
                RasterizeClippedTriangle(c1, IntersectNear(c1, c2, d1, d2), IntersectNear(c1, c0, d1, d0));
            }
            else
            {
                RasterizeClippedTriangle(c2, IntersectNear(c2, c0, d2, d0), IntersectNear(c2, c1, d2, d1));
            }
            return;
        }

        // insideCount == 2: cyclically order (a, b) inside and (c) outside to preserve CCW winding
        if (!in2)
        {
            var pAC = IntersectNear(c0, c2, d0, d2);
            var pBC = IntersectNear(c1, c2, d1, d2);
            RasterizeClippedTriangle(c0, c1, pBC);
            RasterizeClippedTriangle(c0, pBC, pAC);
        }
        else if (!in0)
        {
            var pAC = IntersectNear(c1, c0, d1, d0);
            var pBC = IntersectNear(c2, c0, d2, d0);
            RasterizeClippedTriangle(c1, c2, pBC);
            RasterizeClippedTriangle(c1, pBC, pAC);
        }
        else
        {
            var pAC = IntersectNear(c2, c1, d2, d1);
            var pBC = IntersectNear(c0, c1, d0, d1);
            RasterizeClippedTriangle(c2, c0, pBC);
            RasterizeClippedTriangle(c2, pBC, pAC);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static System.Numerics.Vector4 IntersectNear(
        in System.Numerics.Vector4 a,
        in System.Numerics.Vector4 b,
        float da,
        float db)
    {
        float denom = da - db;
        float t = MathF.Abs(denom) > 1e-8f ? Math.Clamp(da / denom, 0f, 1f) : 0f;
        return System.Numerics.Vector4.Lerp(a, b, t);
    }

    private void RasterizeClippedTriangle(
        in System.Numerics.Vector4 c0,
        in System.Numerics.Vector4 c1,
        in System.Numerics.Vector4 c2)
    {
        if (c0.W <= 1e-6f || c1.W <= 1e-6f || c2.W <= 1e-6f)
        {
            return;
        }

        float invW0 = 1f / c0.W;
        float invW1 = 1f / c1.W;
        float invW2 = 1f / c2.W;

        float halfW = Width * 0.5f;
        float halfH = Height * 0.5f;

        float sx0 = (c0.X * invW0 + 1f) * halfW;
        float sy0 = (c0.Y * invW0 + 1f) * halfH;
        float sx1 = (c1.X * invW1 + 1f) * halfW;
        float sy1 = (c1.Y * invW1 + 1f) * halfH;
        float sx2 = (c2.X * invW2 + 1f) * halfW;
        float sy2 = (c2.Y * invW2 + 1f) * halfH;

        // Back-face cull matching OpenGL CCW front-face convention
        float area = (sx1 - sx0) * (sy2 - sy0) - (sy1 - sy0) * (sx2 - sx0);
        if (area <= 1e-4f)
        {
            return;
        }

        float fMinX = MathF.Min(sx0, MathF.Min(sx1, sx2));
        float fMaxX = MathF.Max(sx0, MathF.Max(sx1, sx2));
        float fMinY = MathF.Min(sy0, MathF.Min(sy1, sy2));
        float fMaxY = MathF.Max(sy0, MathF.Max(sy1, sy2));

        int minX = (int)MathF.Ceiling(fMinX - 0.5f);
        int maxX = (int)MathF.Floor(fMaxX - 0.5f);
        int minY = (int)MathF.Ceiling(fMinY - 0.5f);
        int maxY = (int)MathF.Floor(fMaxY - 0.5f);

        if (minX < 0) minX = 0;
        if (minY < 0) minY = 0;
        if (maxX >= Width) maxX = Width - 1;
        if (maxY >= Height) maxY = Height - 1;
        if (minX > maxX || minY > maxY)
        {
            return;
        }

        float dw0dx = sy1 - sy2;
        float dw0dy = sx2 - sx1;
        float dw1dx = sy2 - sy0;
        float dw1dy = sx0 - sx2;
        float dw2dx = sy0 - sy1;
        float dw2dy = sx1 - sx0;

        float invArea = 1f / area;
        float dInvWdx = (invW0 * dw0dx + invW1 * dw1dx + invW2 * dw2dx) * invArea;
        float dInvWdy = (invW0 * dw0dy + invW1 * dw1dy + invW2 * dw2dy) * invArea;

        // Conservative lower bound of invW (= farthest depth) over the pixel square [px, px+1] x [py, py+1]
        float halfSlopeBias = 0.5f * (MathF.Abs(dInvWdx) + MathF.Abs(dInvWdy));
        float triMinInvW = MathF.Min(invW0, MathF.Min(invW1, invW2));

        float startX = minX + 0.5f;
        float startY = minY + 0.5f;

        float w0Row = (sx2 - sx1) * (startY - sy1) - (sy2 - sy1) * (startX - sx1);
        float w1Row = (sx0 - sx2) * (startY - sy2) - (sy0 - sy2) * (startX - sx2);
        float w2Row = (sx1 - sx0) * (startY - sy0) - (sy1 - sy0) * (startX - sx0);
        float invWRow = (w0Row * invW0 + w1Row * invW1 + w2Row * invW2) * invArea;

        var depthBuf = _mipBuffers[0];
        int width = Width;

        for (int py = minY; py <= maxY; py++)
        {
            float w0 = w0Row;
            float w1 = w1Row;
            float w2 = w2Row;
            float invW = invWRow;
            int rowOffset = py * width;
            bool entered = false;

            for (int px = minX; px <= maxX; px++)
            {
                if (w0 >= 0f && w1 >= 0f && w2 >= 0f)
                {
                    entered = true;
                    float conservativeInvW = invW - halfSlopeBias;
                    if (conservativeInvW < triMinInvW)
                    {
                        conservativeInvW = triMinInvW;
                    }

                    int idx = rowOffset + px;
                    if (conservativeInvW > depthBuf[idx])
                    {
                        depthBuf[idx] = conservativeInvW;
                    }
                }
                else if (entered)
                {
                    break;
                }

                w0 += dw0dx;
                w1 += dw1dx;
                w2 += dw2dx;
                invW += dInvWdx;
            }

            w0Row += dw0dy;
            w1Row += dw1dy;
            w2Row += dw2dy;
            invWRow += dInvWdy;
        }
    }

    private int PopulateDrawnItemLookup(IReadOnlySet<int> drawnItems, int candidateCount, out bool hasFallback)
    {
        hasFallback = false;
        _drawnStamp++;
        if (_drawnStamp == int.MaxValue)
        {
            Array.Clear(_drawnItemStamps, 0, _drawnItemStamps.Length);
            _drawnStamp = 1;
        }
        _drawnItemFallback?.Clear();

        int stamp = _drawnStamp;
        long denseLimit = Math.Max((long)candidateCount * 8L, 65_536L);

        void Record(int idx)
        {
            if (idx >= 0 && (long)idx < denseLimit)
            {
                if (idx >= _drawnItemStamps.Length)
                {
                    int newLen = Math.Max(idx + 1, Math.Max(256, _drawnItemStamps.Length * 2));
                    Array.Resize(ref _drawnItemStamps, newLen);
                }
                _drawnItemStamps[idx] = stamp;
            }
            else
            {
                (_drawnItemFallback ??= new HashSet<int>()).Add(idx);
            }
        }

        if (drawnItems is HashSet<int> concreteSet)
        {
            foreach (int idx in concreteSet)
            {
                Record(idx);
            }
        }
        else
        {
            foreach (int idx in drawnItems)
            {
                Record(idx);
            }
        }

        hasFallback = _drawnItemFallback != null && _drawnItemFallback.Count > 0;
        return stamp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsItemDrawn(int itemIndex, int stamp, bool hasFallback)
    {
        if (itemIndex >= 0 && (uint)itemIndex < (uint)_drawnItemStamps.Length && _drawnItemStamps[itemIndex] == stamp)
        {
            return true;
        }
        return hasFallback && _drawnItemFallback!.Contains(itemIndex);
    }

    private void MarkItemAsOccluder(int itemIndex)
    {
        const int DenseOccluderThreshold = 4_194_304;
        if ((uint)itemIndex < (uint)DenseOccluderThreshold)
        {
            if (itemIndex >= _occluderItemStamps.Length)
            {
                int newLen = Math.Max(itemIndex + 1, Math.Max(256, _occluderItemStamps.Length * 2));
                Array.Resize(ref _occluderItemStamps, newLen);
            }
            _occluderItemStamps[itemIndex] = _frameStamp;
            return;
        }

        (_occluderItemFallback ??= new HashSet<int>()).Add(itemIndex);
    }

    private static void HeapPush(OccluderCandidate[] heap, ref int count, OccluderCandidate item)
    {
        int i = count++;
        while (i > 0)
        {
            int parent = (i - 1) >> 1;
            if (heap[parent].Score <= item.Score) break;
            heap[i] = heap[parent];
            i = parent;
        }
        heap[i] = item;
    }

    private static void HeapSiftDown(OccluderCandidate[] heap, int count, int i)
    {
        var item = heap[i];
        int half = count >> 1;
        while (i < half)
        {
            int child = (i << 1) + 1;
            int right = child + 1;
            if (right < count && heap[right].Score < heap[child].Score)
            {
                child = right;
            }
            if (item.Score <= heap[child].Score) break;
            heap[i] = heap[child];
            i = child;
        }
        heap[i] = item;
    }

    private sealed class CandidateScoreDescendingComparer : IComparer<OccluderCandidate>
    {
        public static readonly CandidateScoreDescendingComparer Instance = new();

        public int Compare(OccluderCandidate x, OccluderCandidate y)
            => y.Score.CompareTo(x.Score);
    }
}
