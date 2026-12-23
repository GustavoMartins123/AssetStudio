#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum MonoBehaviourEditorDialogOutcome
    {
        Cancelled,
        SaveImmediate,
        AddToBatchQueue
    }

    public sealed record MonoBehaviourExtractedField(
        string FieldPath,
        string FieldType,
        string OriginalValueText,
        bool IsBool);

    public sealed record MonoBehaviourFieldExtractionResult(
        IReadOnlyList<MonoBehaviourExtractedField> Fields,
        int SkippedUnsupportedCount,
        bool WasTruncated);

    public sealed class MonoBehaviourFieldRowViewModel : ViewModelBase
    {
        private readonly Action _onChanged;
        private string _currentValueText;
        private bool _currentBoolValue;
        private string? _validationError;
        private bool _suppressSync;

        public MonoBehaviourFieldRowViewModel(MonoBehaviourExtractedField field, Action onChanged)
        {
            ArgumentNullException.ThrowIfNull(field);
            _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

            FieldPath = field.FieldPath;
            FieldType = field.FieldType;
            IsBool = field.IsBool;
            OriginalValueText = field.IsBool ? NormalizeBoolText(field.OriginalValueText) : field.OriginalValueText;
            _currentValueText = OriginalValueText;
            _currentBoolValue = field.IsBool && string.Equals(OriginalValueText, "true", StringComparison.OrdinalIgnoreCase);

            ResetCommand = new RelayCommand(ResetToOriginal, () => IsModified || HasValidationError);
        }

        public string FieldPath { get; }

        public string FieldType { get; }

        public string OriginalValueText { get; }

        public bool IsBool { get; }

        public bool IsNotBool => !IsBool;

        public string CurrentValueText
        {
            get => _currentValueText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _currentValueText, next) || _suppressSync)
                {
                    return;
                }

                ValidateValue();
                if (IsBool && !HasValidationError)
                {
                    bool parsed = ParseBoolText(next);
                    _suppressSync = true;
                    try
                    {
                        SetProperty(ref _currentBoolValue, parsed, nameof(CurrentBoolValue));
                    }
                    finally
                    {
                        _suppressSync = false;
                    }
                }

                NotifyStateChanged();
            }
        }

        public bool CurrentBoolValue
        {
            get => _currentBoolValue;
            set
            {
                if (!IsBool || !SetProperty(ref _currentBoolValue, value) || _suppressSync)
                {
                    return;
                }

                _suppressSync = true;
                try
                {
                    _currentValueText = value ? "true" : "false";
                    ValidationError = null;
                }
                finally
                {
                    _suppressSync = false;
                }

                OnPropertyChanged(nameof(CurrentValueText));
                NotifyStateChanged();
            }
        }

        public string? ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrEmpty(_validationError);

        public bool IsModified => !HasValidationError && !ValuesEquivalent(FieldType, OriginalValueText, _currentValueText);

        public string StatusBadgeText => IsModified ? "Modified" : string.Empty;

        public bool HasStatusBadge => IsModified;

        public RelayCommand ResetCommand { get; }

        public string NormalizedPatchValueText => IsBool
            ? (_currentBoolValue ? "true" : "false")
            : _currentValueText;

        public void ResetToOriginal()
        {
            _suppressSync = true;
            try
            {
                _currentValueText = OriginalValueText;
                _currentBoolValue = IsBool && string.Equals(OriginalValueText, "true", StringComparison.OrdinalIgnoreCase);
                ValidationError = null;
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(CurrentValueText));
            OnPropertyChanged(nameof(CurrentBoolValue));
            NotifyStateChanged();
        }

        public void SetImportedValue(string valueText)
        {
            string normalized = IsBool && TryValidateScalar(FieldType, valueText, out _)
                ? NormalizeBoolText(valueText)
                : (valueText ?? string.Empty);

            _suppressSync = true;
            try
            {
                _currentValueText = normalized;
                ValidateValue();
                if (IsBool && !HasValidationError)
                {
                    _currentBoolValue = ParseBoolText(normalized);
                }
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(CurrentValueText));
            OnPropertyChanged(nameof(CurrentBoolValue));
            NotifyStateChanged();
        }

        private void ValidateValue()
        {
            ValidationError = TryValidateScalar(FieldType, _currentValueText, out string? error)
                ? null
                : $"Field '{FieldPath}' ({FieldType}): {error}";
        }

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(IsModified));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(HasStatusBadge));
            ResetCommand.NotifyCanExecuteChanged();
            _onChanged();
        }

        internal static bool TryValidateScalar(string fieldType, string text, out string? error)
        {
            error = null;
            var inv = CultureInfo.InvariantCulture;
            string trimmed = (text ?? string.Empty).Trim();

            switch (fieldType)
            {
                case "SInt8":
                    if (sbyte.TryParse(trimmed, NumberStyles.Integer, inv, out _)) return true;
                    error = "expected signed 8-bit integer (-128..127).";
                    return false;
                case "UInt8":
                    if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)
                        || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
                        || byte.TryParse(trimmed, NumberStyles.Integer, inv, out _))
                    {
                        return true;
                    }
                    error = "expected unsigned 8-bit integer (0..255).";
                    return false;
                case "char":
                    if ((text ?? string.Empty).Length == 1) return true;
                    error = "expected exactly one character.";
                    return false;
                case "short":
                case "SInt16":
                    if (short.TryParse(trimmed, NumberStyles.Integer, inv, out _)) return true;
                    error = "expected signed 16-bit integer.";
                    return false;
                case "UInt16":
                case "unsigned short":
                    if (ushort.TryParse(trimmed, NumberStyles.Integer, inv, out _)) return true;
                    error = "expected unsigned 16-bit integer.";
                    return false;
                case "int":
                case "SInt32":
                    if (int.TryParse(trimmed, NumberStyles.Integer, inv, out _)) return true;
                    error = "expected signed 32-bit integer.";
                    return false;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    if (uint.TryParse(trimmed, NumberStyles.Integer, inv, out _)) return true;
                    error = "expected unsigned 32-bit integer.";
                    return false;
                case "long long":
                case "SInt64":
                    if (long.TryParse(trimmed, NumberStyles.Integer, inv, out _)) return true;
                    error = "expected signed 64-bit integer.";
                    return false;
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    if (ulong.TryParse(trimmed, NumberStyles.Integer, inv, out _)) return true;
                    error = "expected unsigned 64-bit integer.";
                    return false;
                case "float":
                    if (float.TryParse(trimmed, NumberStyles.Float, inv, out float f) && float.IsFinite(f)) return true;
                    error = "expected finite floating-point number.";
                    return false;
                case "double":
                    if (double.TryParse(trimmed, NumberStyles.Float, inv, out double d) && double.IsFinite(d)) return true;
                    error = "expected finite double-precision number.";
                    return false;
                case "bool":
                    if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)
                        || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
                        || trimmed == "1"
                        || trimmed == "0")
                    {
                        return true;
                    }
                    error = "expected true or false.";
                    return false;
                case "string":
                    return true;
                default:
                    error = $"unsupported field type '{fieldType}'.";
                    return false;
            }
        }

        private static bool ValuesEquivalent(string fieldType, string originalText, string currentText)
        {
            var inv = CultureInfo.InvariantCulture;
            string orig = originalText.Trim();
            string cur = currentText.Trim();

            return fieldType switch
            {
                "string" or "char" => string.Equals(originalText, currentText, StringComparison.Ordinal),
                "bool" => ParseBoolText(orig) == ParseBoolText(cur),
                "SInt8" => sbyte.TryParse(orig, NumberStyles.Integer, inv, out var a) && sbyte.TryParse(cur, NumberStyles.Integer, inv, out var b) && a == b,
                "UInt8" => ParseUInt8(orig, out var a) && ParseUInt8(cur, out var b) && a == b,
                "short" or "SInt16" => short.TryParse(orig, NumberStyles.Integer, inv, out var a) && short.TryParse(cur, NumberStyles.Integer, inv, out var b) && a == b,
                "UInt16" or "unsigned short" => ushort.TryParse(orig, NumberStyles.Integer, inv, out var a) && ushort.TryParse(cur, NumberStyles.Integer, inv, out var b) && a == b,
                "int" or "SInt32" => int.TryParse(orig, NumberStyles.Integer, inv, out var a) && int.TryParse(cur, NumberStyles.Integer, inv, out var b) && a == b,
                "UInt32" or "unsigned int" or "Type*" => uint.TryParse(orig, NumberStyles.Integer, inv, out var a) && uint.TryParse(cur, NumberStyles.Integer, inv, out var b) && a == b,
                "long long" or "SInt64" => long.TryParse(orig, NumberStyles.Integer, inv, out var a) && long.TryParse(cur, NumberStyles.Integer, inv, out var b) && a == b,
                "UInt64" or "unsigned long long" or "FileSize" => ulong.TryParse(orig, NumberStyles.Integer, inv, out var a) && ulong.TryParse(cur, NumberStyles.Integer, inv, out var b) && a == b,
                "float" => float.TryParse(orig, NumberStyles.Float, inv, out var a) && float.TryParse(cur, NumberStyles.Float, inv, out var b)
                    && BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b),
                "double" => double.TryParse(orig, NumberStyles.Float, inv, out var a) && double.TryParse(cur, NumberStyles.Float, inv, out var b)
                    && BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b),
                _ => string.Equals(originalText, currentText, StringComparison.Ordinal)
            };
        }

        private static bool ParseBoolText(string text)
        {
            string trimmed = text.Trim();
            return trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed == "1";
        }

        private static string NormalizeBoolText(string text) => ParseBoolText(text) ? "true" : "false";

        private static bool ParseUInt8(string text, out byte value)
        {
            if (text.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                value = 1;
                return true;
            }
            if (text.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                value = 0;
                return true;
            }
            return byte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
    }

    public sealed class MonoBehaviourEditorViewModel : ViewModelBase, IDisposable
    {
        public const int DefaultMaxExtractedFields = 5000;
        private const int SearchDebounceMilliseconds = 120;
        private const int OffUiFilterThreshold = 256;

        private readonly BulkObservableCollection<MonoBehaviourFieldRowViewModel> _fields;
        private readonly BulkObservableCollection<MonoBehaviourFieldRowViewModel> _filteredFields;
        private readonly SynchronizationContext? _uiContext;
        private CancellationTokenSource? _filterCts;
        private long _filterGeneration;
        private bool _disposed;

        private bool _isDockedMode;
        private string _searchText = string.Empty;
        private string _searchTextInput = string.Empty;
        private bool _showModifiedOnly;
        private int _pendingChangeCount;
        private bool _hasValidationErrors;
        private string _validationSummaryText = string.Empty;
        private string _summaryText = "No pending changes — edit any field below.";
        private string _statusText = "Ready. Original files are never modified.";
        private bool _suppressUpdates;

        public MonoBehaviourEditorViewModel(
            string assetName,
            string scriptOrClassName,
            long pathId,
            TypeTree typeTree,
            OrderedDictionary parsedValues,
            int maxFields = DefaultMaxExtractedFields)
            : this(
                assetName,
                scriptOrClassName,
                pathId,
                ExtractEditableFields(typeTree, parsedValues, maxFields))
        {
        }

        public MonoBehaviourEditorViewModel(
            string assetName,
            string scriptOrClassName,
            long pathId,
            MonoBehaviourFieldExtractionResult extraction)
        {
            ArgumentNullException.ThrowIfNull(extraction);

            AssetName = string.IsNullOrWhiteSpace(assetName)
                ? string.Create(CultureInfo.InvariantCulture, $"MonoBehaviour #{pathId}")
                : assetName.Trim();
            ScriptOrClassName = string.IsNullOrWhiteSpace(scriptOrClassName) ? "MonoBehaviour" : scriptOrClassName.Trim();
            PathId = pathId;
            SkippedUnsupportedCount = extraction.SkippedUnsupportedCount;
            WasTruncated = extraction.WasTruncated;

            _uiContext = SynchronizationContext.Current;
            _fields = new BulkObservableCollection<MonoBehaviourFieldRowViewModel>();
            _filteredFields = new BulkObservableCollection<MonoBehaviourFieldRowViewModel>();
            Fields = _fields;
            FilteredFields = _filteredFields;

            var initialRows = new List<MonoBehaviourFieldRowViewModel>(extraction.Fields.Count);
            foreach (var f in extraction.Fields)
            {
                initialRows.Add(new MonoBehaviourFieldRowViewModel(f, OnRowChanged));
            }

            _fields.ReplaceAll(initialRows);

            ImportJsonCommand = new AsyncRelayCommand(ImportJsonInteractiveAsync);
            ExportJsonCommand = new AsyncRelayCommand(ExportJsonInteractiveAsync, () => CanSave);
            ResetAllCommand = new RelayCommand(ResetAll, () => PendingChangeCount > 0 || HasValidationErrors);
            QueueCommand = new RelayCommand(QueueAndClose, () => CanSave);
            SaveCommand = new RelayCommand(SaveAndClose, () => CanSave);
            CancelCommand = new RelayCommand(CancelAndClose);

            RebuildFilteredFields();
            RecalculateSummary();
        }

        public event Action<bool>? RequestClose;

        public event Action? EditsChanged;

        public Func<string, Task<string?>>? PickImportPatchFileAsync { get; set; }

        public Func<string, string, Task<string?>>? PickExportJsonFileAsync { get; set; }

        public Func<string, string, Task>? ShowMessageAsync { get; set; }

        public string AssetName { get; }

        public string ScriptOrClassName { get; }

        public long PathId { get; }

        public bool IsDockedMode
        {
            get => _isDockedMode;
            set
            {
                if (SetProperty(ref _isDockedMode, value))
                {
                    OnPropertyChanged(nameof(IsDialogMode));
                }
            }
        }

        public bool IsDialogMode => !_isDockedMode;

        public int SkippedUnsupportedCount { get; }

        public bool WasTruncated { get; }

        public string DialogTitle => string.Create(CultureInfo.InvariantCulture, $"Visual MonoBehaviour Editor — {AssetName} (PathID {PathId})");

        public string HeaderTitle => AssetName;

        public string HeaderSubtitle => string.Create(
            CultureInfo.InvariantCulture,
            $"Script: {ScriptOrClassName}  ·  PathID {PathId}  ·  {Fields.Count} editable field(s)");

        public string SafetyNoticeText => "Edits produce a verified copy + .bak — original files are never overwritten.";

        public bool HasExtractionNote => SkippedUnsupportedCount > 0 || WasTruncated;

        public string ExtractionNoteText
        {
            get
            {
                if (SkippedUnsupportedCount > 0 && WasTruncated)
                {
                    return string.Create(
                        CultureInfo.InvariantCulture,
                        $"Note: {SkippedUnsupportedCount} unsupported field(s) (TypelessData/map/ManagedReference) were preserved untouched, and display was capped at {Fields.Count} fields.");
                }
                if (SkippedUnsupportedCount > 0)
                {
                    return string.Create(
                        CultureInfo.InvariantCulture,
                        $"Note: {SkippedUnsupportedCount} complex field(s) (TypelessData/map/ManagedReference) are hidden and preserved verbatim.");
                }
                if (WasTruncated)
                {
                    return string.Create(
                        CultureInfo.InvariantCulture,
                        $"Note: large MonoBehaviour truncated to the first {Fields.Count} editable fields; use Import Patch... for fields beyond the cap.");
                }
                return string.Empty;
            }
        }

        public ObservableCollection<MonoBehaviourFieldRowViewModel> Fields { get; }

        public ObservableCollection<MonoBehaviourFieldRowViewModel> FilteredFields { get; }

        public bool HasNoFilteredFields => FilteredFields.Count == 0;

        public string SearchText
        {
            get => _searchText;
            set
            {
                string next = value ?? string.Empty;
                CancelPendingFilter();
                bool inputChanged = SetProperty(ref _searchTextInput, next, nameof(SearchTextInput));
                if (SetProperty(ref _searchText, next) || inputChanged)
                {
                    RebuildFilteredFields();
                }
            }
        }

        public string SearchTextInput
        {
            get => _searchTextInput;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _searchTextInput, next))
                {
                    return;
                }

                ScheduleDebouncedFilter(next);
            }
        }

        public void FlushPendingFilter()
        {
            CancelPendingFilter();
            if (!string.Equals(_searchText, _searchTextInput, StringComparison.Ordinal))
            {
                _searchText = _searchTextInput;
                OnPropertyChanged(nameof(SearchText));
            }

            RebuildFilteredFields();
        }

        public bool ShowModifiedOnly
        {
            get => _showModifiedOnly;
            set
            {
                if (SetProperty(ref _showModifiedOnly, value))
                {
                    FlushPendingFilter();
                }
            }
        }

        public int PendingChangeCount
        {
            get => _pendingChangeCount;
            private set => SetProperty(ref _pendingChangeCount, value);
        }

        public bool HasValidationErrors
        {
            get => _hasValidationErrors;
            private set => SetProperty(ref _hasValidationErrors, value);
        }

        public string ValidationSummaryText
        {
            get => _validationSummaryText;
            private set => SetProperty(ref _validationSummaryText, value);
        }

        public string SummaryText
        {
            get => _summaryText;
            private set => SetProperty(ref _summaryText, value);
        }

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value ?? string.Empty);
        }

        public bool CanSave => PendingChangeCount > 0 && !HasValidationErrors;

        public IReadOnlyList<MonoBehaviourFieldPatch>? ConfirmedPatches { get; private set; }

        public MonoBehaviourEditorDialogOutcome Outcome { get; private set; } = MonoBehaviourEditorDialogOutcome.Cancelled;

        public AsyncRelayCommand ImportJsonCommand { get; }

        public AsyncRelayCommand ExportJsonCommand { get; }

        public RelayCommand ResetAllCommand { get; }

        public RelayCommand QueueCommand { get; }

        public RelayCommand SaveCommand { get; }

        public RelayCommand CancelCommand { get; }

        /// <summary>
        /// Walks a MonoBehaviour <see cref="TypeTree"/> alongside its parsed <see cref="OrderedDictionary"/>
        /// using the exact field-path syntax accepted by <see cref="MonoBehaviourFieldEditor"/>
        /// (<c>field</c>, <c>nested.field</c>, <c>array[0]</c>, <c>array[0].field</c>), safely skipping
        /// unsupported <c>TypelessData</c>, <c>map</c>, <c>ReferencedObject</c>, and jagged-array nodes.
        /// </summary>
        public static MonoBehaviourFieldExtractionResult ExtractEditableFields(
            TypeTree typeTree,
            OrderedDictionary parsedValues,
            int maxFields = DefaultMaxExtractedFields)
        {
            ArgumentNullException.ThrowIfNull(typeTree);
            ArgumentNullException.ThrowIfNull(parsedValues);
            if (maxFields <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxFields), "Max fields must be positive.");
            }

            var nodes = typeTree.m_Nodes;
            if (nodes == null || nodes.Count <= 1)
            {
                return new MonoBehaviourFieldExtractionResult(Array.Empty<MonoBehaviourExtractedField>(), 0, false);
            }

            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            var fields = new List<MonoBehaviourExtractedField>();
            int skippedUnsupported = 0;
            bool truncated = false;

            for (int i = 1; i < nodes.Count; i++)
            {
                ExtractNode(
                    nodes,
                    nextSibling,
                    ref i,
                    parentPath: string.Empty,
                    container: parsedValues,
                    fields,
                    maxFields,
                    ref skippedUnsupported,
                    ref truncated,
                    depth: 0);
            }

            return new MonoBehaviourFieldExtractionResult(fields, skippedUnsupported, truncated);
        }

        public IReadOnlyList<MonoBehaviourFieldPatch> BuildPatches()
        {
            if (HasValidationErrors)
            {
                return Array.Empty<MonoBehaviourFieldPatch>();
            }

            var patches = new List<MonoBehaviourFieldPatch>();
            foreach (var row in Fields)
            {
                if (row.IsModified)
                {
                    patches.Add(new MonoBehaviourFieldPatch(row.FieldPath, row.NormalizedPatchValueText));
                }
            }

            return patches;
        }

        public (int AppliedCount, IReadOnlyList<string> UnmatchedPaths) ApplyPatches(IReadOnlyList<MonoBehaviourFieldPatch> patches)
        {
            ArgumentNullException.ThrowIfNull(patches);

            var byPath = Fields.ToDictionary(static f => f.FieldPath, StringComparer.Ordinal);
            var unmatched = new List<string>();
            int applied = 0;

            _suppressUpdates = true;
            try
            {
                foreach (var patch in patches)
                {
                    string key = patch.FieldPath.Trim();
                    if (byPath.TryGetValue(key, out var row))
                    {
                        row.SetImportedValue(patch.ValueText);
                        applied++;
                    }
                    else
                    {
                        unmatched.Add(key);
                    }
                }
            }
            finally
            {
                _suppressUpdates = false;
            }

            RebuildFilteredFields();
            RecalculateSummary();
            EditsChanged?.Invoke();
            return (applied, unmatched);
        }

        public (int AppliedCount, IReadOnlyList<string> UnmatchedPaths) ApplyPatchesFromFile(string patchFilePath)
        {
            var patches = EditPatchFiles.ParseMonoBehaviourPatchesFromFile(patchFilePath);
            var result = ApplyPatches(patches);
            StatusText = result.UnmatchedPaths.Count == 0
                ? $"Imported {result.AppliedCount} field patch(es) from {Path.GetFileName(patchFilePath)}."
                : $"Imported {result.AppliedCount} field patch(es) ({result.UnmatchedPaths.Count} path(s) not found in this MonoBehaviour).";
            return result;
        }

        public void ExportPatchesToJsonFile(string jsonPath)
        {
            if (string.IsNullOrWhiteSpace(jsonPath))
            {
                throw new ArgumentException("Export JSON path is required.", nameof(jsonPath));
            }

            var patches = BuildPatches();
            if (patches.Count == 0)
            {
                throw new InvalidOperationException("No valid pending field edits to export.");
            }

            var rowsByPath = Fields.ToDictionary(static f => f.FieldPath, StringComparer.Ordinal);
            string fullPath = Path.GetFullPath(jsonPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

            writer.WriteStartObject();
            var inv = CultureInfo.InvariantCulture;
            foreach (var patch in patches)
            {
                string fieldType = rowsByPath.TryGetValue(patch.FieldPath, out var row) ? row.FieldType : "string";
                WriteTypedJsonProperty(writer, patch.FieldPath, fieldType, patch.ValueText, inv);
            }
            writer.WriteEndObject();
            writer.Flush();

            StatusText = $"Exported {patches.Count} field patch(es) to {Path.GetFileName(fullPath)}.";
        }

        public void ResetAll()
        {
            _suppressUpdates = true;
            try
            {
                foreach (var row in Fields)
                {
                    row.ResetToOriginal();
                }
            }
            finally
            {
                _suppressUpdates = false;
            }

            RebuildFilteredFields();
            RecalculateSummary();
            StatusText = "Reset all MonoBehaviour fields to original values.";
            EditsChanged?.Invoke();
        }

        private void OnRowChanged()
        {
            if (_suppressUpdates)
            {
                return;
            }

            RecalculateSummary();
            EditsChanged?.Invoke();
        }

        private void RebuildFilteredFields()
        {
            var matched = ComputeFilteredFields(_fields.ToArray(), _searchText, _showModifiedOnly, CancellationToken.None);
            _filteredFields.ReplaceAll(matched);
            OnPropertyChanged(nameof(HasNoFilteredFields));
        }

        private void ScheduleDebouncedFilter(string query)
        {
            CancelPendingFilter();
            if (_disposed)
            {
                return;
            }

            long generation = Interlocked.Increment(ref _filterGeneration);
            var cts = new CancellationTokenSource();
            _filterCts = cts;
            bool showModifiedOnly = _showModifiedOnly;
            var snapshot = _fields.ToArray();
            _ = RunDebouncedFilterAsync(snapshot, query, showModifiedOnly, generation, cts);
        }

        private async Task RunDebouncedFilterAsync(
            MonoBehaviourFieldRowViewModel[] snapshot,
            string query,
            bool showModifiedOnly,
            long generation,
            CancellationTokenSource cts)
        {
            var ct = cts.Token;
            try
            {
                await Task.Delay(SearchDebounceMilliseconds, ct).ConfigureAwait(false);
                List<MonoBehaviourFieldRowViewModel> matched = snapshot.Length >= OffUiFilterThreshold
                    ? await Task.Run(() => ComputeFilteredFields(snapshot, query, showModifiedOnly, ct), ct).ConfigureAwait(false)
                    : ComputeFilteredFields(snapshot, query, showModifiedOnly, ct);

                if (_disposed || generation != Volatile.Read(ref _filterGeneration))
                {
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    if (_disposed || generation != Volatile.Read(ref _filterGeneration))
                    {
                        return;
                    }

                    _searchText = query;
                    OnPropertyChanged(nameof(SearchText));
                    _filteredFields.ReplaceAll(matched);
                    OnPropertyChanged(nameof(HasNoFilteredFields));
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _filterCts, null, cts), cts))
                {
                    cts.Dispose();
                }
            }
        }

        private static List<MonoBehaviourFieldRowViewModel> ComputeFilteredFields(
            IReadOnlyList<MonoBehaviourFieldRowViewModel> source,
            string searchText,
            bool showModifiedOnly,
            CancellationToken cancellationToken)
        {
            string q = searchText.Trim();
            var matched = new List<MonoBehaviourFieldRowViewModel>(q.Length == 0 && !showModifiedOnly ? source.Count : Math.Min(source.Count, 64));
            for (int i = 0; i < source.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = source[i];
                if (showModifiedOnly && !row.IsModified)
                {
                    continue;
                }

                if (q.Length > 0
                    && !row.FieldPath.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.FieldType.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.CurrentValueText.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                matched.Add(row);
            }

            return matched;
        }

        private void CancelPendingFilter()
        {
            Interlocked.Increment(ref _filterGeneration);
            var prev = Interlocked.Exchange(ref _filterCts, null);
            if (prev != null)
            {
                try
                {
                    prev.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    prev.Dispose();
                }
            }
        }

        private Task RunOnUiAsync(Action action)
        {
            if (_uiContext == null || SynchronizationContext.Current == _uiContext)
            {
                action();
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _uiContext.Post(_ =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelPendingFilter();
            ImportJsonCommand.Cancel();
            ExportJsonCommand.Cancel();
        }

        private void RecalculateSummary()
        {
            int changes = 0;
            var errors = new List<string>();

            foreach (var row in Fields)
            {
                if (row.HasValidationError)
                {
                    errors.Add(row.ValidationError!);
                }
                else if (row.IsModified)
                {
                    changes++;
                }
            }

            PendingChangeCount = changes;
            HasValidationErrors = errors.Count > 0;
            ValidationSummaryText = errors.Count == 0
                ? string.Empty
                : (errors.Count == 1
                    ? errors[0]
                    : string.Create(CultureInfo.InvariantCulture, $"{errors.Count} validation error(s) — first: {errors[0]}"));

            if (HasValidationErrors)
            {
                SummaryText = ValidationSummaryText;
            }
            else if (changes == 0)
            {
                SummaryText = "No pending changes — edit any field below.";
            }
            else
            {
                SummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{changes} pending field change(s) — original file will not be modified");
            }

            OnPropertyChanged(nameof(CanSave));
            ExportJsonCommand.NotifyCanExecuteChanged();
            QueueCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
            ResetAllCommand.NotifyCanExecuteChanged();
        }

        private async Task ImportJsonInteractiveAsync()
        {
            var picker = PickImportPatchFileAsync;
            if (picker == null)
            {
                return;
            }

            try
            {
                string? path = await picker($"Import Field Patch (.json / .txt) for '{AssetName}'");
                if (!string.IsNullOrWhiteSpace(path))
                {
                    var (applied, unmatched) = ApplyPatchesFromFile(path);
                    if (unmatched.Count > 0 && ShowMessageAsync != null)
                    {
                        string preview = string.Join(", ", unmatched.Count <= 8 ? unmatched : unmatched.Take(8));
                        if (unmatched.Count > 8)
                        {
                            preview += $" (+{unmatched.Count - 8} more)";
                        }

                        await ShowMessageAsync(
                            "Import MonoBehaviour Patch",
                            $"Applied {applied} field patch(es).\n\n" +
                            $"{unmatched.Count} field path(s) in the patch file were not found in this MonoBehaviour:\n{preview}");
                    }
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to import MonoBehaviour patch: {ex.Message}";
                if (ShowMessageAsync != null)
                {
                    await ShowMessageAsync(
                        "Import MonoBehaviour Patch",
                        $"Failed to import MonoBehaviour patch:\n\n{ex.Message}");
                }
            }
        }

        private async Task ExportJsonInteractiveAsync()
        {
            var picker = PickExportJsonFileAsync;
            if (picker == null || !CanSave)
            {
                return;
            }

            try
            {
                string safeName = AssetExportHelper.FixFileName(AssetName);
                if (string.IsNullOrWhiteSpace(safeName))
                {
                    safeName = "monobehaviour";
                }

                string? path = await picker("Export MonoBehaviour Patch JSON", $"{safeName}_patch.json");
                if (!string.IsNullOrWhiteSpace(path))
                {
                    ExportPatchesToJsonFile(path);
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to export MonoBehaviour patch JSON: {ex.Message}";
                if (ShowMessageAsync != null)
                {
                    await ShowMessageAsync(
                        "Export MonoBehaviour Patch JSON",
                        $"Failed to export MonoBehaviour patch JSON:\n\n{ex.Message}");
                }
            }
        }

        private void QueueAndClose()
        {
            var patches = BuildPatches();
            if (patches.Count == 0)
            {
                return;
            }

            ConfirmedPatches = patches;
            Outcome = MonoBehaviourEditorDialogOutcome.AddToBatchQueue;
            RequestClose?.Invoke(true);
        }

        private void SaveAndClose()
        {
            var patches = BuildPatches();
            if (patches.Count == 0)
            {
                return;
            }

            ConfirmedPatches = patches;
            Outcome = MonoBehaviourEditorDialogOutcome.SaveImmediate;
            RequestClose?.Invoke(true);
        }

        private void CancelAndClose()
        {
            ConfirmedPatches = null;
            Outcome = MonoBehaviourEditorDialogOutcome.Cancelled;
            RequestClose?.Invoke(false);
        }

        private static void ExtractNode(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ref int i,
            string parentPath,
            OrderedDictionary container,
            List<MonoBehaviourExtractedField> output,
            int maxFields,
            ref int skippedUnsupported,
            ref bool truncated,
            int depth)
        {
            if (depth > 64)
            {
                i = nextSibling[i] - 1;
                skippedUnsupported++;
                return;
            }

            var node = nodes[i];
            int nodeEnd = nextSibling[i];
            string currentPath = string.IsNullOrEmpty(parentPath)
                ? node.m_Name
                : $"{parentPath}.{node.m_Name}";

            if (IsScalarOrStringType(node.m_Type))
            {
                if (container.Contains(node.m_Name))
                {
                    AddScalarField(currentPath, node.m_Type, container[node.m_Name], output, maxFields, ref truncated);
                }

                i = nodeEnd - 1;
                return;
            }

            if (IsUnsupportedNodeType(node.m_Type))
            {
                skippedUnsupported++;
                i = nodeEnd - 1;
                return;
            }

            // Vector / Array container: child node at i + 1 has m_Type == "Array"
            if (i + 1 < nodeEnd && nodes[i + 1].m_Type == "Array")
            {
                int arrayEnd = nextSibling[i + 1];
                int elemNodeIdx = i + 3; // Array -> size -> data
                if (elemNodeIdx < arrayEnd && container.Contains(node.m_Name) && container[node.m_Name] is IList list)
                {
                    for (int elem = 0; elem < list.Count; elem++)
                    {
                        if (output.Count >= maxFields)
                        {
                            truncated = true;
                            break;
                        }

                        string elemPath = string.Create(CultureInfo.InvariantCulture, $"{currentPath}[{elem}]");
                        ExtractArrayElement(
                            nodes,
                            nextSibling,
                            elemNodeIdx,
                            elemPath,
                            list[elem],
                            output,
                            maxFields,
                            ref skippedUnsupported,
                            ref truncated,
                            depth + 1);
                    }
                }

                i = nodeEnd - 1;
                return;
            }

            // Nested struct / class
            if (container.Contains(node.m_Name) && container[node.m_Name] is OrderedDictionary childDict)
            {
                for (int child = i + 1; child < nodeEnd; child++)
                {
                    ExtractNode(
                        nodes,
                        nextSibling,
                        ref child,
                        currentPath,
                        childDict,
                        output,
                        maxFields,
                        ref skippedUnsupported,
                        ref truncated,
                        depth + 1);
                }
            }

            i = nodeEnd - 1;
        }

        private static void ExtractArrayElement(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int elemNodeIdx,
            string elemPath,
            object? elemValue,
            List<MonoBehaviourExtractedField> output,
            int maxFields,
            ref int skippedUnsupported,
            ref bool truncated,
            int depth)
        {
            if (depth > 64)
            {
                skippedUnsupported++;
                return;
            }

            var elemNode = nodes[elemNodeIdx];
            int elemEnd = nextSibling[elemNodeIdx];

            if (IsScalarOrStringType(elemNode.m_Type))
            {
                AddScalarField(elemPath, elemNode.m_Type, elemValue, output, maxFields, ref truncated);
                return;
            }

            if (IsUnsupportedNodeType(elemNode.m_Type))
            {
                skippedUnsupported++;
                return;
            }

            // Jagged arrays (Array directly inside Array element) are not directly supported by MonoBehaviourFieldEditor
            if (elemNodeIdx + 1 < elemEnd && nodes[elemNodeIdx + 1].m_Type == "Array")
            {
                skippedUnsupported++;
                return;
            }

            if (elemValue is OrderedDictionary elemDict)
            {
                for (int child = elemNodeIdx + 1; child < elemEnd; child++)
                {
                    ExtractNode(
                        nodes,
                        nextSibling,
                        ref child,
                        elemPath,
                        elemDict,
                        output,
                        maxFields,
                        ref skippedUnsupported,
                        ref truncated,
                        depth + 1);
                }
            }
        }

        private static void AddScalarField(
            string fieldPath,
            string fieldType,
            object? value,
            List<MonoBehaviourExtractedField> output,
            int maxFields,
            ref bool truncated)
        {
            if (output.Count >= maxFields)
            {
                truncated = true;
                return;
            }

            string formatted = FormatScalarValue(fieldType, value);
            bool isBool = string.Equals(fieldType, "bool", StringComparison.Ordinal);
            output.Add(new MonoBehaviourExtractedField(fieldPath, fieldType, formatted, isBool));
        }

        private static string FormatScalarValue(string fieldType, object? value)
        {
            if (value == null)
            {
                return fieldType == "bool" ? "false" : string.Empty;
            }

            return value switch
            {
                bool b => b ? "true" : "false",
                string s => s,
                char c => c.ToString(),
                float f => f.ToString(CultureInfo.InvariantCulture),
                double d => d.ToString(CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty
            };
        }

        private static bool IsScalarOrStringType(string typeName) => typeName is
            "SInt8" or "UInt8" or "char" or
            "short" or "SInt16" or "UInt16" or "unsigned short" or
            "int" or "SInt32" or "UInt32" or "unsigned int" or "Type*" or
            "long long" or "SInt64" or "UInt64" or "unsigned long long" or "FileSize" or
            "float" or "double" or "bool" or "string";

        private static bool IsUnsupportedNodeType(string typeName) => typeName is
            "TypelessData" or "map" or "ReferencedObject" or "ManagedReferencesRegistry";

        private static void WriteTypedJsonProperty(
            Utf8JsonWriter writer,
            string propertyName,
            string fieldType,
            string valueText,
            CultureInfo inv)
        {
            switch (fieldType)
            {
                case "bool":
                    bool b = valueText.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || valueText.Trim() == "1";
                    writer.WriteBoolean(propertyName, b);
                    break;
                case "SInt8":
                    writer.WriteNumber(propertyName, sbyte.Parse(valueText.Trim(), NumberStyles.Integer, inv));
                    break;
                case "UInt8":
                    byte ub = valueText.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) ? (byte)1
                        : (valueText.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) ? (byte)0
                        : byte.Parse(valueText.Trim(), NumberStyles.Integer, inv));
                    writer.WriteNumber(propertyName, ub);
                    break;
                case "short":
                case "SInt16":
                    writer.WriteNumber(propertyName, short.Parse(valueText.Trim(), NumberStyles.Integer, inv));
                    break;
                case "UInt16":
                case "unsigned short":
                    writer.WriteNumber(propertyName, ushort.Parse(valueText.Trim(), NumberStyles.Integer, inv));
                    break;
                case "int":
                case "SInt32":
                    writer.WriteNumber(propertyName, int.Parse(valueText.Trim(), NumberStyles.Integer, inv));
                    break;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    writer.WriteNumber(propertyName, uint.Parse(valueText.Trim(), NumberStyles.Integer, inv));
                    break;
                case "long long":
                case "SInt64":
                    writer.WriteNumber(propertyName, long.Parse(valueText.Trim(), NumberStyles.Integer, inv));
                    break;
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    writer.WriteNumber(propertyName, ulong.Parse(valueText.Trim(), NumberStyles.Integer, inv));
                    break;
                case "float":
                    writer.WriteNumber(propertyName, float.Parse(valueText.Trim(), NumberStyles.Float, inv));
                    break;
                case "double":
                    writer.WriteNumber(propertyName, double.Parse(valueText.Trim(), NumberStyles.Float, inv));
                    break;
                default:
                    writer.WriteString(propertyName, valueText);
                    break;
            }
        }
    }
}
