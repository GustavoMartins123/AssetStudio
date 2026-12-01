#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Modding;

/// <summary>Unique temp-file naming and leak-free background deletion with retry (players may still hold handles).</summary>
public static class MediaTempFiles
{
    public static string CreateUniquePath(string directory, string prefix, string extension)
    {
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{prefix}{Guid.NewGuid():N}{extension}");
    }

    public static void TryDeleteNow(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    public static Task DeleteInBackground(string? path, int attempts, int retryDelayMs)
    {
        if (string.IsNullOrEmpty(path))
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return;
                    }

                    File.Delete(path);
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
