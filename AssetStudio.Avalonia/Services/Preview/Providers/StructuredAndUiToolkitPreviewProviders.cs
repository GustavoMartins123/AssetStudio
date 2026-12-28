#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Scripting;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public sealed class StructuredMonoBehaviourPreviewPayload : IDisposable
    {
        public MonoBehaviour? MonoBehaviour { get; init; }
        public bool IsScriptableObject { get; init; }
        public string ScriptClassName { get; init; } = string.Empty;
        public string ScriptNamespace { get; init; } = string.Empty;
        public string ScriptAssemblyName { get; init; } = string.Empty;
        public string ScriptFullName { get; init; } = string.Empty;
        public MonoBehaviourTreeBuildResult TreeResult { get; init; } = MonoBehaviourTreeBuildResult.Empty;
        public string JsonText { get; init; } = string.Empty;
        public string SummaryText { get; init; } = string.Empty;

        public void Dispose()
        {
        }
    }

    public sealed class MonoScriptPreviewPayload : IDisposable
    {
        public MonoScript? MonoScript { get; init; }
        public ScriptDecompilationResult? DecompilationResult { get; init; }
        public string AssemblyName { get; init; } = string.Empty;
        public string Namespace { get; init; } = string.Empty;
        public string ClassName { get; init; } = string.Empty;
        public string FullName { get; init; } = string.Empty;
        public string SourceCode { get; init; } = string.Empty;
        public bool Succeeded { get; init; }

        public void Dispose()
        {
        }
    }

    public enum UiToolkitAssetKind
    {
        Unknown = 0,
        VisualTreeAsset = 1,
        StyleSheet = 2,
        ThemeStyleSheet = 3,
        PanelSettings = 4,
        UIDocument = 5,
        RawUxmlTextAsset = 6,
        RawUssTextAsset = 7
    }

    public sealed record UiToolkitColorSwatch(
        string Label,
        string HexRgba,
        float R,
        float G,
        float B,
        float A);

    public sealed class UiToolkitPreviewPayload : IDisposable
    {
        private int _disposed;

        public UiToolkitAssetKind Kind { get; init; }
        public string FormattedContent { get; init; } = string.Empty;
        public string SummaryText { get; init; } = string.Empty;
        public int ElementCount { get; init; }
        public int TemplateCount { get; init; }
        public int RuleCount { get; init; }
        public IReadOnlyList<UiToolkitColorSwatch> ColorSwatches { get; init; } = Array.Empty<UiToolkitColorSwatch>();
        public IReadOnlyDictionary<string, string> Bindings { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public MonoBehaviourTreeBuildResult? PropertyTree { get; init; }
        public UiToolkitComputedDocument? ComputedDocument { get; init; }
        public SKBitmap? RenderedPreviewBitmap { get; init; }
        public bool OwnsRenderedPreviewBitmap { get; init; } = true;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsRenderedPreviewBitmap)
            {
                RenderedPreviewBitmap?.Dispose();
            }
        }
    }

    internal static class StructuredMonoBehaviourSupport
    {
        public const string SerializedFieldsPropertyKey = "SerializedFields";
        public const string TypeTreeConverterServiceKey = "MonoBehaviourTypeTreeConverter";
        public const string PPtrResolverServiceKey = "preview.monobehaviour.pptrResolver";

        public static readonly MonoBehaviourTreeBuildOptions UnrestrictedTreeOptions = new()
        {
            MaxDepth = int.MaxValue,
            MaxArrayElements = int.MaxValue,
            MaxTotalNodes = int.MaxValue,
            MaxStringPreviewLength = int.MaxValue,
            InitialExpandDepth = 1
        };

        public static Func<int, long, AssetReferenceItem?>? ResolvePPtrResolver(
            PreviewPipelineContext context,
            MonoBehaviour? mono)
        {
            if (context.TryGetService<Func<MonoBehaviour?, Func<int, long, AssetReferenceItem?>?>>(PPtrResolverServiceKey, out var perMonoFactory)
                && perMonoFactory != null)
            {
                return perMonoFactory(mono);
            }

            if (context.TryGetService<Func<SerializedFile?, int, long, AssetReferenceItem?>>(PPtrResolverServiceKey, out var fileResolver)
                && fileResolver != null)
            {
                var sourceFile = mono?.assetsFile;
                return (fileId, pathId) => fileResolver(sourceFile, fileId, pathId);
            }

            if (context.TryGetService<Func<int, long, AssetReferenceItem?>>(PPtrResolverServiceKey, out var directResolver)
                && directResolver != null)
            {
                return directResolver;
            }

            return null;
        }

        public static (string ClassName, string Namespace, string AssemblyName) ResolveScriptIdentity(
            PreviewCapabilityContext capContext,
            MonoBehaviour? mono)
        {
            string className = capContext.ScriptClassName ?? string.Empty;
            string ns = capContext.ScriptNamespace ?? string.Empty;
            string assemblyName = capContext.ScriptAssemblyName ?? string.Empty;

            if (mono?.m_Script != null && !mono.m_Script.IsNull && mono.m_Script.TryGet(out var script) && script != null)
            {
                if (string.IsNullOrWhiteSpace(className)) className = script.m_ClassName ?? string.Empty;
                if (string.IsNullOrWhiteSpace(ns)) ns = script.m_Namespace ?? string.Empty;
                if (string.IsNullOrWhiteSpace(assemblyName)) assemblyName = script.m_AssemblyName ?? string.Empty;
            }

            return (className, ns, assemblyName);
        }

        public static string FormatFullTypeName(string ns, string className)
        {
            if (string.IsNullOrWhiteSpace(className))
            {
                return string.Empty;
            }

            return !string.IsNullOrWhiteSpace(ns) ? $"{ns}.{className}" : className;
        }

        public static bool IsStandaloneScriptableObject(PreviewCapabilityContext context)
        {
            if (context.AssetObject is MonoBehaviour mono)
            {
                return mono.m_GameObject == null || mono.m_GameObject.IsNull;
            }

            return context.Properties.TryGetValue("IsScriptableObject", out var raw) && raw is true;
        }

        public static async ValueTask<(OrderedDictionary? Fields, string? FallbackDump)> ReadFieldsAsync(
            PreviewPipelineContext context,
            MonoBehaviour? mono,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (context.CapabilityContext.Properties.TryGetValue(SerializedFieldsPropertyKey, out var rawFields)
                && rawFields is OrderedDictionary preloaded)
            {
                return (preloaded, null);
            }

            if (mono == null)
            {
                return (null, null);
            }

            var typeTree = mono.serializedType?.m_Type;
            if (typeTree == null
                && context.TryGetService<Func<MonoBehaviour, CancellationToken, Task<TypeTree>>>(TypeTreeConverterServiceKey, out var converter)
                && converter != null)
            {
                try
                {
                    typeTree = await converter(mono, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    typeTree = null;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (typeTree != null)
            {
                try
                {
                    var fields = mono.ToType(typeTree);
                    if (fields != null)
                    {
                        return (fields, null);
                    }
                }
                catch
                {
                }
            }

            try
            {
                var dump = typeTree != null ? mono.Dump(typeTree) : mono.Dump();
                return (null, dump);
            }
            catch (Exception ex)
            {
                return (null, $"Failed to inspect MonoBehaviour fields: {ex.Message}");
            }
        }

        public static (MonoBehaviourTreeBuildResult Tree, string JsonText) BuildTreeAndJson(
            OrderedDictionary? fields,
            string scriptTitle,
            string? fallbackDump,
            CancellationToken cancellationToken,
            Func<int, long, AssetReferenceItem?>? pptrResolver = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fields == null)
            {
                var emptyTree = new MonoBehaviourTreeBuildResult
                {
                    Roots = Array.Empty<AssetPropertyNode>(),
                    TotalNodeCount = 0,
                    PPtrCount = 0,
                    WasTruncated = false,
                    ScriptTitle = scriptTitle,
                    SummaryText = "0 fields"
                };
                return (emptyTree, fallbackDump ?? string.Empty);
            }

            var tree = MonoBehaviourTreeBuilder.Build(
                fields,
                pptrResolver: pptrResolver,
                scriptTitle: scriptTitle,
                options: UnrestrictedTreeOptions,
                cancellationToken: cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            string jsonText;
            try
            {
                using var sw = new StringWriter(CultureInfo.InvariantCulture);
                TypeTreeJsonWriter.Write(sw, fields, cancellationToken, maxExpansionBytes: long.MaxValue);
                jsonText = sw.ToString();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                jsonText = fallbackDump ?? $"JSON formatting error: {ex.Message}";
            }

            return (tree, jsonText);
        }
    }

    public sealed class MonoBehaviourPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.monobehaviour";
        public const string PPtrResolverServiceKey = StructuredMonoBehaviourSupport.PPtrResolverServiceKey;

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.MonoBehaviour };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "MonoBehaviour Preview",
            Priority: 60,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.MonoBehaviour,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            if (context.EffectiveClassId != ClassIDType.MonoBehaviour && context.AssetObject is not MonoBehaviour)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a MonoBehaviour.");
            }

            return PreviewCapabilityVerdict.Supported(
                specificity: 10,
                reason: "Matched generic MonoBehaviour (yields to specialized MonoBehaviour and ScriptableObject providers).");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mono = context.Request.AssetObject as MonoBehaviour ?? context.CapabilityContext.AssetObject as MonoBehaviour;
            if (mono == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var deps = new List<AssetStudio.Object> { mono };
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinned, mono);

            if (mono.m_Script != null && !mono.m_Script.IsNull && mono.m_Script.TryGet(out var script) && script != null)
            {
                deps.Add(script);
                PreviewProviderSupport.AddSourceFileIfPresent(pinned, script);
            }

            if (mono.m_GameObject != null && !mono.m_GameObject.IsNull && mono.m_GameObject.TryGet(out var go) && go != null)
            {
                deps.Add(go);
                PreviewProviderSupport.AddSourceFileIfPresent(pinned, go);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: deps,
                pinnedSourceFiles: new List<string>(pinned)));
        }

        public async ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            var mono = context.Request.AssetObject as MonoBehaviour ?? context.CapabilityContext.AssetObject as MonoBehaviour;
            var (fields, fallbackDump) = await StructuredMonoBehaviourSupport.ReadFieldsAsync(context, mono, cancellationToken).ConfigureAwait(false);
            var (className, ns, assemblyName) = StructuredMonoBehaviourSupport.ResolveScriptIdentity(context.CapabilityContext, mono);

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["MonoBehaviour"] = mono,
                ["FallbackDump"] = fallbackDump,
                ["ScriptClassName"] = className,
                ["ScriptNamespace"] = ns,
                ["ScriptAssemblyName"] = assemblyName
            };

            return new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: fields,
                formatName: !string.IsNullOrWhiteSpace(className) ? className : "MonoBehaviour",
                sourceKind: fields != null ? "monobehaviour-typetree" : "monobehaviour-dump",
                estimatedMemory: new PreviewMemorySnapshot((fallbackDump?.Length ?? 0) * 2L, 0, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: false);
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mono = decoded.Metadata.TryGetValue("MonoBehaviour", out var rawMb) ? rawMb as MonoBehaviour : null;
            var fallbackDump = decoded.Metadata.TryGetValue("FallbackDump", out var rawDump) ? rawDump as string : null;
            var className = decoded.Metadata.TryGetValue("ScriptClassName", out var rawClass) && rawClass is string c ? c : string.Empty;
            var ns = decoded.Metadata.TryGetValue("ScriptNamespace", out var rawNs) && rawNs is string n ? n : string.Empty;
            var assemblyName = decoded.Metadata.TryGetValue("ScriptAssemblyName", out var rawAsm) && rawAsm is string a ? a : string.Empty;

            var fullType = StructuredMonoBehaviourSupport.FormatFullTypeName(ns, className);
            var displayTitle = !string.IsNullOrWhiteSpace(fullType)
                ? fullType
                : PreviewProviderSupport.ResolveDisplayName(context);

            var pptrResolver = StructuredMonoBehaviourSupport.ResolvePPtrResolver(context, mono);
            var (tree, jsonText) = StructuredMonoBehaviourSupport.BuildTreeAndJson(
                decoded.Data as OrderedDictionary,
                displayTitle,
                fallbackDump,
                cancellationToken,
                pptrResolver);

            var payload = new StructuredMonoBehaviourPreviewPayload
            {
                MonoBehaviour = mono,
                IsScriptableObject = false,
                ScriptClassName = className,
                ScriptNamespace = ns,
                ScriptAssemblyName = assemblyName,
                ScriptFullName = fullType,
                TreeResult = tree,
                JsonText = jsonText,
                SummaryText = tree.SummaryText
            };

            long managedBytes = (long)jsonText.Length * 2L + (long)tree.TotalNodeCount * 128L;
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.MonoBehaviour,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0),
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as StructuredMonoBehaviourPreviewPayload ?? new StructuredMonoBehaviourPreviewPayload();
            var baseName = PreviewProviderSupport.ResolveDisplayName(context);
            string title = !string.IsNullOrWhiteSpace(payload.ScriptFullName)
                && !string.Equals(baseName, payload.ScriptFullName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(baseName, payload.ScriptClassName, StringComparison.OrdinalIgnoreCase)
                ? $"{baseName} ({payload.ScriptFullName})"
                : (!string.IsNullOrWhiteSpace(payload.ScriptFullName) ? payload.ScriptFullName : baseName);

            var badges = new List<string> { "MonoBehaviour" };
            if (!string.IsNullOrWhiteSpace(payload.ScriptClassName))
            {
                badges.Add(payload.ScriptClassName);
            }

            if (!string.IsNullOrWhiteSpace(payload.ScriptAssemblyName))
            {
                badges.Add(payload.ScriptAssemblyName);
            }

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.MonoBehaviour,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = !string.IsNullOrWhiteSpace(payload.ScriptAssemblyName)
                    ? $"{payload.ScriptFullName} • {payload.ScriptAssemblyName}"
                    : payload.SummaryText,
                MetadataSummary = payload.SummaryText,
                TextContent = payload.JsonText,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsScriptableObject"] = false,
                    ["ScriptClassName"] = payload.ScriptClassName,
                    ["ScriptNamespace"] = payload.ScriptNamespace,
                    ["ScriptAssemblyName"] = payload.ScriptAssemblyName,
                    ["ScriptFullName"] = payload.ScriptFullName,
                    ["PropertyTree"] = payload.TreeResult,
                    ["NodeCount"] = payload.TreeResult.TotalNodeCount,
                    ["PPtrCount"] = payload.TreeResult.PPtrCount
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var memory = presentation.EstimatedMemory;
            return new DelegatePreviewActiveHandle(DefaultProviderId, PreviewSurfaceKind.MonoBehaviour, captureMemory: () => memory);
        }
    }

    public sealed class ScriptableObjectPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.scriptableobject";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.MonoBehaviour };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "ScriptableObject Preview",
            Priority: 70,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.MonoBehaviour,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            if (context.EffectiveClassId != ClassIDType.MonoBehaviour && context.AssetObject is not MonoBehaviour)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a MonoBehaviour/ScriptableObject.");
            }

            if (!StructuredMonoBehaviourSupport.IsStandaloneScriptableObject(context))
            {
                return PreviewCapabilityVerdict.Unsupported("MonoBehaviour is attached to a GameObject (not a standalone ScriptableObject).");
            }

            return PreviewCapabilityVerdict.Supported(
                specificity: 15,
                reason: "Matched standalone ScriptableObject asset (MonoBehaviour with null m_GameObject).");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mono = context.Request.AssetObject as MonoBehaviour ?? context.CapabilityContext.AssetObject as MonoBehaviour;
            if (mono == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var deps = new List<AssetStudio.Object> { mono };
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinned, mono);

            if (mono.m_Script != null && !mono.m_Script.IsNull && mono.m_Script.TryGet(out var script) && script != null)
            {
                deps.Add(script);
                PreviewProviderSupport.AddSourceFileIfPresent(pinned, script);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: deps,
                pinnedSourceFiles: new List<string>(pinned)));
        }

        public async ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            var mono = context.Request.AssetObject as MonoBehaviour ?? context.CapabilityContext.AssetObject as MonoBehaviour;
            var (fields, fallbackDump) = await StructuredMonoBehaviourSupport.ReadFieldsAsync(context, mono, cancellationToken).ConfigureAwait(false);
            var (className, ns, assemblyName) = StructuredMonoBehaviourSupport.ResolveScriptIdentity(context.CapabilityContext, mono);

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["MonoBehaviour"] = mono,
                ["FallbackDump"] = fallbackDump,
                ["ScriptClassName"] = className,
                ["ScriptNamespace"] = ns,
                ["ScriptAssemblyName"] = assemblyName
            };

            return new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: fields,
                formatName: !string.IsNullOrWhiteSpace(className) ? $"ScriptableObject ({className})" : "ScriptableObject",
                sourceKind: fields != null ? "scriptableobject-typetree" : "scriptableobject-dump",
                estimatedMemory: new PreviewMemorySnapshot((fallbackDump?.Length ?? 0) * 2L, 0, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: false);
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mono = decoded.Metadata.TryGetValue("MonoBehaviour", out var rawMb) ? rawMb as MonoBehaviour : null;
            var fallbackDump = decoded.Metadata.TryGetValue("FallbackDump", out var rawDump) ? rawDump as string : null;
            var className = decoded.Metadata.TryGetValue("ScriptClassName", out var rawClass) && rawClass is string c ? c : string.Empty;
            var ns = decoded.Metadata.TryGetValue("ScriptNamespace", out var rawNs) && rawNs is string n ? n : string.Empty;
            var assemblyName = decoded.Metadata.TryGetValue("ScriptAssemblyName", out var rawAsm) && rawAsm is string a ? a : string.Empty;

            var fullType = StructuredMonoBehaviourSupport.FormatFullTypeName(ns, className);
            var scriptTitle = !string.IsNullOrWhiteSpace(fullType)
                ? $"ScriptableObject: {fullType}"
                : "ScriptableObject";

            var pptrResolver = StructuredMonoBehaviourSupport.ResolvePPtrResolver(context, mono);
            var (tree, jsonText) = StructuredMonoBehaviourSupport.BuildTreeAndJson(
                decoded.Data as OrderedDictionary,
                scriptTitle,
                fallbackDump,
                cancellationToken,
                pptrResolver);

            var sb = new StringBuilder();
            sb.Append("ScriptableObject");
            if (!string.IsNullOrWhiteSpace(fullType))
            {
                sb.Append($" • Type: {fullType}");
            }

            if (!string.IsNullOrWhiteSpace(assemblyName))
            {
                sb.Append($" • Assembly: {assemblyName}");
            }

            sb.Append($" • {tree.SummaryText}");

            var payload = new StructuredMonoBehaviourPreviewPayload
            {
                MonoBehaviour = mono,
                IsScriptableObject = true,
                ScriptClassName = className,
                ScriptNamespace = ns,
                ScriptAssemblyName = assemblyName,
                ScriptFullName = fullType,
                TreeResult = tree,
                JsonText = jsonText,
                SummaryText = sb.ToString()
            };

            long managedBytes = (long)jsonText.Length * 2L + (long)tree.TotalNodeCount * 128L;
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.MonoBehaviour,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0),
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as StructuredMonoBehaviourPreviewPayload ?? new StructuredMonoBehaviourPreviewPayload
            {
                IsScriptableObject = true
            };

            var assetName = PreviewProviderSupport.ResolveDisplayName(context);
            string title = !string.IsNullOrWhiteSpace(payload.ScriptFullName)
                && !string.Equals(assetName, payload.ScriptFullName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(assetName, payload.ScriptClassName, StringComparison.OrdinalIgnoreCase)
                ? $"{assetName} ({payload.ScriptFullName})"
                : (!string.IsNullOrWhiteSpace(payload.ScriptFullName) ? payload.ScriptFullName : assetName);

            var subtitleParts = new List<string> { "ScriptableObject" };
            if (!string.IsNullOrWhiteSpace(payload.ScriptFullName))
            {
                subtitleParts.Add(payload.ScriptFullName);
            }

            if (!string.IsNullOrWhiteSpace(payload.ScriptAssemblyName))
            {
                subtitleParts.Add(payload.ScriptAssemblyName);
            }

            var badges = new List<string> { "ScriptableObject" };
            if (!string.IsNullOrWhiteSpace(payload.ScriptClassName))
            {
                badges.Add(payload.ScriptClassName);
            }

            if (!string.IsNullOrWhiteSpace(payload.ScriptNamespace))
            {
                badges.Add(payload.ScriptNamespace);
            }

            if (!string.IsNullOrWhiteSpace(payload.ScriptAssemblyName))
            {
                badges.Add(payload.ScriptAssemblyName);
            }

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.MonoBehaviour,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = string.Join(" • ", subtitleParts),
                MetadataSummary = payload.SummaryText,
                TextContent = payload.JsonText,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsScriptableObject"] = true,
                    ["ScriptClassName"] = payload.ScriptClassName,
                    ["ScriptNamespace"] = payload.ScriptNamespace,
                    ["ScriptAssemblyName"] = payload.ScriptAssemblyName,
                    ["ScriptFullName"] = payload.ScriptFullName,
                    ["PropertyTree"] = payload.TreeResult,
                    ["NodeCount"] = payload.TreeResult.TotalNodeCount,
                    ["PPtrCount"] = payload.TreeResult.PPtrCount
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var memory = presentation.EstimatedMemory;
            return new DelegatePreviewActiveHandle(DefaultProviderId, PreviewSurfaceKind.MonoBehaviour, captureMemory: () => memory);
        }
    }

    public sealed class MonoScriptPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.monoscript";
        public const string ScriptViewerServiceKey = "ScriptViewerService";
        public const string ScriptLookupRequestFactoryKey = "ScriptLookupRequestFactory";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.MonoScript };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "MonoScript Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Text,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            if (context.EffectiveClassId != ClassIDType.MonoScript && context.AssetObject is not MonoScript)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a MonoScript.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 20, reason: "Matched MonoScript asset.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var script = context.Request.AssetObject as MonoScript ?? context.CapabilityContext.AssetObject as MonoScript;
            if (script == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var pinned = new List<string>();
            if (!string.IsNullOrWhiteSpace(script.assetsFile?.fileName))
            {
                pinned.Add(script.assetsFile.fileName);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: new AssetStudio.Object[] { script },
                pinnedSourceFiles: pinned));
        }

        public async ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var script = context.Request.AssetObject as MonoScript ?? context.CapabilityContext.AssetObject as MonoScript;
            string assemblyName = script?.m_AssemblyName ?? context.CapabilityContext.ScriptAssemblyName ?? string.Empty;
            string ns = script?.m_Namespace ?? context.CapabilityContext.ScriptNamespace ?? string.Empty;
            string className = script?.m_ClassName ?? context.CapabilityContext.ScriptClassName ?? PreviewProviderSupport.ResolveDisplayName(context, script);

            ScriptLookupRequest lookupRequest;
            if (script != null
                && context.TryGetService<Func<MonoScript, ScriptLookupRequest>>(ScriptLookupRequestFactoryKey, out var factory)
                && factory != null)
            {
                lookupRequest = factory(script);
            }
            else
            {
                string? projectRoot = context.CapabilityContext.Properties.TryGetValue("ProjectRoot", out var pr) ? pr as string : null;
                lookupRequest = new ScriptLookupRequest
                {
                    AssemblyName = assemblyName,
                    Namespace = ns,
                    ClassName = className,
                    AssetName = PreviewProviderSupport.ResolveDisplayName(context, script),
                    ProjectRoot = projectRoot
                };
            }

            ScriptDecompilationResult? decompResult = null;
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && script != null;
            if (!deferToInteractiveHost)
            {
                if (context.TryGetService<ScriptViewerService>(ScriptViewerServiceKey, out var sharedViewer) && sharedViewer != null)
                {
                    decompResult = await sharedViewer.ResolveScriptAsync(lookupRequest, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    using var localViewer = new ScriptViewerService();
                    decompResult = await localViewer.ResolveScriptAsync(lookupRequest, cancellationToken).ConfigureAwait(false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["MonoScript"] = script,
                ["AssemblyName"] = assemblyName,
                ["Namespace"] = ns,
                ["ClassName"] = className,
                ["DeferredToHost"] = deferToInteractiveHost
            };

            long managedBytes = (decompResult?.SourceCode?.Length ?? 0) * 2L;
            string sourceKind = deferToInteractiveHost
                ? "monoscript-interactive-host"
                : (decompResult?.Success == true ? "monoscript-decompiled" : "monoscript-metadata");
            return new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: decompResult,
                formatName: decompResult?.BackendBadge ?? "MonoScript",
                sourceKind: sourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: false);
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var script = decoded.Metadata.TryGetValue("MonoScript", out var rawScript) ? rawScript as MonoScript : null;
            var assemblyName = decoded.Metadata.TryGetValue("AssemblyName", out var rawAsm) && rawAsm is string a ? a : string.Empty;
            var ns = decoded.Metadata.TryGetValue("Namespace", out var rawNs) && rawNs is string n ? n : string.Empty;
            var className = decoded.Metadata.TryGetValue("ClassName", out var rawCls) && rawCls is string c ? c : string.Empty;
            var decompResult = decoded.Data as ScriptDecompilationResult;

            string fullName = StructuredMonoBehaviourSupport.FormatFullTypeName(ns, className);
            string sourceCode;
            bool succeeded = decompResult?.Success == true && !string.IsNullOrWhiteSpace(decompResult.SourceCode);

            if (succeeded)
            {
                sourceCode = decompResult!.SourceCode;
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine($"// MonoScript: {(!string.IsNullOrWhiteSpace(fullName) ? fullName : PreviewProviderSupport.ResolveDisplayName(context, script))}");
                if (!string.IsNullOrWhiteSpace(assemblyName))
                {
                    sb.AppendLine($"// Assembly: {assemblyName}");
                }

                if (!string.IsNullOrWhiteSpace(ns))
                {
                    sb.AppendLine($"// Namespace: {ns}");
                }

                if (!string.IsNullOrWhiteSpace(className))
                {
                    sb.AppendLine($"// Class: {className}");
                }

                if (!string.IsNullOrWhiteSpace(decompResult?.DiagnosticMessage))
                {
                    sb.AppendLine($"// Status: {decompResult.DiagnosticMessage}");
                }

                if (!string.IsNullOrWhiteSpace(decompResult?.SourceCode))
                {
                    sb.AppendLine();
                    sb.Append(decompResult.SourceCode);
                }

                sourceCode = sb.ToString().TrimEnd();
            }

            var payload = new MonoScriptPreviewPayload
            {
                MonoScript = script,
                DecompilationResult = decompResult,
                AssemblyName = assemblyName,
                Namespace = ns,
                ClassName = className,
                FullName = fullName,
                SourceCode = sourceCode,
                Succeeded = succeeded
            };

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Text,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot((long)sourceCode.Length * 2L, 0, 0, 0, 0, 0),
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as MonoScriptPreviewPayload ?? new MonoScriptPreviewPayload();
            string title = !string.IsNullOrWhiteSpace(payload.FullName)
                ? payload.FullName
                : PreviewProviderSupport.ResolveDisplayName(context, payload.MonoScript);

            var badges = new List<string> { "MonoScript" };
            if (!string.IsNullOrWhiteSpace(payload.AssemblyName))
            {
                badges.Add(payload.AssemblyName);
            }

            if (!string.IsNullOrWhiteSpace(payload.DecompilationResult?.BackendBadge))
            {
                badges.Add(payload.DecompilationResult.BackendBadge);
            }

            string subtitle = !string.IsNullOrWhiteSpace(payload.AssemblyName)
                ? $"{title} • {payload.AssemblyName}"
                : title;

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Text,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = !string.IsNullOrWhiteSpace(payload.DecompilationResult?.SummaryText)
                    ? payload.DecompilationResult.SummaryText
                    : (!string.IsNullOrWhiteSpace(payload.DecompilationResult?.DiagnosticMessage)
                        ? payload.DecompilationResult.DiagnosticMessage
                        : subtitle),
                TextContent = payload.SourceCode,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsScript"] = true,
                    ["AssemblyName"] = payload.AssemblyName,
                    ["Namespace"] = payload.Namespace,
                    ["ClassName"] = payload.ClassName,
                    ["FullName"] = payload.FullName,
                    ["DecompilationSucceeded"] = payload.Succeeded,
                    ["BackendBadge"] = payload.DecompilationResult?.BackendBadge ?? string.Empty
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var memory = presentation.EstimatedMemory;
            return new DelegatePreviewActiveHandle(DefaultProviderId, PreviewSurfaceKind.Text, captureMemory: () => memory);
        }
    }

    public sealed class UiToolkitPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.uitoolkit";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType>
            {
                ClassIDType.MonoBehaviour,
                ClassIDType.TextAsset
            };

        private static readonly Regex CssColorHexRegex = new(
            @"#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{4}|[0-9A-Fa-f]{3})\b",
            RegexOptions.CultureInvariant);

        private static readonly Regex CssRuleBlockRegex = new(
            @"([^{}]+)\{([^{}]*)\}",
            RegexOptions.CultureInvariant);

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "UI Toolkit (UXML/USS) Preview",
            Priority: 115,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.UiToolkit,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            var classId = context.EffectiveClassId;
            if (classId == ClassIDType.TextAsset || context.AssetObject is TextAsset)
            {
                var textKind = DetectTextAssetUiToolkitKind(context);
                if (textKind == UiToolkitAssetKind.Unknown)
                {
                    return PreviewCapabilityVerdict.Unsupported("TextAsset is not a UI Toolkit .uxml or .uss file.");
                }

                return PreviewCapabilityVerdict.Supported(
                    specificity: 30,
                    reason: $"Matched UI Toolkit {textKind}.");
            }

            if (classId == ClassIDType.MonoBehaviour || context.AssetObject is MonoBehaviour)
            {
                var mbKind = DetectMonoBehaviourUiToolkitKind(context, out bool matchedByScriptName);
                if (mbKind == UiToolkitAssetKind.Unknown)
                {
                    return PreviewCapabilityVerdict.Unsupported("MonoBehaviour is not a UnityEngine.UIElements asset.");
                }

                return PreviewCapabilityVerdict.Supported(
                    specificity: matchedByScriptName ? 30 : 20,
                    reason: $"Matched UI Toolkit {mbKind}.");
            }

            return PreviewCapabilityVerdict.Unsupported("Asset is not a UI Toolkit asset.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = context.Request.AssetObject ?? context.CapabilityContext.AssetObject;
            if (asset == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var deps = new List<AssetStudio.Object> { asset };
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinned, asset);

            if (asset is MonoBehaviour mono
                && mono.m_Script != null
                && !mono.m_Script.IsNull
                && mono.m_Script.TryGet(out var script)
                && script != null)
            {
                deps.Add(script);
                PreviewProviderSupport.AddSourceFileIfPresent(pinned, script);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: deps,
                pinnedSourceFiles: new List<string>(pinned)));
        }

        public async ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = context.Request.AssetObject ?? context.CapabilityContext.AssetObject;

            if (asset is TextAsset textAsset)
            {
                var kind = DetectTextAssetUiToolkitKind(context.CapabilityContext);
                var rawText = DecodeTextBytes(textAsset.m_Script);
                return new PreviewDecodedPayload(
                    providerId: DefaultProviderId,
                    data: rawText,
                    formatName: kind.ToString(),
                    sourceKind: kind == UiToolkitAssetKind.RawUxmlTextAsset ? "uitoolkit-uxml" : "uitoolkit-uss",
                    estimatedMemory: new PreviewMemorySnapshot((long)rawText.Length * 2L, 0, 0, 0, 0, 0),
                    metadata: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["Kind"] = kind,
                        ["RawText"] = rawText
                    },
                    ownsData: false);
            }

            var mono = asset as MonoBehaviour;
            var (fields, fallbackDump) = await StructuredMonoBehaviourSupport.ReadFieldsAsync(context, mono, cancellationToken).ConfigureAwait(false);
            var mbKind = DetectMonoBehaviourUiToolkitKind(context.CapabilityContext, out _, fields);

            return new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: fields,
                formatName: mbKind.ToString(),
                sourceKind: "uitoolkit-serialized",
                estimatedMemory: new PreviewMemorySnapshot((fallbackDump?.Length ?? 0) * 2L, 0, 0, 0, 0, 0),
                metadata: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Kind"] = mbKind,
                    ["MonoBehaviour"] = mono,
                    ["FallbackDump"] = fallbackDump
                },
                ownsData: false);
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kind = decoded.Metadata.TryGetValue("Kind", out var rawKind) && rawKind is UiToolkitAssetKind k
                ? k
                : UiToolkitAssetKind.Unknown;
            var mono = decoded.Metadata.TryGetValue("MonoBehaviour", out var rawMb) ? rawMb as MonoBehaviour : null;
            var fallbackDump = decoded.Metadata.TryGetValue("FallbackDump", out var rawDump) ? rawDump as string : null;

            var pptrResolver = StructuredMonoBehaviourSupport.ResolvePPtrResolver(context, mono);
            UiToolkitPreviewPayload payload = kind switch
            {
                UiToolkitAssetKind.RawUxmlTextAsset => BuildRawUxmlPayload(decoded.Data as string ?? string.Empty, cancellationToken),
                UiToolkitAssetKind.RawUssTextAsset => BuildRawUssPayload(decoded.Data as string ?? string.Empty, cancellationToken),
                UiToolkitAssetKind.VisualTreeAsset => BuildSerializedVisualTreePayload(mono, decoded.Data as OrderedDictionary, fallbackDump, pptrResolver, cancellationToken),
                UiToolkitAssetKind.StyleSheet or UiToolkitAssetKind.ThemeStyleSheet => BuildSerializedStyleSheetPayload(kind, mono, decoded.Data as OrderedDictionary, fallbackDump, pptrResolver, cancellationToken),
                UiToolkitAssetKind.PanelSettings => BuildPanelSettingsPayload(mono, decoded.Data as OrderedDictionary, fallbackDump, pptrResolver, cancellationToken),
                UiToolkitAssetKind.UIDocument => BuildUiDocumentPayload(mono, decoded.Data as OrderedDictionary, fallbackDump, pptrResolver, cancellationToken),
                _ => new UiToolkitPreviewPayload
                {
                    Kind = kind,
                    FormattedContent = fallbackDump ?? decoded.Data?.ToString() ?? string.Empty,
                    SummaryText = "UI Toolkit Asset"
                }
            };

            long managedBytes = (long)payload.FormattedContent.Length * 2L + (long)(payload.PropertyTree?.TotalNodeCount ?? 0) * 128L;
            long bitmapBytes = PreviewProviderSupport.EstimateBitmapBytes(payload.RenderedPreviewBitmap);
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.UiToolkit,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, bitmapBytes, 0, 0, 0, 0),
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as UiToolkitPreviewPayload ?? new UiToolkitPreviewPayload();
            var title = PreviewProviderSupport.ResolveDisplayName(
                context,
                context.Request.AssetObject as NamedObject ?? context.CapabilityContext.AssetObject as NamedObject);

            string kindBadge = payload.Kind switch
            {
                UiToolkitAssetKind.RawUxmlTextAsset => "UXML",
                UiToolkitAssetKind.RawUssTextAsset => "USS",
                _ => payload.Kind.ToString()
            };

            var badges = new List<string> { "UI Toolkit", kindBadge };
            if (payload.ElementCount > 0)
            {
                badges.Add($"{payload.ElementCount} elements");
            }

            if (payload.RuleCount > 0)
            {
                badges.Add($"{payload.RuleCount} rules");
            }

            if (payload.ColorSwatches.Count > 0)
            {
                badges.Add($"{payload.ColorSwatches.Count} colors");
            }

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.UiToolkit,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = payload.SummaryText,
                MetadataSummary = payload.SummaryText,
                TextContent = payload.FormattedContent,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["UiToolkitKind"] = payload.Kind,
                    ["ElementCount"] = payload.ElementCount,
                    ["TemplateCount"] = payload.TemplateCount,
                    ["RuleCount"] = payload.RuleCount,
                    ["ColorSwatches"] = payload.ColorSwatches,
                    ["Bindings"] = payload.Bindings,
                    ["PropertyTree"] = payload.PropertyTree,
                    ["ComputedDocument"] = payload.ComputedDocument,
                    ["RenderedPreviewBitmap"] = payload.RenderedPreviewBitmap,
                    ["HasVisualPreview"] = payload.RenderedPreviewBitmap != null
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var memory = presentation.EstimatedMemory;
            return new DelegatePreviewActiveHandle(DefaultProviderId, PreviewSurfaceKind.UiToolkit, captureMemory: () => memory);
        }

        private static UiToolkitAssetKind DetectTextAssetUiToolkitKind(PreviewCapabilityContext context)
        {
            string? ext = ResolveEffectiveExtension(context);
            if (string.Equals(ext, ".uxml", StringComparison.OrdinalIgnoreCase))
            {
                return UiToolkitAssetKind.RawUxmlTextAsset;
            }

            if (string.Equals(ext, ".uss", StringComparison.OrdinalIgnoreCase))
            {
                return UiToolkitAssetKind.RawUssTextAsset;
            }

            ReadOnlySpan<byte> header = !context.HeaderBytes.IsEmpty
                ? context.HeaderBytes.Span
                : (context.AssetObject is TextAsset ta && ta.m_Script != null
                    ? ta.m_Script.AsSpan(0, Math.Min(ta.m_Script.Length, 512))
                    : ReadOnlySpan<byte>.Empty);

            if (!header.IsEmpty)
            {
                var snippet = Encoding.UTF8.GetString(header).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
                if (snippet.StartsWith("<ui:UXML", StringComparison.OrdinalIgnoreCase)
                    || snippet.StartsWith("<UXML", StringComparison.OrdinalIgnoreCase)
                    || snippet.Contains("UnityEngine.UIElements", StringComparison.OrdinalIgnoreCase))
                {
                    return UiToolkitAssetKind.RawUxmlTextAsset;
                }
            }

            return UiToolkitAssetKind.Unknown;
        }

        private static string? ResolveEffectiveExtension(PreviewCapabilityContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.FileExtension))
            {
                var ext = context.FileExtension.Trim();
                return ext.StartsWith('.') ? ext : "." + ext;
            }

            string?[] candidates =
            [
                context.Identity.ContainerPath,
                context.AssetItem?.Container,
                context.Identity.DisplayName,
                context.AssetItem?.Name,
                (context.AssetObject as TextAsset)?.m_PathName,
                (context.AssetObject as TextAsset)?.m_Name
            ];

            for (int i = 0; i < candidates.Length; i++)
            {
                var candidate = candidates[i];
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                var ext = Path.GetExtension(candidate);
                if (!string.IsNullOrWhiteSpace(ext))
                {
                    return ext;
                }
            }

            return null;
        }

        private static UiToolkitAssetKind DetectMonoBehaviourUiToolkitKind(
            PreviewCapabilityContext context,
            out bool matchedByScriptName,
            OrderedDictionary? preloadedFields = null)
        {
            matchedByScriptName = false;
            var mono = context.AssetObject as MonoBehaviour;
            var (className, ns, _) = StructuredMonoBehaviourSupport.ResolveScriptIdentity(context, mono);

            if (!string.IsNullOrWhiteSpace(className))
            {
                var shortClass = StripNamespace(className);
                bool uiElementsNs = string.IsNullOrWhiteSpace(ns)
                    || ns.Contains("UIElements", StringComparison.OrdinalIgnoreCase)
                    || ns.Contains("UIExperimental", StringComparison.OrdinalIgnoreCase);

                if (uiElementsNs)
                {
                    var fromScript = shortClass.ToLowerInvariant() switch
                    {
                        "visualtreeasset" => UiToolkitAssetKind.VisualTreeAsset,
                        "stylesheet" => UiToolkitAssetKind.StyleSheet,
                        "themestylesheet" => UiToolkitAssetKind.ThemeStyleSheet,
                        "panelsettings" => UiToolkitAssetKind.PanelSettings,
                        "uidocument" => UiToolkitAssetKind.UIDocument,
                        _ => UiToolkitAssetKind.Unknown
                    };
                    if (fromScript != UiToolkitAssetKind.Unknown)
                    {
                        matchedByScriptName = true;
                        return fromScript;
                    }
                }
            }

            var fields = preloadedFields;
            if (fields == null && context.Properties.TryGetValue(StructuredMonoBehaviourSupport.SerializedFieldsPropertyKey, out var raw))
            {
                fields = raw as OrderedDictionary;
            }

            if (fields == null && mono?.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
            {
                try
                {
                    fields = mono.ToType();
                }
                catch
                {
                    fields = null;
                }
            }

            if (fields != null)
            {
                if (HasKey(fields, "m_VisualElementAssets") || HasKey(fields, "m_TemplateAssets"))
                {
                    return UiToolkitAssetKind.VisualTreeAsset;
                }

                if (HasKey(fields, "m_Rules") && HasKey(fields, "m_ComplexSelectors"))
                {
                    return HasKey(fields, "isDefaultStyleSheet") ? UiToolkitAssetKind.ThemeStyleSheet : UiToolkitAssetKind.StyleSheet;
                }

                if (HasKey(fields, "m_ScaleMode") && (HasKey(fields, "themeUss") || HasKey(fields, "m_ReferenceDpi")))
                {
                    return UiToolkitAssetKind.PanelSettings;
                }

                if (HasKey(fields, "m_PanelSettings") && HasKey(fields, "sourceAsset"))
                {
                    return UiToolkitAssetKind.UIDocument;
                }
            }

            return UiToolkitAssetKind.Unknown;
        }

        private static UiToolkitPreviewPayload BuildRawUxmlPayload(string rawUxml, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int elementCount = 0;
            int templateCount = 0;
            string formatted = rawUxml;

            try
            {
                if (!string.IsNullOrWhiteSpace(rawUxml))
                {
                    var doc = XDocument.Parse(rawUxml, LoadOptions.PreserveWhitespace);
                    foreach (var el in doc.Descendants())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        elementCount++;
                        if (string.Equals(el.Name.LocalName, "Template", StringComparison.OrdinalIgnoreCase))
                        {
                            templateCount++;
                        }
                    }

                    formatted = doc.ToString(SaveOptions.None);
                }
            }
            catch
            {
                elementCount = CountOccurrences(rawUxml, "<");
            }

            UiToolkitComputedDocument? computedDoc = null;
            SKBitmap? rendered = null;
            try
            {
                computedDoc = Scene3DUiToolkitLayoutRenderer.LoadFromRawUxml(rawUxml);
                rendered = Scene3DUiToolkitLayoutRenderer.RenderToBitmap(computedDoc, 1280, 720);
            }
            catch
            {
                rendered?.Dispose();
                rendered = null;
            }

            return new UiToolkitPreviewPayload
            {
                Kind = UiToolkitAssetKind.RawUxmlTextAsset,
                FormattedContent = formatted,
                SummaryText = $"UXML • {elementCount} elements • {templateCount} templates",
                ElementCount = elementCount,
                TemplateCount = templateCount,
                ComputedDocument = computedDoc,
                RenderedPreviewBitmap = rendered
            };
        }

        private static UiToolkitPreviewPayload BuildRawUssPayload(string rawUss, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int ruleCount = 0;
            foreach (Match _ in CssRuleBlockRegex.Matches(rawUss))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ruleCount++;
            }

            var swatches = new List<UiToolkitColorSwatch>();
            var seenHex = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in CssColorHexRegex.Matches(rawUss))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (seenHex.Add(match.Value) && TryParseHexColor(match.Value, out var swatch))
                {
                    swatches.Add(swatch);
                }
            }

            return new UiToolkitPreviewPayload
            {
                Kind = UiToolkitAssetKind.RawUssTextAsset,
                FormattedContent = rawUss,
                SummaryText = $"USS • {ruleCount} rules • {swatches.Count} color swatches",
                RuleCount = ruleCount,
                ColorSwatches = swatches
            };
        }

        private sealed class VisualElementNodeRecord
        {
            public int Id { get; init; }
            public int ParentId { get; init; }
            public int Order { get; init; }
            public string FullTypeName { get; init; } = string.Empty;
            public string Name { get; init; } = string.Empty;
            public string Text { get; init; } = string.Empty;
            public string? TemplateAlias { get; init; }
            public List<string> Classes { get; } = new();
            public List<(string Key, string Value)> Properties { get; } = new();
            public List<string> StylesheetPaths { get; } = new();
        }

        private static UiToolkitPreviewPayload BuildSerializedVisualTreePayload(
            MonoBehaviour? mono,
            OrderedDictionary? fields,
            string? fallbackDump,
            Func<int, long, AssetReferenceItem?>? pptrResolver,
            CancellationToken cancellationToken)
        {
            if (fields == null)
            {
                return new UiToolkitPreviewPayload
                {
                    Kind = UiToolkitAssetKind.VisualTreeAsset,
                    FormattedContent = fallbackDump ?? "VisualTreeAsset (serialized TypeTree unavailable)",
                    SummaryText = "VisualTreeAsset • metadata fallback"
                };
            }

            var tree = MonoBehaviourTreeBuilder.Build(
                fields,
                pptrResolver: pptrResolver,
                scriptTitle: "VisualTreeAsset",
                options: StructuredMonoBehaviourSupport.UnrestrictedTreeOptions,
                cancellationToken: cancellationToken);

            var nodes = new List<VisualElementNodeRecord>();
            var usings = new List<(string Alias, string Path)>();

            foreach (var usingEntry in ReadDictSequence(fields, "m_Usings"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var alias = ReadString(usingEntry, "alias");
                var path = ReadString(usingEntry, "path");
                if (!string.IsNullOrWhiteSpace(alias) || !string.IsNullOrWhiteSpace(path))
                {
                    usings.Add((alias, path));
                }
            }

            foreach (var elemDict in ReadDictSequence(fields, "m_VisualElementAssets"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                nodes.Add(ReadVisualElementNode(elemDict, isTemplate: false));
            }

            int templateCount = 0;
            foreach (var tmplDict in ReadDictSequence(fields, "m_TemplateAssets"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                templateCount++;
                nodes.Add(ReadVisualElementNode(tmplDict, isTemplate: true));
            }

            var childrenByParent = new Dictionary<int, List<VisualElementNodeRecord>>();
            var knownIds = new HashSet<int>();
            for (int i = 0; i < nodes.Count; i++)
            {
                knownIds.Add(nodes[i].Id);
            }

            var roots = new List<VisualElementNodeRecord>();
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.ParentId == 0 || !knownIds.Contains(node.ParentId) || node.ParentId == node.Id)
                {
                    roots.Add(node);
                }
                else
                {
                    if (!childrenByParent.TryGetValue(node.ParentId, out var list))
                    {
                        list = new List<VisualElementNodeRecord>();
                        childrenByParent[node.ParentId] = list;
                    }

                    list.Add(node);
                }
            }

            static int CompareOrder(VisualElementNodeRecord a, VisualElementNodeRecord b)
            {
                int cmp = a.Order.CompareTo(b.Order);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            }

            roots.Sort(CompareOrder);
            foreach (var list in childrenByParent.Values)
            {
                list.Sort(CompareOrder);
            }

            var sb = new StringBuilder();
            sb.AppendLine("<ui:UXML xmlns:ui=\"UnityEngine.UIElements\" xmlns:uie=\"UnityEditor.UIElements\">");
            for (int i = 0; i < usings.Count; i++)
            {
                sb.AppendLine($"  <ui:Template name=\"{EscapeXmlAttr(usings[i].Alias)}\" src=\"{EscapeXmlAttr(usings[i].Path)}\" />");
            }

            var visited = new HashSet<int>();
            for (int i = 0; i < roots.Count; i++)
            {
                WriteVisualElementXml(sb, roots[i], childrenByParent, visited, indentLevel: 1, cancellationToken);
            }

            sb.Append("</ui:UXML>");

            UiToolkitComputedDocument? computedDoc = null;
            SKBitmap? rendered = null;
            try
            {
                computedDoc = Scene3DUiToolkitLayoutRenderer.LoadFromVisualTreeFields(
                    mono?.m_Name ?? "VisualTreeAsset",
                    fields,
                    mono?.assetsFile);
                rendered = Scene3DUiToolkitLayoutRenderer.RenderToBitmap(computedDoc, 1280, 720);
            }
            catch
            {
                rendered?.Dispose();
                rendered = null;
            }

            return new UiToolkitPreviewPayload
            {
                Kind = UiToolkitAssetKind.VisualTreeAsset,
                FormattedContent = sb.ToString(),
                SummaryText = $"VisualTreeAsset • {nodes.Count} elements • {templateCount} template instances • {usings.Count} template imports",
                ElementCount = nodes.Count,
                TemplateCount = templateCount + usings.Count,
                PropertyTree = tree,
                ComputedDocument = computedDoc,
                RenderedPreviewBitmap = rendered
            };
        }

        private static VisualElementNodeRecord ReadVisualElementNode(IDictionary dict, bool isTemplate)
        {
            var rec = new VisualElementNodeRecord
            {
                Id = ReadInt(dict, "m_Id"),
                ParentId = ReadInt(dict, "m_ParentId"),
                Order = ReadInt(dict, "m_OrderInDocument"),
                FullTypeName = ReadString(dict, "m_FullTypeName"),
                Name = ReadString(dict, "m_Name"),
                Text = ReadString(dict, "m_Text"),
                TemplateAlias = isTemplate ? ReadString(dict, "m_TemplateAlias") : null
            };

            foreach (var cls in ReadStringSequence(dict, "m_Classes"))
            {
                if (!string.IsNullOrWhiteSpace(cls))
                {
                    rec.Classes.Add(cls);
                }
            }

            foreach (var stylePath in ReadStringSequence(dict, "m_StylesheetPaths"))
            {
                if (!string.IsNullOrWhiteSpace(stylePath))
                {
                    rec.StylesheetPaths.Add(stylePath);
                }
            }

            var rawProps = ReadStringSequence(dict, "m_Properties").ToList();
            for (int i = 0; i + 1 < rawProps.Count; i += 2)
            {
                if (!string.IsNullOrWhiteSpace(rawProps[i]))
                {
                    rec.Properties.Add((rawProps[i], rawProps[i + 1]));
                }
            }

            return rec;
        }

        private static void WriteVisualElementXml(
            StringBuilder sb,
            VisualElementNodeRecord node,
            Dictionary<int, List<VisualElementNodeRecord>> childrenByParent,
            HashSet<int> visited,
            int indentLevel,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(node.Id))
            {
                return;
            }

            string indent = new(' ', indentLevel * 2);
            string tagName;
            if (!string.IsNullOrWhiteSpace(node.TemplateAlias))
            {
                tagName = "ui:Instance";
            }
            else if (!string.IsNullOrWhiteSpace(node.FullTypeName))
            {
                string shortType = StripNamespace(node.FullTypeName);
                tagName = node.FullTypeName.StartsWith("UnityEngine.UIElements.", StringComparison.Ordinal)
                    ? $"ui:{shortType}"
                    : shortType;
            }
            else
            {
                tagName = "ui:VisualElement";
            }

            sb.Append(indent);
            sb.Append('<');
            sb.Append(tagName);

            if (!string.IsNullOrWhiteSpace(node.TemplateAlias))
            {
                sb.Append($" template=\"{EscapeXmlAttr(node.TemplateAlias)}\"");
            }

            if (!string.IsNullOrWhiteSpace(node.Name))
            {
                sb.Append($" name=\"{EscapeXmlAttr(node.Name)}\"");
            }

            if (node.Classes.Count > 0)
            {
                sb.Append($" class=\"{EscapeXmlAttr(string.Join(" ", node.Classes))}\"");
            }

            if (!string.IsNullOrWhiteSpace(node.Text))
            {
                sb.Append($" text=\"{EscapeXmlAttr(node.Text)}\"");
            }

            for (int i = 0; i < node.Properties.Count; i++)
            {
                var (k, v) = node.Properties[i];
                sb.Append($" {EscapeXmlAttrName(k)}=\"{EscapeXmlAttr(v)}\"");
            }

            childrenByParent.TryGetValue(node.Id, out var children);
            bool hasChildren = (children != null && children.Count > 0) || node.StylesheetPaths.Count > 0;
            if (!hasChildren)
            {
                sb.AppendLine(" />");
                return;
            }

            sb.AppendLine(">");
            string childIndent = new(' ', (indentLevel + 1) * 2);
            for (int i = 0; i < node.StylesheetPaths.Count; i++)
            {
                sb.AppendLine($"{childIndent}<Style src=\"{EscapeXmlAttr(node.StylesheetPaths[i])}\" />");
            }

            if (children != null)
            {
                for (int i = 0; i < children.Count; i++)
                {
                    WriteVisualElementXml(sb, children[i], childrenByParent, visited, indentLevel + 1, cancellationToken);
                }
            }

            sb.AppendLine($"{indent}</{tagName}>");
        }

        private static UiToolkitPreviewPayload BuildSerializedStyleSheetPayload(
            UiToolkitAssetKind kind,
            MonoBehaviour? mono,
            OrderedDictionary? fields,
            string? fallbackDump,
            Func<int, long, AssetReferenceItem?>? pptrResolver,
            CancellationToken cancellationToken)
        {
            if (fields == null)
            {
                return new UiToolkitPreviewPayload
                {
                    Kind = kind,
                    FormattedContent = fallbackDump ?? $"{kind} (serialized TypeTree unavailable)",
                    SummaryText = $"{kind} • metadata fallback"
                };
            }

            var tree = MonoBehaviourTreeBuilder.Build(
                fields,
                pptrResolver: pptrResolver,
                scriptTitle: kind.ToString(),
                options: StructuredMonoBehaviourSupport.UnrestrictedTreeOptions,
                cancellationToken: cancellationToken);

            var floats = ReadFloatList(fields, "m_Floats");
            var strings = ReadStringSequence(fields, "m_Strings").ToList();
            var dimensions = ReadDimensionList(fields, "m_Dimensions");
            var colors = ReadColorList(fields, "m_Colors");
            var rules = ReadDictSequence(fields, "m_Rules").ToList();
            var complexSelectors = ReadDictSequence(fields, "m_ComplexSelectors").ToList();

            var selectorsByRule = new Dictionary<int, List<string>>();
            for (int i = 0; i < complexSelectors.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cs = complexSelectors[i];
                int ruleIndex = ReadInt(cs, "ruleIndex");
                string selectorText = FormatComplexSelector(cs);
                if (!selectorsByRule.TryGetValue(ruleIndex, out var list))
                {
                    list = new List<string>();
                    selectorsByRule[ruleIndex] = list;
                }

                list.Add(selectorText);
            }

            var swatches = new List<UiToolkitColorSwatch>(colors.Count);
            for (int i = 0; i < colors.Count; i++)
            {
                var (r, g, b, a) = colors[i];
                swatches.Add(CreateSwatch($"m_Colors[{i}]", r, g, b, a));
            }

            var sb = new StringBuilder();
            sb.AppendLine($"/* {kind}: {mono?.m_Name ?? "StyleSheet"} ({rules.Count} rules, {colors.Count} colors) */");

            for (int rIdx = 0; rIdx < rules.Count; rIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string header = selectorsByRule.TryGetValue(rIdx, out var selList) && selList.Count > 0
                    ? string.Join(", ", selList)
                    : $"/* rule[{rIdx}] */";

                sb.AppendLine($"{header} {{");
                var props = ReadDictSequence(rules[rIdx], "m_Properties");
                foreach (var prop in props)
                {
                    string propName = ReadString(prop, "m_Name");
                    var values = new List<string>();
                    foreach (var valHandle in ReadDictSequence(prop, "m_Values"))
                    {
                        int valueType = ReadInt(valHandle, "m_ValueType");
                        int valueIndex = ReadInt(valHandle, "valueIndex");
                        values.Add(FormatStyleValue(valueType, valueIndex, floats, dimensions, colors, strings));
                    }

                    sb.AppendLine($"    {propName}: {string.Join(" ", values)};");
                }

                sb.AppendLine("}");
                if (rIdx + 1 < rules.Count)
                {
                    sb.AppendLine();
                }
            }

            if (swatches.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("/* Extracted Color Palette */");
                for (int i = 0; i < swatches.Count; i++)
                {
                    sb.AppendLine($"/*   {swatches[i].Label}: {swatches[i].HexRgba} */");
                }
            }

            return new UiToolkitPreviewPayload
            {
                Kind = kind,
                FormattedContent = sb.ToString().TrimEnd(),
                SummaryText = $"{kind} • {rules.Count} rules • {complexSelectors.Count} selectors • {swatches.Count} color swatches",
                RuleCount = rules.Count,
                ColorSwatches = swatches,
                PropertyTree = tree
            };
        }

        private static UiToolkitPreviewPayload BuildPanelSettingsPayload(
            MonoBehaviour? mono,
            OrderedDictionary? fields,
            string? fallbackDump,
            Func<int, long, AssetReferenceItem?>? pptrResolver,
            CancellationToken cancellationToken)
        {
            if (fields == null)
            {
                return new UiToolkitPreviewPayload
                {
                    Kind = UiToolkitAssetKind.PanelSettings,
                    FormattedContent = fallbackDump ?? "PanelSettings (serialized TypeTree unavailable)",
                    SummaryText = "PanelSettings • metadata fallback"
                };
            }

            var tree = MonoBehaviourTreeBuilder.Build(
                fields,
                pptrResolver: pptrResolver,
                scriptTitle: "PanelSettings",
                options: StructuredMonoBehaviourSupport.UnrestrictedTreeOptions,
                cancellationToken: cancellationToken);

            var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
            var sb = new StringBuilder();
            sb.AppendLine($"PanelSettings: {mono?.m_Name ?? "PanelSettings"}");

            AddBinding(sb, bindings, "Theme StyleSheet", FormatPPtrSummary(fields, "themeUss", mono?.assetsFile));
            AddBinding(sb, bindings, "Scale Mode", FormatScaleMode(ReadInt(fields, "m_ScaleMode")));
            AddBinding(sb, bindings, "Scale Factor", ReadFloat(fields, "m_Scale", 1f).ToString("0.###", CultureInfo.InvariantCulture));
            AddBinding(sb, bindings, "Reference DPI", ReadFloat(fields, "m_ReferenceDpi", 96f).ToString("0.##", CultureInfo.InvariantCulture));
            AddBinding(sb, bindings, "Fallback DPI", ReadFloat(fields, "m_FallbackDpi", 96f).ToString("0.##", CultureInfo.InvariantCulture));
            if (TryGetDict(fields, "m_ReferenceResolution", out var res) && res != null)
            {
                AddBinding(sb, bindings, "Reference Resolution", $"{ReadInt(res, "x")}x{ReadInt(res, "y")}");
            }

            AddBinding(sb, bindings, "Sorting Order", ReadFloat(fields, "m_SortingOrder").ToString("0.##", CultureInfo.InvariantCulture));
            AddBinding(sb, bindings, "Target Display", ReadInt(fields, "m_TargetDisplay").ToString(CultureInfo.InvariantCulture));
            AddBinding(sb, bindings, "Target Texture", FormatPPtrSummary(fields, "m_TargetTexture", mono?.assetsFile));
            AddBinding(sb, bindings, "Text Settings", FormatPPtrSummary(fields, "m_TextSettings", mono?.assetsFile));

            return new UiToolkitPreviewPayload
            {
                Kind = UiToolkitAssetKind.PanelSettings,
                FormattedContent = sb.ToString().TrimEnd(),
                SummaryText = $"PanelSettings • {bindings.Count} settings",
                Bindings = bindings,
                PropertyTree = tree
            };
        }

        private static UiToolkitPreviewPayload BuildUiDocumentPayload(
            MonoBehaviour? mono,
            OrderedDictionary? fields,
            string? fallbackDump,
            Func<int, long, AssetReferenceItem?>? pptrResolver,
            CancellationToken cancellationToken)
        {
            if (fields == null)
            {
                return new UiToolkitPreviewPayload
                {
                    Kind = UiToolkitAssetKind.UIDocument,
                    FormattedContent = fallbackDump ?? "UIDocument (serialized TypeTree unavailable)",
                    SummaryText = "UIDocument • metadata fallback"
                };
            }

            var tree = MonoBehaviourTreeBuilder.Build(
                fields,
                pptrResolver: pptrResolver,
                scriptTitle: "UIDocument",
                options: StructuredMonoBehaviourSupport.UnrestrictedTreeOptions,
                cancellationToken: cancellationToken);

            var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
            var sb = new StringBuilder();
            string goName = mono?.m_GameObject != null && !mono.m_GameObject.IsNull && mono.m_GameObject.TryGet(out var go) && go != null
                ? go.m_Name
                : (mono?.m_Name ?? "UIDocument");
            sb.AppendLine($"UIDocument: {goName}");

            AddBinding(sb, bindings, "Source Asset (UXML)", FormatPPtrSummary(fields, "sourceAsset", mono?.assetsFile));
            AddBinding(sb, bindings, "Panel Settings", FormatPPtrSummary(fields, "m_PanelSettings", mono?.assetsFile));
            AddBinding(sb, bindings, "Parent UI", FormatPPtrSummary(fields, "m_ParentUI", mono?.assetsFile));
            AddBinding(sb, bindings, "Sorting Order", ReadFloat(fields, "m_SortingOrder").ToString("0.##", CultureInfo.InvariantCulture));

            UiToolkitComputedDocument? computedDoc = null;
            SKBitmap? rendered = null;
            if (mono != null)
            {
                try
                {
                    computedDoc = Scene3DUiToolkitLayoutRenderer.LoadFromUiDocument(mono);
                    int rw = computedDoc.PanelSettings.ReferenceResolution.X > 1f ? (int)MathF.Round(computedDoc.PanelSettings.ReferenceResolution.X) : 1280;
                    int rh = computedDoc.PanelSettings.ReferenceResolution.Y > 1f ? (int)MathF.Round(computedDoc.PanelSettings.ReferenceResolution.Y) : 720;
                    rendered = Scene3DUiToolkitLayoutRenderer.RenderToBitmap(computedDoc, rw, rh);
                }
                catch
                {
                    rendered?.Dispose();
                    rendered = null;
                }
            }

            return new UiToolkitPreviewPayload
            {
                Kind = UiToolkitAssetKind.UIDocument,
                FormattedContent = sb.ToString().TrimEnd(),
                SummaryText = $"UIDocument • {bindings.Count} bindings",
                Bindings = bindings,
                PropertyTree = tree,
                ComputedDocument = computedDoc,
                RenderedPreviewBitmap = rendered
            };
        }

        private static void AddBinding(StringBuilder sb, Dictionary<string, string> bindings, string label, string value)
        {
            bindings[label] = value;
            sb.AppendLine($"  {label}: {value}");
        }

        private static string FormatScaleMode(int scaleMode) => scaleMode switch
        {
            0 => "ConstantPixelSize",
            1 => "ConstantPhysicalSize",
            2 => "ScaleWithScreenSize",
            _ => scaleMode.ToString(CultureInfo.InvariantCulture)
        };

        private static string FormatPPtrSummary(IDictionary dict, string key, SerializedFile? sourceFile)
        {
            if (!TryGetDict(dict, key, out var pptrDict) || pptrDict == null)
            {
                return "(None)";
            }

            int fileId = ReadInt(pptrDict, "m_FileID");
            long pathId = ReadLong(pptrDict, "m_PathID");
            if (pathId == 0)
            {
                return "(None)";
            }

            if (sourceFile != null)
            {
                var ptr = new PPtr<AssetStudio.Object>(fileId, pathId, sourceFile);
                if (ptr.TryGet(out var target) && target != null)
                {
                    string name = target switch
                    {
                        NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name) => named.m_Name,
                        MonoBehaviour mb when !string.IsNullOrWhiteSpace(mb.m_Name) => mb.m_Name,
                        _ => target.type.ToString()
                    };
                    return $"{name} (PathID {pathId})";
                }
            }

            return $"PPtr(FileID={fileId}, PathID={pathId})";
        }

        private static string FormatComplexSelector(IDictionary complexSelector)
        {
            var sb = new StringBuilder();
            bool first = true;
            foreach (var selector in ReadDictSequence(complexSelector, "m_Selectors"))
            {
                int relationship = ReadInt(selector, "m_PreviousRelationship");
                if (!first)
                {
                    sb.Append(relationship switch
                    {
                        1 => " > ",
                        2 => " ",
                        _ => " "
                    });
                }

                first = false;
                foreach (var part in ReadDictSequence(selector, "m_Parts"))
                {
                    int partType = ReadInt(part, "m_Type");
                    string partValue = ReadString(part, "m_Value");
                    sb.Append(partType switch
                    {
                        1 => "*",
                        2 => partValue,
                        3 => "." + partValue,
                        4 or 5 => ":" + partValue,
                        6 => "#" + partValue,
                        _ => partValue
                    });
                }
            }

            return sb.Length > 0 ? sb.ToString() : "*";
        }

        private static string FormatStyleValue(
            int valueType,
            int valueIndex,
            List<float> floats,
            List<(int Unit, float Value)> dimensions,
            List<(float R, float G, float B, float A)> colors,
            List<string> strings)
        {
            return valueType switch
            {
                1 => valueIndex switch
                {
                    0 => "inherit",
                    1 => "initial",
                    2 => "auto",
                    3 => "unset",
                    4 => "true",
                    5 => "false",
                    6 => "none",
                    _ => $"keyword({valueIndex})"
                },
                2 when valueIndex >= 0 && valueIndex < floats.Count =>
                    floats[valueIndex].ToString("0.####", CultureInfo.InvariantCulture),
                3 when valueIndex >= 0 && valueIndex < dimensions.Count =>
                    FormatDimension(dimensions[valueIndex]),
                4 when valueIndex >= 0 && valueIndex < colors.Count =>
                    FormatColorCss(colors[valueIndex]),
                5 when valueIndex >= 0 && valueIndex < strings.Count =>
                    $"resource(\"{strings[valueIndex]}\")",
                6 => $"asset({valueIndex})",
                7 or 8 when valueIndex >= 0 && valueIndex < strings.Count =>
                    strings[valueIndex],
                9 when valueIndex >= 0 && valueIndex < strings.Count =>
                    $"\"{strings[valueIndex]}\"",
                10 when valueIndex >= 0 && valueIndex < strings.Count =>
                    strings[valueIndex],
                11 => ",",
                12 => $"scalable-image({valueIndex})",
                _ => $"value({valueType}:{valueIndex})"
            };
        }

        private static string FormatDimension((int Unit, float Value) dim)
        {
            string unitSuffix = dim.Unit switch
            {
                0 => string.Empty,
                1 => "px",
                2 => "%",
                3 => "s",
                4 => "ms",
                5 => "deg",
                6 => "grad",
                7 => "rad",
                8 => "turn",
                _ => string.Empty
            };
            return dim.Value.ToString("0.####", CultureInfo.InvariantCulture) + unitSuffix;
        }

        private static string FormatColorCss((float R, float G, float B, float A) c)
        {
            var swatch = CreateSwatch(string.Empty, c.R, c.G, c.B, c.A);
            int r = (int)MathF.Round(Math.Clamp(c.R, 0f, 1f) * 255f);
            int g = (int)MathF.Round(Math.Clamp(c.G, 0f, 1f) * 255f);
            int b = (int)MathF.Round(Math.Clamp(c.B, 0f, 1f) * 255f);
            return string.Create(CultureInfo.InvariantCulture, $"rgba({r}, {g}, {b}, {c.A:0.###}) /* {swatch.HexRgba} */");
        }

        private static UiToolkitColorSwatch CreateSwatch(string label, float r, float g, float b, float a)
        {
            byte rb = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
            byte gb = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
            byte bb = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
            byte ab = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            string hex = ab == 255 ? $"#{rb:X2}{gb:X2}{bb:X2}" : $"#{rb:X2}{gb:X2}{bb:X2}{ab:X2}";
            return new UiToolkitColorSwatch(label, hex, r, g, b, a);
        }

        private static bool TryParseHexColor(string hex, out UiToolkitColorSwatch swatch)
        {
            swatch = default!;
            var span = hex.AsSpan().TrimStart('#');
            if (span.Length is not (3 or 4 or 6 or 8))
            {
                return false;
            }

            byte r, g, b, a = 255;
            if (span.Length is 3 or 4)
            {
                if (!byte.TryParse(span.Slice(0, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)
                    || !byte.TryParse(span.Slice(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)
                    || !byte.TryParse(span.Slice(2, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                {
                    return false;
                }

                r = (byte)(r * 17);
                g = (byte)(g * 17);
                b = (byte)(b * 17);
                if (span.Length == 4 && byte.TryParse(span.Slice(3, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var aNib))
                {
                    a = (byte)(aNib * 17);
                }
            }
            else
            {
                if (!byte.TryParse(span.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)
                    || !byte.TryParse(span.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)
                    || !byte.TryParse(span.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                {
                    return false;
                }

                if (span.Length == 8 && !byte.TryParse(span.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a))
                {
                    return false;
                }
            }

            swatch = new UiToolkitColorSwatch(hex, hex.ToUpperInvariant(), r / 255f, g / 255f, b / 255f, a / 255f);
            return true;
        }

        private static string DecodeTextBytes(byte[]? data)
        {
            if (data == null || data.Length == 0)
            {
                return string.Empty;
            }

            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(data, 2, (data.Length - 2) & ~1);
            }

            if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(data, 2, (data.Length - 2) & ~1);
            }

            int offset = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
            return Encoding.UTF8.GetString(data, offset, data.Length - offset);
        }

        private static int CountOccurrences(string text, string token)
        {
            int count = 0;
            int idx = 0;
            while ((idx = text.IndexOf(token, idx, StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx += token.Length;
            }

            return count;
        }

        private static string StripNamespace(string fullName)
        {
            var trimmed = fullName.Trim();
            int dot = trimmed.LastIndexOf('.');
            return dot >= 0 && dot + 1 < trimmed.Length ? trimmed.Substring(dot + 1) : trimmed;
        }

        private static string EscapeXmlAttr(string value) =>
            value.Replace("&", "&amp;", StringComparison.Ordinal)
                .Replace("\"", "&quot;", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal);

        private static string EscapeXmlAttrName(string key)
        {
            var sb = new StringBuilder(key.Length);
            for (int i = 0; i < key.Length; i++)
            {
                char ch = key[i];
                if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or ':' or '.')
                {
                    sb.Append(ch);
                }
                else
                {
                    sb.Append('-');
                }
            }

            return sb.Length > 0 ? sb.ToString() : "attr";
        }

        private static bool HasKey(IDictionary? dict, string key) => TryGetValue(dict, key, out _);

        private static bool TryGetValue(IDictionary? dict, string key, out object? value)
        {
            value = null;
            if (dict == null || string.IsNullOrEmpty(key))
            {
                return false;
            }

            if (dict.Contains(key))
            {
                value = dict[key];
                return true;
            }

            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Key is string k && string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = entry.Value;
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetDict(IDictionary? dict, string key, out IDictionary? nested)
        {
            nested = null;
            if (TryGetValue(dict, key, out var raw) && raw is IDictionary d)
            {
                nested = d;
                return true;
            }

            return false;
        }

        private static IEnumerable<IDictionary> ReadDictSequence(IDictionary? dict, string key)
        {
            var seq = UnwrapEnumerable(dict, key);
            if (seq == null)
            {
                yield break;
            }

            foreach (var item in seq)
            {
                if (item is IDictionary d)
                {
                    yield return d;
                }
            }
        }

        private static IEnumerable<string> ReadStringSequence(IDictionary? dict, string key)
        {
            var seq = UnwrapEnumerable(dict, key);
            if (seq == null)
            {
                yield break;
            }

            foreach (var item in seq)
            {
                if (item is string s)
                {
                    yield return s;
                }
            }
        }

        private static List<float> ReadFloatList(IDictionary? dict, string key)
        {
            var list = new List<float>();
            var seq = UnwrapEnumerable(dict, key);
            if (seq == null)
            {
                return list;
            }

            foreach (var item in seq)
            {
                list.Add(ToFloat(item));
            }

            return list;
        }

        private static List<(int Unit, float Value)> ReadDimensionList(IDictionary? dict, string key)
        {
            var list = new List<(int, float)>();
            foreach (var d in ReadDictSequence(dict, key))
            {
                list.Add((ReadInt(d, "unit"), ReadFloat(d, "value")));
            }

            return list;
        }

        private static List<(float R, float G, float B, float A)> ReadColorList(IDictionary? dict, string key)
        {
            var list = new List<(float, float, float, float)>();
            foreach (var c in ReadDictSequence(dict, key))
            {
                list.Add((ReadFloat(c, "r"), ReadFloat(c, "g"), ReadFloat(c, "b"), ReadFloat(c, "a", 1f)));
            }

            return list;
        }

        private static IEnumerable? UnwrapEnumerable(IDictionary? dict, string key)
        {
            if (!TryGetValue(dict, key, out var raw) || raw == null || raw is string)
            {
                return null;
            }

            if (raw is IDictionary wrapper && TryGetValue(wrapper, "Array", out var inner) && inner is IEnumerable innerSeq)
            {
                return innerSeq;
            }

            return raw as IEnumerable;
        }

        private static string ReadString(IDictionary? dict, string key) =>
            TryGetValue(dict, key, out var raw) && raw is string s ? s : string.Empty;

        private static int ReadInt(IDictionary? dict, string key)
        {
            if (!TryGetValue(dict, key, out var raw) || raw == null)
            {
                return 0;
            }

            return raw switch
            {
                int i => i,
                uint ui => unchecked((int)ui),
                short s => s,
                ushort us => us,
                byte b => b,
                long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
                _ => 0
            };
        }

        private static long ReadLong(IDictionary? dict, string key)
        {
            if (!TryGetValue(dict, key, out var raw) || raw == null)
            {
                return 0;
            }

            return raw switch
            {
                long l => l,
                int i => i,
                uint ui => ui,
                ulong ul => unchecked((long)ul),
                _ => 0
            };
        }

        private static float ReadFloat(IDictionary? dict, string key, float fallback = 0f) =>
            TryGetValue(dict, key, out var raw) ? ToFloat(raw, fallback) : fallback;

        private static float ToFloat(object? raw, float fallback = 0f) => raw switch
        {
            float f when float.IsFinite(f) => f,
            double d when double.IsFinite(d) => (float)d,
            int i => i,
            long l => l,
            _ => fallback
        };
    }

    public sealed class DefaultDumpPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.defaultdump";

        private static readonly IReadOnlySet<ClassIDType> AnyClass =
            new HashSet<ClassIDType>();

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Default Asset Dump Preview",
            Priority: 0,
            SupportedClassIds: AnyClass,
            PrimarySurface: PreviewSurfaceKind.Text,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: false);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.", fallbackAllowed: false);
            }

            return PreviewCapabilityVerdict.Supported(
                specificity: 0,
                reason: "Universal fallback dump provider.",
                fallbackAllowed: false);
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = context.Request.AssetObject ?? context.CapabilityContext.AssetObject;
            if (asset == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var pinned = new List<string>();
            if (!string.IsNullOrWhiteSpace(asset.assetsFile?.fileName))
            {
                pinned.Add(asset.assetsFile.fileName);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: new[] { asset },
                pinnedSourceFiles: pinned));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = context.Request.AssetObject ?? context.CapabilityContext.AssetObject;
            string fbxHeader = context.Request.AssetItem != null
                ? PreviewCoordinator.BuildFbxSubAssetHeader(context.Request.AssetItem)
                : string.Empty;

            string dumpText;
            if (asset != null)
            {
                try
                {
                    var raw = asset.Dump();
                    dumpText = !string.IsNullOrWhiteSpace(raw)
                        ? fbxHeader + raw
                        : BuildFallbackIdentityDump(context, asset);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    dumpText = $"{fbxHeader}Failed to dump asset: {ex.Message}";
                }
            }
            else
            {
                dumpText = BuildFallbackIdentityDump(context, null);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: dumpText,
                formatName: context.CapabilityContext.EffectiveClassId.ToString(),
                sourceKind: "default-dump",
                estimatedMemory: new PreviewMemorySnapshot((long)dumpText.Length * 2L, 0, 0, 0, 0, 0),
                ownsData: false));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = decoded.Data as string ?? string.Empty;
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Text,
                data: text,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory,
                ownsData: false));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var text = prepared.Data as string ?? string.Empty;
            var title = PreviewProviderSupport.ResolveDisplayName(
                context,
                context.Request.AssetObject as NamedObject ?? context.CapabilityContext.AssetObject as NamedObject);
            var className = context.CapabilityContext.EffectiveClassId.ToString();

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Text,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = $"{className} (Dump)",
                MetadataSummary = $"{className} • {text.Length:N0} chars",
                TextContent = text,
                SourceKind = prepared.SourceKind,
                Badges = new[] { "Dump", className },
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = text,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsDefaultDump"] = true,
                    ["ClassId"] = context.CapabilityContext.EffectiveClassId
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var memory = presentation.EstimatedMemory;
            return new DelegatePreviewActiveHandle(DefaultProviderId, PreviewSurfaceKind.Text, captureMemory: () => memory);
        }

        private static string BuildFallbackIdentityDump(PreviewPipelineContext context, AssetStudio.Object? asset)
        {
            var id = context.Request.Identity;
            var sb = new StringBuilder();
            sb.AppendLine($"Asset: {PreviewProviderSupport.ResolveDisplayName(context, asset as NamedObject)}");
            sb.AppendLine($"Type: {context.CapabilityContext.EffectiveClassId}");
            sb.AppendLine($"PathID: {(asset?.m_PathID ?? id.PathId)}");
            if (!string.IsNullOrWhiteSpace(id.SerializedFileName))
            {
                sb.AppendLine($"Source File: {id.SerializedFileName}");
            }

            if (!string.IsNullOrWhiteSpace(id.ContainerPath))
            {
                sb.AppendLine($"Container: {id.ContainerPath}");
            }

            sb.AppendLine("No TypeTree dump available for this object.");
            return sb.ToString().TrimEnd();
        }
    }
}
