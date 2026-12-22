#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AssetStudio;

/// <summary>
/// Structured classification derived from an exception without losing exception type,
/// inner cause, or diagnostic detail.
/// </summary>
public sealed record ClassifiedExceptionDiagnostic(
    AssetOutcomeKind OutcomeKind,
    AssetOperationStatus OperationStatus,
    AssetDiagnosticSeverity Severity,
    string Code,
    AssetOperationStage Stage,
    string Message,
    string ExceptionType,
    string? InnerExceptionSummary,
    string? Detail,
    string? FilePath = null,
    long? PathId = null,
    string? AssetType = null)
{
    public AssetDiagnostic ToAssetDiagnostic(
        string? filePath = null,
        long? pathId = null,
        string? assetType = null)
    {
        var resolvedFilePath = filePath ?? FilePath;
        var resolvedPathId = pathId ?? PathId;
        var resolvedAssetTypeName = assetType ?? AssetType;
        ClassIDType? parsedAssetType = !string.IsNullOrWhiteSpace(resolvedAssetTypeName)
            && Enum.TryParse<ClassIDType>(resolvedAssetTypeName, ignoreCase: true, out var resolvedType)
            && Enum.IsDefined(resolvedType)
                ? resolvedType
                : null;

        return new AssetDiagnostic(
            Code,
            Stage,
            Severity,
            Message,
            FilePath: resolvedFilePath,
            ObjectPathId: resolvedPathId,
            AssetType: parsedAssetType);
    }
}

