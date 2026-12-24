#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

namespace AssetStudio.Modding;

/// <summary>Temporary media files used by exporters and playback.</summary>
public static class MediaTempFiles
{
    private static readonly ConcurrentDictionary<string, byte> TrackedPaths = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static string CreateUniquePath(string directory, string prefix, string extension)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{prefix}{Guid.NewGuid():N}{extension}");
        TrackedPaths.TryAdd(path, 0);
        return path;
    }

    public static void TrackTempPath(string? path)
    {
        if (!string.IsNullOrEmpty(path))
        {
            TrackedPaths.TryAdd(path, 0);
        }
    }

    public static void TryDeleteNow(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (!File.Exists(path))
            {
                TrackedPaths.TryRemove(path, out _);
                return;
            }

            File.Delete(path);
            TrackedPaths.TryRemove(path, out _);
        }
        catch
        {
        }
    }

    public static bool TryDeleteImmediatelyOrSchedule(string? path, int attempts = 20, int retryDelayMs = 50)
    {
        if (string.IsNullOrEmpty(path))
        {
            return true;
        }

        try
        {
            if (!File.Exists(path))
            {
                TrackedPaths.TryRemove(path, out _);
                return true;
            }

            File.Delete(path);
            TrackedPaths.TryRemove(path, out _);
            return true;
        }
        catch (IOException)
        {
            TrackedPaths.TryAdd(path, 0);
            _ = DeleteInBackground(path, attempts, retryDelayMs);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            TrackedPaths.TryAdd(path, 0);
            _ = DeleteInBackground(path, attempts, retryDelayMs);
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static int DeleteAllTracked()
    {
        int deletedCount = 0;
        foreach (string path in TrackedPaths.Keys)
        {
            try
            {
                if (!File.Exists(path))
                {
                    TrackedPaths.TryRemove(path, out _);
                    continue;
                }

                File.Delete(path);
                if (TrackedPaths.TryRemove(path, out _))
                {
                    deletedCount++;
                }
            }
            catch
            {
            }
        }

        return deletedCount;
    }

    public static Task DeleteInBackground(string? path, int attempts, int retryDelayMs)
    {
        if (string.IsNullOrEmpty(path))
        {
            return Task.CompletedTask;
        }

        TrackedPaths.TryAdd(path, 0);
        return Task.Run(async () =>
        {
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        TrackedPaths.TryRemove(path, out _);
                        return;
                    }

                    File.Delete(path);
                    TrackedPaths.TryRemove(path, out _);
                    return;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
                catch
                {
                    return;
                }

                await Task.Delay(retryDelayMs).ConfigureAwait(false);
            }
        });
    }
}
