#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetStudio.Editing;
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

/// <summary>Single editable value. Links are selectors, never recursively expanded payloads.</summary>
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

    public string Path { get; }
    public bool IsLink => _originalTarget.HasValue;
    public bool IsScalar => !IsLink;
    public bool Modified => _text != _original || _target?.Rid != _originalTarget;
    public string Text { get => _text; set => SetProperty(ref _text, value); }
    public IReadOnlyList<ManagedReferenceTarget> Targets { get; } = Array.Empty<ManagedReferenceTarget>();
    public RelayCommand? FollowCommand { get; }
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
        // Reapply the current form, including values reverted after a failed validation.
        if (_write == null) return;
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

public sealed class ManagedReferenceNodeEditor : ViewModelBase
{
    private readonly ManagedReferenceTemplate? _original;
    private readonly IReadOnlyList<ManagedReferenceTarget> _targets;
    private readonly Action<long> _navigate;
    private readonly string _linkMember;
    private ManagedReferenceTemplate? _template;
    private JsonObject? _data;
    private IReadOnlyList<ManagedReferenceField> _fields = Array.Empty<ManagedReferenceField>();

    internal ManagedReferenceNodeEditor(long? rid, string label, ManagedReferenceTemplate? template,
        IReadOnlyList<ManagedReferenceTarget> targets, Action<long> navigate, ManagedReferenceEditLayout layout)
    {
        Rid = rid;
        Label = label;
        _targets = targets;
        _navigate = navigate;
        _linkMember = layout.LinkMember;
        _original = template;
        if (template != null) _template = template;
        else
            _fields = layout.Links.Where(l => l.SourceRid == null)
                .Select(l => new ManagedReferenceField(l.FieldPath, l.TargetRid, targets, navigate, null)).ToArray();
    }

    public long? Rid { get; }
    public string Label { get; }
    public bool IsInstance => Rid.HasValue;
    public bool Modified => Template != _original || _fields.Any(f => f.Modified);
    public IReadOnlyList<ManagedReferenceField> Fields
    {
        get
        {
            if (Template != null && _data == null) BindFields(Template);
            return _fields;
        }
    }
    public ManagedReferenceTemplate? Template
    {
        get => _template;
        set
        {
            if (value == null || value == _template) return;
            _template = value;
            _data = null;
            _fields = Array.Empty<ManagedReferenceField>();
            OnPropertyChanged(nameof(Template));
            OnPropertyChanged(nameof(Fields));
        }
    }

    private void BindFields(ManagedReferenceTemplate value)
    {
        var fields = new List<ManagedReferenceField>();
        _data = BuildObject(value.Payload.Data, string.Empty);
        _fields = fields;

        JsonObject BuildObject(IDictionary source, string path)
        {
            var obj = new JsonObject();
            foreach (DictionaryEntry entry in source)
            {
                string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                string childPath = path.Length == 0 ? key : $"{path}.{key}";
                obj[key] = BuildValue(entry.Value, childPath, n => obj[key] = n);
            }
            return obj;
        }

        JsonNode? BuildValue(object? raw, string path, Action<JsonNode> write)
        {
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
                        int index = i;
                        JsonNode item = JsonValue.Create(bytes[i])!;
                        arr.Add(item);
                        fields.Add(new ManagedReferenceField($"{path}[{index}]", item, n => arr[index] = n));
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
                    int i = 0;
                    foreach (object? elem in enumerable)
                    {
                        int index = i++;
                        arr.Add(BuildValue(elem, $"{path}[{index}]", n => arr[index] = n));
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

    internal ManagedReferenceRecordEdit BuildRecord()
    {
        var prototype = Template!.Payload;
        foreach (var field in Fields) field.Apply();
        return new ManagedReferenceRecordEdit(Rid!.Value, prototype.ClassName, prototype.NamespaceName,
            prototype.AssemblyName, _data!.ToJsonString());
    }
}

/// <summary>One node per RID. A stage operation validates all changed nodes and host links together.</summary>
public sealed class ManagedReferenceGraphViewModel : ViewModelBase
{
    private ManagedReferenceNodeEditor? _selected;
    private readonly ManagedReferenceEditSpec? _pending;
    internal ManagedReferenceEditSpec? Pending => _pending;
    public IReadOnlyList<ManagedReferenceNodeEditor> Nodes { get; }
    public IReadOnlyList<ManagedReferenceTemplate> Templates { get; }
    public string Summary { get; }
    public bool Modified => Nodes.Any(n => n.Modified);
    public ManagedReferenceNodeEditor? Selected
    {
        get => _selected;
        set => SetProperty(ref _selected, value);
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

    private void Follow(long rid)
    {
        if (Nodes.FirstOrDefault(n => n.Rid == rid) is { } target)
            Selected = target;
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
