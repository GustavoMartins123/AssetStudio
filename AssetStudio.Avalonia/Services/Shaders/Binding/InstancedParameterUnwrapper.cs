using System;
using System.Collections.Concurrent;
using System.Globalization;

namespace AssetStudio.Avalonia.Services.Shaders.Binding;

/// <summary>
/// Zero-allocation (steady-state) instanced parameter name unwrapper and uniform suffix stripper
/// backed by bounded thread-safe caches.
/// </summary>
internal static class InstancedParameterUnwrapper
{
    private static readonly ConcurrentDictionary<string, (string CanonicalName, bool IsElement0, bool WasUnwrapped)> InstancedNameCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> SuffixStripCache = new(StringComparer.Ordinal);

    internal static string StripSuffixCached(string name, int suffixLength)
    {
        if (SuffixStripCache.TryGetValue(name, out string? cached))
        {
            return cached;
        }
        string stripped = name[..^suffixLength];
        if (SuffixStripCache.Count < 8192)
        {
            SuffixStripCache.TryAdd(name, stripped);
        }
        return stripped;
    }

    internal static bool TryUnwrapInstancedParameterName(string name, out string canonicalName, out bool isElement0)
    {
        ReadOnlySpan<char> span = name.AsSpan();
        int lastDot = span.LastIndexOf('.');
        bool hasArraySuffix = span.Length > 5 && span.EndsWith("Array", StringComparison.Ordinal);
        if (lastDot < 0 && !hasArraySuffix)
        {
            canonicalName = name;
            isElement0 = true;
            return false;
        }

        if (InstancedNameCache.TryGetValue(name, out var cached))
        {
            canonicalName = cached.CanonicalName;
            isElement0 = cached.IsElement0;
            return cached.WasUnwrapped;
        }

        isElement0 = true;
        bool unwrapped = false;
        if (lastDot >= 0 && lastDot < span.Length - 1)
        {
            ReadOnlySpan<char> prefix = span[..lastDot];
            int cursor = 0;
            while (cursor < prefix.Length)
            {
                int open = prefix[cursor..].IndexOf('[');
                if (open < 0)
                {
                    break;
                }
                open += cursor;
                int close = prefix[(open + 1)..].IndexOf(']');
                if (close < 0)
                {
                    break;
                }
                close += open + 1;
                if (int.TryParse(prefix.Slice(open + 1, close - open - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) && idx != 0)
                {
                    isElement0 = false;
                }
                cursor = close + 1;
            }
            span = span[(lastDot + 1)..];
            unwrapped = true;
        }

        bool result;
        if (span.Length > 5 && span.EndsWith("Array", StringComparison.Ordinal)
            && (span[0] == '_' || span.StartsWith("unity_", StringComparison.Ordinal)))
        {
            canonicalName = span[..^5].ToString();
            result = true;
        }
        else
        {
            canonicalName = unwrapped ? span.ToString() : name;
            result = unwrapped;
        }

        if (InstancedNameCache.Count < 8192)
        {
            InstancedNameCache.TryAdd(name, (canonicalName, isElement0, result));
        }
        return result;
    }
}
