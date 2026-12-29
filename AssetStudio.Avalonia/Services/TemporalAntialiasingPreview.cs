#nullable enable
using System;
using System.Collections.Generic;
using NumericsMatrix = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed class TemporalAntialiasingCameraState
{
    public const int DefaultSampleCount = 16;

    public int CameraId { get; }
    public int SampleCount { get; set; } = DefaultSampleCount;
    public int FrameIndex { get; private set; }
    public int ConvergedFrames { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool HasHistory { get; private set; }
    public bool WasHistoryReset { get; private set; }
    public bool IsConverged => HasHistory && ConvergedFrames >= Math.Max(1, SampleCount);
    public NumericsVector2 CurrentJitterPixels { get; private set; }
    public NumericsVector2 CurrentJitterUv { get; private set; }
    public NumericsVector2 PreviousJitterUv { get; private set; }

    public TemporalAntialiasingCameraState(int cameraId = 0)
    {
        CameraId = cameraId;
    }

    public void Reset()
    {
        HasHistory = false;
        WasHistoryReset = true;
        ConvergedFrames = 0;
        CurrentJitterPixels = NumericsVector2.Zero;
        CurrentJitterUv = NumericsVector2.Zero;
        PreviousJitterUv = NumericsVector2.Zero;
    }

    public NumericsVector2 AdvanceFrame(int width, int height, bool cameraCut = false, bool cameraStatic = false)
    {
        int safeW = Math.Max(1, width);
        int safeH = Math.Max(1, height);
        bool resized = Width != safeW || Height != safeH;

        if (cameraCut || resized || !HasHistory)
        {
            Width = safeW;
            Height = safeH;
            FrameIndex = 0;
            ConvergedFrames = 0;
            WasHistoryReset = true;
            PreviousJitterUv = NumericsVector2.Zero;
        }
        else if (cameraStatic && IsConverged)
        {
            WasHistoryReset = false;
            PreviousJitterUv = CurrentJitterUv;
            return CurrentJitterPixels;
        }
        else
        {
            FrameIndex++;
            ConvergedFrames = cameraStatic ? ConvergedFrames + 1 : 0;
            WasHistoryReset = false;
            PreviousJitterUv = CurrentJitterUv;
        }

        int count = Math.Max(1, SampleCount);
        CurrentJitterPixels = TemporalAntialiasingPreview.HaltonJitterPixels(FrameIndex, count);
        CurrentJitterUv = new NumericsVector2(CurrentJitterPixels.X / safeW, CurrentJitterPixels.Y / safeH);
        HasHistory = true;
        return CurrentJitterPixels;
    }

    public NumericsMatrix ApplyJitterToProjection(in NumericsMatrix nonJitteredProjection) =>
        TemporalAntialiasingPreview.ApplyJitterToProjection(in nonJitteredProjection, Width, Height, CurrentJitterPixels);

    public NumericsVector4 BuildTaaFrameInfo(float historyWeight = 0.9f, float sharpen = 0.25f) =>
        new(
            Math.Clamp(historyWeight, 0f, 0.97f),
            WasHistoryReset ? 1f : 0f,
            FrameIndex,
            Math.Clamp(sharpen, 0f, 1f));

    public NumericsVector4 BuildTaaJitterStrength() =>
        new(CurrentJitterUv.X, CurrentJitterUv.Y, PreviousJitterUv.X, PreviousJitterUv.Y);
}

internal static class TemporalAntialiasingPreview
{
    internal const string HistoryTexture = "_HistoryTex";

    internal static void SetProperties(IDictionary<string, NumericsVector4> values, string sharpen = "_SharpenParameters")
    {
        values.TryAdd(sharpen, new NumericsVector4(0.3f, 0, 0, 0));
        values.TryAdd("_FinalBlendParameters", new NumericsVector4(0.95f, 0.85f, 6000, 0));
    }

    internal static NumericsVector2 Jitter(float time, int size)
    {
        int index = (int)MathF.Round(time * ShaderPreviewService.FramesPerSecond);
        return HaltonJitterPixels(index, 8) * (0.75f / Math.Max(1, size));
    }

    internal static float Halton(int index, int radix)
    {
        float value = 0f;
        float scale = 1f / radix;
        for (; index > 0; index /= radix, scale /= radix)
        {
            value += (index % radix) * scale;
        }
        return value;
    }

    internal static NumericsVector2 HaltonJitterPixels(int frameIndex, int sampleCount = TemporalAntialiasingCameraState.DefaultSampleCount)
    {
        int n = Math.Max(1, sampleCount);
        int idx = ((frameIndex % n) + n) % n + 1;
        return new NumericsVector2(Halton(idx, 2) - 0.5f, Halton(idx, 3) - 0.5f);
    }

    internal static NumericsMatrix ApplyJitterToProjection(
        in NumericsMatrix projection,
        int width,
        int height,
        NumericsVector2 jitterPixels)
    {
        if (width <= 0 || height <= 0)
        {
            return projection;
        }

        var jittered = projection;
        float ndcJitterX = (jitterPixels.X * 2f) / width;
        float ndcJitterY = (jitterPixels.Y * 2f) / height;
        bool isOrtho = MathF.Abs(projection.M34) < 1e-4f && MathF.Abs(projection.M44 - 1f) < 1e-4f;
        if (isOrtho)
        {
            jittered.M41 += ndcJitterX;
            jittered.M42 += ndcJitterY;
        }
        else
        {
            jittered.M31 += ndcJitterX;
            jittered.M32 += ndcJitterY;
        }
        return jittered;
    }

    internal static NumericsVector3 RgbToYCoCg(NumericsVector3 rgb)
    {
        float y = 0.25f * rgb.X + 0.5f * rgb.Y + 0.25f * rgb.Z;
        float co = 0.5f * rgb.X - 0.5f * rgb.Z;
        float cg = -0.25f * rgb.X + 0.5f * rgb.Y - 0.25f * rgb.Z;
        return new NumericsVector3(y, co, cg);
    }

    internal static NumericsVector3 YCoCgToRgb(NumericsVector3 ycocg)
    {
        float tmp = ycocg.X - ycocg.Z;
        float r = tmp + ycocg.Y;
        float g = ycocg.X + ycocg.Z;
        float b = tmp - ycocg.Y;
        return new NumericsVector3(MathF.Max(0f, r), MathF.Max(0f, g), MathF.Max(0f, b));
    }

    internal static void ResolveBuffer(
        ReadOnlySpan<NumericsVector4> currentFrame,
        ReadOnlySpan<NumericsVector4> historyFrame,
        ReadOnlySpan<NumericsVector2> velocityUv,
        Span<NumericsVector4> outputFrame,
        int width,
        int height,
        bool historyValid,
        float baseHistoryWeight = 0.9f,
        float varianceGamma = 1.25f)
    {
        int total = checked(width * height);
        if (currentFrame.Length < total || outputFrame.Length < total)
        {
            throw new ArgumentException("Frame buffers are smaller than width * height.");
        }

        if (!historyValid || historyFrame.Length < total)
        {
            currentFrame[..total].CopyTo(outputFrame[..total]);
            return;
        }

        bool hasVelocity = velocityUv.Length >= total;
        float maxHistoryWeight = Math.Clamp(baseHistoryWeight, 0f, 0.97f);

        for (int y = 0; y < height; y++)
        {
            int yPrev = Math.Max(0, y - 1);
            int yNext = Math.Min(height - 1, y + 1);
            int row = y * width;

            for (int x = 0; x < width; x++)
            {
                int idx = row + x;
                var curr = currentFrame[idx];
                var vel = hasVelocity ? velocityUv[idx] : NumericsVector2.Zero;
                float u = (x + 0.5f) / width - vel.X;
                float v = (y + 0.5f) / height - vel.Y;

                if (u < 0f || u > 1f || v < 0f || v > 1f)
                {
                    outputFrame[idx] = curr;
                    continue;
                }

                // Compute 3x3 neighborhood mean & standard deviation in YCoCg space for anti-ghosting clamp.
                NumericsVector3 m1 = NumericsVector3.Zero;
                NumericsVector3 m2 = NumericsVector3.Zero;
                NumericsVector3 minBox = new(float.PositiveInfinity);
                NumericsVector3 maxBox = new(float.NegativeInfinity);

                for (int ny = yPrev; ny <= yNext; ny++)
                {
                    int nRow = ny * width;
                    int xPrev = Math.Max(0, x - 1);
                    int xNext = Math.Min(width - 1, x + 1);
                    for (int nx = xPrev; nx <= xNext; nx++)
                    {
                        var sample = currentFrame[nRow + nx];
                        var yc = RgbToYCoCg(new NumericsVector3(sample.X, sample.Y, sample.Z));
                        m1 += yc;
                        m2 += yc * yc;
                        minBox = NumericsVector3.Min(minBox, yc);
                        maxBox = NumericsVector3.Max(maxBox, yc);
                    }
                }

                int samples = (yNext - yPrev + 1) * (Math.Min(width - 1, x + 1) - Math.Max(0, x - 1) + 1);
                float invSamples = 1f / samples;
                var mean = m1 * invSamples;
                var variance = NumericsVector3.Max(m2 * invSamples - mean * mean, NumericsVector3.Zero);
                var sigma = new NumericsVector3(MathF.Sqrt(variance.X), MathF.Sqrt(variance.Y), MathF.Sqrt(variance.Z));
                var clampMin = NumericsVector3.Max(minBox, mean - sigma * varianceGamma);
                var clampMax = NumericsVector3.Min(maxBox, mean + sigma * varianceGamma);

                var histSample = SampleBilinear(historyFrame, width, height, u, v);
                var histYc = RgbToYCoCg(new NumericsVector3(histSample.X, histSample.Y, histSample.Z));
                var clampedHistYc = NumericsVector3.Clamp(histYc, clampMin, clampMax);
                var clampedHistRgb = YCoCgToRgb(clampedHistYc);

                float speedPx = MathF.Sqrt((vel.X * width) * (vel.X * width) + (vel.Y * height) * (vel.Y * height));
                float motionFactor = Math.Clamp(1f - speedPx * 0.08f, 0.35f, 1f);
                float alpha = maxHistoryWeight * motionFactor;

                var blended = NumericsVector3.Lerp(new NumericsVector3(curr.X, curr.Y, curr.Z), clampedHistRgb, alpha);
                outputFrame[idx] = new NumericsVector4(blended, curr.W);
            }
        }
    }

    private static NumericsVector4 SampleBilinear(ReadOnlySpan<NumericsVector4> tex, int width, int height, float u, float v)
    {
        float fx = Math.Clamp(u * width - 0.5f, 0f, width - 1);
        float fy = Math.Clamp(v * height - 0.5f, 0f, height - 1);
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        int x1 = Math.Min(width - 1, x0 + 1);
        int y1 = Math.Min(height - 1, y0 + 1);
        float tx = fx - x0;
        float ty = fy - y0;

        var c00 = tex[y0 * width + x0];
        var c10 = tex[y0 * width + x1];
        var c01 = tex[y1 * width + x0];
        var c11 = tex[y1 * width + x1];
        var c0 = NumericsVector4.Lerp(c00, c10, tx);
        var c1 = NumericsVector4.Lerp(c01, c11, tx);
        return NumericsVector4.Lerp(c0, c1, ty);
    }
}
