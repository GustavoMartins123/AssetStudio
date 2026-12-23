#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;
using AssetStudio.Models;
using Payload = AssetStudio.Editing.ManagedReferenceEditLayout.Payload;

namespace AssetStudio.Avalonia.ViewModels;

public sealed record ManagedReferenceTarget(long Rid, string Label, bool IsNull = false)
{
    public override string ToString() => Label;
}

public sealed record ManagedReferenceTemplate(Payload Payload, IReadOnlyDictionary<string, long> Links)
{
    public override string ToString()
    {
        string typeName = string.IsNullOrWhiteSpace(Payload.NamespaceName)
            ? Payload.ClassName
            : $"{Payload.NamespaceName}.{Payload.ClassName}";
        return $"{typeName} · {Payload.AssemblyName} (RID {Payload.Rid})";
    }
}

/// <summary>Single editable value, summary row, or page trigger. Links are selectors, never recursively expanded payloads.</summary>
public sealed class ManagedReferenceField : ViewModelBase
{
    private readonly Action<JsonNode>? _write;
    private readonly JsonValueKind _kind;
    private readonly string _original;
    private readonly long? _originalTarget;
    private string _text;
    private ManagedReferenceTarget? _target;

    internal ManagedReferenceField(string path, JsonNode value, Action<JsonNode> write)
        : this(path, value.GetValueKind(),
            value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString(),
            write)
    {
    }

    internal ManagedReferenceField(string path, JsonValueKind kind, string initialText, Action<JsonNode> write)
    {
        Path = path;
        _kind = kind;
        _text = _original = initialText;
        _write = write;
    }

    internal ManagedReferenceField(string path, long rid, IReadOnlyList<ManagedReferenceTarget> targets,
        Action<long> navigate, Action<JsonNode>? write)
    {
        Path = path;
        _originalTarget = rid;
        Targets = targets;
        _target = targets.FirstOrDefault(t => t.Rid == rid);
        _original = _text = string.Empty;
        _write = write;
        FollowCommand = new RelayCommand(() => navigate(RequiredTarget()), () => Target is { Rid: >= 0, IsNull: false });
    }

    private ManagedReferenceField(string path, string summaryText, bool isLoadMore, Action? loadMoreAction)
    {
        Path = path;
        SummaryText = summaryText;
        IsSummary = !isLoadMore;
        IsLoadMore = isLoadMore;
        _original = _text = summaryText;
        if (loadMoreAction != null)
        {
            LoadMoreCommand = new RelayCommand(loadMoreAction);
        }
    }

    internal static ManagedReferenceField CreateSummary(string path, string summaryText)
        => new(path, summaryText, isLoadMore: false, loadMoreAction: null);

    internal static ManagedReferenceField CreateLoadMore(string path, string label, Action loadMoreAction)
        => new(path, label, isLoadMore: true, loadMoreAction);

    public string Path { get; }
    public bool IsSummary { get; }
    public bool IsLoadMore { get; }
    public string SummaryText { get; } = string.Empty;
    public bool IsLink => _originalTarget.HasValue;
    public bool IsScalar => !IsLink && !IsSummary && !IsLoadMore;
    public bool Modified => !IsSummary && !IsLoadMore && (_text != _original || _target?.Rid != _originalTarget);
    public string Text { get => _text; set => SetProperty(ref _text, value); }
    public IReadOnlyList<ManagedReferenceTarget> Targets { get; } = Array.Empty<ManagedReferenceTarget>();
    public RelayCommand? FollowCommand { get; }
    public RelayCommand? LoadMoreCommand { get; }
    public ManagedReferenceTarget? Target
    {
        get => _target;
        set
        {
            if (SetProperty(ref _target, value)) FollowCommand?.NotifyCanExecuteChanged();
        }
    }

    internal long RequiredTarget() => Target?.Rid ?? throw new InvalidDataException($"Select a target for '{Path}'.");

