#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services;

public enum StructuredInspectorSourceOrigin
{
    DirectObject = 0,
    SceneHierarchy = 1,
    ReferenceGraph = 2,
    AssetList = 3
}

public sealed class StructuredInspectorBuildOptions
{
    public static readonly StructuredInspectorBuildOptions Default = new();

    public int MaxDepth { get; init; } = int.MaxValue;
    public int MaxTotalNodes { get; init; } = int.MaxValue;
    public int MaxArrayElements { get; init; } = int.MaxValue;
    public int MaxValueStringLength { get; init; } = int.MaxValue;
}

public sealed class StructuredInspectorMetadata
{
    public string ObjectName { get; init; } = string.Empty;
    public string ClassName { get; init; } = string.Empty;
    public int ClassId { get; init; }
    public ClassIDType ClassType { get; init; } = ClassIDType.UnknownType;
    public string SerializedFileName { get; init; } = string.Empty;
    public string SourceFilePath { get; init; } = string.Empty;
    public long PathId { get; init; }
    public string AssetIdentity { get; init; } = string.Empty;
    public string UniqueId { get; init; } = string.Empty;
    public string PayloadSha256 { get; init; } = string.Empty;
    public long ByteSize { get; init; }
    public string Container { get; init; } = string.Empty;
    public string UnityVersion { get; init; } = string.Empty;
}

public sealed class StructuredInspectorNode
{
    private readonly TypeTreeValue _typedRawValue;

    public string DisplayName { get; init; } = string.Empty;
    public string CanonicalFieldPath { get; init; } = string.Empty;
    public string TypeName { get; init; } = string.Empty;
    public string ValueText { get; init; } = string.Empty;
    public TypeTreeValue TypedRawValue
    {
        get => _typedRawValue;
        init => _typedRawValue = value;
    }
    public object? RawValue
    {
        get => _typedRawValue.ToBoxedObject();
        init => _typedRawValue = TypeTreeValue.FromObject(value);
    }
    public bool IsComponentHeader { get; init; }
    public bool IsTruncationNotice { get; init; }
    public bool IsArrayContainer { get; init; }
    public bool IsPPtr { get; init; }
    public int PPtrFileId { get; init; }
    public long PPtrPathId { get; init; }
    public string PPtrTargetName { get; init; } = string.Empty;
    public string PPtrTargetLabel { get; init; } = string.Empty;
    public string PPtrTargetFileName { get; init; } = string.Empty;
    public string PPtrTargetUniqueId { get; init; } = string.Empty;
    public ClassIDType PPtrTargetType { get; init; } = ClassIDType.UnknownType;
    public bool IsPPtrNull { get; init; }
    public bool IsPPtrUnresolved { get; init; }
    public long OwnerObjectPathId { get; init; }
    public string OwnerSerializedFileName { get; init; } = string.Empty;
    public ClassIDType OwnerClassId { get; init; } = ClassIDType.UnknownType;
    public string EditableFieldPath { get; init; } = string.Empty;
    public string TypeTreeTypeName { get; init; } = string.Empty;
    public bool IsEditableField { get; init; }
    public StructuredContractKind? EditContractKind { get; init; }
    public string EditValueText { get; init; } = string.Empty;
    public string ReadOnlyReason { get; init; } = string.Empty;
    public IReadOnlyList<StructuredInspectorNode> Children { get; init; } = Array.Empty<StructuredInspectorNode>();

    public bool HasChildren => Children.Count > 0;

    public bool IsPPtrNavigable =>
        IsPPtr
        && !IsPPtrNull
        && !IsPPtrUnresolved
        && (!string.IsNullOrWhiteSpace(PPtrTargetUniqueId) || PPtrPathId != 0);

    public string PPtrIdentity
    {
        get
        {
            if (!IsPPtr || IsPPtrNull)
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(PPtrTargetFileName))
            {
                return $"{PPtrTargetFileName}#{PPtrPathId.ToString(CultureInfo.InvariantCulture)}";
            }

            if (!string.IsNullOrWhiteSpace(PPtrTargetUniqueId))
            {
                return PPtrTargetUniqueId;
            }

            return $"FileID:{PPtrFileId.ToString(CultureInfo.InvariantCulture)}#PathID:{PPtrPathId.ToString(CultureInfo.InvariantCulture)}";
        }
    }

    public AssetReferenceItem? ToReferenceItem()
    {
        if (!IsPPtrNavigable)
        {
            return null;
        }

        var typeName = PPtrTargetType != ClassIDType.UnknownType
            ? AssetItem.GetCachedTypeString(PPtrTargetType)
            : "Object";
        var name = !string.IsNullOrWhiteSpace(PPtrTargetName)
            ? PPtrTargetName
            : (!string.IsNullOrWhiteSpace(PPtrTargetLabel)
                ? PPtrTargetLabel
                : $"{typeName} ({PPtrPathId.ToString(CultureInfo.InvariantCulture)})");

        return new AssetReferenceItem
        {
            AssetUniqueId = PPtrTargetUniqueId,
            Name = name,
            AssetType = PPtrTargetType,
            TypeName = typeName,
            Relation = !string.IsNullOrWhiteSpace(CanonicalFieldPath) ? CanonicalFieldPath : DisplayName,
            PathId = PPtrPathId,
            SerializedFileName = PPtrTargetFileName,
            Direction = AssetReferenceDirection.References
        };
    }

    internal StructuredInspectorNode CloneWithChildren(IReadOnlyList<StructuredInspectorNode> children)
    {
        return new StructuredInspectorNode
        {
            DisplayName = DisplayName,
            CanonicalFieldPath = CanonicalFieldPath,
            TypeName = TypeName,
            ValueText = ValueText,
            TypedRawValue = TypedRawValue,
            IsComponentHeader = IsComponentHeader,
            IsTruncationNotice = IsTruncationNotice,
            IsArrayContainer = IsArrayContainer,
            IsPPtr = IsPPtr,
            PPtrFileId = PPtrFileId,
            PPtrPathId = PPtrPathId,
            PPtrTargetName = PPtrTargetName,
            PPtrTargetLabel = PPtrTargetLabel,
            PPtrTargetFileName = PPtrTargetFileName,
            PPtrTargetUniqueId = PPtrTargetUniqueId,
            PPtrTargetType = PPtrTargetType,
            IsPPtrNull = IsPPtrNull,
            IsPPtrUnresolved = IsPPtrUnresolved,
            OwnerObjectPathId = OwnerObjectPathId,
            OwnerSerializedFileName = OwnerSerializedFileName,
            OwnerClassId = OwnerClassId,
            EditableFieldPath = EditableFieldPath,
            TypeTreeTypeName = TypeTreeTypeName,
            IsEditableField = IsEditableField,
            EditContractKind = EditContractKind,
            EditValueText = EditValueText,
            ReadOnlyReason = ReadOnlyReason,
            Children = children
        };
    }

    internal StructuredInspectorNode CloneWithEditMetadata(
        long ownerObjectPathId,
        string ownerSerializedFileName,
        ClassIDType ownerClassId,
        string editableFieldPath,
        string typeTreeTypeName,
        bool isEditableField,
        StructuredContractKind? editContractKind,
        string editValueText,
        string readOnlyReason,
        IReadOnlyList<StructuredInspectorNode> children)
    {
        return new StructuredInspectorNode
        {
            DisplayName = DisplayName,
            CanonicalFieldPath = CanonicalFieldPath,
            TypeName = TypeName,
            ValueText = ValueText,
            TypedRawValue = TypedRawValue,
            IsComponentHeader = IsComponentHeader,
            IsTruncationNotice = IsTruncationNotice,
            IsArrayContainer = IsArrayContainer,
            IsPPtr = IsPPtr,
            PPtrFileId = PPtrFileId,
            PPtrPathId = PPtrPathId,
            PPtrTargetName = PPtrTargetName,
            PPtrTargetLabel = PPtrTargetLabel,
            PPtrTargetFileName = PPtrTargetFileName,
            PPtrTargetUniqueId = PPtrTargetUniqueId,
            PPtrTargetType = PPtrTargetType,
            IsPPtrNull = IsPPtrNull,
            IsPPtrUnresolved = IsPPtrUnresolved,
            OwnerObjectPathId = ownerObjectPathId,
            OwnerSerializedFileName = ownerSerializedFileName,
            OwnerClassId = ownerClassId,
            EditableFieldPath = editableFieldPath,
            TypeTreeTypeName = typeTreeTypeName,
            IsEditableField = isEditableField,
            EditContractKind = editContractKind,
            EditValueText = editValueText,
            ReadOnlyReason = readOnlyReason,
            Children = children
        };
    }
}

public sealed class StructuredInspectorDocument
{
    public static readonly StructuredInspectorDocument Empty = new();

    public string ObjectName { get; init; } = string.Empty;
    public string ClassName { get; init; } = string.Empty;
    public int ClassId { get; init; }
    public ClassIDType ClassType { get; init; } = ClassIDType.UnknownType;
    public string SerializedFileName { get; init; } = string.Empty;
    public string SourceFilePath { get; init; } = string.Empty;
    public bool HasSourceFilePath => !string.IsNullOrWhiteSpace(SourceFilePath);
    public long PathId { get; init; }
    public string AssetIdentity { get; init; } = string.Empty;
    public string UniqueId { get; init; } = string.Empty;
    public string PayloadSha256 { get; init; } = string.Empty;
    public bool HasPayloadSha256 => !string.IsNullOrWhiteSpace(PayloadSha256);
    public long ByteSize { get; init; }
    public string Container { get; init; } = string.Empty;
    public string UnityVersion { get; init; } = string.Empty;
    public StructuredInspectorSourceOrigin SourceOrigin { get; init; } = StructuredInspectorSourceOrigin.DirectObject;
    public string HierarchyPath { get; init; } = string.Empty;
    public bool HasHierarchyPath => !string.IsNullOrWhiteSpace(HierarchyPath);
    public AssetReferenceItem? OwningGameObject { get; init; }
    public bool HasOwningGameObject => OwningGameObject != null;
    public IReadOnlyList<AssetReferenceItem> SiblingComponents { get; init; } = Array.Empty<AssetReferenceItem>();
    public bool HasSiblingComponents => SiblingComponents.Count > 0;
    public IReadOnlyList<AssetReferenceItem> LinkedMaterials { get; init; } = Array.Empty<AssetReferenceItem>();
    public bool HasLinkedMaterials => LinkedMaterials.Count > 0;
    public IReadOnlyList<AssetReferenceItem> OutgoingDependencies { get; init; } = Array.Empty<AssetReferenceItem>();
    public bool HasOutgoingDependencies => OutgoingDependencies.Count > 0;
    public IReadOnlyList<AssetReferenceItem> IncomingConsumers { get; init; } = Array.Empty<AssetReferenceItem>();
    public bool HasIncomingConsumers => IncomingConsumers.Count > 0;
    public EditSupportLevel EditSupportLevel { get; init; } = EditSupportLevel.ReadOnly;
    public string EditSupportReason { get; init; } = string.Empty;
    public bool IsEditable => EditSupportLevel is EditSupportLevel.Supported or EditSupportLevel.Experimental;
    public ContainerEditCapabilityMatrix? CapabilityMatrix { get; init; }
    public IReadOnlyList<AssetClassCapabilityEntry> ClassCapabilities => CapabilityMatrix?.ClassCapabilities ?? Array.Empty<AssetClassCapabilityEntry>();
    public string ContainerSignature { get; init; } = string.Empty;
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public IReadOnlyList<UnityFsCompressionMode> SupportedOutputCompressions => CapabilityMatrix?.SupportedOutputCompressions ?? Array.Empty<UnityFsCompressionMode>();
    public string EditCapabilitiesOverview { get; init; } = string.Empty;
    public int EditableFieldCount { get; init; }
    public TypeTreeContractSummary? ContractSummary { get; init; }
    public int TotalFieldCount { get; init; }
    public int TotalPPtrCount { get; init; }
    public int TotalComponentCount { get; init; }
    public bool IsMultiComponent { get; init; }
    public bool WasTruncated { get; init; }
    public string TruncationNotice { get; init; } = string.Empty;
    public bool UsedMetadataFallback { get; init; }
    public IReadOnlyList<StructuredInspectorNode> Roots { get; init; } = Array.Empty<StructuredInspectorNode>();
}

public sealed class StructuredInspectorFilterResult
{
    public static readonly StructuredInspectorFilterResult Empty = new();

    public IReadOnlyList<StructuredInspectorNode> Roots { get; init; } = Array.Empty<StructuredInspectorNode>();
    public int MatchCount { get; init; }
    public int VisibleNodeCount { get; init; }
}

public static class StructuredInspectorService
{
    private const int MaxByteArrayPreviewBytes = 16;

    public static StructuredInspectorDocument Build(
        AssetStudio.Object? target,
        string? container = null,
        string? displayNameOverride = null,
        Func<SerializedFile?, int, long, ClassIDType, string, AssetReferenceItem?>? pptrResolver = null,
        Func<MonoBehaviour, TypeTree?>? monoBehaviourTypeTreeResolver = null,
        Func<SerializedFile?, int, long, AssetStudio.Object?>? componentObjectResolver = null,
        ProjectIndex? projectIndex = null,
        StructuredInspectorBuildOptions? options = null,
        CancellationToken cancellationToken = default,
        StructuredInspectorSourceOrigin sourceOrigin = StructuredInspectorSourceOrigin.DirectObject,
        string? hierarchyPathOverride = null,
        IReadOnlyList<SerializedFile>? loadedFiles = null,
        AssetReferencesSnapshot? referencesSnapshot = null,
        AssetEditCapabilityRegistry? capabilityRegistry = null)
    {
        if (target == null)
        {
            return StructuredInspectorDocument.Empty;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var effectiveOptions = NormalizeOptions(options);
        var effectiveRegistry = capabilityRegistry ?? AssetEditCapabilityRegistry.Default;
        var sourceFile = target.assetsFile;
        var className = AssetItem.GetCachedTypeString(target.type);
        var sfName = sourceFile?.fileName ?? string.Empty;
        var sourceFilePath = ResolveSourceFilePath(sourceFile);
        var pathId = target.m_PathID;
        var assetIdentity = BuildAssetIdentity(sfName, pathId);
        var uniqueId = sourceFile != null
            ? AssetHandle.BuildUniqueID(sourceFile, pathId)
            : assetIdentity;
        var payloadSha256 = ComputePayloadSha256(target);
        var unityVersion = ResolveUnityVersion(target, sourceFile);
        var objectName = ResolveObjectDisplayName(target, displayNameOverride, sourceFile, pptrResolver, projectIndex);

        var (editSupportLevel, editSupportReason, capabilityMatrix) = AssessTargetEditCapabilityWithMatrix(target, sourceFile, effectiveRegistry);
        string containerSignature = capabilityMatrix?.BundleSignature
            ?? (capabilityMatrix?.StorageKind == ContainerStorageKind.StandaloneSerializedFile ? "Standalone" : string.Empty);
        ContainerStorageKind containerStorageKind = capabilityMatrix?.StorageKind ?? ContainerStorageKind.Unknown;
        string editCapabilitiesOverview = FormatCapabilityMatrixOverview(capabilityMatrix, editSupportLevel, editSupportReason);
        var targetTypeTree = ResolveObjectTypeTree(target, monoBehaviourTypeTreeResolver);
        TypeTreeContractSummary? contractSummary = targetTypeTree is { m_Nodes.Count: > 0 }
            ? StructuredTypeContractBuilder.SummarizeTypeTreeContracts(targetTypeTree)
            : null;

        var state = new BuildState(
            effectiveOptions,
            sourceFile,
            pptrResolver,
            projectIndex,
            cancellationToken);

        var roots = new List<StructuredInspectorNode>();
        var isMultiComponent = false;
        var componentCount = 0;
        var usedMetadataFallback = false;
        int editableFieldCount = 0;

        if (target is GameObject gameObject)
        {
            isMultiComponent = true;
            BuildGameObjectRoots(
                gameObject,
                roots,
                state,
                monoBehaviourTypeTreeResolver,
                componentObjectResolver,
                effectiveRegistry,
                out componentCount,
                out usedMetadataFallback,
                ref editableFieldCount);
        }
        else
        {
            var fields = TryReadObjectTypeTreeTyped(target, monoBehaviourTypeTreeResolver);
            if (fields != null && fields.Count > 0)
            {
                AppendTypedObjectNodes(fields, parentPath: string.Empty, depth: 0, roots, state);
                if (target.type == ClassIDType.ComputeShader)
                {
                    AppendComputeShaderInspectionSummaryNode(target, parentPath: string.Empty, roots, state);
                }
                bool ownerEditable = editSupportLevel is EditSupportLevel.Supported or EditSupportLevel.Experimental;
                AnnotateNodeListWithContracts(
                    roots,
                    target,
                    targetTypeTree,
                    fields,
                    pathPrefix: string.Empty,
                    ownerSupportsEditing: ownerEditable,
                    ownerReadOnlyReason: editSupportReason,
                    ref editableFieldCount);
            }
            else
            {
                usedMetadataFallback = true;
                AppendFallbackObjectFields(target, parentPath: string.Empty, roots, state);
                AnnotateNodeListWithContracts(
                    roots,
                    target,
                    typeTree: null,
                    parsedFields: null,
                    pathPrefix: string.Empty,
                    ownerSupportsEditing: false,
                    ownerReadOnlyReason: string.IsNullOrWhiteSpace(editSupportReason)
                        ? "TypeTree unavailable for structured field editing."
                        : editSupportReason,
                    ref editableFieldCount);
            }
        }

        // Resolve unified bridges: HierarchyPath, OwningGameObject, LinkedMaterials, OutgoingDependencies, IncomingConsumers
        var effectiveLoadedFiles = loadedFiles != null && loadedFiles.Count > 0
            ? loadedFiles
            : (sourceFile != null ? new[] { sourceFile } : Array.Empty<SerializedFile>());

        var resolvedRefs = referencesSnapshot ?? TryBuildReferenceGraphSnapshot(
            target,
            effectiveLoadedFiles,
            projectIndex,
            cancellationToken);

        var outgoingDeps = resolvedRefs.References;
        var incomingConsumers = resolvedRefs.ReferencedBy;
        var owningGameObject = ResolveOwningGameObjectReference(target, incomingConsumers, state);
        var siblingComponents = CollectSiblingComponents(target, owningGameObject, effectiveLoadedFiles, state);
        var hierarchyPath = !string.IsNullOrWhiteSpace(hierarchyPathOverride)
            ? hierarchyPathOverride!.Trim()
            : ResolveHierarchyPath(target, owningGameObject, effectiveLoadedFiles);
        var linkedMaterials = CollectLinkedMaterials(target, componentObjectResolver, state);

        var truncationNotice = BuildTruncationNotice(state);
        return new StructuredInspectorDocument
        {
            ObjectName = objectName,
            ClassName = className,
            ClassId = (int)target.type,
            ClassType = target.type,
            SerializedFileName = sfName,
            SourceFilePath = sourceFilePath,
            PathId = pathId,
            AssetIdentity = assetIdentity,
            UniqueId = uniqueId,
            PayloadSha256 = payloadSha256,
            ByteSize = target.byteSize,
            Container = container ?? string.Empty,
            UnityVersion = unityVersion,
            SourceOrigin = sourceOrigin,
            HierarchyPath = hierarchyPath,
            OwningGameObject = owningGameObject,
            SiblingComponents = siblingComponents,
            LinkedMaterials = linkedMaterials,
            OutgoingDependencies = outgoingDeps,
            IncomingConsumers = incomingConsumers,
            EditSupportLevel = editSupportLevel,
            EditSupportReason = editSupportReason,
            CapabilityMatrix = capabilityMatrix,
            ContainerSignature = containerSignature,
            ContainerStorageKind = containerStorageKind,
            EditCapabilitiesOverview = editCapabilitiesOverview,
            EditableFieldCount = editableFieldCount,
            ContractSummary = contractSummary,
            TotalFieldCount = state.TotalFieldNodes,
            TotalPPtrCount = state.TotalPPtrCount,
            TotalComponentCount = componentCount,
            IsMultiComponent = isMultiComponent,
            WasTruncated = state.WasTruncated,
            TruncationNotice = truncationNotice,
            UsedMetadataFallback = usedMetadataFallback,
            Roots = roots
        };
    }

    public static StructuredInspectorDocument BuildFromFields(
        OrderedDictionary? fields,
        StructuredInspectorMetadata? metadata = null,
        Func<int, long, AssetReferenceItem?>? pptrResolver = null,
        StructuredInspectorBuildOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveOptions = NormalizeOptions(options);
        var meta = metadata ?? new StructuredInspectorMetadata();

        Func<SerializedFile?, int, long, ClassIDType, string, AssetReferenceItem?>? wrappedResolver = null;
        if (pptrResolver != null)
        {
            wrappedResolver = (_, fileId, pathId, _, _) => pptrResolver(fileId, pathId);
        }

        var state = new BuildState(
            effectiveOptions,
            sourceFile: null,
            wrappedResolver,
            projectIndex: null,
            cancellationToken);

        var roots = new List<StructuredInspectorNode>();
        if (fields != null && fields.Count > 0)
        {
            AppendOrderedDictionaryNodes(fields, parentPath: string.Empty, depth: 0, roots, state);
        }

        return BuildFromFieldsDocument(meta, state, roots);
    }

    public static StructuredInspectorDocument BuildFromFields(
        TypeTreeObject? fields,
        StructuredInspectorMetadata? metadata = null,
        Func<int, long, AssetReferenceItem?>? pptrResolver = null,
        StructuredInspectorBuildOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveOptions = NormalizeOptions(options);
        var meta = metadata ?? new StructuredInspectorMetadata();

        Func<SerializedFile?, int, long, ClassIDType, string, AssetReferenceItem?>? wrappedResolver = null;
        if (pptrResolver != null)
        {
            wrappedResolver = (_, fileId, pathId, _, _) => pptrResolver(fileId, pathId);
        }

        var state = new BuildState(
            effectiveOptions,
            sourceFile: null,
            wrappedResolver,
            projectIndex: null,
            cancellationToken);

        List<StructuredInspectorNode> roots = fields != null && fields.Count > 0
            ? [with(capacity: Math.Min(fields.Count, effectiveOptions.MaxTotalNodes))]
            : [];
        if (fields != null && fields.Count > 0)
        {
            AppendTypedObjectNodes(fields, parentPath: string.Empty, depth: 0, roots, state);
        }

        return BuildFromFieldsDocument(meta, state, roots);
    }

    private static StructuredInspectorDocument BuildFromFieldsDocument(
        StructuredInspectorMetadata meta,
        BuildState state,
        List<StructuredInspectorNode> roots)
    {

        var sfName = meta.SerializedFileName;
        var assetIdentity = !string.IsNullOrWhiteSpace(meta.AssetIdentity)
            ? meta.AssetIdentity
            : BuildAssetIdentity(sfName, meta.PathId);
        var uniqueId = !string.IsNullOrWhiteSpace(meta.UniqueId) ? meta.UniqueId : assetIdentity;
        var className = !string.IsNullOrWhiteSpace(meta.ClassName)
            ? meta.ClassName
            : (meta.ClassType != ClassIDType.UnknownType ? AssetItem.GetCachedTypeString(meta.ClassType) : "Object");
        var objectName = !string.IsNullOrWhiteSpace(meta.ObjectName)
            ? meta.ObjectName
            : (meta.PathId != 0
                ? $"{className} ({meta.PathId.ToString(CultureInfo.InvariantCulture)})"
                : className);

        return new StructuredInspectorDocument
        {
            ObjectName = objectName,
            ClassName = className,
            ClassId = meta.ClassId != 0 ? meta.ClassId : (int)meta.ClassType,
            ClassType = meta.ClassType,
            SerializedFileName = sfName,
            SourceFilePath = meta.SourceFilePath,
            PathId = meta.PathId,
            AssetIdentity = assetIdentity,
            UniqueId = uniqueId,
            PayloadSha256 = meta.PayloadSha256,
            ByteSize = meta.ByteSize,
            Container = meta.Container,
            UnityVersion = meta.UnityVersion,
            TotalFieldCount = state.TotalFieldNodes,
            TotalPPtrCount = state.TotalPPtrCount,
            TotalComponentCount = 0,
            IsMultiComponent = false,
            WasTruncated = state.WasTruncated,
            TruncationNotice = BuildTruncationNotice(state),
            UsedMetadataFallback = false,
            Roots = roots
        };
    }

    public static StructuredInspectorFilterResult FilterTree(
        IReadOnlyList<StructuredInspectorNode>? roots,
        string? query,
        bool onlyPPtrs,
        CancellationToken cancellationToken = default,
        bool onlyEditable = false)
    {
        if (roots == null || roots.Count == 0)
        {
            return StructuredInspectorFilterResult.Empty;
        }

        var tokens = SplitSearchTokens(query);
        if (tokens.Length == 0 && !onlyPPtrs && !onlyEditable)
        {
            var total = CountNodes(roots, cancellationToken);
            return new StructuredInspectorFilterResult
            {
                Roots = roots,
                MatchCount = total,
                VisibleNodeCount = total
            };
        }

        var matchCount = 0;
        var visibleCount = 0;
        var filteredRoots = new List<StructuredInspectorNode>();

        for (var i = 0; i < roots.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filtered = FilterNodeRecursive(
                roots[i],
                tokens,
                onlyPPtrs,
                onlyEditable,
                ref matchCount,
                ref visibleCount,
                cancellationToken);
            if (filtered != null)
            {
                filteredRoots.Add(filtered);
            }
        }

        return new StructuredInspectorFilterResult
        {
            Roots = filteredRoots,
            MatchCount = matchCount,
            VisibleNodeCount = visibleCount
        };
    }

    public static string FormatCopyPropertyPath(StructuredInspectorNode? node)
    {
        if (node == null)
        {
            return string.Empty;
        }

        return !string.IsNullOrWhiteSpace(node.CanonicalFieldPath)
            ? node.CanonicalFieldPath
            : node.DisplayName;
    }

    public static string FormatCopyPropertyValue(StructuredInspectorNode? node)
    {
        if (node == null)
        {
            return string.Empty;
        }

        if (node.IsPPtr)
        {
            if (node.IsPPtrNull)
            {
                return "None (null)";
            }

            if (node.IsPPtrUnresolved)
            {
                if (!string.IsNullOrWhiteSpace(node.PPtrTargetFileName))
                {
                    return $"{node.PPtrTargetFileName}#{node.PPtrPathId.ToString(CultureInfo.InvariantCulture)} (Unresolved)";
                }

                return $"FileID={node.PPtrFileId.ToString(CultureInfo.InvariantCulture)}, PathID={node.PPtrPathId.ToString(CultureInfo.InvariantCulture)} (Unresolved)";
            }

            var identityPart = !string.IsNullOrWhiteSpace(node.PPtrTargetFileName)
                ? $"{node.PPtrTargetFileName}#{node.PPtrPathId.ToString(CultureInfo.InvariantCulture)}"
                : (!string.IsNullOrWhiteSpace(node.PPtrTargetUniqueId)
                    ? node.PPtrTargetUniqueId
                    : $"FileID:{node.PPtrFileId.ToString(CultureInfo.InvariantCulture)}#{node.PPtrPathId.ToString(CultureInfo.InvariantCulture)}");

            var targetName = !string.IsNullOrWhiteSpace(node.PPtrTargetName)
                ? node.PPtrTargetName
                : node.PPtrTargetLabel;

            return !string.IsNullOrWhiteSpace(targetName)
                ? $"{identityPart} ({targetName})"
                : identityPart;
        }

        if (node.TypedRawValue is string rawString)
        {
            return rawString;
        }

        return node.ValueText;
    }

    public static string FormatCopyPathAndValue(StructuredInspectorNode? node)
    {
        if (node == null)
        {
            return string.Empty;
        }

        var path = FormatCopyPropertyPath(node);
        var value = FormatCopyPropertyValue(node);

        if (string.IsNullOrEmpty(path))
        {
            return value;
        }

        if (string.IsNullOrEmpty(value))
        {
            return path;
        }

        return $"{path} = {value}";
    }

    public static string FormatCopyIdentity(StructuredInspectorDocument? document)
    {
        if (document == null)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(document.AssetIdentity))
        {
            return document.AssetIdentity;
        }

        return document.UniqueId;
    }

