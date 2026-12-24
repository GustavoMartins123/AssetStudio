#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Multimedia
{
    public readonly record struct WaveformBucket(float Min, float Max, float Rms);

    public sealed class MultiresolutionWaveform
    {
        private readonly WaveformBucket[][] _levels;

        internal MultiresolutionWaveform(
            WaveformBucket[][] levels,
            long totalFrames,
            int sampleRate,
            int channels,
            int baseFramesPerBucket)
        {
            _levels = levels;
            TotalFrames = totalFrames;
            SampleRate = sampleRate;
            Channels = channels;
            BaseFramesPerBucket = baseFramesPerBucket;
        }

        public long TotalFrames { get; }
        public int SampleRate { get; }
        public int Channels { get; }
        public int BaseFramesPerBucket { get; }
        public int LevelCount => _levels.Length;

        public void QueryRange(
            double startNormalized,
            double endNormalized,
            int bucketCount,
            Span<WaveformBucket> destination)
        {
            if (bucketCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bucketCount), "Bucket count cannot be negative.");
            }

            if (destination.Length < bucketCount)
            {
                throw new ArgumentException("Destination span is smaller than bucketCount.", nameof(destination));
            }

            if (bucketCount == 0)
            {
                return;
            }

            if (TotalFrames <= 0 || _levels.Length == 0 || _levels[0].Length == 0)
            {
                destination.Slice(0, bucketCount).Clear();
                return;
            }

            if (double.IsNaN(startNormalized) || double.IsNaN(endNormalized)
                || double.IsInfinity(startNormalized) || double.IsInfinity(endNormalized))
            {
                destination.Slice(0, bucketCount).Clear();
                return;
            }

            double clampedStart = Math.Clamp(startNormalized, 0.0, 1.0);
            double clampedEnd = Math.Clamp(endNormalized, 0.0, 1.0);
            if (clampedEnd <= clampedStart)
            {
                destination.Slice(0, bucketCount).Clear();
                return;
            }

            double startFrame = clampedStart * TotalFrames;
            double endFrame = clampedEnd * TotalFrames;
            double framesPerOutputBucket = (endFrame - startFrame) / bucketCount;

            int levelIndex = 0;
            if (_levels.Length > 1 && framesPerOutputBucket > BaseFramesPerBucket)
            {
                double ratio = framesPerOutputBucket / BaseFramesPerBucket;
                int computed = (int)Math.Floor(Math.Log2(ratio));
                levelIndex = Math.Clamp(computed, 0, _levels.Length - 1);
            }

            WaveformBucket[] level = _levels[levelIndex];
            double levelFramesPerBucket = BaseFramesPerBucket * Math.Pow(2.0, levelIndex);

            for (int i = 0; i < bucketCount; i++)
            {
                double bStartFrame = startFrame + i * framesPerOutputBucket;
                double bEndFrame = i == bucketCount - 1 ? endFrame : startFrame + (i + 1) * framesPerOutputBucket;

                int firstIdx = (int)Math.Floor(bStartFrame / levelFramesPerBucket);
                int lastIdx = (int)Math.Ceiling(bEndFrame / levelFramesPerBucket);
                firstIdx = Math.Clamp(firstIdx, 0, level.Length - 1);
                lastIdx = Math.Clamp(Math.Max(firstIdx + 1, lastIdx), firstIdx + 1, level.Length);

                WaveformBucket first = level[firstIdx];
                float min = first.Min;
                float max = first.Max;
                double sumRmsSq = (double)first.Rms * first.Rms;
                int merged = 1;

                for (int j = firstIdx + 1; j < lastIdx; j++)
                {
                    WaveformBucket candidate = level[j];
                    if (candidate.Min < min)
                    {
                        min = candidate.Min;
                    }

                    if (candidate.Max > max)
                    {
                        max = candidate.Max;
                    }

                    sumRmsSq += (double)candidate.Rms * candidate.Rms;
                    merged++;
                }

                float rms = merged > 0 ? (float)Math.Sqrt(sumRmsSq / merged) : 0f;
                destination[i] = new WaveformBucket(min, max, rms);
            }
        }

        public float[] ExtractPeakEnvelope(int barCount)
        {
            if (barCount <= 0)
            {
                return Array.Empty<float>();
            }

            var peaks = new float[barCount];
            if (TotalFrames <= 0 || _levels.Length == 0 || _levels[0].Length == 0)
            {
                return peaks;
            }

            WaveformBucket[]? rented = null;
            Span<WaveformBucket> buckets = barCount <= 512
                ? stackalloc WaveformBucket[barCount]
                : (rented = ArrayPool<WaveformBucket>.Shared.Rent(barCount)).AsSpan(0, barCount);

            try
            {
                QueryRange(0.0, 1.0, barCount, buckets);
                float maxPeak = 0f;
                for (int i = 0; i < barCount; i++)
                {
                    float peak = Math.Max(Math.Abs(buckets[i].Min), Math.Abs(buckets[i].Max));
                    peaks[i] = peak;
                    if (peak > maxPeak)
                    {
                        maxPeak = peak;
                    }
                }

                if (maxPeak > 0f)
                {
                    float inv = 1f / maxPeak;
                    for (int i = 0; i < barCount; i++)
                    {
                        peaks[i] = Math.Clamp(peaks[i] * inv, 0f, 1f);
                    }
                }

                return peaks;
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<WaveformBucket>.Shared.Return(rented);
                }
            }
        }
    }

    public sealed class MultiresolutionWaveformBuilder
    {
        private const int TopLevelMaxBuckets = 64;
        private const int DefaultReadChunkFrames = 8192;
        private const int InitialProgressChunkInterval = 32;

        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly int _baseFramesPerBucket;
        private readonly List<WaveformBucket> _level0 = new();

        private long _totalFrames;
        private int _currentBucketFrames;
        private int _currentBucketSamples;
        private float _currentMin;
        private float _currentMax;
        private double _currentSumSquares;
        private bool _hasCurrentSample;

        public MultiresolutionWaveformBuilder(int sampleRate, int channels, int baseFramesPerBucket = 256)
        {
            if (sampleRate <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
            }

            if (channels <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(channels), "Channel count must be positive.");
            }

            if (baseFramesPerBucket <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(baseFramesPerBucket), "Base frames per bucket must be positive.");
            }

            _sampleRate = sampleRate;
            _channels = channels;
            _baseFramesPerBucket = baseFramesPerBucket;
        }

        public long TotalFrames => _totalFrames;

        public void AppendFrames(ReadOnlySpan<short> interleavedPcm16, int channels)
        {
            if (channels <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(channels), "Channel count must be positive.");
            }

            if (channels != _channels)
            {
                throw new ArgumentException($"Expected {_channels} channels but received {channels}.", nameof(channels));
            }

            int frameCount = interleavedPcm16.Length / channels;
            if (frameCount <= 0)
            {
                return;
            }

            const float scale = 1f / 32768f;
            int offset = 0;

            for (int f = 0; f < frameCount; f++)
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    float sample = Math.Clamp(interleavedPcm16[offset++] * scale, -1f, 1f);
                    if (!_hasCurrentSample)
                    {
                        _currentMin = sample;
                        _currentMax = sample;
                        _hasCurrentSample = true;
                    }
                    else
                    {
                        if (sample < _currentMin)
                        {
                            _currentMin = sample;
                        }

                        if (sample > _currentMax)
                        {
                            _currentMax = sample;
                        }
                    }

                    _currentSumSquares += (double)sample * sample;
                    _currentBucketSamples++;
                }

                _currentBucketFrames++;
                _totalFrames++;

                if (_currentBucketFrames >= _baseFramesPerBucket)
                {
                    FlushCurrentBucket();
                }
            }
        }

        public MultiresolutionWaveform BuildSnapshot()
        {
            int level0Count = _level0.Count + (_currentBucketFrames > 0 ? 1 : 0);
            if (level0Count == 0)
            {
                return new MultiresolutionWaveform(
                    Array.Empty<WaveformBucket[]>(),
                    _totalFrames,
                    _sampleRate,
                    _channels,
                    _baseFramesPerBucket);
            }

            var level0 = new WaveformBucket[level0Count];
            _level0.CopyTo(level0);
            if (_currentBucketFrames > 0)
            {
                float rms = _currentBucketSamples > 0
                    ? (float)Math.Sqrt(_currentSumSquares / _currentBucketSamples)
                    : 0f;
                level0[level0Count - 1] = new WaveformBucket(_currentMin, _currentMax, rms);
            }

            WaveformBucket[][] pyramid = BuildPyramid(level0);
            return new MultiresolutionWaveform(pyramid, _totalFrames, _sampleRate, _channels, _baseFramesPerBucket);
        }

        public static MultiresolutionWaveform BuildFromPcmStream(
            IAudioPcmStream stream,
            int baseFramesPerBucket = 256,
            Action<MultiresolutionWaveform>? onProgress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            int channels = stream.Channels;
            int sampleRate = stream.SampleRate;
            var builder = new MultiresolutionWaveformBuilder(sampleRate, channels, baseFramesPerBucket);

            int samplesPerChunk = checked(DefaultReadChunkFrames * channels);
            short[] buffer = ArrayPool<short>.Shared.Rent(samplesPerChunk);
            int chunksRead = 0;
            int nextProgressChunk = InitialProgressChunkInterval;

            try
            {
                Span<short> readSpan = buffer.AsSpan(0, samplesPerChunk);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int framesRead = stream.ReadFrames(readSpan);
                    if (framesRead <= 0)
                    {
                        break;
                    }

                    builder.AppendFrames(readSpan.Slice(0, framesRead * channels), channels);
                    chunksRead++;

                    if (onProgress != null && chunksRead >= nextProgressChunk)
                    {
                        onProgress(builder.BuildSnapshot());
                        nextProgressChunk = nextProgressChunk <= int.MaxValue / 2
                            ? nextProgressChunk * 2
                            : int.MaxValue;
                    }
                }

                MultiresolutionWaveform finalWaveform = builder.BuildSnapshot();
                onProgress?.Invoke(finalWaveform);
                return finalWaveform;
            }
            finally
            {
                ArrayPool<short>.Shared.Return(buffer);
            }
        }

        private void FlushCurrentBucket()
        {
            float rms = _currentBucketSamples > 0
                ? (float)Math.Sqrt(_currentSumSquares / _currentBucketSamples)
                : 0f;
            _level0.Add(new WaveformBucket(_currentMin, _currentMax, rms));

            _currentBucketFrames = 0;
            _currentBucketSamples = 0;
            _currentMin = 0f;
            _currentMax = 0f;
            _currentSumSquares = 0.0;
            _hasCurrentSample = false;
        }

        private static WaveformBucket[][] BuildPyramid(WaveformBucket[] level0)
        {
            var levels = new List<WaveformBucket[]> { level0 };
            WaveformBucket[] current = level0;

            while (current.Length > TopLevelMaxBuckets)
            {
                int nextLength = (current.Length + 1) / 2;
                var next = new WaveformBucket[nextLength];
                for (int i = 0; i < nextLength; i++)
                {
                    int srcIndex = i * 2;
                    WaveformBucket a = current[srcIndex];
                    if (srcIndex + 1 < current.Length)
                    {
                        WaveformBucket b = current[srcIndex + 1];
                        float min = Math.Min(a.Min, b.Min);
                        float max = Math.Max(a.Max, b.Max);
                        float rms = (float)Math.Sqrt(((double)a.Rms * a.Rms + (double)b.Rms * b.Rms) * 0.5);
                        next[i] = new WaveformBucket(min, max, rms);
                    }
                    else
                    {
                        next[i] = a;
                    }
                }

                levels.Add(next);
                current = next;
            }

            return levels.ToArray();
        }
    }
}