    internal void Apply()
    {
        if (_write == null || IsSummary || IsLoadMore) return;
        if (IsLink)
        {
            _write(JsonValue.Create(RequiredTarget())!);
            return;
        }
        if (_kind == JsonValueKind.String)
        {
            _write(JsonValue.Create(Text)!);
            return;
        }
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(Text); }
        catch (JsonException) { throw new InvalidDataException($"Invalid {_kind} value for '{Path}'."); }
        if (parsed == null || (_kind is JsonValueKind.True or JsonValueKind.False
            ? parsed.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)
            : parsed.GetValueKind() != _kind))
            throw new InvalidDataException($"Invalid {_kind} value for '{Path}'.");
        _write(parsed);
    }
}

public sealed class ManagedReferenceNodeEditor : ViewModelBase, IDisposable
{
    private const int InlineByteArrayThreshold = 64;
    private const int ByteArrayPageSize = 64;
    private const int CollectionPageSize = 256;
    private const int HexPreviewByteCount = 32;

    private readonly ManagedReferenceTemplate? _original;
    private readonly IReadOnlyList<ManagedReferenceTarget> _targets;
    private readonly Action<long> _navigate;
    private readonly string _linkMember;
    private readonly SynchronizationContext? _uiContext;
    private readonly BulkObservableCollection<ManagedReferenceField> _fields = new();
    private CancellationTokenSource? _fieldLoadCts;
    private long _fieldLoadGeneration;
    private ManagedReferenceTemplate? _template;
    private JsonObject? _data;
    private bool _isLoadingFields;
    private bool _disposed;

    internal ManagedReferenceNodeEditor(long? rid, string label, ManagedReferenceTemplate? template,
        IReadOnlyList<ManagedReferenceTarget> targets, Action<long> navigate, ManagedReferenceEditLayout layout)
    {
        Rid = rid;
        Label = label;
        _targets = targets;
        _navigate = navigate;
        _linkMember = layout.LinkMember;
        _uiContext = SynchronizationContext.Current;
        _original = template;
        if (template != null)
        {
            _template = template;
        }
        else
        {
            var hostFields = layout.Links.Where(l => l.SourceRid == null)
                .Select(l => new ManagedReferenceField(l.FieldPath, l.TargetRid, targets, navigate, null))
                .ToArray();
            _fields.ReplaceAll(hostFields);
        }
    }

    public long? Rid { get; }
    public string Label { get; }
    public bool IsInstance => Rid.HasValue;
    public bool Modified => Template != _original || (_data != null || !IsInstance) && _fields.Any(f => f.Modified);

    public bool IsLoadingFields
    {
        get => _isLoadingFields;
        private set => SetProperty(ref _isLoadingFields, value);
    }

    public IReadOnlyList<ManagedReferenceField> AsyncFields => _fields;

    public IReadOnlyList<ManagedReferenceField> Fields
    {
        get
        {
            if (Template != null && _data == null) BindFieldsSync(Template);
            return _fields;
        }
    }

    public ManagedReferenceTemplate? Template
    {
        get => _template;
        set
        {
            if (value == null || value == _template) return;
            CancelPendingFieldLoad();
            _template = value;
            _data = null;
            _fields.ReplaceAll(Array.Empty<ManagedReferenceField>());
            OnPropertyChanged(nameof(Template));
            OnPropertyChanged(nameof(Fields));
            OnPropertyChanged(nameof(AsyncFields));
            _ = LoadFieldsAsync();
        }
    }