/// <summary>
/// Shared exception classification, formatting, and duplicate-emission tracking utilities.
/// </summary>
public static class DiagnosticExceptionClassifier
{
    private const string RecordedDiagnosticKey = "AssetStudio.DiagnosticRecorded";
    private const int ErrorDiskFull = unchecked((int)0x80070070);
    private const int ErrorHandleDiskFull = unchecked((int)0x80070027);
    private const int PosixEnospc = 28;
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceHung = unchecked((int)0x887A0006);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);
    private const int DxgiErrorDriverInternalError = unchecked((int)0x887A0020);
    private const int VulkanErrorDeviceLost = -4;

    public static bool IsDiskFullException(Exception? ex)
    {
        if (ex == null)
        {
            return false;
        }

        foreach (var current in EnumerateExceptionChain(ex))
        {
            if (AssetLimitViolation.TryExtract(current, out var code, out _, out _, out _)
                && string.Equals(code, AssetDiagnosticCode.DiskSpaceInsufficient, StringComparison.Ordinal))
            {
                return true;
            }

            if (current.HResult is ErrorDiskFull or ErrorHandleDiskFull or PosixEnospc)
            {
                return true;
            }

            var message = current.Message;
            if (!string.IsNullOrEmpty(message) && ContainsDiskFullMarker(message))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsDeviceLostException(Exception? ex)
    {
        if (ex == null)
        {
            return false;
        }

        foreach (var current in EnumerateExceptionChain(ex))
        {
            if (current.HResult is DxgiErrorDeviceRemoved
                or DxgiErrorDeviceHung
                or DxgiErrorDeviceReset
                or DxgiErrorDriverInternalError)
            {
                return true;
            }

            var typeName = current.GetType().Name;
            if (current.HResult == VulkanErrorDeviceLost
                && typeName.Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var message = current.Message;
            if (!string.IsNullOrEmpty(message) && ContainsDeviceLostMarker(message))
            {
                return true;
            }
        }

        return false;
    }

    public static string FormatExceptionDetails(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var sb = new StringBuilder(256);
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        AppendExceptionDetails(sb, ex, initialDepth: 0, visited);
        return sb.ToString();
    }

    public static string FormatCompactSummary(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var outerType = ex.GetType().Name;
        var outerMessage = string.IsNullOrWhiteSpace(ex.Message)
            ? "No diagnostic message provided."
            : ex.Message.Trim();
        var inner = GetPrimaryInnerException(ex);
        if (inner == null)
        {
            return $"{outerType}: {outerMessage}";
        }

        var innerType = inner.GetType().Name;
        var innerMessage = string.IsNullOrWhiteSpace(inner.Message)
            ? "No diagnostic message provided."
            : inner.Message.Trim();

        if (inner.GetType() == ex.GetType() && string.Equals(innerMessage, outerMessage, StringComparison.Ordinal))
        {
            return $"{outerType}: {outerMessage}";
        }

        return $"{outerType}: {outerMessage} -> {innerType}: {innerMessage}";
    }

    public static ClassifiedExceptionDiagnostic Classify(
        Exception ex,
        AssetOperationStage stage = AssetOperationStage.Read,
        string? contextMessage = null,
        string? filePath = null,
        long? pathId = null,
        string? assetType = null,
        bool isRecoveryOperation = false)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var rawMessage = string.IsNullOrWhiteSpace(ex.Message)
            ? ex.GetType().Name
            : ex.Message.Trim();
        var exceptionType = ex.GetType().FullName ?? ex.GetType().Name;
        var innerSummary = FormatPrimaryInnerSummary(ex);
        var detail = FormatExceptionDetails(ex);

        ClassifiedExceptionDiagnostic Create(
            AssetOutcomeKind outcomeKind,
            AssetOperationStatus operationStatus,
            AssetDiagnosticSeverity severity,
            string code,
            AssetOperationStage resolvedStage,
            string message,
            string? resolvedFilePath = null) =>
            new(
                outcomeKind,
                operationStatus,
                severity,
                code,
                resolvedStage,
                message,
                exceptionType,
                innerSummary,
                detail,
                resolvedFilePath ?? filePath,
                pathId,
                assetType);

        if (IsCancellationException(ex))
        {
            var canceledMessage = string.IsNullOrWhiteSpace(ex.Message)
                ? "Operation was canceled."
                : ex.Message.Trim();
            return Create(
                AssetOutcomeKind.Canceled,
                AssetOperationStatus.Canceled,
                AssetDiagnosticSeverity.Info,
                AssetDiagnosticCode.OperationCanceled,
                stage,
                BuildMessage(contextMessage, canceledMessage));
        }

        if (AssetLimitViolation.TryExtract(ex, out var limitCode, out var limitStage, out var limitPath, out _))
        {
            var limitOutcome = AssetOutcomeExtensions.ToOutcomeKind(limitCode);
            var limitStatus = limitCode is AssetDiagnosticCode.FormatUnsupported or AssetDiagnosticCode.VersionIncompatible
                ? AssetOperationStatus.UnsupportedFormat
                : AssetOperationStatus.Failed;
            return Create(
                limitOutcome,
                limitStatus,
                AssetDiagnosticSeverity.Error,
                limitCode,
                limitStage,
                BuildMessage(contextMessage, rawMessage),
                limitPath);
        }

        if (isRecoveryOperation)
        {
            return Create(
                AssetOutcomeKind.RecoveryFailed,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                AssetDiagnosticCode.RecoveryFailed,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is MemoryPressureException or OutOfMemoryException)
        {
            return Create(
                AssetOutcomeKind.UnavailableResource,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                AssetDiagnosticCode.MemoryPressure,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is TimeoutException)
        {
            return Create(
                AssetOutcomeKind.UnavailableResource,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                AssetDiagnosticCode.TimedOut,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (IsDeviceLostException(ex))
        {
            return Create(
                AssetOutcomeKind.DeviceFailed,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                AssetDiagnosticCode.DeviceLost,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (IsDiskFullException(ex))
        {
            return Create(
                AssetOutcomeKind.IoFailed,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                AssetDiagnosticCode.DiskSpaceInsufficient,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is DllNotFoundException or BadImageFormatException)
        {
            return Create(
                AssetOutcomeKind.MissingDependency,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                AssetDiagnosticCode.DependencyMissing,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            bool isReferenceMissing = stage == AssetOperationStage.ReferenceResolution;
            return Create(
                isReferenceMissing ? AssetOutcomeKind.MissingDependency : AssetOutcomeKind.UnavailableResource,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                isReferenceMissing ? AssetDiagnosticCode.DependencyMissing : AssetDiagnosticCode.ResourceUnavailable,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is UnauthorizedAccessException)
        {
            return Create(
                AssetOutcomeKind.IoFailed,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                AssetDiagnosticCode.PermissionDenied,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is NotSupportedException or PlatformNotSupportedException)
        {
            var code = ex is NotSupportedException
                && rawMessage.Contains("version", StringComparison.OrdinalIgnoreCase)
                && !rawMessage.Contains("UnityArchive", StringComparison.OrdinalIgnoreCase)
                    ? AssetDiagnosticCode.VersionIncompatible
                    : AssetDiagnosticCode.FormatUnsupported;
            return Create(
                AssetOutcomeKind.UnsupportedFormat,
                AssetOperationStatus.UnsupportedFormat,
                AssetDiagnosticSeverity.Error,
                code,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is EndOfStreamException)
        {
            return Create(
                AssetOutcomeKind.InvalidData,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                AssetDiagnosticCode.ReadTruncated,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is InvalidDataException or FormatException)
        {
            var (code, resolvedStage) = ClassifyInvalidData(rawMessage, stage, ex is FormatException);
            return Create(
                AssetOutcomeExtensions.ToOutcomeKind(code),
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                code,
                resolvedStage,
                BuildMessage(contextMessage, rawMessage));
        }

        if (ex is IOException)
        {
            if (rawMessage.Contains("Unsupported compression", StringComparison.OrdinalIgnoreCase))
            {
                return Create(
                    AssetOutcomeKind.UnsupportedFormat,
                    AssetOperationStatus.UnsupportedFormat,
                    AssetDiagnosticSeverity.Error,
                    AssetDiagnosticCode.FormatUnsupported,
                    AssetOperationStage.Decompression,
                    BuildMessage(contextMessage, rawMessage));
            }

            if (stage == AssetOperationStage.Decompression
                || rawMessage.Contains("decompression", StringComparison.OrdinalIgnoreCase)
                || rawMessage.Contains("Lz4", StringComparison.OrdinalIgnoreCase)
                || rawMessage.Contains("Zstd", StringComparison.OrdinalIgnoreCase)
                || rawMessage.Contains("LZMA", StringComparison.OrdinalIgnoreCase))
            {
                return Create(
                    AssetOutcomeKind.InvalidData,
                    AssetOperationStatus.Failed,
                    AssetDiagnosticSeverity.Error,
                    AssetDiagnosticCode.DecompressCorrupt,
                    AssetOperationStage.Decompression,
                    BuildMessage(contextMessage, rawMessage));
            }

            var ioCode = stage is AssetOperationStage.Write or AssetOperationStage.Export
                ? AssetDiagnosticCode.WriteFailed
                : AssetDiagnosticCode.ReadFailed;
            return Create(
                AssetOutcomeKind.IoFailed,
                AssetOperationStatus.Failed,
                AssetDiagnosticSeverity.Error,
                ioCode,
                stage,
                BuildMessage(contextMessage, rawMessage));
        }

        var fallbackCode = stage is AssetOperationStage.Decoding or AssetOperationStage.Export or AssetOperationStage.Rendering
            ? AssetDiagnosticCode.DecodeFailed
            : AssetDiagnosticCode.ReadFailed;
        return Create(
            AssetOutcomeKind.ProcessingFailed,
            AssetOperationStatus.Failed,
            AssetDiagnosticSeverity.Error,
            fallbackCode,
            stage,
            BuildMessage(contextMessage, rawMessage));
    }

    public static void MarkRecorded(Exception? ex)
    {
        if (ex?.Data != null && !ex.Data.IsReadOnly)
        {
            ex.Data[RecordedDiagnosticKey] = true;
        }
    }

    public static bool IsRecorded(Exception? ex) =>
        ex?.Data != null && ex.Data[RecordedDiagnosticKey] is true;

    public static bool TryMarkRecorded(Exception? ex)
    {
        if (ex == null || IsRecorded(ex) || ex.Data == null || ex.Data.IsReadOnly)
        {
            return false;
        }

        ex.Data[RecordedDiagnosticKey] = true;
        return true;
    }

    private static (string Code, AssetOperationStage Stage) ClassifyInvalidData(
        string message,
        AssetOperationStage defaultStage,
        bool isFormatException)
    {
        if (!isFormatException)
        {
            if (message.Contains("TypeTree", StringComparison.OrdinalIgnoreCase)
                && message.Contains("depth", StringComparison.OrdinalIgnoreCase))
            {
                return (AssetDiagnosticCode.TypeTreeDepthExceeded, AssetOperationStage.Decoding);
            }

            if (message.Contains("TypeTree", StringComparison.OrdinalIgnoreCase)
                && (message.Contains("missing", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("empty", StringComparison.OrdinalIgnoreCase)))
            {
                return (AssetDiagnosticCode.TypeTreeMissing, AssetOperationStage.Decoding);
            }

            if ((message.Contains("limit", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("expansion", StringComparison.OrdinalIgnoreCase))
                && (defaultStage == AssetOperationStage.Decompression
                    || message.Contains("LZ4", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("Zstd", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("LZMA", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("decompressed", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("uncompressed", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("blocks info", StringComparison.OrdinalIgnoreCase)))
            {
                return (AssetDiagnosticCode.DecompressLimitExceeded, AssetOperationStage.Decompression);
            }

            if (message.Contains("range", StringComparison.OrdinalIgnoreCase)
                || message.Contains("bounds", StringComparison.OrdinalIgnoreCase)
                || message.Contains("offset", StringComparison.OrdinalIgnoreCase))
            {
                return (AssetDiagnosticCode.ObjectBoundsExceeded, defaultStage);
            }
        }

        if (defaultStage == AssetOperationStage.Decompression)
        {
            return (AssetDiagnosticCode.DecompressCorrupt, defaultStage);
        }

        if (message.Contains("truncated", StringComparison.OrdinalIgnoreCase)
            || message.Contains("unexpected end of stream", StringComparison.OrdinalIgnoreCase))
        {
            return (AssetDiagnosticCode.ReadTruncated, defaultStage);
        }

        return (AssetDiagnosticCode.InvalidData, defaultStage);
    }

    private static string BuildMessage(string? contextMessage, string rawMessage)
    {
        if (string.IsNullOrWhiteSpace(contextMessage))
        {
            return rawMessage;
        }

        var trimmedContext = contextMessage.Trim();
        return string.Equals(trimmedContext, rawMessage, StringComparison.Ordinal)
            ? trimmedContext
            : $"{trimmedContext}: {rawMessage}";
    }

    private static bool ContainsDiskFullMarker(string message) =>
        message.Contains("not enough space on the disk", StringComparison.OrdinalIgnoreCase)
        || message.Contains("no space left on device", StringComparison.OrdinalIgnoreCase)
        || message.Contains("database or disk is full", StringComparison.OrdinalIgnoreCase)
        || message.Contains("SQLITE_FULL", StringComparison.OrdinalIgnoreCase)
        || message.Contains("disk is full", StringComparison.OrdinalIgnoreCase)
        || message.Contains("disk full", StringComparison.OrdinalIgnoreCase)
        || message.Contains("insufficient disk space", StringComparison.OrdinalIgnoreCase)
        || message.Contains("not enough free disk space", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsDeviceLostMarker(string message)
    {
        if (message.Contains("VK_ERROR_DEVICE_LOST", StringComparison.OrdinalIgnoreCase)
            || message.Contains("DXGI_ERROR_DEVICE_REMOVED", StringComparison.OrdinalIgnoreCase)
            || message.Contains("DXGI_ERROR_DEVICE_HUNG", StringComparison.OrdinalIgnoreCase)
            || message.Contains("DXGI_ERROR_DEVICE_RESET", StringComparison.OrdinalIgnoreCase)
            || message.Contains("device lost", StringComparison.OrdinalIgnoreCase)
            || message.Contains("device_lost", StringComparison.OrdinalIgnoreCase)
            || message.Contains("device removed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("device reset", StringComparison.OrdinalIgnoreCase)
            || message.Contains("device hung", StringComparison.OrdinalIgnoreCase)
            || message.Contains("context lost", StringComparison.OrdinalIgnoreCase)
            || message.Contains("graphics context was lost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((message.Contains("vulkan", StringComparison.OrdinalIgnoreCase)
                || message.Contains("vkresult", StringComparison.OrdinalIgnoreCase)
                || message.Contains("vk_error", StringComparison.OrdinalIgnoreCase))
            && ContainsDelimitedToken(message, "-4"))
        {
            return true;
        }

        if (message.Contains("audio device", StringComparison.OrdinalIgnoreCase)
            && (message.Contains("lost", StringComparison.OrdinalIgnoreCase)
                || message.Contains("disconnected", StringComparison.OrdinalIgnoreCase)
                || message.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
                || message.Contains("reset", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (message.Contains("OpenAL", StringComparison.OrdinalIgnoreCase)
            && (message.Contains("device", StringComparison.OrdinalIgnoreCase)
                || message.Contains("context", StringComparison.OrdinalIgnoreCase))
            && (message.Contains("lost", StringComparison.OrdinalIgnoreCase)
                || message.Contains("invalid", StringComparison.OrdinalIgnoreCase)
                || message.Contains("disconnected", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static Exception? GetPrimaryInnerException(Exception ex)
    {
        if (ex is AggregateException agg && agg.InnerExceptions.Count > 0)
        {
            return agg.InnerExceptions[0];
        }

        return ex.InnerException;
    }

    private static string? FormatPrimaryInnerSummary(Exception ex)
    {
        var inner = GetPrimaryInnerException(ex);
        if (inner == null)
        {
            return null;
        }

        var innerMessage = string.IsNullOrWhiteSpace(inner.Message)
            ? "No diagnostic message provided."
            : inner.Message.Trim();
        return $"{inner.GetType().Name}: {innerMessage}";
    }

    private static IEnumerable<Exception> EnumerateExceptionChain(Exception root)
    {
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<Exception>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            yield return current;

            if (current is AggregateException agg)
            {
                for (int i = agg.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    var child = agg.InnerExceptions[i];
                    if (child != null)
                    {
                        stack.Push(child);
                    }
                }
            }

            if (current.InnerException != null)
            {
                stack.Push(current.InnerException);
            }
        }
    }

    private static bool IsCancellationException(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return true;
        }

        if (ex is not AggregateException rootAgg)
        {
            return false;
        }

        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<Exception>();
        stack.Push(rootAgg);
        bool sawCancellation = false;

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is OperationCanceledException)
            {
                sawCancellation = true;
                continue;
            }

            if (current is AggregateException agg)
            {
                if (current.InnerException != null)
                {
                    stack.Push(current.InnerException);
                }

                for (int i = agg.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    var child = agg.InnerExceptions[i];
                    if (child != null)
                    {
                        stack.Push(child);
                    }
                }

                continue;
            }

            return false;
        }

        return sawCancellation;
    }

    private static bool ContainsDelimitedToken(string message, string token)
    {
        int startIndex = 0;
        while (startIndex <= message.Length - token.Length)
        {
            int index = message.IndexOf(token, startIndex, StringComparison.Ordinal);
            if (index < 0)
            {
                return false;
            }

            bool validLeft = index == 0 || !IsTokenWordOrHyphenChar(message[index - 1]);
            int after = index + token.Length;
            bool validRight = after == message.Length || !IsTokenWordOrHyphenChar(message[after]);
            if (validLeft && validRight)
            {
                return true;
            }

            startIndex = index + 1;
        }

        return false;
    }

    private static bool IsTokenWordOrHyphenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-';

    private static void AppendExceptionDetails(
        StringBuilder sb,
        Exception root,
        int initialDepth,
        HashSet<Exception> visited)
    {
        var stack = new Stack<(Exception Exception, int Depth)>();
        stack.Push((root, initialDepth));

        while (stack.Count > 0)
        {
            var (current, depth) = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.AppendLine();
            }

            var typeName = current.GetType().FullName ?? current.GetType().Name;
            var message = string.IsNullOrWhiteSpace(current.Message)
                ? "No diagnostic message provided."
                : current.Message.Trim();
            sb.Append('[')
              .Append(depth.ToString(CultureInfo.InvariantCulture))
              .Append("] ")
              .Append(typeName)
              .Append(" (HResult=0x")
              .Append(current.HResult.ToString("X8", CultureInfo.InvariantCulture))
              .Append("): ")
              .Append(message);

            if (!string.IsNullOrWhiteSpace(current.StackTrace))
            {
                sb.AppendLine();
                sb.Append(current.StackTrace);
            }

            if (current is AggregateException agg)
            {
                if (current.InnerException != null)
                {
                    stack.Push((current.InnerException, depth + 1));
                }

                for (int i = agg.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    var child = agg.InnerExceptions[i];
                    if (child != null)
                    {
                        stack.Push((child, depth + 1));
                    }
                }
            }
            else if (current.InnerException != null)
            {
                stack.Push((current.InnerException, depth + 1));
            }
        }
    }
}
