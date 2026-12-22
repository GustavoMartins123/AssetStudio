#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class ExternalAudioPreviewPreparationResult
    {
        public bool Success { get; init; }
        public string StreamId { get; init; } = string.Empty;
        public byte[]? WavBytes { get; init; }
        public string SuggestedExtension { get; init; } = ".wav";
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public int BitsPerSample { get; init; }
        public double PreviewDurationSeconds { get; init; }
        public double OriginalDurationSeconds { get; init; }
        public bool IsTruncated { get; init; }
        public string SummaryText { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class ExternalVideoPreviewPreparationResult
    {
        public bool Success { get; init; }
        public string? PreviewFilePath { get; init; }
        public bool IsTemporaryFile { get; init; }
        public string? TempDirectory { get; init; }
        public string? TrackId { get; init; }
        public string SummaryText { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class ExternalExportFailure
    {
        public ExternalExportFailure(string resourceName, string filePath, string errorMessage)
        {
            ResourceName = resourceName;
            FilePath = filePath;
            ErrorMessage = errorMessage;
        }

        public string ResourceName { get; }
        public string FilePath { get; }
        public string ErrorMessage { get; }
    }

    public sealed class ExternalBatchExportSummary
    {
        public bool Success { get; init; }
        public string OutputDirectory { get; init; } = string.Empty;
        public int ProcessedResourceCount { get; init; }
        public int SucceededResourceCount { get; init; }
        public int FailedResourceCount { get; init; }
        public int ExportedFileCount { get; init; }
        public int SkippedStreamCount { get; init; }
        public IReadOnlyList<string> ExportedFilePaths { get; init; } = Array.Empty<string>();
        public IReadOnlyList<ExternalExportFailure> Failures { get; init; } = Array.Empty<ExternalExportFailure>();
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
        public string SummaryMessage { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
    }

    public sealed class ExternalSingleStreamExportResult
    {
        public bool Success { get; init; }
        public string StreamId { get; init; } = string.Empty;
        public string? OutputPath { get; init; }
        public long OutputSizeBytes { get; init; }
        public bool LoopChunkWritten { get; init; }
        public string? ErrorMessage { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }
}