    public static string ExportJson(StructuredInspectorDocument? document)
    {
        var doc = document ?? StructuredInspectorDocument.Empty;
        using var stream = new MemoryStream();
        var writerOptions = new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        using (var writer = new Utf8JsonWriter(stream, writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("objectName", doc.ObjectName);
            writer.WriteString("className", doc.ClassName);
            writer.WriteNumber("classId", doc.ClassId);
            writer.WriteString("serializedFileName", doc.SerializedFileName);
            writer.WriteString("sourceFilePath", doc.SourceFilePath);
            writer.WriteNumber("pathId", doc.PathId);
            writer.WriteString("assetIdentity", doc.AssetIdentity);
            writer.WriteString("uniqueId", doc.UniqueId);
            writer.WriteString("payloadSha256", doc.PayloadSha256);
            writer.WriteNumber("byteSize", doc.ByteSize);
            writer.WriteString("container", doc.Container);
            writer.WriteString("unityVersion", doc.UnityVersion);
            writer.WriteString("sourceOrigin", doc.SourceOrigin.ToString());
            writer.WriteString("hierarchyPath", doc.HierarchyPath);
            writer.WriteString("editSupportLevel", doc.EditSupportLevel.ToString());
            if (!string.IsNullOrEmpty(doc.EditSupportReason))
            {
                writer.WriteString("editSupportReason", doc.EditSupportReason);
            }
            if (!string.IsNullOrEmpty(doc.ContainerSignature))
            {
                writer.WriteString("containerSignature", doc.ContainerSignature);
            }
            if (doc.ContainerStorageKind != ContainerStorageKind.Unknown)
            {
                writer.WriteString("containerStorageKind", doc.ContainerStorageKind.ToString());
            }
            if (doc.SupportedOutputCompressions.Count > 0)
            {
                writer.WritePropertyName("supportedOutputCompressions");
                writer.WriteStartArray();
                for (int i = 0; i < doc.SupportedOutputCompressions.Count; i++)
                {
                    writer.WriteStringValue(doc.SupportedOutputCompressions[i].ToString());
                }
                writer.WriteEndArray();
            }
            if (doc.ClassCapabilities.Count > 0)
            {
                writer.WritePropertyName("classCapabilities");
                writer.WriteStartArray();
                for (int i = 0; i < doc.ClassCapabilities.Count; i++)
                {
                    var cap = doc.ClassCapabilities[i];
                    writer.WriteStartObject();
                    writer.WriteString("className", cap.DisplayName);
                    writer.WriteString("supportLevel", cap.SupportLevel.ToString());
                    writer.WriteBoolean("requiresTypeTree", cap.RequiresTypeTree);
                    writer.WriteBoolean("hasRequiredSchema", cap.HasRequiredSchema);
                    writer.WriteString("reason", cap.Reason);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteNumber("editableFieldCount", doc.EditableFieldCount);
            writer.WriteNumber("outgoingDependencyCount", doc.OutgoingDependencies.Count);
            writer.WriteNumber("incomingConsumerCount", doc.IncomingConsumers.Count);
            writer.WriteNumber("siblingComponentCount", doc.SiblingComponents.Count);
            writer.WriteBoolean("isMultiComponent", doc.IsMultiComponent);
            writer.WriteBoolean("usedMetadataFallback", doc.UsedMetadataFallback);
            writer.WriteBoolean("wasTruncated", doc.WasTruncated);
            if (!string.IsNullOrEmpty(doc.TruncationNotice))
            {
                writer.WriteString("truncationNotice", doc.TruncationNotice);
            }

            writer.WriteNumber("totalComponentCount", doc.TotalComponentCount);
            writer.WriteNumber("totalFieldCount", doc.TotalFieldCount);
            writer.WriteNumber("totalPPtrCount", doc.TotalPPtrCount);

            var fieldNodes = new List<StructuredInspectorNode>();
            var componentNodes = new List<StructuredInspectorNode>();
            for (var i = 0; i < doc.Roots.Count; i++)
            {
                var root = doc.Roots[i];
                if (root.IsComponentHeader)
                {
                    componentNodes.Add(root);
                }
                else
                {
                    fieldNodes.Add(root);
                }
            }

            writer.WritePropertyName("fields");
            WriteNodesAsJsonObject(writer, fieldNodes);

            if (doc.IsMultiComponent || componentNodes.Count > 0)
            {
                writer.WritePropertyName("components");
                writer.WriteStartArray();
                for (var i = 0; i < componentNodes.Count; i++)
                {
                    var comp = componentNodes[i];
                    writer.WriteStartObject();
                    writer.WriteString("displayName", comp.DisplayName);
                    writer.WriteString("path", comp.CanonicalFieldPath);
                    writer.WriteString("type", comp.TypeName);
                    if (comp.IsPPtr)
                    {
                        writer.WriteNumber("fileId", comp.PPtrFileId);
                        writer.WriteNumber("pathId", comp.PPtrPathId);
                        writer.WriteBoolean("isUnresolved", comp.IsPPtrUnresolved);
                        writer.WriteString("targetIdentity", comp.PPtrIdentity);
                    }

                    writer.WritePropertyName("fields");
                    WriteNodesAsJsonObject(writer, comp.Children);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string ExportFlatCsv(StructuredInspectorDocument? document)
    {
        var doc = document ?? StructuredInspectorDocument.Empty;
        var sb = new StringBuilder(1024);
        sb.Append("FieldPath,Type,Value,PPtrTarget,PPtrIdentity\r\n");

        for (var i = 0; i < doc.Roots.Count; i++)
        {
            AppendNodeCsvRows(doc.Roots[i], sb);
        }

        return sb.ToString();
    }

    internal static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var requiresQuotes = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == ',' || c == '"' || c == '\r' || c == '\n')
            {
                requiresQuotes = true;
                break;
            }
        }

        if (!requiresQuotes)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '"')
            {
                sb.Append("\"\"");
            }
            else
            {
                sb.Append(c);
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static void AppendNodeCsvRows(StructuredInspectorNode node, StringBuilder sb)
    {
        if (node.IsTruncationNotice)
        {
            return;
        }

        if (node.HasChildren && !node.IsPPtr)
        {
            for (var i = 0; i < node.Children.Count; i++)
            {
                AppendNodeCsvRows(node.Children[i], sb);
            }

            return;
        }

        var fieldPath = FormatCopyPropertyPath(node);
        var typeName = node.TypeName;
        var value = node.IsPPtr
            ? FormatCopyPropertyValue(node)
            : (node.TypedRawValue is string rawStr ? rawStr : node.ValueText);
        var pptrTarget = node.IsPPtr ? node.PPtrTargetLabel : string.Empty;
        var pptrIdentity = node.IsPPtr ? node.PPtrIdentity : string.Empty;

        sb.Append(EscapeCsvField(fieldPath));
        sb.Append(',');
        sb.Append(EscapeCsvField(typeName));
        sb.Append(',');
        sb.Append(EscapeCsvField(value));
        sb.Append(',');
        sb.Append(EscapeCsvField(pptrTarget));
        sb.Append(',');
        sb.Append(EscapeCsvField(pptrIdentity));
        sb.Append("\r\n");
    }

    private static void WriteNodesAsJsonObject(Utf8JsonWriter writer, IReadOnlyList<StructuredInspectorNode> nodes)
    {
        writer.WriteStartObject();
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsTruncationNotice)
            {
                var noticeKey = MakeUniqueJsonKey("$truncated", usedKeys);
                writer.WriteString(noticeKey, node.ValueText);
                continue;
            }

            var baseKey = !string.IsNullOrEmpty(node.DisplayName) ? node.DisplayName : $"field_{i.ToString(CultureInfo.InvariantCulture)}";
            var key = MakeUniqueJsonKey(baseKey, usedKeys);
            writer.WritePropertyName(key);
            WriteNodeValueAsJson(writer, node);
        }

        writer.WriteEndObject();
    }

    private static void WriteNodeValueAsJson(Utf8JsonWriter writer, StructuredInspectorNode node)
    {
        if (node.IsPPtr)
        {
            writer.WriteStartObject();
            writer.WriteBoolean("$pptr", true);
            writer.WriteNumber("fileId", node.PPtrFileId);
            writer.WriteNumber("pathId", node.PPtrPathId);
            writer.WriteBoolean("isNull", node.IsPPtrNull);
            writer.WriteBoolean("isUnresolved", node.IsPPtrUnresolved);
            writer.WriteString("target", node.PPtrTargetLabel);
            writer.WriteString("targetFile", node.PPtrTargetFileName);
            writer.WriteString("identity", node.PPtrIdentity);
            writer.WriteEndObject();
            return;
        }

        if (node.IsArrayContainer)
        {
            writer.WriteStartArray();
            for (var i = 0; i < node.Children.Count; i++)
            {
                var child = node.Children[i];
                if (child.IsTruncationNotice)
                {
                    writer.WriteStringValue(child.ValueText);
                }
                else
                {
                    WriteNodeValueAsJson(writer, child);
                }
            }

            writer.WriteEndArray();
            return;
        }

        if (node.HasChildren)
        {
            WriteNodesAsJsonObject(writer, node.Children);
            return;
        }

        WriteScalarJsonValue(writer, node.TypedRawValue, node.ValueText, node.TypeName);
    }

    private static void WriteScalarJsonValue(Utf8JsonWriter writer, TypeTreeValue rawValue, string valueText, string typeName)
    {
        if (rawValue.TryGetRawObject(out var rawObj))
        {
            if (rawObj is decimal dec)
            {
                writer.WriteNumberValue(dec);
            }
            else
            {
                writer.WriteStringValue(valueText);
            }

            return;
        }

        switch (rawValue)
        {
            case null:
                if (string.Equals(typeName, "null", StringComparison.OrdinalIgnoreCase))
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteStringValue(valueText);
                }

                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case byte u8:
                writer.WriteNumberValue(u8);
                break;
            case sbyte s8:
                writer.WriteNumberValue(s8);
                break;
            case short s16:
                writer.WriteNumberValue(s16);
                break;
            case ushort u16:
                writer.WriteNumberValue(u16);
                break;
            case int s32:
                writer.WriteNumberValue(s32);
                break;
            case uint u32:
                writer.WriteNumberValue(u32);
                break;
            case long s64:
                writer.WriteNumberValue(s64);
                break;
            case ulong u64:
                writer.WriteNumberValue(u64);
                break;
            case float f:
                if (float.IsFinite(f))
                {
                    writer.WriteNumberValue(f);
                }
                else
                {
                    writer.WriteStringValue(f.ToString(CultureInfo.InvariantCulture));
                }

                break;
            case double d:
                if (double.IsFinite(d))
                {
                    writer.WriteNumberValue(d);
                }
                else
                {
                    writer.WriteStringValue(d.ToString(CultureInfo.InvariantCulture));
                }

                break;
            case string str:
                writer.WriteStringValue(str);
                break;
            case char:
            case byte[]:
            case TypeTreeObject:
            case List<TypeTreeValue>:
            case List<KeyValuePair<TypeTreeValue, TypeTreeValue>>:
            case TypeTreeZeroByteCollection:
            case IList:
                writer.WriteStringValue(valueText);
                break;
        }
    }

    private static string MakeUniqueJsonKey(string baseKey, HashSet<string> usedKeys)
    {
        if (usedKeys.Add(baseKey))
        {
            return baseKey;
        }

        var suffix = 2;
        while (true)
        {
            var candidate = $"{baseKey}#{suffix.ToString(CultureInfo.InvariantCulture)}";
            if (usedKeys.Add(candidate))
            {
                return candidate;
            }

            suffix++;
        }
    }

    private static void BuildGameObjectRoots(
        GameObject gameObject,
        List<StructuredInspectorNode> roots,
        BuildState state,
        Func<MonoBehaviour, TypeTree?>? monoBehaviourTypeTreeResolver,
        Func<SerializedFile?, int, long, AssetStudio.Object?>? componentObjectResolver,
        AssetEditCapabilityRegistry capabilityRegistry,
        out int componentCount,
        out bool usedMetadataFallback,
        ref int editableFieldCount)
    {
        usedMetadataFallback = false;
        componentCount = 0;

        // Emit core GameObject fields first (preferring TypeTree when present, excluding raw m_Component list since resolved sections follow).
        var goFields = TryReadObjectTypeTreeTyped(gameObject, monoBehaviourTypeTreeResolver);
        var goTypeTree = ResolveObjectTypeTree(gameObject, monoBehaviourTypeTreeResolver);
        var (goSupport, goReason) = AssessTargetEditCapability(gameObject, gameObject.assetsFile, capabilityRegistry);
        bool goEditable = goSupport is EditSupportLevel.Supported or EditSupportLevel.Experimental;
        if (goFields != null && goFields.Count > 0)
        {
            List<StructuredInspectorNode> goFieldNodes = [with(capacity: goFields.Count)];
            foreach (var entry in goFields)
            {
                state.CancellationToken.ThrowIfCancellationRequested();
                var key = entry.Key ?? string.Empty;
                if (string.Equals(key, "m_Component", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!state.TryConsumeNodeBudget())
                {
                    state.MarkNodeBudgetExceeded();
                    goFieldNodes.Add(CreateTruncationNoticeNode("... (remaining GameObject fields truncated due to node budget)"));
                    AnnotateNodeListWithContracts(goFieldNodes, gameObject, goTypeTree, goFields, string.Empty, goEditable, goReason, ref editableFieldCount);
                    roots.AddRange(goFieldNodes);
                    return;
                }

                goFieldNodes.Add(BuildNodeFromTypedValue(key, entry.Value, key, depth: 0, state));
            }
            AnnotateNodeListWithContracts(goFieldNodes, gameObject, goTypeTree, goFields, string.Empty, goEditable, goReason, ref editableFieldCount);
            roots.AddRange(goFieldNodes);
        }
        else
        {
            usedMetadataFallback = true;
            var fallbackNodes = new List<StructuredInspectorNode>();
            AppendFallbackGameObjectFields(gameObject, fallbackNodes, state);
            AnnotateNodeListWithContracts(fallbackNodes, gameObject, null, null, string.Empty, false, goReason, ref editableFieldCount);
            roots.AddRange(fallbackNodes);
        }

        // Resolve attached components into top-level collapsible section nodes.
        var sourceFile = gameObject.assetsFile;
        if (gameObject.m_Components != null && gameObject.m_Components.Length > 0)
        {
            for (var i = 0; i < gameObject.m_Components.Length; i++)
            {
                state.CancellationToken.ThrowIfCancellationRequested();
                var compPtr = gameObject.m_Components[i];
                if (compPtr == null)
                {
                    continue;
                }

                if (!state.TryConsumeNodeBudget())
                {
                    state.MarkNodeBudgetExceeded();
                    roots.Add(CreateTruncationNoticeNode("... (remaining components truncated due to node budget)"));
                    break;
                }

                var sectionPath = $"Components[{componentCount.ToString(CultureInfo.InvariantCulture)}]";
                if (compPtr.IsNull)
                {
                    roots.Add(new StructuredInspectorNode
                    {
                        DisplayName = $"{sectionPath}: None (null)",
                        CanonicalFieldPath = sectionPath,
                        TypeName = "Component",
                        ValueText = "None (null)",
                        IsComponentHeader = true,
                        IsPPtr = true,
                        PPtrFileId = compPtr.m_FileID,
                        PPtrPathId = 0,
                        PPtrTargetLabel = "None (null)",
                        IsPPtrNull = true
                    });
                    state.TotalPPtrCount++;
                    componentCount++;
                    continue;
                }

                var resolvedComponent = TryResolveComponentObject(sourceFile, compPtr.m_FileID, compPtr.m_PathID, componentObjectResolver);
                if (resolvedComponent != null)
                {
                    var sectionNode = BuildComponentSectionNode(
                        componentCount,
                        sectionPath,
                        resolvedComponent,
                        state,
                        monoBehaviourTypeTreeResolver,
                        capabilityRegistry,
                        ref usedMetadataFallback,
                        ref editableFieldCount);
                    roots.Add(sectionNode);
                }
                else
                {
                    var unresolvedSection = BuildUnresolvedComponentSectionNode(
                        componentCount,
                        sectionPath,
                        sourceFile,
                        compPtr.m_FileID,
                        compPtr.m_PathID,
                        state);
                    roots.Add(unresolvedSection);
                }

                componentCount++;
            }

            return;
        }

        // Fallback when m_Components is absent (e.g., synthetic GameObjects with shortcut references populated).
        var shortcutComponents = CollectGameObjectShortcutComponents(gameObject);
        for (var i = 0; i < shortcutComponents.Count; i++)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (!state.TryConsumeNodeBudget())
            {
                state.MarkNodeBudgetExceeded();
                roots.Add(CreateTruncationNoticeNode("... (remaining components truncated due to node budget)"));
                break;
            }

            var sectionPath = $"Components[{componentCount.ToString(CultureInfo.InvariantCulture)}]";
            var sectionNode = BuildComponentSectionNode(
                componentCount,
                sectionPath,
                shortcutComponents[i],
                state,
                monoBehaviourTypeTreeResolver,
                capabilityRegistry,
                ref usedMetadataFallback,
                ref editableFieldCount);
            roots.Add(sectionNode);
            componentCount++;
        }
    }

    private static StructuredInspectorNode BuildComponentSectionNode(
        int componentIndex,
        string sectionPath,
        AssetStudio.Object component,
        BuildState state,
        Func<MonoBehaviour, TypeTree?>? monoBehaviourTypeTreeResolver,
        AssetEditCapabilityRegistry capabilityRegistry,
        ref bool usedMetadataFallback,
        ref int editableFieldCount)
    {
        var typeName = AssetItem.GetCachedTypeString(component.type);
        var sectionTitle = BuildComponentHeaderLabel(componentIndex, component, typeName, state);
        var children = new List<StructuredInspectorNode>();
        var compTypeTree = ResolveObjectTypeTree(component, monoBehaviourTypeTreeResolver);
        var (compSupport, compReason) = AssessTargetEditCapability(component, component.assetsFile, capabilityRegistry);
        bool compEditable = compSupport is EditSupportLevel.Supported or EditSupportLevel.Experimental;

        var previousFile = state.CurrentSourceFile;
        state.CurrentSourceFile = component.assetsFile ?? previousFile;
        try
        {
            var fields = TryReadObjectTypeTreeTyped(component, monoBehaviourTypeTreeResolver);
            if (fields != null && fields.Count > 0)
            {
                AppendTypedObjectNodes(fields, parentPath: sectionPath, depth: 1, children, state);
                AnnotateNodeListWithContracts(
                    children,
                    component,
                    compTypeTree,
                    fields,
                    pathPrefix: sectionPath + ".",
                    ownerSupportsEditing: compEditable,
                    ownerReadOnlyReason: compReason,
                    ref editableFieldCount);
            }
            else
            {
                usedMetadataFallback = true;
                AppendFallbackObjectFields(component, parentPath: sectionPath, children, state);
                AnnotateNodeListWithContracts(
                    children,
                    component,
                    typeTree: null,
                    parsedFields: null,
                    pathPrefix: sectionPath + ".",
                    ownerSupportsEditing: false,
                    ownerReadOnlyReason: string.IsNullOrWhiteSpace(compReason)
                        ? "TypeTree unavailable for structured field editing."
                        : compReason,
                    ref editableFieldCount);
            }
        }
        finally
        {
            state.CurrentSourceFile = previousFile;
        }

        var summary = children.Count == 1
            ? $"PathID {component.m_PathID.ToString(CultureInfo.InvariantCulture)} • 1 field"
            : $"PathID {component.m_PathID.ToString(CultureInfo.InvariantCulture)} • {children.Count.ToString(CultureInfo.InvariantCulture)} fields";

        return new StructuredInspectorNode
        {
            DisplayName = sectionTitle,
            CanonicalFieldPath = sectionPath,
            TypeName = typeName,
            ValueText = summary,
            IsComponentHeader = true,
            OwnerObjectPathId = component.m_PathID,
            OwnerSerializedFileName = component.assetsFile?.fileName ?? string.Empty,
            OwnerClassId = component.type,
            ReadOnlyReason = compEditable ? string.Empty : compReason,
            Children = children
        };
    }

    private static StructuredInspectorNode BuildUnresolvedComponentSectionNode(
        int componentIndex,
        string sectionPath,
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        BuildState state)
    {
        var resolved = ResolvePPtrTarget(
            sourceFile,
            fileId,
            pathId,
            ClassIDType.Component,
            sectionPath,
            state,
            out var isUnresolved,
            out var externalFileName);

        var typeName = resolved != null && !string.IsNullOrWhiteSpace(resolved.TypeName)
            ? resolved.TypeName
            : "Component";
        var targetName = resolved?.Name ?? string.Empty;
        var targetLabel = resolved != null
            ? FormatPPtrTargetLabel(resolved)
            : FormatUnresolvedLabel(fileId, pathId, externalFileName);
        var displayHeader = !isUnresolved && !string.IsNullOrWhiteSpace(targetName)
            ? $"Components[{componentIndex.ToString(CultureInfo.InvariantCulture)}]: {typeName} ({targetName})"
            : $"Components[{componentIndex.ToString(CultureInfo.InvariantCulture)}]: {typeName} (Unloaded)";

        state.TotalPPtrCount++;
        return new StructuredInspectorNode
        {
            DisplayName = displayHeader,
            CanonicalFieldPath = sectionPath,
            TypeName = typeName,
            ValueText = isUnresolved
                ? FormatUnresolvedLabel(fileId, pathId, externalFileName)
                : $"{targetLabel} (Not materialized in memory)",
            IsComponentHeader = true,
            IsPPtr = true,
            PPtrFileId = fileId,
            PPtrPathId = pathId,
            PPtrTargetName = targetName,
            PPtrTargetLabel = targetLabel,
            PPtrTargetFileName = resolved?.SerializedFileName ?? externalFileName,
            PPtrTargetUniqueId = isUnresolved ? string.Empty : (resolved?.AssetUniqueId ?? string.Empty),
            PPtrTargetType = resolved?.AssetType ?? ClassIDType.Component,
            IsPPtrNull = false,
            IsPPtrUnresolved = isUnresolved
        };
    }

    private static string BuildComponentHeaderLabel(
        int componentIndex,
        AssetStudio.Object component,
        string typeName,
        BuildState state)
    {
        var prefix = $"Components[{componentIndex.ToString(CultureInfo.InvariantCulture)}]: ";
        if (component is MonoBehaviour mb)
        {
            var scriptName = ResolveMonoScriptName(mb, component.assetsFile, state.PPtrResolver, state.ProjectIndex);
            if (!string.IsNullOrWhiteSpace(scriptName))
            {
                return $"{prefix}MonoBehaviour ({scriptName})";
            }

            return $"{prefix}MonoBehaviour";
        }

        return $"{prefix}{typeName}";
    }

    private static List<AssetStudio.Object> CollectGameObjectShortcutComponents(GameObject go)
    {
        var list = new List<AssetStudio.Object>(7);
        if (go.m_Transform != null) list.Add(go.m_Transform);
        if (go.m_MeshFilter != null) list.Add(go.m_MeshFilter);
        if (go.m_MeshRenderer != null) list.Add(go.m_MeshRenderer);
        if (go.m_SkinnedMeshRenderer != null) list.Add(go.m_SkinnedMeshRenderer);
        if (go.m_SpriteRenderer != null) list.Add(go.m_SpriteRenderer);
        if (go.m_Animator != null) list.Add(go.m_Animator);
        if (go.m_Animation != null) list.Add(go.m_Animation);
        return list;
    }

    private static TypeTreeObject? TryReadObjectTypeTreeTyped(
        AssetStudio.Object target,
        Func<MonoBehaviour, TypeTree?>? monoBehaviourTypeTreeResolver)
    {
        try
        {
            if (target is MonoBehaviour mb)
            {
                var tree = mb.serializedType?.m_Type ?? monoBehaviourTypeTreeResolver?.Invoke(mb);
                return tree != null ? mb.ToTypeTyped(tree) : null;
            }

            if (target.serializedType?.m_Type != null)
            {
                return target.ToTypeTyped();
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static void AppendTypedObjectNodes(
        TypeTreeObject fields,
        string parentPath,
        int depth,
        List<StructuredInspectorNode> targetList,
        BuildState state)
    {
        var processed = 0;
        foreach (var entry in fields)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (!state.TryConsumeNodeBudget())
            {
                state.MarkNodeBudgetExceeded();
                var remaining = fields.Count - processed;
                targetList.Add(CreateTruncationNoticeNode(
                    $"... ({remaining.ToString(CultureInfo.InvariantCulture)} more fields truncated due to node budget)"));
                break;
            }

            var key = entry.Key ?? string.Empty;
            var childPath = CombineFieldPath(parentPath, key);
            targetList.Add(BuildNodeFromTypedValue(key, entry.Value, childPath, depth, state));
            processed++;
        }
    }

    private static StructuredInspectorNode BuildNodeFromTypedValue(
        string displayName,
        TypeTreeValue value,
        string canonicalPath,
        int depth,
        BuildState state)
    {
        state.CancellationToken.ThrowIfCancellationRequested();

        if (value.TryGetRawObject(out var rawObj))
        {
            return BuildNodeFromValue(displayName, rawObj, canonicalPath, depth, state);
        }

        return value switch
        {
            null => new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "null",
                ValueText = "null",
                TypedRawValue = default
            },
            bool b => CreateTypedScalarNode(displayName, canonicalPath, "bool", b ? "true" : "false", value),
            byte u8 => CreateTypedScalarNode(displayName, canonicalPath, "byte", u8.ToString(CultureInfo.InvariantCulture), value),
            sbyte s8 => CreateTypedScalarNode(displayName, canonicalPath, "sbyte", s8.ToString(CultureInfo.InvariantCulture), value),
            short s16 => CreateTypedScalarNode(displayName, canonicalPath, "short", s16.ToString(CultureInfo.InvariantCulture), value),
            ushort u16 => CreateTypedScalarNode(displayName, canonicalPath, "ushort", u16.ToString(CultureInfo.InvariantCulture), value),
            int s32 => CreateTypedScalarNode(displayName, canonicalPath, "int", s32.ToString(CultureInfo.InvariantCulture), value),
            uint u32 => CreateTypedScalarNode(displayName, canonicalPath, "uint", u32.ToString(CultureInfo.InvariantCulture), value),
            long s64 => CreateTypedScalarNode(displayName, canonicalPath, "long", s64.ToString(CultureInfo.InvariantCulture), value),
            ulong u64 => CreateTypedScalarNode(displayName, canonicalPath, "ulong", u64.ToString(CultureInfo.InvariantCulture), value),
            float f => CreateTypedScalarNode(displayName, canonicalPath, "float", f.ToString("G7", CultureInfo.InvariantCulture), value),
            double d => CreateTypedScalarNode(displayName, canonicalPath, "double", d.ToString("G15", CultureInfo.InvariantCulture), value),
            char c => CreateTypedScalarNode(displayName, canonicalPath, "char", $"'{c}'", value),
            string str => BuildStringNodeTyped(displayName, str, canonicalPath, state),
            byte[] bytes => BuildByteArrayNodeTyped(displayName, bytes, canonicalPath),
            TypeTreeObject obj => BuildObjectNodeTyped(displayName, obj, canonicalPath, depth, state),
            List<TypeTreeValue> list => BuildListNodeTyped(displayName, list, canonicalPath, depth, state),
            List<KeyValuePair<TypeTreeValue, TypeTreeValue>> pairs => BuildPairListNodeTyped(displayName, pairs, canonicalPath, depth, state),
            TypeTreeZeroByteCollection zero => BuildEnumerableNodeFromObject(displayName, zero, zero.Count, canonicalPath, depth, state),
            IList typedArray => BuildTypedArrayNode(displayName, typedArray, canonicalPath, depth, state)
        };
    }

    private static StructuredInspectorNode CreateTypedScalarNode(
        string displayName,
        string canonicalPath,
        string typeName,
        string valueText,
        TypeTreeValue rawValue)
    {
        return new StructuredInspectorNode
        {
            DisplayName = displayName,
            CanonicalFieldPath = canonicalPath,
            TypeName = typeName,
            ValueText = valueText,
            TypedRawValue = rawValue
        };
    }

    private static StructuredInspectorNode BuildStringNodeTyped(
        string displayName,
        string str,
        string canonicalPath,
        BuildState state)
    {
        var safeValue = str.Length > state.Options.MaxValueStringLength
            ? str.Substring(0, state.Options.MaxValueStringLength) + $"... ({str.Length.ToString("N0", CultureInfo.InvariantCulture)} chars)"
            : str;
        return new StructuredInspectorNode
        {
            DisplayName = displayName,
            CanonicalFieldPath = canonicalPath,
            TypeName = "string",
            ValueText = $"\"{safeValue}\"",
            TypedRawValue = new TypeTreeValue(safeValue)
        };
    }

    private static StructuredInspectorNode BuildByteArrayNodeTyped(
        string displayName,
        byte[] bytes,
        string canonicalPath)
    {
        var preview = FormatByteArrayPreview(bytes);
        return new StructuredInspectorNode
        {
            DisplayName = displayName,
            CanonicalFieldPath = canonicalPath,
            TypeName = "byte[]",
            ValueText = preview,
            TypedRawValue = new TypeTreeValue(preview)
        };
    }

    private static StructuredInspectorNode BuildObjectNodeTyped(
        string displayName,
        TypeTreeObject obj,
        string canonicalPath,
        int depth,
        BuildState state)
    {
        if (MonoBehaviourTreeBuilder.TryReadPPtr(obj, out var fileId, out var pathId))
        {
            return BuildPPtrNode(displayName, canonicalPath, fileId, pathId, ClassIDType.UnknownType, state);
        }

        if (!state.ActiveContainers.Add(obj))
        {
            state.MarkCycleDetected();
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Object",
                ValueText = "{circular reference}",
                IsTruncationNotice = true
            };
        }

        try
        {
            if (depth >= state.Options.MaxDepth)
            {
                state.MarkDepthCapped();
                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Object",
                    ValueText = $"{{{obj.Count.ToString(CultureInfo.InvariantCulture)} fields - max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached}}",
                    Children = new[]
                    {
                        CreateTruncationNoticeNode($"... (max depth {state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)} reached)")
                    }
                };
            }

            List<StructuredInspectorNode> children = [with(capacity: Math.Min(obj.Count, 64))];
            var processed = 0;
            foreach (var entry in obj)
            {
                state.CancellationToken.ThrowIfCancellationRequested();
                if (!state.TryConsumeNodeBudget())
                {
                    state.MarkNodeBudgetExceeded();
                    var remaining = obj.Count - processed;
                    children.Add(CreateTruncationNoticeNode(
                        $"... ({remaining.ToString(CultureInfo.InvariantCulture)} more fields truncated due to node budget)"));
                    break;
                }

                var childKey = entry.Key ?? string.Empty;
                var childPath = CombineFieldPath(canonicalPath, childKey);
                children.Add(BuildNodeFromTypedValue(childKey, entry.Value, childPath, depth + 1, state));
                processed++;
            }

            var summary = TryFormatCompactStructSummary(obj)
                ?? $"{{{obj.Count.ToString(CultureInfo.InvariantCulture)} {(obj.Count == 1 ? "field" : "fields")}}}";

            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = InferStructTypeName(obj),
                ValueText = summary,
                Children = children
            };
        }
        finally
        {
            state.ActiveContainers.Remove(obj);
        }
    }

