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
    private System.Threading.SemaphoreSlim? lazyLoadGate = new System.Threading.SemaphoreSlim(DefaultLazyLoadThreadCount);
    private System.Threading.SemaphoreSlim? lazyReadGate = new System.Threading.SemaphoreSlim(DefaultLazyReadThreadCount);
    private readonly List<System.Threading.SemaphoreSlim> retiredLazyGates = new List<System.Threading.SemaphoreSlim>();
    private int lazyLoadGateLimit = DefaultLazyLoadThreadCount;
    private int lazyReadGateLimit = DefaultLazyReadThreadCount;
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

    internal System.Threading.SemaphoreSlim? GetLazyLoadGate(int limit)
    {
        return GetLazyGate(ref lazyLoadGate, ref lazyLoadGateLimit, limit);
    }

    internal System.Threading.SemaphoreSlim? GetLazyReadGate(int limit)
    {
        return GetLazyGate(ref lazyReadGate, ref lazyReadGateLimit, limit);
    }

    private System.Threading.SemaphoreSlim? GetLazyGate(ref System.Threading.SemaphoreSlim? gate, ref int currentLimit, int requestedLimit)
    {
        requestedLimit = Math.Max(1, requestedLimit);
        lock (concurrencyGateLock)
        {
            if (disposed)
            {
                return null;
            }

            if (gate == null || currentLimit != requestedLimit)
            {
                if (gate != null)
                {
                    retiredLazyGates.Add(gate);
                }

                gate = new System.Threading.SemaphoreSlim(requestedLimit);
                currentLimit = requestedLimit;
            }

            return gate;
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
            if (lazyLoadGate != null)
            {
                gatesToDispose.Add(lazyLoadGate);
                lazyLoadGate = null;
            }

            if (lazyReadGate != null)
            {
                gatesToDispose.Add(lazyReadGate);
                lazyReadGate = null;
            }

            if (retiredLazyGates.Count > 0)
            {
                gatesToDispose.AddRange(retiredLazyGates);
                retiredLazyGates.Clear();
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