    public async Task LoadFieldsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || Template == null || _data != null)
        {
            return;
        }

        CancelPendingFieldLoad();
        long generation = Interlocked.Increment(ref _fieldLoadGeneration);
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _fieldLoadCts = linkedCts;
        var ct = linkedCts.Token;
        var templateSnapshot = Template;
        IsLoadingFields = true;
        bool canceledWhileCurrent = false;

        try
        {
            var (builtData, builtFields) = await Task.Run(
                () => BuildFieldsData(templateSnapshot, ct),
                ct).ConfigureAwait(false);

            if (_disposed || generation != Volatile.Read(ref _fieldLoadGeneration))
            {
                return;
            }

            await RunOnUiAsync(() =>
            {
                if (_disposed || generation != Volatile.Read(ref _fieldLoadGeneration))
                {
                    return;
                }

                _data = builtData;
                _fields.ReplaceAll(builtFields);
                IsLoadingFields = false;
                OnPropertyChanged(nameof(Fields));
                OnPropertyChanged(nameof(AsyncFields));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceledWhileCurrent = !_disposed && generation == Volatile.Read(ref _fieldLoadGeneration);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _fieldLoadCts, null, linkedCts), linkedCts))
            {
                linkedCts.Dispose();
            }
        }

        if (canceledWhileCurrent)
        {
            await RunOnUiAsync(() =>
            {
                if (!_disposed && generation == Volatile.Read(ref _fieldLoadGeneration))
                {
                    IsLoadingFields = false;
                }
            }).ConfigureAwait(false);
        }
    }

    public void CancelPendingFieldLoad()
    {
        Interlocked.Increment(ref _fieldLoadGeneration);
        var prev = Interlocked.Exchange(ref _fieldLoadCts, null);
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingFieldLoad();
    }

    private void BindFieldsSync(ManagedReferenceTemplate value)
    {
        CancelPendingFieldLoad();
        var (data, fields) = BuildFieldsData(value, CancellationToken.None);
        _data = data;
        _fields.ReplaceAll(fields);
    }

    private (JsonObject Data, List<ManagedReferenceField> Fields) BuildFieldsData(
        ManagedReferenceTemplate value,
        CancellationToken cancellationToken)
    {
        var fields = new List<ManagedReferenceField>();
        var data = BuildObject(value.Payload.Data, string.Empty);
        return (data, fields);

        JsonObject BuildObject(IDictionary source, string path)
        {
            var obj = new JsonObject();
            foreach (DictionaryEntry entry in source)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                string childPath = path.Length == 0 ? key : $"{path}.{key}";
                obj[key] = BuildValue(entry.Value, childPath, n => obj[key] = n);
            }
            return obj;
        }

        JsonNode? BuildValue(object? raw, string path, Action<JsonNode> write)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.Links.TryGetValue(path, out long target))
            {
                var linkObj = new JsonObject { [_linkMember] = JsonValue.Create(target) };
                fields.Add(new ManagedReferenceField(path, target, _targets, _navigate, n => linkObj[_linkMember] = n));
                return linkObj;
            }
            switch (raw)
            {
                case null:
                    return null;
                case IDictionary dict:
                    return BuildObject(dict, path);
                case KeyValuePair<object, object> pair:
                {
                    var obj = new JsonObject();
                    obj["first"] = BuildValue(pair.Key, $"{path}.first", n => obj["first"] = n);
                    obj["second"] = BuildValue(pair.Value, $"{path}.second", n => obj["second"] = n);
                    return obj;
                }
                case byte[] bytes:
                {
                    var arr = new JsonArray();
                    for (int i = 0; i < bytes.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        arr.Add(JsonValue.Create(bytes[i])!);
                    }

                    if (bytes.Length <= InlineByteArrayThreshold)
                    {
                        for (int i = 0; i < bytes.Length; i++)
                        {
                            int index = i;
                            fields.Add(new ManagedReferenceField($"{path}[{index}]", arr[index]!, n => arr[index] = n));
                        }
                    }
                    else
                    {
                        fields.Add(ManagedReferenceField.CreateSummary(path, FormatByteArrayHexSummary(bytes)));
                        ManagedReferenceField? loadRow = null;
                        loadRow = CreateBytePageTrigger(path, arr, bytes.Length, startIndex: 0, () => loadRow);
                        fields.Add(loadRow);
                    }
                    return arr;
                }
                case string s:
                {
                    JsonNode node = JsonValue.Create(s)!;
                    fields.Add(new ManagedReferenceField(path, node, write));
                    return node;
                }
                case char c:
                {
                    JsonNode node = JsonValue.Create(c.ToString())!;
                    fields.Add(new ManagedReferenceField(path, node, write));
                    return node;
                }
                case IEnumerable enumerable:
                {
                    var arr = new JsonArray();
                    var rawItems = new List<object?>();
                    int index = 0;
                    foreach (object? elem in enumerable)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        rawItems.Add(elem);
                        if (index < CollectionPageSize)
                        {
                            int captured = index;
                            arr.Add(BuildValue(elem, $"{path}[{captured}]", n => arr[captured] = n));
                        }
                        else
                        {
                            arr.Add(BuildJsonOnly(elem, $"{path}[{index}]", value.Links, _linkMember, cancellationToken));
                        }
                        index++;
                    }

                    if (rawItems.Count > CollectionPageSize)
                    {
                        fields.Add(ManagedReferenceField.CreateSummary(
                            path,
                            string.Create(CultureInfo.InvariantCulture, $"Array[{rawItems.Count:N0}] (showing first {CollectionPageSize:N0})")));
                        ManagedReferenceField? loadRow = null;
                        loadRow = CreateCollectionPageTrigger(
                            value,
                            path,
                            arr,
                            rawItems,
                            startIndex: CollectionPageSize,
                            () => loadRow);
                        fields.Add(loadRow);
                    }
                    return arr;
                }
                case float f when !float.IsFinite(f):
                {
                    string text = f.ToString(CultureInfo.InvariantCulture);
                    fields.Add(new ManagedReferenceField(path, JsonValueKind.Number, text, write));
                    return JsonValue.Create(text);
                }
                case double d when !double.IsFinite(d):
                {
                    string text = d.ToString(CultureInfo.InvariantCulture);
                    fields.Add(new ManagedReferenceField(path, JsonValueKind.Number, text, write));
                    return JsonValue.Create(text);
                }
                default:
                {
                    var node = JsonSerializer.SerializeToNode(raw)!;
                    fields.Add(new ManagedReferenceField(path, node, write));
                    return node;
                }
            }
        }
    }

    private ManagedReferenceField CreateBytePageTrigger(
        string basePath,
        JsonArray arr,
        int totalLength,
        int startIndex,
        Func<ManagedReferenceField?> selfAccessor)
    {
        int remaining = totalLength - startIndex;
        int count = Math.Min(ByteArrayPageSize, remaining);
        string label = string.Create(
            CultureInfo.InvariantCulture,
            $"Load bytes [{startIndex:N0}..{startIndex + count - 1:N0}] ({remaining:N0} remaining)...");
        return ManagedReferenceField.CreateLoadMore(basePath, label, () =>
        {
            var self = selfAccessor();
            if (self == null)
            {
                return;
            }

            int idx = _fields.IndexOf(self);
            if (idx < 0)
            {
                return;
            }

            int end = startIndex + count;
            var batch = new List<ManagedReferenceField>(count + (end < totalLength ? 1 : 0));
            for (int i = startIndex; i < end; i++)
            {
                int captured = i;
                batch.Add(new ManagedReferenceField($"{basePath}[{captured}]", arr[captured]!, n => arr[captured] = n));
            }

            if (end < totalLength)
            {
                ManagedReferenceField? nextRow = null;
                nextRow = CreateBytePageTrigger(basePath, arr, totalLength, end, () => nextRow);
                batch.Add(nextRow);
            }

            _fields.RemoveRange(idx, 1);
            _fields.InsertRange(idx, batch);
        });
    }

    private ManagedReferenceField CreateCollectionPageTrigger(
        ManagedReferenceTemplate value,
        string basePath,
        JsonArray arr,
        List<object?> rawItems,
        int startIndex,
        Func<ManagedReferenceField?> selfAccessor)
    {
        int totalLength = rawItems.Count;
        int remaining = totalLength - startIndex;
        int count = Math.Min(CollectionPageSize, remaining);
        string label = string.Create(
            CultureInfo.InvariantCulture,
            $"Load items [{startIndex:N0}..{startIndex + count - 1:N0}] ({remaining:N0} remaining)...");
        return ManagedReferenceField.CreateLoadMore(basePath, label, () =>
        {
            var self = selfAccessor();
            if (self == null)
            {
                return;
            }

            int idx = _fields.IndexOf(self);
            if (idx < 0)
            {
                return;
            }

            var batch = new List<ManagedReferenceField>(count + 1);
            int end = startIndex + count;
            for (int i = startIndex; i < end; i++)
            {
                int captured = i;
                arr[captured] = BuildValueInto(rawItems[i], $"{basePath}[{captured}]", n => arr[captured] = n, value, batch);
            }

            if (end < totalLength)
            {
                ManagedReferenceField? nextRow = null;
                nextRow = CreateCollectionPageTrigger(value, basePath, arr, rawItems, end, () => nextRow);
                batch.Add(nextRow);
            }

            _fields.RemoveRange(idx, 1);
            _fields.InsertRange(idx, batch);
        });
    }

    private JsonNode? BuildValueInto(
        object? raw,
        string path,
        Action<JsonNode> write,
        ManagedReferenceTemplate value,
        List<ManagedReferenceField> output)
    {
        if (value.Links.TryGetValue(path, out long target))
        {
            var linkObj = new JsonObject { [_linkMember] = JsonValue.Create(target) };
            output.Add(new ManagedReferenceField(path, target, _targets, _navigate, n => linkObj[_linkMember] = n));
            return linkObj;
        }

        switch (raw)
        {
            case null:
                return null;
            case IDictionary dict:
            {
                var obj = new JsonObject();
                foreach (DictionaryEntry entry in dict)
                {
                    string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                    string childPath = path.Length == 0 ? key : $"{path}.{key}";
                    obj[key] = BuildValueInto(entry.Value, childPath, n => obj[key] = n, value, output);
                }
                return obj;
            }
            case KeyValuePair<object, object> pair:
            {
                var obj = new JsonObject();
                obj["first"] = BuildValueInto(pair.Key, $"{path}.first", n => obj["first"] = n, value, output);
                obj["second"] = BuildValueInto(pair.Value, $"{path}.second", n => obj["second"] = n, value, output);
                return obj;
            }
            case byte[] bytes:
            {
                var arr = new JsonArray();
                for (int i = 0; i < bytes.Length; i++)
                {
                    arr.Add(JsonValue.Create(bytes[i])!);
                }

                if (bytes.Length <= InlineByteArrayThreshold)
                {
                    for (int i = 0; i < bytes.Length; i++)
                    {
                        int index = i;
                        output.Add(new ManagedReferenceField($"{path}[{index}]", arr[index]!, n => arr[index] = n));
                    }
                }
                else
                {
                    output.Add(ManagedReferenceField.CreateSummary(path, FormatByteArrayHexSummary(bytes)));
                    ManagedReferenceField? loadRow = null;
                    loadRow = CreateBytePageTrigger(path, arr, bytes.Length, startIndex: 0, () => loadRow);
                    output.Add(loadRow);
                }
                return arr;
            }
            case string s:
            {
                JsonNode node = JsonValue.Create(s)!;
                output.Add(new ManagedReferenceField(path, node, write));
                return node;
            }
            case char c:
            {
                JsonNode node = JsonValue.Create(c.ToString())!;
                output.Add(new ManagedReferenceField(path, node, write));
                return node;
            }
            case IEnumerable enumerable:
            {
                var arr = new JsonArray();
                var rawItems = new List<object?>();
                int idx = 0;
                foreach (object? elem in enumerable)
                {
                    rawItems.Add(elem);
                    if (idx < CollectionPageSize)
                    {
                        int captured = idx;
                        arr.Add(BuildValueInto(elem, $"{path}[{captured}]", n => arr[captured] = n, value, output));
                    }
                    else
                    {
                        arr.Add(BuildJsonOnly(elem, $"{path}[{idx}]", value.Links, _linkMember, CancellationToken.None));
                    }
                    idx++;
                }

                if (rawItems.Count > CollectionPageSize)
                {
                    output.Add(ManagedReferenceField.CreateSummary(
                        path,
                        string.Create(CultureInfo.InvariantCulture, $"Array[{rawItems.Count:N0}] (showing first {CollectionPageSize:N0})")));
                    ManagedReferenceField? loadRow = null;
                    loadRow = CreateCollectionPageTrigger(
                        value,
                        path,
                        arr,
                        rawItems,
                        startIndex: CollectionPageSize,
                        () => loadRow);
                    output.Add(loadRow);
                }
                return arr;
            }
            case float f when !float.IsFinite(f):
            {
                string text = f.ToString(CultureInfo.InvariantCulture);
                output.Add(new ManagedReferenceField(path, JsonValueKind.Number, text, write));
                return JsonValue.Create(text);
            }
            case double d when !double.IsFinite(d):
            {
                string text = d.ToString(CultureInfo.InvariantCulture);
                output.Add(new ManagedReferenceField(path, JsonValueKind.Number, text, write));
                return JsonValue.Create(text);
            }
            default:
            {
                var node = JsonSerializer.SerializeToNode(raw)!;
                output.Add(new ManagedReferenceField(path, node, write));
                return node;
            }
        }
    }

    private static JsonNode? BuildJsonOnly(
        object? raw,
        string path,
        IReadOnlyDictionary<string, long> links,
        string linkMember,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (links.TryGetValue(path, out long target))
        {
            return new JsonObject { [linkMember] = JsonValue.Create(target) };
        }

        switch (raw)
        {
            case null:
                return null;
            case IDictionary dict:
            {
                var obj = new JsonObject();
                foreach (DictionaryEntry entry in dict)
                {
                    string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                    string childPath = path.Length == 0 ? key : $"{path}.{key}";
                    obj[key] = BuildJsonOnly(entry.Value, childPath, links, linkMember, cancellationToken);
                }
                return obj;
            }
            case KeyValuePair<object, object> pair:
            {
                var obj = new JsonObject
                {
                    ["first"] = BuildJsonOnly(pair.Key, $"{path}.first", links, linkMember, cancellationToken),
                    ["second"] = BuildJsonOnly(pair.Value, $"{path}.second", links, linkMember, cancellationToken)
                };
                return obj;
            }
            case byte[] bytes:
            {
                var arr = new JsonArray();
                for (int i = 0; i < bytes.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    arr.Add(JsonValue.Create(bytes[i])!);
                }
                return arr;
            }
            case string s:
                return JsonValue.Create(s);
            case char c:
                return JsonValue.Create(c.ToString());
            case IEnumerable enumerable:
            {
                var arr = new JsonArray();
                int i = 0;
                foreach (object? elem in enumerable)
                {
                    arr.Add(BuildJsonOnly(elem, $"{path}[{i++}]", links, linkMember, cancellationToken));
                }
                return arr;
            }
            case float f when !float.IsFinite(f):
                return JsonValue.Create(f.ToString(CultureInfo.InvariantCulture));
            case double d when !double.IsFinite(d):
                return JsonValue.Create(d.ToString(CultureInfo.InvariantCulture));
            default:
                return JsonSerializer.SerializeToNode(raw);
        }
    }

    private static string FormatByteArrayHexSummary(byte[] bytes)
    {
        int previewLen = Math.Min(bytes.Length, HexPreviewByteCount);
        var sb = new StringBuilder(previewLen * 3 + 32);
        sb.Append("byte[");
        sb.Append(bytes.Length.ToString("N0", CultureInfo.InvariantCulture));
        sb.Append("]  ");
        for (int i = 0; i < previewLen; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }
            sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        }

        if (bytes.Length > previewLen)
        {
            sb.Append(" ...");
        }

        return sb.ToString();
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

    internal ManagedReferenceRecordEdit BuildRecord()
    {
        var prototype = Template!.Payload;
        foreach (var field in Fields) field.Apply();
        return new ManagedReferenceRecordEdit(Rid!.Value, prototype.ClassName, prototype.NamespaceName,
            prototype.AssemblyName, _data!.ToJsonString());
    }
}

