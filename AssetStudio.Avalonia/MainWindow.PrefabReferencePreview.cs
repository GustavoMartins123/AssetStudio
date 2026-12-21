#nullable enable
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Preview;
using Object = AssetStudio.Object;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private static Object? ResolvePPtr(object? pptrObj, SerializedFile file) =>
        UiAndParticlePreviewCoordinator.ResolvePPtr(pptrObj, file);

    internal static void TraverseGameObjectHierarchy(GameObject? root, List<GameObject> gameObjects, HashSet<GameObject> visitedGameObjects, List<Component> components, HashSet<Object> hierarchyObjects, CancellationToken cancellationToken = default) =>
        UiAndParticlePreviewCoordinator.TraverseGameObjectHierarchy(root, gameObjects, visitedGameObjects, components, hierarchyObjects, cancellationToken);

    internal static (List<Object> UniqueResolvedObjects, int TotalResolvedCount, List<string> UniqueUnresolvedPPtrs, int TotalUnresolvedCount) DeduplicatePrefabReferences(IEnumerable<Object?> resolvedCandidates, IEnumerable<string> unresolvedCandidates, IReadOnlySet<Object> excludedObjects, CancellationToken cancellationToken = default) =>
        UiAndParticlePreviewCoordinator.DeduplicatePrefabReferences(resolvedCandidates, unresolvedCandidates, excludedObjects, cancellationToken);

    private string FormatPrefab(Object prefab) =>
        UiAndParticlePreviewCoordinator.FormatPrefabCore(prefab, CancellationToken.None);

    internal static string FormatPrefabCore(Object prefab, CancellationToken cancellationToken = default) =>
        UiAndParticlePreviewCoordinator.FormatPrefabCore(prefab, cancellationToken);
}
