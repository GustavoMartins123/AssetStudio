#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal static class SceneLightmapPlanner
{
    public static bool HasHdrpLightCookies(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot.SceneLights is not { Count: > 0 } snapshotLights)
        {
            return false;
        }

        for (int i = 0; i < snapshotLights.Count; i++)
        {
            if (snapshotLights[i].Hdrp?.CookieTextureRef is { IsValid: true })
            {
                return true;
            }
        }
        return false;
    }

    public static void BuildLightmapQueues(
        Scene3DPreviewSnapshot snapshot,
        bool includeInactive,
        out List<Scene3DLightmapEntry> initialQueue,
        out List<Scene3DLightmapEntry>? deferredInactive,
        out HashSet<int> attemptedIndices)
    {
        var activeLmRefs = CollectReferencedLightmapIndices(snapshot, includeInactive: false);
        var allLmRefs = CollectReferencedLightmapIndices(snapshot, includeInactive: true);
        var initialLmRefs = includeInactive ? allLmRefs : activeLmRefs;

        initialQueue = new List<Scene3DLightmapEntry>();
        deferredInactive = null;
        attemptedIndices = new HashSet<int>();

        foreach (var entry in snapshot.Lightmaps)
        {
            if (entry == null || entry.Index < 0 || !entry.ColorLightmap.IsValid)
            {
                continue;
            }
            if (initialLmRefs.Contains(entry.Index))
            {
                initialQueue.Add(entry);
                attemptedIndices.Add(entry.Index);
            }
            else if (allLmRefs.Contains(entry.Index))
            {
                deferredInactive ??= new List<Scene3DLightmapEntry>();
                deferredInactive.Add(entry);
            }
        }
    }

    public static List<Scene3DLightmapEntry>? TakeActivatedLightmaps(
        List<Scene3DLightmapEntry> deferred, IReadOnlyList<Scene3DRenderItem> activated)
    {
        HashSet<int>? indices = null;
        for (int i = 0; i < activated.Count; i++)
        {
            int index = activated[i].LightmapIndex;
            if (index >= 0) (indices ??= []).Add(index);
        }
        if (indices == null) return null;
        List<Scene3DLightmapEntry>? result = null;
        deferred.RemoveAll(entry =>
        {
            if (!indices.Contains(entry.Index)) return false;
            (result ??= []).Add(entry);
            return true;
        });
        return result;
    }

    public static HashSet<int> CollectReferencedLightmapIndices(Scene3DPreviewSnapshot snapshot, bool includeInactive)
    {
        var referenced = new HashSet<int>();
        if (snapshot?.Items == null)
        {
            return referenced;
        }

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item == null || item.IsCollider || item.LightmapIndex < 0)
            {
                continue;
            }
            if (includeInactive || item.IsActive)
            {
                referenced.Add(item.LightmapIndex);
            }
        }
        return referenced;
    }
}
