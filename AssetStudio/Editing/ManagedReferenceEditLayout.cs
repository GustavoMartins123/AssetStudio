#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AssetStudio.Editing;

/// <summary>
/// Resolves a host's registry into one editable payload per RID. Links stay scalar IDs,
/// so sharing and cycles never require recursively copying the referenced objects.
/// </summary>
public sealed partial class ManagedReferenceEditLayout
{
    public sealed record Payload(long Rid, string Path, string ClassName, TypeTree Schema, OrderedDictionary Data)
    {
        public string NamespaceName { get; init; } = string.Empty;
        public string AssemblyName { get; init; } = string.Empty;
    }
    private readonly Dictionary<string, Payload> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<long> _ids = new();
    private readonly HashSet<long> _nullSlotIds = new();
    public IEnumerable<Payload> Entries => _entries.Values;
    public IReadOnlyCollection<long> NullSlotRids => _nullSlotIds;
    public bool IsNullRid(long rid) => rid == -2 || _nullSlotIds.Contains(rid);
    private readonly string _registry;
    private readonly int _version;
    public int Version => _version;
    public string LinkMember => _version == 1 ? "id" : "rid";

    internal static bool IsLinkMember(TypeTreeNode node) =>
        (node.m_Name == "id" && node.m_Type is "int" or "SInt32")
        || (node.m_Name == "rid" && node.m_Type is "SInt64" or "long long");

    public static bool IsLink(string type) =>
        type.Equals("ManagedReference", StringComparison.OrdinalIgnoreCase)
        || type.Equals("managedRefArrayItem", StringComparison.OrdinalIgnoreCase);

    public static ManagedReferenceEditLayout? Resolve(SerializedFile file, TypeTree host, OrderedDictionary parsed)
    {
        var descriptor = FindRegistry(file, host);
        if (descriptor.Index < 0) return null;
        if (parsed[descriptor.Name] is not OrderedDictionary registry || registry["version"] is not int version
            || descriptor.Framed != (version == 3))
            throw new InvalidDataException($"Missing or incompatible managed reference registry '{descriptor.Name}'.");
        return new ManagedReferenceEditLayout(file, host, parsed, descriptor.Name, version,
            ManagedReferenceEditor.ReadRegistryDescriptors(registry));
    }

    public sealed record Link(long? SourceRid, string FieldPath, long TargetRid);
    public IReadOnlyList<Link> Links { get; }
    public bool HasCycles { get; }
    private long _nextRid;

    /// <summary>Reserves an unused ID for a new node in an edit of this snapshot.</summary>
    public long AllocateRid()
    {
        while (_reserved.Contains(_nextRid)) _nextRid = checked(_nextRid + 1);
        return checked(_nextRid++);
    }

    internal ManagedReferenceEditLayout(SerializedFile file, TypeTree host, OrderedDictionary parsed,
        string name, int version, IReadOnlyList<ManagedReferenceEditor.RegistryRecord> records,
        IReadOnlyList<ManagedReferenceHostLinkEdit>? hostLinks = null)
    {
        _registry = name;
        _version = version;
        _nextRid = version == 1 ? records.Count : 1;
        var links = new List<Link>();
        CollectLinks(host, parsed, null, links);
        if (hostLinks is { Count: > 0 })
        {
            var positions = links.Select((link, i) => (link.FieldPath, i))
                .ToDictionary(pair => pair.FieldPath, pair => pair.i, StringComparer.Ordinal);
            foreach (var edit in hostLinks)
            {
                if (!positions.Remove(edit.FieldPath, out int index))
                    throw new InvalidDataException($"Unknown or repeated managed host link '{edit.FieldPath}'.");
                links[index] = links[index] with { TargetRid = edit.TargetRid };
            }
        }
        var seen = new HashSet<long>();
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            long id = record.Rid;
            string key = version == 1 ? i.ToString("D8", CultureInfo.InvariantCulture) : FormattableString.Invariant($"RefIds[{i}]");
            _records.Add(key);
            if (!seen.Add(id) || (id < 0 && id != -2))
                throw new InvalidDataException($"Invalid or duplicate managed reference RID {id}.");
            if (record.ClassName.Length == 0 && record.NamespaceName.Length == 0 && record.AssemblyName.Length == 0)
            {
                if (version == 1 && id >= 0)
                    _nullSlotIds.Add(id);
                continue; // Null or an empty slot. Neither is a concrete link target.
            }
            if (id == -2)
                throw new InvalidDataException("Unity's null RID must not have a concrete type.");
            var schema = ManagedReferenceEditor.ResolveReferencedSchema(file, host,
                record.ClassName, record.NamespaceName, record.AssemblyName);
            if (schema?.m_Nodes is not { Count: > 0 })
                throw new InvalidDataException($"No exact TypeTree for managed reference {id} ({record.NamespaceName}.{record.ClassName}, {record.AssemblyName}).");
            var issues = new List<AssetEditValidationIssue>();
            StructuredTypeContractBuilder.ValidateTypeTreeIntegrity(schema, issues);
            if (issues.Count != 0) throw new InvalidDataException(issues[0].Message);
            string prefix = $"{name}.{key}.data";
            _entries.Add(prefix, new Payload(id, prefix, record.ClassName, schema, record.Data)
            {
                NamespaceName = record.NamespaceName,
                AssemblyName = record.AssemblyName
            });
            _ids.Add(id);
            CollectLinks(schema, record.Data, id, links);
        }
        foreach (var link in links)
            if (!IsNullRid(link.TargetRid) && !_ids.Contains(link.TargetRid))
                throw new InvalidDataException($"Managed link '{link.FieldPath}' in {link.SourceRid?.ToString(CultureInfo.InvariantCulture) ?? "host"} points to missing RID {link.TargetRid}.");