    private static StructuredInspectorNode BuildListNodeTyped(
        string displayName,
        List<TypeTreeValue> list,
        string canonicalPath,
        int depth,
        BuildState state)
    {
        if (!state.ActiveContainers.Add(list))
        {
            state.MarkCycleDetected();
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Array",
                ValueText = "[circular reference]",
                IsArrayContainer = true,
                IsTruncationNotice = true
            };
        }

        try
        {
            var count = list.Count;
            if (depth >= state.Options.MaxDepth)
            {
                state.MarkDepthCapped();
                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Array",
                    ValueText = $"[{count.ToString(CultureInfo.InvariantCulture)} items - max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached]",
                    IsArrayContainer = true,
                    Children = new[]
                    {
                        CreateTruncationNoticeNode($"... (max depth {state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)} reached)")
                    }
                };
            }

            List<StructuredInspectorNode> children = [with(capacity: Math.Min(count, Math.Min(state.Options.MaxArrayElements, 256)))];
            for (var index = 0; index < count; index++)
            {
                state.CancellationToken.ThrowIfCancellationRequested();

                if (index >= state.Options.MaxArrayElements)
                {
                    state.MarkArrayCapped();
                    var msg = $"... ({(count - index).ToString(CultureInfo.InvariantCulture)} more items truncated)";
                    children.Add(CreateTruncationNoticeNode(msg));
                    break;
                }

                if (!state.TryConsumeNodeBudget())
                {
                    state.MarkNodeBudgetExceeded();
                    children.Add(CreateTruncationNoticeNode("... (remaining array items truncated due to node budget)"));
                    break;
                }

                var indexLabel = $"[{index.ToString(CultureInfo.InvariantCulture)}]";
                var childPath = string.IsNullOrEmpty(canonicalPath) ? indexLabel : $"{canonicalPath}{indexLabel}";
                children.Add(BuildNodeFromTypedValue(indexLabel, list[index], childPath, depth + 1, state));
            }

