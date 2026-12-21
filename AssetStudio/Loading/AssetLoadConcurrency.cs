using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal sealed class AssetLoadConcurrency : IDisposable
{
    private static readonly ConcurrentDictionary<string, int> ConfiguredThreadCountCache = new ConcurrentDictionary<string, int>();
    private static readonly ConcurrentDictionary<string, int> ConfiguredThreadCountOrDefaultCache = new ConcurrentDictionary<string, int>();
    internal static readonly int DefaultLazyLoadThreadCount = GetConfiguredThreadCount("ASSETSTUDIO_LAZY_LOAD_THREADS", DefaultLazyLoadThreadRatio);
    internal static readonly int DefaultLazyReadThreadCount = GetConfiguredThreadCount("ASSETSTUDIO_LAZY_READ_THREADS", DefaultLazyReadThreadRatio);
    private bool disposed;
    private readonly object concurrencyGateLock = new object();
    internal sealed class GateLease : IDisposable
    {
        private readonly AssetLoadConcurrency owner;
        private readonly GateEntry entry;
        private int released;

        internal GateLease(AssetLoadConcurrency owner, GateEntry entry)
        {
            this.owner = owner;
            this.entry = entry;
        }

        internal System.Threading.SemaphoreSlim Semaphore => entry.Semaphore;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }

            owner.ReleaseGateLease(entry);
        }
    }

    internal sealed class GateEntry
    {
        internal GateEntry(System.Threading.SemaphoreSlim semaphore, int limit)
        {
            Semaphore = semaphore;
            Limit = limit;
        }

        internal System.Threading.SemaphoreSlim Semaphore { get; }
        internal int Limit { get; }
        internal int ActiveLeases { get; set; }
        internal bool Retired { get; set; }
        internal bool Disposed { get; set; }
    }

    private GateEntry? lazyLoadGate = new GateEntry(new System.Threading.SemaphoreSlim(DefaultLazyLoadThreadCount), DefaultLazyLoadThreadCount);
    private GateEntry? lazyReadGate = new GateEntry(new System.Threading.SemaphoreSlim(DefaultLazyReadThreadCount), DefaultLazyReadThreadCount);
    private readonly List<GateEntry> retiredLazyGates = new List<GateEntry>();
    public static int GetConfiguredThreadCount(string environmentVariable, double defaultRatio)
    {
        var envValue = string.IsNullOrEmpty(environmentVariable)
            ? string.Empty
            : (Environment.GetEnvironmentVariable(environmentVariable) ?? string.Empty);
        var cacheKey = string.Concat(
            environmentVariable,
            "\u001f",
            defaultRatio.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            "\u001f",
            envValue);
        return ConfiguredThreadCountCache.GetOrAdd(
            cacheKey,
            _ => ComputeConfiguredThreadCount(environmentVariable, defaultRatio, Environment.ProcessorCount, envValue));
    }

    public static int ComputeConfiguredThreadCount(
        string environmentVariable,
        double defaultRatio,
        int? processorCountOverride = null,
        string? environmentValueOverride = null)
    {
        var value = environmentValueOverride ?? (string.IsNullOrEmpty(environmentVariable)
            ? null
            : Environment.GetEnvironmentVariable(environmentVariable));
        if (int.TryParse(value, out var configuredValue) && configuredValue > 0)
        {
            return configuredValue;
        }

        var processorCount = processorCountOverride ?? Environment.ProcessorCount;
        if (processorCount <= 1 || defaultRatio <= 0)
        {
            return 1;
        }

        var scaled = (int)Math.Floor(processorCount * defaultRatio);
        var minThreads = processorCount >= 2 ? 2 : 1;
        return Math.Min(MaxDefaultThreadCount, Math.Max(minThreads, scaled));
    }

    internal GateLease? GetLazyLoadGate(int limit)
    {
        return GetLazyGate(ref lazyLoadGate, limit);
    }

    internal GateLease? GetLazyReadGate(int limit)
    {
        return GetLazyGate(ref lazyReadGate, limit);
    }

    private GateLease? GetLazyGate(ref GateEntry? gate, int requestedLimit)
    {
        requestedLimit = Math.Max(1, requestedLimit);
        GateEntry? toDispose = null;
        GateLease lease;
        lock (concurrencyGateLock)
        {
            if (disposed)
            {
                return null;
            }

            if (gate == null || gate.Limit != requestedLimit)
            {
                if (gate != null)
                {
                    gate.Retired = true;
                    if (gate.ActiveLeases == 0)
                    {
                        gate.Disposed = true;
                        toDispose = gate;
                    }
                    else
                    {
                        retiredLazyGates.Add(gate);
                    }
                }

                gate = new GateEntry(new System.Threading.SemaphoreSlim(requestedLimit), requestedLimit);
            }

            gate.ActiveLeases++;
            lease = new GateLease(this, gate);
        }

        if (toDispose != null)
        {
            try
            {
                toDispose.Semaphore.Dispose();
            }
            catch
            {
            }
        }

        return lease;
    }

    private void ReleaseGateLease(GateEntry entry)
    {
        var shouldDispose = false;
        lock (concurrencyGateLock)
        {
            if (entry.ActiveLeases > 0)
            {
                entry.ActiveLeases--;
            }

            if (entry.ActiveLeases == 0 && (entry.Retired || disposed) && !entry.Disposed)
            {
                entry.Disposed = true;
                retiredLazyGates.Remove(entry);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            try
            {
                entry.Semaphore.Dispose();
            }
            catch
            {
            }
        }
    }

    internal static int GetConfiguredThreadCountOrDefault(string environmentVariable, int defaultValue)
    {
        var envValue = string.IsNullOrEmpty(environmentVariable)
            ? string.Empty
            : (Environment.GetEnvironmentVariable(environmentVariable) ?? string.Empty);
        var cacheKey = string.Concat(
            environmentVariable,
            "\u001f",
            defaultValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "\u001f",
            envValue);
        return ConfiguredThreadCountOrDefaultCache.GetOrAdd(
            cacheKey,
            _ => ComputeConfiguredThreadCountOrDefault(environmentVariable, defaultValue, envValue));
    }

    private static int ComputeConfiguredThreadCountOrDefault(string environmentVariable, int defaultValue, string? environmentValueOverride = null)
    {
        var value = environmentValueOverride ?? (string.IsNullOrEmpty(environmentVariable)
            ? null
            : Environment.GetEnvironmentVariable(environmentVariable));
        if (int.TryParse(value, out var configuredValue) && configuredValue > 0)
        {
            return configuredValue;
        }

        return Math.Max(1, defaultValue);
    }


    public void Dispose()
    {
        List<System.Threading.SemaphoreSlim> gatesToDispose;
        lock (concurrencyGateLock)
        {
            disposed = true;
            gatesToDispose = new List<System.Threading.SemaphoreSlim>(retiredLazyGates.Count + 2);
            void RetireOrDispose(GateEntry? entry)
            {
                if (entry == null)
                {
                    return;
                }

                entry.Retired = true;
                if (entry.ActiveLeases == 0 && !entry.Disposed)
                {
                    entry.Disposed = true;
                    gatesToDispose.Add(entry.Semaphore);
                }
                else if (!retiredLazyGates.Contains(entry))
                {
                    retiredLazyGates.Add(entry);
                }
            }

            if (lazyLoadGate != null)
            {
                RetireOrDispose(lazyLoadGate);
                lazyLoadGate = null;
            }

            if (lazyReadGate != null)
            {
                RetireOrDispose(lazyReadGate);
                lazyReadGate = null;
            }

            for (int i = retiredLazyGates.Count - 1; i >= 0; i--)
            {
                var retired = retiredLazyGates[i];
                retired.Retired = true;
                if (retired.ActiveLeases == 0 && !retired.Disposed)
                {
                    retired.Disposed = true;
                    gatesToDispose.Add(retired.Semaphore);
                    retiredLazyGates.RemoveAt(i);
                }
            }
        }

        for (int i = 0; i < gatesToDispose.Count; i++)
        {
            try
            {
                gatesToDispose[i].Dispose();
            }
            catch
            {
            }
        }
    }
}
