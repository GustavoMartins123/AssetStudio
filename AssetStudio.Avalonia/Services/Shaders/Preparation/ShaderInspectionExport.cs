using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

internal static class ShaderInspectionExport
{
    internal static string FileName(InspectionInput input, string? entry, InspectionOutput output, InspectionDocument document)
    {
        string identity = $"{input.AssetName}_{input.Variant}_{input.Stage}_{entry}_{output}_{document.Profile}";
        var stem = new StringBuilder("shader_");
        foreach (char ch in identity)
            stem.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        using var digest = ShaderDigestBuilder.Create();
        digest.AppendUtf8(identity);
        digest.AppendBytes(input.Bytes.Span);
        digest.AppendBytes(MemoryMarshal.AsBytes(document.Text.AsSpan()));
        return $"{stem}_{digest.Finish()}{document.Extension}";
    }

    internal static async Task<string> SaveAsync(string directory, string fileName, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." || fileName != Path.GetFileName(fileName)
            || fileName.AsSpan().IndexOfAny("/\\:") >= 0 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("A file name without a path is required.");
        var folder = new DirectoryInfo(Path.GetFullPath(directory));
        for (var current = folder; current != null; current = current.Parent)
        {
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Invalid or redirected output directory: {current.FullName}");
        }
        string destination = Path.Combine(folder.FullName, fileName);
        using var lease = await ResourceAccessCoordinator.Shared.AcquireWriteAsync(
            ResourceAccessCoordinator.ExportFileKey(destination), token).ConfigureAwait(false);
        string pending = Path.Combine(folder.FullName, Path.GetRandomFileName());
        bool created = false;
        try
        {
            await using (var stream = new FileStream(pending, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            }))
            {
                created = true;
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false, true));
                await writer.WriteAsync(text.AsMemory(), token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pending, destination, overwrite: false);
            created = false;
            return destination;
        }
        finally
        {
            if (created)
                File.Delete(pending);
        }
    }
}
