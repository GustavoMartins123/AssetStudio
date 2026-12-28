#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio.UseCases;

public sealed record ExternalTypeTreeLoadSummary(
    string SourcePath,
    int LoadedEntryCount,
    int TotalExternalSchemaEntries);

public static class TypeTreeSchemaUseCases
{
    public static ExternalTypeTreeLoadSummary LoadExternalTypeTreeSchema(AssetsManager assetsManager, string schemaPath)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        if (string.IsNullOrWhiteSpace(schemaPath))
            throw new ArgumentException("Schema path is required.", nameof(schemaPath));

        string fullPath = Path.GetFullPath(schemaPath);
        int loaded = assetsManager.LoadExternalTypeTreeSchema(fullPath);
        return new ExternalTypeTreeLoadSummary(
            SourcePath: fullPath,
            LoadedEntryCount: loaded,
            TotalExternalSchemaEntries: assetsManager.TypeTreeStore.ExternalSchemaEntryCount);
    }

    public static TypeTree? FindObjectTypeTree(AssetsManager probeManager, string? serializedEntryName, long pathId)
    {
        ArgumentNullException.ThrowIfNull(probeManager);
        foreach (var sf in probeManager.assetsFileList)
        {
            if (!string.IsNullOrWhiteSpace(serializedEntryName)
                && !string.Equals(sf.fileName, serializedEntryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (sf.ObjectInfoDic.TryGetValue(pathId, out var info)
                && info.serializedType?.m_Type is { m_Nodes.Count: > 0 } tree)
            {
                return tree;
            }
        }

        return null;
    }

    public static TypeTree? ResolveObjectTypeTree(string filePath, string schemaPath, string? serializedEntryName, long pathId)
    {
        using var probeManager = new AssetsManager
        {
            AutoLoadExternalDependencies = false,
            AutoLoadCatalogDependencies = false,
            ReportInputFailures = false,
            LazyLoading = true,
            InstanceLogger = new DummyLogger()
        };
        probeManager.LoadExternalTypeTreeSchema(Path.GetFullPath(schemaPath));
        probeManager.LoadFiles(filePath);
        return FindObjectTypeTree(probeManager, serializedEntryName, pathId);
    }
}
