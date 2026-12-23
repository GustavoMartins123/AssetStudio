#nullable enable
using System;
using System.Threading;

namespace AssetStudio.Indexing
{
    internal sealed class AdaptiveWriteBatchSizer
    {
        private const double TargetBatchDurationMinMs = 40.0;
        private const double TargetBatchDurationMaxMs = 250.0;
        private const double SlowBatchDurationMs = 500.0;
        private const double HighMemoryLoadRatio = 0.90;
        private const double ElevatedMemoryLoadRatio = 0.80;

        private readonly int _minBatchSize;
        private readonly object _sync = new();
        private int _currentBatchSize;
        private double _emaRowsPerSecond;

        public AdaptiveWriteBatchSizer(int initialBatchSize = 2048, int minBatchSize = 256)
        {
            _minBatchSize = Math.Max(1, minBatchSize);
            _currentBatchSize = Math.Max(_minBatchSize, initialBatchSize);
        }

        public int CurrentBatchSize => Volatile.Read(ref _currentBatchSize);

        public void RecordBatch(int rowCount, TimeSpan elapsed, bool hadContention = false)
        {
            lock (_sync)
            {
                var current = _currentBatchSize;
                if (hadContention)
                {
                    _emaRowsPerSecond = 0;
                    var shrunk = Math.Max(_minBatchSize, current / 2);
                    Volatile.Write(ref _currentBatchSize, shrunk);
                    return;
                }

                if (rowCount <= 0)
                {
                    return;
                }

                var memoryState = AssessMemoryPressure();
                if (memoryState == MemoryPressureLevel.High)
                {
                    _emaRowsPerSecond = 0;
                    var shrunk = Math.Max(_minBatchSize, (int)Math.Max(_minBatchSize, (long)current * 3 / 4));
                    Volatile.Write(ref _currentBatchSize, shrunk);
                    return;
                }

                var elapsedMs = Math.Max(0.01, elapsed.TotalMilliseconds);
                var rowsPerSecond = rowCount / (elapsedMs / 1000.0);
                var prevEma = _emaRowsPerSecond;
                var isMeaningfulBatch = rowCount >= Math.Max(1, current / 2);
                if (isMeaningfulBatch)
                {
                    _emaRowsPerSecond = prevEma <= 0
                        ? rowsPerSecond
                        : (prevEma * 0.65) + (rowsPerSecond * 0.35);
                }

                if (elapsedMs > SlowBatchDurationMs)
                {
                    var shrunk = Math.Max(_minBatchSize, (int)((long)current * 7 / 10));
                    Volatile.Write(ref _currentBatchSize, shrunk);
                    return;
                }

                if (memoryState == MemoryPressureLevel.Elevated)
                {
                    if (elapsedMs > TargetBatchDurationMaxMs)
                    {
                        var shrunk = Math.Max(_minBatchSize, (int)((long)current * 9 / 10));
                        Volatile.Write(ref _currentBatchSize, shrunk);
                    }

                    return;
                }

                if (elapsedMs < TargetBatchDurationMaxMs && rowCount >= current)
                {
                    var throughputHealthy = prevEma <= 0 || rowsPerSecond >= prevEma * 0.95;
                    if (throughputHealthy)
                    {
                        long grown;
                        if (elapsedMs < TargetBatchDurationMinMs)
                        {
                            grown = Math.Max((long)current + Math.Max(1, _minBatchSize / 2), (long)current * 3 / 2);
                        }
                        else
                        {
                            grown = Math.Max((long)current + Math.Max(1, _minBatchSize / 2), (long)current * 5 / 4);
                        }

                        var next = grown > int.MaxValue ? int.MaxValue : (int)grown;
                        Volatile.Write(ref _currentBatchSize, Math.Max(_minBatchSize, next));
                    }
                    else if (rowsPerSecond < prevEma * 0.80)
                    {
                        var shrunk = Math.Max(_minBatchSize, (int)((long)current * 4 / 5));
                        Volatile.Write(ref _currentBatchSize, shrunk);
                    }
                }
            }
        }

        private enum MemoryPressureLevel
        {
            Low,
            Elevated,
            High
        }

        private static MemoryPressureLevel AssessMemoryPressure()
        {
            var info = GC.GetGCMemoryInfo();
            if (info.HighMemoryLoadThresholdBytes <= 0)
            {
                return MemoryPressureLevel.Low;
            }

            var loadRatio = (double)info.MemoryLoadBytes / info.HighMemoryLoadThresholdBytes;
            if (loadRatio >= HighMemoryLoadRatio)
            {
                return MemoryPressureLevel.High;
            }

            if (loadRatio >= ElevatedMemoryLoadRatio)
            {
                return MemoryPressureLevel.Elevated;
            }

            return MemoryPressureLevel.Low;
        }
    }
}