            var countDisplay = count.ToString(CultureInfo.InvariantCulture);
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Array",
                ValueText = $"[{countDisplay} {(countDisplay == "1" ? "item" : "items")}]",
                IsArrayContainer = true,
                Children = children
            };
        }
        finally
        {
            state.ActiveContainers.Remove(list);
        }
    }

    private static StructuredInspectorNode BuildPairListNodeTyped(
        string displayName,
        List<KeyValuePair<TypeTreeValue, TypeTreeValue>> pairs,
        string canonicalPath,
        int depth,
        BuildState state)
    {
        if (!state.ActiveContainers.Add(pairs))
        {
            state.MarkCycleDetected();
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Array",
                ValueText = "[circular reference]",
                IsArrayContainer = true,
                IsTruncationNotice = true
            };
        }

        try
        {
            var count = pairs.Count;
            if (depth >= state.Options.MaxDepth)
            {
                state.MarkDepthCapped();
                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Array",
                    ValueText = $"[{count.ToString(CultureInfo.InvariantCulture)} items - max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached]",
                    IsArrayContainer = true,
                    Children = new[]
                    {
                        CreateTruncationNoticeNode($"... (max depth {state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)} reached)")
                    }
                };
            }

            List<StructuredInspectorNode> children = [with(capacity: Math.Min(count, Math.Min(state.Options.MaxArrayElements, 256)))];
            for (var index = 0; index < count; index++)
            {
                state.CancellationToken.ThrowIfCancellationRequested();

                if (index >= state.Options.MaxArrayElements)
                {
                    state.MarkArrayCapped();
                    var msg = $"... ({(count - index).ToString(CultureInfo.InvariantCulture)} more items truncated)";
                    children.Add(CreateTruncationNoticeNode(msg));
                    break;
                }

                if (!state.TryConsumeNodeBudget())
                {
                    state.MarkNodeBudgetExceeded();
                    children.Add(CreateTruncationNoticeNode("... (remaining array items truncated due to node budget)"));
                    break;
                }

                var indexLabel = $"[{index.ToString(CultureInfo.InvariantCulture)}]";
                var childPath = string.IsNullOrEmpty(canonicalPath) ? indexLabel : $"{canonicalPath}{indexLabel}";
                children.Add(BuildPairNodeTyped(indexLabel, pairs[index], childPath, depth + 1, state));
            }

            var countDisplay = count.ToString(CultureInfo.InvariantCulture);
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Array",
                ValueText = $"[{countDisplay} {(countDisplay == "1" ? "item" : "items")}]",
                IsArrayContainer = true,
                Children = children
            };
        }
        finally
        {
            state.ActiveContainers.Remove(pairs);
        }
    }

    private static StructuredInspectorNode BuildPairNodeTyped(
        string displayName,
        KeyValuePair<TypeTreeValue, TypeTreeValue> kvp,
        string canonicalPath,
        int depth,
        BuildState state)
    {
        if (depth >= state.Options.MaxDepth)
        {
            state.MarkDepthCapped();
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Pair",
                ValueText = "{pair - max depth reached}"
            };
        }

        List<StructuredInspectorNode> children = [with(capacity: 2)];
        if (state.TryConsumeNodeBudget())
        {
            children.Add(BuildNodeFromTypedValue("Key", kvp.Key, CombineFieldPath(canonicalPath, "Key"), depth + 1, state));
        }
        else
        {
            state.MarkNodeBudgetExceeded();
        }

        if (state.TryConsumeNodeBudget())
        {
            children.Add(BuildNodeFromTypedValue("Value", kvp.Value, CombineFieldPath(canonicalPath, "Value"), depth + 1, state));
        }
        else
        {
            state.MarkNodeBudgetExceeded();
        }

        var pairSummary = children.Count == 2
            ? $"{children[0].ValueText} => {children[1].ValueText}"
            : "{pair}";

        return new StructuredInspectorNode
        {
            DisplayName = displayName,
            CanonicalFieldPath = canonicalPath,
            TypeName = "Pair",
            ValueText = pairSummary,
            Children = children
        };
    }

    private static StructuredInspectorNode BuildTypedArrayNode(
        string displayName,
        IList typedArray,
        string canonicalPath,
        int depth,
        BuildState state)
    {
        if (!state.ActiveContainers.Add(typedArray))
        {
            state.MarkCycleDetected();
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Array",
                ValueText = "[circular reference]",
                IsArrayContainer = true,
                IsTruncationNotice = true
            };
        }

        try
        {
            var count = typedArray.Count;
            if (depth >= state.Options.MaxDepth)
            {
                state.MarkDepthCapped();
                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Array",
                    ValueText = $"[{count.ToString(CultureInfo.InvariantCulture)} items - max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached]",
                    IsArrayContainer = true,
                    Children = new[]
                    {
                        CreateTruncationNoticeNode($"... (max depth {state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)} reached)")
                    }
                };
            }

            List<StructuredInspectorNode> children = [with(capacity: Math.Min(count, Math.Min(state.Options.MaxArrayElements, 256)))];
            for (var index = 0; index < count; index++)
            {
                state.CancellationToken.ThrowIfCancellationRequested();

                if (index >= state.Options.MaxArrayElements)
                {
                    state.MarkArrayCapped();
                    var msg = $"... ({(count - index).ToString(CultureInfo.InvariantCulture)} more items truncated)";
                    children.Add(CreateTruncationNoticeNode(msg));
                    break;
                }

                if (!state.TryConsumeNodeBudget())
                {
                    state.MarkNodeBudgetExceeded();
                    children.Add(CreateTruncationNoticeNode("... (remaining array items truncated due to node budget)"));
                    break;
                }

                var indexLabel = $"[{index.ToString(CultureInfo.InvariantCulture)}]";
                var childPath = string.IsNullOrEmpty(canonicalPath) ? indexLabel : $"{canonicalPath}{indexLabel}";
                children.Add(typedArray switch
                {
                    int[] arr => CreateTypedScalarNode(indexLabel, childPath, "int", arr[index].ToString(CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    uint[] arr => CreateTypedScalarNode(indexLabel, childPath, "uint", arr[index].ToString(CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    float[] arr => CreateTypedScalarNode(indexLabel, childPath, "float", arr[index].ToString("G7", CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    double[] arr => CreateTypedScalarNode(indexLabel, childPath, "double", arr[index].ToString("G15", CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    short[] arr => CreateTypedScalarNode(indexLabel, childPath, "short", arr[index].ToString(CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    ushort[] arr => CreateTypedScalarNode(indexLabel, childPath, "ushort", arr[index].ToString(CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    long[] arr => CreateTypedScalarNode(indexLabel, childPath, "long", arr[index].ToString(CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    ulong[] arr => CreateTypedScalarNode(indexLabel, childPath, "ulong", arr[index].ToString(CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    sbyte[] arr => CreateTypedScalarNode(indexLabel, childPath, "sbyte", arr[index].ToString(CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    bool[] arr => CreateTypedScalarNode(indexLabel, childPath, "bool", arr[index] ? "true" : "false", new TypeTreeValue(arr[index])),
                    char[] arr => CreateTypedScalarNode(indexLabel, childPath, "char", $"'{arr[index]}'", new TypeTreeValue(arr[index])),
                    Collection<byte> arr => CreateTypedScalarNode(indexLabel, childPath, "byte", arr[index].ToString(CultureInfo.InvariantCulture), new TypeTreeValue(arr[index])),
                    _ => BuildNodeFromValue(indexLabel, typedArray[index], childPath, depth + 1, state)
                });
            }

            var countDisplay = count.ToString(CultureInfo.InvariantCulture);
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Array",
                ValueText = $"[{countDisplay} {(countDisplay == "1" ? "item" : "items")}]",
                IsArrayContainer = true,
                Children = children
            };
        }
        finally
        {
            state.ActiveContainers.Remove(typedArray);
        }
    }

    private static StructuredInspectorNode BuildEnumerableNodeFromObject(
        string displayName,
        IEnumerable enumerable,
        int? knownCount,
        string canonicalPath,
        int depth,
        BuildState state)
    {
        if (!state.ActiveContainers.Add(enumerable))
        {
            state.MarkCycleDetected();
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Array",
                ValueText = "[circular reference]",
                IsArrayContainer = true,
                IsTruncationNotice = true
            };
        }

        try
        {
            if (depth >= state.Options.MaxDepth)
            {
                state.MarkDepthCapped();
                var depthLabel = knownCount.HasValue
                    ? $"[{knownCount.Value.ToString(CultureInfo.InvariantCulture)} items - max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached]"
                    : $"[... max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached]";
                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Array",
                    ValueText = depthLabel,
                    IsArrayContainer = true,
                    Children = new[]
                    {
                        CreateTruncationNoticeNode($"... (max depth {state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)} reached)")
                    }
                };
            }

            List<StructuredInspectorNode> children = [with(capacity: knownCount.HasValue
                ? Math.Min(knownCount.Value, Math.Min(state.Options.MaxArrayElements, 256))
                : 16)];
            var index = 0;
            var truncatedByCount = false;

            foreach (var elem in enumerable)
            {
                state.CancellationToken.ThrowIfCancellationRequested();

                if (index >= state.Options.MaxArrayElements)
                {
                    truncatedByCount = true;
                    state.MarkArrayCapped();
                    var msg = knownCount.HasValue
                        ? $"... ({(knownCount.Value - index).ToString(CultureInfo.InvariantCulture)} more items truncated)"
                        : $"... (array truncated at {state.Options.MaxArrayElements.ToString(CultureInfo.InvariantCulture)} items)";
                    children.Add(CreateTruncationNoticeNode(msg));
                    break;
                }

                if (!state.TryConsumeNodeBudget())
                {
                    truncatedByCount = true;
                    state.MarkNodeBudgetExceeded();
                    children.Add(CreateTruncationNoticeNode("... (remaining array items truncated due to node budget)"));
                    break;
                }

                var indexLabel = $"[{index.ToString(CultureInfo.InvariantCulture)}]";
                var childPath = string.IsNullOrEmpty(canonicalPath) ? indexLabel : $"{canonicalPath}{indexLabel}";
                children.Add(BuildNodeFromValue(indexLabel, elem, childPath, depth + 1, state));
                index++;
            }

            var countDisplay = knownCount.HasValue
                ? knownCount.Value.ToString(CultureInfo.InvariantCulture)
                : (truncatedByCount ? $"{index.ToString(CultureInfo.InvariantCulture)}+" : index.ToString(CultureInfo.InvariantCulture));

            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Array",
                ValueText = $"[{countDisplay} {(countDisplay == "1" ? "item" : "items")}]",
                IsArrayContainer = true,
                Children = children
            };
        }
        finally
        {
            state.ActiveContainers.Remove(enumerable);
        }
    }

    private static void AppendOrderedDictionaryNodes(
        OrderedDictionary fields,
        string parentPath,
        int depth,
        List<StructuredInspectorNode> targetList,
        BuildState state)
    {
        var processed = 0;
        foreach (DictionaryEntry entry in fields)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (!state.TryConsumeNodeBudget())
            {
                state.MarkNodeBudgetExceeded();
                var remaining = fields.Count - processed;
                targetList.Add(CreateTruncationNoticeNode(
                    $"... ({remaining.ToString(CultureInfo.InvariantCulture)} more fields truncated due to node budget)"));
                break;
            }

            var key = entry.Key?.ToString() ?? string.Empty;
            var childPath = CombineFieldPath(parentPath, key);
            targetList.Add(BuildNodeFromValue(key, entry.Value, childPath, depth, state));
            processed++;
        }
    }

    private static StructuredInspectorNode BuildNodeFromValue(
        string displayName,
        object? value,
        string canonicalPath,
        int depth,
        BuildState state)
    {
        state.CancellationToken.ThrowIfCancellationRequested();

        if (value == null)
        {
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "null",
                ValueText = "null",
                RawValue = null
            };
        }

        if (value is IDictionary dict)
        {
            if (MonoBehaviourTreeBuilder.TryReadPPtr(dict, out var fileId, out var pathId))
            {
                return BuildPPtrNode(displayName, canonicalPath, fileId, pathId, ClassIDType.UnknownType, state);
            }

            if (!state.ActiveContainers.Add(dict))
            {
                state.MarkCycleDetected();
                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Object",
                    ValueText = "{circular reference}",
                    IsTruncationNotice = true
                };
            }

            try
            {
                if (depth >= state.Options.MaxDepth)
                {
                    state.MarkDepthCapped();
                    return new StructuredInspectorNode
                    {
                        DisplayName = displayName,
                        CanonicalFieldPath = canonicalPath,
                        TypeName = "Object",
                        ValueText = $"{{{dict.Count.ToString(CultureInfo.InvariantCulture)} fields - max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached}}",
                        Children = new[]
                        {
                            CreateTruncationNoticeNode($"... (max depth {state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)} reached)")
                        }
                    };
                }

                var children = new List<StructuredInspectorNode>(Math.Min(dict.Count, 64));
                var processed = 0;
                foreach (DictionaryEntry entry in dict)
                {
                    state.CancellationToken.ThrowIfCancellationRequested();
                    if (!state.TryConsumeNodeBudget())
                    {
                        state.MarkNodeBudgetExceeded();
                        var remaining = dict.Count - processed;
                        children.Add(CreateTruncationNoticeNode(
                            $"... ({remaining.ToString(CultureInfo.InvariantCulture)} more fields truncated due to node budget)"));
                        break;
                    }

                    var childKey = entry.Key?.ToString() ?? string.Empty;
                    var childPath = CombineFieldPath(canonicalPath, childKey);
                    children.Add(BuildNodeFromValue(childKey, entry.Value, childPath, depth + 1, state));
                    processed++;
                }

                var summary = TryFormatCompactStructSummary(dict)
                    ?? $"{{{dict.Count.ToString(CultureInfo.InvariantCulture)} {(dict.Count == 1 ? "field" : "fields")}}}";

                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = InferStructTypeName(dict),
                    ValueText = summary,
                    Children = children
                };
            }
            finally
            {
                state.ActiveContainers.Remove(dict);
            }
        }

        if (value is KeyValuePair<object, object> kvp)
        {
            if (depth >= state.Options.MaxDepth)
            {
                state.MarkDepthCapped();
                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Pair",
                    ValueText = "{pair - max depth reached}"
                };
            }

            var children = new List<StructuredInspectorNode>(2);
            if (state.TryConsumeNodeBudget())
            {
                children.Add(BuildNodeFromValue("Key", kvp.Key, CombineFieldPath(canonicalPath, "Key"), depth + 1, state));
            }
            else
            {
                state.MarkNodeBudgetExceeded();
            }

            if (state.TryConsumeNodeBudget())
            {
                children.Add(BuildNodeFromValue("Value", kvp.Value, CombineFieldPath(canonicalPath, "Value"), depth + 1, state));
            }
            else
            {
                state.MarkNodeBudgetExceeded();
            }

            var pairSummary = children.Count == 2
                ? $"{children[0].ValueText} => {children[1].ValueText}"
                : "{pair}";

            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "Pair",
                ValueText = pairSummary,
                Children = children
            };
        }

        if (value is byte[] bytes)
        {
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "byte[]",
                ValueText = FormatByteArrayPreview(bytes),
                RawValue = FormatByteArrayPreview(bytes)
            };
        }

        if (value is string str)
        {
            var safeValue = str.Length > state.Options.MaxValueStringLength
                ? str.Substring(0, state.Options.MaxValueStringLength) + $"... ({str.Length.ToString("N0", CultureInfo.InvariantCulture)} chars)"
                : str;
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "string",
                ValueText = $"\"{safeValue}\"",
                RawValue = safeValue
            };
        }

        if (value is IEnumerable enumerable)
        {
            if (!state.ActiveContainers.Add(enumerable))
            {
                state.MarkCycleDetected();
                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Array",
                    ValueText = "[circular reference]",
                    IsArrayContainer = true,
                    IsTruncationNotice = true
                };
            }

            try
            {
                var knownCount = value is ICollection col ? col.Count : (int?)null;
                if (depth >= state.Options.MaxDepth)
                {
                    state.MarkDepthCapped();
                    var depthLabel = knownCount.HasValue
                        ? $"[{knownCount.Value.ToString(CultureInfo.InvariantCulture)} items - max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached]"
                        : $"[... max depth ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)}) reached]";
                    return new StructuredInspectorNode
                    {
                        DisplayName = displayName,
                        CanonicalFieldPath = canonicalPath,
                        TypeName = "Array",
                        ValueText = depthLabel,
                        IsArrayContainer = true,
                        Children = new[]
                        {
                            CreateTruncationNoticeNode($"... (max depth {state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)} reached)")
                        }
                    };
                }

                var children = new List<StructuredInspectorNode>(knownCount.HasValue
                    ? Math.Min(knownCount.Value, Math.Min(state.Options.MaxArrayElements, 256))
                    : 16);
                var index = 0;
                var truncatedByCount = false;

                foreach (var elem in enumerable)
                {
                    state.CancellationToken.ThrowIfCancellationRequested();

                    if (index >= state.Options.MaxArrayElements)
                    {
                        truncatedByCount = true;
                        state.MarkArrayCapped();
                        var msg = knownCount.HasValue
                            ? $"... ({(knownCount.Value - index).ToString(CultureInfo.InvariantCulture)} more items truncated)"
                            : $"... (array truncated at {state.Options.MaxArrayElements.ToString(CultureInfo.InvariantCulture)} items)";
                        children.Add(CreateTruncationNoticeNode(msg));
                        break;
                    }

                    if (!state.TryConsumeNodeBudget())
                    {
                        truncatedByCount = true;
                        state.MarkNodeBudgetExceeded();
                        children.Add(CreateTruncationNoticeNode("... (remaining array items truncated due to node budget)"));
                        break;
                    }

                    var indexLabel = $"[{index.ToString(CultureInfo.InvariantCulture)}]";
                    var childPath = string.IsNullOrEmpty(canonicalPath) ? indexLabel : $"{canonicalPath}{indexLabel}";
                    children.Add(BuildNodeFromValue(indexLabel, elem, childPath, depth + 1, state));
                    index++;
                }

                var countDisplay = knownCount.HasValue
                    ? knownCount.Value.ToString(CultureInfo.InvariantCulture)
                    : (truncatedByCount ? $"{index.ToString(CultureInfo.InvariantCulture)}+" : index.ToString(CultureInfo.InvariantCulture));

                return new StructuredInspectorNode
                {
                    DisplayName = displayName,
                    CanonicalFieldPath = canonicalPath,
                    TypeName = "Array",
                    ValueText = $"[{countDisplay} {(countDisplay == "1" ? "item" : "items")}]",
                    IsArrayContainer = true,
                    Children = children
                };
            }
            finally
            {
                state.ActiveContainers.Remove(enumerable);
            }
        }

        var (typeName, formattedValue) = FormatScalar(value);
        return new StructuredInspectorNode
        {
            DisplayName = displayName,
            CanonicalFieldPath = canonicalPath,
            TypeName = typeName,
            ValueText = formattedValue,
            RawValue = value
        };
    }

    private static StructuredInspectorNode BuildPPtrNode(
        string displayName,
        string canonicalPath,
        int fileId,
        long pathId,
        ClassIDType fallbackType,
        BuildState state)
    {
        state.TotalPPtrCount++;

        if (pathId == 0)
        {
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "PPtr",
                ValueText = "None (null)",
                IsPPtr = true,
                PPtrFileId = fileId,
                PPtrPathId = 0,
                PPtrTargetName = string.Empty,
                PPtrTargetLabel = "None (null)",
                PPtrTargetFileName = string.Empty,
                PPtrTargetUniqueId = string.Empty,
                PPtrTargetType = fallbackType,
                IsPPtrNull = true,
                IsPPtrUnresolved = false
            };
        }

        var resolved = ResolvePPtrTarget(
            state.CurrentSourceFile,
            fileId,
            pathId,
            fallbackType,
            canonicalPath,
            state,
            out var isUnresolved,
            out var externalFileName);

        if (isUnresolved || resolved == null)
        {
            var unresolvedLabel = FormatUnresolvedLabel(fileId, pathId, externalFileName);
            return new StructuredInspectorNode
            {
                DisplayName = displayName,
                CanonicalFieldPath = canonicalPath,
                TypeName = "PPtr",
                ValueText = unresolvedLabel,
                IsPPtr = true,
                PPtrFileId = fileId,
                PPtrPathId = pathId,
                PPtrTargetName = string.Empty,
                PPtrTargetLabel = unresolvedLabel,
                PPtrTargetFileName = externalFileName,
                PPtrTargetUniqueId = string.Empty,
                PPtrTargetType = fallbackType,
                IsPPtrNull = false,
                IsPPtrUnresolved = true
            };
        }

        var targetLabel = FormatPPtrTargetLabel(resolved);
        var fileName = !string.IsNullOrWhiteSpace(resolved.SerializedFileName)
            ? resolved.SerializedFileName
            : externalFileName;
        var identityPart = !string.IsNullOrWhiteSpace(fileName)
            ? $"{fileName}#{pathId.ToString(CultureInfo.InvariantCulture)}"
            : resolved.AssetUniqueId;
        var valueText = !string.IsNullOrWhiteSpace(identityPart)
            ? $"{targetLabel} ({identityPart})"
            : targetLabel;

        return new StructuredInspectorNode
        {
            DisplayName = displayName,
            CanonicalFieldPath = canonicalPath,
            TypeName = "PPtr",
            ValueText = valueText,
            IsPPtr = true,
            PPtrFileId = fileId,
            PPtrPathId = pathId,
            PPtrTargetName = resolved.Name,
            PPtrTargetLabel = targetLabel,
            PPtrTargetFileName = fileName,
            PPtrTargetUniqueId = resolved.AssetUniqueId,
            PPtrTargetType = resolved.AssetType,
            IsPPtrNull = false,
            IsPPtrUnresolved = false
        };
    }

    private static AssetReferenceItem? ResolvePPtrTarget(
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        ClassIDType fallbackType,
        string relation,
        BuildState state,
        out bool isUnresolved,
        out string externalFileName)
    {
        isUnresolved = false;
        externalFileName = ResolveExternalFileName(sourceFile, fileId);

        if (state.PPtrResolver != null)
        {
            try
            {
                var custom = state.PPtrResolver(sourceFile, fileId, pathId, fallbackType, relation);
                if (custom != null)
                {
                    var hasAnyIdentity = !string.IsNullOrWhiteSpace(custom.AssetUniqueId)
                        || !string.IsNullOrWhiteSpace(custom.SerializedFileName)
                        || custom.AssetType != ClassIDType.UnknownType;
                    if (hasAnyIdentity)
                    {
                        return custom;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        var loaded = TryGetLoadedObjectRaw(sourceFile, fileId, pathId);
        if (loaded != null)
        {
            return BuildReferenceFromObject(loaded, relation);
        }

        var uniqueId = string.Empty;
        var resolvedFileName = externalFileName;
        if (sourceFile != null)
        {
            if (fileId == 0)
            {
                resolvedFileName = sourceFile.fileName ?? string.Empty;
                uniqueId = AssetHandle.BuildUniqueID(sourceFile, pathId);
            }
            else if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
            {
                var ext = sourceFile.m_Externals[fileId - 1];
                if (sourceFile.assetsManager != null
                    && sourceFile.assetsManager.TryFindSerializedFile(ext?.fileName, ext?.pathName, out var extFile)
                    && extFile != null)
                {
                    resolvedFileName = extFile.fileName ?? resolvedFileName;
                    uniqueId = AssetHandle.BuildUniqueID(extFile, pathId);
                }
            }
        }

        if (state.ProjectIndex != null)
        {
            AssetHandle? handle = !string.IsNullOrWhiteSpace(uniqueId)
                ? state.ProjectIndex.GetHandle(uniqueId)
                : null;
            if (handle == null && !string.IsNullOrWhiteSpace(resolvedFileName))
            {
                string? extPath = fileId > 0 && sourceFile?.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count
                    ? sourceFile.m_Externals[fileId - 1]?.pathName
                    : null;
                string? ownerPath = sourceFile?.originalPath;
                handle = state.ProjectIndex.GetHandlesForFile(resolvedFileName)
                    .FirstOrDefault(h => h.PathID == pathId
                        && (ownerPath == null || UnityPlayerScope.MatchesReference(ownerPath, extPath, h.OriginalPath)));
            }

            if (handle != null)
            {
                return new AssetReferenceItem
                {
                    AssetUniqueId = handle.UniqueID,
                    Name = !string.IsNullOrWhiteSpace(handle.Name)
                        ? handle.Name
                        : $"{AssetItem.GetCachedTypeString(handle.Type)} ({handle.PathID.ToString(CultureInfo.InvariantCulture)})",
                    AssetType = handle.Type,
                    TypeName = AssetItem.GetCachedTypeString(handle.Type),
                    Relation = relation,
                    PathId = handle.PathID,
                    SerializedFileName = handle.SerializedFileName ?? resolvedFileName,
                    Direction = AssetReferenceDirection.References
                };
            }
        }

        if (fileId == 0 && sourceFile?.ObjectInfoDic != null && sourceFile.ObjectInfoDic.TryGetValue(pathId, out var objInfo))
        {
            var resolvedType = (ClassIDType)objInfo.classID;
            var typeLabel = AssetItem.GetCachedTypeString(resolvedType);
            return new AssetReferenceItem
            {
                AssetUniqueId = uniqueId,
                Name = $"{typeLabel} ({pathId.ToString(CultureInfo.InvariantCulture)})",
                AssetType = resolvedType,
                TypeName = typeLabel,
                Relation = relation,
                PathId = pathId,
                SerializedFileName = resolvedFileName,
                Direction = AssetReferenceDirection.References
            };
        }

        isUnresolved = true;
        return null;
    }

    private static void AppendFallbackGameObjectFields(
        GameObject go,
        List<StructuredInspectorNode> targetList,
        BuildState state)
    {
        TryAddScalarFallback(targetList, string.Empty, "m_Name", go.m_Name ?? string.Empty, state);
        TryAddScalarFallback(targetList, string.Empty, "m_IsActive", go.m_IsActive, state);
        TryAddScalarFallback(targetList, string.Empty, "m_Layer", go.m_Layer, state);
        TryAddScalarFallback(targetList, string.Empty, "m_Tag", go.m_Tag, state);
    }

    private static void AppendFallbackObjectFields(
        AssetStudio.Object obj,
        string parentPath,
        List<StructuredInspectorNode> targetList,
        BuildState state)
    {
        var initialCount = targetList.Count;

        if (obj is Component comp && comp.m_GameObject != null)
        {
            TryAddPPtrFallback(targetList, parentPath, "m_GameObject", comp.m_GameObject.m_FileID, comp.m_GameObject.m_PathID, ClassIDType.GameObject, state);
        }

        if (obj is Behaviour behaviour)
        {
            TryAddScalarFallback(targetList, parentPath, "m_Enabled", behaviour.m_Enabled != 0, state);
        }

        switch (obj)
        {
            case RectTransform rect:
                AppendTransformFallbackFields(rect, parentPath, targetList, state);
                TryAddVector2Fallback(targetList, parentPath, "m_AnchorMin", rect.m_AnchorMin, state);
                TryAddVector2Fallback(targetList, parentPath, "m_AnchorMax", rect.m_AnchorMax, state);
                TryAddVector2Fallback(targetList, parentPath, "m_AnchoredPosition", rect.m_AnchoredPosition, state);
                TryAddVector2Fallback(targetList, parentPath, "m_SizeDelta", rect.m_SizeDelta, state);
                TryAddVector2Fallback(targetList, parentPath, "m_Pivot", rect.m_Pivot, state);
                break;

            case Transform transform:
                AppendTransformFallbackFields(transform, parentPath, targetList, state);
                break;

            case MeshFilter meshFilter:
                if (meshFilter.m_Mesh != null)
                {
                    TryAddPPtrFallback(targetList, parentPath, "m_Mesh", meshFilter.m_Mesh.m_FileID, meshFilter.m_Mesh.m_PathID, ClassIDType.Mesh, state);
                }

                break;

            case SkinnedMeshRenderer smr:
                AppendRendererFallbackFields(smr, parentPath, targetList, state);
                if (smr.m_Mesh != null)
                {
                    TryAddPPtrFallback(targetList, parentPath, "m_Mesh", smr.m_Mesh.m_FileID, smr.m_Mesh.m_PathID, ClassIDType.Mesh, state);
                }

                if (smr.m_RootBone != null)
                {
                    TryAddPPtrFallback(targetList, parentPath, "m_RootBone", smr.m_RootBone.m_FileID, smr.m_RootBone.m_PathID, ClassIDType.Transform, state);
                }

                if (smr.m_Bones != null)
                {
                    TryAddPPtrArrayFallback(targetList, parentPath, "m_Bones", smr.m_Bones, ClassIDType.Transform, state);
                }

                break;

            case Renderer renderer:
                AppendRendererFallbackFields(renderer, parentPath, targetList, state);
                break;

            case Animator animator:
                if (animator.m_Avatar != null)
                {
                    TryAddPPtrFallback(targetList, parentPath, "m_Avatar", animator.m_Avatar.m_FileID, animator.m_Avatar.m_PathID, ClassIDType.Avatar, state);
                }

                if (animator.m_Controller != null)
                {
                    TryAddPPtrFallback(targetList, parentPath, "m_Controller", animator.m_Controller.m_FileID, animator.m_Controller.m_PathID, ClassIDType.RuntimeAnimatorController, state);
                }

                TryAddScalarFallback(targetList, parentPath, "m_HasTransformHierarchy", animator.m_HasTransformHierarchy, state);
                break;

            case Camera camera:
                TryAddScalarFallback(targetList, parentPath, "m_FieldOfView", camera.m_FieldOfView, state);
                TryAddScalarFallback(targetList, parentPath, "m_NearClipPlane", camera.m_NearClipPlane, state);
                TryAddScalarFallback(targetList, parentPath, "m_FarClipPlane", camera.m_FarClipPlane, state);
                TryAddScalarFallback(targetList, parentPath, "m_Orthographic", camera.m_Orthographic, state);
                TryAddScalarFallback(targetList, parentPath, "m_OrthographicSize", camera.m_OrthographicSize, state);
                TryAddScalarFallback(targetList, parentPath, "m_Depth", camera.m_Depth, state);
                break;

            case Light light:
                TryAddScalarFallback(targetList, parentPath, "m_Type", light.m_Type, state);
                TryAddColorFallback(targetList, parentPath, "m_Color", light.m_Color, state);
                TryAddScalarFallback(targetList, parentPath, "m_Intensity", light.m_Intensity, state);
                TryAddScalarFallback(targetList, parentPath, "m_Range", light.m_Range, state);
                TryAddScalarFallback(targetList, parentPath, "m_SpotAngle", light.m_SpotAngle, state);
                break;

            case MonoBehaviour monoBehaviour:
                if (monoBehaviour.m_Script != null)
                {
                    TryAddPPtrFallback(targetList, parentPath, "m_Script", monoBehaviour.m_Script.m_FileID, monoBehaviour.m_Script.m_PathID, ClassIDType.MonoScript, state);
                }

                TryAddScalarFallback(targetList, parentPath, "m_Name", monoBehaviour.m_Name ?? string.Empty, state);
                break;

            case MonoScript monoScript:
                TryAddScalarFallback(targetList, parentPath, "m_Name", monoScript.m_Name ?? string.Empty, state);
                TryAddScalarFallback(targetList, parentPath, "m_ClassName", monoScript.m_ClassName ?? string.Empty, state);
                TryAddScalarFallback(targetList, parentPath, "m_Namespace", monoScript.m_Namespace ?? string.Empty, state);
                TryAddScalarFallback(targetList, parentPath, "m_AssemblyName", monoScript.m_AssemblyName ?? string.Empty, state);
                break;

            case Material material:
                TryAddScalarFallback(targetList, parentPath, "m_Name", material.m_Name ?? string.Empty, state);
                if (material.m_Shader != null)
                {
                    TryAddPPtrFallback(targetList, parentPath, "m_Shader", material.m_Shader.m_FileID, material.m_Shader.m_PathID, ClassIDType.Shader, state);
                }

                if (material.m_Parent != null)
                {
                    TryAddPPtrFallback(targetList, parentPath, "m_Parent", material.m_Parent.m_FileID, material.m_Parent.m_PathID, ClassIDType.Material, state);
                }

                TryAddScalarFallback(targetList, parentPath, "m_CustomRenderQueue", material.m_CustomRenderQueue, state);
                TryAddScalarFallback(targetList, parentPath, "m_EnableInstancingVariants", material.m_EnableInstancingVariants, state);
                TryAddScalarFallback(targetList, parentPath, "m_DoubleSidedGI", material.m_DoubleSidedGI, state);
                break;

            case Texture2D tex:
                TryAddScalarFallback(targetList, parentPath, "m_Name", tex.m_Name ?? string.Empty, state);
                TryAddScalarFallback(targetList, parentPath, "m_Width", tex.m_Width, state);
                TryAddScalarFallback(targetList, parentPath, "m_Height", tex.m_Height, state);
                TryAddScalarFallback(targetList, parentPath, "m_TextureFormat", tex.m_TextureFormat, state);
                TryAddScalarFallback(targetList, parentPath, "m_MipCount", tex.m_MipCount, state);
                TryAddScalarFallback(targetList, parentPath, "m_IsReadable", tex.m_IsReadable, state);
                break;

            case AudioClip clip:
                TryAddScalarFallback(targetList, parentPath, "m_Name", clip.m_Name ?? string.Empty, state);
                TryAddScalarFallback(targetList, parentPath, "m_Channels", clip.m_Channels, state);
                TryAddScalarFallback(targetList, parentPath, "m_Frequency", clip.m_Frequency, state);
                TryAddScalarFallback(targetList, parentPath, "m_BitsPerSample", clip.m_BitsPerSample, state);
                TryAddScalarFallback(targetList, parentPath, "m_Length", clip.m_Length, state);
                TryAddScalarFallback(targetList, parentPath, "m_Type", clip.m_Type, state);
                break;

            case TextAsset textAsset:
                TryAddScalarFallback(targetList, parentPath, "m_Name", textAsset.m_Name ?? string.Empty, state);
                if (textAsset.m_Script != null)
                {
                    if (state.TryConsumeNodeBudget())
                    {
                        var path = CombineFieldPath(parentPath, "m_Script");
                        targetList.Add(BuildNodeFromValue("m_Script", textAsset.m_Script, path, depth: 1, state));
                    }
                    else
                    {
                        state.MarkNodeBudgetExceeded();
                    }
                }

                break;

            case ComputeShader computeShader:
                AppendComputeShaderFallbackFields(computeShader, parentPath, targetList, state);
                break;

            case AssetStudio.Object computeObj when computeObj.type == ClassIDType.ComputeShader:
                AppendComputeShaderFallbackFields(computeObj, parentPath, targetList, state);
                break;

            case NamedObject namedObject:
                TryAddScalarFallback(targetList, parentPath, "m_Name", namedObject.m_Name ?? string.Empty, state);
                break;
        }

        // If no typed subclass fields were emitted, expose truthful base AssetStudio.Object header metadata only.
        if (targetList.Count == initialCount)
        {
            TryAddScalarFallback(targetList, parentPath, "m_PathID", obj.m_PathID, state);
            TryAddScalarFallback(targetList, parentPath, "type", AssetItem.GetCachedTypeString(obj.type), state);
            TryAddScalarFallback(targetList, parentPath, "byteSize", obj.byteSize, state);
            TryAddScalarFallback(targetList, parentPath, "platform", obj.platform, state);
        }
    }

    private static void AppendComputeShaderInspectionSummaryNode(
        AssetStudio.Object obj,
        string parentPath,
        List<StructuredInspectorNode> targetList,
        BuildState state)
    {
        state.CancellationToken.ThrowIfCancellationRequested();
        var report = ComputeShaderInspector.TryInspect(obj);
        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, "ComputeShaderInspection");
        var children = new List<StructuredInspectorNode>();
        PopulateComputeShaderReportNodes(report, path, children, state, includeName: false);

        string summaryValue = report.Success
            ? (report.IsIncludeOnly
                ? "Include-Only (0 variants)"
                : $"{report.Variants.Count.ToString(CultureInfo.InvariantCulture)} platform(s), {report.TotalUniqueVariantCount.ToString(CultureInfo.InvariantCulture)} variant(s)")
            : $"Parse error ({report.Diagnostics.Count.ToString(CultureInfo.InvariantCulture)} diagnostic(s))";

        targetList.Add(new StructuredInspectorNode
        {
            DisplayName = "ComputeShaderInspection",
            CanonicalFieldPath = path,
            TypeName = "ComputeShaderInspectionReport",
            ValueText = summaryValue,
            Children = children
        });
    }

    private static void AppendComputeShaderFallbackFields(
        AssetStudio.Object obj,
        string parentPath,
        List<StructuredInspectorNode> targetList,
        BuildState state)
    {
        state.CancellationToken.ThrowIfCancellationRequested();
        var report = ComputeShaderInspector.TryInspect(obj);
        PopulateComputeShaderReportNodes(report, parentPath, targetList, state, includeName: true);
    }

    private static void PopulateComputeShaderReportNodes(
        ComputeShaderInspectionReport report,
        string parentPath,
        List<StructuredInspectorNode> targetList,
        BuildState state,
        bool includeName)
    {
        if (includeName)
        {
            TryAddScalarFallback(targetList, parentPath, "m_Name", report.Name, state);
        }

        TryAddScalarFallback(targetList, parentPath, "success", report.Success, state);
        if (report.UnityVersion.Length > 0)
        {
            TryAddScalarFallback(targetList, parentPath, "unityVersion", string.Join(".", report.UnityVersion), state);
        }
        if (report.EffectiveUnityVersion.Length > 0)
        {
            TryAddScalarFallback(targetList, parentPath, "effectiveUnityVersion", string.Join(".", report.EffectiveUnityVersion), state);
        }
        TryAddScalarFallback(targetList, parentPath, "isIncludeOnly", report.IsIncludeOnly, state);
        TryAddScalarFallback(targetList, parentPath, "parsedWithTypeTreeFallback", report.ParsedWithTypeTreeFallback, state);
        TryAddScalarFallback(targetList, parentPath, "totalPayloadBytes", report.TotalPayloadBytes, state);
        TryAddScalarFallback(targetList, parentPath, "bytesConsumed", report.BytesConsumed, state);
        TryAddScalarFallback(targetList, parentPath, "trailingBytes", report.TrailingBytes, state);
        TryAddScalarFallback(targetList, parentPath, "variantCount", report.Variants.Count, state);
        TryAddScalarFallback(targetList, parentPath, "totalKernelParentCount", report.TotalKernelParentCount, state);
        TryAddScalarFallback(targetList, parentPath, "totalUniqueVariantCount", report.TotalUniqueVariantCount, state);

        // Variants array
        TryAddComputeShaderContainerArray(
            targetList,
            parentPath,
            "variants",
            report.Variants,
            state,
            static (variant, variantPath, variantChildren, buildState) =>
            {
                string rendererName = ComputeShaderInspector.GetRendererDisplayName(variant.TargetRenderer);
                TryAddScalarFallback(variantChildren, variantPath, "targetRenderer", rendererName, buildState);
                TryAddScalarFallback(variantChildren, variantPath, "rawTargetRenderer", variant.RawTargetRenderer, buildState);
                TryAddScalarFallback(variantChildren, variantPath, "targetLevel", variant.TargetLevel, buildState);
                TryAddScalarFallback(variantChildren, variantPath, "resourcesResolved", variant.ResourcesResolved, buildState);

                TryAddComputeShaderContainerArray(
                    variantChildren,
                    variantPath,
                    "constantBuffers",
                    variant.ConstantBuffers,
                    buildState,
                    static (cb, cbPath, cbChildren, s) =>
                    {
                        TryAddScalarFallback(cbChildren, cbPath, "variantBufferIndex", cb.VariantBufferIndex, s);
                        TryAddScalarFallback(cbChildren, cbPath, "name", cb.Name, s);
                        TryAddScalarFallback(cbChildren, cbPath, "byteSize", cb.ByteSize, s);
                        TryAddComputeShaderContainerArray(
                            cbChildren,
                            cbPath,
                            "params",
                            cb.Params,
                            s,
                            static (prm, prmPath, prmChildren, ps) =>
                            {
                                TryAddScalarFallback(prmChildren, prmPath, "name", prm.Name, ps);
                                TryAddScalarFallback(prmChildren, prmPath, "type", prm.Type.ToString(), ps);
                                TryAddScalarFallback(prmChildren, prmPath, "offset", prm.Offset, ps);
                                TryAddScalarFallback(prmChildren, prmPath, "arraySize", prm.ArraySize, ps);
                                TryAddScalarFallback(prmChildren, prmPath, "rowCount", prm.RowCount, ps);
                                TryAddScalarFallback(prmChildren, prmPath, "colCount", prm.ColCount, ps);
                                return $"{prm.Name} ({prm.Type}, offset {prm.Offset.ToString(CultureInfo.InvariantCulture)})";
                            });
                        return $"{cb.Name} ({cb.ByteSize.ToString(CultureInfo.InvariantCulture)} B, {cb.Params.Count.ToString(CultureInfo.InvariantCulture)} params)";
                    });

                TryAddComputeShaderContainerArray(
                    variantChildren,
                    variantPath,
                    "kernels",
                    variant.KernelParents,
                    buildState,
                    static (parent, pPath, pChildren, s) =>
                    {
                        TryAddScalarFallback(pChildren, pPath, "name", parent.Name, s);
                        if (parent.GlobalKeywords.Count > 0)
                        {
                            TryAddScalarFallback(pChildren, pPath, "globalKeywords", string.Join(", ", parent.GlobalKeywords), s);
                        }
                        if (parent.LocalKeywords.Count > 0)
                        {
                            TryAddScalarFallback(pChildren, pPath, "localKeywords", string.Join(", ", parent.LocalKeywords), s);
                        }
                        if (parent.DynamicKeywords.Count > 0)
                        {
                            TryAddScalarFallback(pChildren, pPath, "dynamicKeywords", string.Join(", ", parent.DynamicKeywords), s);
                        }
                        if (parent.ValidKeywords.Count > 0)
                        {
                            TryAddScalarFallback(pChildren, pPath, "validKeywords", string.Join(", ", parent.ValidKeywords), s);
                        }
                        if (parent.InvalidKeywords.Count > 0)
                        {
                            TryAddScalarFallback(pChildren, pPath, "invalidKeywords", string.Join(", ", parent.InvalidKeywords), s);
                        }
                        TryAddScalarFallback(pChildren, pPath, "variantAliasCount", parent.VariantAliases.Count, s);

                        TryAddComputeShaderContainerArray(
                            pChildren,
                            pPath,
                            "uniqueVariants",
                            parent.UniqueVariants,
                            s,
                            static (uv, uvPath, uvChildren, uvs) =>
                            {
                                string numthreads = string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"[numthreads({uv.ThreadGroupSizeX}, {uv.ThreadGroupSizeY}, {uv.ThreadGroupSizeZ})]");
                                TryAddScalarFallback(uvChildren, uvPath, "uniqueVariantIndex", uv.UniqueVariantIndex, uvs);
                                if (!string.IsNullOrEmpty(uv.CacheKey))
                                {
                                    TryAddScalarFallback(uvChildren, uvPath, "cacheKey", uv.CacheKey, uvs);
                                }
                                if (uv.Keywords.Count > 0)
                                {
                                    TryAddScalarFallback(uvChildren, uvPath, "keywords", string.Join(" ", uv.Keywords), uvs);
                                }
                                TryAddScalarFallback(uvChildren, uvPath, "numthreads", numthreads, uvs);
                                TryAddScalarFallback(uvChildren, uvPath, "requirements", string.Create(CultureInfo.InvariantCulture, $"0x{uv.Requirements:X}"), uvs);
                                TryAddScalarFallback(uvChildren, uvPath, "bytecodeFormat", uv.BytecodeFormat.ToString(), uvs);
                                TryAddScalarFallback(uvChildren, uvPath, "bytecodeSize", uv.BytecodeSize, uvs);

                                if (!string.IsNullOrEmpty(uv.BytecodeReflection.ShaderModel))
                                {
                                    TryAddScalarFallback(uvChildren, uvPath, "shaderModel", uv.BytecodeReflection.ShaderModel!, uvs);
                                }
                                if (!string.IsNullOrEmpty(uv.BytecodeReflection.EntryPoint))
                                {
                                    TryAddScalarFallback(uvChildren, uvPath, "entryPoint", uv.BytecodeReflection.EntryPoint!, uvs);
                                }
                                if (!string.IsNullOrEmpty(uv.BytecodeReflection.SourcePathComment))
                                {
                                    TryAddScalarFallback(uvChildren, uvPath, "sourcePathComment", uv.BytecodeReflection.SourcePathComment!, uvs);
                                }
                                if (uv.BytecodeReflection.ContainerChunks.Count > 0)
                                {
                                    TryAddScalarFallback(uvChildren, uvPath, "containerChunks", string.Join(", ", uv.BytecodeReflection.ContainerChunks), uvs);
                                }

                                TryAddComputeShaderResourceArray(uvChildren, uvPath, "constantBuffers", uv.ConstantBuffers, uvs);
                                TryAddComputeShaderResourceArray(uvChildren, uvPath, "textures", uv.Textures, uvs);

                                if (uv.BuiltinSamplers.Count > 0)
                                {
                                    TryAddComputeShaderContainerArray(
                                        uvChildren,
                                        uvPath,
                                        "builtinSamplers",
                                        uv.BuiltinSamplers,
                                        uvs,
                                        static (smp, smpPath, smpChildren, ss) =>
                                        {
                                            TryAddScalarFallback(smpChildren, smpPath, "name", smp.HlslSamplerName, ss);
                                            TryAddScalarFallback(smpChildren, smpPath, "slot", smp.Slot, ss);
                                            TryAddScalarFallback(smpChildren, smpPath, "rawSamplerState", string.Create(CultureInfo.InvariantCulture, $"0x{smp.RawSamplerState:X8}"), ss);
                                            TryAddScalarFallback(smpChildren, smpPath, "isComparison", smp.IsComparison, ss);
                                            return $"{smp.HlslSamplerName} (slot {smp.Slot.ToString(CultureInfo.InvariantCulture)})";
                                        });
                                }

                                TryAddComputeShaderResourceArray(uvChildren, uvPath, "inBuffers", uv.InBuffers, uvs);
                                TryAddComputeShaderResourceArray(uvChildren, uvPath, "outBuffers", uv.OutBuffers, uvs);

                                if (uv.CounterResources.Count > 0)
                                {
                                    TryAddComputeShaderResourceArray(uvChildren, uvPath, "counterResources", uv.CounterResources, uvs);
                                }
                                if (uv.IndirectArgumentBuffers.Count > 0)
                                {
                                    TryAddComputeShaderResourceArray(uvChildren, uvPath, "indirectArgumentBuffers", uv.IndirectArgumentBuffers, uvs);
                                }
                                if (uv.Diagnostics.Count > 0)
                                {
                                    TryAddComputeShaderDiagnosticArray(uvChildren, uvPath, "diagnostics", uv.Diagnostics, uvs);
                                }

                                return $"{numthreads} • {uv.BytecodeFormat} ({uv.BytecodeSize.ToString(CultureInfo.InvariantCulture)} B)";
                            });

                        return $"{parent.Name} ({parent.UniqueVariants.Count.ToString(CultureInfo.InvariantCulture)} variant(s))";
                    });

                return $"{rendererName} (level {variant.TargetLevel.ToString(CultureInfo.InvariantCulture)}, {variant.KernelParents.Count.ToString(CultureInfo.InvariantCulture)} kernel(s))";
            });

        if (report.Diagnostics.Count > 0)
        {
            TryAddComputeShaderDiagnosticArray(targetList, parentPath, "diagnostics", report.Diagnostics, state);
        }
    }

    private static void TryAddComputeShaderResourceArray(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        IReadOnlyList<ComputeShaderResourceReport> resources,
        BuildState state)
    {
        if (resources.Count == 0)
        {
            return;
        }

        TryAddComputeShaderContainerArray(
            targetList,
            parentPath,
            name,
            resources,
            state,
            static (res, resPath, resChildren, s) =>
            {
                TryAddScalarFallback(resChildren, resPath, "name", res.Name, s);
                if (!string.IsNullOrEmpty(res.GeneratedName))
                {
                    TryAddScalarFallback(resChildren, resPath, "generatedName", res.GeneratedName, s);
                }
                TryAddScalarFallback(resChildren, resPath, "slot", res.Slot, s);
                TryAddScalarFallback(
                    resChildren,
                    resPath,
                    "rawBindPoint",
                    res.DecodedBindPoint.IsBitPacked
                        ? string.Create(CultureInfo.InvariantCulture, $"0x{unchecked((uint)res.RawBindPoint):X8}")
                        : res.RawBindPoint.ToString(CultureInfo.InvariantCulture),
                    s);
                TryAddScalarFallback(resChildren, resPath, "inferredKind", res.InferredKind.ToString(), s);
                if (res.SecondaryBindPoint >= 0)
                {
                    TryAddScalarFallback(resChildren, resPath, "secondaryBindPoint", res.SecondaryBindPoint, s);
                }
                if (res.TextureDimension > 0)
                {
                    TryAddScalarFallback(resChildren, resPath, "textureDimension", res.TextureDimension, s);
                }
                if (res.CounterSlot >= 0)
                {
                    TryAddScalarFallback(resChildren, resPath, "counterSlot", res.CounterSlot, s);
                }
                if (!string.IsNullOrEmpty(res.StorageFormat))
                {
                    TryAddScalarFallback(resChildren, resPath, "storageFormat", res.StorageFormat!, s);
                }
                if (res.ConstantBufferLayout != null)
                {
                    TryAddScalarFallback(resChildren, resPath, "constantBufferVariantIndex", res.ConstantBufferVariantIndex, s);
                    TryAddScalarFallback(resChildren, resPath, "byteSize", res.ConstantBufferLayout.ByteSize, s);
                    TryAddScalarFallback(resChildren, resPath, "paramCount", res.ConstantBufferLayout.Params.Count, s);
                }

                return $"{res.Name} (slot {res.Slot.ToString(CultureInfo.InvariantCulture)}, {res.InferredKind})";
            });
    }

    private static void TryAddComputeShaderDiagnosticArray(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        IReadOnlyList<ComputeShaderDiagnostic> diagnostics,
        BuildState state)
    {
        TryAddComputeShaderContainerArray(
            targetList,
            parentPath,
            name,
            diagnostics,
            state,
            static (diag, diagPath, diagChildren, s) =>
            {
                TryAddScalarFallback(diagChildren, diagPath, "severity", diag.Severity.ToString(), s);
                TryAddScalarFallback(diagChildren, diagPath, "code", diag.Code, s);
                TryAddScalarFallback(diagChildren, diagPath, "message", diag.Message, s);
                if (diag.StreamOffset.HasValue)
                {
                    TryAddScalarFallback(diagChildren, diagPath, "streamOffset", diag.StreamOffset.Value, s);
                }
                return $"[{diag.Severity}] {diag.Code}: {diag.Message}";
            });
    }

    private static void TryAddComputeShaderContainerArray<T>(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        IReadOnlyList<T> items,
        BuildState state,
        Func<T, string, List<StructuredInspectorNode>, BuildState, string> populateItem)
    {
        state.CancellationToken.ThrowIfCancellationRequested();
        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, name);
        var children = new List<StructuredInspectorNode>(Math.Min(items.Count, Math.Min(state.Options.MaxArrayElements, 256)));
        for (int i = 0; i < items.Count; i++)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (i >= state.Options.MaxArrayElements)
            {
                state.MarkArrayCapped();
                children.Add(CreateTruncationNoticeNode($"... ({(items.Count - i).ToString(CultureInfo.InvariantCulture)} more items truncated)"));
                break;
            }

            if (!state.TryConsumeNodeBudget())
            {
                state.MarkNodeBudgetExceeded();
                children.Add(CreateTruncationNoticeNode("... (remaining array items truncated due to node budget)"));
                break;
            }

            var idxLabel = $"[{i.ToString(CultureInfo.InvariantCulture)}]";
            var itemPath = $"{path}{idxLabel}";
            var itemChildren = new List<StructuredInspectorNode>();
            var summary = populateItem(items[i], itemPath, itemChildren, state);
            children.Add(new StructuredInspectorNode
            {
                DisplayName = idxLabel,
                CanonicalFieldPath = itemPath,
                TypeName = typeof(T).Name,
                ValueText = summary,
                Children = itemChildren
            });
        }

        targetList.Add(new StructuredInspectorNode
        {
            DisplayName = name,
            CanonicalFieldPath = path,
            TypeName = "Array",
            ValueText = $"[{items.Count.ToString(CultureInfo.InvariantCulture)} {(items.Count == 1 ? "item" : "items")}]",
            IsArrayContainer = true,
            Children = children
        });
    }

    private static void AppendTransformFallbackFields(
        Transform transform,
        string parentPath,
        List<StructuredInspectorNode> targetList,
        BuildState state)
    {
        TryAddQuaternionFallback(targetList, parentPath, "m_LocalRotation", transform.m_LocalRotation, state);
        TryAddVector3Fallback(targetList, parentPath, "m_LocalPosition", transform.m_LocalPosition, state);
        TryAddVector3Fallback(targetList, parentPath, "m_LocalScale", transform.m_LocalScale, state);
        if (transform.m_Father != null)
        {
            TryAddPPtrFallback(targetList, parentPath, "m_Father", transform.m_Father.m_FileID, transform.m_Father.m_PathID, ClassIDType.Transform, state);
        }

        if (transform.m_Children != null)
        {
            TryAddPPtrArrayFallback(targetList, parentPath, "m_Children", transform.m_Children, ClassIDType.Transform, state);
        }
    }

    private static void AppendRendererFallbackFields(
        Renderer renderer,
        string parentPath,
        List<StructuredInspectorNode> targetList,
        BuildState state)
    {
        TryAddScalarFallback(targetList, parentPath, "m_Enabled", renderer.m_Enabled, state);
        TryAddScalarFallback(targetList, parentPath, "m_CastShadows", renderer.m_CastShadows, state);
        TryAddScalarFallback(targetList, parentPath, "m_ReceiveShadows", renderer.m_ReceiveShadows, state);
        if (renderer.m_Materials != null)
        {
            TryAddPPtrArrayFallback(targetList, parentPath, "m_Materials", renderer.m_Materials, ClassIDType.Material, state);
        }

        if (renderer.m_ProbeAnchor != null)
        {
            TryAddPPtrFallback(targetList, parentPath, "m_ProbeAnchor", renderer.m_ProbeAnchor.m_FileID, renderer.m_ProbeAnchor.m_PathID, ClassIDType.Transform, state);
        }
    }

    private static void TryAddScalarFallback(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        object value,
        BuildState state)
    {
        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, name);
        if (value is string str)
        {
            targetList.Add(new StructuredInspectorNode
            {
                DisplayName = name,
                CanonicalFieldPath = path,
                TypeName = "string",
                ValueText = $"\"{str}\"",
                RawValue = str
            });
            return;
        }

        var (typeName, formatted) = FormatScalar(value);
        targetList.Add(new StructuredInspectorNode
        {
            DisplayName = name,
            CanonicalFieldPath = path,
            TypeName = typeName,
            ValueText = formatted,
            RawValue = value
        });
    }

    private static void TryAddPPtrFallback(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        int fileId,
        long pathId,
        ClassIDType expectedType,
        BuildState state)
    {
        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, name);
        targetList.Add(BuildPPtrNode(name, path, fileId, pathId, expectedType, state));
    }

    private static void TryAddPPtrArrayFallback<T>(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        PPtr<T>[]? items,
        ClassIDType expectedType,
        BuildState state) where T : AssetStudio.Object
    {
        if (items == null)
        {
            return;
        }

        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, name);
        var children = new List<StructuredInspectorNode>(Math.Min(items.Length, Math.Min(state.Options.MaxArrayElements, 256)));
        for (var i = 0; i < items.Length; i++)
        {
            if (i >= state.Options.MaxArrayElements)
            {
                state.MarkArrayCapped();
                children.Add(CreateTruncationNoticeNode($"... ({(items.Length - i).ToString(CultureInfo.InvariantCulture)} more items truncated)"));
                break;
            }

            if (!state.TryConsumeNodeBudget())
            {
                state.MarkNodeBudgetExceeded();
                children.Add(CreateTruncationNoticeNode("... (remaining array items truncated due to node budget)"));
                break;
            }

            var item = items[i];
            var idxLabel = $"[{i.ToString(CultureInfo.InvariantCulture)}]";
            var itemPath = $"{path}{idxLabel}";
            children.Add(BuildPPtrNode(idxLabel, itemPath, item?.m_FileID ?? 0, item?.m_PathID ?? 0, expectedType, state));
        }

        targetList.Add(new StructuredInspectorNode
        {
            DisplayName = name,
            CanonicalFieldPath = path,
            TypeName = "Array",
            ValueText = $"[{items.Length.ToString(CultureInfo.InvariantCulture)} {(items.Length == 1 ? "item" : "items")}]",
            IsArrayContainer = true,
            Children = children
        });
    }

    private static void TryAddVector2Fallback(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        Vector2 v,
        BuildState state)
    {
        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, name);
        var children = new List<StructuredInspectorNode>(2);
        TryAddScalarFallback(children, path, "x", v.X, state);
        TryAddScalarFallback(children, path, "y", v.Y, state);

        targetList.Add(new StructuredInspectorNode
        {
            DisplayName = name,
            CanonicalFieldPath = path,
            TypeName = "Vector2",
            ValueText = $"({FormatCompactNumber(v.X)}, {FormatCompactNumber(v.Y)})",
            Children = children
        });
    }

    private static void TryAddVector3Fallback(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        Vector3 v,
        BuildState state)
    {
        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, name);
        var children = new List<StructuredInspectorNode>(3);
        TryAddScalarFallback(children, path, "x", v.X, state);
        TryAddScalarFallback(children, path, "y", v.Y, state);
        TryAddScalarFallback(children, path, "z", v.Z, state);

        targetList.Add(new StructuredInspectorNode
        {
            DisplayName = name,
            CanonicalFieldPath = path,
            TypeName = "Vector3",
            ValueText = $"({FormatCompactNumber(v.X)}, {FormatCompactNumber(v.Y)}, {FormatCompactNumber(v.Z)})",
            Children = children
        });
    }

    private static void TryAddQuaternionFallback(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        Quaternion q,
        BuildState state)
    {
        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, name);
        var children = new List<StructuredInspectorNode>(4);
        TryAddScalarFallback(children, path, "x", q.X, state);
        TryAddScalarFallback(children, path, "y", q.Y, state);
        TryAddScalarFallback(children, path, "z", q.Z, state);
        TryAddScalarFallback(children, path, "w", q.W, state);

        targetList.Add(new StructuredInspectorNode
        {
            DisplayName = name,
            CanonicalFieldPath = path,
            TypeName = "Quaternion",
            ValueText = $"({FormatCompactNumber(q.X)}, {FormatCompactNumber(q.Y)}, {FormatCompactNumber(q.Z)}, {FormatCompactNumber(q.W)})",
            Children = children
        });
    }

    private static void TryAddColorFallback(
        List<StructuredInspectorNode> targetList,
        string parentPath,
        string name,
        Color c,
        BuildState state)
    {
        if (!state.TryConsumeNodeBudget())
        {
            state.MarkNodeBudgetExceeded();
            return;
        }

        var path = CombineFieldPath(parentPath, name);
        var children = new List<StructuredInspectorNode>(4);
        TryAddScalarFallback(children, path, "r", c.R, state);
        TryAddScalarFallback(children, path, "g", c.G, state);
        TryAddScalarFallback(children, path, "b", c.B, state);
        TryAddScalarFallback(children, path, "a", c.A, state);

        targetList.Add(new StructuredInspectorNode
        {
            DisplayName = name,
            CanonicalFieldPath = path,
            TypeName = "Color",
            ValueText = $"RGBA({FormatCompactNumber(c.R)}, {FormatCompactNumber(c.G)}, {FormatCompactNumber(c.B)}, {FormatCompactNumber(c.A)})",
            Children = children
        });
    }

    private static StructuredInspectorNode? FilterNodeRecursive(
        StructuredInspectorNode node,
        string[] tokens,
        bool onlyPPtrs,
        bool onlyEditable,
        ref int matchCount,
        ref int visibleCount,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var matchesDirect = MatchesNode(node, tokens, onlyPPtrs, onlyEditable);
        if (!node.HasChildren)
        {
            if (!matchesDirect)
            {
                return null;
            }

            matchCount++;
            visibleCount++;
            return node;
        }

        List<StructuredInspectorNode>? matchedChildren = null;
        for (var i = 0; i < node.Children.Count; i++)
        {
            var childFiltered = FilterNodeRecursive(
                node.Children[i],
                tokens,
                onlyPPtrs,
                onlyEditable,
                ref matchCount,
                ref visibleCount,
                cancellationToken);
            if (childFiltered != null)
            {
                matchedChildren ??= new List<StructuredInspectorNode>();
                matchedChildren.Add(childFiltered);
            }
        }

        if (matchedChildren != null && matchedChildren.Count > 0)
        {
            if (matchesDirect)
            {
                matchCount++;
            }

            visibleCount++;
            return node.CloneWithChildren(matchedChildren);
        }

        if (matchesDirect)
        {
            matchCount++;
            if (onlyPPtrs || onlyEditable)
            {
                visibleCount++;
                return node.CloneWithChildren(Array.Empty<StructuredInspectorNode>());
            }

            visibleCount += CountNodes(node, cancellationToken);
            return node;
        }

        return null;
    }

    private static bool MatchesNode(StructuredInspectorNode node, string[] tokens, bool onlyPPtrs, bool onlyEditable)
    {
        if (node.IsTruncationNotice)
        {
            return false;
        }

        if (onlyPPtrs && !node.IsPPtr)
        {
            return false;
        }

        if (onlyEditable && !node.IsEditableField)
        {
            return false;
        }

        for (var i = 0; i < tokens.Length; i++)
        {
            if (!MatchesSingleToken(node, tokens[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesSingleToken(StructuredInspectorNode node, string token)
    {
        if ((!string.IsNullOrEmpty(node.DisplayName) && node.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(node.CanonicalFieldPath) && node.CanonicalFieldPath.Contains(token, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(node.TypeName) && node.TypeName.Contains(token, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(node.ValueText) && node.ValueText.Contains(token, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(node.PPtrTargetLabel) && node.PPtrTargetLabel.Contains(token, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(node.PPtrTargetName) && node.PPtrTargetName.Contains(token, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(node.PPtrTargetFileName) && node.PPtrTargetFileName.Contains(token, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(node.PPtrTargetUniqueId) && node.PPtrTargetUniqueId.Contains(token, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (node.IsPPtr && node.PPtrPathId != 0
            && node.PPtrPathId.ToString(CultureInfo.InvariantCulture).Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string[] SplitSearchTokens(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<string>();
        }

        return query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static int CountNodes(IReadOnlyList<StructuredInspectorNode> roots, CancellationToken cancellationToken)
    {
        var total = 0;
        var stack = new Stack<StructuredInspectorNode>(roots.Count);
        for (var i = 0; i < roots.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stack.Push(roots[i]);
            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = stack.Pop();
                if (!current.IsTruncationNotice)
                {
                    total++;
                }

                for (var j = current.Children.Count - 1; j >= 0; j--)
                {
                    stack.Push(current.Children[j]);
                }
            }
        }

        return total;
    }

    private static int CountNodes(StructuredInspectorNode node, CancellationToken cancellationToken)
    {
        var count = 0;
        var stack = new Stack<StructuredInspectorNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = stack.Pop();
            if (!current.IsTruncationNotice)
            {
                count++;
            }

            for (var i = current.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(current.Children[i]);
            }
        }

        return count;
    }

    private static AssetStudio.Object? TryResolveComponentObject(
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        Func<SerializedFile?, int, long, AssetStudio.Object?>? componentObjectResolver)
    {
        var loaded = TryGetLoadedObjectRaw(sourceFile, fileId, pathId);
        if (loaded != null)
        {
            return loaded;
        }

        if (componentObjectResolver != null)
        {
            try
            {
                return componentObjectResolver(sourceFile, fileId, pathId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static AssetStudio.Object? TryGetLoadedObjectRaw(SerializedFile? sourceFile, int fileId, long pathId)
    {
        if (sourceFile == null || pathId == 0)
        {
            return null;
        }

        if (fileId == 0)
        {
            return sourceFile.TryGetObject(pathId, out var localObj) ? localObj : null;
        }

        if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            if (sourceFile.assetsManager != null
                && sourceFile.assetsManager.TryFindSerializedFile(ext?.fileName, ext?.pathName, out var extFile)
                && extFile != null
                && extFile.TryGetObject(pathId, out var extObj))
            {
                return extObj;
            }
        }

        return null;
    }

    private static AssetReferenceItem BuildReferenceFromObject(AssetStudio.Object obj, string relation)
    {
        var uniqueId = obj.assetsFile != null
            ? AssetHandle.BuildUniqueID(obj.assetsFile, obj.m_PathID)
            : string.Empty;
        var name = obj switch
        {
            NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name) => named.m_Name,
            GameObject go when !string.IsNullOrWhiteSpace(go.m_Name) => go.m_Name,
            MonoBehaviour mb when !string.IsNullOrWhiteSpace(mb.m_Name) => mb.m_Name,
            _ => $"{AssetItem.GetCachedTypeString(obj.type)} ({obj.m_PathID.ToString(CultureInfo.InvariantCulture)})"
        };

        return new AssetReferenceItem
        {
            AssetUniqueId = uniqueId,
            Name = name,
            AssetType = obj.type,
            TypeName = AssetItem.GetCachedTypeString(obj.type),
            Relation = relation,
            PathId = obj.m_PathID,
            SerializedFileName = obj.assetsFile?.fileName ?? string.Empty,
            Direction = AssetReferenceDirection.References
        };
    }

    private static string ResolveObjectDisplayName(
        AssetStudio.Object target,
        string? displayNameOverride,
        SerializedFile? sourceFile,
        Func<SerializedFile?, int, long, ClassIDType, string, AssetReferenceItem?>? pptrResolver,
        ProjectIndex? projectIndex)
    {
        if (!string.IsNullOrWhiteSpace(displayNameOverride))
        {
            return displayNameOverride;
        }

        if (target is GameObject go && !string.IsNullOrWhiteSpace(go.m_Name))
        {
            return go.m_Name;
        }

        if (target is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name))
        {
            return named.m_Name;
        }

        if (target is MonoBehaviour mb)
        {
            var scriptName = ResolveMonoScriptName(mb, sourceFile, pptrResolver, projectIndex);
            if (!string.IsNullOrWhiteSpace(mb.m_Name) && !string.IsNullOrWhiteSpace(scriptName)
                && !string.Equals(mb.m_Name, scriptName, StringComparison.OrdinalIgnoreCase))
            {
                return $"{mb.m_Name} ({scriptName})";
            }

            if (!string.IsNullOrWhiteSpace(mb.m_Name))
            {
                return mb.m_Name;
            }

            if (!string.IsNullOrWhiteSpace(scriptName))
            {
                return scriptName;
            }
        }

        return $"{AssetItem.GetCachedTypeString(target.type)} ({target.m_PathID.ToString(CultureInfo.InvariantCulture)})";
    }

    private static string ResolveMonoScriptName(
        MonoBehaviour mb,
        SerializedFile? sourceFile,
        Func<SerializedFile?, int, long, ClassIDType, string, AssetReferenceItem?>? pptrResolver,
        ProjectIndex? projectIndex)
    {
        if (mb.m_Script == null || mb.m_Script.IsNull)
        {
            return string.Empty;
        }

        if (TryGetLoadedObjectRaw(sourceFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID) is MonoScript script)
        {
            if (!string.IsNullOrWhiteSpace(script.m_ClassName))
            {
                return !string.IsNullOrWhiteSpace(script.m_Namespace)
                    ? $"{script.m_Namespace}.{script.m_ClassName}"
                    : script.m_ClassName;
            }

            if (!string.IsNullOrWhiteSpace(script.m_Name))
            {
                return script.m_Name;
            }
        }

        if (pptrResolver != null)
        {
            try
            {
                var resolved = pptrResolver(sourceFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID, ClassIDType.MonoScript, "m_Script");
                if (resolved != null && !string.IsNullOrWhiteSpace(resolved.Name))
                {
                    return resolved.Name;
                }
            }
            catch
            {
            }
        }

        if (projectIndex != null && sourceFile != null)
        {
            var uid = mb.m_Script.m_FileID == 0
                ? AssetHandle.BuildUniqueID(sourceFile, mb.m_Script.m_PathID)
                : string.Empty;
            var handle = !string.IsNullOrWhiteSpace(uid) ? projectIndex.GetHandle(uid) : null;
            if (handle != null && !string.IsNullOrWhiteSpace(handle.Name))
            {
                return handle.Name;
            }
        }

        return string.Empty;
    }

    private static string ResolveUnityVersion(AssetStudio.Object target, SerializedFile? sourceFile)
    {
        if (sourceFile != null && !string.IsNullOrWhiteSpace(sourceFile.unityVersion) && !sourceFile.IsVersionStripped)
        {
            return sourceFile.unityVersion;
        }

        if (target.version != null && target.version.Length > 0 && target.version.Any(v => v != 0))
        {
            return string.Join(".", target.version.Select(v => v.ToString(CultureInfo.InvariantCulture)));
        }

        return sourceFile?.unityVersion ?? string.Empty;
    }

    private static string ResolveExternalFileName(SerializedFile? sourceFile, int fileId)
    {
        if (sourceFile == null)
        {
            return string.Empty;
        }

        if (fileId == 0)
        {
            return sourceFile.fileName ?? string.Empty;
        }

        if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            var candidate = !string.IsNullOrWhiteSpace(ext?.fileName) ? ext!.fileName : (ext?.pathName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return string.Empty;
            }

            var normalized = candidate.Replace('\\', '/').TrimEnd('/');
            var slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        return string.Empty;
    }

    private static string ComputePayloadSha256(AssetStudio.Object target)
    {
        ArgumentNullException.ThrowIfNull(target);

        // Synthetic metadata-only objects used by callers may not have a raw
        // reader. Keep the provenance field explicitly unavailable in that
        // case instead of inventing a digest.
        if (target.assetsFile == null || target.reader == null)
        {
            return string.Empty;
        }

        try
        {
            return Convert.ToHexString(SHA256.HashData(target.GetRawData()))
                .ToLowerInvariant();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                $"Could not compute the payload SHA-256 for {target.type} PathID {target.m_PathID}.",
                ex);
        }
    }

    private static string ResolveSourceFilePath(SerializedFile? sourceFile)
    {
        if (sourceFile == null)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(sourceFile.originalPath))
        {
            return sourceFile.originalPath.Trim();
        }

        return sourceFile.fullName?.Trim() ?? string.Empty;
    }

    private static string BuildAssetIdentity(string serializedFileName, long pathId)
    {
        if (!string.IsNullOrWhiteSpace(serializedFileName))
        {
            return $"{serializedFileName}#{pathId.ToString(CultureInfo.InvariantCulture)}";
        }

        return pathId != 0 ? $"PathID:{pathId.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
    }

    private static string CombineFieldPath(string parentPath, string childSegment)
    {
        if (string.IsNullOrEmpty(parentPath))
        {
            return childSegment;
        }

        if (string.IsNullOrEmpty(childSegment))
        {
            return parentPath;
        }

        if (childSegment[0] == '[')
        {
            return parentPath + childSegment;
        }

        return $"{parentPath}.{childSegment}";
    }

    private static string FormatPPtrTargetLabel(AssetReferenceItem item)
    {
        var typeLabel = !string.IsNullOrWhiteSpace(item.TypeName)
            ? item.TypeName
            : AssetItem.GetCachedTypeString(item.AssetType);
        var nameLabel = !string.IsNullOrWhiteSpace(item.Name)
            ? item.Name
            : $"PathID {item.PathIdText}";
        return $"[{typeLabel}] {nameLabel}";
    }

    private static string FormatUnresolvedLabel(int fileId, long pathId, string externalFileName)
    {
        if (!string.IsNullOrWhiteSpace(externalFileName))
        {
            return $"Unresolved ({externalFileName}#{pathId.ToString(CultureInfo.InvariantCulture)})";
        }

        return $"Unresolved (FileID={fileId.ToString(CultureInfo.InvariantCulture)}, PathID={pathId.ToString(CultureInfo.InvariantCulture)})";
    }

    private static StructuredInspectorNode CreateTruncationNoticeNode(string message)
    {
        return new StructuredInspectorNode
        {
            DisplayName = "...",
            CanonicalFieldPath = string.Empty,
            TypeName = "truncated",
            ValueText = message,
            IsTruncationNotice = true
        };
    }

    private static string BuildTruncationNotice(BuildState state)
    {
        if (!state.WasTruncated)
        {
            return string.Empty;
        }

        var reasons = new List<string>(3);
        if (state.HitNodeBudget)
        {
            reasons.Add($"node budget ({state.Options.MaxTotalNodes.ToString("N0", CultureInfo.InvariantCulture)})");
        }

        if (state.HitDepthCap)
        {
            reasons.Add($"depth limit ({state.Options.MaxDepth.ToString(CultureInfo.InvariantCulture)})");
        }

        if (state.HitArrayCap)
        {
            reasons.Add($"array cap ({state.Options.MaxArrayElements.ToString("N0", CultureInfo.InvariantCulture)})");
        }

        if (state.HitCycle)
        {
            reasons.Add("circular reference safeguard");
        }

        return reasons.Count > 0
            ? $"Inspection output truncated due to {string.Join(", ", reasons)}."
            : "Inspection output truncated due to safety limits.";
    }

    private static StructuredInspectorBuildOptions NormalizeOptions(StructuredInspectorBuildOptions? options)
    {
        var source = options ?? StructuredInspectorBuildOptions.Default;
        return new StructuredInspectorBuildOptions
        {
            MaxDepth = Math.Max(1, source.MaxDepth),
            MaxTotalNodes = Math.Max(1, source.MaxTotalNodes),
            MaxArrayElements = Math.Max(1, source.MaxArrayElements),
            MaxValueStringLength = Math.Max(64, source.MaxValueStringLength)
        };
    }

    private static string InferStructTypeName(TypeTreeObject obj)
    {
        if (obj.Count == 2 && obj.TryGetValue("x", out var x2) && obj.TryGetValue("y", out var y2)
            && IsNumericValue(x2) && IsNumericValue(y2))
        {
            return "Vector2";
        }

        if (obj.Count == 3 && obj.TryGetValue("x", out var x3) && obj.TryGetValue("y", out var y3) && obj.TryGetValue("z", out var z3)
            && IsNumericValue(x3) && IsNumericValue(y3) && IsNumericValue(z3))
        {
            return "Vector3";
        }

        if (obj.Count == 4 && obj.TryGetValue("x", out var x4) && obj.TryGetValue("y", out var y4) && obj.TryGetValue("z", out var z4) && obj.TryGetValue("w", out var w4)
            && IsNumericValue(x4) && IsNumericValue(y4) && IsNumericValue(z4) && IsNumericValue(w4))
        {
            return "Vector4";
        }

        if (obj.Count == 4 && obj.TryGetValue("r", out var r) && obj.TryGetValue("g", out var g) && obj.TryGetValue("b", out var b) && obj.TryGetValue("a", out var a)
            && IsNumericValue(r) && IsNumericValue(g) && IsNumericValue(b) && IsNumericValue(a))
        {
            return "Color";
        }

        return "Object";
    }

    private static string? TryFormatCompactStructSummary(TypeTreeObject obj)
    {
        if (obj.Count is < 2 or > 4)
        {
            return null;
        }

        if (obj.Count == 2 && obj.TryGetValue("x", out var x2) && obj.TryGetValue("y", out var y2)
            && IsNumericValue(x2) && IsNumericValue(y2))
        {
            return $"({FormatCompactNumber(x2)}, {FormatCompactNumber(y2)})";
        }

        if (obj.Count == 3 && obj.TryGetValue("x", out var x3) && obj.TryGetValue("y", out var y3) && obj.TryGetValue("z", out var z3)
            && IsNumericValue(x3) && IsNumericValue(y3) && IsNumericValue(z3))
        {
            return $"({FormatCompactNumber(x3)}, {FormatCompactNumber(y3)}, {FormatCompactNumber(z3)})";
        }

        if (obj.Count == 4 && obj.TryGetValue("x", out var x4) && obj.TryGetValue("y", out var y4) && obj.TryGetValue("z", out var z4) && obj.TryGetValue("w", out var w4)
            && IsNumericValue(x4) && IsNumericValue(y4) && IsNumericValue(z4) && IsNumericValue(w4))
        {
            return $"({FormatCompactNumber(x4)}, {FormatCompactNumber(y4)}, {FormatCompactNumber(z4)}, {FormatCompactNumber(w4)})";
        }

        if (obj.Count == 4 && obj.TryGetValue("r", out var r) && obj.TryGetValue("g", out var g) && obj.TryGetValue("b", out var b) && obj.TryGetValue("a", out var a)
            && IsNumericValue(r) && IsNumericValue(g) && IsNumericValue(b) && IsNumericValue(a))
        {
            return $"RGBA({FormatCompactNumber(r)}, {FormatCompactNumber(g)}, {FormatCompactNumber(b)}, {FormatCompactNumber(a)})";
        }

        return null;
    }

    private static bool IsNumericValue(TypeTreeValue value)
    {
        if (value.TryGetRawObject(out var raw))
        {
            return IsNumericValue(raw);
        }

        return value.Kind is TypeTreeValueKind.Byte
            or TypeTreeValueKind.SByte
            or TypeTreeValueKind.Int16
            or TypeTreeValueKind.UInt16
            or TypeTreeValueKind.Int32
            or TypeTreeValueKind.UInt32
            or TypeTreeValueKind.Int64
            or TypeTreeValueKind.UInt64
            or TypeTreeValueKind.Single
            or TypeTreeValueKind.Double;
    }

    private static string FormatCompactNumber(TypeTreeValue value)
    {
        if (value.TryGetRawObject(out var raw))
        {
            return FormatCompactNumber(raw);
        }

        return value switch
        {
            float f => f.ToString("0.###", CultureInfo.InvariantCulture),
            double d => d.ToString("0.###", CultureInfo.InvariantCulture),
            byte u8 => u8.ToString(CultureInfo.InvariantCulture),
            sbyte s8 => s8.ToString(CultureInfo.InvariantCulture),
            short s16 => s16.ToString(CultureInfo.InvariantCulture),
            ushort u16 => u16.ToString(CultureInfo.InvariantCulture),
            int s32 => s32.ToString(CultureInfo.InvariantCulture),
            uint u32 => u32.ToString(CultureInfo.InvariantCulture),
            long s64 => s64.ToString(CultureInfo.InvariantCulture),
            ulong u64 => u64.ToString(CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    private static string InferStructTypeName(IDictionary dict)
    {
        if (dict.Count == 2 && dict.Contains("x") && dict.Contains("y")
            && IsNumericValue(dict["x"]) && IsNumericValue(dict["y"]))
        {
            return "Vector2";
        }

        if (dict.Count == 3 && dict.Contains("x") && dict.Contains("y") && dict.Contains("z")
            && IsNumericValue(dict["x"]) && IsNumericValue(dict["y"]) && IsNumericValue(dict["z"]))
        {
            return "Vector3";
        }

        if (dict.Count == 4 && dict.Contains("x") && dict.Contains("y") && dict.Contains("z") && dict.Contains("w")
            && IsNumericValue(dict["x"]) && IsNumericValue(dict["y"]) && IsNumericValue(dict["z"]) && IsNumericValue(dict["w"]))
        {
            return "Vector4";
        }

        if (dict.Count == 4 && dict.Contains("r") && dict.Contains("g") && dict.Contains("b") && dict.Contains("a")
            && IsNumericValue(dict["r"]) && IsNumericValue(dict["g"]) && IsNumericValue(dict["b"]) && IsNumericValue(dict["a"]))
        {
            return "Color";
        }

        return "Object";
    }

    private static string? TryFormatCompactStructSummary(IDictionary dict)
    {
        if (dict.Count is < 2 or > 4)
        {
            return null;
        }

        if (dict.Count == 2 && dict.Contains("x") && dict.Contains("y")
            && IsNumericValue(dict["x"]) && IsNumericValue(dict["y"]))
        {
            return $"({FormatCompactNumber(dict["x"])}, {FormatCompactNumber(dict["y"])})";
        }

        if (dict.Count == 3 && dict.Contains("x") && dict.Contains("y") && dict.Contains("z")
            && IsNumericValue(dict["x"]) && IsNumericValue(dict["y"]) && IsNumericValue(dict["z"]))
        {
            return $"({FormatCompactNumber(dict["x"])}, {FormatCompactNumber(dict["y"])}, {FormatCompactNumber(dict["z"])})";
        }

        if (dict.Count == 4 && dict.Contains("x") && dict.Contains("y") && dict.Contains("z") && dict.Contains("w")
            && IsNumericValue(dict["x"]) && IsNumericValue(dict["y"]) && IsNumericValue(dict["z"]) && IsNumericValue(dict["w"]))
        {
            return $"({FormatCompactNumber(dict["x"])}, {FormatCompactNumber(dict["y"])}, {FormatCompactNumber(dict["z"])}, {FormatCompactNumber(dict["w"])})";
        }

        if (dict.Count == 4 && dict.Contains("r") && dict.Contains("g") && dict.Contains("b") && dict.Contains("a")
            && IsNumericValue(dict["r"]) && IsNumericValue(dict["g"]) && IsNumericValue(dict["b"]) && IsNumericValue(dict["a"]))
        {
            return $"RGBA({FormatCompactNumber(dict["r"])}, {FormatCompactNumber(dict["g"])}, {FormatCompactNumber(dict["b"])}, {FormatCompactNumber(dict["a"])})";
        }

        return null;
    }

    private static bool IsNumericValue(object? value)
    {
        return value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;
    }

    private static string FormatCompactNumber(object? value)
    {
        return value switch
        {
            float f => f.ToString("0.###", CultureInfo.InvariantCulture),
            double d => d.ToString("0.###", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value?.ToString() ?? string.Empty
        };
    }

    private static string FormatByteArrayPreview(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return "byte[0]";
        }

        var previewCount = Math.Min(bytes.Length, MaxByteArrayPreviewBytes);
        var sb = new StringBuilder(32 + previewCount * 3);
        sb.Append("byte[");
        sb.Append(bytes.Length.ToString("N0", CultureInfo.InvariantCulture));
        sb.Append("] ");
        for (var i = 0; i < previewCount; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        }

        if (bytes.Length > previewCount)
        {
            sb.Append(" ...");
        }

        return sb.ToString();
    }

    private static (string TypeName, string ValueText) FormatScalar(object value)
    {
        return value switch
        {
            bool b => ("bool", b ? "true" : "false"),
            byte u8 => ("byte", u8.ToString(CultureInfo.InvariantCulture)),
            sbyte s8 => ("sbyte", s8.ToString(CultureInfo.InvariantCulture)),
            short s16 => ("short", s16.ToString(CultureInfo.InvariantCulture)),
            ushort u16 => ("ushort", u16.ToString(CultureInfo.InvariantCulture)),
            int s32 => ("int", s32.ToString(CultureInfo.InvariantCulture)),
            uint u32 => ("uint", u32.ToString(CultureInfo.InvariantCulture)),
            long s64 => ("long", s64.ToString(CultureInfo.InvariantCulture)),
            ulong u64 => ("ulong", u64.ToString(CultureInfo.InvariantCulture)),
            float f => ("float", f.ToString("G7", CultureInfo.InvariantCulture)),
            double d => ("double", d.ToString("G15", CultureInfo.InvariantCulture)),
            decimal dec => ("decimal", dec.ToString(CultureInfo.InvariantCulture)),
            char c => ("char", $"'{c}'"),
            Enum e => (e.GetType().Name, e.ToString()),
            IFormattable formattable => (value.GetType().Name, formattable.ToString(null, CultureInfo.InvariantCulture)),
            _ => (value.GetType().Name, value.ToString() ?? string.Empty)
        };
    }

    private sealed class BuildState
    {
        public BuildState(
            StructuredInspectorBuildOptions options,
            SerializedFile? sourceFile,
            Func<SerializedFile?, int, long, ClassIDType, string, AssetReferenceItem?>? pptrResolver,
            ProjectIndex? projectIndex,
            CancellationToken cancellationToken)
        {
            Options = options;
            CurrentSourceFile = sourceFile;
            PPtrResolver = pptrResolver;
            ProjectIndex = projectIndex;
            CancellationToken = cancellationToken;
        }

        public StructuredInspectorBuildOptions Options { get; }
        public SerializedFile? CurrentSourceFile { get; set; }
        public Func<SerializedFile?, int, long, ClassIDType, string, AssetReferenceItem?>? PPtrResolver { get; }
        public ProjectIndex? ProjectIndex { get; }
        public CancellationToken CancellationToken { get; }
        public HashSet<object> ActiveContainers { get; } = new(ReferenceEqualityComparer.Instance);
        public int TotalFieldNodes { get; private set; }
        public int TotalPPtrCount { get; set; }
        public bool HitNodeBudget { get; private set; }
        public bool HitDepthCap { get; private set; }
        public bool HitArrayCap { get; private set; }
        public bool HitCycle { get; private set; }
        public bool WasTruncated => HitNodeBudget || HitDepthCap || HitArrayCap || HitCycle;

        public bool TryConsumeNodeBudget()
        {
            if (TotalFieldNodes >= Options.MaxTotalNodes)
            {
                return false;
            }

            TotalFieldNodes++;
            return true;
        }

        public void MarkNodeBudgetExceeded() => HitNodeBudget = true;
        public void MarkDepthCapped() => HitDepthCap = true;
        public void MarkArrayCapped() => HitArrayCap = true;
        public void MarkCycleDetected() => HitCycle = true;
    }

    private static (EditSupportLevel Level, string Reason) AssessTargetEditCapability(
        AssetStudio.Object target,
        SerializedFile? sourceFile,
        AssetEditCapabilityRegistry registry)
    {
        var (level, reason, _) = AssessTargetEditCapabilityWithMatrix(target, sourceFile, registry);
        return (level, reason);
    }

    private static (EditSupportLevel Level, string Reason, ContainerEditCapabilityMatrix? Matrix) AssessTargetEditCapabilityWithMatrix(
        AssetStudio.Object target,
        SerializedFile? sourceFile,
        AssetEditCapabilityRegistry registry)
    {
        if (sourceFile == null || !sourceFile.ObjectInfoDic.TryGetValue(target.m_PathID, out var objInfo))
        {
            return (EditSupportLevel.ReadOnly, "Object is not backed by an editable SerializedFile.", null);
        }

        string sourcePath = ResolveSourceFilePath(sourceFile);
        ContainerCapabilityProbeResult? probe = null;
        ContainerStorageKind storageKind = ContainerStorageKind.StandaloneSerializedFile;
        ContainerCompressionKind compressionKind = ContainerCompressionKind.None;
        if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
        {
            probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourcePath);
            storageKind = probe.StorageKind;
            compressionKind = probe.CompressionKind;
        }

        ContainerEditCapabilityMatrix matrix = registry.BuildContainerMatrix(sourceFile, probe);
        var assessment = registry.AssessSerializedFileObject(
            sourceFile,
            objInfo,
            commandKind: null,
            compressionKind: compressionKind,
            storageKind: storageKind);
        return (assessment.SupportLevel, assessment.Reason, matrix);
    }

    private static string FormatCapabilityMatrixOverview(
        ContainerEditCapabilityMatrix? matrix,
        EditSupportLevel targetLevel,
        string targetReason)
    {
        if (matrix == null)
        {
            return $"{targetLevel}: {targetReason}";
        }

        var available = matrix.ClassCapabilities
            .Where(static c => c.CanWrite)
            .Select(static c => c.DisplayName)
            .ToArray();
        var unavailable = matrix.ClassCapabilities
            .Where(static c => c.IsBlocked)
            .Select(static c => c.DisplayName)
            .ToArray();

        string containerDesc = !string.IsNullOrEmpty(matrix.BundleSignature)
            ? $"{matrix.BundleSignature} v{matrix.BundleFormatVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
            : matrix.StorageKind.ToString();
        string availableText = available.Length > 0 ? string.Join(", ", available) : "none";
        string unavailableText = unavailable.Length > 0 ? string.Join(", ", unavailable) : "none";
        return $"{targetLevel} ({containerDesc}, fmt {(uint)matrix.FormatVersion}, {(matrix.IsLittleEndian ? "LE" : "BE")}): {targetReason} | Writable: {availableText} | ReadOnly: {unavailableText}";
    }

    private static TypeTree? ResolveObjectTypeTree(
        AssetStudio.Object target,
        Func<MonoBehaviour, TypeTree?>? monoBehaviourTypeTreeResolver)
    {
        if (target is MonoBehaviour mb)
        {
            return mb.serializedType?.m_Type ?? monoBehaviourTypeTreeResolver?.Invoke(mb);
        }

        return target.serializedType?.m_Type;
    }

    private static bool HasManagedReferencesRegistryNode(TypeTree typeTree)
    {
        var nodes = typeTree.m_Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].m_Level == 1 && nodes[i].m_Type == "ManagedReferencesRegistry")
            {
                return true;
            }
        }
        return false;
    }

    private static void AnnotateNodeListWithContracts(
        List<StructuredInspectorNode> nodes,
        AssetStudio.Object ownerObject,
        TypeTree? typeTree,
        TypeTreeObject? parsedFields,
        string pathPrefix,
        bool ownerSupportsEditing,
        string ownerReadOnlyReason,
        ref int editableFieldCount)
    {
        var ttNodes = typeTree?.m_Nodes;
        int[]? nextSibling = ttNodes is { Count: > 1 } ? TypeTreeHelper.GetNextSiblingTable(ttNodes) : null;
        string ownerSfName = ownerObject.assetsFile?.fileName ?? string.Empty;
        ManagedReferenceEditLayout? managed = null;
        if (ownerObject.assetsFile != null && typeTree != null && parsedFields != null
            && HasManagedReferencesRegistryNode(typeTree))
        {
            try { managed = ManagedReferenceEditLayout.Resolve(ownerObject.assetsFile, typeTree, parsedFields.ToOrderedDictionary()); }
            catch (InvalidDataException ex)
            {
                ownerSupportsEditing = false;
                ownerReadOnlyReason = ex.Message;
            }
        }

        for (int i = 0; i < nodes.Count; i++)
        {
            nodes[i] = AnnotateNodeRecursive(
                nodes[i],
                ownerObject,
                ownerSfName,
                managed,
                ttNodes,
                nextSibling,
                parsedFields,
                pathPrefix,
                ownerSupportsEditing,
                ownerReadOnlyReason,
                ref editableFieldCount);
        }
    }

    private static StructuredInspectorNode AnnotateNodeRecursive(
        StructuredInspectorNode node,
        AssetStudio.Object ownerObject,
        string ownerSfName,
        ManagedReferenceEditLayout? managed,
        List<TypeTreeNode>? ttNodes,
        int[]? nextSibling,
        TypeTreeObject? parsedFields,
        string pathPrefix,
        bool ownerSupportsEditing,
        string ownerReadOnlyReason,
        ref int editableFieldCount)
    {
        if (node.IsTruncationNotice)
        {
            return node;
        }

        IReadOnlyList<StructuredInspectorNode> annotatedChildren = node.Children;
        if (node.Children.Count > 0)
        {
            var childList = new StructuredInspectorNode[node.Children.Count];
            for (int c = 0; c < node.Children.Count; c++)
            {
                childList[c] = AnnotateNodeRecursive(
                    node.Children[c],
                    ownerObject,
                    ownerSfName,
                    managed,
                    ttNodes,
                    nextSibling,
                    parsedFields,
                    pathPrefix,
                    ownerSupportsEditing,
                    ownerReadOnlyReason,
                    ref editableFieldCount);
            }
            annotatedChildren = childList;
        }

        string editablePath = ExtractRelativeEditablePath(node.CanonicalFieldPath, pathPrefix);
        string typeTreeTypeName = string.Empty;
        bool isEditable = false;
        StructuredContractKind? contractKind = null;
        string editValueText = string.Empty;
        string readOnlyReason = ownerSupportsEditing ? string.Empty : ownerReadOnlyReason;

        if (!node.IsComponentHeader && !string.IsNullOrWhiteSpace(editablePath) && ttNodes != null && nextSibling != null)
        {
            string localPath = editablePath;
            string prefix = string.Empty;
            bool metadata = managed != null && managed.IsRegistryPath(editablePath);
            if (managed != null && managed.TryGetPayload(editablePath, out var payload, out string member))
            {
                ttNodes = payload!.Schema.m_Nodes;
                nextSibling = TypeTreeHelper.GetNextSiblingTable(ttNodes);
                prefix = payload.Path + ".";
                localPath = member;
                metadata = false;
            }
            if (metadata)
            {
                readOnlyReason = "Managed reference IDs and type descriptors are owned by the registry.";
            }
            else if (TryLocateTypeTreeNode(ttNodes, nextSibling, localPath, out int nodeIdx))
            {
                editablePath = prefix + NormalizeMapPairAliases(ttNodes, nextSibling, localPath);
                typeTreeTypeName = ttNodes[nodeIdx].m_Type;
                if (StructuredTypeContractBuilder.TryBuildContract(
                    ttNodes,
                    nextSibling,
                    nodeIdx,
                    editablePath,
                    out var contract,
                    out var rejection)
                    && contract != null)
                {
                    contractKind = contract.Kind;
                    if (node.IsPPtr)
                    {
                        editValueText = string.Create(
                            CultureInfo.InvariantCulture,
                            $"fileID={node.PPtrFileId},pathID={node.PPtrPathId}");
                        isEditable = ownerSupportsEditing;
                    }
                    else if (parsedFields != null
                             && TryResolveParsedFieldValueTyped(parsedFields, editablePath, out TypeTreeValue parsedVal)
                             && TryFormatContractValueTyped(parsedVal, contract, out string formatted))
                    {
                        editValueText = formatted;
                        isEditable = ownerSupportsEditing;
                    }
                    else if (node.TypedRawValue.HasValue
                             && TryFormatContractValueTyped(node.TypedRawValue, contract, out string scalarFormatted))
                    {
                        editValueText = scalarFormatted;
                        isEditable = ownerSupportsEditing;
                    }
                    else
                    {
                        isEditable = false;
                        readOnlyReason = "Field value could not be formatted cleanly for its TypeTree contract.";
                    }
                }
                else if (rejection != null)
                {
                    isEditable = false;
                    readOnlyReason = $"[{rejection.Code}] {rejection.Message}";
                }
            }
            else if (ownerSupportsEditing)
            {
                readOnlyReason = "No explicit TypeTree contract matched this path.";
            }
        }
        else if (!node.IsComponentHeader && ttNodes == null && string.IsNullOrWhiteSpace(readOnlyReason))
        {
            readOnlyReason = "TypeTree unavailable — read-only metadata view.";
        }

        if (isEditable)
        {
            editableFieldCount++;
        }

        return node.CloneWithEditMetadata(
            ownerObjectPathId: ownerObject.m_PathID,
            ownerSerializedFileName: ownerSfName,
            ownerClassId: ownerObject.type,
            editableFieldPath: editablePath,
            typeTreeTypeName: typeTreeTypeName,
            isEditableField: isEditable,
            editContractKind: contractKind,
            editValueText: editValueText,
            readOnlyReason: isEditable ? string.Empty : readOnlyReason,
            children: annotatedChildren);
    }

    private static bool TryFormatContractValueTyped(
        TypeTreeValue parsedValue,
        StructuredTypeContract contract,
        out string formattedText)
    {
        formattedText = string.Empty;
        if (contract == null)
        {
            return false;
        }

        switch (contract.Kind)
        {
            case StructuredContractKind.Primitive:
                formattedText = FormatPrimitiveContractText(contract.TypeName, parsedValue);
                return true;

            case StructuredContractKind.String:
                if (parsedValue is string str)
                {
                    formattedText = str;
                    return true;
                }
                return StructuredContractValueCodec.TryFormat(parsedValue.ToBoxedObject(), contract, out formattedText);

            case StructuredContractKind.PPtr:
                if (parsedValue is TypeTreeObject pptrObj && MonoBehaviourTreeBuilder.TryReadPPtr(pptrObj, out int fileId, out long pathId))
                {
                    formattedText = string.Create(CultureInfo.InvariantCulture, $"fileID={fileId},pathID={pathId}");
                    return true;
                }
                return StructuredContractValueCodec.TryFormat(parsedValue.ToBoxedObject(), contract, out formattedText);

            default:
                return StructuredContractValueCodec.TryFormat(parsedValue.ToBoxedObject(), contract, out formattedText);
        }
    }

    private static string FormatPrimitiveContractText(string fieldType, TypeTreeValue value)
    {
        if (value.TryGetRawObject(out var rawObj))
        {
            return rawObj is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture)
                : rawObj.ToString() ?? string.Empty;
        }

        return value switch
        {
            null => fieldType == "bool" ? "false" : string.Empty,
            bool b => b ? "true" : "false",
            char c => c.ToString(),
            float f => f.ToString("G9", CultureInfo.InvariantCulture),
            double d => d.ToString("G17", CultureInfo.InvariantCulture),
            sbyte s8 => s8.ToString(CultureInfo.InvariantCulture),
            byte u8 => u8.ToString(CultureInfo.InvariantCulture),
            short s16 => s16.ToString(CultureInfo.InvariantCulture),
            ushort u16 => u16.ToString(CultureInfo.InvariantCulture),
            int s32 => s32.ToString(CultureInfo.InvariantCulture),
            uint u32 => u32.ToString(CultureInfo.InvariantCulture),
            long s64 => s64.ToString(CultureInfo.InvariantCulture),
            ulong u64 => u64.ToString(CultureInfo.InvariantCulture),
            string s => s,
            byte[] => typeof(byte[]).ToString(),
            TypeTreeObject => typeof(OrderedDictionary).ToString(),
            List<TypeTreeValue> => typeof(List<object>).ToString(),
            List<KeyValuePair<TypeTreeValue, TypeTreeValue>> => typeof(List<KeyValuePair<object, object>>).ToString(),
            TypeTreeZeroByteCollection zero => zero.ToString() ?? string.Empty,
            IList ilist => ilist.ToString() ?? string.Empty
        };
    }

    private static string NormalizeMapPairAliases(List<TypeTreeNode> nodes, int[] nextSibling, string fieldPath)
    {
        if (fieldPath.IndexOf(".Key", StringComparison.Ordinal) < 0
            && fieldPath.IndexOf(".Value", StringComparison.Ordinal) < 0)
        {
            return fieldPath;
        }

        var parts = fieldPath.Split('.');
        int containerStart = 1;
        int containerEnd = nodes.Count;
        int matchedNode = -1;
        bool changed = false;

        for (int p = 0; p < parts.Length; p++)
        {
            string rawSegment = parts[p];
            int firstBracket = rawSegment.IndexOf('[');
            string name = firstBracket >= 0 ? rawSegment[..firstBracket] : rawSegment;
            string suffix = firstBracket >= 0 ? rawSegment[firstBracket..] : string.Empty;

            if (name.Length > 0)
            {
                bool isPairParent = matchedNode >= 0 && nodes[matchedNode].m_Type == "pair";
                string mappedName = name;
                if (isPairParent && string.Equals(name, "Key", StringComparison.Ordinal))
                {
                    mappedName = "first";
                    changed = true;
                }
                else if (isPairParent && string.Equals(name, "Value", StringComparison.Ordinal))
                {
                    mappedName = "second";
                    changed = true;
                }

                int found = -1;
                for (int idx = containerStart; idx < containerEnd; idx = nextSibling[idx])
                {
                    if (string.Equals(nodes[idx].m_Name, mappedName, StringComparison.Ordinal))
                    {
                        found = idx;
                        break;
                    }
                }
                if (found < 0)
                {
                    return fieldPath;
                }

                matchedNode = found;
                parts[p] = mappedName + suffix;
            }

            if (firstBracket >= 0 && matchedNode >= 0)
            {
                int cursor = firstBracket;
                while (cursor < rawSegment.Length)
                {
                    if (rawSegment[cursor] != '[') return fieldPath;
                    int close = rawSegment.IndexOf(']', cursor + 1);
                    if (close < 0) return fieldPath;
                    int mEnd = nextSibling[matchedNode];
                    if (matchedNode + 1 >= mEnd
                        || nodes[matchedNode + 1].m_Type != "Array"
                        || matchedNode + 3 >= nextSibling[matchedNode + 1])
                    {
                        return fieldPath;
                    }
                    matchedNode += 3;
                    cursor = close + 1;
                }
            }

            if (matchedNode >= 0)
            {
                containerStart = matchedNode + 1;
                containerEnd = nextSibling[matchedNode];
            }
        }

        return changed ? string.Join(".", parts) : fieldPath;
    }

    private static string ExtractRelativeEditablePath(string canonicalPath, string pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return string.Empty;
        }

        if (string.IsNullOrEmpty(pathPrefix))
        {
            return canonicalPath;
        }

        return canonicalPath.StartsWith(pathPrefix, StringComparison.Ordinal)
            ? canonicalPath[pathPrefix.Length..]
            : canonicalPath;
    }

    private static bool TryLocateTypeTreeNode(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        string fieldPath,
        out int matchedNode)
    {
        matchedNode = -1;
        if (nodes.Count <= 1 || string.IsNullOrWhiteSpace(fieldPath))
        {
            return false;
        }

        int containerStart = 1;
        int containerEnd = nodes.Count;

        foreach (var rawSegment in fieldPath.Split('.'))
        {
            int firstBracket = rawSegment.IndexOf('[');
            string name = firstBracket >= 0 ? rawSegment[..firstBracket] : rawSegment;

            if (name.Length > 0)
            {
                int found = -1;
                for (int idx = containerStart; idx < containerEnd; idx = nextSibling[idx])
                {
                    if (string.Equals(nodes[idx].m_Name, name, StringComparison.Ordinal)
                    || (matchedNode >= 0
                        && nodes[matchedNode].m_Type == "pair"
                        && ((string.Equals(name, "Key", StringComparison.Ordinal) && string.Equals(nodes[idx].m_Name, "first", StringComparison.Ordinal))
                            || (string.Equals(name, "Value", StringComparison.Ordinal) && string.Equals(nodes[idx].m_Name, "second", StringComparison.Ordinal)))))
                    {
                        found = idx;
                        break;
                    }
                }
                if (found < 0)
                {
                    return false;
                }
                matchedNode = found;
            }

            if (matchedNode < 0)
            {
                return false;
            }

            if (firstBracket >= 0)
            {
                int cursor = firstBracket;
                while (cursor < rawSegment.Length)
                {
                    if (rawSegment[cursor] != '[')
                    {
                        return false;
                    }
                    int close = rawSegment.IndexOf(']', cursor + 1);
                    if (close < 0)
                    {
                        return false;
                    }

                    int mEnd = nextSibling[matchedNode];
                    if (matchedNode + 1 >= mEnd
                        || nodes[matchedNode + 1].m_Type != "Array"
                        || matchedNode + 3 >= nextSibling[matchedNode + 1])
                    {
                        return false;
                    }

                    matchedNode += 3;
                    cursor = close + 1;
                }
            }

            containerStart = matchedNode + 1;
            containerEnd = nextSibling[matchedNode];
        }

        return matchedNode >= 1;
    }

    private static bool TryResolveParsedFieldValueTyped(TypeTreeObject root, string fieldPath, out TypeTreeValue value)
    {
        var current = new TypeTreeValue(root);
        bool isPair = false;
        KeyValuePair<TypeTreeValue, TypeTreeValue> currentPair = default;

        foreach (var rawSegment in fieldPath.Split('.'))
        {
            int firstBracket = rawSegment.IndexOf('[');
            string name = firstBracket >= 0 ? rawSegment[..firstBracket] : rawSegment;

            if (name.Length > 0)
            {
                if (isPair)
                {
                    if (string.Equals(name, "first", StringComparison.Ordinal) || string.Equals(name, "Key", StringComparison.Ordinal))
                    {
                        current = currentPair.Key;
                        isPair = false;
                    }
                    else if (string.Equals(name, "second", StringComparison.Ordinal) || string.Equals(name, "Value", StringComparison.Ordinal))
                    {
                        current = currentPair.Value;
                        isPair = false;
                    }
                    else
                    {
                        value = default;
                        return false;
                    }
                }
                else if (current is TypeTreeObject dict && dict.TryGetValue(name, out var memberValue))
                {
                    current = memberValue;
                }
                else if (current.TryGetRawObject(out var rawCurrent))
                {
                    if (rawCurrent is KeyValuePair<object, object> rawKvp)
                    {
                        if (string.Equals(name, "first", StringComparison.Ordinal) || string.Equals(name, "Key", StringComparison.Ordinal))
                        {
                            current = TypeTreeValue.FromObject(rawKvp.Key);
                        }
                        else if (string.Equals(name, "second", StringComparison.Ordinal) || string.Equals(name, "Value", StringComparison.Ordinal))
                        {
                            current = TypeTreeValue.FromObject(rawKvp.Value);
                        }
                        else
                        {
                            value = default;
                            return false;
                        }
                    }
                    else if (rawCurrent is OrderedDictionary rawDict && rawDict.Contains(name))
                    {
                        current = TypeTreeValue.FromObject(rawDict[name]);
                    }
                    else
                    {
                        value = default;
                        return false;
                    }
                }
                else
                {
                    value = default;
                    return false;
                }
            }

            if (firstBracket >= 0)
            {
                int cursor = firstBracket;
                while (cursor < rawSegment.Length)
                {
                    if (isPair || rawSegment[cursor] != '[')
                    {
                        value = default;
                        return false;
                    }
                    int close = rawSegment.IndexOf(']', cursor + 1);
                    if (close < 0
                        || !int.TryParse(rawSegment.AsSpan(cursor + 1, close - cursor - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                    {
                        value = default;
                        return false;
                    }

                    if (current is List<TypeTreeValue> list)
                    {
                        if (idx < 0 || idx >= list.Count)
                        {
                            value = default;
                            return false;
                        }
                        current = list[idx];
                    }
                    else if (current is List<KeyValuePair<TypeTreeValue, TypeTreeValue>> pairList)
                    {
                        if (idx < 0 || idx >= pairList.Count)
                        {
                            value = default;
                            return false;
                        }
                        currentPair = pairList[idx];
                        isPair = true;
                    }
                    else if (current is byte[] bytes)
                    {
                        if (idx < 0 || idx >= bytes.Length)
                        {
                            value = default;
                            return false;
                        }
                        current = new TypeTreeValue(bytes[idx]);
                    }
                    else if (current is TypeTreeZeroByteCollection zero)
                    {
                        if (idx < 0 || idx >= zero.Count)
                        {
                            value = default;
                            return false;
                        }
                        current = TypeTreeValue.FromObject(zero[idx]);
                    }
                    else if (current is IList ilist)
                    {
                        if (idx < 0 || idx >= ilist.Count)
                        {
                            value = default;
                            return false;
                        }
                        current = TypeTreeValue.FromObject(ilist[idx]);
                    }
                    else
                    {
                        value = default;
                        return false;
                    }

                    cursor = close + 1;
                }
            }
        }

        value = isPair
            ? TypeTreeValue.FromRawObject(new KeyValuePair<object, object>(currentPair.Key.ToBoxedObject()!, currentPair.Value.ToBoxedObject()!))
            : current;
        return true;
    }

    private static AssetReferencesSnapshot TryBuildReferenceGraphSnapshot(
        AssetStudio.Object target,
        IReadOnlyList<SerializedFile> loadedFiles,
        ProjectIndex? projectIndex,
        CancellationToken cancellationToken)
    {
        try
        {
            return AssetReferencesService.BuildReferences(
                selectedItem: null,
                resolvedObject: target,
                context: new AssetReferencesQueryContext
                {
                    LoadedFiles = loadedFiles,
                    ProjectIndex = projectIndex,
                    MaxItemsPerDirection = int.MaxValue / 2
                },
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return AssetReferencesSnapshot.Empty;
        }
    }

    private static AssetReferenceItem? ResolveOwningGameObjectReference(
        AssetStudio.Object target,
        IReadOnlyList<AssetReferenceItem> incomingConsumers,
        BuildState state)
    {
        if (target is Component component && component.m_GameObject != null && !component.m_GameObject.IsNull)
        {
            var resolved = ResolvePPtrTarget(
                component.assetsFile,
                component.m_GameObject.m_FileID,
                component.m_GameObject.m_PathID,
                ClassIDType.GameObject,
                "Owning GameObject",
                state,
                out bool isUnresolved,
                out _);
            if (!isUnresolved && resolved != null)
            {
                return resolved;
            }
        }

        if (target is Material)
        {
            // Bridge Material -> Consumer Renderer -> Owning GameObject when loaded in memory
            for (int i = 0; i < incomingConsumers.Count; i++)
            {
                var consumer = incomingConsumers[i];
                if (consumer.AssetType == ClassIDType.GameObject)
                {
                    return consumer;
                }

                if (consumer.AssetType is ClassIDType.MeshRenderer or ClassIDType.SkinnedMeshRenderer or ClassIDType.SpriteRenderer or ClassIDType.ParticleSystemRenderer or ClassIDType.LineRenderer or ClassIDType.TrailRenderer
                    && target.assetsFile != null
                    && target.assetsFile.TryGetObject(consumer.PathId, out var consumerObj)
                    && consumerObj is Component rendererComp
                    && rendererComp.m_GameObject != null
                    && !rendererComp.m_GameObject.IsNull)
                {
                    var goRef = ResolvePPtrTarget(
                        rendererComp.assetsFile,
                        rendererComp.m_GameObject.m_FileID,
                        rendererComp.m_GameObject.m_PathID,
                        ClassIDType.GameObject,
                        "Owning GameObject",
                        state,
                        out bool isUnresolved,
                        out _);
                    if (!isUnresolved && goRef != null)
                    {
                        return goRef;
                    }
                }
            }
        }

        return null;
    }

    private static IReadOnlyList<AssetReferenceItem> CollectSiblingComponents(
        AssetStudio.Object target,
        AssetReferenceItem? owningGameObject,
        IReadOnlyList<SerializedFile> loadedFiles,
        BuildState state)
    {
        if (target is not Component && target is not Material)
        {
            return Array.Empty<AssetReferenceItem>();
        }

        GameObject? ownerGo = null;
        if (target is Component comp && comp.m_GameObject != null && !comp.m_GameObject.IsNull)
        {
            ownerGo = TryGetLoadedObjectRaw(comp.assetsFile, comp.m_GameObject.m_FileID, comp.m_GameObject.m_PathID) as GameObject;
        }

        if (ownerGo == null && owningGameObject != null && owningGameObject.PathId != 0)
        {
            for (int i = 0; i < loadedFiles.Count; i++)
            {
                var sf = loadedFiles[i];
                if ((string.IsNullOrWhiteSpace(owningGameObject.SerializedFileName)
                     || string.Equals(sf.fileName, owningGameObject.SerializedFileName, StringComparison.OrdinalIgnoreCase))
                    && sf.TryGetObject(owningGameObject.PathId, out var obj)
                    && obj is GameObject foundGo)
                {
                    ownerGo = foundGo;
                    break;
                }
            }
        }

        if (ownerGo == null)
        {
            return Array.Empty<AssetReferenceItem>();
        }

        var siblings = new List<AssetReferenceItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSibling(int fileId, long pathId, string relation)
        {
            if (pathId == 0)
            {
                return;
            }

            if (pathId == target.m_PathID
                && fileId == 0
                && ReferenceEquals(ownerGo.assetsFile, target.assetsFile))
            {
                return;
            }

            var resolved = ResolvePPtrTarget(
                ownerGo.assetsFile,
                fileId,
                pathId,
                ClassIDType.Component,
                relation,
                state,
                out bool isUnresolved,
                out _);
            if (!isUnresolved && resolved != null)
            {
                string key = !string.IsNullOrWhiteSpace(resolved.AssetUniqueId)
                    ? resolved.AssetUniqueId
                    : $"{resolved.SerializedFileName}#{resolved.PathId.ToString(CultureInfo.InvariantCulture)}";
                if (seen.Add(key))
                {
                    siblings.Add(resolved);
                }
            }
        }

        if (ownerGo.m_Components != null)
        {
            for (int i = 0; i < ownerGo.m_Components.Length; i++)
            {
                var cp = ownerGo.m_Components[i];
                if (cp != null && !cp.IsNull)
                {
                    AddSibling(cp.m_FileID, cp.m_PathID, $"Component[{i.ToString(CultureInfo.InvariantCulture)}]");
                }
            }
        }
        else
        {
            var shortcuts = CollectGameObjectShortcutComponents(ownerGo);
            for (int i = 0; i < shortcuts.Count; i++)
            {
                var sc = shortcuts[i];
                if (sc.m_PathID == target.m_PathID && ReferenceEquals(sc.assetsFile, target.assetsFile))
                {
                    continue;
                }

                var item = BuildReferenceFromObject(sc, $"Component[{i.ToString(CultureInfo.InvariantCulture)}]");
                if (item != null)
                {
                    string key = !string.IsNullOrWhiteSpace(item.AssetUniqueId)
                        ? item.AssetUniqueId
                        : $"{item.SerializedFileName}#{item.PathId.ToString(CultureInfo.InvariantCulture)}";
                    if (seen.Add(key))
                    {
                        siblings.Add(item);
                    }
                }
            }
        }

        return siblings;
    }

    private static string ResolveHierarchyPath(
        AssetStudio.Object target,
        AssetReferenceItem? owningGameObject,
        IReadOnlyList<SerializedFile> loadedFiles)
    {
        GameObject? go = target as GameObject;
        if (go == null && target is Component comp && comp.m_GameObject != null && !comp.m_GameObject.IsNull)
        {
            go = TryGetLoadedObjectRaw(comp.assetsFile, comp.m_GameObject.m_FileID, comp.m_GameObject.m_PathID) as GameObject;
        }
        if (go == null && owningGameObject != null && owningGameObject.PathId != 0)
        {
            for (int i = 0; i < loadedFiles.Count; i++)
            {
                var sf = loadedFiles[i];
                if ((string.IsNullOrWhiteSpace(owningGameObject.SerializedFileName)
                     || string.Equals(sf.fileName, owningGameObject.SerializedFileName, StringComparison.OrdinalIgnoreCase))
                    && sf.TryGetObject(owningGameObject.PathId, out var obj)
                    && obj is GameObject foundGo)
                {
                    go = foundGo;
                    break;
                }
            }
        }

        if (go == null)
        {
            return string.Empty;
        }

        Transform? currentTransform = go.m_Transform;
        if (currentTransform == null && go.m_Components != null)
        {
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var cp = go.m_Components[i];
                if (cp != null && !cp.IsNull
                    && TryGetLoadedObjectRaw(go.assetsFile, cp.m_FileID, cp.m_PathID) is Transform tr)
                {
                    currentTransform = tr;
                    break;
                }
            }
        }

        if (currentTransform == null)
        {
            return !string.IsNullOrWhiteSpace(go.m_Name) ? go.m_Name : string.Empty;
        }

        var segments = new Stack<string>();
        var visited = new HashSet<long>();
        var cursor = currentTransform;
        while (cursor != null && visited.Add(cursor.m_PathID))
        {
            GameObject? ownerGo = null;
            if (cursor.m_GameObject != null && !cursor.m_GameObject.IsNull)
            {
                ownerGo = TryGetLoadedObjectRaw(cursor.assetsFile, cursor.m_GameObject.m_FileID, cursor.m_GameObject.m_PathID) as GameObject;
            }
            string segName = !string.IsNullOrWhiteSpace(ownerGo?.m_Name)
                ? ownerGo!.m_Name
                : (ReferenceEquals(cursor, currentTransform) && !string.IsNullOrWhiteSpace(go.m_Name)
                    ? go.m_Name
                    : $"Transform ({cursor.m_PathID.ToString(CultureInfo.InvariantCulture)})");
            segments.Push(segName);

            if (cursor.m_Father == null || cursor.m_Father.IsNull)
            {
                break;
            }

            cursor = TryGetLoadedObjectRaw(cursor.assetsFile, cursor.m_Father.m_FileID, cursor.m_Father.m_PathID) as Transform;
        }

        return string.Join(" / ", segments);
    }

    private static IReadOnlyList<AssetReferenceItem> CollectLinkedMaterials(
        AssetStudio.Object target,
        Func<SerializedFile?, int, long, AssetStudio.Object?>? componentObjectResolver,
        BuildState state)
    {
        var results = new List<AssetReferenceItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRendererMaterials(Renderer renderer)
        {
            if (renderer.m_Materials == null)
            {
                return;
            }

            for (int m = 0; m < renderer.m_Materials.Length; m++)
            {
                var mp = renderer.m_Materials[m];
                if (mp == null || mp.IsNull)
                {
                    continue;
                }

                var resolved = ResolvePPtrTarget(
                    renderer.assetsFile,
                    mp.m_FileID,
                    mp.m_PathID,
                    ClassIDType.Material,
                    $"Material[{m.ToString(CultureInfo.InvariantCulture)}]",
                    state,
                    out bool isUnresolved,
                    out _);
                if (!isUnresolved && resolved != null)
                {
                    string key = !string.IsNullOrWhiteSpace(resolved.AssetUniqueId)
                        ? resolved.AssetUniqueId
                        : $"{resolved.SerializedFileName}#{resolved.PathId.ToString(CultureInfo.InvariantCulture)}";
                    if (seen.Add(key))
                    {
                        results.Add(resolved);
                    }
                }
            }
        }

        if (target is Renderer directRenderer)
        {
            AddRendererMaterials(directRenderer);
        }
        else if (target is GameObject go)
        {
            if (go.m_Components != null)
            {
                for (int i = 0; i < go.m_Components.Length; i++)
                {
                    var cp = go.m_Components[i];
                    if (cp == null || cp.IsNull)
                    {
                        continue;
                    }

                    if (TryResolveComponentObject(go.assetsFile, cp.m_FileID, cp.m_PathID, componentObjectResolver) is Renderer r)
                    {
                        AddRendererMaterials(r);
                    }
                }
            }
            else
            {
                if (go.m_MeshRenderer != null) AddRendererMaterials(go.m_MeshRenderer);
                if (go.m_SkinnedMeshRenderer != null) AddRendererMaterials(go.m_SkinnedMeshRenderer);
                if (go.m_SpriteRenderer != null) AddRendererMaterials(go.m_SpriteRenderer);
            }
        }

        return results;
    }
}

/// <summary>
/// Read-only live-preview bridge projecting staged structured edits (Material, Transform, MonoBehaviour/Generic)
/// into live renderer overrides, deterministic software PBR verification frames, and in-memory inspector documents
/// without writing to disk or modifying any per-frame render loop.
/// </summary>
public static class StructuredLivePreviewBridge
{
    public static MaterialLivePreviewOverride? TryBuildMaterialLiveOverride(
        Material? material,
        IReadOnlyList<AssetEditCommand>? stagedCommands,
        SerializedFile? sourceFile = null)
    {
        if (material == null)
        {
            return null;
        }

        var sf = sourceFile ?? material.assetsFile;
        string sfName = sf?.fileName ?? string.Empty;
        var matchingCommands = FilterCommandsForObject(stagedCommands, sfName, material.m_PathID);
        if (matchingCommands.Count == 0)
        {
            return null;
        }

        // If any generic TypeTree field edit targets this material and we have raw SerializedFile bytes,
        // apply commands in-memory and parse the resulting Material for exact TypeTree fidelity.
        bool hasGenericFieldPatch = matchingCommands.Any(static c => c.Kind == AssetEditCommandKind.GenericSerializedField);
        if (hasGenericFieldPatch && sf != null)
        {
            using var patchedScope = TryOpenPatchedObjectInMemory(sf, material.m_PathID, matchingCommands);
            if (patchedScope?.Object is Material patchedMaterial)
            {
                return BuildMaterialLiveOverrideFromObject(patchedMaterial, sfName, material.m_PathID);
            }
        }

        // Fast path for MaterialEditSpec commands (zero re-parse overhead, works on live/synthetic Material instances).
        var colors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        var floats = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var texEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (material.m_SavedProperties != null)
        {
            if (material.m_SavedProperties.m_Colors != null)
            {
                foreach (var kv in material.m_SavedProperties.m_Colors)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        colors[kv.Key] = kv.Value;
                    }
                }
            }
            if (material.m_SavedProperties.m_Floats != null)
            {
                foreach (var kv in material.m_SavedProperties.m_Floats)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        floats[kv.Key] = kv.Value;
                    }
                }
            }
            if (material.m_SavedProperties.m_TexEnvs != null)
            {
                foreach (var kv in material.m_SavedProperties.m_TexEnvs)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    {
                        texEnvs[kv.Key] = new UnityTexEnv(
                            kv.Value.m_Texture,
                            kv.Value.m_Scale,
                            kv.Value.m_Offset);
                    }
                }
            }
        }

        if (material.m_ValidKeywords != null)
        {
            foreach (var kw in material.m_ValidKeywords)
            {
                if (!string.IsNullOrWhiteSpace(kw))
                {
                    keywords.Add(kw);
                }
            }
        }

        if (material.stringTagMap != null)
        {
            foreach (var kv in material.stringTagMap)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    tags[kv.Key] = kv.Value ?? string.Empty;
                }
            }
        }

        int renderQueue = material.m_CustomRenderQueue;
        string? shaderName = material.m_Shader != null && material.m_Shader.TryGet(out var shader)
            ? shader.m_ParsedForm?.m_Name ?? shader.m_Name
            : null;

        bool appliedAny = false;
        foreach (var cmd in matchingCommands)
        {
            if (cmd.Kind != AssetEditCommandKind.ModifyMaterialProperty || cmd.AfterState.TypedValue is not MaterialEditSpec spec)
            {
                continue;
            }

            appliedAny = true;
            if (spec.RemoveProperties != null)
            {
                foreach (var prop in spec.RemoveProperties)
                {
                    colors.Remove(prop);
                    floats.Remove(prop);
                    texEnvs.Remove(prop);
                }
            }

            if (spec.Colors != null)
            {
                foreach (var (name, color) in spec.Colors)
                {
                    colors[name] = color;
                }
            }

            if (spec.Floats != null)
            {
                foreach (var (name, val) in spec.Floats)
                {
                    floats[name] = val;
                }
            }

            if (spec.Textures != null)
            {
                foreach (var texEdit in spec.Textures)
                {
                    if (!texEnvs.TryGetValue(texEdit.PropertyName, out var env))
                    {
                        env = new UnityTexEnv(
                            new PPtr<Texture>(0, 0, sf!),
                            new Vector2(1f, 1f),
                            new Vector2(0f, 0f));
                        texEnvs[texEdit.PropertyName] = env;
                    }
                    if (texEdit.Scale.HasValue) env.m_Scale = texEdit.Scale.Value;
                    if (texEdit.Offset.HasValue) env.m_Offset = texEdit.Offset.Value;
                }
            }

            if (spec.AddValidKeywords != null)
            {
                foreach (var kw in spec.AddValidKeywords)
                {
                    if (!string.IsNullOrWhiteSpace(kw)) keywords.Add(kw);
                }
            }

            if (spec.RemoveValidKeywords != null)
            {
                foreach (var kw in spec.RemoveValidKeywords)
                {
                    keywords.Remove(kw);
                }
            }

            if (spec.CustomRenderQueue.HasValue)
            {
                renderQueue = spec.CustomRenderQueue.Value;
            }

            if (spec.DoubleSidedGI.HasValue && spec.DoubleSidedGI.Value)
            {
                floats["_Cull"] = 0f;
            }
        }

        if (!appliedAny)
        {
            return null;
        }

        return MaterialLivePreviewService.BuildFromMergedProperties(
            materialSourceFileName: sfName,
            materialPathId: material.m_PathID,
            materialName: material.m_Name ?? string.Empty,
            shaderName: shaderName,
            colors: colors,
            floats: floats,
            texEnvs: texEnvs,
            keywords: keywords,
            tags: tags,
            renderQueue: renderQueue);
    }

    public static MaterialLivePreviewOverride BuildMaterialLiveOverrideFromObject(
        Material material,
        string? materialSourceFileName = null,
        long? materialPathIdOverride = null)
    {
        ArgumentNullException.ThrowIfNull(material);

        var colors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        var floats = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var texEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (material.m_SavedProperties != null)
        {
            if (material.m_SavedProperties.m_Colors != null)
            {
                foreach (var kv in material.m_SavedProperties.m_Colors)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key)) colors[kv.Key] = kv.Value;
                }
            }
            if (material.m_SavedProperties.m_Floats != null)
            {
                foreach (var kv in material.m_SavedProperties.m_Floats)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key)) floats[kv.Key] = kv.Value;
                }
            }
            if (material.m_SavedProperties.m_TexEnvs != null)
            {
                foreach (var kv in material.m_SavedProperties.m_TexEnvs)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null) texEnvs[kv.Key] = kv.Value;
                }
            }
        }

        if (material.m_ValidKeywords != null)
        {
            foreach (var kw in material.m_ValidKeywords)
            {
                if (!string.IsNullOrWhiteSpace(kw)) keywords.Add(kw);
            }
        }

        if (material.stringTagMap != null)
        {
            foreach (var kv in material.stringTagMap)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key)) tags[kv.Key] = kv.Value ?? string.Empty;
            }
        }

        string? shaderName = material.m_Shader != null && material.m_Shader.TryGet(out var shader)
            ? shader.m_ParsedForm?.m_Name ?? shader.m_Name
            : null;

        return MaterialLivePreviewService.BuildFromMergedProperties(
            materialSourceFileName: materialSourceFileName ?? material.assetsFile?.fileName ?? string.Empty,
            materialPathId: materialPathIdOverride ?? material.m_PathID,
            materialName: material.m_Name ?? string.Empty,
            shaderName: shaderName,
            colors: colors,
            floats: floats,
            texEnvs: texEnvs,
            keywords: keywords,
            tags: tags,
            renderQueue: material.m_CustomRenderQueue);
    }

    public static Scene3DLiveTransformOverride? TryBuildTransformLiveOverride(
        Transform? transform,
        IReadOnlyList<AssetEditCommand>? stagedCommands,
        NumericsMatrix4x4? parentWorldMatrixLH = null)
    {
        if (transform == null)
        {
            return null;
        }

        string sfName = transform.assetsFile?.fileName ?? string.Empty;
        var matching = FilterCommandsForObject(stagedCommands, sfName, transform.m_PathID);
        if (matching.Count == 0)
        {
            return null;
        }

        var pos = new NumericsVector3(transform.m_LocalPosition.X, transform.m_LocalPosition.Y, transform.m_LocalPosition.Z);
        var rot = new NumericsQuaternion(transform.m_LocalRotation.X, transform.m_LocalRotation.Y, transform.m_LocalRotation.Z, transform.m_LocalRotation.W);
        var scale = new NumericsVector3(transform.m_LocalScale.X, transform.m_LocalScale.Y, transform.m_LocalScale.Z);
        bool appliedAny = false;

        foreach (var cmd in matching)
        {
            if (cmd.Kind == AssetEditCommandKind.ModifyTransform && cmd.AfterState.TypedValue is TransformEditSpec tSpec)
            {
                if (tSpec.LocalPosition.HasValue)
                {
                    pos = new NumericsVector3(tSpec.LocalPosition.Value.X, tSpec.LocalPosition.Value.Y, tSpec.LocalPosition.Value.Z);
                    appliedAny = true;
                }
                if (tSpec.LocalRotation.HasValue)
                {
                    rot = new NumericsQuaternion(tSpec.LocalRotation.Value.X, tSpec.LocalRotation.Value.Y, tSpec.LocalRotation.Value.Z, tSpec.LocalRotation.Value.W);
                    appliedAny = true;
                }
                if (tSpec.LocalScale.HasValue)
                {
                    scale = new NumericsVector3(tSpec.LocalScale.Value.X, tSpec.LocalScale.Value.Y, tSpec.LocalScale.Value.Z);
                    appliedAny = true;
                }
            }
            else if (cmd.Kind == AssetEditCommandKind.GenericSerializedField
                     && cmd.AfterState.TypedValue is IReadOnlyList<GenericSerializedFieldPatch> patches)
            {
                foreach (var p in patches)
                {
                    if (ApplyTransformGenericFieldPatch(p, ref pos, ref rot, ref scale))
                    {
                        appliedAny = true;
                    }
                }
            }
        }

        if (!appliedAny)
        {
            return null;
        }

        long gameObjectPathId = transform.m_GameObject != null && !transform.m_GameObject.IsNull
            ? transform.m_GameObject.m_PathID
            : transform.m_PathID;
        bool isActive = true;
        if (transform.m_GameObject != null && transform.m_GameObject.TryGet(out var ownerGo) && ownerGo != null)
        {
            isActive = ownerGo.m_IsActive;
        }

        var localLH = Scene3DGizmoMath.BuildUnityLocalMatrixLH(pos, rot, scale);
        var worldRH = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(
            localLH * (parentWorldMatrixLH ?? NumericsMatrix4x4.Identity));
        return new Scene3DLiveTransformOverride(sfName, gameObjectPathId, worldRH, isActive);
    }

    public static StructuredInspectorDocument? TryBuildPatchedInspectorPreviewDocument(
        AssetStudio.Object? target,
        SerializedFile? sourceFile,
        IReadOnlyList<AssetEditCommand>? stagedCommands,
        Func<MonoBehaviour, TypeTree?>? monoBehaviourTypeTreeResolver = null,
        StructuredInspectorBuildOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (target == null)
        {
            return null;
        }

        var sf = sourceFile ?? target.assetsFile;
        if (sf == null)
        {
            return null;
        }

        var matching = FilterCommandsForObject(stagedCommands, sf.fileName ?? string.Empty, target.m_PathID);
        if (matching.Count == 0)
        {
            return StructuredInspectorService.Build(
                target,
                monoBehaviourTypeTreeResolver: monoBehaviourTypeTreeResolver,
                options: options,
                cancellationToken: cancellationToken);
        }

        using var patchedScope = TryOpenPatchedObjectInMemory(sf, target.m_PathID, matching);
        if (patchedScope?.Object == null)
        {
            return null;
        }

        return StructuredInspectorService.Build(
            patchedScope.Object,
            monoBehaviourTypeTreeResolver: monoBehaviourTypeTreeResolver,
            options: options,
            cancellationToken: cancellationToken);
    }

    public static RenderedFrame RenderMaterialPreviewFrame(
        Material material,
        MaterialLivePreviewOverride? liveOverride = null,
        int size = 128)
    {
        ArgumentNullException.ThrowIfNull(material);
        var surface = liveOverride?.Surface ?? MaterialPbrApproximationResolver.Resolve(material);
        return MaterialPbrReferenceRenderer.RenderSphere(surface, textures: null, size: size);
    }

    public static VisualComparisonResult CompareMaterialFrames(RenderedFrame baseline, RenderedFrame candidate)
        => MaterialPbrReferenceRenderer.CompareFrames(baseline, candidate);

    private static List<AssetEditCommand> FilterCommandsForObject(
        IReadOnlyList<AssetEditCommand>? commands,
        string serializedFileName,
        long pathId)
    {
        var result = new List<AssetEditCommand>();
        if (commands == null || commands.Count == 0)
        {
            return result;
        }

        foreach (var cmd in commands)
        {
            if (cmd == null || cmd.Target.PathId != pathId)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(serializedFileName)
                && !string.IsNullOrWhiteSpace(cmd.Target.SerializedFileName)
                && !string.Equals(cmd.Target.SerializedFileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(cmd);
        }

        return result;
    }

    private static EditRoundTripVerifier.InMemorySerializedObjectLease? TryOpenPatchedObjectInMemory(
        SerializedFile sourceFile,
        long pathId,
        IReadOnlyList<AssetEditCommand> commands)
    {
        if (sourceFile.reader == null)
        {
            return null;
        }

        byte[] originalBytes;
        try
        {
            using var cloned = sourceFile.reader.Clone();
            cloned.Position = 0;
            int length = checked((int)cloned.BaseStream.Length);
            originalBytes = cloned.ReadBytes(length);
        }
        catch
        {
            return null;
        }

        string entryName = sourceFile.fileName ?? "preview.assets";
        ContainerPatchResult patched = EditRoundTripVerifier.ApplyStagedCommandsToBytes(
            originalBytes,
            commands,
            serializedEntryName: entryName);

        return EditRoundTripVerifier.TryOpenObjectFromSerializedBytes(
            patched.ContainerBytes,
            entryName,
            pathId);
    }

    private static bool ApplyTransformGenericFieldPatch(
        GenericSerializedFieldPatch patch,
        ref NumericsVector3 pos,
        ref NumericsQuaternion rot,
        ref NumericsVector3 scale)
    {
        string path = (patch.FieldPath ?? string.Empty).Trim();
        string val = (patch.ValueText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        if (string.Equals(path, "m_LocalPosition", StringComparison.Ordinal)
            && StructuredCompositeValue.TryGetContractByComponentNames(new[] { "x", "y", "z" }, out var vec3Contract)
            && StructuredCompositeValue.TryParse(val, vec3Contract, out float[] pv, out _))
        {
            pos = new NumericsVector3(pv[0], pv[1], pv[2]);
            return true;
        }
        if (string.Equals(path, "m_LocalScale", StringComparison.Ordinal)
            && StructuredCompositeValue.TryGetContractByComponentNames(new[] { "x", "y", "z" }, out var scaleContract)
            && StructuredCompositeValue.TryParse(val, scaleContract, out float[] sv, out _))
        {
            scale = new NumericsVector3(sv[0], sv[1], sv[2]);
            return true;
        }
        if (string.Equals(path, "m_LocalRotation", StringComparison.Ordinal)
            && StructuredCompositeValue.TryGetContractByComponentNames(new[] { "x", "y", "z", "w" }, out var quatContract)
            && StructuredCompositeValue.TryParse(val, quatContract, out float[] rv, out _))
        {
            rot = new NumericsQuaternion(rv[0], rv[1], rv[2], rv[3]);
            return true;
        }

        if (!float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) || !float.IsFinite(f))
        {
            return false;
        }

        switch (path)
        {
            case "m_LocalPosition.x": pos = pos with { X = f }; return true;
            case "m_LocalPosition.y": pos = pos with { Y = f }; return true;
            case "m_LocalPosition.z": pos = pos with { Z = f }; return true;
            case "m_LocalScale.x": scale = scale with { X = f }; return true;
            case "m_LocalScale.y": scale = scale with { Y = f }; return true;
            case "m_LocalScale.z": scale = scale with { Z = f }; return true;
            case "m_LocalRotation.x": rot = new NumericsQuaternion(f, rot.Y, rot.Z, rot.W); return true;
            case "m_LocalRotation.y": rot = new NumericsQuaternion(rot.X, f, rot.Z, rot.W); return true;
            case "m_LocalRotation.z": rot = new NumericsQuaternion(rot.X, rot.Y, f, rot.W); return true;
            case "m_LocalRotation.w": rot = new NumericsQuaternion(rot.X, rot.Y, rot.Z, f); return true;
            default: return false;
        }
    }
}
