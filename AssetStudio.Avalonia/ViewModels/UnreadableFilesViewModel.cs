using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class UnreadableFileEntry
    {
        public UnreadableFileEntry(string path, string displayPath, string reason, string details)
        {
            Path = path;
            DisplayPath = displayPath;
            Reason = reason;
            Details = details;
        }

        public string Path { get; }

        public string DisplayPath { get; }

        public string Reason { get; }

        public string Details { get; }
    }

    public sealed class UnreadableFilesViewModel : ViewModelBase
    {
        private const int AsyncPublishThreshold = 256;
        private static readonly StringComparer PathComparer =
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        private readonly object _pendingLock = new();
        private readonly Dictionary<string, AssetDiagnostic> _pending = new(PathComparer);
        private readonly RelayCommand _showCommand;
        private readonly AsyncRelayCommand _copyCommand;
        private readonly RelayCommand _closeCommand;
        private string? _rootFolder;
        private long _publishGeneration;
        private IReadOnlyList<UnreadableFileEntry> _entries = Array.Empty<UnreadableFileEntry>();
        private IReadOnlyList<AssetDiagnostic> _publishedFailures = Array.Empty<AssetDiagnostic>();

        public UnreadableFilesViewModel()
        {
            _showCommand = new RelayCommand(() => ShowRequested?.Invoke(), () => HasFiles);
            _copyCommand = new AsyncRelayCommand(CopyListAsync);
            _closeCommand = new RelayCommand(() => RequestClose?.Invoke());
        }

        public event Action? ShowRequested;

        public event Action? RequestClose;

        public Func<string, Task>? CopyToClipboardAsync { get; set; }

        public IReadOnlyList<UnreadableFileEntry> Entries => _entries;

        public IReadOnlyList<AssetDiagnostic> PublishedFailures => _publishedFailures;

        public int FileCount => _entries.Count;

        public bool HasFiles => _entries.Count > 0;

        public string StatusText => _entries.Count == 1 ? "1 file could not be read" : $"{_entries.Count:N0} files could not be read";

        public string Title => StatusText;

        public string Summary => "These files were skipped while loading. Everything else was loaded.";

        public ICommand ShowCommand => _showCommand;

        public ICommand CopyCommand => _copyCommand;

        public ICommand CloseCommand => _closeCommand;

        public void BeginLoad(string? rootFolder)
        {
            Interlocked.Increment(ref _publishGeneration);
            lock (_pendingLock)
            {
                _pending.Clear();
                _rootFolder = string.IsNullOrWhiteSpace(rootFolder) ? null : System.IO.Path.GetFullPath(rootFolder);
            }

            _publishedFailures = Array.Empty<AssetDiagnostic>();
            SetEntries(Array.Empty<UnreadableFileEntry>());
        }

        public void Record(AssetDiagnostic diagnostic)
        {
            if (diagnostic == null
                || diagnostic.Severity != AssetDiagnosticSeverity.Error
                || string.IsNullOrWhiteSpace(diagnostic.FilePath))
            {
                return;
            }

            lock (_pendingLock)
            {
                _pending.TryAdd(diagnostic.FilePath, diagnostic);
            }
        }

        public void Publish()
        {
            var generation = Interlocked.Increment(ref _publishGeneration);
            string? rootFolder;
            AssetDiagnostic[] failures;
            lock (_pendingLock)
            {
                rootFolder = _rootFolder;
                failures = _pending.Values.ToArray();
            }

            var syncContext = SynchronizationContext.Current;
            if (failures.Length >= AsyncPublishThreshold && syncContext != null)
            {
                _ = Task.Run(() =>
                {
                    var sorted = BuildSortedEntries(failures, rootFolder);
                    if (generation != Volatile.Read(ref _publishGeneration))
                    {
                        return;
                    }

                    syncContext.Post(_ =>
                    {
                        if (generation != Volatile.Read(ref _publishGeneration))
                        {
                            return;
                        }

                        _publishedFailures = failures;
                        SetEntries(sorted);
                    }, null);
                });
                return;
            }

            var entries = BuildSortedEntries(failures, rootFolder);
            _publishedFailures = failures;
            SetEntries(entries);
        }

        private static UnreadableFileEntry[] BuildSortedEntries(AssetDiagnostic[] failures, string? rootFolder)
        {
            var entries = new UnreadableFileEntry[failures.Length];
            for (var i = 0; i < failures.Length; i++)
            {
                var d = failures[i];
                entries[i] = new UnreadableFileEntry(
                    d.FilePath!,
                    DisplayPathFor(d.FilePath!, rootFolder),
                    ReasonFor(d.Code),
                    d.Message);
            }

            Array.Sort(entries, static (a, b) => PathComparer.Compare(a.DisplayPath, b.DisplayPath));
            return entries;
        }

        public string BuildListText()
        {
            var text = new StringBuilder();
            foreach (var entry in _entries)
            {
                text.Append(entry.DisplayPath).Append('\t').Append(entry.Reason).Append('\t').AppendLine(entry.Details);
            }

            return text.ToString();
        }

        public static string ReasonFor(string code)
        {
            return code switch
            {
                AssetDiagnosticCode.ReadTruncated
                    or AssetDiagnosticCode.ReadFailed
                    or AssetDiagnosticCode.DecompressCorrupt => "Damaged or incomplete",
                AssetDiagnosticCode.NestedVolumeExceeded => "Unpacks to far more than its own size, like a zip bomb",
                AssetDiagnosticCode.DiskSpaceInsufficient => "Not enough free disk space to unpack it",
                AssetDiagnosticCode.NestingDepthExceeded => "Archives nested too deeply",
                AssetDiagnosticCode.FormatUnsupported
                    or AssetDiagnosticCode.VersionIncompatible => "Unsupported format or version",
                AssetDiagnosticCode.DecompressLimitExceeded
                    or AssetDiagnosticCode.LimitExceeded
                    or AssetDiagnosticCode.ObjectBoundsExceeded
                    or AssetDiagnosticCode.TypeTreeDepthExceeded => "Goes beyond a safety limit",
                AssetDiagnosticCode.Skipped => "Skipped",
                AssetDiagnosticCode.DependencyMissing => "A required dependency or companion file is missing",
                AssetDiagnosticCode.ResourceUnavailable => "The file or resource could not be accessed",
                AssetDiagnosticCode.PermissionDenied => "Permission denied while reading the file",
                AssetDiagnosticCode.InvalidData => "Damaged or invalid data",
                AssetDiagnosticCode.DeviceFailed => "Required hardware device failed",
                AssetDiagnosticCode.DeviceLost => "Required hardware device was lost or disconnected",
                AssetDiagnosticCode.RecoveryFailed => "Recovery failed for this file",
                AssetDiagnosticCode.MemoryPressure => "Not enough available memory to read it",
                AssetDiagnosticCode.TimedOut => "Timed out while reading the file",
                _ => "Could not be read"
            };
        }

        private static string DisplayPathFor(string path, string? rootFolder)
        {
            if (rootFolder == null)
            {
                return path;
            }

            string fullPath;
            try
            {
                fullPath = System.IO.Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException)
            {
                return path;
            }

            var relative = System.IO.Path.GetRelativePath(rootFolder, fullPath);
            return relative.StartsWith("..", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(relative)
                ? fullPath
                : relative;
        }

        private void SetEntries(IReadOnlyList<UnreadableFileEntry> entries)
        {
            var hadFiles = HasFiles;
            _entries = entries;
            OnPropertyChanged(nameof(Entries));
            OnPropertyChanged(nameof(FileCount));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(Title));
            if (hadFiles != HasFiles)
            {
                OnPropertyChanged(nameof(HasFiles));
                _showCommand.NotifyCanExecuteChanged();
            }
        }

        private Task CopyListAsync()
        {
            var copy = CopyToClipboardAsync;
            return copy == null ? Task.CompletedTask : copy(BuildListText());
        }
    }
}
