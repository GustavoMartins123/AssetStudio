using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AssetStudio.BatchExport
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExportMatchKind
    {
        Substring,
        Glob,
        Regex,
        Exact
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum DependencySelectionDirection
    {
        None,
        Forward,
        Reverse,
        Both
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PropertyPredicateOperator
    {
        Exists,
        NotExists,
        Equals,
        NotEquals,
        Contains,
        GreaterThan,
        GreaterThanOrEqual,
        LessThan,
        LessThanOrEqual,
        Regex
    }

    /// <summary>
    /// Stable file-scoped asset identity independent of analysis project references.
    /// </summary>
    public readonly record struct BatchAssetKey : IComparable<BatchAssetKey>
    {
        private static readonly StringComparison ScopeComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static readonly StringComparer ScopeComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        public string FileScopeKey { get; }
        public long PathId { get; }

        public BatchAssetKey(string fileScopeKey, long pathId)
        {
            FileScopeKey = NormalizeScope(fileScopeKey);
            PathId = pathId;
        }

        public string FormattedKey => string.Create(CultureInfo.InvariantCulture, $"{FileScopeKey}#{PathId}");

        public bool Equals(BatchAssetKey other) =>
            PathId == other.PathId
            && string.Equals(FileScopeKey, other.FileScopeKey, ScopeComparison);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(FileScopeKey, ScopeComparer);
            hash.Add(PathId);
            return hash.ToHashCode();
        }

        public int CompareTo(BatchAssetKey other)
        {
            int cmp = string.Compare(FileScopeKey, other.FileScopeKey, ScopeComparison);
            return cmp != 0 ? cmp : PathId.CompareTo(other.PathId);
        }

        public override string ToString() => FormattedKey;

        public static string NormalizeScope(string? scope)
        {
            if (string.IsNullOrWhiteSpace(scope))
            {
                return "unknown";
            }

            return scope.Trim().Replace('\\', '/');
        }

        public static BatchAssetKey FromHandle(AssetHandle handle, Func<SerializedFile, string>? scopeKeyResolver = null)
        {
            ArgumentNullException.ThrowIfNull(handle);
            if (handle.SourceFile != null && scopeKeyResolver != null)
            {
                return new BatchAssetKey(scopeKeyResolver(handle.SourceFile), handle.PathID);
            }

            string scope = !string.IsNullOrWhiteSpace(handle.SerializedFileName)
                ? handle.SerializedFileName
                : (!string.IsNullOrWhiteSpace(handle.OriginalPath) ? handle.OriginalPath : "unknown");
            return new BatchAssetKey(scope, handle.PathID);
        }
    }

    /// <summary>
    /// Abstraction over AssetDependencyGraph (or any custom dependency provider) so core batch export
    /// stays decoupled from AssetStudio.Analysis while CLI/GUI/tests plug in the full dependency graph.
    /// </summary>
    public interface IBatchDependencyResolver
    {
        BatchAssetKey GetAssetKey(AssetHandle handle);

        IReadOnlyCollection<BatchAssetKey> GetDependencies(
            BatchAssetKey seed,
            bool transitive,
            int maxDepth,
            bool includeHeuristics);

        IReadOnlyCollection<BatchAssetKey> GetConsumers(
            BatchAssetKey seed,
            bool transitive,
            int maxDepth,
            bool includeHeuristics);
    }

    public sealed class ExportStringMatcher
    {
        public string Pattern { get; set; } = string.Empty;
        public ExportMatchKind MatchKind { get; set; } = ExportMatchKind.Substring;
        public bool CaseSensitive { get; set; }

        public ExportStringMatcher Clone() => new()
        {
            Pattern = Pattern,
            MatchKind = MatchKind,
            CaseSensitive = CaseSensitive
        };

        public bool IsMatch(string? input)
        {
            if (string.IsNullOrEmpty(Pattern))
            {
                return true;
            }

            string candidate = input ?? string.Empty;
            StringComparison comparison = CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

            switch (MatchKind)
            {
                case ExportMatchKind.Exact:
                    return string.Equals(candidate, Pattern, comparison);
                case ExportMatchKind.Substring:
                    return candidate.Contains(Pattern, comparison);
                case ExportMatchKind.Glob:
                    return Regex.IsMatch(candidate, GlobToRegex(Pattern), GetRegexOptions(CaseSensitive), TimeSpan.FromSeconds(2));
                case ExportMatchKind.Regex:
                    return Regex.IsMatch(candidate, Pattern, GetRegexOptions(CaseSensitive), TimeSpan.FromSeconds(2));
                default:
                    return false;
            }
        }

        public void Validate(List<string> errors, string context)
        {
            if (MatchKind == ExportMatchKind.Regex && !string.IsNullOrEmpty(Pattern))
            {
                try
                {
                    _ = new Regex(Pattern, GetRegexOptions(CaseSensitive), TimeSpan.FromSeconds(2));
                }
                catch (ArgumentException ex)
                {
                    errors.Add($"Invalid regex pattern in {context} ('{Pattern}'): {ex.Message}");
                }
            }
        }

        private static RegexOptions GetRegexOptions(bool caseSensitive)
        {
            var opts = RegexOptions.CultureInvariant;
            if (!caseSensitive)
            {
                opts |= RegexOptions.IgnoreCase;
            }
            return opts;
        }

        private static string GlobToRegex(string glob)
        {
            var sb = new StringBuilder(glob.Length * 2 + 2);
            sb.Append('^');
            for (int i = 0; i < glob.Length; i++)
            {
                char c = glob[i];
                switch (c)
                {
                    case '*':
                        sb.Append(".*");
                        break;
                    case '?':
                        sb.Append('.');
                        break;
                    default:
                        sb.Append(Regex.Escape(c.ToString()));
                        break;
                }
            }
            sb.Append('$');
            return sb.ToString();
        }
    }

    public sealed class ExportDependencyFilterSpec
    {
        public DependencySelectionDirection Direction { get; set; } = DependencySelectionDirection.None;
        public bool Transitive { get; set; } = true;
        public int MaxDepth { get; set; } = 64;
        public bool IncludeSeeds { get; set; } = true;
        public bool IncludeHeuristics { get; set; }
        public bool ApplyTypeFilterAfterDependencies { get; set; }

        public ExportDependencyFilterSpec Clone() => new()
        {
            Direction = Direction,
            Transitive = Transitive,
            MaxDepth = MaxDepth,
            IncludeSeeds = IncludeSeeds,
            IncludeHeuristics = IncludeHeuristics,
            ApplyTypeFilterAfterDependencies = ApplyTypeFilterAfterDependencies
        };
    }

    public sealed class ExportPropertyPredicate
    {
        public string PropertyPath { get; set; } = string.Empty;
        public PropertyPredicateOperator Operator { get; set; } = PropertyPredicateOperator.Equals;
        public string? Value { get; set; }
        public bool CaseSensitive { get; set; }

        public ExportPropertyPredicate Clone() => new()
        {
            PropertyPath = PropertyPath,
            Operator = Operator,
            Value = Value,
            CaseSensitive = CaseSensitive
        };

        public void Validate(List<string> errors)
        {
            if (string.IsNullOrWhiteSpace(PropertyPath))
            {
                errors.Add("Property predicate requires a non-empty PropertyPath.");
            }

            if (Operator == PropertyPredicateOperator.Regex && !string.IsNullOrEmpty(Value))
            {
                try
                {
                    var opts = CaseSensitive ? RegexOptions.CultureInvariant : RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
                    _ = new Regex(Value, opts, TimeSpan.FromSeconds(2));
                }
                catch (ArgumentException ex)
                {
                    errors.Add($"Invalid regex in property predicate '{PropertyPath}': {ex.Message}");
                }
            }
        }
    }

    public sealed class ExportFilterSpec
    {
        public List<ClassIDType> IncludeTypes { get; set; } = new();
        public List<ClassIDType> ExcludeTypes { get; set; } = new();
        public List<ExportStringMatcher> NamePatterns { get; set; } = new();
        public List<ExportStringMatcher> ContainerPatterns { get; set; } = new();
        public List<ExportStringMatcher> SourceFilePatterns { get; set; } = new();
        public long? MinByteSize { get; set; }
        public long? MaxByteSize { get; set; }
        public ExportDependencyFilterSpec? Dependencies { get; set; }
        public List<ExportPropertyPredicate> PropertyPredicates { get; set; } = new();

        public ExportFilterSpec Clone() => new()
        {
            IncludeTypes = new List<ClassIDType>(IncludeTypes),
            ExcludeTypes = new List<ClassIDType>(ExcludeTypes),
            NamePatterns = NamePatterns.Select(m => m.Clone()).ToList(),
            ContainerPatterns = ContainerPatterns.Select(m => m.Clone()).ToList(),
            SourceFilePatterns = SourceFilePatterns.Select(m => m.Clone()).ToList(),
            MinByteSize = MinByteSize,
            MaxByteSize = MaxByteSize,
            Dependencies = Dependencies?.Clone(),
            PropertyPredicates = PropertyPredicates.Select(p => p.Clone()).ToList()
        };

        public void Validate(List<string> errors)
        {
            if (MinByteSize.HasValue && MinByteSize.Value < 0)
            {
                errors.Add("Filter.MinByteSize cannot be negative.");
            }

            if (MaxByteSize.HasValue && MaxByteSize.Value < 0)
            {
                errors.Add("Filter.MaxByteSize cannot be negative.");
            }

            if (MinByteSize.HasValue && MaxByteSize.HasValue && MinByteSize.Value > MaxByteSize.Value)
            {
                errors.Add("Filter.MinByteSize cannot be greater than Filter.MaxByteSize.");
            }

            foreach (var matcher in NamePatterns)
            {
                matcher.Validate(errors, "Filter.NamePatterns");
            }

            foreach (var matcher in ContainerPatterns)
            {
                matcher.Validate(errors, "Filter.ContainerPatterns");
            }

            foreach (var matcher in SourceFilePatterns)
            {
                matcher.Validate(errors, "Filter.SourceFilePatterns");
            }

            if (Dependencies != null && Dependencies.MaxDepth <= 0)
            {
                errors.Add("Filter.Dependencies.MaxDepth must be positive.");
            }

            foreach (var predicate in PropertyPredicates)
            {
                predicate.Validate(errors);
            }
        }
    }

    public static class ExportFilterEvaluator
    {
        public static List<AssetHandle> SelectHandles(
            AssetsManager assetsManager,
            ExportFilterSpec? filter,
            IBatchDependencyResolver? dependencyResolver = null,
            ISet<ClassIDType>? defaultExportableTypes = null)
        {
            ArgumentNullException.ThrowIfNull(assetsManager);

            var allHandles = CanonicalSort(GetAllHandles(assetsManager));
            if (allHandles.Count == 0)
            {
                return allHandles;
            }

            var spec = filter ?? new ExportFilterSpec();
            var includeTypes = spec.IncludeTypes.Count > 0
                ? new HashSet<ClassIDType>(spec.IncludeTypes)
                : (defaultExportableTypes != null ? new HashSet<ClassIDType>(defaultExportableTypes) : null);
            var excludeTypes = spec.ExcludeTypes.Count > 0
                ? new HashSet<ClassIDType>(spec.ExcludeTypes)
                : null;

            bool hasDependencySelection = spec.Dependencies != null
                && spec.Dependencies.Direction != DependencySelectionDirection.None;

            // Step 1: Select seed handles matching metadata + property predicates.
            var seeds = new List<AssetHandle>(allHandles.Count);
            for (int i = 0; i < allHandles.Count; i++)
            {
                var handle = allHandles[i];
                if (!MatchesTypeFilter(handle.Type, includeTypes, excludeTypes))
                {
                    continue;
                }

                if (!MatchesMetadataFilter(handle, spec))
                {
                    continue;
                }

                if (spec.PropertyPredicates.Count > 0)
                {
                    var obj = handle.RealObject ?? assetsManager.ResolveHandle(handle);
                    if (obj == null || !MatchesAllPropertyPredicates(obj, spec.PropertyPredicates))
                    {
                        continue;
                    }
                }

                seeds.Add(handle);
            }

            if (!hasDependencySelection)
            {
                return seeds;
            }

            if (dependencyResolver == null)
            {
                throw new InvalidOperationException(
                    "Dependency filtering was requested, but no IBatchDependencyResolver was supplied.");
            }

            var depSpec = spec.Dependencies!;
            var handleByKey = new Dictionary<BatchAssetKey, AssetHandle>(allHandles.Count);
            for (int i = 0; i < allHandles.Count; i++)
            {
                var h = allHandles[i];
                var key = dependencyResolver.GetAssetKey(h);
                handleByKey.TryAdd(key, h);
            }

            var selectedKeys = new HashSet<BatchAssetKey>();
            for (int i = 0; i < seeds.Count; i++)
            {
                var seedKey = dependencyResolver.GetAssetKey(seeds[i]);
                if (depSpec.IncludeSeeds)
                {
                    selectedKeys.Add(seedKey);
                }

                if (depSpec.Direction is DependencySelectionDirection.Forward or DependencySelectionDirection.Both)
                {
                    var deps = dependencyResolver.GetDependencies(
                        seedKey,
                        depSpec.Transitive,
                        depSpec.MaxDepth,
                        depSpec.IncludeHeuristics);
                    foreach (var depKey in deps)
                    {
                        selectedKeys.Add(depKey);
                    }
                }

                if (depSpec.Direction is DependencySelectionDirection.Reverse or DependencySelectionDirection.Both)
                {
                    var consumers = dependencyResolver.GetConsumers(
                        seedKey,
                        depSpec.Transitive,
                        depSpec.MaxDepth,
                        depSpec.IncludeHeuristics);
                    foreach (var consumerKey in consumers)
                    {
                        selectedKeys.Add(consumerKey);
                    }
                }
            }

            var result = new List<AssetHandle>(selectedKeys.Count);
            foreach (var key in selectedKeys)
            {
                if (!handleByKey.TryGetValue(key, out var handle))
                {
                    continue;
                }

                if (excludeTypes != null && excludeTypes.Contains(handle.Type))
                {
                    continue;
                }

                if (depSpec.ApplyTypeFilterAfterDependencies
                    && includeTypes != null
                    && !includeTypes.Contains(handle.Type))
                {
                    continue;
                }

                result.Add(handle);
            }

            return CanonicalSort(result);
        }

        public static List<AssetHandle> GetAllHandles(AssetsManager assetsManager)
        {
            ArgumentNullException.ThrowIfNull(assetsManager);

            var indexed = assetsManager.ProjectIndex.GetHandles().ToList();
            if (indexed.Count > 0)
            {
                return indexed;
            }

            var result = new List<AssetHandle>();
            if (assetsManager.assetsFileList == null || assetsManager.assetsFileList.Count == 0)
            {
                return result;
            }

            var containers = new Dictionary<Object, string>(ReferenceEqualityComparer.Instance);
            for (int f = 0; f < assetsManager.assetsFileList.Count; f++)
            {
                var file = assetsManager.assetsFileList[f];
                if (file == null)
                {
                    continue;
                }

                var objects = file.SnapshotObjects();
                for (int i = 0; i < objects.Length; i++)
                {
                    if (objects[i] is AssetBundle bundle && bundle.m_Container != null)
                    {
                        foreach (var kv in bundle.m_Container)
                        {
                            if (kv.Value?.asset != null && kv.Value.asset.TryGet(out var target) && target != null)
                            {
                                containers.TryAdd(target, kv.Key ?? string.Empty);
                            }
                        }
                    }
                    else if (objects[i] is ResourceManager rm && rm.m_Container != null)
                    {
                        foreach (var kv in rm.m_Container)
                        {
                            if (kv.Value != null && kv.Value.TryGet(out var target) && target != null)
                            {
                                containers.TryAdd(target, kv.Key ?? string.Empty);
                            }
                        }
                    }
                }
            }

            for (int f = 0; f < assetsManager.assetsFileList.Count; f++)
            {
                var file = assetsManager.assetsFileList[f];
                if (file == null)
                {
                    continue;
                }

                var origin = AssetHandleOrigin.Intern(file);
                var objects = file.SnapshotObjects();
                for (int i = 0; i < objects.Length; i++)
                {
                    var obj = objects[i];
                    if (obj == null)
                    {
                        continue;
                    }

                    file.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info);
                    string name = obj is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
                        ? named.m_Name
                        : string.Empty;
                    containers.TryGetValue(obj, out string? container);

                    result.Add(AssetHandle.CreateWithOrigin(
                        origin,
                        uniqueId: null,
                        pathId: obj.m_PathID,
                        name: name,
                        type: obj.type,
                        container: container ?? string.Empty,
                        byteStart: info?.byteStart ?? 0,
                        byteSize: info?.byteSize ?? 0,
                        sourceFile: file,
                        realObject: obj));
                }
            }

            return result;
        }

        public static List<AssetHandle> CanonicalSort(IEnumerable<AssetHandle> handles)
        {
            return handles
                .OrderBy(h => h.SerializedFileName ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(h => h.OriginalPath ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(h => h.PathID)
                .ThenBy(h => (int)h.Type)
                .ThenBy(h => h.Name ?? string.Empty, StringComparer.Ordinal)
                .ToList();
        }

        private static bool MatchesTypeFilter(
            ClassIDType assetType,
            HashSet<ClassIDType>? includeTypes,
            HashSet<ClassIDType>? excludeTypes)
        {
            if (includeTypes != null && !includeTypes.Contains(assetType))
            {
                return false;
            }

            if (excludeTypes != null && excludeTypes.Contains(assetType))
            {
                return false;
            }

            return true;
        }

        private static bool MatchesMetadataFilter(AssetHandle handle, ExportFilterSpec spec)
        {
            if (spec.MinByteSize.HasValue && handle.ByteSize < spec.MinByteSize.Value)
            {
                return false;
            }

            if (spec.MaxByteSize.HasValue && handle.ByteSize > spec.MaxByteSize.Value)
            {
                return false;
            }

            if (spec.NamePatterns.Count > 0 && !MatchesAny(handle.Name, spec.NamePatterns))
            {
                return false;
            }

            if (spec.ContainerPatterns.Count > 0 && !MatchesAny(handle.Container, spec.ContainerPatterns))
            {
                return false;
            }

            if (spec.SourceFilePatterns.Count > 0
                && !MatchesAny(handle.SerializedFileName, spec.SourceFilePatterns)
                && !MatchesAny(handle.OriginalPath, spec.SourceFilePatterns))
            {
                return false;
            }

            return true;
        }

        private static bool MatchesAny(string? candidate, List<ExportStringMatcher> matchers)
        {
            for (int i = 0; i < matchers.Count; i++)
            {
                if (matchers[i].IsMatch(candidate))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool MatchesAllPropertyPredicates(Object obj, IReadOnlyList<ExportPropertyPredicate> predicates)
        {
            if (predicates == null || predicates.Count == 0)
            {
                return true;
            }

            OrderedDictionary? typeTreeDict = null;
            bool triedTypeTree = false;

            for (int i = 0; i < predicates.Count; i++)
            {
                var predicate = predicates[i];
                bool found = TryResolveObjectProperty(obj, predicate.PropertyPath, out object? rawValue);
                if (!found)
                {
                    if (!triedTypeTree)
                    {
                        triedTypeTree = true;
                        try
                        {
                            typeTreeDict = obj.ToType();
                        }
                        catch
                        {
                            typeTreeDict = null;
                        }
                    }

                    if (typeTreeDict != null)
                    {
                        found = TryResolveDictionaryPath(typeTreeDict, predicate.PropertyPath, out rawValue);
                    }
                }

                if (!EvaluatePredicate(found, rawValue, predicate))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryResolveObjectProperty(Object obj, string propertyPath, out object? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(propertyPath))
            {
                return false;
            }

            string[] segments = propertyPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0)
            {
                return false;
            }

            object? current = obj;
            for (int i = 0; i < segments.Length; i++)
            {
                if (current == null)
                {
                    return false;
                }

                string seg = segments[i];
                if (current is IDictionary dict)
                {
                    if (!TryGetDictionaryValue(dict, seg, out current))
                    {
                        return false;
                    }
                    continue;
                }

                var type = current.GetType();
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
                var field = type.GetField(seg, flags);
                if (field != null)
                {
                    current = field.GetValue(current);
                    continue;
                }

                var prop = type.GetProperty(seg, flags);
                if (prop != null && prop.GetIndexParameters().Length == 0)
                {
                    current = prop.GetValue(current);
                    continue;
                }

                return false;
            }

            value = current;
            return true;
        }

        private static bool TryResolveDictionaryPath(OrderedDictionary root, string propertyPath, out object? value)
        {
            value = null;
            string[] segments = propertyPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0)
            {
                return false;
            }

            object? current = root;
            for (int i = 0; i < segments.Length; i++)
            {
                if (current is not IDictionary dict)
                {
                    return false;
                }

                if (!TryGetDictionaryValue(dict, segments[i], out current))
                {
                    return false;
                }
            }

            value = current;
            return true;
        }

        private static bool TryGetDictionaryValue(IDictionary dict, string key, out object? value)
        {
            if (dict.Contains(key))
            {
                value = dict[key];
                return true;
            }

            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Key is string s && string.Equals(s, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = entry.Value;
                    return true;
                }
            }

            value = null;
            return false;
        }

        private static bool EvaluatePredicate(bool found, object? rawValue, ExportPropertyPredicate predicate)
        {
            switch (predicate.Operator)
            {
                case PropertyPredicateOperator.Exists:
                    return found && rawValue != null;
                case PropertyPredicateOperator.NotExists:
                    return !found || rawValue == null;
            }

            if (!found || rawValue == null)
            {
                return false;
            }

            string expected = predicate.Value ?? string.Empty;
            string actualText = Convert.ToString(rawValue, CultureInfo.InvariantCulture) ?? string.Empty;
            StringComparison cmp = predicate.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

            switch (predicate.Operator)
            {
                case PropertyPredicateOperator.Equals:
                    if (TryCompareNumeric(rawValue, expected, out int eqCmp))
                    {
                        return eqCmp == 0;
                    }
                    return string.Equals(actualText, expected, cmp);

                case PropertyPredicateOperator.NotEquals:
                    if (TryCompareNumeric(rawValue, expected, out int neqCmp))
                    {
                        return neqCmp != 0;
                    }
                    return !string.Equals(actualText, expected, cmp);

                case PropertyPredicateOperator.Contains:
                    return actualText.Contains(expected, cmp);

                case PropertyPredicateOperator.GreaterThan:
                    return TryCompareNumeric(rawValue, expected, out int gtCmp) && gtCmp > 0;

                case PropertyPredicateOperator.GreaterThanOrEqual:
                    return TryCompareNumeric(rawValue, expected, out int gteCmp) && gteCmp >= 0;

                case PropertyPredicateOperator.LessThan:
                    return TryCompareNumeric(rawValue, expected, out int ltCmp) && ltCmp < 0;

                case PropertyPredicateOperator.LessThanOrEqual:
                    return TryCompareNumeric(rawValue, expected, out int lteCmp) && lteCmp <= 0;

                case PropertyPredicateOperator.Regex:
                    var opts = predicate.CaseSensitive
                        ? RegexOptions.CultureInvariant
                        : RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
                    return Regex.IsMatch(actualText, expected, opts, TimeSpan.FromSeconds(2));

                default:
                    return false;
            }
        }

        private static bool TryCompareNumeric(object rawValue, string expectedText, out int comparison)
        {
            comparison = 0;
            if (!double.TryParse(expectedText, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double expectedNum))
            {
                return false;
            }

            double actualNum;
            switch (rawValue)
            {
                case sbyte v: actualNum = v; break;
                case byte v: actualNum = v; break;
                case short v: actualNum = v; break;
                case ushort v: actualNum = v; break;
                case int v: actualNum = v; break;
                case uint v: actualNum = v; break;
                case long v: actualNum = v; break;
                case ulong v: actualNum = v; break;
                case float v: actualNum = v; break;
                case double v: actualNum = v; break;
                case decimal v: actualNum = (double)v; break;
                default:
                    string? text = Convert.ToString(rawValue, CultureInfo.InvariantCulture);
                    if (string.IsNullOrWhiteSpace(text)
                        || !double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out actualNum))
                    {
                        return false;
                    }
                    break;
            }

            comparison = actualNum.CompareTo(expectedNum);
            return true;
        }
    }
}
