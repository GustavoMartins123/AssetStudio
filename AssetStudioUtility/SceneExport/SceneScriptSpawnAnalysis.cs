using System;
using System.Collections.Generic;
using System.Collections.Specialized;

namespace AssetStudio;

public enum ScriptSpawnConfidence
{
    Low = 0,
    Medium = 1,
    High = 2
}

public enum ScriptSpawnSourceKind
{
    PPtrField = 0,
    AddressablesGuid = 1
}

public sealed class SceneScriptSpawnAnalysisOptions
{
    public const int DefaultMaxRecursionDepth = 3;
    public const int DefaultMaxSpawnedInstances = 512;

    public int MaxRecursionDepth { get; init; } = DefaultMaxRecursionDepth;
    public int MaxSpawnedInstances { get; init; } = DefaultMaxSpawnedInstances;
    public bool IncludeInactiveGameObjects { get; init; }
    public bool EnableMonoIlConfidenceBoost { get; init; } = true;
    public IReadOnlyList<ParsedAddressablesCatalog>? AddressablesCatalogs { get; init; }
    public IReadOnlyList<string>? ManagedAssemblySearchDirectories { get; init; }
    public AssemblyLoader? AssemblyLoader { get; init; }
    public Func<MonoBehaviour, (OrderedDictionary? Fields, TypeTree? TypeTree)>? CustomFieldProvider { get; init; }
    public Func<string, long, GameObject?>? ExternalGameObjectResolver { get; init; }
    public Func<string, CatalogAssetEntry, GameObject?>? AddressablesPrefabResolver { get; init; }
}

public sealed class ResolvedScriptSpawn
{
    public string OwnerGameObjectPath { get; init; } = string.Empty;
    public long OwnerPathId { get; init; }
    public long AnchorTransformPathId { get; init; }
    public string ScriptClass { get; init; } = string.Empty;
    public string FieldPath { get; init; } = string.Empty;
    public string TargetFileName { get; init; } = string.Empty;
    public long TargetPathId { get; init; }
    public string TargetGuid { get; init; } = string.Empty;
    public string TargetBundleFileName { get; init; } = string.Empty;
    public string TargetAssetPath { get; init; } = string.Empty;
    public ScriptSpawnConfidence Confidence { get; init; }
    public ScriptSpawnSourceKind SourceKind { get; init; }
    public int RecursionDepth { get; init; }
    public Vector3 LocalPositionOffset { get; init; }
    public bool ConfirmedByMonoIl { get; init; }
    public GameObject? OwnerGameObject { get; init; }
    public Transform? AnchorTransform { get; init; }
    public GameObject? ResolvedPrefabRoot { get; init; }
}

public sealed class UnresolvedDynamicSpawnerHint
{
    public string OwnerGameObjectPath { get; init; } = string.Empty;
    public long OwnerPathId { get; init; }
    public string ScriptClass { get; init; } = string.Empty;
    public string FieldPath { get; init; } = string.Empty;
    public List<string> CandidateReferences { get; } = new();
    public ScriptSpawnConfidence Confidence { get; init; }
    public string Reason { get; init; } = string.Empty;
}

public sealed class SceneScriptSpawnAnalysisResult
{
    public List<ResolvedScriptSpawn> ResolvedSpawns { get; } = new();
    public List<UnresolvedDynamicSpawnerHint> UnresolvedDynamicSpawners { get; } = new();
    public bool WasTruncatedByCap { get; set; }
    public int InspectedMonoBehaviourCount { get; set; }
    public int CycleGuardsTriggered { get; set; }
    public int MaxDepthGuardsTriggered { get; set; }

    public List<SceneScriptSpawnAttachment> ToModelConverterAttachments()
    {
        var attachments = new List<SceneScriptSpawnAttachment>();
        for (int i = 0; i < ResolvedSpawns.Count; i++)
        {
            var spawn = ResolvedSpawns[i];
            if (spawn.ResolvedPrefabRoot == null)
            {
                continue;
            }

            attachments.Add(new SceneScriptSpawnAttachment
            {
                AnchorTransform = spawn.AnchorTransform,
                OwnerGameObject = spawn.OwnerGameObject,
                OwnerPathId = spawn.OwnerPathId,
                AnchorTransformPathId = spawn.AnchorTransformPathId,
                PrefabRoot = spawn.ResolvedPrefabRoot,
                LocalPositionOffset = spawn.LocalPositionOffset,
                ScriptClass = spawn.ScriptClass,
                FieldPath = spawn.FieldPath,
                SourceKind = spawn.SourceKind.ToString(),
                Confidence = spawn.Confidence.ToString(),
                TargetFileName = spawn.TargetFileName,
                TargetPathId = spawn.TargetPathId,
                TargetGuid = spawn.TargetGuid
            });
        }

        return attachments;
    }
}