        Links = links.AsReadOnly();
        HasCycles = ContainsCycle(links);
        _reserved = seen;
    }

    private readonly HashSet<long> _reserved;

    // Visit only TypeTree subtrees that actually contain links. RID edges are never
    // recursively expanded, so shared targets and cycles retain their identity.
    private void CollectLinks(TypeTree schema, OrderedDictionary values, long? owner, List<Link> links)
    {
        var nodes = schema.m_Nodes;
        var ends = TypeTreeHelper.GetNextSiblingTable(nodes);
        var containsLink = new bool[nodes.Count];
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            if (nodes[i].m_Type == "ManagedReferencesRegistry") continue;
            containsLink[i] = IsLink(nodes[i].m_Type);
            for (int j = i + 1; !containsLink[i] && j < ends[i]; j = ends[j])
                containsLink[i] = containsLink[j];
        }
        if (containsLink[0]) Visit(0, values, string.Empty);

        void Visit(int i, object? value, string path)
        {
            var node = nodes[i];
            int end = ends[i];
            if (IsLink(node.m_Type))
            {
                if (end != i + 2 || !IsLinkMember(nodes[i + 1]) || nodes[i + 1].m_Name != LinkMember
                    || value is not IDictionary link)
                    throw new InvalidDataException($"Malformed managed link '{path}'.");
                long target = (_version, link[LinkMember]) switch
                {
                    (1, int id) => id,
                    (2 or 3, long rid) => rid,
                    _ => throw new InvalidDataException($"Invalid managed reference ID at '{path}'.")
                };
                links.Add(new Link(owner, path, target));
                return;
            }
            if (i + 1 < end && nodes[i + 1].m_Type == "Array")
            {
                if (i + 3 >= end || value is not IList items)
                    throw new InvalidDataException($"Malformed managed array '{path}'.");
                for (int k = 0; k < items.Count; k++) Visit(i + 3, items[k], $"{path}[{k}]");
                return;
            }
            for (int child = i + 1; child < end; child = ends[child])
            {
                if (!containsLink[child]) continue;
                string field = nodes[child].m_Name;
                object? member = value switch
                {
                    IDictionary dict => dict[field],
                    KeyValuePair<object, object> pair when field == "first" => pair.Key,
                    KeyValuePair<object, object> pair when field == "second" => pair.Value,
                    _ => throw new InvalidDataException($"Malformed managed payload '{path}'.")
                };
                Visit(child, member, path.Length == 0 ? field : $"{path}.{field}");
            }
        }
    }

    private bool ContainsCycle(List<Link> links)
    {
        // Kahn's algorithm handles deep chains without growing the call stack.
        var inbound = _ids.ToDictionary(id => id, _ => 0);
        var edges = links.Where(link => link.SourceRid != null && !IsNullRid(link.TargetRid))
            .ToLookup(link => link.SourceRid!.Value, link => link.TargetRid);
        foreach (var group in edges)
            foreach (var id in group) inbound[id]++;
        var queue = new Queue<long>(_ids.Where(id => inbound[id] == 0));
        int remaining = _ids.Count;
        while (queue.TryDequeue(out long id))
        {
            remaining--;
            foreach (long target in edges[id])
                if (--inbound[target] == 0) queue.Enqueue(target);
        }
        return remaining != 0;
    }

    public bool TryGetPayload(string fieldPath, out Payload? payload, out string localPath)
    {
        payload = null;
        localPath = string.Empty;
        if (!fieldPath.StartsWith(_registry + ".", StringComparison.Ordinal)) return false;
        int end = fieldPath.IndexOf(".data.", _registry.Length + 1, StringComparison.Ordinal);
        if (end < 0 || !_entries.TryGetValue(fieldPath[..(end + 5)], out payload)) return false;
        localPath = fieldPath[(end + 6)..];
        return true;
    }

    public bool IsRegistryPath(string path) =>
        path == _registry || path.StartsWith(_registry + ".", StringComparison.Ordinal);

    // Expand the heterogeneous registry into an object-specific TypeTree for the existing
    // validated byte walker. Neither the file's TypeTree nor the on-disk descriptors change.
    internal TypeTree Bind(TypeTree host, Dictionary<string, GenericSerializedFieldPatch> patches, ObjectReader reader)
    {
        foreach (var (path, patch) in patches)
        {
            if (IsRegistryPath(path) && !TryGetPayload(path, out _, out _))
                throw new InvalidDataException($"The managed type and identity header '{path}' is immutable.");
            if (!path.EndsWith("." + LinkMember, StringComparison.Ordinal)) continue;
            var schema = host;
            string local = path;
            if (TryGetPayload(path, out var entry, out string member))
            {
                schema = entry!.Schema;
                local = member;
            }
            if (IsLinkPath(schema, local)
                && (!long.TryParse(patch.ValueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                    || (!IsNullRid(id) && !_ids.Contains(id))))
                throw new InvalidDataException($"'{path}' must refer to an existing managed RID or null (-2).");
        }

        if (_version == 3)
            return BindFrame(host, reader, patches);

        var nodes = host.m_Nodes;
        int[] siblings = TypeTreeHelper.GetNextSiblingTable(nodes);
        var result = new TypeTree();
        var output = result.m_Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].m_Type != "ManagedReferencesRegistry")
            {
                output.Add(nodes[i]);
                continue;
            }
            int end = siblings[i];
            int prototype = nodes.FindIndex(i + 1, end - i - 1, n => n.m_Type == "ReferencedObject");
            if (prototype < 0) throw new InvalidDataException("Registry lacks its ReferencedObject prototype.");
            int data = nodes.FindIndex(prototype + 1, siblings[prototype] - prototype - 1, n => n.m_Type == "ReferencedObjectData");
            if (data < 0 || siblings[data] != siblings[prototype])
                throw new InvalidDataException("Unsupported managed reference payload layout.");
            var container = nodes[i].Copy();
            container.m_Type = "BoundRegistry";
            output.Add(container);
            output.Add(nodes[i + 1]);
            if (_version == 2) output.Add(new TypeTreeNode("int", "count", 2, false) { m_ByteSize = 4 });
            foreach (var record in _records)
            {
                var item = nodes[prototype].Copy();
                item.m_Type = "BoundReference";
                item.m_Level = 2;
                item.m_Name = record;
                output.Add(item);
                for (int j = prototype + 1; j < data; j++)
                {
                    var field = nodes[j].Copy();
                    field.m_Level += 2 - nodes[prototype].m_Level;
                    if (field.m_Type == "ReferencedManagedType") field.m_Type = "BoundType";
                    output.Add(field);
                }
                var body = nodes[data].Copy();
                body.m_Type = "BoundPayload";
                body.m_Level = 3;
                output.Add(body);
                if (!_entries.TryGetValue($"{_registry}.{record}.data", out var entry)) continue;
                var members = entry.Schema.m_Nodes;
                body.m_MetaFlag |= members[0].m_MetaFlag & 0x4000;
                var ends = TypeTreeHelper.GetNextSiblingTable(members);
                for (int j = 1; j < members.Count; j++)
                {
                    if (members[j].m_Type == "ManagedReferencesRegistry")
                    {
                        j = ends[j] - 1;
                        continue;
                    }
                    var child = members[j].Copy();
                    child.m_Level += 3;
                    output.Add(child);
                }
            }
            if (_version == 1)
            {
                // The v1 Terminus is a type descriptor with no payload.
                for (int j = prototype + 1; j < data; j++)
                {
                    var field = nodes[j].Copy();
                    field.m_Level--;
                    if (field.m_Type == "ReferencedManagedType") field.m_Type = "BoundTerminus";
                    output.Add(field);
                }
            }
            if (nodes.Skip(i + 1).Take(prototype - i - 1).Any(n => (n.m_MetaFlag & 0x4000) != 0 && n.m_Type is "Array" or "vector"))
                container.m_MetaFlag |= 0x4000;
            i = end - 1;
        }
        return result;
    }

    private readonly List<string> _records = new();

    private static bool IsLinkPath(TypeTree tree, string path)
    {
        var nodes = tree.m_Nodes;
        var ends = TypeTreeHelper.GetNextSiblingTable(nodes);
        int parent = 0;
        foreach (var part in path[..path.LastIndexOf('.')].Split('.'))
        {
            string name = part.Split('[')[0];
            int index = parent + 1;
            while (index < ends[parent] && nodes[index].m_Name != name) index = ends[index];
            if (index >= ends[parent]) return false;
            parent = index;
            foreach (char ch in part)
            {
                if (ch != '[') continue;
                if (parent + 3 >= ends[parent] || nodes[parent + 1].m_Type != "Array") return false;
                parent += 3;
            }
        }
        return IsLink(nodes[parent].m_Type);
    }
}
