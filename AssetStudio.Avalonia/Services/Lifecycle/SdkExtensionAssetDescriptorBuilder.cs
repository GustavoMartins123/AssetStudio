#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AssetStudio;
using AssetStudio.Extensions;

namespace AssetStudio.Avalonia.Services.Lifecycle;

internal static class SdkExtensionAssetDescriptorBuilder
{
    internal static List<ExtensionAssetDescriptor> BuildCandidateDescriptors(
        string? assetUniqueId,
        string? displayName,
        string? assetKind,
        ClassIDType classId,
        long pathId,
        string? containerPath,
        string? sourceFileName,
        SerializedFile? serializedFile,
        long payloadLength,
        string? explicitFormatId = null,
        string? fileExtension = null,
        string? externalSourcePath = null)
    {
        string effectiveAssetKind = !string.IsNullOrWhiteSpace(assetKind)
            ? assetKind
            : (classId != ClassIDType.UnknownType ? classId.ToString() : "Asset");
        string effectiveDisplayName = !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : effectiveAssetKind;
        string effectiveAssetId = !string.IsNullOrWhiteSpace(assetUniqueId)
            ? assetUniqueId
            : string.Create(CultureInfo.InvariantCulture, $"{effectiveAssetKind}#{pathId}");

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["assetType"] = effectiveAssetKind,
            ["pathId"] = pathId.ToString(CultureInfo.InvariantCulture),
            ["container"] = containerPath ?? string.Empty,
            ["sourceFile"] = sourceFileName ?? serializedFile?.fileName ?? string.Empty
        };

        if (serializedFile is not null)
        {
            if (!string.IsNullOrWhiteSpace(serializedFile.unityVersion))
            {
                metadata[ExtensionAssetMetadataKeys.UnityVersion] = serializedFile.unityVersion;
            }

            metadata[ExtensionAssetMetadataKeys.SerializedFormatVersion] =
                ((int)serializedFile.header.m_Version).ToString(CultureInfo.InvariantCulture);
            metadata[ExtensionAssetMetadataKeys.Endianness] =
                serializedFile.header.m_Endianess == 0 ? "LittleEndian" : "BigEndian";
        }

        var formatIds = new List<string>(8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFormat(string? fmt)
        {
            if (!string.IsNullOrWhiteSpace(fmt))
            {
                string normalized = fmt.Trim().TrimStart('.').ToLowerInvariant();
                if (normalized.Length > 0 && seen.Add(normalized))
                {
                    formatIds.Add(normalized);
                }
            }
        }

        AddFormat(explicitFormatId);
        AddFormat(fileExtension);
        AddFormat(ExtractExtensionToken(externalSourcePath));
        AddFormat(ExtractExtensionToken(containerPath));
        AddFormat(ExtractExtensionToken(effectiveDisplayName));
        AddFormat(effectiveAssetKind);

        if (classId is ClassIDType.TextAsset or ClassIDType.Shader)
        {
            AddFormat("text");
        }

        AddFormat("binary");
        AddFormat(MetadataSummaryAnalyzerExtension.FormatIdGeneric);

        var descriptors = new List<ExtensionAssetDescriptor>(formatIds.Count);
        for (int i = 0; i < formatIds.Count; i++)
        {
            descriptors.Add(new ExtensionAssetDescriptor(
                AssetId: effectiveAssetId,
                Name: effectiveDisplayName,
                AssetKind: effectiveAssetKind,
                FormatId: formatIds[i],
                ByteLength: payloadLength,
                Metadata: metadata));
        }

        return descriptors;
    }

    internal static string? ExtractExtensionToken(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName))
        {
            return null;
        }

        try
        {
            string ext = Path.GetExtension(pathOrName.Trim());
            return string.IsNullOrWhiteSpace(ext) ? null : ext.TrimStart('.');
        }
        catch
        {
            return null;
        }
    }
}