/// <summary>One node per RID. A stage operation validates all changed nodes and host links together.</summary>
public sealed class ManagedReferenceGraphViewModel : ViewModelBase, IDisposable
{
    private ManagedReferenceNodeEditor? _selected;
    private CancellationTokenSource? _selectionLoadCts;
    private bool _disposed;
    private readonly ManagedReferenceEditSpec? _pending;
    internal ManagedReferenceEditSpec? Pending => _pending;
    public IReadOnlyList<ManagedReferenceNodeEditor> Nodes { get; }
    public IReadOnlyList<ManagedReferenceTemplate> Templates { get; }
    public string Summary { get; }
    public bool Modified => Nodes.Any(n => n.Modified);

    public ManagedReferenceNodeEditor? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                OnPropertyChanged(nameof(SelectedAsyncInput));
            }
        }
    }

    public ManagedReferenceNodeEditor? SelectedAsyncInput
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value, nameof(Selected)))
            {
                return;
            }

            OnPropertyChanged(nameof(SelectedAsyncInput));
            _ = BeginLoadSelectedFieldsAsync();
        }
    }

    internal ManagedReferenceGraphViewModel(ManagedReferenceEditLayout layout, ManagedReferenceEditLayout source,
        ManagedReferenceEditSpec? pending)
    {
        _pending = pending;
        var inbound = layout.Links.ToLookup(l => l.TargetRid);
        var targets = layout.Entries.Select(p => new ManagedReferenceTarget(p.Rid,
            FormattableString.Invariant($"#{p.Rid}  {p.ClassName}"))).ToList();
        targets.Add(new ManagedReferenceTarget(-2, "Null", IsNull: true));
        foreach (long nullRid in layout.NullSlotRids.OrderBy(static id => id))
            targets.Add(new ManagedReferenceTarget(nullRid, FormattableString.Invariant($"Null (#{nullRid})"), IsNull: true));
        var sourceTemplates = TemplatesFor(source);
        var current = layout == source ? sourceTemplates : TemplatesFor(layout);
        Templates = current.Concat(sourceTemplates).DistinctBy(t =>
            (t.Payload.Rid, t.Payload.ClassName, t.Payload.NamespaceName, t.Payload.AssemblyName)).ToArray();
        var nodes = new List<ManagedReferenceNodeEditor>
        {
            new(null, "Host links", null, targets, Follow, layout)
        };
        foreach (var t in current)
        {
            long id = t.Payload.Rid;
            string label = FormattableString.Invariant($"#{id}  {t.Payload.ClassName}   ·   {inbound[id].Count()} incoming");
            nodes.Add(new ManagedReferenceNodeEditor(id, label, t, targets, Follow, layout));
        }
        Nodes = nodes;
        Selected = Nodes[0];
        int shared = inbound.Count(g => g.Key >= 0 && !layout.IsNullRid(g.Key) && g.Count() > 1);
        Summary = $"Registry v{layout.Version}   ·   {current.Length} nodes   ·   {layout.Links.Count} links   ·   {shared} shared   ·   {(layout.HasCycles ? "Cycles detected" : "No cycles")}";

        static ManagedReferenceTemplate[] TemplatesFor(ManagedReferenceEditLayout graph)
        {
            var links = graph.Links.ToLookup(l => l.SourceRid);
            return graph.Entries.Select(p => new ManagedReferenceTemplate(p, links[p.Rid]
                .ToDictionary(l => l.FieldPath, l => l.TargetRid, StringComparer.Ordinal))).ToArray();
        }
    }

    public async Task BeginLoadSelectedFieldsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _selected == null)
        {
            return;
        }

        CancelPendingSelectionLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _selectionLoadCts = cts;
        var node = _selected;
        try
        {
            await node.LoadFieldsAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _selectionLoadCts, null, cts), cts))
            {
                cts.Dispose();
            }
        }
    }

    private void Follow(long rid)
    {
        if (Nodes.FirstOrDefault(n => n.Rid == rid) is { } target)
        {
            SelectedAsyncInput = target;
        }
    }

    private void CancelPendingSelectionLoad()
    {
        var prev = Interlocked.Exchange(ref _selectionLoadCts, null);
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingSelectionLoad();
        for (int i = 0; i < Nodes.Count; i++)
        {
            Nodes[i].Dispose();
        }
    }

    internal ManagedReferenceEditSpec Changes()
    {
        var records = _pending?.Records.ToDictionary(r => r.Rid) ?? new Dictionary<long, ManagedReferenceRecordEdit>();
        var links = _pending?.HostLinks?.ToDictionary(l => l.FieldPath, StringComparer.Ordinal)
            ?? new Dictionary<string, ManagedReferenceHostLinkEdit>(StringComparer.Ordinal);
        foreach (var node in Nodes.Where(n => n.Modified))
        {
            if (node.Rid is long id) records[id] = node.BuildRecord();
            else foreach (var field in node.Fields.Where(f => f.Modified))
                links[field.Path] = new ManagedReferenceHostLinkEdit(field.Path, field.RequiredTarget());
        }
        return new ManagedReferenceEditSpec(records.Values.ToArray(), links.Values.ToArray());
    }
}
