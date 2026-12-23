#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssetStudio.Editing;

public enum AssetEditCommandKind
{
    ReplaceTextAsset = 0,
    ReplaceTexture2D = 1,
    ModifyMaterialProperty = 2,
    ModifyTransform = 3,
    ModifyMonoBehaviourField = 4,
    ReplaceRawObjectPayload = 5,
    ReplaceAudioClip = 6,
    ModifyAnimationClip = 7,
    GenericSerializedField = 8,
    ModifyManagedReferences = 9
}

public enum EditSupportLevel
{
    Supported = 0,
    Experimental = 1,
    ReadOnly = 2
}

public enum ContainerCompressionKind
{
    Unknown = 0,
    None = 1,
    Lz4 = 2,
    Lz4HC = 3,
    Lzma = 4,
    Lzham = 5,
    Zstd = 6,
    GZip = 7,
    Brotli = 8
}

public enum ContainerStorageKind
{
    Unknown = 0,
    StandaloneSerializedFile = 1,
    UnityFsBundle = 2,
    EncryptedUnityFsReversible = 3,
    EncryptedUnityFsReadOnly = 4,
    LegacyUnityWebOrRaw = 5,
    WebFile = 6,
    SplitArchive = 7,
    StreamingOnly = 8,
    ArchiveContainer = 9
}

public enum AssetEditValidationSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public sealed record AssetEditValidationIssue(
    string Code,
    AssetEditValidationSeverity Severity,
    string Message,
    string? FieldPath = null);

public sealed record GenericSerializedFieldPatch(
    string FieldPath,
    string ValueText,
    string? ExpectedTypeTreeType = null);

/// <summary>
/// Describes a small, explicitly supported Unity value-struct layout that can
/// be edited atomically while preserving the serialized field's surrounding
/// bytes. The contract is intentionally limited to flat float components.
/// </summary>
public readonly record struct StructuredCompositeContract(
    string TypeName,
    IReadOnlyList<string> ComponentNames);

/// <summary>
/// Shared contracts and parsing rules for atomic TypeTree value-struct edits.
/// This helper is used by the workbench and the byte-preserving patcher so the
/// UI text format cannot drift from the writer's validation rules.
/// </summary>
public static class StructuredCompositeValue
{
    private static readonly string[] Vector2Components = { "x", "y" };
    private static readonly string[] Vector3Components = { "x", "y", "z" };
    private static readonly string[] Vector4Components = { "x", "y", "z", "w" };
    private static readonly string[] ColorComponents = { "r", "g", "b", "a" };
    private static readonly string[] RectComponents = { "x", "y", "width", "height" };

    public static bool TryGetContract(
        IReadOnlyList<TypeTreeNode> nodes,
        IReadOnlyList<int> nextSibling,
        int nodeIndex,
        out StructuredCompositeContract contract)
    {
        contract = default;
        if (nodes == null
            || nextSibling == null
            || nextSibling.Count < nodes.Count
            || nodeIndex < 0
            || nodeIndex >= nodes.Count
            || nodeIndex >= nextSibling.Count)
        {
            return false;
        }

        string[]? expectedComponents = nodes[nodeIndex].m_Type switch
        {
            "Vector2f" or "Vector2" => Vector2Components,
            "Vector3f" or "Vector3" => Vector3Components,
            "Vector4f" or "Vector4" => Vector4Components,
            "Quaternionf" or "Quaternion" => Vector4Components,
            "ColorRGBA" or "Color" => ColorComponents,
            "Rectf" or "Rect" => RectComponents,
            _ => null
        };

        if (expectedComponents == null)
        {
            return false;
        }

        int nodeEnd = nextSibling[nodeIndex];
        if (nodeEnd < nodeIndex + 1
            || nodeEnd > nodes.Count
            || nodeEnd - nodeIndex - 1 != expectedComponents.Length)
        {
            return false;
        }

        for (int component = 0; component < expectedComponents.Length; component++)
        {
            TypeTreeNode child = nodes[nodeIndex + 1 + component];
            if (child.m_Type != "float"
                || child.m_Name != expectedComponents[component]
                || nextSibling[nodeIndex + 1 + component] != nodeIndex + 2 + component)
            {
                return false;
            }
        }

        contract = new StructuredCompositeContract(nodes[nodeIndex].m_Type, expectedComponents);
        return true;
    }

    public static bool TryGetContractByComponentNames(
        IReadOnlyList<string> componentNames,
        out StructuredCompositeContract contract)
    {
        contract = default;
        if (componentNames == null)
        {
            return false;
        }

        string[]? expected = componentNames.Count switch
        {
            2 when componentNames.SequenceEqual(Vector2Components, StringComparer.Ordinal) => Vector2Components,
            3 when componentNames.SequenceEqual(Vector3Components, StringComparer.Ordinal) => Vector3Components,
            4 when componentNames.SequenceEqual(Vector4Components, StringComparer.Ordinal) => Vector4Components,
            4 when componentNames.SequenceEqual(ColorComponents, StringComparer.Ordinal) => ColorComponents,
            4 when componentNames.SequenceEqual(RectComponents, StringComparer.Ordinal) => RectComponents,
            _ => null
        };

        if (expected == null)
        {
            return false;
        }

        contract = new StructuredCompositeContract("verified", expected);
        return true;
    }

    public static bool TryParse(
        string? text,
        StructuredCompositeContract contract,
        out float[] values,
        out string error)
    {
        values = Array.Empty<float>();
        error = string.Empty;
        if (contract.ComponentNames == null || contract.ComponentNames.Count == 0)
        {
            error = "The composite contract has no components.";
            return false;
        }

        string[] parts = (text ?? string.Empty).Split(',', StringSplitOptions.None);
        if (parts.Length != contract.ComponentNames.Count)
        {
            error = FormatExpected(contract);
            return false;
        }

        var parsed = new float[contract.ComponentNames.Count];
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i].Trim();
            int equals = part.IndexOf('=');
            if (equals <= 0 || equals != part.LastIndexOf('='))
            {
                error = FormatExpected(contract);
                return false;
            }

            string name = part[..equals].Trim();
            if (!string.Equals(name, contract.ComponentNames[i], StringComparison.Ordinal))
            {
                error = FormatExpected(contract);
                return false;
            }

            string valueText = part[(equals + 1)..].Trim();
            if (!float.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed[i])
                || !float.IsFinite(parsed[i]))
            {
                error = $"'{valueText}' is not a valid finite invariant-culture float for '{name}'.";
                return false;
            }
        }

        values = parsed;
        return true;
    }

    public static bool TryFormat(
        IDictionary? value,
        StructuredCompositeContract contract,
        out string text)
    {
        text = string.Empty;
        if (value == null || value.Count != contract.ComponentNames.Count)
        {
            return false;
        }

        var values = new float[contract.ComponentNames.Count];
        for (int i = 0; i < contract.ComponentNames.Count; i++)
        {
            string name = contract.ComponentNames[i];
            if (!value.Contains(name))
            {
                return false;
            }

            try
            {
                values[i] = Convert.ToSingle(value[name], CultureInfo.InvariantCulture);
                if (!float.IsFinite(values[i]))
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return false;
            }
        }

        text = Format(values, contract);
        return true;
    }

    public static bool Matches(
        IDictionary? value,
        StructuredCompositeContract contract,
        string? expectedText)
    {
        if (!TryParse(expectedText, contract, out float[] expected, out _)
            || value == null
            || value.Count != contract.ComponentNames.Count)
        {
            return false;
        }

        for (int i = 0; i < contract.ComponentNames.Count; i++)
        {
            string name = contract.ComponentNames[i];
            if (!value.Contains(name))
            {
                return false;
            }

            float actual;
            try
            {
                actual = Convert.ToSingle(value[name], CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return false;
            }

            if (BitConverter.SingleToInt32Bits(actual) != BitConverter.SingleToInt32Bits(expected[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static string Format(
        IReadOnlyList<float> values,
        StructuredCompositeContract contract)
    {
        if (values == null || values.Count != contract.ComponentNames.Count)
        {
            throw new ArgumentException("The value count does not match the composite contract.", nameof(values));
        }

        return string.Join(",", Enumerable.Range(0, values.Count).Select(i =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"{contract.ComponentNames[i]}={values[i]:G9}")));
    }

    private static string FormatExpected(StructuredCompositeContract contract) =>
        $"Expected '{FormatComponentNames(contract)}'.";

    private static string FormatComponentNames(StructuredCompositeContract contract) =>
        string.Join(",", contract.ComponentNames.Select(static name => $"{name}=<float>"));
}

/// <summary>
/// Non-throwing parameter carrier for Texture2D replacement validation when inputs have not yet been
/// validated into a <see cref="Texture2DReplacementSpec"/>.
/// </summary>
public sealed record Texture2DEditRequest(
    int Width,
    int Height,
    TextureFormat Format,
    byte[] ImageData,
    int MipCount = 1,
    bool? WriteToStreamedResS = null,
    string? ResSFileName = null)
{
    public Texture2DReplacementSpec ToReplacementSpec() =>
        new(Width, Height, Format, ImageData, MipCount, WriteToStreamedResS, ResSFileName);
}

public sealed class AssetEditTarget
{
    public string ContainerFilePath { get; init; } = string.Empty;
    public string SerializedFileName { get; init; } = string.Empty;
    public long PathId { get; init; }
    public ClassIDType ClassId { get; init; }
    public string AssetName { get; init; } = string.Empty;
    public string ScopedKey { get; init; } = string.Empty;
    public string OriginalObjectSha256 { get; init; } = string.Empty;
    public long OriginalByteSize { get; init; }

    public static AssetEditTarget FromObject(
        Object asset,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.assetsFile == null)
        {
            throw new ArgumentException("Asset is not associated with a SerializedFile.", nameof(asset));
        }

        if (!asset.assetsFile.ObjectInfoDic.TryGetValue(asset.m_PathID, out var info))
        {
            throw new InvalidDataException($"PathID {asset.m_PathID} was not found in '{asset.assetsFile.fileName}'.");
        }

        return FromObjectInfo(
            asset.assetsFile,
            info,
            ExtractAssetName(asset),
            containerFilePath,
            baseDirectory,
            explicitFileScopeKey);
    }

    public static AssetEditTarget FromObjectInfo(
        SerializedFile sourceFile,
        ObjectInfo info,
        string? assetName = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);
        ArgumentNullException.ThrowIfNull(info);

        string resolvedContainerPath = ResolveContainerPath(sourceFile, containerFilePath);
        string fileScopeKey = !string.IsNullOrWhiteSpace(explicitFileScopeKey)
            ? NormalizeScopeKey(explicitFileScopeKey!)
            : ComputeCanonicalFileScopeKey(sourceFile, baseDirectory);
        string scopedKey = string.Create(CultureInfo.InvariantCulture, $"{fileScopeKey}#{info.m_PathID}");

        string sha256 = ComputeObjectSha256(sourceFile, info);

        return new AssetEditTarget
        {
            ContainerFilePath = resolvedContainerPath,
            SerializedFileName = sourceFile.fileName ?? string.Empty,
            PathId = info.m_PathID,
            ClassId = (ClassIDType)info.classID,
            AssetName = assetName ?? string.Empty,
            ScopedKey = scopedKey,
            OriginalObjectSha256 = sha256,
            OriginalByteSize = info.byteSize
        };
    }

    public static string ComputeCanonicalFileScopeKey(SerializedFile file, string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(file);

        string sourcePath = !string.IsNullOrWhiteSpace(file.originalPath)
            ? file.originalPath
            : file.fullName ?? string.Empty;
        string normalizedSource = NormalizeRelativeOrCanonicalPath(sourcePath, baseDirectory);
        string fileName = !string.IsNullOrWhiteSpace(file.fileName)
            ? file.fileName.Trim().Replace('\\', '/')
            : ExtractFileName(normalizedSource);

        StringComparison pathCmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        bool isStandalone = !string.IsNullOrWhiteSpace(file.originalPath)
            && !string.IsNullOrWhiteSpace(file.fullName)
            && string.Equals(
                file.fullName.Replace('\\', '/'),
                file.originalPath.Replace('\\', '/'),
                pathCmp);

        if (string.IsNullOrWhiteSpace(normalizedSource))
        {
            return NormalizeScopeKey(string.IsNullOrWhiteSpace(fileName) ? "unknown" : fileName);
        }

        if (isStandalone
            || string.IsNullOrWhiteSpace(fileName)
            || string.Equals(ExtractFileName(normalizedSource), fileName, pathCmp))
        {
            return NormalizeScopeKey(normalizedSource);
        }

        return NormalizeScopeKey($"{normalizedSource}::{fileName}");
    }

    public static string ExtractAssetName(Object? asset) => asset switch
    {
        GameObject go => go.m_Name ?? string.Empty,
        NamedObject named => named.m_Name ?? string.Empty,
        MonoBehaviour mb => mb.m_Name ?? string.Empty,
        _ => string.Empty
    };

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    internal static string ComputeObjectSha256(SerializedFile sourceFile, ObjectInfo info)
    {
        if (sourceFile.reader != null)
        {
            using var cloned = sourceFile.reader.Clone();
            Stream baseStream = cloned.BaseStream;
            if (baseStream.CanSeek
                && info.byteStart >= 0
                && info.byteStart <= baseStream.Length - info.byteSize)
            {
                return ExternalResourceStreamPatcher.ComputeRangeSha256(baseStream, info.byteStart, info.byteSize);
            }
        }

        byte[] rawBytes = ReadRawObjectBytes(sourceFile, info);
        return ComputeSha256Hex(rawBytes);
    }

    internal static byte[] ReadRawObjectBytes(SerializedFile sourceFile, ObjectInfo info)
    {
        using var ms = new MemoryStream(checked((int)Math.Min(info.byteSize, int.MaxValue)));
        sourceFile.WriteRawObject(info, ms);
        return ms.ToArray();
    }

    private static string ResolveContainerPath(SerializedFile file, string? explicitContainerPath)
    {
        string raw = !string.IsNullOrWhiteSpace(explicitContainerPath)
            ? explicitContainerPath!
            : (!string.IsNullOrWhiteSpace(file.originalPath) ? file.originalPath : file.fullName ?? string.Empty);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(raw);
        }
        catch
        {
            return raw.Trim();
        }
    }

    private static string NormalizeScopeKey(string raw) =>
        string.IsNullOrWhiteSpace(raw) ? "unknown" : raw.Trim().Replace('\\', '/');

    private static string NormalizeRelativeOrCanonicalPath(string path, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        try
        {
            string fullPath = Path.GetFullPath(trimmed);
            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                string fullBase = Path.GetFullPath(baseDirectory);
                string relative = Path.GetRelativePath(fullBase, fullPath);
                if (!string.IsNullOrWhiteSpace(relative)
                    && !relative.StartsWith("..", StringComparison.Ordinal)
                    && !Path.IsPathRooted(relative))
                {
                    return relative.Replace('\\', '/');
                }
            }

            return fullPath.Replace('\\', '/');
        }
        catch
        {
            return trimmed.Replace('\\', '/');
        }
    }

    private static string ExtractFileName(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return string.Empty;
        }

        int slash = normalizedPath.LastIndexOf('/');
        return slash >= 0 ? normalizedPath[(slash + 1)..] : normalizedPath;
    }
}

public sealed class AssetEditStateSnapshot
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly byte[]? _rawBytes;

    public AssetEditStateSnapshot(
        string summary,
        string payloadSha256,
        long byteSize,
        object? typedValue = null,
        string? serializedSnapshotJson = null,
        byte[]? rawBytes = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        Summary = summary ?? string.Empty;
        PayloadSha256 = payloadSha256 ?? string.Empty;
        ByteSize = byteSize;
        TypedValue = typedValue;
        SerializedSnapshotJson = serializedSnapshotJson;
        _rawBytes = rawBytes != null ? (byte[])rawBytes.Clone() : null;
        Metadata = metadata != null
            ? new Dictionary<string, string>(metadata, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public string Summary { get; }
    public string PayloadSha256 { get; }
    public long ByteSize { get; }

    [JsonIgnore]
    public object? TypedValue { get; }

    public string? SerializedSnapshotJson { get; }
    public bool HasRawBytes => _rawBytes != null;
    public IReadOnlyDictionary<string, string> Metadata { get; }

    public byte[]? GetRawBytesCopy() => _rawBytes != null ? (byte[])_rawBytes.Clone() : null;

    public static AssetEditStateSnapshot FromBytes(
        byte[] bytes,
        string summary,
        object? typedValue = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        string? serializedSnapshotJson = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        byte[] clone = (byte[])bytes.Clone();
        return new AssetEditStateSnapshot(
            summary: summary,
            payloadSha256: AssetEditTarget.ComputeSha256Hex(clone),
            byteSize: clone.LongLength,
            typedValue: typedValue ?? clone,
            serializedSnapshotJson: serializedSnapshotJson,
            rawBytes: clone,
            metadata: metadata);
    }

    public static AssetEditStateSnapshot FromTypedValue(
        object? typedValue,
        string summary,
        byte[]? canonicalBytes = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        string? serializedSnapshotJson = null)
    {
        string json = serializedSnapshotJson ?? SerializeSummaryObject(typedValue, summary, metadata);
        byte[] hashSource = canonicalBytes ?? Encoding.UTF8.GetBytes(json);
        return new AssetEditStateSnapshot(
            summary: summary,
            payloadSha256: AssetEditTarget.ComputeSha256Hex(hashSource),
            byteSize: canonicalBytes?.LongLength ?? hashSource.LongLength,
            typedValue: typedValue,
            serializedSnapshotJson: json,
            rawBytes: canonicalBytes,
            metadata: metadata);
    }

    public static AssetEditStateSnapshot CaptureFromObject(
        Object asset,
        SerializedFile sourceFile,
        AssetEditCommandKind kind,
        string? fieldPath = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(sourceFile);

        if (!sourceFile.ObjectInfoDic.TryGetValue(asset.m_PathID, out var info))
        {
            throw new InvalidDataException($"PathID {asset.m_PathID} was not found in '{sourceFile.fileName}'.");
        }

        byte[] rawObjectBytes = AssetEditTarget.ReadRawObjectBytes(sourceFile, info);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["classId"] = asset.type.ToString(),
            ["pathId"] = asset.m_PathID.ToString(CultureInfo.InvariantCulture),
            ["objectByteSize"] = info.byteSize.ToString(CultureInfo.InvariantCulture)
        };

        object? typedSnapshot = null;
        string summary;
        string? snapshotJson = null;

        switch (asset)
        {
            case TextAsset textAsset:
                byte[] scriptCopy = textAsset.m_Script != null ? (byte[])textAsset.m_Script.Clone() : Array.Empty<byte>();
                typedSnapshot = scriptCopy;
                metadata["scriptByteLength"] = scriptCopy.Length.ToString(CultureInfo.InvariantCulture);
                metadata["scriptSha256"] = AssetEditTarget.ComputeSha256Hex(scriptCopy);
                summary = string.Create(CultureInfo.InvariantCulture, $"TextAsset '{textAsset.m_Name}' ({scriptCopy.Length} byte(s))");
                snapshotJson = JsonSerializer.Serialize(new
                {
                    name = textAsset.m_Name ?? string.Empty,
                    scriptByteLength = scriptCopy.Length,
                    scriptSha256 = metadata["scriptSha256"]
                }, SnapshotJsonOptions);
                break;

            case Texture2D tex:
                metadata["width"] = tex.m_Width.ToString(CultureInfo.InvariantCulture);
                metadata["height"] = tex.m_Height.ToString(CultureInfo.InvariantCulture);
                metadata["format"] = tex.m_TextureFormat.ToString();
                metadata["mipCount"] = tex.m_MipCount.ToString(CultureInfo.InvariantCulture);
                metadata["streamed"] = (!string.IsNullOrEmpty(tex.m_StreamData?.path) && tex.m_StreamData.size > 0).ToString();
                summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Texture2D '{tex.m_Name}' ({tex.m_Width}x{tex.m_Height} {tex.m_TextureFormat}, {tex.m_MipCount} mip(s))");
                snapshotJson = JsonSerializer.Serialize(new
                {
                    name = tex.m_Name ?? string.Empty,
                    width = tex.m_Width,
                    height = tex.m_Height,
                    format = tex.m_TextureFormat.ToString(),
                    mipCount = tex.m_MipCount,
                    streamPath = tex.m_StreamData?.path ?? string.Empty
                }, SnapshotJsonOptions);
                break;

            case Material mat:
                metadata["floatCount"] = (mat.m_SavedProperties?.m_Floats?.Length ?? 0).ToString(CultureInfo.InvariantCulture);
                metadata["colorCount"] = (mat.m_SavedProperties?.m_Colors?.Length ?? 0).ToString(CultureInfo.InvariantCulture);
                metadata["texEnvCount"] = (mat.m_SavedProperties?.m_TexEnvs?.Length ?? 0).ToString(CultureInfo.InvariantCulture);
                metadata["customRenderQueue"] = mat.m_CustomRenderQueue.ToString(CultureInfo.InvariantCulture);
                summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Material '{mat.m_Name}' (queue={mat.m_CustomRenderQueue}, floats={metadata["floatCount"]}, colors={metadata["colorCount"]})");
                snapshotJson = JsonSerializer.Serialize(new
                {
                    name = mat.m_Name ?? string.Empty,
                    customRenderQueue = mat.m_CustomRenderQueue,
                    enableInstancingVariants = mat.m_EnableInstancingVariants,
                    doubleSidedGI = mat.m_DoubleSidedGI,
                    floats = mat.m_SavedProperties?.m_Floats?.ToDictionary(static kv => kv.Key, static kv => kv.Value),
                    ints = mat.m_SavedProperties?.m_Ints?.ToDictionary(static kv => kv.Key, static kv => kv.Value),
                    colors = mat.m_SavedProperties?.m_Colors?.ToDictionary(static kv => kv.Key, static kv => new[] { kv.Value.R, kv.Value.G, kv.Value.B, kv.Value.A })
                }, SnapshotJsonOptions);
                break;

            case Transform transform:
                typedSnapshot = new TransformEditSpec
                {
                    LocalRotation = transform.m_LocalRotation,
                    LocalPosition = transform.m_LocalPosition,
                    LocalScale = transform.m_LocalScale
                };
                summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{asset.type} pos=({transform.m_LocalPosition.X:0.###}, {transform.m_LocalPosition.Y:0.###}, {transform.m_LocalPosition.Z:0.###}), scale=({transform.m_LocalScale.X:0.###}, {transform.m_LocalScale.Y:0.###}, {transform.m_LocalScale.Z:0.###})");
                snapshotJson = JsonSerializer.Serialize(new
                {
                    localPosition = new[] { transform.m_LocalPosition.X, transform.m_LocalPosition.Y, transform.m_LocalPosition.Z },
                    localRotation = new[] { transform.m_LocalRotation.X, transform.m_LocalRotation.Y, transform.m_LocalRotation.Z, transform.m_LocalRotation.W },
                    localScale = new[] { transform.m_LocalScale.X, transform.m_LocalScale.Y, transform.m_LocalScale.Z }
                }, SnapshotJsonOptions);
                break;

            case AudioClip audioClip:
                metadata["channels"] = audioClip.m_Channels.ToString(CultureInfo.InvariantCulture);
                metadata["frequency"] = audioClip.m_Frequency.ToString(CultureInfo.InvariantCulture);
                metadata["bitsPerSample"] = audioClip.m_BitsPerSample.ToString(CultureInfo.InvariantCulture);
                metadata["compressionFormat"] = audioClip.m_CompressionFormat.ToString();
                summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"AudioClip '{audioClip.m_Name}' ({audioClip.m_Channels}ch {audioClip.m_Frequency}Hz {audioClip.m_Length:0.###}s)");
                snapshotJson = JsonSerializer.Serialize(new
                {
                    name = audioClip.m_Name ?? string.Empty,
                    channels = audioClip.m_Channels,
                    frequency = audioClip.m_Frequency,
                    bitsPerSample = audioClip.m_BitsPerSample,
                    length = audioClip.m_Length,
                    compressionFormat = audioClip.m_CompressionFormat.ToString()
                }, SnapshotJsonOptions);
                break;

            case AnimationClip animClip:
                metadata["sampleRate"] = animClip.m_SampleRate.ToString(CultureInfo.InvariantCulture);
                metadata["wrapMode"] = animClip.m_WrapMode.ToString(CultureInfo.InvariantCulture);
                metadata["legacy"] = animClip.m_Legacy.ToString();
                summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"AnimationClip '{animClip.m_Name}' ({animClip.m_SampleRate:0.###} fps, legacy={animClip.m_Legacy})");
                snapshotJson = JsonSerializer.Serialize(new
                {
                    name = animClip.m_Name ?? string.Empty,
                    sampleRate = animClip.m_SampleRate,
                    wrapMode = animClip.m_WrapMode,
                    legacy = animClip.m_Legacy
                }, SnapshotJsonOptions);
                break;

            default:
                summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{asset.type} PathID {asset.m_PathID} ({rawObjectBytes.Length} byte(s))");
                break;
        }

        if (!string.IsNullOrWhiteSpace(fieldPath)
            && info.serializedType?.m_Type is { m_Nodes.Count: > 0 } typeTree
            && TypeTreeFieldPatcher.TryReadFieldText(sourceFile, info, typeTree, fieldPath!, out string? currentFieldValue))
        {
            metadata["fieldPath"] = fieldPath!;
            metadata["fieldBeforeValue"] = currentFieldValue ?? string.Empty;
        }

        return new AssetEditStateSnapshot(
            summary: summary,
            payloadSha256: AssetEditTarget.ComputeSha256Hex(rawObjectBytes),
            byteSize: rawObjectBytes.LongLength,
            typedValue: typedSnapshot,
            serializedSnapshotJson: snapshotJson,
            rawBytes: rawObjectBytes,
            metadata: metadata);
    }

    private static string SerializeSummaryObject(
        object? typedValue,
        string summary,
        IReadOnlyDictionary<string, string>? metadata)
    {
        try
        {
            if (typedValue is TransformEditSpec tSpec)
            {
                return JsonSerializer.Serialize(new
                {
                    localPosition = tSpec.LocalPosition.HasValue ? new[] { tSpec.LocalPosition.Value.X, tSpec.LocalPosition.Value.Y, tSpec.LocalPosition.Value.Z } : null,
                    localRotation = tSpec.LocalRotation.HasValue ? new[] { tSpec.LocalRotation.Value.X, tSpec.LocalRotation.Value.Y, tSpec.LocalRotation.Value.Z, tSpec.LocalRotation.Value.W } : null,
                    localScale = tSpec.LocalScale.HasValue ? new[] { tSpec.LocalScale.Value.X, tSpec.LocalScale.Value.Y, tSpec.LocalScale.Value.Z } : null
                }, SnapshotJsonOptions);
            }

            if (typedValue is MaterialEditSpec mSpec)
            {
                return JsonSerializer.Serialize(new
                {
                    colors = mSpec.Colors?.ToDictionary(static kv => kv.Key, static kv => new[] { kv.Value.R, kv.Value.G, kv.Value.B, kv.Value.A }),
                    floats = mSpec.Floats,
                    ints = mSpec.Ints,
                    textures = mSpec.Textures?.Select(static t => new
                    {
                        t.PropertyName,
                        t.FileId,
                        t.PathId,
                        scale = t.Scale.HasValue ? new[] { t.Scale.Value.X, t.Scale.Value.Y } : null,
                        offset = t.Offset.HasValue ? new[] { t.Offset.Value.X, t.Offset.Value.Y } : null
                    }),
                    removeProperties = mSpec.RemoveProperties,
                    shaderPPtr = mSpec.ShaderPPtr.HasValue ? new { mSpec.ShaderPPtr.Value.FileId, mSpec.ShaderPPtr.Value.PathId } : null,
                    mSpec.CustomRenderQueue,
                    mSpec.EnableInstancingVariants,
                    mSpec.DoubleSidedGI,
                    mSpec.AddValidKeywords,
                    mSpec.RemoveValidKeywords
                }, SnapshotJsonOptions);
            }

            if (typedValue is IReadOnlyList<MonoBehaviourFieldPatch> mbPatches)
            {
                return JsonSerializer.Serialize(mbPatches, SnapshotJsonOptions);
            }

            if (typedValue is IReadOnlyList<GenericSerializedFieldPatch> genericPatches)
            {
                return JsonSerializer.Serialize(genericPatches, SnapshotJsonOptions);
            }

            return JsonSerializer.Serialize(new { summary, metadata }, SnapshotJsonOptions);
        }
        catch
        {
            return JsonSerializer.Serialize(new { summary }, SnapshotJsonOptions);
        }
    }
}

public sealed record AssetEditCapabilityQuery(
    ClassIDType ClassId,
    string UnityVersion,
    SerializedFileFormatVersion FormatVersion,
    bool HasTypeTrees,
    ContainerCompressionKind CompressionKind,
    ContainerStorageKind StorageKind,
    AssetEditCommandKind? CommandKind = null,
    bool IsLittleEndian = true,
    BuildTarget TargetPlatform = BuildTarget.StandaloneWindows64,
    bool HasExternalTypeTree = false,
    bool HasUnresolvedExternalTypeTrees = false,
    bool? HasObjectTypeTree = null,
    long ObjectByteOffset = 0,
    long ObjectByteSize = 0,
    long ContainerByteLength = 0)
{
    public string? BundleSignature { get; init; }
    public uint? BundleFormatVersion { get; init; }
    public bool IsMultiLevelLegacyBundle { get; init; }
    public bool HasLearnedOrAssemblySchema { get; init; }
    public bool UsesExternalResources { get; init; }
    public bool RequestsStreamedExternalResource { get; init; }
    public bool Requires32BitMeshIndices { get; init; }
    public bool HasTypeTreeHashes { get; init; }
    public bool HasScriptIdHash { get; init; }
    public int? ScriptTypeIndex { get; init; }

    public static AssetEditCapabilityQuery FromSerializedFile(
        SerializedFile sourceFile,
        ObjectInfo? objectInfo,
        AssetEditCommandKind? commandKind = null,
        ContainerCompressionKind? compressionKind = null,
        ContainerStorageKind? storageKind = null,
        bool hasExternalTypeTree = false)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);

        var profile = UnityFormatProfile.FromSerializedFile(sourceFile);
        bool fileHasTypeTrees = sourceFile.m_Types != null
            && sourceFile.m_Types.Any(static t => t.m_Type is { m_Nodes.Count: > 0 });
        bool objHasTypeTree = objectInfo?.serializedType?.m_Type is { m_Nodes.Count: > 0 };
        bool hasLearnedSchema = !objHasTypeTree
            && objectInfo?.serializedType != null
            && sourceFile.assetsManager?.TypeTreeStore?.GetExactTypeTree(
                objectInfo.serializedType,
                sourceFile.EffectiveVersion,
                sourceFile.buildType) is { m_Nodes.Count: > 0 };
        bool isLittleEndian = !profile.IsBigEndian;

        ContainerCapabilityProbeResult? probe = null;
        if (!string.IsNullOrWhiteSpace(sourceFile.originalPath) && File.Exists(sourceFile.originalPath))
        {
            var probed = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourceFile.originalPath);
            if (probed.StorageKind != ContainerStorageKind.Unknown)
            {
                probe = probed;
            }
        }

        ContainerStorageKind resolvedStorage = storageKind ?? probe?.StorageKind ?? InferStorageKind(sourceFile);
        ContainerCompressionKind resolvedCompression = compressionKind
            ?? probe?.CompressionKind
            ?? (resolvedStorage == ContainerStorageKind.StandaloneSerializedFile
                ? ContainerCompressionKind.None
                : ContainerCompressionKind.Lz4);

        long containerLength = 0;
        try
        {
            if (sourceFile.reader?.BaseStream?.CanSeek == true)
            {
                containerLength = sourceFile.reader.BaseStream.Length;
            }
        }
        catch
        {
            containerLength = 0;
        }

        bool usesExternalResources = sourceFile.assetsManager != null
            && (!sourceFile.assetsManager.resourceFileReaders.IsEmpty
                || !sourceFile.assetsManager.bundleResourceFileReaders.IsEmpty);

        return new AssetEditCapabilityQuery(
            ClassId: objectInfo != null ? (ClassIDType)objectInfo.classID : ClassIDType.UnknownType,
            UnityVersion: sourceFile.unityVersion ?? string.Empty,
            FormatVersion: sourceFile.header.m_Version,
            HasTypeTrees: fileHasTypeTrees,
            CompressionKind: resolvedCompression,
            StorageKind: resolvedStorage,
            CommandKind: commandKind,
            IsLittleEndian: isLittleEndian,
            TargetPlatform: sourceFile.m_TargetPlatform,
            HasExternalTypeTree: hasExternalTypeTree,
            HasUnresolvedExternalTypeTrees: sourceFile.ExternalTypeTreeCount > 0,
            HasObjectTypeTree: objectInfo != null ? objHasTypeTree : null,
            ObjectByteOffset: objectInfo?.byteStart ?? 0,
            ObjectByteSize: objectInfo?.byteSize ?? 0,
            ContainerByteLength: containerLength)
        {
            BundleSignature = probe?.BundleSignature,
            BundleFormatVersion = probe?.BundleFormatVersion,
            IsMultiLevelLegacyBundle = probe?.IsMultiLevelLegacyBundle ?? false,
            HasLearnedOrAssemblySchema = hasLearnedSchema,
            UsesExternalResources = usesExternalResources,
            HasTypeTreeHashes = HasNonZeroHash(objectInfo?.serializedType?.m_OldTypeHash)
                || HasNonZeroHash(objectInfo?.serializedType?.m_TypeTreeHash),
            HasScriptIdHash = HasNonZeroHash(objectInfo?.serializedType?.m_ScriptID),
            ScriptTypeIndex = objectInfo?.serializedType?.m_ScriptTypeIndex
        };
    }

    internal static bool HasNonZeroHash(byte[]? hash)
    {
        if (hash == null || hash.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < hash.Length; i++)
        {
            if (hash[i] != 0)
            {
                return true;
            }
        }
        return false;
    }

    private static ContainerStorageKind InferStorageKind(SerializedFile file)
    {
        string origPath = file.originalPath ?? string.Empty;
        string fullName = file.fullName ?? string.Empty;
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.IsNullOrWhiteSpace(origPath) && File.Exists(origPath))
        {
            var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(origPath);
            if (probe.StorageKind != ContainerStorageKind.Unknown)
            {
                return probe.StorageKind;
            }
        }

        if (!string.IsNullOrWhiteSpace(origPath)
            && !string.IsNullOrWhiteSpace(fullName)
            && string.Equals(origPath.Replace('\\', '/'), fullName.Replace('\\', '/'), cmp))
        {
            return ContainerStorageKind.StandaloneSerializedFile;
        }

        return ContainerStorageKind.UnityFsBundle;
    }
}

public sealed record AssetEditCapabilityAssessment(
    EditSupportLevel SupportLevel,
    string Reason,
    IReadOnlyList<string> InvariantRequirements,
    AssetEditCapabilityQuery Query)
{
    public bool CanWrite => SupportLevel != EditSupportLevel.ReadOnly;
    public bool IsBlocked => SupportLevel == EditSupportLevel.ReadOnly;
}

public sealed record ContainerCapabilityProbeResult(
    string FilePath,
    ContainerStorageKind StorageKind,
    ContainerCompressionKind CompressionKind,
    uint? BundleFormatVersion,
    string? BundleSignature,
    string? ReEncryptProfileId,
    string DiagnosticReason)
{
    public bool IsMultiLevelLegacyBundle { get; init; }
    public string? BundleUnityVersion { get; init; }
    public string? BundleUnityRevision { get; init; }

    public IReadOnlyList<UnityFsCompressionMode> SupportedOutputCompressions =>
        AssetEditCapabilityRegistry.GetSupportedOutputCompressions(
            StorageKind,
            BundleSignature,
            BundleFormatVersion,
            IsMultiLevelLegacyBundle);

    public bool CanRepack => StorageKind switch
    {
        ContainerStorageKind.StandaloneSerializedFile => CompressionKind == ContainerCompressionKind.None,
        ContainerStorageKind.UnityFsBundle or ContainerStorageKind.EncryptedUnityFsReversible =>
            BundleFormatVersion is { } version
            && ((string.Equals(BundleSignature, "UnityFS", StringComparison.Ordinal) && EditFormatCapabilities.SupportsUnityFS(version))
                || (BundleSignature is "UnityWeb" or "UnityRaw" or "TuanjieWeb" && version == 6 && EditFormatCapabilities.SupportsUnityWebOrRaw(version)))
            && AssetEditCapabilityRegistry.SupportsSourceCompression(CompressionKind),
        ContainerStorageKind.LegacyUnityWebOrRaw =>
            !IsMultiLevelLegacyBundle
            && BundleFormatVersion is { } legacyVer
            && legacyVer is >= 1 and <= 4
            && EditFormatCapabilities.SupportsUnityWebOrRaw(legacyVer)
            && BundleSignature is "UnityWeb" or "UnityRaw"
            && AssetEditCapabilityRegistry.SupportsSourceCompression(CompressionKind),
        ContainerStorageKind.SplitArchive =>
            BundleSignature == null
                ? CompressionKind == ContainerCompressionKind.None
                : BundleFormatVersion is { } splitVer
                    && ((string.Equals(BundleSignature, "UnityFS", StringComparison.Ordinal) && EditFormatCapabilities.SupportsUnityFS(splitVer))
                        || (BundleSignature is "UnityWeb" or "UnityRaw" or "TuanjieWeb" && splitVer == 6 && EditFormatCapabilities.SupportsUnityWebOrRaw(splitVer))
                        || (!IsMultiLevelLegacyBundle && BundleSignature is "UnityWeb" or "UnityRaw" && splitVer is >= 1 and <= 4 && EditFormatCapabilities.SupportsUnityWebOrRaw(splitVer)))
                    && AssetEditCapabilityRegistry.SupportsSourceCompression(CompressionKind),
        _ => false
    };
}

/// <summary>
/// Per-asset-class row inside a <see cref="ContainerEditCapabilityMatrix"/> detailing write support,
/// schema requirements, external resource compatibility, and technical rationale.
/// </summary>
public sealed record AssetClassCapabilityEntry(
    ClassIDType ClassId,
    string DisplayName,
    AssetEditCommandKind? PrimaryCommandKind,
    EditSupportLevel SupportLevel,
    bool RequiresTypeTree,
    bool HasRequiredSchema,
    bool SupportsExternalResources,
    string Reason,
    IReadOnlyList<string> InvariantRequirements)
{
    public bool CanWrite => SupportLevel != EditSupportLevel.ReadOnly;
    public bool IsBlocked => SupportLevel == EditSupportLevel.ReadOnly;
}

/// <summary>
/// Centralized 11-dimension capability matrix for a Unity container and SerializedFile, evaluating:
/// (1) Unity version, (2) SerializedFile format version, (3) container signature &amp; format version,
/// (4) platform, (5) endianness, (6) asset class, (7) embedded TypeTree availability,
/// (8) external/learned schema or assembly availability, (9) external resource availability &amp; limits,
/// (10) source and supported output compression codecs, and (11) per-operation support level and diagnostics.
/// </summary>
public sealed record ContainerEditCapabilityMatrix(
    string ContainerFilePath,
    string SerializedFileName,
    string UnityVersion,
    SerializedFileFormatVersion FormatVersion,
    ContainerStorageKind StorageKind,
    string? BundleSignature,
    uint? BundleFormatVersion,
    BuildTarget TargetPlatform,
    bool IsLittleEndian,
    bool HasEmbeddedTypeTrees,
    bool HasExternalOrLearnedSchemas,
    bool HasExternalResources,
    ContainerCompressionKind SourceCompression,
    IReadOnlyList<UnityFsCompressionMode> SupportedOutputCompressions,
    bool CanRepackContainer,
    string ContainerDiagnosticReason,
    IReadOnlyList<AssetClassCapabilityEntry> ClassCapabilities)
{
    public bool IsMultiLevelLegacyBundle { get; init; }
    public bool IsLegacyContainer => StorageKind == ContainerStorageKind.LegacyUnityWebOrRaw;
    public bool HasAnyWritableClass => ClassCapabilities.Any(static c => c.CanWrite);

    public AssetClassCapabilityEntry? GetClassCapability(ClassIDType classId) =>
        ClassCapabilities.FirstOrDefault(c => c.ClassId == classId);

    public AssetClassCapabilityEntry? GetCapabilityByDisplayName(string displayName) =>
        ClassCapabilities.FirstOrDefault(c => string.Equals(c.DisplayName, displayName, StringComparison.OrdinalIgnoreCase));

    public AssetEditCapabilityAssessment AssessOperation(
        ClassIDType classId,
        AssetEditCommandKind? commandKind = null,
        bool? hasObjectTypeTree = null,
        bool? hasExternalTypeTree = null,
        bool? requestsStreamedExternalResource = null,
        bool requires32BitMeshIndices = false,
        AssetEditCapabilityRegistry? registry = null)
    {
        var effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;
        var query = new AssetEditCapabilityQuery(
            ClassId: classId,
            UnityVersion: UnityVersion,
            FormatVersion: FormatVersion,
            HasTypeTrees: HasEmbeddedTypeTrees,
            CompressionKind: SourceCompression,
            StorageKind: StorageKind,
            CommandKind: commandKind,
            IsLittleEndian: IsLittleEndian,
            TargetPlatform: TargetPlatform,
            HasExternalTypeTree: hasExternalTypeTree ?? false,
            HasObjectTypeTree: hasObjectTypeTree,
            ContainerByteLength: StorageKind == ContainerStorageKind.SplitArchive && CanRepackContainer ? 1 : 0)
        {
            BundleSignature = BundleSignature,
            BundleFormatVersion = BundleFormatVersion,
            IsMultiLevelLegacyBundle = IsMultiLevelLegacyBundle,
            HasLearnedOrAssemblySchema = HasExternalOrLearnedSchemas,
            UsesExternalResources = HasExternalResources,
            RequestsStreamedExternalResource = requestsStreamedExternalResource ?? false,
            Requires32BitMeshIndices = requires32BitMeshIndices
        };
        return effectiveRegistry.Assess(query);
    }
}

/// <summary>
/// Central edit capability and invariant-refusal registry. Classifies containers, serialized file
/// formats, engine versions, TypeTree availability, and Unity classes into Supported, Experimental,
/// or ReadOnly, refusing mutations before any bytes are written whenever invariants cannot be guaranteed.
/// </summary>
public sealed class AssetEditCapabilityRegistry
{
    public static AssetEditCapabilityRegistry Default { get; } = new();

    private static readonly UnityFsCompressionMode[] AllBundleOutputCompressions =
    {
        UnityFsCompressionMode.None,
        UnityFsCompressionMode.Lzma,
        UnityFsCompressionMode.Lz4,
        UnityFsCompressionMode.Lz4HC,
        UnityFsCompressionMode.Zstd
    };

    private static readonly UnityFsCompressionMode[] UncompressedOnlyCompressions =
    {
        UnityFsCompressionMode.None
    };

    private static readonly UnityFsCompressionMode[] LzmaOnlyCompressions =
    {
        UnityFsCompressionMode.Lzma
    };

    internal static bool SupportsSourceCompression(ContainerCompressionKind compression) => compression is
        ContainerCompressionKind.None or ContainerCompressionKind.Lz4 or ContainerCompressionKind.Lz4HC or ContainerCompressionKind.Lzma or ContainerCompressionKind.Zstd;

    public static IReadOnlyList<UnityFsCompressionMode> GetSupportedOutputCompressions(
        ContainerStorageKind storageKind,
        string? bundleSignature = null,
        uint? bundleFormatVersion = null,
        bool isMultiLevelLegacyBundle = false)
    {
        switch (storageKind)
        {
            case ContainerStorageKind.StandaloneSerializedFile:
                return UncompressedOnlyCompressions;

            case ContainerStorageKind.LegacyUnityWebOrRaw:
                if (isMultiLevelLegacyBundle)
                {
                    return Array.Empty<UnityFsCompressionMode>();
                }
                if (bundleFormatVersion.HasValue
                    && (bundleFormatVersion.Value is < 1 or > 4 || !EditFormatCapabilities.SupportsUnityWebOrRaw(bundleFormatVersion.Value)))
                {
                    return Array.Empty<UnityFsCompressionMode>();
                }
                if (string.Equals(bundleSignature, "UnityRaw", StringComparison.Ordinal))
                {
                    return UncompressedOnlyCompressions;
                }
                if (string.Equals(bundleSignature, "UnityWeb", StringComparison.Ordinal))
                {
                    return LzmaOnlyCompressions;
                }
                return Array.Empty<UnityFsCompressionMode>();

            case ContainerStorageKind.UnityFsBundle:
            case ContainerStorageKind.EncryptedUnityFsReversible:
                if (bundleFormatVersion.HasValue)
                {
                    bool validUnityFs = (string.IsNullOrEmpty(bundleSignature) || string.Equals(bundleSignature, "UnityFS", StringComparison.Ordinal))
                        && EditFormatCapabilities.SupportsUnityFS(bundleFormatVersion.Value);
                    bool validV6Legacy = bundleSignature is "UnityWeb" or "UnityRaw" or "TuanjieWeb"
                        && bundleFormatVersion.Value == 6
                        && EditFormatCapabilities.SupportsUnityWebOrRaw(bundleFormatVersion.Value);
                    if (!validUnityFs && !validV6Legacy)
                    {
                        return Array.Empty<UnityFsCompressionMode>();
                    }
                }
                return AllBundleOutputCompressions;

            case ContainerStorageKind.SplitArchive:
                if (string.IsNullOrEmpty(bundleSignature))
                {
                    return UncompressedOnlyCompressions;
                }
                if (bundleSignature is "UnityWeb" or "UnityRaw" && bundleFormatVersion is >= 1 and <= 4)
                {
                    return GetSupportedOutputCompressions(
                        ContainerStorageKind.LegacyUnityWebOrRaw,
                        bundleSignature,
                        bundleFormatVersion,
                        isMultiLevelLegacyBundle);
                }
                return GetSupportedOutputCompressions(
                    ContainerStorageKind.UnityFsBundle,
                    bundleSignature,
                    bundleFormatVersion,
                    isMultiLevelLegacyBundle);

            default:
                return Array.Empty<UnityFsCompressionMode>();
        }
    }

    private static readonly string[] CoreSerializedFileInvariants =
    {
        "Preserve SerializedFile header layout (formats 2-3, 5-23, 26, 28), byte order, and exact m_FileSize.",
        "Preserve format-required object alignment and zero-only inter-object padding.",
        "Keep every unaffected object PathID, ClassID, ByteSize, and raw payload bit-for-bit identical.",
        "Preserve m_Externals and all PPtr references across unaffected objects."
    };

    private static readonly string[] UnityFsBundleInvariants =
    {
        "Preserve container signature (UnityFS/UnityWeb/UnityRaw/TuanjieWeb), format version (v6-v9), directory entry order, flags, and inter-entry alignment.",
        "Re-read repacked bundle blocks and verify every untouched directory entry byte-for-byte."
    };

    private static readonly string[] LegacyBundleInvariants =
    {
        "Preserve legacy UnityWeb/UnityRaw v1-v4 signature, format version, single-level compression (LZMA for UnityWeb, None for UnityRaw), and directory order.",
        "Validate 32-bit header/level/entry bounds and verify every untouched directory entry byte-for-byte on read-back."
    };

    private static readonly string[] TypeTreeInvariants =
    {
        "Require complete TypeTree layout for the target object; never drop unknown trailing fields.",
        "Verify exact TypeTree byte consumption matches object byteSize before and after mutation."
    };

    public AssetEditCapabilityAssessment Assess(
        ClassIDType classId,
        string unityVersion,
        SerializedFileFormatVersion formatVersion,
        bool hasTypeTrees,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind,
        AssetEditCommandKind? commandKind = null,
        bool isLittleEndian = true,
        BuildTarget targetPlatform = BuildTarget.StandaloneWindows64,
        bool hasExternalTypeTree = false,
        long objectByteOffset = 0,
        long objectByteSize = 0,
        long containerByteLength = 0)
    {
        var query = new AssetEditCapabilityQuery(
            ClassId: classId,
            UnityVersion: unityVersion ?? string.Empty,
            FormatVersion: formatVersion,
            HasTypeTrees: hasTypeTrees,
            CompressionKind: compressionKind,
            StorageKind: storageKind,
            CommandKind: commandKind,
            IsLittleEndian: isLittleEndian,
            TargetPlatform: targetPlatform,
            HasExternalTypeTree: hasExternalTypeTree,
            ObjectByteOffset: objectByteOffset,
            ObjectByteSize: objectByteSize,
            ContainerByteLength: containerByteLength);
        return Assess(query);
    }

    public AssetEditCapabilityAssessment AssessSerializedFileObject(
        SerializedFile sourceFile,
        ObjectInfo? objectInfo,
        AssetEditCommandKind? commandKind = null,
        ContainerCompressionKind? compressionKind = null,
        ContainerStorageKind? storageKind = null,
        bool hasExternalTypeTree = false)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);

        ContainerCapabilityProbeResult? probe = null;
        if (!string.IsNullOrWhiteSpace(sourceFile.originalPath) && File.Exists(sourceFile.originalPath))
        {
            probe = ProbeContainerCapabilities(sourceFile.originalPath);
        }

        ContainerStorageKind? resolvedStorage = storageKind ?? (probe is { StorageKind: not ContainerStorageKind.Unknown } ? probe.StorageKind : null);
        ContainerCompressionKind? resolvedCompression = compressionKind ?? (probe is { StorageKind: not ContainerStorageKind.Unknown } ? probe.CompressionKind : null);

        var query = AssetEditCapabilityQuery.FromSerializedFile(
            sourceFile,
            objectInfo,
            commandKind,
            resolvedCompression,
            resolvedStorage,
            hasExternalTypeTree);
        if (probe != null)
        {
            query = query with
            {
                BundleSignature = probe.BundleSignature,
                BundleFormatVersion = probe.BundleFormatVersion,
                IsMultiLevelLegacyBundle = probe.IsMultiLevelLegacyBundle
            };
        }
        if (sourceFile.HasMismatchedSharedTreeVersion)
            return Refused(query, "The tthm encoding does not match this shared TypeTree format.", TypeTreeInvariants);
        return Assess(query);
    }

    public ContainerEditCapabilityMatrix BuildContainerMatrix(
        SerializedFile sourceFile,
        ContainerCapabilityProbeResult? containerProbe = null,
        bool hasExternalSchemaOrAssembly = false,
        bool? hasExternalResources = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);

        ContainerCapabilityProbeResult probe = containerProbe
            ?? (!string.IsNullOrWhiteSpace(sourceFile.originalPath) && File.Exists(sourceFile.originalPath)
                ? ProbeContainerCapabilities(sourceFile.originalPath)
                : new ContainerCapabilityProbeResult(
                    sourceFile.originalPath ?? sourceFile.fullName ?? string.Empty,
                    ContainerStorageKind.StandaloneSerializedFile,
                    ContainerCompressionKind.None,
                    null,
                    null,
                    null,
                    "In-memory or unprobed Unity SerializedFile."));

        var profile = UnityFormatProfile.FromSerializedFile(sourceFile);
        bool hasEmbeddedTypeTrees = sourceFile.IsTypeTreeEnabled
            && sourceFile.m_Types != null
            && sourceFile.m_Types.Any(static t => t.m_Type is { m_Nodes.Count: > 0 });
        bool hasStoreSchemas = hasExternalSchemaOrAssembly
            || sourceFile.ExternalSchemaAttachedCount > 0
            || (sourceFile.assetsManager?.TypeTreeStore?.HasAnySchemas ?? false);
        bool resolvedHasExternalResources = hasExternalResources
            ?? (sourceFile.assetsManager != null
                && (!sourceFile.assetsManager.resourceFileReaders.IsEmpty
                    || !sourceFile.assetsManager.bundleResourceFileReaders.IsEmpty));

        return BuildContainerMatrix(
            probe,
            sourceFile.unityVersion ?? string.Empty,
            sourceFile.header.m_Version,
            sourceFile.m_TargetPlatform,
            !profile.IsBigEndian,
            hasEmbeddedTypeTrees,
            hasStoreSchemas,
            resolvedHasExternalResources,
            sourceFile.fileName ?? string.Empty);
    }

    public ContainerEditCapabilityMatrix BuildContainerMatrix(
        ContainerCapabilityProbeResult containerProbe,
        string unityVersion,
        SerializedFileFormatVersion formatVersion,
        BuildTarget targetPlatform,
        bool isLittleEndian,
        bool hasEmbeddedTypeTrees,
        bool hasExternalOrLearnedSchemas = false,
        bool hasExternalResources = false,
        string serializedFileName = "")
    {
        ArgumentNullException.ThrowIfNull(containerProbe);

        bool isTuanjie = TuanjieDetector.TryParseTuanjieVersion(unityVersion, out _);
        int[] parsedVersion = TryParseEngineVersionComponents(unityVersion, isTuanjie);
        var profile = new UnityFormatProfile(formatVersion, parsedVersion, targetPlatform, !isLittleEndian, isTuanjie);

        var supportedOutputs = containerProbe.SupportedOutputCompressions;
        long effectiveContainerLen = containerProbe.StorageKind == ContainerStorageKind.SplitArchive && containerProbe.CanRepack ? 1L : 0L;

        AssetClassCapabilityEntry BuildEntry(
            ClassIDType classId,
            string displayName,
            AssetEditCommandKind? commandKind,
            bool requiresTypeTree,
            bool supportsExternalRes)
        {
            var query = new AssetEditCapabilityQuery(
                ClassId: classId,
                UnityVersion: unityVersion ?? string.Empty,
                FormatVersion: formatVersion,
                HasTypeTrees: hasEmbeddedTypeTrees,
                CompressionKind: containerProbe.CompressionKind,
                StorageKind: containerProbe.StorageKind,
                CommandKind: commandKind,
                IsLittleEndian: isLittleEndian,
                TargetPlatform: targetPlatform,
                HasExternalTypeTree: hasExternalOrLearnedSchemas,
                ContainerByteLength: effectiveContainerLen)
            {
                BundleSignature = containerProbe.BundleSignature,
                BundleFormatVersion = containerProbe.BundleFormatVersion,
                IsMultiLevelLegacyBundle = containerProbe.IsMultiLevelLegacyBundle,
                HasLearnedOrAssemblySchema = hasExternalOrLearnedSchemas,
                UsesExternalResources = hasExternalResources
            };

            var assessment = Assess(query);
            bool hasSchema = !requiresTypeTree || hasEmbeddedTypeTrees || hasExternalOrLearnedSchemas;
            return new AssetClassCapabilityEntry(
                ClassId: classId,
                DisplayName: displayName,
                PrimaryCommandKind: commandKind,
                SupportLevel: assessment.SupportLevel,
                RequiresTypeTree: requiresTypeTree,
                HasRequiredSchema: hasSchema,
                SupportsExternalResources: supportsExternalRes,
                Reason: assessment.Reason,
                InvariantRequirements: assessment.InvariantRequirements);
        }

        var entries = new[]
        {
            BuildEntry(ClassIDType.TextAsset, "TextAsset", AssetEditCommandKind.ReplaceTextAsset, requiresTypeTree: false, supportsExternalRes: false),
            BuildEntry(ClassIDType.Texture2D, "Texture2D", AssetEditCommandKind.ReplaceTexture2D, requiresTypeTree: false, supportsExternalRes: profile.IsStrippedVersion || profile.HasTextureStreamData),
            BuildEntry(ClassIDType.AudioClip, "AudioClip", AssetEditCommandKind.ReplaceAudioClip, requiresTypeTree: false, supportsExternalRes: profile.IsStrippedVersion || profile.HasAudioClipV5 || profile.HasAudioClipStreamField),
            BuildEntry(ClassIDType.Mesh, "Mesh", commandKind: null, requiresTypeTree: false, supportsExternalRes: profile.IsStrippedVersion || profile.HasMeshStreamData),
            BuildEntry(ClassIDType.Material, "Material", AssetEditCommandKind.ModifyMaterialProperty, requiresTypeTree: false, supportsExternalRes: false),
            BuildEntry(ClassIDType.AnimationClip, "AnimationClip", AssetEditCommandKind.ModifyAnimationClip, requiresTypeTree: false, supportsExternalRes: false),
            BuildEntry(ClassIDType.MonoBehaviour, "MonoBehaviour", AssetEditCommandKind.ModifyMonoBehaviourField, requiresTypeTree: true, supportsExternalRes: false),
            BuildEntry(ClassIDType.Transform, "Transform", AssetEditCommandKind.ModifyTransform, requiresTypeTree: false, supportsExternalRes: false),
            BuildEntry(ClassIDType.GameObject, "GameObject", commandKind: null, requiresTypeTree: false, supportsExternalRes: false),
            BuildEntry(ClassIDType.MonoBehaviour, "ManagedReference", AssetEditCommandKind.ModifyManagedReferences, requiresTypeTree: true, supportsExternalRes: false),
            BuildEntry(ClassIDType.UnknownType, "Generic TypeTree", AssetEditCommandKind.GenericSerializedField, requiresTypeTree: true, supportsExternalRes: false)
        };

        return new ContainerEditCapabilityMatrix(
            ContainerFilePath: containerProbe.FilePath,
            SerializedFileName: serializedFileName,
            UnityVersion: unityVersion ?? string.Empty,
            FormatVersion: formatVersion,
            StorageKind: containerProbe.StorageKind,
            BundleSignature: containerProbe.BundleSignature,
            BundleFormatVersion: containerProbe.BundleFormatVersion,
            TargetPlatform: targetPlatform,
            IsLittleEndian: isLittleEndian,
            HasEmbeddedTypeTrees: hasEmbeddedTypeTrees,
            HasExternalOrLearnedSchemas: hasExternalOrLearnedSchemas,
            HasExternalResources: hasExternalResources,
            SourceCompression: containerProbe.CompressionKind,
            SupportedOutputCompressions: supportedOutputs,
            CanRepackContainer: containerProbe.CanRepack,
            ContainerDiagnosticReason: containerProbe.DiagnosticReason,
            ClassCapabilities: entries)
        {
            IsMultiLevelLegacyBundle = containerProbe.IsMultiLevelLegacyBundle
        };
    }

    public AssetEditCapabilityAssessment Assess(AssetEditCapabilityQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        // 1. Corrupt, negative, or out-of-bounds object layout
        if (query.ObjectByteOffset < 0 || query.ObjectByteSize < 0)
        {
            return Refused(
                query,
                $"Object bounds are negative (offset={query.ObjectByteOffset}, size={query.ObjectByteSize}); refusing write to prevent corruption.",
                CoreSerializedFileInvariants);
        }

        if (query.ContainerByteLength > 0)
        {
            if ((query.ObjectByteOffset > 0 && query.ObjectByteSize == 0)
                || query.ObjectByteSize > query.ContainerByteLength
                || query.ObjectByteOffset > query.ContainerByteLength - query.ObjectByteSize)
            {
                return Refused(
                    query,
                    $"Object range [{query.ObjectByteOffset}..{query.ObjectByteOffset + query.ObjectByteSize}) is empty or exceeds container length ({query.ContainerByteLength} bytes).",
                    CoreSerializedFileInvariants);
            }
        }

        // 2. Endianness invariant
        if (!query.IsLittleEndian && !SupportsBigEndianQuery(query))
        {
            return Refused(
                query,
                "Big-endian SerializedFile editing is not supported for this format or asset type; refusing write to preserve byte-order invariants.",
                CoreSerializedFileInvariants);
        }

        // 3. Storage kind & container format/signature invariant
        switch (query.StorageKind)
        {
            case ContainerStorageKind.StandaloneSerializedFile:
                break;

            case ContainerStorageKind.UnityFsBundle:
            case ContainerStorageKind.EncryptedUnityFsReversible:
                if (query.BundleFormatVersion.HasValue)
                {
                    bool validUnityFs = (string.IsNullOrEmpty(query.BundleSignature) || string.Equals(query.BundleSignature, "UnityFS", StringComparison.Ordinal))
                        && EditFormatCapabilities.SupportsUnityFS(query.BundleFormatVersion.Value);
                    bool validV6 = query.BundleSignature is "UnityWeb" or "UnityRaw" or "TuanjieWeb"
                        && query.BundleFormatVersion.Value == 6
                        && EditFormatCapabilities.SupportsUnityWebOrRaw(query.BundleFormatVersion.Value);
                    if (!validUnityFs && !validV6)
                    {
                        return Refused(
                            query,
                            $"Bundle format '{query.BundleSignature ?? "UnityFS"}' v{query.BundleFormatVersion.Value} is ReadOnly; supported writable bundle versions are UnityFS v6-v9 and UnityWeb/UnityRaw v1-v4/v6.",
                            UnityFsBundleInvariants);
                    }
                }
                break;

            case ContainerStorageKind.LegacyUnityWebOrRaw:
                if (query.IsMultiLevelLegacyBundle)
                {
                    return Refused(
                        query,
                        $"Multi-level streaming legacy {query.BundleSignature ?? "UnityWeb/UnityRaw"} bundles are ReadOnly; only single-level legacy bundles support verified repacking.",
                        LegacyBundleInvariants);
                }
                if (query.BundleFormatVersion.HasValue
                    && (query.BundleFormatVersion.Value is < 1 or > 4 || !EditFormatCapabilities.SupportsUnityWebOrRaw(query.BundleFormatVersion.Value)))
                {
                    return Refused(
                        query,
                        $"Legacy {query.BundleSignature ?? "UnityWeb/UnityRaw"} v{query.BundleFormatVersion.Value} bundle format is ReadOnly; supported legacy versions are v1-v4 (and v6).",
                        LegacyBundleInvariants);
                }
                if (string.Equals(query.BundleSignature, "UnityRaw", StringComparison.Ordinal)
                    && query.CompressionKind != ContainerCompressionKind.None)
                {
                    return Refused(
                        query,
                        $"Legacy UnityRaw bundles only support uncompressed (None) storage (got {query.CompressionKind}).",
                        LegacyBundleInvariants);
                }
                if (string.Equals(query.BundleSignature, "UnityWeb", StringComparison.Ordinal)
                    && query.CompressionKind != ContainerCompressionKind.Lzma)
                {
                    return Refused(
                        query,
                        $"Legacy UnityWeb bundles only support LZMA-alone storage (got {query.CompressionKind}).",
                        LegacyBundleInvariants);
                }
                if (string.IsNullOrEmpty(query.BundleSignature)
                    && query.CompressionKind is not (ContainerCompressionKind.None or ContainerCompressionKind.Lzma))
                {
                    return Refused(
                        query,
                        $"Legacy UnityWeb/UnityRaw bundles only support None (UnityRaw) or LZMA (UnityWeb) compression (got {query.CompressionKind}).",
                        LegacyBundleInvariants);
                }
                break;

            case ContainerStorageKind.SplitArchive:
                if (query.ContainerByteLength <= 0)
                    return Refused(query, "Split editing requires the complete, reassembled SerializedFile.", CoreSerializedFileInvariants);
                if (query.IsMultiLevelLegacyBundle)
                    return Refused(query, "Split archive wraps a multi-level legacy bundle, which is ReadOnly.", LegacyBundleInvariants);
                break;

            case ContainerStorageKind.StreamingOnly:
                return Refused(
                    query,
                    "Streaming-only containers do not support safe full-container verification and rewriting; marked ReadOnly.",
                    UnityFsBundleInvariants);

            case ContainerStorageKind.EncryptedUnityFsReadOnly:
                return Refused(
                    query,
                    "Container is encrypted by a read-only decryption provider without reversible re-encryption support; marked ReadOnly.",
                    UnityFsBundleInvariants);

            case ContainerStorageKind.WebFile:
            case ContainerStorageKind.ArchiveContainer:
            case ContainerStorageKind.Unknown:
            default:
                return Refused(
                    query,
                    $"Container storage kind '{query.StorageKind}' has no verified invariant-preserving writer; marked ReadOnly.",
                    UnityFsBundleInvariants);
        }

        // 4. Compression kind invariant
        if (query.StorageKind == ContainerStorageKind.StandaloneSerializedFile
            && query.CompressionKind != ContainerCompressionKind.None)
        {
            return Refused(
                query,
                $"Standalone SerializedFile cannot use container compression '{query.CompressionKind}'; expected None.",
                CoreSerializedFileInvariants);
        }

        if (!SupportsSourceCompression(query.CompressionKind))
            return Refused(query, $"Compression '{query.CompressionKind}' is not supported for verified repacking.",
                UnityFsBundleInvariants);

        // 5. SerializedFile format version invariant
        if (!EditFormatCapabilities.SupportsSerializedFile(query.FormatVersion))
        {
            return Refused(
                query,
                $"SerializedFile format version {(uint)query.FormatVersion} ({query.FormatVersion}) is ReadOnly; verified object patching supports formats 2-3, 5-23, 26, and 28.",
                CoreSerializedFileInvariants);
        }

        // 6. Platform & Unity engine version invariants
        if (query.TargetPlatform == BuildTarget.NoTarget)
        {
            return Refused(
                query,
                $"Target platform '{query.TargetPlatform}' is ReadOnly; editor platform layouts are refused to prevent prefix misalignment.",
                CoreSerializedFileInvariants);
        }

        if (query.TargetPlatform == BuildTarget.UnknownPlatform
            && query.FormatVersion >= SerializedFileFormatVersion.Unknown_8)
        {
            return Refused(
                query,
                $"Target platform '{query.TargetPlatform}' is ReadOnly for format {(uint)query.FormatVersion}; unknown platform layouts are refused.",
                CoreSerializedFileInvariants);
        }

        if (!EditFormatCapabilities.SupportsEngine(query.UnityVersion, query.FormatVersion, out bool isTuanjie))
        {
            return Refused(
                query,
                $"Unity version '{query.UnityVersion}' is stripped or incompatible with serialized format {(uint)query.FormatVersion} for editing.",
                CoreSerializedFileInvariants);
        }

        int[] versionComponents = TryParseEngineVersionComponents(query.UnityVersion, isTuanjie);
        var profile = new UnityFormatProfile(
            query.FormatVersion,
            versionComponents,
            query.TargetPlatform,
            isBigEndian: !query.IsLittleEndian,
            isTuanjie: isTuanjie);

        bool effectiveHasTypeTree = (query.HasObjectTypeTree ?? query.HasTypeTrees)
            || query.HasExternalTypeTree
            || query.HasLearnedOrAssemblySchema;

        var invariants = new List<string>(CoreSerializedFileInvariants);
        if (profile.MetadataAtEnd)
        {
            invariants.Add($"Preserve legacy format {(uint)query.FormatVersion} trailing metadata layout at end of file.");
        }
        if (query.StorageKind is ContainerStorageKind.UnityFsBundle or ContainerStorageKind.EncryptedUnityFsReversible)
        {
            invariants.AddRange(UnityFsBundleInvariants);
        }
        else if (query.StorageKind == ContainerStorageKind.LegacyUnityWebOrRaw)
        {
            invariants.AddRange(LegacyBundleInvariants);
        }
        if (query.CompressionKind == ContainerCompressionKind.Lzma)
        {
            invariants.Add(query.StorageKind == ContainerStorageKind.LegacyUnityWebOrRaw
                ? "Legacy UnityWeb bundles preserve LZMA-alone single-level compression."
                : "LZMA source bundles preserve LZMA compression by default or can be repacked into verified UnityFS None/LZ4/LZ4HC/Zstd blocks.");
        }
        else if (query.CompressionKind == ContainerCompressionKind.Zstd)
        {
            invariants.Add("Zstd source bundles preserve Zstd compression by default or can be repacked into verified UnityFS None/LZMA/LZ4/LZ4HC blocks.");
        }

        // 7. Command- and class-specific invariants
        if (query.CommandKind.HasValue)
        {
            return AssessCommandCapability(query, profile, effectiveHasTypeTree, isTuanjie, invariants);
        }

        return AssessClassCapability(query, profile, effectiveHasTypeTree, isTuanjie, invariants);
    }

    public static ContainerCapabilityProbeResult ProbeContainerCapabilities(string containerFilePath)
    {
        if (string.IsNullOrWhiteSpace(containerFilePath))
        {
            return new ContainerCapabilityProbeResult(
                string.Empty,
                ContainerStorageKind.Unknown,
                ContainerCompressionKind.Unknown,
                null,
                null,
                null,
                "Container file path is empty.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(containerFilePath);
        }
        catch (Exception ex)
        {
            return new ContainerCapabilityProbeResult(
                containerFilePath,
                ContainerStorageKind.Unknown,
                ContainerCompressionKind.Unknown,
                null,
                null,
                null,
                $"Invalid container path: {ex.Message}");
        }

        string fileName = Path.GetFileName(fullPath);
        if (UnitySplitArchive.IsFragment(fileName))
        {
            try
            {
                using var split = UnitySplitArchive.Open(fullPath);
                return split.Probe();
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {
                return new ContainerCapabilityProbeResult(fullPath, ContainerStorageKind.SplitArchive,
                    ContainerCompressionKind.Unknown, null, null, null, e.Message);
            }
        }

        if (!File.Exists(fullPath))
        {
            return new ContainerCapabilityProbeResult(
                fullPath,
                ContainerStorageKind.Unknown,
                ContainerCompressionKind.Unknown,
                null,
                null,
                null,
                $"Container file does not exist on disk: '{fullPath}'.");
        }

        using var fs = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var plainReader = FileReader.OpenPlain(fullPath, fs);

        switch (plainReader.FileType)
        {
            case FileType.AssetsFile:
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.StandaloneSerializedFile,
                    ContainerCompressionKind.None,
                    null,
                    null,
                    null,
                    "Standalone Unity SerializedFile.");

            case FileType.BundleFile:
                return ProbePlainBundleHeader(fullPath, fs, reEncryptProfileId: null, isEncrypted: false);

            case FileType.WebFile:
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.WebFile,
                    ContainerCompressionKind.None,
                    null,
                    "UnityWebData1.0",
                    null,
                    "Unity WebFile container is ReadOnly.");

            case FileType.GZipFile:
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.ArchiveContainer,
                    ContainerCompressionKind.GZip,
                    null,
                    null,
                    null,
                    "GZip-compressed container is ReadOnly.");

            case FileType.BrotliFile:
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.ArchiveContainer,
                    ContainerCompressionKind.Brotli,
                    null,
                    null,
                    null,
                    "Brotli-compressed container is ReadOnly.");

            case FileType.ZipFile:
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.ArchiveContainer,
                    ContainerCompressionKind.Unknown,
                    null,
                    null,
                    null,
                    "ZIP archive container is ReadOnly.");
        }

        // Check if encrypted with a known decryption profile
        if (DecryptionHelper.TryFindMatchingProfile(fullPath, out DecryptionProfile? matchedProfile, out string? appliedProviderId))
        {
            if (matchedProfile != null && SymmetricBundleEncryptor.CanEncrypt(matchedProfile, out _))
            {
                fs.Position = 0;
                using Stream? decrypted = DecryptionHelper.CheckAndDecryptStream(fs, fullPath, out _, out _);
                if (decrypted != null && !ReferenceEquals(decrypted, fs))
                {
                    return ProbePlainBundleHeader(fullPath, decrypted, matchedProfile.Id, isEncrypted: true);
                }
            }

            return new ContainerCapabilityProbeResult(
                fullPath,
                ContainerStorageKind.EncryptedUnityFsReadOnly,
                ContainerCompressionKind.Unknown,
                null,
                null,
                null,
                $"Encrypted container handled by read-only provider '{appliedProviderId ?? matchedProfile?.Id ?? "unknown"}'.");
        }

        return new ContainerCapabilityProbeResult(
            fullPath,
            ContainerStorageKind.Unknown,
            ContainerCompressionKind.Unknown,
            null,
            null,
            null,
            "Unrecognized or encrypted container format.");
    }

    private static ContainerCapabilityProbeResult ProbePlainBundleHeader(
        string fullPath,
        Stream stream,
        string? reEncryptProfileId,
        bool isEncrypted)
    {
        stream.Position = 0;
        var reader = new EndianBinaryReader(stream, EndianType.BigEndian);
        string signature = reader.ReadStringToNull();
        if (signature == "UnityArchive")
        {
            long archiveStart = stream.Position - 13;
            long availableLength = stream.CanSeek ? stream.Length - archiveStart : -1;
            uint firstU32;
            try
            {
                firstU32 = reader.ReadUInt32();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.ArchiveContainer,
                    ContainerCompressionKind.Unknown,
                    null,
                    signature,
                    reEncryptProfileId,
                    $"UnityArchive container is ReadOnly ({ex.Message}).");
            }

            if (BundleFile.IsUnityArchiveV6PlusLayout(stream, archiveStart, availableLength, firstU32))
            {
                string archUnityVersion = reader.ReadStringToNull();
                string archUnityRevision = reader.ReadStringToNull();
                ContainerCompressionKind compressionKind = ContainerCompressionKind.Unknown;
                string detail = $"UnityArchive v{firstU32} container is ReadOnly.";
                try
                {
                    stream.Position = 0;
                    using var plain = FileReader.OpenPlain(fullPath, new SubStream(stream, 0, stream.Length, leaveOpen: true));
                    using var bundle = BundleFile.OpenForMetadataProbe(plain, UnityFsBundleRepacker.UnlimitedReaderLimits, validateEditLayout: false);
                    compressionKind = ClassifyUnityFsCompression(bundle, out _);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or OverflowException)
                {
                    detail = $"UnityArchive v{firstU32} container is ReadOnly ({ex.Message}).";
                }

                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.ArchiveContainer,
                    compressionKind,
                    firstU32,
                    signature,
                    reEncryptProfileId,
                    detail)
                {
                    BundleUnityVersion = archUnityVersion,
                    BundleUnityRevision = archUnityRevision
                };
            }

            try
            {
                if (BundleFile.TryResolveUnityArchiveV5HeaderOffset(reader, archiveStart, availableLength, firstU32, out long headerOffset))
                {
                    stream.Position = checked(archiveStart + headerOffset);
                    uint formatVersion = reader.ReadUInt32();
                    string archUnityVersion = reader.ReadStringToNull();
                    string archUnityRevision = reader.ReadStringToNull();
                    ContainerCompressionKind compressionKind = ContainerCompressionKind.Unknown;
                    string detail;
                    if (formatVersion != 5)
                    {
                        detail = $"UnityArchive format version {formatVersion} is not supported (ReadOnly).";
                    }
                    else
                    {
                        detail = "UnityArchive v5 container is ReadOnly.";
                        try
                        {
                            stream.Position = 0;
                            using var plain = FileReader.OpenPlain(fullPath, new SubStream(stream, 0, stream.Length, leaveOpen: true));
                            using var bundle = BundleFile.OpenForMetadataProbe(plain, UnityFsBundleRepacker.UnlimitedReaderLimits, validateEditLayout: false);
                            compressionKind = ClassifyUnityFsCompression(bundle, out _);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or OverflowException)
                        {
                            detail = $"UnityArchive v5 container is ReadOnly ({ex.Message}).";
                        }
                    }

                    return new ContainerCapabilityProbeResult(
                        fullPath,
                        ContainerStorageKind.ArchiveContainer,
                        compressionKind,
                        formatVersion,
                        signature,
                        reEncryptProfileId,
                        detail)
                    {
                        BundleUnityVersion = archUnityVersion,
                        BundleUnityRevision = archUnityRevision
                    };
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or OverflowException)
            {
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.ArchiveContainer,
                    ContainerCompressionKind.Unknown,
                    firstU32 == 0 ? 5u : firstU32,
                    signature,
                    reEncryptProfileId,
                    $"UnityArchive container is ReadOnly ({ex.Message}).");
            }

            return new ContainerCapabilityProbeResult(
                fullPath,
                ContainerStorageKind.ArchiveContainer,
                ContainerCompressionKind.Unknown,
                firstU32,
                signature,
                reEncryptProfileId,
                $"UnityArchive format version {firstU32} is not supported (ReadOnly).");
        }

        uint version = reader.ReadUInt32();
        string unityVersion = reader.ReadStringToNull();
        string unityRevision = reader.ReadStringToNull();

        if (signature is "UnityWeb" or "UnityRaw" && version != 6)
        {
            if (version is < 1 or > 4 || !EditFormatCapabilities.SupportsUnityWebOrRaw(version))
            {
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.LegacyUnityWebOrRaw,
                    ContainerCompressionKind.Unknown,
                    version,
                    signature,
                    reEncryptProfileId,
                    $"Legacy {signature} v{version} bundle is ReadOnly (supported legacy versions: v1-v4 and v6).")
                {
                    BundleUnityVersion = unityVersion,
                    BundleUnityRevision = unityRevision
                };
            }

            ContainerCompressionKind legacyComp = string.Equals(signature, "UnityWeb", StringComparison.Ordinal)
                ? ContainerCompressionKind.Lzma
                : ContainerCompressionKind.None;

            try
            {
                stream.Position = 0;
                using var headerPlain = FileReader.OpenPlain(fullPath, new SubStream(stream, 0, stream.Length, leaveOpen: true));
                using var headerBundle = BundleFile.OpenForMetadataProbe(
                    headerPlain,
                    UnityFsBundleRepacker.UnlimitedReaderLimits,
                    validateEditLayout: false);

                if (headerBundle.LegacyEditLayout is not { } layout)
                {
                    return new ContainerCapabilityProbeResult(
                        fullPath,
                        ContainerStorageKind.LegacyUnityWebOrRaw,
                        ContainerCompressionKind.Unknown,
                        version,
                        signature,
                        reEncryptProfileId,
                        $"Legacy {signature} v{version} header layout could not be captured for editing.")
                    {
                        BundleUnityVersion = unityVersion,
                        BundleUnityRevision = unityRevision
                    };
                }

                if (layout.Levels.Length != 1)
                {
                    return new ContainerCapabilityProbeResult(
                        fullPath,
                        ContainerStorageKind.LegacyUnityWebOrRaw,
                        legacyComp,
                        version,
                        signature,
                        reEncryptProfileId,
                        $"Multi-level streaming legacy {signature} v{version} bundle ({layout.Levels.Length} levels) is ReadOnly; only single-level legacy bundles support repacking.")
                    {
                        IsMultiLevelLegacyBundle = true,
                        BundleUnityVersion = unityVersion,
                        BundleUnityRevision = unityRevision
                    };
                }

                stream.Position = 0;
                using var strictPlain = FileReader.OpenPlain(fullPath, new SubStream(stream, 0, stream.Length, leaveOpen: true));
                using var strictBundle = BundleFile.OpenForMetadataProbe(
                    strictPlain,
                    UnityFsBundleRepacker.UnlimitedReaderLimits,
                    validateEditLayout: true);

                long declaredSize = strictBundle.GetDeclaredContainerByteLength();
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.LegacyUnityWebOrRaw,
                    legacyComp,
                    version,
                    signature,
                    reEncryptProfileId,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Legacy {signature} v{version} bundle ({legacyComp}, single-level, completeSize={declaredSize})."))
                {
                    IsMultiLevelLegacyBundle = false,
                    BundleUnityVersion = unityVersion,
                    BundleUnityRevision = unityRevision
                };
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or OverflowException)
            {
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.Unknown,
                    ContainerCompressionKind.Unknown,
                    version,
                    signature,
                    reEncryptProfileId,
                    ex.Message)
                {
                    BundleUnityVersion = unityVersion,
                    BundleUnityRevision = unityRevision
                };
            }
        }

        bool isUnityFs = string.Equals(signature, "UnityFS", StringComparison.Ordinal)
            && EditFormatCapabilities.SupportsUnityFS(version);
        bool isV6WebOrRaw = signature is "UnityWeb" or "UnityRaw" or "TuanjieWeb"
            && version == 6
            && EditFormatCapabilities.SupportsUnityWebOrRaw(version);

        if (!isUnityFs && !isV6WebOrRaw)
        {
            return new ContainerCapabilityProbeResult(
                fullPath,
                ContainerStorageKind.Unknown,
                ContainerCompressionKind.Unknown,
                version,
                signature,
                reEncryptProfileId,
                $"Unsupported bundle format '{signature}' v{version} (supported writable formats: UnityFS v6-v9, UnityWeb/UnityRaw v1-v4/v6).")
            {
                BundleUnityVersion = unityVersion,
                BundleUnityRevision = unityRevision
            };
        }

        long headerSize = reader.ReadInt64();
        _ = reader.ReadUInt32();
        _ = reader.ReadUInt32();
        ArchiveFlags flags = (ArchiveFlags)reader.ReadUInt32();

        if (TuanjieDetector.HasUnityCnEncryptionFlags(flags))
        {
            return new ContainerCapabilityProbeResult(
                fullPath,
                ContainerStorageKind.EncryptedUnityFsReadOnly,
                ContainerCompressionKind.Unknown,
                version,
                signature,
                reEncryptProfileId,
                $"{signature} container uses non-reversible encryption flags (0x{(uint)flags:X}).")
            {
                BundleUnityVersion = unityVersion,
                BundleUnityRevision = unityRevision
            };
        }

        ContainerStorageKind storage = isEncrypted
            ? ContainerStorageKind.EncryptedUnityFsReversible
            : ContainerStorageKind.UnityFsBundle;

        ContainerCompressionKind compression;
        try
        {
            stream.Position = 0;
            using var plain = FileReader.OpenPlain(fullPath, new SubStream(stream, 0, stream.Length, leaveOpen: true));
            using var bundle = UnityFsBundleRepacker.OpenMetadataProbe(plain, stream.Length);
            compression = ClassifyUnityFsCompression(bundle, out bool hasEncryptedBlocks);
            if (hasEncryptedBlocks)
            {
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    ContainerStorageKind.EncryptedUnityFsReadOnly,
                    ContainerCompressionKind.Unknown,
                    version,
                    signature,
                    reEncryptProfileId,
                    $"{signature} container has encrypted storage block flags without reversible re-encryption support.")
                {
                    BundleUnityVersion = unityVersion,
                    BundleUnityRevision = unityRevision
                };
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or OverflowException)
        {
            var headerCodec = (CompressionType)(flags & ArchiveFlags.CompressionTypeMask);
            if (headerCodec == CompressionType.Lzham
                && headerSize == stream.Length
                && (flags & ArchiveFlags.BlocksAndDirectoryInfoCombined) != 0)
            {
                return new ContainerCapabilityProbeResult(
                    fullPath,
                    storage,
                    ContainerCompressionKind.Lzham,
                    version,
                    signature,
                    reEncryptProfileId,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{signature} v{version} container ({ContainerCompressionKind.Lzham}, headerSize={headerSize})."))
                {
                    BundleUnityVersion = unityVersion,
                    BundleUnityRevision = unityRevision
                };
            }

            return new ContainerCapabilityProbeResult(fullPath, ContainerStorageKind.Unknown,
                ContainerCompressionKind.Unknown, version, signature, reEncryptProfileId, ex.Message)
            {
                BundleUnityVersion = unityVersion,
                BundleUnityRevision = unityRevision
            };
        }

        return new ContainerCapabilityProbeResult(
            fullPath,
            storage,
            compression,
            version,
            signature,
            reEncryptProfileId,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{signature} v{version} container ({compression}, headerSize={headerSize})."))
        {
            BundleUnityVersion = unityVersion,
            BundleUnityRevision = unityRevision
        };
    }

    private static bool SupportsBigEndianQuery(AssetEditCapabilityQuery query)
    {
        if (!EditFormatCapabilities.SupportsBigEndianSerializedFile(query.FormatVersion))
        {
            return false;
        }

        if (query.CommandKind.HasValue)
        {
            return query.CommandKind.Value is
                AssetEditCommandKind.ReplaceTextAsset
                or AssetEditCommandKind.ReplaceTexture2D
                or AssetEditCommandKind.ModifyMaterialProperty
                or AssetEditCommandKind.ModifyTransform
                or AssetEditCommandKind.ModifyMonoBehaviourField
                or AssetEditCommandKind.ReplaceRawObjectPayload
                or AssetEditCommandKind.ReplaceAudioClip
                or AssetEditCommandKind.ModifyAnimationClip
                or AssetEditCommandKind.GenericSerializedField
                or AssetEditCommandKind.ModifyManagedReferences;
        }

        return query.ClassId is
            ClassIDType.TextAsset
            or ClassIDType.Texture2D
            or ClassIDType.Material
            or ClassIDType.Transform
            or ClassIDType.RectTransform
            or ClassIDType.GameObject
            or ClassIDType.Mesh
            or ClassIDType.AudioClip
            or ClassIDType.AnimationClip
            or ClassIDType.MonoBehaviour
            || (query.HasObjectTypeTree ?? query.HasTypeTrees)
            || query.HasExternalTypeTree
            || query.HasLearnedOrAssemblySchema;
    }

    private static ContainerCompressionKind ClassifyUnityFsCompression(BundleFile bundle, out bool hasEncryptedBlocks)
    {
        hasEncryptedBlocks = false;
        bool hasLzham = false;
        bool hasUnknown = false;
        bool hasZstd = bundle.IsBlocksInfoZstd || bundle.HasZstdStorageBlocks;
        bool hasLzma = false;
        bool hasLz4HC = false;
        bool hasLz4 = false;

        foreach (var block in bundle.StorageBlocks)
        {
            if (TuanjieDetector.HasUnityCnBlockEncryptionFlag(block.flags))
            {
                hasEncryptedBlocks = true;
                return ContainerCompressionKind.Unknown;
            }

            var codec = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
            switch (codec)
            {
                case CompressionType.None:
                    break;
                case CompressionType.Lzma:
                    hasLzma = true;
                    break;
                case CompressionType.Lz4:
                    hasLz4 = true;
                    break;
                case CompressionType.Lz4HC:
                    hasLz4HC = true;
                    break;
                case CompressionType.Lzham:
                    if (bundle.HasUnsupportedStorageBlocks || bundle.DetectedZstdCodecId != (int)CompressionType.Lzham)
                    {
                        hasLzham = true;
                    }
                    else
                    {
                        hasZstd = true;
                    }
                    break;
                default:
                    if (bundle.HasUnsupportedStorageBlocks || bundle.DetectedZstdCodecId != (int)codec)
                    {
                        hasUnknown = true;
                    }
                    else
                    {
                        hasZstd = true;
                    }
                    break;
            }
        }

        if (bundle.HasUnsupportedStorageBlocks)
        {
            return hasLzham ? ContainerCompressionKind.Lzham : ContainerCompressionKind.Unknown;
        }

        if (hasLzham) return ContainerCompressionKind.Lzham;
        if (hasUnknown) return ContainerCompressionKind.Unknown;
        if (hasZstd) return ContainerCompressionKind.Zstd;
        if (hasLzma) return ContainerCompressionKind.Lzma;
        if (hasLz4HC) return ContainerCompressionKind.Lz4HC;
        if (hasLz4) return ContainerCompressionKind.Lz4;
        return ContainerCompressionKind.None;
    }

    internal static string BuildMissingTypeTreeDiagnostic(
        ClassIDType classId,
        SerializedFileFormatVersion formatVersion,
        string? unityVersion,
        bool hasOldTypeHash,
        bool hasScriptIdHash,
        string operationLabel)
    {
        string versionPart = string.IsNullOrWhiteSpace(unityVersion) ? "unknown" : unityVersion;
        string hashDetail = formatVersion < SerializedFileFormatVersion.HasTypeTreeHashes
            ? $"SerializedFile format {(uint)formatVersion} ({formatVersion}) is older than format 13 and does not store m_OldTypeHash or m_ScriptID hashes, so hash-based TypeTreeStore lookup is unavailable."
            : $"SerializedType hash availability on format {(uint)formatVersion} ({formatVersion}): m_OldTypeHash={(hasOldTypeHash ? "present" : "missing")}, m_ScriptID={(hasScriptIdHash ? "present" : "missing")}.";

        string remediation = classId == ClassIDType.MonoBehaviour
            ? "Provide an external TypeTree (.tpk/.json), load matching game assemblies (Mono/IL2CPP dummy DLLs) to synthesize the MonoBehaviour layout, or pass an explicit externalTypeTree."
            : "Load an external TypeTree schema (.tpk/.json), open a TypeTree-enabled sibling file in the same session to learn the layout in TypeTreeStore, or pass an explicit externalTypeTree.";

        return $"{operationLabel} requires a complete TypeTree for {classId} (ClassID {(int)classId}, Unity '{versionPart}', format {(uint)formatVersion}/{formatVersion}), but no embedded TypeTree, external schema, or learned TypeTreeStore layout is attached. {hashDetail} {remediation}";
    }

    internal static int[] TryParseEngineVersionComponents(string? unityVersion, bool isTuanjie)
    {
        if (string.IsNullOrWhiteSpace(unityVersion))
        {
            return new[] { 0, 0, 0, 0 };
        }

        var parts = new List<int>(4);
        int idx = 0;
        while (idx < unityVersion.Length && parts.Count < 4)
        {
            if (unityVersion[idx] is < '0' or > '9')
            {
                idx++;
                continue;
            }

            int start = idx;
            while (idx < unityVersion.Length && unityVersion[idx] is >= '0' and <= '9')
            {
                idx++;
            }

            if (int.TryParse(unityVersion.AsSpan(start, idx - start), NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            {
                parts.Add(value);
            }
        }

        var result = new int[4];
        for (int i = 0; i < parts.Count && i < 4; i++)
        {
            result[i] = parts[i];
        }

        return isTuanjie ? TuanjieDetector.MapToUnityBaseVersion(unityVersion, result) : result;
    }

    private static AssetEditCapabilityAssessment AssessCommandCapability(
        AssetEditCapabilityQuery query,
        UnityFormatProfile profile,
        bool effectiveHasTypeTree,
        bool isTuanjie,
        List<string> invariants)
    {
        switch (query.CommandKind!.Value)
        {
            case AssetEditCommandKind.ReplaceTextAsset:
                if (query.ClassId != ClassIDType.UnknownType && query.ClassId != ClassIDType.TextAsset)
                {
                    return Refused(query, $"ReplaceTextAsset requires ClassIDType.TextAsset, got {query.ClassId}.", invariants);
                }
                if (profile.HasTextAssetPathName)
                {
                    invariants.Add("Preserve Unity < 2017.1 trailing m_PathName and any additional trailing bytes verbatim.");
                }
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"TextAsset replacement is verified for format {(uint)query.FormatVersion} ({query.FormatVersion}) layouts.",
                    invariants,
                    query);

            case AssetEditCommandKind.ReplaceTexture2D:
                if (query.ClassId != ClassIDType.UnknownType && query.ClassId != ClassIDType.Texture2D)
                {
                    return Refused(query, $"ReplaceTexture2D requires ClassIDType.Texture2D, got {query.ClassId}.", invariants);
                }
                if (query.RequestsStreamedExternalResource && !profile.IsStrippedVersion && !profile.HasTextureStreamData)
                {
                    return Refused(
                        query,
                        $"Texture2D streamed .resS storage requires Unity 5.3 or newer (file version is '{query.UnityVersion}').",
                        invariants);
                }
                if (effectiveHasTypeTree)
                {
                    invariants.AddRange(TypeTreeInvariants);
                }
                if (!profile.IsStrippedVersion && !profile.HasTextureMipCount)
                {
                    invariants.Add("Unity < 5.2 Texture2D stores boolean m_MipMap (single mip or complete mip chain only).");
                }
                if (!profile.IsStrippedVersion && profile.HasTextureStreamData && !profile.HasStreamingInfo64BitOffset)
                {
                    invariants.Add("Unity 5.3-2019.4 Texture2D StreamingInfo.offset is 32-bit unsigned (<= 4 GiB).");
                }
                invariants.Add("Preserve inline or .resS sidecar streaming metadata and verify exact pixel payload read-back.");
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"Texture2D replacement is verified for format {(uint)query.FormatVersion} ({query.FormatVersion}) TypeTree and binary layouts.",
                    invariants,
                    query);

            case AssetEditCommandKind.ModifyMaterialProperty:
                if (query.ClassId != ClassIDType.UnknownType && query.ClassId != ClassIDType.Material)
                {
                    return Refused(query, $"ModifyMaterialProperty requires ClassIDType.Material, got {query.ClassId}.", invariants);
                }
                if (effectiveHasTypeTree)
                {
                    invariants.AddRange(TypeTreeInvariants);
                }
                invariants.Add("Preserve untouched shader properties, texture slots, version-specific keywords, and trailing variant fields.");
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"Material property editing is verified for format {(uint)query.FormatVersion} ({query.FormatVersion}) TypeTree and binary layouts.",
                    invariants,
                    query);

            case AssetEditCommandKind.ModifyTransform:
                if (query.ClassId != ClassIDType.UnknownType
                    && query.ClassId is not (ClassIDType.Transform or ClassIDType.RectTransform))
                {
                    return Refused(query, $"ModifyTransform requires Transform or RectTransform, got {query.ClassId}.", invariants);
                }
                invariants.Add("Preserve m_GameObject, m_Children, m_Father PPtrs and all trailing RectTransform bytes verbatim.");
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    "Transform/RectTransform editing patches local TRS floats in place while preserving trailing bytes verbatim.",
                    invariants,
                    query);

            case AssetEditCommandKind.ModifyManagedReferences:
            case AssetEditCommandKind.ModifyMonoBehaviourField:
                if (query.ClassId != ClassIDType.UnknownType && query.ClassId != ClassIDType.MonoBehaviour)
                {
                    return Refused(query, $"{query.CommandKind.Value} requires ClassIDType.MonoBehaviour, got {query.ClassId}.", invariants);
                }
                if (!effectiveHasTypeTree)
                {
                    return Refused(
                        query,
                        BuildMissingTypeTreeDiagnostic(
                            ClassIDType.MonoBehaviour,
                            query.FormatVersion,
                            query.UnityVersion,
                            query.HasTypeTreeHashes,
                            query.HasScriptIdHash,
                            query.CommandKind.Value == AssetEditCommandKind.ModifyManagedReferences
                                ? "SerializeReference (ManagedReferencesRegistry) editing"
                                : "MonoBehaviour field editing"),
                        TypeTreeInvariants);
                }
                invariants.AddRange(TypeTreeInvariants);
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    query.CommandKind.Value == AssetEditCommandKind.ModifyManagedReferences
                        ? "ManagedReferencesRegistry editing is verified via TypeTree traversal with exact preservation of untouched host fields."
                        : "MonoBehaviour field editing is verified via TypeTree traversal with exact byte-for-byte preservation of untouched fields.",
                    invariants,
                    query);

            case AssetEditCommandKind.GenericSerializedField:
                if (!effectiveHasTypeTree)
                {
                    return Refused(
                        query,
                        BuildMissingTypeTreeDiagnostic(
                            query.ClassId,
                            query.FormatVersion,
                            query.UnityVersion,
                            query.HasTypeTreeHashes,
                            query.HasScriptIdHash,
                            "Generic serialized field editing"),
                        TypeTreeInvariants);
                }
                if (query.HasUnresolvedExternalTypeTrees && !query.HasExternalTypeTree && !query.HasLearnedOrAssemblySchema && query.HasObjectTypeTree != true)
                {
                    return Refused(
                        query,
                        $"SerializedFile (format {(uint)query.FormatVersion}) has unresolved external TypeTrees for {query.ClassId} (ClassID {(int)query.ClassId}); attach the extracted TypeTree archive or external schema before editing generic serialized fields.",
                        TypeTreeInvariants);
                }
                invariants.AddRange(TypeTreeInvariants);
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"Generic TypeTree field editing is supported for {query.ClassId} with complete TypeTree schema.",
                    invariants,
                    query);

            case AssetEditCommandKind.ReplaceAudioClip:
                if (query.ClassId != ClassIDType.UnknownType && query.ClassId != ClassIDType.AudioClip)
                {
                    return Refused(query, $"ReplaceAudioClip requires ClassIDType.AudioClip, got {query.ClassId}.", invariants);
                }
                if (query.RequestsStreamedExternalResource && !profile.IsStrippedVersion && !profile.HasAudioClipV5 && !profile.HasAudioClipStreamField)
                {
                    return Refused(
                        query,
                        $"AudioClip external streaming requires Unity 3.2 or newer (file version is '{query.UnityVersion}').",
                        invariants);
                }
                invariants.Add(profile.IsStrippedVersion || profile.HasAudioClipV5
                    ? "Preserve AudioClip 5.0+ FSB5 streaming resource offsets (.resource) and verify audio payload bytes on read-back."
                    : "Preserve legacy Unity < 5.0 AudioClip format (WAV/OGG/MP3/FSB4, inline or 32-bit .resS offset) and verify audio payload bytes on read-back.");
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    profile.IsStrippedVersion || profile.HasAudioClipV5
                        ? $"AudioClip replacement (5.0+ FSB5/WAV) is verified for format {(uint)query.FormatVersion} ({query.FormatVersion}) containers."
                        : $"Legacy AudioClip replacement (< 5.0 WAV/OGG/MP3/FSB4) is verified for format {(uint)query.FormatVersion} ({query.FormatVersion}) containers.",
                    invariants,
                    query);

            case AssetEditCommandKind.ModifyAnimationClip:
                if (query.ClassId != ClassIDType.UnknownType && query.ClassId != ClassIDType.AnimationClip)
                {
                    return Refused(query, $"ModifyAnimationClip requires ClassIDType.AnimationClip, got {query.ClassId}.", invariants);
                }
                if (isTuanjie)
                {
                    return Refused(
                        query,
                        "Tuanjie custom AnimationClip binary layouts are ReadOnly.",
                        invariants);
                }
                if (effectiveHasTypeTree)
                {
                    invariants.AddRange(TypeTreeInvariants);
                }
                if (!profile.IsStrippedVersion && !profile.HasAnimationClipEulerCurves)
                {
                    invariants.Add("Unity < 5.3 AnimationClip does not support m_EulerCurves.");
                }
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"AnimationClip editing is verified for standard Unity format {(uint)query.FormatVersion} ({query.FormatVersion}) layouts.",
                    invariants,
                    query);

            case AssetEditCommandKind.ReplaceRawObjectPayload:
                invariants.Add("Raw object replacement is Experimental; caller must ensure exact Unity binary layout compatibility.");
                if (effectiveHasTypeTree)
                {
                    invariants.Add("Replacement payload must satisfy exact TypeTree byte consumption.");
                }
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Experimental,
                    "Raw object payload replacement bypasses typed field serialization and requires explicit opt-in.",
                    invariants,
                    query);

            default:
                return Refused(query, $"Unsupported edit command kind '{query.CommandKind}'.", invariants);
        }
    }

    private static AssetEditCapabilityAssessment AssessClassCapability(
        AssetEditCapabilityQuery query,
        UnityFormatProfile profile,
        bool effectiveHasTypeTree,
        bool isTuanjie,
        List<string> invariants)
    {
        switch (query.ClassId)
        {
            case ClassIDType.TextAsset:
            case ClassIDType.Material:
            case ClassIDType.Transform:
            case ClassIDType.RectTransform:
            case ClassIDType.GameObject:
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"Dedicated verified editor available for {query.ClassId} on format {(uint)query.FormatVersion}.",
                    invariants,
                    query);

            case ClassIDType.Texture2D:
                if (query.RequestsStreamedExternalResource && !profile.IsStrippedVersion && !profile.HasTextureStreamData)
                {
                    return Refused(
                        query,
                        $"Texture2D streamed .resS storage requires Unity 5.3 or newer (file version is '{query.UnityVersion}').",
                        invariants);
                }
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"Dedicated verified editor available for Texture2D on format {(uint)query.FormatVersion}.",
                    invariants,
                    query);

            case ClassIDType.AudioClip:
                if (query.RequestsStreamedExternalResource && !profile.IsStrippedVersion && !profile.HasAudioClipV5 && !profile.HasAudioClipStreamField)
                {
                    return Refused(
                        query,
                        $"AudioClip external streaming requires Unity 3.2 or newer (file version is '{query.UnityVersion}').",
                        invariants);
                }
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    profile.IsStrippedVersion || profile.HasAudioClipV5
                        ? $"Dedicated verified editor available for AudioClip (5.0+ FSB5/WAV) on format {(uint)query.FormatVersion}."
                        : $"Dedicated verified editor available for legacy AudioClip (< 5.0 WAV/OGG/MP3/FSB4) on format {(uint)query.FormatVersion}.",
                    invariants,
                    query);

            case ClassIDType.Mesh:
                if (!profile.IsStrippedVersion && !profile.HasMeshVertexData)
                {
                    return Refused(
                        query,
                        $"Mesh editing is ReadOnly for Unity '{query.UnityVersion}' (<= 3.4 legacy array-only meshes without m_VertexData).",
                        invariants);
                }
                if (query.RequestsStreamedExternalResource && !profile.IsStrippedVersion && !profile.HasMeshStreamData)
                {
                    return Refused(
                        query,
                        $"Mesh streamed .resS storage requires Unity 2018.3 or newer (file version is '{query.UnityVersion}').",
                        invariants);
                }
                if (query.Requires32BitMeshIndices && !profile.IsStrippedVersion && !profile.HasMeshIndexFormat)
                {
                    return Refused(
                        query,
                        $"Mesh 32-bit index buffers (m_IndexFormat) require Unity 2017.3 or newer (file version is '{query.UnityVersion}').",
                        invariants);
                }
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"Dedicated verified editor available for Mesh on format {(uint)query.FormatVersion} ({profile.MeshChannelSchema}).",
                    invariants,
                    query);

            case ClassIDType.AnimationClip:
                if (isTuanjie)
                {
                    return Refused(query, "Tuanjie custom AnimationClip layouts are ReadOnly.", invariants);
                }
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    $"Dedicated verified editor available for AnimationClip on format {(uint)query.FormatVersion}.",
                    invariants,
                    query);

            case ClassIDType.MonoBehaviour:
                if (!effectiveHasTypeTree)
                {
                    return Refused(
                        query,
                        BuildMissingTypeTreeDiagnostic(
                            ClassIDType.MonoBehaviour,
                            query.FormatVersion,
                            query.UnityVersion,
                            query.HasTypeTreeHashes,
                            query.HasScriptIdHash,
                            "MonoBehaviour editing"),
                        TypeTreeInvariants);
                }
                invariants.AddRange(TypeTreeInvariants);
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Supported,
                    "TypeTree-driven MonoBehaviour field editing is supported.",
                    invariants,
                    query);

            default:
                if (!effectiveHasTypeTree)
                {
                    return Refused(
                        query,
                        BuildMissingTypeTreeDiagnostic(
                            query.ClassId,
                            query.FormatVersion,
                            query.UnityVersion,
                            query.HasTypeTreeHashes,
                            query.HasScriptIdHash,
                            $"Class '{query.ClassId}' editing"),
                        TypeTreeInvariants);
                }
                invariants.AddRange(TypeTreeInvariants);
                return new AssetEditCapabilityAssessment(
                    EditSupportLevel.Experimental,
                    $"Class '{query.ClassId}' has no dedicated structured editor; only TypeTree-driven generic field editing is available.",
                    invariants,
                    query);
        }
    }

    private static AssetEditCapabilityAssessment Refused(
        AssetEditCapabilityQuery query,
        string reason,
        IReadOnlyList<string> invariants) =>
        new(EditSupportLevel.ReadOnly, reason, invariants.ToArray(), query);
}

public sealed class AssetEditValidationResult
{
    public AssetEditValidationResult(
        bool isValid,
        EditSupportLevel supportLevel,
        IReadOnlyList<AssetEditValidationIssue> issues,
        AssetEditCapabilityAssessment? capabilityAssessment,
        DateTimeOffset? validatedUtc = null)
    {
        IsValid = isValid;
        SupportLevel = supportLevel;
        Issues = issues ?? Array.Empty<AssetEditValidationIssue>();
        BlockingReasons = Issues
            .Where(static i => i.Severity == AssetEditValidationSeverity.Error)
            .Select(static i => i.Message)
            .ToArray();
        CapabilityAssessment = capabilityAssessment;
        ValidatedUtc = validatedUtc ?? DateTimeOffset.UtcNow;
    }

    public bool IsValid { get; }
    public EditSupportLevel SupportLevel { get; }
    public IReadOnlyList<AssetEditValidationIssue> Issues { get; }
    public IReadOnlyList<string> BlockingReasons { get; }
    public AssetEditCapabilityAssessment? CapabilityAssessment { get; }
    public DateTimeOffset ValidatedUtc { get; }

    public string ToSummaryString()
    {
        if (IsValid)
        {
            return $"Valid ({SupportLevel}, {Issues.Count} notice(s))";
        }

        return $"Invalid ({SupportLevel}): {string.Join("; ", BlockingReasons)}";
    }
}

public sealed class AssetEditCommand
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public AssetEditCommand(
        AssetEditCommandKind kind,
        AssetEditTarget target,
        string fieldPath,
        AssetEditStateSnapshot beforeState,
        AssetEditStateSnapshot afterState,
        string? description = null,
        string? commandId = null,
        DateTimeOffset? createdUtc = null,
        TypeTree? externalTypeTree = null,
        bool allowExperimental = false,
        AssetEditValidationResult? validationResult = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(beforeState);
        ArgumentNullException.ThrowIfNull(afterState);

        CommandId = string.IsNullOrWhiteSpace(commandId) ? Guid.NewGuid().ToString("N") : commandId.Trim();
        Kind = kind;
        Target = target;
        FieldPath = fieldPath?.Trim() ?? string.Empty;
        BeforeState = beforeState;
        AfterState = afterState;
        CreatedUtc = createdUtc ?? DateTimeOffset.UtcNow;
        Description = string.IsNullOrWhiteSpace(description)
            ? BuildDefaultDescription(kind, target, FieldPath, afterState)
            : description.Trim();
        ExternalTypeTree = externalTypeTree;
        AllowExperimental = allowExperimental;
        ValidationResult = validationResult;
    }

    public string CommandId { get; }
    public AssetEditCommandKind Kind { get; }
    public AssetEditTarget Target { get; }
    public string FieldPath { get; }
    public AssetEditStateSnapshot BeforeState { get; }
    public AssetEditStateSnapshot AfterState { get; }
    public DateTimeOffset CreatedUtc { get; }
    public string Description { get; }

    [JsonIgnore]
    public TypeTree? ExternalTypeTree { get; }

    public bool AllowExperimental { get; }
    public AssetEditValidationResult? ValidationResult { get; private set; }

    public static AssetEditCommand CreateReplaceTextAsset(
        TextAsset asset,
        byte[] replacementBytes,
        bool requireValidUtf8 = false,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(replacementBytes);

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, AssetEditCommandKind.ReplaceTextAsset);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["requireValidUtf8"] = requireValidUtf8 ? "true" : "false",
            ["scriptByteLength"] = replacementBytes.Length.ToString(CultureInfo.InvariantCulture)
        };
        var after = AssetEditStateSnapshot.FromBytes(
            replacementBytes,
            string.Create(CultureInfo.InvariantCulture, $"TextAsset payload ({replacementBytes.Length} byte(s))"),
            typedValue: (byte[])replacementBytes.Clone(),
            metadata: meta);

        return new AssetEditCommand(
            AssetEditCommandKind.ReplaceTextAsset,
            target,
            fieldPath: "m_Script",
            before,
            after,
            description);
    }

    public static AssetEditCommand CreateReplaceTextAsset(
        TextAsset asset,
        string replacementText,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(replacementText);
        return CreateReplaceTextAsset(
            asset,
            Encoding.UTF8.GetBytes(replacementText),
            requireValidUtf8: true,
            description,
            containerFilePath,
            baseDirectory,
            explicitFileScopeKey);
    }

    public static AssetEditCommand CreateReplaceTexture2D(
        Texture2D asset,
        Texture2DReplacementSpec replacement,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(replacement);

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, AssetEditCommandKind.ReplaceTexture2D);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["width"] = replacement.Width.ToString(CultureInfo.InvariantCulture),
            ["height"] = replacement.Height.ToString(CultureInfo.InvariantCulture),
            ["format"] = replacement.Format.ToString(),
            ["mipCount"] = replacement.MipCount.ToString(CultureInfo.InvariantCulture),
            ["writeToStreamedResS"] = replacement.WriteToStreamedResS?.ToString() ?? "preserve"
        };
        var after = AssetEditStateSnapshot.FromBytes(
            replacement.ImageData,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Texture2D {replacement.Width}x{replacement.Height} {replacement.Format} ({replacement.MipCount} mip(s))"),
            typedValue: replacement,
            metadata: meta);

        return new AssetEditCommand(
            AssetEditCommandKind.ReplaceTexture2D,
            target,
            fieldPath: "image data",
            before,
            after,
            description);
    }

    public static AssetEditCommand CreateReplaceTexture2D(
        Texture2D asset,
        Texture2DEditRequest request,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(request);

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, AssetEditCommandKind.ReplaceTexture2D);
        byte[] safeBytes = request.ImageData ?? Array.Empty<byte>();
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["width"] = request.Width.ToString(CultureInfo.InvariantCulture),
            ["height"] = request.Height.ToString(CultureInfo.InvariantCulture),
            ["format"] = request.Format.ToString(),
            ["mipCount"] = request.MipCount.ToString(CultureInfo.InvariantCulture)
        };
        var after = AssetEditStateSnapshot.FromBytes(
            safeBytes,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Texture2D {request.Width}x{request.Height} {request.Format} ({request.MipCount} mip(s))"),
            typedValue: request,
            metadata: meta);

        return new AssetEditCommand(
            AssetEditCommandKind.ReplaceTexture2D,
            target,
            fieldPath: "image data",
            before,
            after,
            description);
    }

    public static AssetEditCommand CreateModifyMaterialProperty(
        Material asset,
        MaterialEditSpec spec,
        string? fieldPath = null,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(spec);

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, AssetEditCommandKind.ModifyMaterialProperty, fieldPath);
        string resolvedFieldPath = !string.IsNullOrWhiteSpace(fieldPath) ? fieldPath!.Trim() : DeriveMaterialFieldPath(spec);
        var after = AssetEditStateSnapshot.FromTypedValue(
            spec,
            $"Material '{asset.m_Name}' ({resolvedFieldPath})");

        return new AssetEditCommand(
            AssetEditCommandKind.ModifyMaterialProperty,
            target,
            resolvedFieldPath,
            before,
            after,
            description);
    }

    public static AssetEditCommand CreateModifyTransform(
        Transform asset,
        TransformEditSpec spec,
        string? fieldPath = null,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(spec);

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, AssetEditCommandKind.ModifyTransform, fieldPath);
        string resolvedFieldPath = !string.IsNullOrWhiteSpace(fieldPath) ? fieldPath!.Trim() : DeriveTransformFieldPath(spec);
        var after = AssetEditStateSnapshot.FromTypedValue(
            spec,
            TransformGameObjectEditor.DescribeTransformSpec(spec));

        return new AssetEditCommand(
            AssetEditCommandKind.ModifyTransform,
            target,
            resolvedFieldPath,
            before,
            after,
            description);
    }

    public static AssetEditCommand CreateModifyManagedReferences(MonoBehaviour asset,
        ManagedReferenceEditSpec spec, string containerFilePath) =>
        CreateModifyManagedReferences(asset, spec, containerFilePath, externalTypeTree: null);

    public static AssetEditCommand CreateModifyManagedReferences(MonoBehaviour asset,
        ManagedReferenceEditSpec spec, string containerFilePath, TypeTree? externalTypeTree)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(spec);
        const AssetEditCommandKind kind = AssetEditCommandKind.ModifyManagedReferences;
        var target = AssetEditTarget.FromObject(asset, containerFilePath);
        var copy = new ManagedReferenceEditSpec(spec.Records.ToArray(), spec.HostLinks?.ToArray());
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, kind);
        var after = AssetEditStateSnapshot.FromTypedValue(copy,
            $"Managed graph ({copy.Records.Count} nodes, {copy.HostLinks?.Count ?? 0} host links)");
        return new AssetEditCommand(kind, target, "SerializeReference", before, after, externalTypeTree: externalTypeTree);
    }

    public static AssetEditCommand CreateModifyMonoBehaviourField(
        MonoBehaviour asset,
        string fieldPath,
        string newValueText,
        TypeTree? externalTypeTree = null,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        return CreateModifyMonoBehaviourField(
            asset,
            new[] { new MonoBehaviourFieldPatch(fieldPath, newValueText) },
            externalTypeTree,
            description,
            containerFilePath,
            baseDirectory,
            explicitFileScopeKey);
    }

    public static AssetEditCommand CreateModifyMonoBehaviourField(
        MonoBehaviour asset,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        TypeTree? externalTypeTree = null,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(patches);

        var copy = patches.ToArray();
        string resolvedFieldPath = copy.Length == 1
            ? (copy[0]?.FieldPath ?? string.Empty).Trim()
            : string.Join(", ", copy.Where(static p => p != null).Select(static p => p.FieldPath.Trim()));

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(
            asset,
            asset.assetsFile,
            AssetEditCommandKind.ModifyMonoBehaviourField,
            copy.Length == 1 ? resolvedFieldPath : null);
        var after = AssetEditStateSnapshot.FromTypedValue(
            copy,
            string.Create(CultureInfo.InvariantCulture, $"MonoBehaviour {copy.Length} field patch(es) ({resolvedFieldPath})"));

        return new AssetEditCommand(
            AssetEditCommandKind.ModifyMonoBehaviourField,
            target,
            resolvedFieldPath,
            before,
            after,
            description,
            externalTypeTree: externalTypeTree);
    }

    public static AssetEditCommand CreateGenericSerializedField(
        Object asset,
        string fieldPath,
        string newValueText,
        string? expectedTypeTreeType = null,
        TypeTree? externalTypeTree = null,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        return CreateGenericSerializedField(
            asset,
            new[] { new GenericSerializedFieldPatch(fieldPath, newValueText, expectedTypeTreeType) },
            externalTypeTree,
            description,
            containerFilePath,
            baseDirectory,
            explicitFileScopeKey);
    }

    public static AssetEditCommand CreateGenericSerializedField(
        Object asset,
        IReadOnlyList<GenericSerializedFieldPatch> patches,
        TypeTree? externalTypeTree = null,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(patches);

        var copy = patches.ToArray();
        string resolvedFieldPath = copy.Length == 1
            ? (copy[0]?.FieldPath ?? string.Empty).Trim()
            : string.Join(", ", copy.Where(static p => p != null).Select(static p => p.FieldPath.Trim()));

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(
            asset,
            asset.assetsFile,
            AssetEditCommandKind.GenericSerializedField,
            copy.Length == 1 ? resolvedFieldPath : null);
        var after = AssetEditStateSnapshot.FromTypedValue(
            copy,
            string.Create(CultureInfo.InvariantCulture, $"{asset.type} {copy.Length} field patch(es) ({resolvedFieldPath})"));

        return new AssetEditCommand(
            AssetEditCommandKind.GenericSerializedField,
            target,
            resolvedFieldPath,
            before,
            after,
            description,
            externalTypeTree: externalTypeTree);
    }

    public static AssetEditCommand CreateReplaceAudioClip(
        AudioClip asset,
        AudioClipReplacementSpec replacement,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(replacement);

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, AssetEditCommandKind.ReplaceAudioClip);
        string audioSummary = replacement.SupportsUnity5Plus
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"AudioClip {replacement.Channels}ch {replacement.Frequency}Hz {replacement.LengthSeconds:0.###}s ({replacement.CompressionFormat})")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Legacy AudioClip {replacement.LegacySoundType ?? FMODSoundType.UNKNOWN} ({replacement.LegacyPayloadLength} byte(s))");
        var after = AssetEditStateSnapshot.FromBytes(
            replacement.PayloadBytes,
            audioSummary,
            typedValue: replacement);

        return new AssetEditCommand(
            AssetEditCommandKind.ReplaceAudioClip,
            target,
            fieldPath: "m_AudioData",
            before,
            after,
            description);
    }

    public static AssetEditCommand CreateModifyAnimationClip(
        AnimationClip asset,
        AnimationClipReplacementSpec replacement,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(replacement);

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, AssetEditCommandKind.ModifyAnimationClip);
        var after = AssetEditStateSnapshot.FromTypedValue(
            replacement,
            string.Create(
                CultureInfo.InvariantCulture,
                $"AnimationClip '{replacement.ClipName ?? asset.m_Name}' ({replacement.TotalCurveCount} curve(s))"));

        return new AssetEditCommand(
            AssetEditCommandKind.ModifyAnimationClip,
            target,
            fieldPath: "AnimationClip",
            before,
            after,
            description);
    }

    public static AssetEditCommand CreateReplaceRawObjectPayload(
        Object asset,
        byte[] replacementObjectBytes,
        bool allowExperimental = true,
        string? description = null,
        string? containerFilePath = null,
        string? baseDirectory = null,
        string? explicitFileScopeKey = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(replacementObjectBytes);

        var target = AssetEditTarget.FromObject(asset, containerFilePath, baseDirectory, explicitFileScopeKey);
        var before = AssetEditStateSnapshot.CaptureFromObject(asset, asset.assetsFile, AssetEditCommandKind.ReplaceRawObjectPayload);
        var after = AssetEditStateSnapshot.FromBytes(
            replacementObjectBytes,
            string.Create(CultureInfo.InvariantCulture, $"Raw {asset.type} payload ({replacementObjectBytes.Length} byte(s))"),
            typedValue: (byte[])replacementObjectBytes.Clone());

        return new AssetEditCommand(
            AssetEditCommandKind.ReplaceRawObjectPayload,
            target,
            fieldPath: string.Empty,
            before,
            after,
            description,
            allowExperimental: allowExperimental);
    }

    /// <summary>
    /// Builds an inverse command that restores <see cref="BeforeState"/> when raw or typed before-state
    /// data was captured.
    /// </summary>
    public AssetEditCommand? CreateInverseCommand()
    {
        if (Kind == AssetEditCommandKind.ReplaceTextAsset && BeforeState.TypedValue is byte[] origTextBytes)
        {
            var restoreAfter = AssetEditStateSnapshot.FromBytes(
                origTextBytes,
                $"Revert to {BeforeState.Summary}",
                typedValue: (byte[])origTextBytes.Clone());
            return new AssetEditCommand(
                AssetEditCommandKind.ReplaceTextAsset,
                Target,
                FieldPath,
                beforeState: AfterState,
                afterState: restoreAfter,
                description: $"Revert {Description}",
                externalTypeTree: ExternalTypeTree,
                allowExperimental: AllowExperimental);
        }

        if (Kind == AssetEditCommandKind.ModifyTransform && BeforeState.TypedValue is TransformEditSpec origTransformSpec)
        {
            var restoreAfter = AssetEditStateSnapshot.FromTypedValue(
                origTransformSpec,
                $"Revert to {BeforeState.Summary}");
            return new AssetEditCommand(
                AssetEditCommandKind.ModifyTransform,
                Target,
                FieldPath,
                beforeState: AfterState,
                afterState: restoreAfter,
                description: $"Revert {Description}",
                externalTypeTree: ExternalTypeTree,
                allowExperimental: AllowExperimental);
        }

        byte[]? origRaw = BeforeState.GetRawBytesCopy();
        if (origRaw != null && origRaw.Length > 0)
        {
            var restoreAfter = AssetEditStateSnapshot.FromBytes(
                origRaw,
                $"Revert raw payload to {BeforeState.Summary}",
                typedValue: origRaw);
            return new AssetEditCommand(
                AssetEditCommandKind.ReplaceRawObjectPayload,
                Target,
                fieldPath: string.Empty,
                beforeState: AfterState,
                afterState: restoreAfter,
                description: $"Revert {Description}",
                externalTypeTree: ExternalTypeTree,
                allowExperimental: true);
        }

        return null;
    }

    public AssetEditValidationResult Validate(
        Object obj,
        SerializedFile sourceFile,
        AssetEditCapabilityRegistry? registry = null)
    {
        return Validate(obj, sourceFile, registry, compressionKind: null, storageKind: null);
    }

    public AssetEditValidationResult Validate(
        Object obj,
        SerializedFile sourceFile,
        AssetEditCapabilityRegistry? registry,
        ContainerCompressionKind? compressionKind,
        ContainerStorageKind? storageKind)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(sourceFile);

        var effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;
        var issues = new List<AssetEditValidationIssue>();

        // 1. Target object identity checks
        if (obj.m_PathID != Target.PathId)
        {
            issues.Add(new AssetEditValidationIssue(
                "TARGET_PATHID_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"Object PathID {obj.m_PathID} does not match command target PathID {Target.PathId}."));
        }

        if (obj.type != Target.ClassId)
        {
            issues.Add(new AssetEditValidationIssue(
                "TARGET_CLASS_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"Object class '{obj.type}' does not match command target class '{Target.ClassId}'."));
        }

        if (!sourceFile.ObjectInfoDic.TryGetValue(Target.PathId, out var objInfo))
        {
            issues.Add(new AssetEditValidationIssue(
                "TARGET_NOT_IN_SERIALIZED_FILE",
                AssetEditValidationSeverity.Error,
                $"PathID {Target.PathId} was not found in SerializedFile '{sourceFile.fileName}'."));
            var missingResult = new AssetEditValidationResult(false, EditSupportLevel.ReadOnly, issues, null);
            ValidationResult = missingResult;
            return missingResult;
        }

        if (objInfo.classID != (int)Target.ClassId)
        {
            issues.Add(new AssetEditValidationIssue(
                "OBJECTINFO_CLASS_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"SerializedFile ObjectInfo class '{(ClassIDType)objInfo.classID}' does not match target class '{Target.ClassId}'."));
        }

        // Verify original object SHA-256 hasn't drifted if captured
        if (!string.IsNullOrWhiteSpace(Target.OriginalObjectSha256))
        {
            string currentSha = AssetEditTarget.ComputeObjectSha256(sourceFile, objInfo);
            if (!string.Equals(currentSha, Target.OriginalObjectSha256, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new AssetEditValidationIssue(
                    "TARGET_HASH_MISMATCH",
                    AssetEditValidationSeverity.Error,
                    $"Target object PathID {Target.PathId} raw bytes changed since staging (expected SHA-256 {Target.OriginalObjectSha256}, actual {currentSha})."));
            }
        }

        // 2. Capability & invariant assessment
        bool hasExternalTypeTree = ExternalTypeTree is { m_Nodes.Count: > 0 };
        var capability = effectiveRegistry.AssessSerializedFileObject(
            sourceFile,
            objInfo,
            commandKind: Kind,
            compressionKind: compressionKind,
            storageKind: storageKind,
            hasExternalTypeTree: hasExternalTypeTree);

        if (capability.SupportLevel == EditSupportLevel.ReadOnly)
        {
            issues.Add(new AssetEditValidationIssue(
                "CAPABILITY_READ_ONLY",
                AssetEditValidationSeverity.Error,
                capability.Reason,
                FieldPath));
        }
        else if (capability.SupportLevel == EditSupportLevel.Experimental)
        {
            issues.Add(new AssetEditValidationIssue(
                "CAPABILITY_EXPERIMENTAL",
                AllowExperimental ? AssetEditValidationSeverity.Warning : AssetEditValidationSeverity.Error,
                AllowExperimental
                    ? $"Experimental edit permitted by explicit opt-in: {capability.Reason}"
                    : $"Experimental edit requires explicit opt-in: {capability.Reason}",
                FieldPath));
        }

        // 3. Command-specific payload, field existence, and value-bounds validation
        ValidateCommandPayload(obj, sourceFile, objInfo, issues);

        bool isValid = !issues.Any(static i => i.Severity == AssetEditValidationSeverity.Error);
        var result = new AssetEditValidationResult(isValid, capability.SupportLevel, issues, capability);
        ValidationResult = result;
        return result;
    }

    private void ValidateCommandPayload(
        Object obj,
        SerializedFile sourceFile,
        ObjectInfo objInfo,
        List<AssetEditValidationIssue> issues)
    {
        switch (Kind)
        {
            case AssetEditCommandKind.ReplaceTextAsset:
                ValidateTextAssetCommand(obj, issues);
                break;

            case AssetEditCommandKind.ReplaceTexture2D:
                ValidateTexture2DCommand(obj, sourceFile, issues);
                break;

            case AssetEditCommandKind.ModifyMaterialProperty:
                ValidateMaterialCommand(obj, sourceFile, issues);
                break;

            case AssetEditCommandKind.ModifyTransform:
                ValidateTransformCommand(obj, issues);
                break;

            case AssetEditCommandKind.ModifyMonoBehaviourField:
                ValidateMonoBehaviourCommand(obj, sourceFile, objInfo, issues);
                break;

            case AssetEditCommandKind.ModifyManagedReferences:
                try
                {
                    if (obj is not MonoBehaviour)
                    {
                        issues.Add(new AssetEditValidationIssue(
                            "TYPE_MISMATCH",
                            AssetEditValidationSeverity.Error,
                            $"ModifyManagedReferences expects a MonoBehaviour instance, found '{obj.GetType().Name}'.",
                            FieldPath));
                        break;
                    }

                    var host = ResolveObjectTypeTree(sourceFile, objInfo, ExternalTypeTree);
                    if (host == null || host.m_Nodes.Count == 0)
                    {
                        issues.Add(new AssetEditValidationIssue(
                            "MISSING_TYPETREE",
                            AssetEditValidationSeverity.Error,
                            BuildMissingTypeTreeIssueMessage(sourceFile, objInfo, "SerializeReference (ManagedReferencesRegistry) editing"),
                            FieldPath));
                        break;
                    }

                    if (AfterState.TypedValue is not ManagedReferenceEditSpec graph)
                        throw new InvalidDataException("A managed edit requires a typed MonoBehaviour and a graph.");
                    using var clone = sourceFile.reader.Clone();
                    var reader = new ObjectReader(clone, sourceFile, objInfo);
                    reader.Reset();
                    ManagedReferenceEditor.Preview(sourceFile, host, TypeTreeHelper.ReadType(host, reader), graph);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException
                    or NotSupportedException or OverflowException or EndOfStreamException)
                {
                    issues.Add(new AssetEditValidationIssue("INVALID_MANAGED_GRAPH", AssetEditValidationSeverity.Error,
                        ex.Message, FieldPath));
                }
                break;

            case AssetEditCommandKind.GenericSerializedField:
                ValidateGenericSerializedFieldCommand(sourceFile, objInfo, issues);
                break;

            case AssetEditCommandKind.ReplaceAudioClip:
                ValidateAudioClipCommand(obj, sourceFile, issues);
                break;

            case AssetEditCommandKind.ModifyAnimationClip:
                ValidateAnimationClipCommand(obj, sourceFile, issues);
                break;

            case AssetEditCommandKind.ReplaceRawObjectPayload:
                ValidateRawObjectPayloadCommand(sourceFile, objInfo, issues);
                break;

            default:
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_COMMAND_KIND",
                    AssetEditValidationSeverity.Error,
                    $"Unsupported command kind '{Kind}'."));
                break;
        }
    }

    private void ValidateTextAssetCommand(Object obj, List<AssetEditValidationIssue> issues)
    {
        if (obj is not TextAsset)
        {
            issues.Add(new AssetEditValidationIssue(
                "TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"ReplaceTextAsset expects a TextAsset instance, found '{obj.GetType().Name}'."));
            return;
        }

        byte[]? bytes = AfterState.TypedValue as byte[] ?? AfterState.GetRawBytesCopy();
        if (bytes == null)
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_TEXT_PAYLOAD",
                AssetEditValidationSeverity.Error,
                "ReplaceTextAsset command requires a non-null byte[] payload in AfterState."));
            return;
        }


        if (AfterState.Metadata.TryGetValue("requireValidUtf8", out string? reqUtf8)
            && string.Equals(reqUtf8, "true", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _ = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                issues.Add(new AssetEditValidationIssue(
                    "INVALID_UTF8",
                    AssetEditValidationSeverity.Error,
                    $"TextAsset payload is not valid UTF-8: {ex.Message}",
                    "m_Script"));
            }
        }
    }

    private void ValidateTexture2DCommand(Object obj, SerializedFile sourceFile, List<AssetEditValidationIssue> issues)
    {
        if (obj is not Texture2D)
        {
            issues.Add(new AssetEditValidationIssue(
                "TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"ReplaceTexture2D expects a Texture2D instance, found '{obj.GetType().Name}'."));
            return;
        }

        int width;
        int height;
        TextureFormat format;
        int mipCount;
        byte[]? imageData;
        bool? writeToStreamedResS;

        if (AfterState.TypedValue is Texture2DReplacementSpec spec)
        {
            width = spec.Width;
            height = spec.Height;
            format = spec.Format;
            mipCount = spec.MipCount;
            imageData = spec.ImageData;
            writeToStreamedResS = spec.WriteToStreamedResS;
        }
        else if (AfterState.TypedValue is Texture2DEditRequest req)
        {
            width = req.Width;
            height = req.Height;
            format = req.Format;
            mipCount = req.MipCount;
            imageData = req.ImageData;
            writeToStreamedResS = req.WriteToStreamedResS;
        }
        else
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_TEXTURE_SPEC",
                AssetEditValidationSeverity.Error,
                "ReplaceTexture2D requires a Texture2DReplacementSpec or Texture2DEditRequest in AfterState."));
            return;
        }

        var profile = UnityFormatProfile.FromSerializedFile(sourceFile);

        if (width <= 0 || width > 16384)
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_TEXTURE_WIDTH",
                AssetEditValidationSeverity.Error,
                $"Texture2D width ({width}) must be between 1 and 16384.",
                "m_Width"));
        }

        if (height <= 0 || height > 16384)
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_TEXTURE_HEIGHT",
                AssetEditValidationSeverity.Error,
                $"Texture2D height ({height}) must be between 1 and 16384.",
                "m_Height"));
        }

        if (!Enum.IsDefined(typeof(TextureFormat), format))
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_TEXTURE_FORMAT",
                AssetEditValidationSeverity.Error,
                $"Texture2D format '{(int)format}' is not a valid Unity TextureFormat.",
                "m_TextureFormat"));
        }
        else if (profile.IsBigEndian && !IsBigEndianSupportedTextureFormat(format))
        {
            issues.Add(new AssetEditValidationIssue(
                "UNSUPPORTED_BIG_ENDIAN_TEXEL_FORMAT",
                AssetEditValidationSeverity.Error,
                $"Big-endian Texture2D replacement is not supported for multi-byte texel format '{format}'. Only byte-ordered or block-compressed formats (RGBA32, ARGB32, BGRA32, RGB24, BGR24, Alpha8, R8, DXT/BC, ETC/EAC, ASTC) are supported.",
                "m_TextureFormat"));
        }

        if (writeToStreamedResS == true && !profile.IsStrippedVersion && !profile.HasTextureStreamData)
        {
            issues.Add(new AssetEditValidationIssue(
                "UNSUPPORTED_TEXTURE_STREAM_DATA",
                AssetEditValidationSeverity.Error,
                $"Texture2D streamed .resS storage requires Unity 5.3 or newer (file version is '{sourceFile.unityVersion}').",
                "m_StreamData"));
        }

        if (width > 0 && height > 0)
        {
            int maxMips = Texture2DReplacementSpec.ComputeMaxMipCount(width, height);
            if (mipCount < 1 || mipCount > maxMips)
            {
                issues.Add(new AssetEditValidationIssue(
                    "INVALID_MIP_COUNT",
                    AssetEditValidationSeverity.Error,
                    $"Texture2D mip count ({mipCount}) must be between 1 and {maxMips} for {width}x{height}.",
                    "m_MipCount"));
            }
            else if (!profile.IsStrippedVersion && !profile.HasTextureMipCount && mipCount > 1 && mipCount != maxMips)
            {
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_PARTIAL_MIP_CHAIN",
                    AssetEditValidationSeverity.Error,
                    $"Unity < 5.2 Texture2D stores boolean m_MipMap only (single mip=1 or complete chain={maxMips} for {width}x{height}; requested {mipCount} mip(s)).",
                    "m_MipMap"));
            }
        }

        if (imageData == null || imageData.Length == 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "EMPTY_TEXTURE_PAYLOAD",
                AssetEditValidationSeverity.Error,
                "Texture2D replacement image data cannot be empty.",
                "image data"));
        }
        else if (width > 0 && height > 0 && mipCount >= 1
                 && TryComputeExactUncompressedTextureBytes(width, height, mipCount, format, out long expectedBytes)
                 && imageData.LongLength != expectedBytes)
        {
            issues.Add(new AssetEditValidationIssue(
                "TEXTURE_BYTE_LENGTH_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"Texture2D payload length ({imageData.LongLength} bytes) does not match expected {expectedBytes} bytes for {width}x{height} {format} ({mipCount} mip(s)).",
                "image data"));
        }
    }

    private static bool IsBigEndianSupportedTextureFormat(TextureFormat format) => format is
        TextureFormat.RGBA32
        or TextureFormat.ARGB32
        or TextureFormat.BGRA32
        or TextureFormat.RGB24
        or TextureFormat.BGR24
        or TextureFormat.Alpha8
        or TextureFormat.R8
        or TextureFormat.DXT1
        or TextureFormat.DXT3
        or TextureFormat.DXT5
        or TextureFormat.DXT1Crunched
        or TextureFormat.DXT5Crunched
        or TextureFormat.BC4
        or TextureFormat.BC5
        or TextureFormat.BC6H
        or TextureFormat.BC7
        or TextureFormat.ETC_RGB4
        or TextureFormat.ETC2_RGB
        or TextureFormat.ETC2_RGBA1
        or TextureFormat.ETC2_RGBA8
        or TextureFormat.ETC_RGB4_3DS
        or TextureFormat.ETC_RGBA8_3DS
        or TextureFormat.ETC_RGB4Crunched
        or TextureFormat.ETC2_RGBA8Crunched
        or TextureFormat.EAC_R
        or TextureFormat.EAC_R_SIGNED
        or TextureFormat.EAC_RG
        or TextureFormat.EAC_RG_SIGNED
        or TextureFormat.ASTC_RGB_4x4
        or TextureFormat.ASTC_RGB_5x5
        or TextureFormat.ASTC_RGB_6x6
        or TextureFormat.ASTC_RGB_8x8
        or TextureFormat.ASTC_RGB_10x10
        or TextureFormat.ASTC_RGB_12x12
        or TextureFormat.ASTC_RGBA_4x4
        or TextureFormat.ASTC_RGBA_5x5
        or TextureFormat.ASTC_RGBA_6x6
        or TextureFormat.ASTC_RGBA_8x8
        or TextureFormat.ASTC_RGBA_10x10
        or TextureFormat.ASTC_RGBA_12x12
        or TextureFormat.ASTC_HDR_4x4
        or TextureFormat.ASTC_HDR_5x5
        or TextureFormat.ASTC_HDR_6x6
        or TextureFormat.ASTC_HDR_8x8
        or TextureFormat.ASTC_HDR_10x10
        or TextureFormat.ASTC_HDR_12x12;

    private void ValidateMaterialCommand(Object obj, SerializedFile sourceFile, List<AssetEditValidationIssue> issues)
    {
        if (obj is not Material)
        {
            issues.Add(new AssetEditValidationIssue(
                "TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"ModifyMaterialProperty expects a Material instance, found '{obj.GetType().Name}'."));
            return;
        }

        if (AfterState.TypedValue is not MaterialEditSpec spec)
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_MATERIAL_SPEC",
                AssetEditValidationSeverity.Error,
                "ModifyMaterialProperty requires a MaterialEditSpec in AfterState."));
            return;
        }

        bool hasAnyChange =
            (spec.Colors is { Count: > 0 })
            || (spec.Floats is { Count: > 0 })
            || (spec.Ints is { Count: > 0 })
            || (spec.Textures is { Count: > 0 })
            || (spec.RemoveProperties is { Count: > 0 })
            || spec.ShaderPPtr.HasValue
            || spec.CustomRenderQueue.HasValue
            || spec.EnableInstancingVariants.HasValue
            || spec.DoubleSidedGI.HasValue
            || (spec.AddValidKeywords is { Count: > 0 })
            || (spec.RemoveValidKeywords is { Count: > 0 });

        if (!hasAnyChange)
        {
            issues.Add(new AssetEditValidationIssue(
                "EMPTY_MATERIAL_EDIT",
                AssetEditValidationSeverity.Error,
                "MaterialEditSpec must specify at least one property, texture, shader, keyword, or render-state change."));
        }

        if (spec.Floats != null)
        {
            foreach (var kv in spec.Floats)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_PROPERTY_NAME",
                        AssetEditValidationSeverity.Error,
                        "Material float property name cannot be empty.",
                        "m_SavedProperties.m_Floats"));
                }
                if (!float.IsFinite(kv.Value))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "NON_FINITE_FLOAT",
                        AssetEditValidationSeverity.Error,
                        $"Material float property '{kv.Key}' must be finite (got {kv.Value}).",
                        $"m_SavedProperties.m_Floats.{kv.Key}"));
                }
            }
        }

        if (spec.Colors != null)
        {
            foreach (var kv in spec.Colors)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_PROPERTY_NAME",
                        AssetEditValidationSeverity.Error,
                        "Material color property name cannot be empty.",
                        "m_SavedProperties.m_Colors"));
                }
                Color c = kv.Value;
                if (!float.IsFinite(c.R) || !float.IsFinite(c.G) || !float.IsFinite(c.B) || !float.IsFinite(c.A))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "NON_FINITE_COLOR",
                        AssetEditValidationSeverity.Error,
                        $"Material color property '{kv.Key}' contains non-finite RGBA component(s).",
                        $"m_SavedProperties.m_Colors.{kv.Key}"));
                }
            }
        }

        var profile = UnityFormatProfile.FromSerializedFile(sourceFile);

        if (spec.Ints is { Count: > 0 })
        {
            if (!profile.IsStrippedVersion && !profile.HasMaterialInts)
            {
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_MATERIAL_INTS",
                    AssetEditValidationSeverity.Error,
                    $"Material m_SavedProperties.m_Ints requires Unity 2021.1 or newer (file version is '{sourceFile.unityVersion}').",
                    "m_SavedProperties.m_Ints"));
            }

            foreach (var kv in spec.Ints)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_PROPERTY_NAME",
                        AssetEditValidationSeverity.Error,
                        "Material integer property name cannot be empty.",
                        "m_SavedProperties.m_Ints"));
                }
            }
        }

        if (!profile.IsStrippedVersion)
        {
            if (spec.DoubleSidedGI.HasValue && !profile.HasMaterialDoubleSidedGI)
            {
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_MATERIAL_DOUBLE_SIDED_GI",
                    AssetEditValidationSeverity.Error,
                    $"Material m_DoubleSidedGI requires Unity 2017.1 or newer (file version is '{sourceFile.unityVersion}').",
                    "m_DoubleSidedGI"));
            }

            if (spec.EnableInstancingVariants.HasValue && !profile.HasMaterialInstancingAndDisabledPasses)
            {
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_MATERIAL_INSTANCING_VARIANTS",
                    AssetEditValidationSeverity.Error,
                    $"Material m_EnableInstancingVariants requires Unity 5.6 or newer (file version is '{sourceFile.unityVersion}').",
                    "m_EnableInstancingVariants"));
            }

            if (spec.CustomRenderQueue.HasValue && !profile.HasMaterialCustomRenderQueue)
            {
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_MATERIAL_CUSTOM_RENDER_QUEUE",
                    AssetEditValidationSeverity.Error,
                    $"Material m_CustomRenderQueue requires Unity 4.3 or newer (file version is '{sourceFile.unityVersion}').",
                    "m_CustomRenderQueue"));
            }

            if ((spec.AddValidKeywords is { Count: > 0 } || spec.RemoveValidKeywords is { Count: > 0 })
                && profile.MaterialKeywordStyle == MaterialKeywordStyle.None)
            {
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_MATERIAL_KEYWORDS",
                    AssetEditValidationSeverity.Error,
                    $"Material shader keywords require Unity 4.1 or newer (file version is '{sourceFile.unityVersion}').",
                    "m_ShaderKeywords"));
            }
        }

        if (spec.Textures != null)
        {
            foreach (var tex in spec.Textures)
            {
                if (tex == null || string.IsNullOrWhiteSpace(tex.PropertyName))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_TEXTURE_PROPERTY",
                        AssetEditValidationSeverity.Error,
                        "Material texture patch must specify a non-empty PropertyName.",
                        "m_SavedProperties.m_TexEnvs"));
                    continue;
                }

                if (tex.Scale.HasValue && (!float.IsFinite(tex.Scale.Value.X) || !float.IsFinite(tex.Scale.Value.Y)))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "NON_FINITE_VECTOR2",
                        AssetEditValidationSeverity.Error,
                        $"Material texture '{tex.PropertyName}' Scale must contain finite floats.",
                        $"m_SavedProperties.m_TexEnvs.{tex.PropertyName}.m_Scale"));
                }

                if (tex.Offset.HasValue && (!float.IsFinite(tex.Offset.Value.X) || !float.IsFinite(tex.Offset.Value.Y)))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "NON_FINITE_VECTOR2",
                        AssetEditValidationSeverity.Error,
                        $"Material texture '{tex.PropertyName}' Offset must contain finite floats.",
                        $"m_SavedProperties.m_TexEnvs.{tex.PropertyName}.m_Offset"));
                }
            }
        }

        if (spec.RemoveProperties != null)
        {
            foreach (string prop in spec.RemoveProperties)
            {
                if (string.IsNullOrWhiteSpace(prop))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_PROPERTY_NAME",
                        AssetEditValidationSeverity.Error,
                        "Material RemoveProperties cannot contain empty or whitespace property names.",
                        "m_SavedProperties"));
                }
            }
        }

        ValidateKeywords(spec.AddValidKeywords, "AddValidKeywords", issues);
        ValidateKeywords(spec.RemoveValidKeywords, "RemoveValidKeywords", issues);
        StructuredReferenceValidator.ValidateMaterialReferences((Material)obj, sourceFile, spec, issues);
    }

    private static void ValidateKeywords(IReadOnlyList<string>? keywords, string group, List<AssetEditValidationIssue> issues)
    {
        if (keywords == null)
        {
            return;
        }

        foreach (string kw in keywords)
        {
            if (string.IsNullOrWhiteSpace(kw) || kw.Any(char.IsWhiteSpace))
            {
                issues.Add(new AssetEditValidationIssue(
                    "INVALID_SHADER_KEYWORD",
                    AssetEditValidationSeverity.Error,
                    $"Material {group} contains empty or whitespace-delimited keyword '{kw}'.",
                    "m_ValidKeywords"));
            }
        }
    }

    private void ValidateTransformCommand(Object obj, List<AssetEditValidationIssue> issues)
    {
        if (obj is not Transform)
        {
            issues.Add(new AssetEditValidationIssue(
                "TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"ModifyTransform expects a Transform or RectTransform instance, found '{obj.GetType().Name}'."));
            return;
        }

        if (AfterState.TypedValue is not TransformEditSpec spec)
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_TRANSFORM_SPEC",
                AssetEditValidationSeverity.Error,
                "ModifyTransform requires a TransformEditSpec in AfterState."));
            return;
        }

        if (!spec.HasChanges)
        {
            issues.Add(new AssetEditValidationIssue(
                "EMPTY_TRANSFORM_EDIT",
                AssetEditValidationSeverity.Error,
                "TransformEditSpec must specify at least one of LocalPosition, LocalRotation, or LocalScale."));
        }

        if (spec.LocalPosition.HasValue)
        {
            var p = spec.LocalPosition.Value;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
            {
                issues.Add(new AssetEditValidationIssue(
                    "NON_FINITE_VECTOR3",
                    AssetEditValidationSeverity.Error,
                    $"Transform LocalPosition components must be finite floats (got ({p.X}, {p.Y}, {p.Z})).",
                    "m_LocalPosition"));
            }
        }

        if (spec.LocalRotation.HasValue)
        {
            var r = spec.LocalRotation.Value;
            if (!float.IsFinite(r.X) || !float.IsFinite(r.Y) || !float.IsFinite(r.Z) || !float.IsFinite(r.W))
            {
                issues.Add(new AssetEditValidationIssue(
                    "NON_FINITE_QUATERNION",
                    AssetEditValidationSeverity.Error,
                    $"Transform LocalRotation components must be finite floats (got ({r.X}, {r.Y}, {r.Z}, {r.W})).",
                    "m_LocalRotation"));
            }
            else
            {
                float normSq = r.X * r.X + r.Y * r.Y + r.Z * r.Z + r.W * r.W;
                if (normSq <= 1e-12f)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "DEGENERATE_QUATERNION",
                        AssetEditValidationSeverity.Error,
                        "Transform LocalRotation cannot be a zero-length quaternion.",
                        "m_LocalRotation"));
                }
            }
        }

        if (spec.LocalScale.HasValue)
        {
            var s = spec.LocalScale.Value;
            if (!float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.Z))
            {
                issues.Add(new AssetEditValidationIssue(
                    "NON_FINITE_VECTOR3",
                    AssetEditValidationSeverity.Error,
                    $"Transform LocalScale components must be finite floats (got ({s.X}, {s.Y}, {s.Z})).",
                    "m_LocalScale"));
            }
        }
    }

    private void ValidateMonoBehaviourCommand(
        Object obj,
        SerializedFile sourceFile,
        ObjectInfo objInfo,
        List<AssetEditValidationIssue> issues)
    {
        if (obj is not MonoBehaviour)
        {
            issues.Add(new AssetEditValidationIssue(
                "TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"ModifyMonoBehaviourField expects a MonoBehaviour instance, found '{obj.GetType().Name}'."));
            return;
        }

        if (AfterState.TypedValue is not IReadOnlyList<MonoBehaviourFieldPatch> patches || patches.Count == 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "EMPTY_MONOBEHAVIOUR_PATCHES",
                AssetEditValidationSeverity.Error,
                "ModifyMonoBehaviourField requires at least one MonoBehaviourFieldPatch in AfterState."));
            return;
        }

        var typeTree = ResolveObjectTypeTree(sourceFile, objInfo, ExternalTypeTree);
        if (typeTree == null || typeTree.m_Nodes.Count == 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_TYPETREE",
                AssetEditValidationSeverity.Error,
                BuildMissingTypeTreeIssueMessage(sourceFile, objInfo, "MonoBehaviour field editing"),
                FieldPath));
            return;
        }

        var genericPatches = patches
            .Select(static p => new GenericSerializedFieldPatch(p?.FieldPath ?? string.Empty, p?.ValueText ?? string.Empty))
            .ToArray();
        TypeTreeFieldPatcher.ValidatePatches(sourceFile, objInfo, typeTree, genericPatches, issues);
    }

    private void ValidateGenericSerializedFieldCommand(
        SerializedFile sourceFile,
        ObjectInfo objInfo,
        List<AssetEditValidationIssue> issues)
    {
        if (AfterState.TypedValue is not IReadOnlyList<GenericSerializedFieldPatch> patches || patches.Count == 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "EMPTY_GENERIC_PATCHES",
                AssetEditValidationSeverity.Error,
                "GenericSerializedField requires at least one GenericSerializedFieldPatch in AfterState."));
            return;
        }

        var typeTree = ResolveObjectTypeTree(sourceFile, objInfo, ExternalTypeTree);
        if (typeTree == null || typeTree.m_Nodes.Count == 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_TYPETREE",
                AssetEditValidationSeverity.Error,
                BuildMissingTypeTreeIssueMessage(sourceFile, objInfo, "Generic serialized field editing"),
                FieldPath));
            return;
        }

        TypeTreeFieldPatcher.ValidatePatches(sourceFile, objInfo, typeTree, patches, issues);
    }

    private void ValidateAudioClipCommand(Object obj, SerializedFile sourceFile, List<AssetEditValidationIssue> issues)
    {
        if (obj is not AudioClip)
        {
            issues.Add(new AssetEditValidationIssue(
                "TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"ReplaceAudioClip expects an AudioClip instance, found '{obj.GetType().Name}'."));
            return;
        }

        if (AfterState.TypedValue is not AudioClipReplacementSpec spec)
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_AUDIOCLIP_SPEC",
                AssetEditValidationSeverity.Error,
                "ReplaceAudioClip requires an AudioClipReplacementSpec in AfterState."));
            return;
        }

        var profile = UnityFormatProfile.FromSerializedFile(sourceFile);
        if (!profile.IsStrippedVersion)
        {
            if (!profile.HasAudioClipV5)
            {
                if (!spec.SupportsLegacyPre5)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "UNSUPPORTED_LEGACY_AUDIO_PAYLOAD",
                        AssetEditValidationSeverity.Error,
                        $"Unity < 5.0 AudioClip ('{sourceFile.unityVersion}') does not support FSB5-only audio payloads; provide a legacy audio payload via FromLegacyAudioBytes/FromLegacyAudioFile or WAV via FromWavBytes/FromWavFile.",
                        "m_AudioData"));
                }

                if (spec.WriteToStreamedResource == true && !profile.HasAudioClipStreamField)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "UNSUPPORTED_LEGACY_AUDIO_STREAM",
                        AssetEditValidationSeverity.Error,
                        $"AudioClip external streaming requires Unity 3.2 or newer (file version is '{sourceFile.unityVersion}').",
                        "m_Stream"));
                }
            }
            else if (!spec.SupportsUnity5Plus)
            {
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_UNITY5_AUDIO_PAYLOAD",
                    AssetEditValidationSeverity.Error,
                    $"Unity 5.0+ AudioClip ('{sourceFile.unityVersion}') requires an FSB5 or WAV audio payload (FromWavBytes/FromWavFile/FromFsb5Bytes/FromFsb5File); legacy pre-5.0 raw payloads are not supported.",
                    "m_AudioData"));
            }
        }
    }

    private void ValidateAnimationClipCommand(Object obj, SerializedFile sourceFile, List<AssetEditValidationIssue> issues)
    {
        if (obj is not AnimationClip)
        {
            issues.Add(new AssetEditValidationIssue(
                "TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"ModifyAnimationClip expects an AnimationClip instance, found '{obj.GetType().Name}'."));
            return;
        }

        if (AfterState.TypedValue is not AnimationClipReplacementSpec spec)
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_ANIMATIONCLIP_SPEC",
                AssetEditValidationSeverity.Error,
                "ModifyAnimationClip requires an AnimationClipReplacementSpec in AfterState."));
            return;
        }

        if (spec.SampleRate.HasValue && (!float.IsFinite(spec.SampleRate.Value) || spec.SampleRate.Value <= 0f))
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_SAMPLE_RATE",
                AssetEditValidationSeverity.Error,
                $"AnimationClip sample rate ({spec.SampleRate.Value}) must be finite and positive.",
                "m_SampleRate"));
        }

        var profile = UnityFormatProfile.FromSerializedFile(sourceFile);
        if (!profile.IsStrippedVersion && !profile.HasAnimationClipEulerCurves && spec.EulerCurves.Count > 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "UNSUPPORTED_ANIMATION_EULER_CURVES",
                AssetEditValidationSeverity.Error,
                $"AnimationClip m_EulerCurves requires Unity 5.3 or newer (file version is '{sourceFile.unityVersion}').",
                "m_EulerCurves"));
        }
    }

    private void ValidateRawObjectPayloadCommand(
        SerializedFile sourceFile,
        ObjectInfo objInfo,
        List<AssetEditValidationIssue> issues)
    {
        byte[]? rawPayload = AfterState.TypedValue as byte[] ?? AfterState.GetRawBytesCopy();
        if (rawPayload == null || rawPayload.Length == 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "EMPTY_RAW_PAYLOAD",
                AssetEditValidationSeverity.Error,
                "ReplaceRawObjectPayload requires a non-empty replacement byte[] payload."));
            return;
        }


        var typeTree = ResolveObjectTypeTree(sourceFile, objInfo, ExternalTypeTree);
        if (typeTree is { m_Nodes.Count: > 0 })
        {
            try
            {
                var profile = UnityFormatProfile.FromSerializedFile(sourceFile);
                int leadPad = (int)(objInfo.byteStart & 3L);
                byte[] buffer = leadPad == 0 ? rawPayload : CreateLeadPaddedBuffer(rawPayload, leadPad);
                using var ms = new ReadOnlyMemoryStream(buffer);
                using var fr = FileReader.OpenPlain("validate_raw.assets", ms);
                fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
                var syntheticInfo = new ObjectInfo
                {
                    byteStart = leadPad,
                    byteSize = checked((uint)rawPayload.Length),
                    classID = objInfo.classID,
                    typeID = objInfo.typeID,
                    m_PathID = objInfo.m_PathID,
                    serializedType = objInfo.serializedType
                };
                var reader = new ObjectReader(fr, sourceFile, syntheticInfo);
                reader.Reset();
                _ = TypeTreeHelper.ReadType(typeTree, reader);
                if (reader.Position - leadPad != rawPayload.Length)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "RAW_PAYLOAD_TYPETREE_SIZE_MISMATCH",
                        AssetEditValidationSeverity.Error,
                        $"Raw replacement payload TypeTree consumed {reader.Position - leadPad} of {rawPayload.Length} bytes."));
                }
            }
            catch (Exception ex)
            {
                issues.Add(new AssetEditValidationIssue(
                    "RAW_PAYLOAD_TYPETREE_PARSE_FAILED",
                    AssetEditValidationSeverity.Error,
                    $"Raw replacement payload failed TypeTree parse validation: {ex.Message}"));
            }
        }
    }

    private static TypeTree? ResolveObjectTypeTree(SerializedFile sourceFile, ObjectInfo objInfo, TypeTree? externalTypeTree)
    {
        if (externalTypeTree is { m_Nodes.Count: > 0 })
        {
            return externalTypeTree;
        }
        if (objInfo.serializedType?.m_Type is { m_Nodes.Count: > 0 } embedded)
        {
            return embedded;
        }
        if (objInfo.serializedType != null
            && sourceFile.assetsManager?.TypeTreeStore?.GetExactTypeTree(
                objInfo.serializedType,
                sourceFile.EffectiveVersion,
                sourceFile.buildType) is { m_Nodes.Count: > 0 } learned)
        {
            return learned;
        }
        return null;
    }

    private static string BuildMissingTypeTreeIssueMessage(SerializedFile sourceFile, ObjectInfo objInfo, string operationLabel)
    {
        bool hasOldTypeHash = AssetEditCapabilityQuery.HasNonZeroHash(objInfo.serializedType?.m_OldTypeHash)
            || AssetEditCapabilityQuery.HasNonZeroHash(objInfo.serializedType?.m_TypeTreeHash);
        bool hasScriptIdHash = AssetEditCapabilityQuery.HasNonZeroHash(objInfo.serializedType?.m_ScriptID);
        return AssetEditCapabilityRegistry.BuildMissingTypeTreeDiagnostic(
            (ClassIDType)objInfo.classID,
            sourceFile.header.m_Version,
            sourceFile.unityVersion,
            hasOldTypeHash,
            hasScriptIdHash,
            $"{operationLabel} (PathID {objInfo.m_PathID})");
    }

    private static byte[] CreateLeadPaddedBuffer(byte[] payload, int leadPad)
    {
        var padded = new byte[checked(leadPad + payload.Length)];
        Buffer.BlockCopy(payload, 0, padded, leadPad, payload.Length);
        return padded;
    }

    private static bool TryComputeExactUncompressedTextureBytes(
        int width,
        int height,
        int mipCount,
        TextureFormat format,
        out long expectedBytes)
    {
        int bytesPerPixel = format switch
        {
            TextureFormat.Alpha8 or TextureFormat.R8 => 1,
            TextureFormat.ARGB4444 or TextureFormat.RGB565 or TextureFormat.RGBA4444 or TextureFormat.R16 or TextureFormat.RG16 or TextureFormat.RHalf => 2,
            TextureFormat.RGB24 or TextureFormat.BGR24 => 3,
            TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.BGRA32 or TextureFormat.RGHalf or TextureFormat.RFloat or TextureFormat.RG32 or TextureFormat.RGB9e5Float => 4,
            TextureFormat.RGB48 => 6,
            TextureFormat.RGBAHalf or TextureFormat.RGFloat or TextureFormat.RGBA64 => 8,
            TextureFormat.RGBFloat => 12,
            TextureFormat.RGBAFloat or TextureFormat.ARGBFloat => 16,
            _ => 0
        };

        if (bytesPerPixel == 0)
        {
            expectedBytes = 0;
            return false;
        }

        long total = 0;
        int w = width;
        int h = height;
        for (int m = 0; m < mipCount; m++)
        {
            total = checked(total + (long)w * h * bytesPerPixel);
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
        }

        expectedBytes = total;
        return true;
    }

    internal static string DeriveMaterialFieldPath(MaterialEditSpec spec)
    {
        var keys = new List<string>();
        if (spec.Colors != null) keys.AddRange(spec.Colors.Keys.Select(static k => $"m_Colors.{k}"));
        if (spec.Floats != null) keys.AddRange(spec.Floats.Keys.Select(static k => $"m_Floats.{k}"));
        if (spec.Ints != null) keys.AddRange(spec.Ints.Keys.Select(static k => $"m_Ints.{k}"));
        if (spec.Textures != null) keys.AddRange(spec.Textures.Where(static t => t != null).Select(static t => $"m_TexEnvs.{t.PropertyName}"));
        if (spec.RemoveProperties != null) keys.AddRange(spec.RemoveProperties.Select(static k => $"remove:{k}"));
        if (spec.ShaderPPtr.HasValue) keys.Add("m_Shader");
        if (spec.CustomRenderQueue.HasValue) keys.Add("m_CustomRenderQueue");
        if (spec.EnableInstancingVariants.HasValue) keys.Add("m_EnableInstancingVariants");
        if (spec.DoubleSidedGI.HasValue) keys.Add("m_DoubleSidedGI");
        if (spec.AddValidKeywords is { Count: > 0 } || spec.RemoveValidKeywords is { Count: > 0 }) keys.Add("m_ValidKeywords");
        return keys.Count > 0 ? string.Join(", ", keys) : "m_SavedProperties";
    }

    private static string DeriveTransformFieldPath(TransformEditSpec spec)
    {
        var parts = new List<string>(3);
        if (spec.LocalPosition.HasValue) parts.Add("m_LocalPosition");
        if (spec.LocalRotation.HasValue) parts.Add("m_LocalRotation");
        if (spec.LocalScale.HasValue) parts.Add("m_LocalScale");
        return parts.Count > 0 ? string.Join(", ", parts) : "Transform";
    }

    private static string BuildDefaultDescription(
        AssetEditCommandKind kind,
        AssetEditTarget target,
        string fieldPath,
        AssetEditStateSnapshot afterState)
    {
        string targetLabel = string.IsNullOrWhiteSpace(target.AssetName)
            ? $"{target.ClassId}#{target.PathId}"
            : $"{target.ClassId} '{target.AssetName}'#{target.PathId}";
        return string.IsNullOrWhiteSpace(fieldPath)
            ? $"{kind} on {targetLabel}: {afterState.Summary}"
            : $"{kind} ({fieldPath}) on {targetLabel}: {afterState.Summary}";
    }
}

/// <summary>
/// Deterministic in-memory staging queue for typed <see cref="AssetEditCommand"/> edits with
/// full Undo/Redo support and coalescing inspection, performing zero disk writes.
/// </summary>
public sealed class AssetEditCommandHistory
{
    private readonly List<AssetEditCommand> _active = new();
    private readonly Stack<AssetEditCommand> _redo = new();

    public bool CanUndo => _active.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int ActiveCount => _active.Count;
    public int RedoCount => _redo.Count;
    public bool HasPendingEdits => _active.Count > 0;

    public void Stage(AssetEditCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _active.Add(command);
        _redo.Clear();
    }

    public AssetEditCommand? Undo()
    {
        if (_active.Count == 0)
        {
            return null;
        }

        int lastIdx = _active.Count - 1;
        AssetEditCommand popped = _active[lastIdx];
        _active.RemoveAt(lastIdx);
        _redo.Push(popped);
        return popped;
    }

    public AssetEditCommand? Redo()
    {
        if (_redo.Count == 0)
        {
            return null;
        }

        AssetEditCommand restored = _redo.Pop();
        _active.Add(restored);
        return restored;
    }

    public void Clear()
    {
        _active.Clear();
        _redo.Clear();
    }

    public IReadOnlyList<AssetEditCommand> GetActiveCommands() => _active.ToArray();

    /// <summary>
    /// Coalesces redundant whole-object or identical-field commands targeting the same asset while
    /// preserving the initial <see cref="AssetEditCommand.BeforeState"/> and final <see cref="AssetEditCommand.AfterState"/>.
    /// </summary>
    public IReadOnlyList<AssetEditCommand> GetCoalescedCommands()
    {
        if (_active.Count <= 1)
        {
            return _active.ToArray();
        }

        var result = new List<AssetEditCommand>(_active.Count);
        foreach (var cmd in _active)
        {
            int mergeIdx = FindCoalesceTargetIndex(result, cmd);
            if (mergeIdx < 0)
            {
                result.Add(cmd);
                continue;
            }

            AssetEditCommand prev = result[mergeIdx];
            AssetEditCommand merged = CoalescePair(prev, cmd);
            result[mergeIdx] = merged;
        }

        return result;
    }

    public IReadOnlyList<AssetEditTarget> GetAffectedTargets()
    {
        var seen = new HashSet<TargetIdentityKey>(TargetIdentityKeyComparer.Instance);
        var targets = new List<AssetEditTarget>();
        foreach (var cmd in _active)
        {
            var key = new TargetIdentityKey(
                cmd.Target.ContainerFilePath ?? string.Empty,
                cmd.Target.SerializedFileName ?? string.Empty,
                cmd.Target.PathId);
            if (seen.Add(key))
            {
                targets.Add(cmd.Target);
            }
        }
        return targets;
    }

    public IReadOnlyList<string> GetAffectedContainerPaths()
    {
        var comparer = SafePathValidator.PathComparer;
        return _active
            .Select(static c => c.Target.ContainerFilePath)
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Distinct(comparer)
            .OrderBy(static p => p, comparer)
            .ToArray();
    }

    private readonly record struct TargetIdentityKey(string ContainerFilePath, string SerializedFileName, long PathId);

    private sealed class TargetIdentityKeyComparer : IEqualityComparer<TargetIdentityKey>
    {
        public static TargetIdentityKeyComparer Instance { get; } = new();

        public bool Equals(TargetIdentityKey x, TargetIdentityKey y) =>
            x.PathId == y.PathId
            && string.Equals(x.SerializedFileName, y.SerializedFileName, StringComparison.OrdinalIgnoreCase)
            && SafePathValidator.PathComparer.Equals(x.ContainerFilePath, y.ContainerFilePath);

        public int GetHashCode(TargetIdentityKey obj)
        {
            var hash = new HashCode();
            hash.Add(obj.ContainerFilePath, SafePathValidator.PathComparer);
            hash.Add(obj.SerializedFileName, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.PathId);
            return hash.ToHashCode();
        }
    }

    private static int FindCoalesceTargetIndex(List<AssetEditCommand> existing, AssetEditCommand incoming)
    {
        // Only coalesce against the latest command touching the exact same object so cross-command
        // ordering on the same object is never inverted.
        for (int i = existing.Count - 1; i >= 0; i--)
        {
            var prev = existing[i];
            if (!TargetsSameObject(prev.Target, incoming.Target))
            {
                continue;
            }

            if (prev.Kind != incoming.Kind)
            {
                return -1;
            }

            return incoming.Kind switch
            {
                AssetEditCommandKind.ReplaceTextAsset => i,
                AssetEditCommandKind.ReplaceTexture2D => i,
                AssetEditCommandKind.ReplaceAudioClip => i,
                AssetEditCommandKind.ModifyAnimationClip => i,
                AssetEditCommandKind.ReplaceRawObjectPayload => i,
                AssetEditCommandKind.ModifyTransform => i,
                AssetEditCommandKind.ModifyMonoBehaviourField => i,
                AssetEditCommandKind.ModifyManagedReferences => i,
                AssetEditCommandKind.GenericSerializedField => i,
                AssetEditCommandKind.ModifyMaterialProperty => i,
                _ => -1
            };
        }

        return -1;
    }

    private static AssetEditCommand CoalescePair(AssetEditCommand earlier, AssetEditCommand later)
    {
        if (earlier.Kind == AssetEditCommandKind.ModifyMaterialProperty
            && earlier.AfterState.TypedValue is MaterialEditSpec earlierMat
            && later.AfterState.TypedValue is MaterialEditSpec laterMat)
        {
            var mergedMat = MergeMaterialSpecs(earlierMat, laterMat);
            string mergedFieldPath = AssetEditCommand.DeriveMaterialFieldPath(mergedMat);
            var mergedAfter = AssetEditStateSnapshot.FromTypedValue(
                mergedMat,
                $"Material '{earlier.Target.AssetName}' ({mergedFieldPath})");
            return new AssetEditCommand(
                earlier.Kind,
                earlier.Target,
                fieldPath: mergedFieldPath,
                beforeState: earlier.BeforeState,
                afterState: mergedAfter,
                description: later.Description,
                commandId: later.CommandId,
                createdUtc: later.CreatedUtc,
                externalTypeTree: later.ExternalTypeTree ?? earlier.ExternalTypeTree,
                allowExperimental: earlier.AllowExperimental || later.AllowExperimental);
        }

        if (earlier.Kind == AssetEditCommandKind.ModifyTransform
            && earlier.AfterState.TypedValue is TransformEditSpec earlierSpec
            && later.AfterState.TypedValue is TransformEditSpec laterSpec)
        {
            var combinedSpec = new TransformEditSpec
            {
                LocalPosition = laterSpec.LocalPosition ?? earlierSpec.LocalPosition,
                LocalRotation = laterSpec.LocalRotation ?? earlierSpec.LocalRotation,
                LocalScale = laterSpec.LocalScale ?? earlierSpec.LocalScale
            };
            var mergedAfter = AssetEditStateSnapshot.FromTypedValue(
                combinedSpec,
                TransformGameObjectEditor.DescribeTransformSpec(combinedSpec));
            return new AssetEditCommand(
                earlier.Kind,
                earlier.Target,
                fieldPath: string.Equals(earlier.FieldPath, later.FieldPath, StringComparison.Ordinal)
                    ? later.FieldPath
                    : $"{earlier.FieldPath}, {later.FieldPath}",
                beforeState: earlier.BeforeState,
                afterState: mergedAfter,
                description: later.Description,
                commandId: later.CommandId,
                createdUtc: later.CreatedUtc,
                externalTypeTree: later.ExternalTypeTree ?? earlier.ExternalTypeTree,
                allowExperimental: earlier.AllowExperimental || later.AllowExperimental);
        }

        if (earlier.Kind == AssetEditCommandKind.ModifyMonoBehaviourField
            && earlier.AfterState.TypedValue is IReadOnlyList<MonoBehaviourFieldPatch> earlierMb
            && later.AfterState.TypedValue is IReadOnlyList<MonoBehaviourFieldPatch> laterMb)
        {
            var ordered = new List<MonoBehaviourFieldPatch>();
            var indexByPath = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var p in earlierMb.Concat(laterMb))
            {
                string key = p.FieldPath.Trim();
                if (indexByPath.TryGetValue(key, out int existingIdx))
                {
                    ordered[existingIdx] = p;
                }
                else
                {
                    indexByPath[key] = ordered.Count;
                    ordered.Add(p);
                }
            }

            string mergedPath = string.Join(", ", ordered.Select(static p => p.FieldPath.Trim()));
            var mergedAfter = AssetEditStateSnapshot.FromTypedValue(
                ordered.ToArray(),
                string.Create(CultureInfo.InvariantCulture, $"MonoBehaviour {ordered.Count} field patch(es) ({mergedPath})"));
            return new AssetEditCommand(
                earlier.Kind,
                earlier.Target,
                mergedPath,
                beforeState: earlier.BeforeState,
                afterState: mergedAfter,
                description: later.Description,
                commandId: later.CommandId,
                createdUtc: later.CreatedUtc,
                externalTypeTree: later.ExternalTypeTree ?? earlier.ExternalTypeTree,
                allowExperimental: earlier.AllowExperimental || later.AllowExperimental);
        }

        if (earlier.Kind == AssetEditCommandKind.GenericSerializedField
            && earlier.AfterState.TypedValue is IReadOnlyList<GenericSerializedFieldPatch> earlierGen
            && later.AfterState.TypedValue is IReadOnlyList<GenericSerializedFieldPatch> laterGen)
        {
            var ordered = new List<GenericSerializedFieldPatch>();
            var indexByPath = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var p in earlierGen.Concat(laterGen))
            {
                string key = p.FieldPath.Trim();
                if (indexByPath.TryGetValue(key, out int existingIdx))
                {
                    ordered[existingIdx] = p;
                }
                else
                {
                    indexByPath[key] = ordered.Count;
                    ordered.Add(p);
                }
            }

            string mergedPath = string.Join(", ", ordered.Select(static p => p.FieldPath.Trim()));
            var mergedAfter = AssetEditStateSnapshot.FromTypedValue(
                ordered.ToArray(),
                string.Create(CultureInfo.InvariantCulture, $"{earlier.Target.ClassId} {ordered.Count} field patch(es) ({mergedPath})"));
            return new AssetEditCommand(
                earlier.Kind,
                earlier.Target,
                mergedPath,
                beforeState: earlier.BeforeState,
                afterState: mergedAfter,
                description: later.Description,
                commandId: later.CommandId,
                createdUtc: later.CreatedUtc,
                externalTypeTree: later.ExternalTypeTree ?? earlier.ExternalTypeTree,
                allowExperimental: earlier.AllowExperimental || later.AllowExperimental);
        }

        return new AssetEditCommand(
            later.Kind,
            earlier.Target,
            later.FieldPath,
            beforeState: earlier.BeforeState,
            afterState: later.AfterState,
            description: later.Description,
            commandId: later.CommandId,
            createdUtc: later.CreatedUtc,
            externalTypeTree: later.ExternalTypeTree ?? earlier.ExternalTypeTree,
            allowExperimental: earlier.AllowExperimental || later.AllowExperimental);
    }

    private static MaterialEditSpec MergeMaterialSpecs(MaterialEditSpec earlier, MaterialEditSpec later)
    {
        var laterRemoved = later.RemoveProperties != null
            ? new HashSet<string>(later.RemoveProperties, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        Dictionary<string, Color>? colors = MergePropertyDictionary(earlier.Colors, later.Colors, laterRemoved);
        Dictionary<string, float>? floats = MergePropertyDictionary(earlier.Floats, later.Floats, laterRemoved);
        Dictionary<string, int>? ints = MergePropertyDictionary(earlier.Ints, later.Ints, laterRemoved);

        List<MaterialTexturePatch>? textures = null;
        if (earlier.Textures is { Count: > 0 } || later.Textures is { Count: > 0 })
        {
            textures = new List<MaterialTexturePatch>();
            var indexByName = new Dictionary<string, int>(StringComparer.Ordinal);
            if (earlier.Textures != null)
            {
                foreach (var tex in earlier.Textures)
                {
                    if (tex == null || laterRemoved.Contains(tex.PropertyName))
                    {
                        continue;
                    }
                    indexByName[tex.PropertyName] = textures.Count;
                    textures.Add(tex);
                }
            }
            if (later.Textures != null)
            {
                foreach (var tex in later.Textures)
                {
                    if (tex == null)
                    {
                        continue;
                    }
                    if (indexByName.TryGetValue(tex.PropertyName, out int existingIdx))
                    {
                        var prev = textures[existingIdx];
                        textures[existingIdx] = new MaterialTexturePatch(
                            tex.PropertyName,
                            FileId: tex.FileId ?? prev.FileId,
                            PathId: tex.PathId ?? prev.PathId,
                            Scale: tex.Scale ?? prev.Scale,
                            Offset: tex.Offset ?? prev.Offset);
                    }
                    else
                    {
                        indexByName[tex.PropertyName] = textures.Count;
                        textures.Add(tex);
                    }
                }
            }
            if (textures.Count == 0)
            {
                textures = null;
            }
        }

        // Preserve removals from earlier unless later explicitly sets that property again, plus all removals from later
        List<string>? removeProperties = null;
        if (earlier.RemoveProperties is { Count: > 0 } || later.RemoveProperties is { Count: > 0 })
        {
            var laterAddedProps = new HashSet<string>(StringComparer.Ordinal);
            if (later.Colors != null) foreach (var k in later.Colors.Keys) laterAddedProps.Add(k);
            if (later.Floats != null) foreach (var k in later.Floats.Keys) laterAddedProps.Add(k);
            if (later.Ints != null) foreach (var k in later.Ints.Keys) laterAddedProps.Add(k);
            if (later.Textures != null) foreach (var t in later.Textures) if (t != null) laterAddedProps.Add(t.PropertyName);

            var mergedRemovals = new List<string>();
            var seenRemovals = new HashSet<string>(StringComparer.Ordinal);
            if (earlier.RemoveProperties != null)
            {
                foreach (var p in earlier.RemoveProperties)
                {
                    if (!laterAddedProps.Contains(p) && seenRemovals.Add(p))
                    {
                        mergedRemovals.Add(p);
                    }
                }
            }
            if (later.RemoveProperties != null)
            {
                foreach (var p in later.RemoveProperties)
                {
                    if (seenRemovals.Add(p))
                    {
                        mergedRemovals.Add(p);
                    }
                }
            }
            if (mergedRemovals.Count > 0)
            {
                removeProperties = mergedRemovals;
            }
        }

        // Merge keyword additions/removals sequentially
        List<string>? addKeywords = null;
        List<string>? removeKeywords = null;
        if (earlier.AddValidKeywords is { Count: > 0 }
            || earlier.RemoveValidKeywords is { Count: > 0 }
            || later.AddValidKeywords is { Count: > 0 }
            || later.RemoveValidKeywords is { Count: > 0 })
        {
            var adds = new List<string>();
            var addSet = new HashSet<string>(StringComparer.Ordinal);
            var removes = new List<string>();
            var removeSet = new HashSet<string>(StringComparer.Ordinal);

            void ApplyKeywordBatch(IReadOnlyList<string>? toAdd, IReadOnlyList<string>? toRemove)
            {
                if (toAdd != null)
                {
                    foreach (var kw in toAdd)
                    {
                        if (removeSet.Remove(kw))
                        {
                            removes.Remove(kw);
                        }
                        if (addSet.Add(kw))
                        {
                            adds.Add(kw);
                        }
                    }
                }
                if (toRemove != null)
                {
                    foreach (var kw in toRemove)
                    {
                        if (addSet.Remove(kw))
                        {
                            adds.Remove(kw);
                        }
                        if (removeSet.Add(kw))
                        {
                            removes.Add(kw);
                        }
                    }
                }
            }

            ApplyKeywordBatch(earlier.AddValidKeywords, earlier.RemoveValidKeywords);
            ApplyKeywordBatch(later.AddValidKeywords, later.RemoveValidKeywords);

            if (adds.Count > 0) addKeywords = adds;
            if (removes.Count > 0) removeKeywords = removes;
        }

        return new MaterialEditSpec
        {
            Colors = colors,
            Floats = floats,
            Ints = ints,
            Textures = textures,
            RemoveProperties = removeProperties,
            ShaderPPtr = later.ShaderPPtr ?? earlier.ShaderPPtr,
            CustomRenderQueue = later.CustomRenderQueue ?? earlier.CustomRenderQueue,
            EnableInstancingVariants = later.EnableInstancingVariants ?? earlier.EnableInstancingVariants,
            DoubleSidedGI = later.DoubleSidedGI ?? earlier.DoubleSidedGI,
            AddValidKeywords = addKeywords,
            RemoveValidKeywords = removeKeywords
        };
    }

    private static Dictionary<string, T>? MergePropertyDictionary<T>(
        IReadOnlyDictionary<string, T>? earlier,
        IReadOnlyDictionary<string, T>? later,
        HashSet<string> laterRemoved)
    {
        if (earlier is not { Count: > 0 } && later is not { Count: > 0 })
        {
            return null;
        }

        var merged = new Dictionary<string, T>(StringComparer.Ordinal);
        if (earlier != null)
        {
            foreach (var kv in earlier)
            {
                if (!laterRemoved.Contains(kv.Key))
                {
                    merged[kv.Key] = kv.Value;
                }
            }
        }
        if (later != null)
        {
            foreach (var kv in later)
            {
                merged[kv.Key] = kv.Value;
            }
        }
        return merged.Count > 0 ? merged : null;
    }

    private static bool TargetsSameObject(AssetEditTarget a, AssetEditTarget b)
    {
        return a.PathId == b.PathId
            && string.Equals(a.SerializedFileName, b.SerializedFileName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.ContainerFilePath, b.ContainerFilePath, SafePathValidator.PathComparison);
    }
}

/// <summary>
/// General TypeTree-driven field validator and byte-preserving object rewriter for any Unity class
/// with a complete TypeTree schema. Untouched fields are copied byte-for-byte verbatim.
/// </summary>
internal static class TypeTreeFieldPatcher
{
    private static TypeTree BindManagedReferences(TypeTree tree, ObjectReader reader, SerializedFile file,
        Dictionary<string, GenericSerializedFieldPatch> patches)
    {
        if (!ManagedReferenceEditLayout.HasRegistry(file, tree)) return tree;
        var parsed = TypeTreeHelper.ReadType(tree, reader);
        var layout = ManagedReferenceEditLayout.Resolve(file, tree, parsed)
            ?? throw new InvalidDataException("Missing managed reference registry.");
        reader.Reset();
        return layout.Bind(tree, patches, reader);
    }

    public static bool TryReadFieldText(
        SerializedFile sourceFile,
        ObjectInfo info,
        TypeTree typeTree,
        string fieldPath,
        out string? valueText)
    {
        valueText = null;
        if (string.IsNullOrWhiteSpace(fieldPath) || typeTree.m_Nodes.Count == 0)
        {
            return false;
        }

        try
        {
            string normalizedPath = fieldPath.Trim();
            using var clonedReader = sourceFile.reader.Clone();
            var objReader = new ObjectReader(clonedReader, sourceFile, info);
            objReader.Reset();
            var parsed = TypeTreeHelper.ReadType(typeTree, objReader);
            var layout = ManagedReferenceEditLayout.Resolve(sourceFile, typeTree, parsed);
            if (layout != null && layout.TryGetPayload(normalizedPath, out var entry, out string member))
            {
                typeTree = entry!.Schema;
                parsed = entry.Data;
                normalizedPath = member;
            }
            if (TryResolveParsedValue(parsed, normalizedPath, out object? val))
            {
                if (TryFindContractForPath(typeTree, normalizedPath, out var contract)
                    && contract != null
                    && StructuredContractValueCodec.TryFormat(val, contract, out string formatted))
                {
                    valueText = formatted;
                    return true;
                }

                valueText = FormatParsedValue(val);
                return true;
            }
        }
        catch
        {
            // Best-effort snapshot capture
        }

        return false;
    }

    public static void ValidatePatches(
        SerializedFile sourceFile,
        ObjectInfo info,
        TypeTree typeTree,
        IReadOnlyList<GenericSerializedFieldPatch> patches,
        List<AssetEditValidationIssue> issues)
    {
        var nodes = typeTree.m_Nodes;
        if (nodes.Count == 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "MISSING_TYPETREE",
                AssetEditValidationSeverity.Error,
                "TypeTree contains zero nodes."));
            return;
        }

        int integrityErrorsBefore = issues.Count(static i => i.Severity == AssetEditValidationSeverity.Error);
        StructuredTypeContractBuilder.ValidateTypeTreeIntegrity(typeTree, issues);
        if (issues.Count(static i => i.Severity == AssetEditValidationSeverity.Error) > integrityErrorsBefore)
        {
            return;
        }

        var patchByPath = new Dictionary<string, GenericSerializedFieldPatch>(StringComparer.Ordinal);
        foreach (var patch in patches)
        {
            if (patch == null || string.IsNullOrWhiteSpace(patch.FieldPath))
            {
                issues.Add(new AssetEditValidationIssue(
                    "EMPTY_FIELD_PATH",
                    AssetEditValidationSeverity.Error,
                    "Every serialized field patch must specify a non-empty FieldPath."));
                continue;
            }

            string normalized = patch.FieldPath.Trim();
            if (!patchByPath.TryAdd(normalized, patch))
            {
                issues.Add(new AssetEditValidationIssue(
                    "DUPLICATE_FIELD_PATH",
                    AssetEditValidationSeverity.Error,
                    $"Duplicate field patch targeting '{normalized}'.",
                    normalized));
            }
        }

        if (patchByPath.Count == 0)
        {
            return;
        }

        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        var matchedPaths = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            using var clonedReader = sourceFile.reader.Clone();
            var reader = new ObjectReader(clonedReader, sourceFile, info);
            reader.Reset();

            try
            {
                nodes = BindManagedReferences(typeTree, reader, sourceFile, patchByPath).m_Nodes;
                nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            }
            catch (InvalidDataException ex)
            {
                issues.Add(new AssetEditValidationIssue("MANAGED_REFERENCE_UNSUPPORTED", AssetEditValidationSeverity.Error, ex.Message));
                return;
            }

            for (int i = 1; i < nodes.Count; i++)
            {
                ValidateNode(nodes, nextSibling, reader, sourceFile, info, ref i, string.Empty, patchByPath, matchedPaths, issues, depth: 0);
            }

            if (reader.Position != info.byteStart + info.byteSize)
            {
                issues.Add(new AssetEditValidationIssue(
                    "TYPETREE_SIZE_MISMATCH",
                    AssetEditValidationSeverity.Error,
                    $"TypeTree consumed {reader.Position - info.byteStart} of {info.byteSize} bytes for PathID {info.m_PathID}; refusing write to prevent offset drift."));
            }
        }
        catch (Exception ex)
        {
            issues.Add(new AssetEditValidationIssue(
                "TYPETREE_WALK_FAILED",
                AssetEditValidationSeverity.Error,
                $"Failed to validate TypeTree layout for PathID {info.m_PathID}: {ex.Message}"));
            return;
        }

        foreach (var kv in patchByPath)
        {
            if (!matchedPaths.Contains(kv.Key)
                && !issues.Any(i => string.Equals(i.FieldPath, kv.Key, StringComparison.Ordinal) && i.Severity == AssetEditValidationSeverity.Error))
            {
                issues.Add(new AssetEditValidationIssue(
                    "FIELD_PATH_NOT_FOUND",
                    AssetEditValidationSeverity.Error,
                    $"Field path '{kv.Key}' was not found in TypeTree for {(ClassIDType)info.classID} PathID {info.m_PathID}.",
                    kv.Key));
            }
        }
    }

    public static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        ClassIDType expectedClassId,
        IReadOnlyList<GenericSerializedFieldPatch> patches,
        TypeTree? externalTypeTree = null)
    {
        var patchMap = BuildPatchMap(patches);
        bool allowBigEndian = AllowBigEndianForHeader(originalSerializedBytes);

        return SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            expectedClassId,
            ctx =>
            {
                var typeTree = ResolveTypeTreeOrThrow(ctx.SerializedFile, ctx.TargetInfo, externalTypeTree, pathId);

                var preValidationIssues = new List<AssetEditValidationIssue>();
                ValidatePatches(ctx.SerializedFile, ctx.TargetInfo, typeTree, patches, preValidationIssues);
                var preErrors = preValidationIssues.Where(static issue => issue.Severity == AssetEditValidationSeverity.Error).ToList();
                if (preErrors.Count > 0)
                {
                    throw new InvalidDataException(
                        $"Refusing serialized field patch ({preErrors.Count} error(s)): {string.Join("; ", preErrors.Select(static e => $"[{e.Code}] {e.Message}"))}");
                }

                return RewriteObjectByTypeTree(ctx, typeTree, patchMap);
            },
            verifyEditedObject: (verifiedCtx, _) =>
            {
                var typeTree = ResolveTypeTreeOrThrow(verifiedCtx.SerializedFile, verifiedCtx.TargetInfo, externalTypeTree, pathId);
                var profile = UnityFormatProfile.FromSerializedFile(verifiedCtx.SerializedFile);
                using var ms = new ReadOnlyMemoryStream(verifiedCtx.FileBytes);
                using var fr = FileReader.OpenPlain("verify_generic.assets", ms);
                fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
                VerifyEditedObjectCore(verifiedCtx.SerializedFile, verifiedCtx.TargetInfo, fr, typeTree, patchMap);
            },
            allowBigEndian: allowBigEndian);
    }

    internal static SerializedFilePatchResult PatchSingleObjectFile(
        string sourcePath,
        string outputPath,
        long pathId,
        ClassIDType expectedClassId,
        IReadOnlyList<GenericSerializedFieldPatch> patches,
        TypeTree? externalTypeTree = null,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        var patchMap = BuildPatchMap(patches);
        bool allowBigEndian = AllowBigEndianForFile(sourcePath);

        return SerializedFileObjectPatcher.PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            expectedClassId,
            ctx =>
            {
                var typeTree = ResolveTypeTreeOrThrow(ctx.SerializedFile, ctx.TargetInfo, externalTypeTree, pathId);

                var preValidationIssues = new List<AssetEditValidationIssue>();
                ValidatePatches(ctx.SerializedFile, ctx.TargetInfo, typeTree, patches, preValidationIssues);
                var preErrors = preValidationIssues.Where(static issue => issue.Severity == AssetEditValidationSeverity.Error).ToList();
                if (preErrors.Count > 0)
                {
                    throw new InvalidDataException(
                        $"Refusing serialized field patch ({preErrors.Count} error(s)): {string.Join("; ", preErrors.Select(static e => $"[{e.Code}] {e.Message}"))}");
                }

                byte[] objectBytes = ctx.ReadTargetObjectBytes();
                int leadPad = (int)(ctx.TargetInfo.byteStart & 3L);
                byte[] alignedBuffer;
                if (leadPad == 0)
                {
                    alignedBuffer = objectBytes;
                }
                else
                {
                    alignedBuffer = new byte[checked(leadPad + objectBytes.Length)];
                    Buffer.BlockCopy(objectBytes, 0, alignedBuffer, leadPad, objectBytes.Length);
                }

                var localInfo = new ObjectInfo
                {
                    byteStart = leadPad,
                    byteSize = checked((uint)objectBytes.Length),
                    classID = ctx.TargetInfo.classID,
                    typeID = ctx.TargetInfo.typeID,
                    m_PathID = ctx.TargetInfo.m_PathID,
                    serializedType = ctx.TargetInfo.serializedType
                };
                return RewriteObjectBytesByTypeTree(ctx.SerializedFile, localInfo, alignedBuffer, typeTree, patchMap);
            },
            verifyEditedObject: verifiedCtx =>
            {
                var typeTree = ResolveTypeTreeOrThrow(verifiedCtx.SerializedFile, verifiedCtx.TargetInfo, externalTypeTree, pathId);
                var profile = UnityFormatProfile.FromSerializedFile(verifiedCtx.SerializedFile);
                using var fr = verifiedCtx.SerializedFile.reader.Clone();
                fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
                VerifyEditedObjectCore(verifiedCtx.SerializedFile, verifiedCtx.TargetInfo, fr, typeTree, patchMap);
            },
            overwriteOutput: overwriteOutput,
            cancellationToken: cancellationToken,
            allowBigEndian: allowBigEndian);
    }

    private static TypeTree ResolveTypeTreeOrThrow(
        SerializedFile serializedFile,
        ObjectInfo targetInfo,
        TypeTree? externalTypeTree,
        long pathId)
    {
        if (externalTypeTree is { m_Nodes.Count: > 0 })
        {
            return externalTypeTree;
        }
        if (targetInfo.serializedType?.m_Type is { m_Nodes.Count: > 0 } embedded)
        {
            return embedded;
        }
        if (targetInfo.serializedType != null
            && serializedFile.assetsManager?.TypeTreeStore?.GetExactTypeTree(
                targetInfo.serializedType,
                serializedFile.EffectiveVersion,
                serializedFile.buildType) is { m_Nodes.Count: > 0 } learned)
        {
            return learned;
        }

        bool hasOldTypeHash = AssetEditCapabilityQuery.HasNonZeroHash(targetInfo.serializedType?.m_OldTypeHash)
            || AssetEditCapabilityQuery.HasNonZeroHash(targetInfo.serializedType?.m_TypeTreeHash);
        bool hasScriptIdHash = AssetEditCapabilityQuery.HasNonZeroHash(targetInfo.serializedType?.m_ScriptID);
        throw new NotSupportedException(AssetEditCapabilityRegistry.BuildMissingTypeTreeDiagnostic(
            (ClassIDType)targetInfo.classID,
            serializedFile.header.m_Version,
            serializedFile.unityVersion,
            hasOldTypeHash,
            hasScriptIdHash,
            $"Generic serialized field editing (PathID {pathId})"));
    }

    private static Dictionary<string, GenericSerializedFieldPatch> BuildPatchMap(IReadOnlyList<GenericSerializedFieldPatch> patches)
    {
        if (patches == null || patches.Count == 0)
        {
            throw new ArgumentException("At least one generic serialized field patch is required.", nameof(patches));
        }

        var patchMap = new Dictionary<string, GenericSerializedFieldPatch>(StringComparer.Ordinal);
        foreach (var p in patches)
        {
            if (p == null || string.IsNullOrWhiteSpace(p.FieldPath))
            {
                throw new ArgumentException("Every generic serialized field patch must specify a non-empty FieldPath.", nameof(patches));
            }
            patchMap[p.FieldPath.Trim()] = p;
        }
        return patchMap;
    }

    private static void VerifyEditedObjectCore(
        SerializedFile serializedFile,
        ObjectInfo targetInfo,
        FileReader fr,
        TypeTree typeTree,
        Dictionary<string, GenericSerializedFieldPatch> patchMap)
    {
        var objReader = new ObjectReader(fr, serializedFile, targetInfo);
        objReader.Reset();
        var parsed = TypeTreeHelper.ReadType(typeTree, objReader);
        if (objReader.Position - targetInfo.byteStart != targetInfo.byteSize)
        {
            throw new InvalidDataException(
                $"Edited object TypeTree consumed {objReader.Position - targetInfo.byteStart} of {targetInfo.byteSize} bytes.");
        }

        var layout = ManagedReferenceEditLayout.Resolve(serializedFile, typeTree, parsed);
        foreach (var kv in patchMap)
        {
            if (layout != null && layout.TryGetPayload(kv.Key, out var entry, out string member))
                VerifyPatchedValue(entry!.Schema, entry.Data, member, kv.Value.ValueText);
            else
                VerifyPatchedValue(typeTree, parsed, kv.Key, kv.Value.ValueText);
        }
    }

    private static bool AllowBigEndianForHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
        {
            return false;
        }
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianSerializedFile(format);
    }

    private static bool AllowBigEndianForFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return false;
        }
        string fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath))
        {
            return false;
        }
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < 12)
        {
            return false;
        }
        Span<byte> header = stackalloc byte[12];
        fs.ReadExactly(header);
        return AllowBigEndianForHeader(header);
    }

    private static void ValidateNode(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        SerializedFile sourceFile,
        ObjectInfo ownerInfo,
        ref int i,
        string parentPath,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> matchedPaths,
        List<AssetEditValidationIssue> issues,
        int depth)
    {
        TypeTreeHelper.ValidateDepth(depth);
        var node = nodes[i];
        string currentPath = string.IsNullOrEmpty(parentPath) ? node.m_Name : $"{parentPath}.{node.m_Name}";
        ValidateNodeCore(nodes, nextSibling, reader, sourceFile, ownerInfo, ref i, currentPath, patchMap, matchedPaths, issues, depth);
    }

    private static void ValidateArrayElement(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        SerializedFile sourceFile,
        ObjectInfo ownerInfo,
        ref int elemIndex,
        string elemPath,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> matchedPaths,
        List<AssetEditValidationIssue> issues,
        int depth)
    {
        TypeTreeHelper.ValidateDepth(depth);
        ValidateNodeCore(nodes, nextSibling, reader, sourceFile, ownerInfo, ref elemIndex, elemPath, patchMap, matchedPaths, issues, depth);
    }

    private static void ValidateNodeCore(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        SerializedFile sourceFile,
        ObjectInfo ownerInfo,
        ref int i,
        string currentPath,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> matchedPaths,
        List<AssetEditValidationIssue> issues,
        int depth)
    {
        var node = nodes[i];
        bool align = (node.m_MetaFlag & 0x4000) != 0;

        if (IsPPtrType(node.m_Type))
        {
            int nodeIndex = i;
            long fieldStart = reader.Position;
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            if (!TryGetPPtrLayout(nodes, nextSibling, nodeIndex, fieldStart, out var layout, out string layoutError))
            {
                ReportUnsupportedPPtrLayout(currentPath, layoutError, patchMap, matchedPaths, issues);
                return;
            }

            if (patchMap.TryGetValue(currentPath, out var patch))
            {
                matchedPaths.Add(currentPath);
                ValidatePPtrPatch(node, layout, patch, currentPath, sourceFile, ownerInfo, issues);
            }

            ReportPPtrComponentTargets(currentPath, patchMap, matchedPaths, issues);
            return;
        }

        if (IsScalarOrStringType(node.m_Type))
        {
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            if (patchMap.TryGetValue(currentPath, out var patch))
            {
                matchedPaths.Add(currentPath);
                ValidateScalarPatch(node, patch, currentPath, issues);
            }
            return;
        }

        if (IsManagedReferenceType(node.m_Type) && !IsBoundLink(nodes, i, nextSibling, currentPath, patchMap))
        {
            ReportUnsupportedManagedReferenceTargets(
                currentPath,
                node.m_Type,
                patchMap,
                matchedPaths,
                issues);
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            return;
        }

        if (StructuredTypeContractBuilder.IsUnsupportedContainerType(node.m_Type))
        {
            foreach (var key in patchMap.Keys)
            {
                if (key == currentPath
                    || key.StartsWith(currentPath + ".", StringComparison.Ordinal)
                    || key.StartsWith(currentPath + "[", StringComparison.Ordinal))
                {
                    matchedPaths.Add(key);
                    issues.Add(new AssetEditValidationIssue(
                        "UNSUPPORTED_FIELD_TYPE",
                        AssetEditValidationSeverity.Error,
                        $"Direct generic editing of '{node.m_Type}' field '{key}' is not supported.",
                        key));
                }
            }

            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            return;
        }

        if (StructuredTypeContractBuilder.IsMapContainerType(node.m_Type))
        {
            int mapEnd = nextSibling[i];
            if (i + 1 >= mapEnd || nodes[i + 1].m_Type != "Array")
            {
                foreach (var key in patchMap.Keys)
                {
                    if (key == currentPath
                        || key.StartsWith(currentPath + ".", StringComparison.Ordinal)
                        || key.StartsWith(currentPath + "[", StringComparison.Ordinal))
                    {
                        matchedPaths.Add(key);
                        issues.Add(new AssetEditValidationIssue(
                            "CONTRACT_MALFORMED_MAP",
                            AssetEditValidationSeverity.Error,
                            $"Map container '{key}' is missing its explicit Array/pair layout.",
                            key));
                    }
                }
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                return;
            }
        }

        int nodeEnd = nextSibling[i];
        if (i + 1 < nodeEnd && nodes[i + 1].m_Type == "Array")
        {
            var arrayNode = nodes[i + 1];
            bool arrayAlign = (arrayNode.m_MetaFlag & 0x4000) != 0;
            int arrayEnd = nextSibling[i + 1];

            if (patchMap.TryGetValue(currentPath, out var atomicArrayPatch))
            {
                matchedPaths.Add(currentPath);
                ValidateAtomicContractPatch(nodes, nextSibling, i, currentPath, atomicArrayPatch, sourceFile, ownerInfo, issues);
                ReportCompositeComponentTargets(currentPath, patchMap, matchedPaths, issues);
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                return;
            }

            string arrPrefix = currentPath + "[";
            var arrayTargets = patchMap.Keys.Where(k => k.StartsWith(arrPrefix, StringComparison.Ordinal)).ToList();
            if (arrayTargets.Count == 0)
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                return;
            }

            int size = reader.ReadInt32();
            reader.CheckArrayLength(size);

            foreach (string targetKey in arrayTargets)
            {
                int close = targetKey.IndexOf(']', arrPrefix.Length);
                if (close < 0 || !int.TryParse(targetKey.AsSpan(arrPrefix.Length, close - arrPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_ARRAY_INDEX",
                        AssetEditValidationSeverity.Error,
                        $"Invalid array index syntax in field path '{targetKey}'.",
                        targetKey));
                }
                else if (idx < 0 || idx >= size)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "ARRAY_INDEX_OUT_OF_RANGE",
                        AssetEditValidationSeverity.Error,
                        $"Array index {idx} in '{targetKey}' is out of bounds for array length {size}.",
                        targetKey));
                }
            }

            int elemNodeIdx = i + 3;
            if (elemNodeIdx >= arrayEnd)
            {
                throw new InvalidDataException($"Invalid Array TypeTree layout for '{currentPath}'.");
            }

            for (int elem = 0; elem < size; elem++)
            {
                int tmp = elemNodeIdx;
                string elemPath = $"{currentPath}[{elem}]";
                ValidateArrayElement(nodes, nextSibling, reader, sourceFile, ownerInfo, ref tmp, elemPath, patchMap, matchedPaths, issues, depth + 1);
            }

            if (align || arrayAlign)
            {
                reader.AlignStream();
            }

            i = nodeEnd - 1;
            return;
        }

        if (patchMap.TryGetValue(currentPath, out var compositePatch))
        {
            matchedPaths.Add(currentPath);
            ValidateAtomicContractPatch(nodes, nextSibling, i, currentPath, compositePatch, sourceFile, ownerInfo, issues);
            ReportCompositeComponentTargets(currentPath, patchMap, matchedPaths, issues);
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            return;
        }

        string structPrefix = currentPath + ".";
        if (!patchMap.Keys.Any(k => k.StartsWith(structPrefix, StringComparison.Ordinal)))
        {
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            return;
        }

        for (int child = i + 1; child < nodeEnd; child++)
        {
            ValidateNode(nodes, nextSibling, reader, sourceFile, ownerInfo, ref child, currentPath, patchMap, matchedPaths, issues, depth + 1);
        }

        if (align)
        {
            reader.AlignStream();
        }

        i = nodeEnd - 1;
    }

    private static void ValidateAtomicContractPatch(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int nodeIndex,
        string fieldPath,
        GenericSerializedFieldPatch patch,
        SerializedFile sourceFile,
        ObjectInfo ownerInfo,
        List<AssetEditValidationIssue> issues)
    {
        var node = nodes[nodeIndex];
        if (!string.IsNullOrWhiteSpace(patch.ExpectedTypeTreeType)
            && !string.Equals(patch.ExpectedTypeTreeType.Trim(), node.m_Type, StringComparison.Ordinal))
        {
            issues.Add(new AssetEditValidationIssue(
                "FIELD_TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"Field '{fieldPath}' has TypeTree type '{node.m_Type}', expected '{patch.ExpectedTypeTreeType}'.",
                fieldPath));
            return;
        }

        if (!StructuredTypeContractBuilder.TryBuildContract(nodes, nextSibling, nodeIndex, fieldPath, out var contract, out var rejection)
            || contract == null)
        {
            string code = rejection?.Code ?? "UNSUPPORTED_COMPOSITE_LAYOUT";
            string message = rejection?.Message ?? $"Composite field '{fieldPath}' ({node.m_Type}) does not satisfy an explicit verified TypeTree contract.";
            issues.Add(new AssetEditValidationIssue(
                code,
                AssetEditValidationSeverity.Error,
                message,
                rejection?.FieldPath ?? fieldPath));
            return;
        }

        StructuredContractValueCodec.TryParseAndValidate(
            patch.ValueText,
            contract,
            fieldPath,
            sourceFile,
            ownerInfo,
            issues,
            out _);
    }

    private static void ValidateScalarPatch(
        TypeTreeNode node,
        GenericSerializedFieldPatch patch,
        string fieldPath,
        List<AssetEditValidationIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(patch.ExpectedTypeTreeType)
            && !string.Equals(patch.ExpectedTypeTreeType.Trim(), node.m_Type, StringComparison.Ordinal))
        {
            issues.Add(new AssetEditValidationIssue(
                "FIELD_TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"Field '{fieldPath}' has TypeTree type '{node.m_Type}', expected '{patch.ExpectedTypeTreeType}'.",
                fieldPath));
            return;
        }

        try
        {
            using var scratch = new MemoryStream(32);
            WriteScalarValue(scratch, node, patch.ValueText, fieldPath);
        }
        catch (Exception ex)
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_FIELD_VALUE",
                AssetEditValidationSeverity.Error,
                ex.Message,
                fieldPath));
        }
    }

    private static byte[] RewriteObjectByTypeTree(
        SerializedObjectContext ctx,
        TypeTree typeTree,
        Dictionary<string, GenericSerializedFieldPatch> patchMap) =>
        RewriteObjectBytesByTypeTree(ctx.SerializedFile, ctx.TargetInfo, ctx.FileBytes, typeTree, patchMap);

    private static byte[] RewriteObjectBytesByTypeTree(
        SerializedFile serializedFile,
        ObjectInfo targetInfo,
        byte[] sourceBytes,
        TypeTree typeTree,
        Dictionary<string, GenericSerializedFieldPatch> patchMap)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        var appliedPaths = new HashSet<string>(StringComparer.Ordinal);
        bool bigEndian = UnityFormatProfile.FromSerializedFile(serializedFile).IsBigEndian;

        using var inMs = new ReadOnlyMemoryStream(sourceBytes);
        using var inFr = FileReader.OpenPlain("generic.assets", inMs);
        inFr.Endian = bigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, serializedFile, targetInfo);
        reader.Reset();
        nodes = BindManagedReferences(typeTree, reader, serializedFile, patchMap).m_Nodes;
        nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);

        using var outMs = new MemoryStream(checked((int)targetInfo.byteSize) + 128);
        long objStart = targetInfo.byteStart;

        for (int i = 1; i < nodes.Count; i++)
        {
            RewriteNode(nodes, nextSibling, reader, serializedFile, targetInfo, sourceBytes, outMs, objStart, bigEndian, ref i, string.Empty, patchMap, appliedPaths, depth: 0);
        }

        if (reader.Position != objStart + targetInfo.byteSize)
        {
            throw new InvalidDataException($"TypeTree consumed {reader.Position - objStart} of {targetInfo.byteSize} bytes.");
        }

        var missing = patchMap.Keys.Where(k => !appliedPaths.Contains(k)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidDataException($"Serialized field path(s) not found: {string.Join(", ", missing)}.");
        }

        ManagedReferenceEditLayout.FinalizeRewrite(serializedFile, targetInfo, typeTree, nodes, outMs);
        return outMs.ToArray();
    }

    private static void RewriteNode(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        SerializedFile sourceFile,
        ObjectInfo ownerInfo,
        byte[] sourceBytes,
        MemoryStream outMs,
        long alignmentBaseOffset,
        bool bigEndian,
        ref int i,
        string parentPath,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> appliedPaths,
        int depth)
    {
        TypeTreeHelper.ValidateDepth(depth);
        var node = nodes[i];
        string currentPath = string.IsNullOrEmpty(parentPath) ? node.m_Name : $"{parentPath}.{node.m_Name}";
        RewriteNodeCore(nodes, nextSibling, reader, sourceFile, ownerInfo, sourceBytes, outMs, alignmentBaseOffset, bigEndian, ref i, currentPath, patchMap, appliedPaths, depth);
    }

    private static void RewriteArrayElement(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        SerializedFile sourceFile,
        ObjectInfo ownerInfo,
        byte[] sourceBytes,
        MemoryStream outMs,
        long alignmentBaseOffset,
        bool bigEndian,
        ref int elemIndex,
        string elemPath,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> appliedPaths,
        int depth)
    {
        TypeTreeHelper.ValidateDepth(depth);
        RewriteNodeCore(nodes, nextSibling, reader, sourceFile, ownerInfo, sourceBytes, outMs, alignmentBaseOffset, bigEndian, ref elemIndex, elemPath, patchMap, appliedPaths, depth);
    }

    private static void RewriteNodeCore(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        SerializedFile sourceFile,
        ObjectInfo ownerInfo,
        byte[] sourceBytes,
        MemoryStream outMs,
        long alignmentBaseOffset,
        bool bigEndian,
        ref int i,
        string currentPath,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> appliedPaths,
        int depth)
    {
        var node = nodes[i];
        bool align = (node.m_MetaFlag & 0x4000) != 0;
        bool alignmentShifted = ((outMs.Position + alignmentBaseOffset) & 3L) != (reader.Position & 3L);

        if (IsPPtrType(node.m_Type))
        {
            foreach (string componentPath in patchMap.Keys.Where(k =>
                         k.StartsWith(currentPath + ".", StringComparison.Ordinal)
                         || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
            {
                throw new NotSupportedException($"PPtr field '{currentPath}' must be edited as a complete value. Component path '{componentPath}' is not supported.");
            }

            if (patchMap.TryGetValue(currentPath, out var patch))
            {
                int nodeIndex = i;
                long fieldStart = reader.Position;
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                long fieldEnd = reader.Position;

                if (!TryGetPPtrLayout(nodes, nextSibling, nodeIndex, fieldStart, out var layout, out string layoutError))
                {
                    throw new NotSupportedException($"PPtr field '{currentPath}' has an unsupported TypeTree layout: {layoutError}");
                }

                if (!string.IsNullOrWhiteSpace(patch.ExpectedTypeTreeType)
                    && !string.Equals(patch.ExpectedTypeTreeType.Trim(), node.m_Type, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Field '{currentPath}' has TypeTree type '{node.m_Type}', expected '{patch.ExpectedTypeTreeType}'.");
                }

                WritePPtrValue(outMs, sourceBytes, fieldStart, fieldEnd, nodes, nextSibling, nodeIndex, layout, patch.ValueText, currentPath, alignmentBaseOffset, alignmentShifted, bigEndian);
                appliedPaths.Add(currentPath);
            }
            else if (alignmentShifted)
            {
                ManagedReferenceEditor.RealignNode(nodes, nextSibling, reader, sourceBytes, outMs, alignmentBaseOffset, ref i, depth);
            }
            else
            {
                long fieldStart = reader.Position;
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                outMs.Write(sourceBytes, checked((int)fieldStart), checked((int)(reader.Position - fieldStart)));
            }

            return;
        }

        if (IsScalarOrStringType(node.m_Type))
        {
            if (patchMap.TryGetValue(currentPath, out var patch))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                if (!string.IsNullOrWhiteSpace(patch.ExpectedTypeTreeType)
                    && !string.Equals(patch.ExpectedTypeTreeType.Trim(), node.m_Type, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Field '{currentPath}' has TypeTree type '{node.m_Type}', expected '{patch.ExpectedTypeTreeType}'.");
                }
                WriteScalarValue(outMs, node, patch.ValueText, currentPath, alignmentBaseOffset, bigEndian);
                if (node.m_Type != "string" && align)
                {
                    AlignStream4(outMs, alignmentBaseOffset);
                }
                appliedPaths.Add(currentPath);
            }
            else if (alignmentShifted)
            {
                ManagedReferenceEditor.RealignNode(nodes, nextSibling, reader, sourceBytes, outMs, alignmentBaseOffset, ref i, depth);
            }
            else
            {
                long fieldStart = reader.Position;
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                outMs.Write(sourceBytes, checked((int)fieldStart), checked((int)(reader.Position - fieldStart)));
            }
            return;
        }

        if (IsManagedReferenceType(node.m_Type) && !IsBoundLink(nodes, i, nextSibling, currentPath, patchMap))
        {
            if (patchMap.Keys.Any(k => k == currentPath
                || k.StartsWith(currentPath + ".", StringComparison.Ordinal)
                || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
            {
                throw new NotSupportedException(
                    $"Direct editing of '{node.m_Type}' field '{currentPath}' requires an explicit managed-reference contract.");
            }

            if (alignmentShifted)
            {
                ManagedReferenceEditor.RealignNode(nodes, nextSibling, reader, sourceBytes, outMs, alignmentBaseOffset, ref i, depth);
            }
            else
            {
                long startPos = reader.Position;
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
            }
            return;
        }

        if (StructuredTypeContractBuilder.IsUnsupportedContainerType(node.m_Type))
        {
            if (patchMap.Keys.Any(k => k == currentPath || k.StartsWith(currentPath + ".", StringComparison.Ordinal) || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
            {
                throw new NotSupportedException($"Direct editing of '{node.m_Type}' field '{currentPath}' is not supported.");
            }
            if (alignmentShifted)
            {
                ManagedReferenceEditor.RealignNode(nodes, nextSibling, reader, sourceBytes, outMs, alignmentBaseOffset, ref i, depth);
            }
            else
            {
                long startPos = reader.Position;
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
            }
            return;
        }

        if (string.Equals(node.m_Type, "map", StringComparison.Ordinal))
        {
            int mapEnd = nextSibling[i];
            if (i + 1 >= mapEnd || nodes[i + 1].m_Type != "Array")
            {
                if (patchMap.Keys.Any(k => k == currentPath || k.StartsWith(currentPath + ".", StringComparison.Ordinal) || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
                {
                    throw new NotSupportedException($"Map container '{currentPath}' is missing its explicit Array/pair layout.");
                }
                if (alignmentShifted)
                {
                    ManagedReferenceEditor.RealignNode(nodes, nextSibling, reader, sourceBytes, outMs, alignmentBaseOffset, ref i, depth);
                }
                else
                {
                    long startPos = reader.Position;
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
                }
                return;
            }
        }

        int nodeEnd = nextSibling[i];
        bool isArray = i + 1 < nodeEnd && nodes[i + 1].m_Type == "Array";

        if (patchMap.TryGetValue(currentPath, out var atomicPatch))
        {
            if (!string.IsNullOrWhiteSpace(atomicPatch.ExpectedTypeTreeType)
                && !string.Equals(atomicPatch.ExpectedTypeTreeType.Trim(), node.m_Type, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Field '{currentPath}' has TypeTree type '{node.m_Type}', expected '{atomicPatch.ExpectedTypeTreeType}'.");
            }

            foreach (string componentPath in patchMap.Keys.Where(k =>
                         k.StartsWith(currentPath + ".", StringComparison.Ordinal)
                         || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
            {
                throw new NotSupportedException(
                    $"Composite field '{currentPath}' must be edited as a complete value. Component path '{componentPath}' is not supported together with the composite value.");
            }

            // Fast byte-preserving path for flat-float composites (preserves untouched inter-field padding if any)
            if (!isArray && StructuredCompositeValue.TryGetContract(nodes, nextSibling, i, out var flatContract))
            {
                int nodeIndex = i;
                if (!TryCaptureCompositeField(
                        nodes,
                        nextSibling,
                        reader,
                        ref i,
                        nodeIndex,
                        flatContract,
                        out var layout,
                        out string layoutError))
                {
                    throw new InvalidDataException(
                        $"Composite field '{currentPath}' has an invalid serialized layout: {layoutError}");
                }

                WriteCompositeValue(
                    outMs,
                    sourceBytes,
                    layout,
                    flatContract,
                    atomicPatch.ValueText,
                    currentPath,
                    align,
                    alignmentBaseOffset,
                    alignmentShifted,
                    bigEndian);
                appliedPaths.Add(currentPath);
                return;
            }

            if (!StructuredTypeContractBuilder.TryBuildContract(nodes, nextSibling, i, currentPath, out var contract, out var rejection)
                || contract == null)
            {
                throw new NotSupportedException(
                    rejection?.Message ?? $"Composite field '{currentPath}' ({node.m_Type}) does not satisfy an explicit verified TypeTree contract.");
            }

            var parseIssues = new List<AssetEditValidationIssue>();
            if (!StructuredContractValueCodec.TryParseAndValidate(
                    atomicPatch.ValueText,
                    contract,
                    currentPath,
                    sourceFile,
                    ownerInfo,
                    parseIssues,
                    out var parsedValue)
                || parsedValue == null)
            {
                string errText = string.Join("; ", parseIssues.Select(static issue => issue.Message));
                throw new InvalidDataException($"Cannot parse contract value for '{currentPath}' ({node.m_Type}): {errText}");
            }

            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            StructuredContractValueCodec.WriteBinary(outMs, contract, parsedValue, currentPath, alignmentBaseOffset, bigEndian);
            appliedPaths.Add(currentPath);
            return;
        }

        if (isArray)
        {
            var arrayNode = nodes[i + 1];
            bool arrayAlign = (arrayNode.m_MetaFlag & 0x4000) != 0;
            int arrayEnd = nextSibling[i + 1];

            string arrPrefix = currentPath + "[";
            if (!patchMap.Keys.Any(k => k.StartsWith(arrPrefix, StringComparison.Ordinal)))
            {
                if (alignmentShifted)
                {
                    ManagedReferenceEditor.RealignNode(nodes, nextSibling, reader, sourceBytes, outMs, alignmentBaseOffset, ref i, depth);
                }
                else
                {
                    long startPos = reader.Position;
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
                }
                return;
            }

            int size = reader.ReadInt32();
            reader.CheckArrayLength(size);
            EndianWriteHelper.WriteInt32(outMs, size, bigEndian);

            int elemNodeIdx = i + 3;
            if (elemNodeIdx >= arrayEnd)
            {
                throw new InvalidDataException($"Invalid Array TypeTree layout for '{currentPath}'.");
            }

            for (int elem = 0; elem < size; elem++)
            {
                int tmp = elemNodeIdx;
                string elemPath = $"{currentPath}[{elem}]";
                RewriteArrayElement(nodes, nextSibling, reader, sourceFile, ownerInfo, sourceBytes, outMs, alignmentBaseOffset, bigEndian, ref tmp, elemPath, patchMap, appliedPaths, depth + 1);
            }

            if (align || arrayAlign)
            {
                reader.AlignStream();
                AlignStream4(outMs, alignmentBaseOffset);
            }

            i = nodeEnd - 1;
            return;
        }

        string structPrefix = currentPath + ".";
        if (!patchMap.Keys.Any(k => k.StartsWith(structPrefix, StringComparison.Ordinal)))
        {
            if (alignmentShifted)
            {
                ManagedReferenceEditor.RealignNode(nodes, nextSibling, reader, sourceBytes, outMs, alignmentBaseOffset, ref i, depth);
            }
            else
            {
                long startPos = reader.Position;
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
            }
            return;
        }

        for (int child = i + 1; child < nodeEnd; child++)
        {
            RewriteNode(nodes, nextSibling, reader, sourceFile, ownerInfo, sourceBytes, outMs, alignmentBaseOffset, bigEndian, ref child, currentPath, patchMap, appliedPaths, depth + 1);
        }

        if (align)
        {
            reader.AlignStream();
            AlignStream4(outMs, alignmentBaseOffset);
        }

        i = nodeEnd - 1;
    }

    private readonly record struct PPtrLayout(
        int FileIdOffset,
        int PathIdOffset,
        int PathIdByteSize,
        int SerializedSize);

    private readonly record struct CompositeComponentLayout(int RelativeOffset);

    private readonly record struct CompositeFieldLayout(
        long FieldStart,
        long FieldEnd,
        IReadOnlyList<CompositeComponentLayout> Components);

    private static void ValidateCompositePatch(
        TypeTreeNode node,
        StructuredCompositeContract contract,
        GenericSerializedFieldPatch patch,
        string fieldPath,
        List<AssetEditValidationIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(patch.ExpectedTypeTreeType)
            && !string.Equals(patch.ExpectedTypeTreeType.Trim(), node.m_Type, StringComparison.Ordinal))
        {
            issues.Add(new AssetEditValidationIssue(
                "FIELD_TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"Field '{fieldPath}' has TypeTree type '{node.m_Type}', expected '{patch.ExpectedTypeTreeType}'.",
                fieldPath));
            return;
        }

        if (!StructuredCompositeValue.TryParse(patch.ValueText, contract, out _, out string error))
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_COMPOSITE_VALUE",
                AssetEditValidationSeverity.Error,
                $"Cannot parse composite value for '{fieldPath}' ({node.m_Type}): {error}",
                fieldPath));
        }
    }

    private static void ReportCompositeComponentTargets(
        string currentPath,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> matchedPaths,
        List<AssetEditValidationIssue> issues)
    {
        foreach (string componentPath in patchMap.Keys.Where(k =>
                     k.StartsWith(currentPath + ".", StringComparison.Ordinal)
                     || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
        {
            matchedPaths.Add(componentPath);
            issues.Add(new AssetEditValidationIssue(
                "COMPOSITE_COMPONENT_CONFLICT",
                AssetEditValidationSeverity.Error,
                $"Composite field '{currentPath}' must be edited as a complete value. Component path '{componentPath}' cannot be staged together with it.",
                componentPath));
        }
    }

    private static bool TryCaptureCompositeField(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        int originalNodeIndex,
        StructuredCompositeContract contract,
        out CompositeFieldLayout layout,
        out string error)
    {
        layout = default;
        error = string.Empty;
        if (!StructuredCompositeValue.TryGetContract(nodes, nextSibling, originalNodeIndex, out _))
        {
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref nodeIndex);
            error = "The TypeTree node does not match a supported composite contract.";
            return false;
        }

        long fieldStart = reader.Position;
        int nodeEnd = nextSibling[originalNodeIndex];
        var components = new List<CompositeComponentLayout>(contract.ComponentNames.Count);
        int childIndex = originalNodeIndex + 1;
        for (int component = 0; component < contract.ComponentNames.Count; component++)
        {
            if (childIndex >= nodeEnd)
            {
                error = "The TypeTree ended before all composite components were read.";
                return false;
            }

            long componentStart = reader.Position;
            int childCursor = childIndex;
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref childCursor);
            long componentEnd = reader.Position;
            if (componentEnd - componentStart != sizeof(float))
            {
                error = $"Component '{contract.ComponentNames[component]}' consumed {componentEnd - componentStart} bytes instead of 4.";
                return false;
            }

            components.Add(new CompositeComponentLayout(
                checked((int)(componentStart - fieldStart))));
            childIndex = childCursor + 1;
        }

        if (childIndex != nodeEnd)
        {
            error = "The TypeTree composite contains unexpected child nodes.";
            return false;
        }

        if ((nodes[originalNodeIndex].m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
        }

        long fieldEnd = reader.Position;
        nodeIndex = nodeEnd - 1;
        layout = new CompositeFieldLayout(fieldStart, fieldEnd, components);
        return true;
    }

    private static void WriteCompositeValue(
        MemoryStream outMs,
        byte[] sourceBytes,
        CompositeFieldLayout layout,
        StructuredCompositeContract contract,
        string text,
        string fieldPath,
        bool align,
        long alignmentBaseOffset,
        bool alignmentShifted,
        bool bigEndian)
    {
        if (!StructuredCompositeValue.TryParse(text, contract, out float[] values, out string error))
        {
            throw new InvalidDataException(
                $"Cannot parse composite value for '{fieldPath}' ({contract.TypeName}): {error}");
        }

        if (alignmentShifted)
        {
            for (int i = 0; i < values.Length; i++)
            {
                EndianWriteHelper.WriteSingle(outMs, values[i], bigEndian);
            }
            if (align)
            {
                AlignStream4(outMs, alignmentBaseOffset);
            }
            return;
        }

        long fieldLength = layout.FieldEnd - layout.FieldStart;
        if (fieldLength < 0 || fieldLength > int.MaxValue)
        {
            throw new InvalidDataException($"Composite field '{fieldPath}' has an invalid serialized length.");
        }

        int start = checked((int)layout.FieldStart);
        int length = checked((int)fieldLength);
        if (start < 0 || start > sourceBytes.Length - length)
        {
            throw new InvalidDataException($"Composite field '{fieldPath}' is outside the serialized object bytes.");
        }

        byte[] fieldBytes = sourceBytes.AsSpan(start, length).ToArray();
        for (int i = 0; i < values.Length; i++)
        {
            int offset = layout.Components[i].RelativeOffset;
            if (offset < 0 || offset > fieldBytes.Length - sizeof(float))
            {
                throw new InvalidDataException(
                    $"Composite field '{fieldPath}' component '{contract.ComponentNames[i]}' is outside its serialized layout.");
            }

            EndianWriteHelper.WriteSingle(
                fieldBytes.AsSpan(offset, sizeof(float)),
                values[i],
                bigEndian);
        }

        outMs.Write(fieldBytes);
    }

    private static bool IsPPtrType(string? typeName) =>
        StructuredTypeContractBuilder.IsPPtrType(typeName);

    private static bool IsManagedReferenceType(string? typeName) =>
        StructuredTypeContractBuilder.IsManagedReferenceType(typeName);

    private static bool IsBoundLink(List<TypeTreeNode> nodes, int index, int[] ends, string path,
        Dictionary<string, GenericSerializedFieldPatch> patches) =>
        ManagedReferenceEditLayout.IsLink(nodes[index].m_Type)
        && ends[index] == index + 2 && ManagedReferenceEditLayout.IsLinkMember(nodes[index + 1])
        && patches.ContainsKey(path + "." + nodes[index + 1].m_Name) && nodes.Any(n => n.m_Type is "BoundRegistry" or "BoundRegistryFrame" or "BoundRawFrame");

    private static bool TryGetPPtrLayout(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int nodeIndex,
        long fieldStart,
        out PPtrLayout layout,
        out string error)
    {
        layout = default;
        error = string.Empty;
        if ((uint)nodeIndex >= (uint)nodes.Count)
        {
            error = "PPtr node index is outside the TypeTree.";
            return false;
        }

        int nodeEnd = nextSibling[nodeIndex];
        int fileIdIndex = nodeIndex + 1;
        if (fileIdIndex >= nodeEnd)
        {
            error = "PPtr is missing its m_FileID child.";
            return false;
        }

        int pathIdIndex = nextSibling[fileIdIndex];
        if (pathIdIndex >= nodeEnd
            || nextSibling[pathIdIndex] != nodeEnd
            || !string.Equals(nodes[fileIdIndex].m_Name, "m_FileID", StringComparison.Ordinal)
            || !string.Equals(nodes[pathIdIndex].m_Name, "m_PathID", StringComparison.Ordinal)
            || !IsPPtrFileIdType(nodes[fileIdIndex].m_Type)
            || !IsPPtrPathIdType(nodes[pathIdIndex].m_Type))
        {
            error = "PPtr must contain direct m_FileID and m_PathID primitive children.";
            return false;
        }

        int offset = 0;
        int fileIdOffset = offset;
        offset += 4;
        if ((nodes[fileIdIndex].m_MetaFlag & 0x4000) != 0)
        {
            offset = AlignRelative(fieldStart, offset);
        }

        int pathIdOffset = offset;
        int pathIdByteSize = IsPPtrPathId64Type(nodes[pathIdIndex].m_Type) ? 8 : 4;
        offset += pathIdByteSize;
        if ((nodes[pathIdIndex].m_MetaFlag & 0x4000) != 0)
        {
            offset = AlignRelative(fieldStart, offset);
        }

        if ((nodes[nodeIndex].m_MetaFlag & 0x4000) != 0)
        {
            offset = AlignRelative(fieldStart, offset);
        }

        layout = new PPtrLayout(fileIdOffset, pathIdOffset, pathIdByteSize, offset);
        return true;
    }

    private static bool IsPPtrFileIdType(string typeName) =>
        typeName is "int" or "SInt32";

    private static bool IsPPtrPathIdType(string typeName) =>
        IsPPtrPathId64Type(typeName) || typeName is "int" or "SInt32";

    private static bool IsPPtrPathId64Type(string typeName) =>
        typeName is "long long" or "SInt64";

    private static int AlignRelative(long fieldStart, int offset)
    {
        int remainder = checked((int)((fieldStart + offset) & 3));
        return remainder == 0 ? offset : offset + (4 - remainder);
    }

    private static void ValidatePPtrPatch(
        TypeTreeNode node,
        PPtrLayout layout,
        GenericSerializedFieldPatch patch,
        string fieldPath,
        SerializedFile sourceFile,
        ObjectInfo ownerInfo,
        List<AssetEditValidationIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(patch.ExpectedTypeTreeType)
            && !string.Equals(patch.ExpectedTypeTreeType.Trim(), node.m_Type, StringComparison.Ordinal))
        {
            issues.Add(new AssetEditValidationIssue(
                "FIELD_TYPE_MISMATCH",
                AssetEditValidationSeverity.Error,
                $"Field '{fieldPath}' has TypeTree type '{node.m_Type}', expected '{patch.ExpectedTypeTreeType}'.",
                fieldPath));
            return;
        }

        if (!TryParsePPtrText(patch.ValueText, layout.PathIdByteSize, out int fileId, out long pathId, out string error))
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_FIELD_VALUE",
                AssetEditValidationSeverity.Error,
                $"Cannot parse PPtr value for '{fieldPath}': {error}",
                fieldPath));
            return;
        }

        StructuredReferenceValidator.ValidatePPtrReference(
            sourceFile,
            ownerInfo,
            fieldPath,
            StructuredTypeContractBuilder.ExtractPPtrTargetTypeName(node.m_Type),
            fileId,
            pathId,
            issues);
    }

    private static void ReportPPtrComponentTargets(
        string currentPath,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> matchedPaths,
        List<AssetEditValidationIssue> issues)
    {
        foreach (string componentPath in patchMap.Keys.Where(k =>
                     k.StartsWith(currentPath + ".", StringComparison.Ordinal)
                     || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
        {
            matchedPaths.Add(componentPath);
            issues.Add(new AssetEditValidationIssue(
                "PPTR_COMPONENT_TARGET",
                AssetEditValidationSeverity.Error,
                $"PPtr field '{currentPath}' must be edited as a complete value using 'fileID=<int>,pathID=<long>'. Component path '{componentPath}' is not supported.",
                componentPath));
        }
    }

    private static void ReportUnsupportedPPtrLayout(
        string currentPath,
        string layoutError,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> matchedPaths,
        List<AssetEditValidationIssue> issues)
    {
        foreach (string targetPath in patchMap.Keys.Where(k =>
                     k == currentPath
                     || k.StartsWith(currentPath + ".", StringComparison.Ordinal)
                     || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
        {
            matchedPaths.Add(targetPath);
            issues.Add(new AssetEditValidationIssue(
                "UNSUPPORTED_PPTR_LAYOUT",
                AssetEditValidationSeverity.Error,
                $"PPtr field '{currentPath}' has an unsupported TypeTree layout: {layoutError}",
                targetPath));
        }
    }

    private static void ReportUnsupportedManagedReferenceTargets(
        string currentPath,
        string typeName,
        Dictionary<string, GenericSerializedFieldPatch> patchMap,
        HashSet<string> matchedPaths,
        List<AssetEditValidationIssue> issues)
    {
        foreach (string targetPath in patchMap.Keys.Where(k =>
                     k == currentPath
                     || k.StartsWith(currentPath + ".", StringComparison.Ordinal)
                     || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
        {
            matchedPaths.Add(targetPath);
            issues.Add(new AssetEditValidationIssue(
                "MANAGED_REFERENCE_UNSUPPORTED",
                AssetEditValidationSeverity.Error,
                $"Direct generic editing of '{typeName}' field '{targetPath}' requires an explicit managed-reference registry contract.",
                targetPath));
        }
    }

    private static bool TryParsePPtrText(
        string? text,
        int pathIdByteSize,
        out int fileId,
        out long pathId,
        out string error)
    {
        fileId = 0;
        pathId = 0;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "expected 'fileID=<int>,pathID=<long>'.";
            return false;
        }

        string[] parts = text.Split(',', StringSplitOptions.None);
        if (parts.Length != 2
            || !TryParsePPtrPart(parts[0], "fileID", out string fileIdText)
            || !TryParsePPtrPart(parts[1], "pathID", out string pathIdText)
            || !int.TryParse(fileIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out fileId)
            || !long.TryParse(pathIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out pathId))
        {
            error = "expected 'fileID=<int>,pathID=<long>'.";
            return false;
        }

        if (fileId < 0)
        {
            error = "fileID must be zero or positive.";
            return false;
        }

        if (pathIdByteSize == 4 && (pathId < int.MinValue || pathId > int.MaxValue))
        {
            error = "pathID does not fit the TypeTree's 32-bit m_PathID field.";
            return false;
        }

        return true;
    }

    private static bool TryParsePPtrPart(string part, string expectedName, out string value)
    {
        value = string.Empty;
        int equals = part.IndexOf('=');
        if (equals <= 0 || equals != part.LastIndexOf('='))
        {
            return false;
        }

        string name = part[..equals].Trim();
        value = part[(equals + 1)..].Trim();
        return string.Equals(name, expectedName, StringComparison.Ordinal)
            && value.Length > 0;
    }

    private static void WritePPtrValue(
        MemoryStream outMs,
        byte[] sourceBytes,
        long fieldStart,
        long fieldEnd,
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int nodeIndex,
        PPtrLayout layout,
        string text,
        string fieldPath,
        long alignmentBaseOffset,
        bool alignmentShifted,
        bool bigEndian)
    {
        if (!TryParsePPtrText(text, layout.PathIdByteSize, out int fileId, out long pathId, out string error))
        {
            throw new InvalidDataException($"Cannot parse PPtr value for '{fieldPath}': {error}");
        }

        if (alignmentShifted)
        {
            int fileIdIndex = nodeIndex + 1;
            int pathIdIndex = nextSibling[fileIdIndex];
            EndianWriteHelper.WriteInt32(outMs, fileId, bigEndian);
            if ((nodes[fileIdIndex].m_MetaFlag & 0x4000) != 0)
            {
                AlignStream4(outMs, alignmentBaseOffset);
            }
            if (layout.PathIdByteSize == 8)
            {
                EndianWriteHelper.WriteInt64(outMs, pathId, bigEndian);
            }
            else
            {
                EndianWriteHelper.WriteInt32(outMs, checked((int)pathId), bigEndian);
            }
            if ((nodes[pathIdIndex].m_MetaFlag & 0x4000) != 0 || (nodes[nodeIndex].m_MetaFlag & 0x4000) != 0)
            {
                AlignStream4(outMs, alignmentBaseOffset);
            }
            return;
        }

        long fieldLength = fieldEnd - fieldStart;
        if (fieldLength != layout.SerializedSize)
        {
            throw new InvalidDataException($"PPtr field '{fieldPath}' consumed {fieldLength} bytes, expected {layout.SerializedSize} bytes from its TypeTree layout.");
        }

        int start = checked((int)fieldStart);
        int length = checked((int)fieldLength);
        if (start < 0 || start > sourceBytes.Length - length)
        {
            throw new InvalidDataException($"PPtr field '{fieldPath}' is outside the serialized object bytes.");
        }

        byte[] fieldBytes = sourceBytes.AsSpan(start, length).ToArray();
        EndianWriteHelper.WriteInt32(fieldBytes.AsSpan(layout.FileIdOffset, 4), fileId, bigEndian);
        if (layout.PathIdByteSize == 8)
        {
            EndianWriteHelper.WriteInt64(fieldBytes.AsSpan(layout.PathIdOffset, 8), pathId, bigEndian);
        }
        else
        {
            EndianWriteHelper.WriteInt32(fieldBytes.AsSpan(layout.PathIdOffset, 4), checked((int)pathId), bigEndian);
        }

        outMs.Write(fieldBytes);
    }

    private static bool IsScalarOrStringType(string typeName) => typeName is
        "SInt8" or "UInt8" or "char" or
        "short" or "SInt16" or "UInt16" or "unsigned short" or
        "int" or "SInt32" or "UInt32" or "unsigned int" or "Type*" or
        "long long" or "SInt64" or "UInt64" or "unsigned long long" or "FileSize" or
        "float" or "double" or "bool" or "string";

    private static void WriteScalarValue(
        MemoryStream outMs,
        TypeTreeNode node,
        string text,
        string fieldPath,
        long alignmentBaseOffset = 0,
        bool bigEndian = false)
    {
        if (text == null)
        {
            throw new InvalidDataException($"Field '{fieldPath}' ({node.m_Type}) value cannot be null.");
        }

        var inv = CultureInfo.InvariantCulture;
        try
        {
            switch (node.m_Type)
            {
                case "SInt8":
                    EndianWriteHelper.WriteSByte(outMs, sbyte.Parse(text, inv));
                    break;
                case "UInt8":
                    EndianWriteHelper.WriteByte(outMs, ParseUInt8OrBool(text, inv));
                    break;
                case "char":
                    if (text.Length != 1)
                    {
                        throw new FormatException("char field requires exactly one character.");
                    }
                    if (node.m_ByteSize == 2)
                    {
                        EndianWriteHelper.WriteUInt16(outMs, text[0], bigEndian);
                    }
                    else
                    {
                        EndianWriteHelper.WriteByte(outMs, checked((byte)text[0]));
                    }
                    break;
                case "short":
                case "SInt16":
                    EndianWriteHelper.WriteInt16(outMs, short.Parse(text, inv), bigEndian);
                    break;
                case "UInt16":
                case "unsigned short":
                    EndianWriteHelper.WriteUInt16(outMs, ushort.Parse(text, inv), bigEndian);
                    break;
                case "int":
                case "SInt32":
                    EndianWriteHelper.WriteInt32(outMs, int.Parse(text, inv), bigEndian);
                    break;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    EndianWriteHelper.WriteUInt32(outMs, uint.Parse(text, inv), bigEndian);
                    break;
                case "long long":
                case "SInt64":
                    EndianWriteHelper.WriteInt64(outMs, long.Parse(text, inv), bigEndian);
                    break;
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    EndianWriteHelper.WriteUInt64(outMs, ulong.Parse(text, inv), bigEndian);
                    break;
                case "float":
                    {
                        float f = float.Parse(text, inv);
                        if (!float.IsFinite(f))
                        {
                            throw new FormatException($"float field '{fieldPath}' requires a finite value (got '{text}').");
                        }
                        EndianWriteHelper.WriteSingle(outMs, f, bigEndian);
                        break;
                    }
                case "double":
                    {
                        double d = double.Parse(text, inv);
                        if (!double.IsFinite(d))
                        {
                            throw new FormatException($"double field '{fieldPath}' requires a finite value (got '{text}').");
                        }
                        EndianWriteHelper.WriteDouble(outMs, d, bigEndian);
                        break;
                    }
                case "bool":
                    {
                        bool parsedBool = text.Trim().ToLowerInvariant() switch
                        {
                            "true" or "1" => true,
                            "false" or "0" => false,
                            _ => throw new FormatException($"Invalid bool value '{text}'.")
                        };
                        EndianWriteHelper.WriteBoolean(outMs, parsedBool);
                        break;
                    }
                case "string":
                    {
                        byte[] utf8 = Encoding.UTF8.GetBytes(text);
                        EndianWriteHelper.WriteInt32(outMs, utf8.Length, bigEndian);
                        if (utf8.Length > 0)
                        {
                            outMs.Write(utf8);
                            AlignStream4(outMs, alignmentBaseOffset);
                        }
                        else if ((node.m_MetaFlag & 0x4000) != 0)
                        {
                            AlignStream4(outMs, alignmentBaseOffset);
                        }
                        break;
                    }
                default:
                    throw new NotSupportedException($"Unsupported TypeTree field type '{node.m_Type}' at '{fieldPath}'.");
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new InvalidDataException($"Cannot parse value '{text}' for field '{fieldPath}' ({node.m_Type}): {ex.Message}", ex);
        }
    }

    private static bool TryResolveParsedValue(OrderedDictionary root, string fieldPath, out object? value)
    {
        object? current = root;
        foreach (var segment in SplitPathSegments(fieldPath))
        {
            if (segment.Name.Length > 0)
            {
                if (current is KeyValuePair<object, object> kvp)
                {
                    if (string.Equals(segment.Name, "first", StringComparison.Ordinal)
                        || string.Equals(segment.Name, "Key", StringComparison.Ordinal))
                    {
                        current = kvp.Key;
                    }
                    else if (string.Equals(segment.Name, "second", StringComparison.Ordinal)
                        || string.Equals(segment.Name, "Value", StringComparison.Ordinal))
                    {
                        current = kvp.Value;
                    }
                    else
                    {
                        value = null;
                        return false;
                    }
                }
                else if (current is not OrderedDictionary dict || !dict.Contains(segment.Name))
                {
                    value = null;
                    return false;
                }
                else
                {
                    current = dict[segment.Name];
                }
            }

            if (segment.Indices != null)
            {
                foreach (int idx in segment.Indices)
                {
                    if (current is not IList arr || idx < 0 || idx >= arr.Count)
                    {
                        value = null;
                        return false;
                    }
                    current = arr[idx];
                }
            }
        }

        value = current;
        return true;
    }

    private static bool TryFindContractForPath(TypeTree typeTree, string fieldPath, out StructuredTypeContract? contract) =>
        StructuredTypeContractBuilder.TryFindContractForPath(typeTree, fieldPath, out contract);

    private static string? FormatParsedValue(object? value)
    {
        if (value is IDictionary pptrDict
            && TryReadPPtrComponents(pptrDict, out int fileId, out long pathId))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"fileID={fileId},pathID={pathId}");
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static bool TryReadPPtrComponents(
        IDictionary dict,
        out int fileId,
        out long pathId)
    {
        fileId = 0;
        pathId = 0;
        if (dict.Count != 2 || !dict.Contains("m_FileID") || !dict.Contains("m_PathID"))
        {
            return false;
        }

        try
        {
            fileId = Convert.ToInt32(dict["m_FileID"], CultureInfo.InvariantCulture);
            pathId = Convert.ToInt64(dict["m_PathID"], CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void VerifyPatchedValue(TypeTree typeTree, OrderedDictionary root, string fieldPath, string expectedText)
    {
        if (!TryResolveParsedValue(root, fieldPath, out object? current))
        {
            throw new InvalidDataException($"Verification could not find field '{fieldPath}'.");
        }

        if (TryFindContractForPath(typeTree, fieldPath, out var contract) && contract != null)
        {
            if (!StructuredContractValueCodec.VerifyParsedValue(current, contract, expectedText, fieldPath, out string verifyErr))
            {
                throw new InvalidDataException($"Verification mismatch at '{fieldPath}': {verifyErr}");
            }
            return;
        }

        var inv = CultureInfo.InvariantCulture;
        bool matches;
        if (current is IDictionary pptrDict
            && TryReadPPtrComponents(pptrDict, out int actualFileId, out long actualPathId)
            && TryParsePPtrText(expectedText, pathIdByteSize: 8, out int expectedFileId, out long expectedPathId, out _))
        {
            matches = actualFileId == expectedFileId && actualPathId == expectedPathId;
        }
        else if (current is IDictionary compositeDict
            && TryCreateCompositeContractFromText(compositeDict, expectedText, out var flatContract))
        {
            matches = StructuredCompositeValue.Matches(compositeDict, flatContract, expectedText);
        }
        else
        {
            matches = current switch
            {
                string s => string.Equals(s, expectedText, StringComparison.Ordinal),
                bool b => b == (expectedText.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || expectedText.Trim() == "1"),
                sbyte v => v == sbyte.Parse(expectedText, inv),
                byte v => v == ParseUInt8OrBool(expectedText, inv),
                char c => expectedText.Length == 1 && c == expectedText[0],
                short v => v == short.Parse(expectedText, inv),
                ushort v => v == ushort.Parse(expectedText, inv),
                int v => v == int.Parse(expectedText, inv),
                uint v => v == uint.Parse(expectedText, inv),
                long v => v == long.Parse(expectedText, inv),
                ulong v => v == ulong.Parse(expectedText, inv),
                float v => BitConverter.SingleToInt32Bits(v) == BitConverter.SingleToInt32Bits(float.Parse(expectedText, inv)),
                double v => BitConverter.DoubleToInt64Bits(v) == BitConverter.DoubleToInt64Bits(double.Parse(expectedText, inv)),
                _ => false
            };
        }

        if (!matches)
        {
            throw new InvalidDataException($"Verification mismatch at '{fieldPath}': read back '{current}', expected '{expectedText}'.");
        }
    }

    private static bool TryCreateCompositeContractFromText(
        IDictionary value,
        string? expectedText,
        out StructuredCompositeContract contract)
    {
        contract = default;
        if (value == null || string.IsNullOrWhiteSpace(expectedText))
        {
            return false;
        }

        string[] parts = expectedText.Split(',', StringSplitOptions.None);
        if (parts.Length == 0 || parts.Length != value.Count)
        {
            return false;
        }

        var names = new string[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i].Trim();
            int equals = part.IndexOf('=');
            if (equals <= 0 || equals != part.LastIndexOf('='))
            {
                return false;
            }

            string name = part[..equals].Trim();
            if (name.Length == 0 || !value.Contains(name))
            {
                return false;
            }

            names[i] = name;
        }

        return StructuredCompositeValue.TryGetContractByComponentNames(names, out contract);
    }

    private static IEnumerable<(string Name, List<int>? Indices)> SplitPathSegments(string path)
    {
        foreach (var raw in path.Split('.'))
        {
            int firstBracket = raw.IndexOf('[');
            if (firstBracket < 0)
            {
                yield return (raw, null);
                continue;
            }

            string name = raw[..firstBracket];
            var indices = new List<int>();
            int cursor = firstBracket;
            while (cursor < raw.Length)
            {
                if (raw[cursor] != '[')
                {
                    throw new FormatException($"Invalid indexed field path segment '{raw}'.");
                }
                int close = raw.IndexOf(']', cursor + 1);
                if (close < 0)
                {
                    throw new FormatException($"Unclosed array index bracket in '{raw}'.");
                }
                int idx = int.Parse(raw.AsSpan(cursor + 1, close - cursor - 1), NumberStyles.Integer, CultureInfo.InvariantCulture);
                indices.Add(idx);
                cursor = close + 1;
            }
            yield return (name, indices);
        }
    }

    private static byte ParseUInt8OrBool(string text, IFormatProvider formatProvider)
    {
        string trimmed = text.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)) return 1;
        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)) return 0;
        return byte.Parse(trimmed, formatProvider);
    }

    private static void AlignStream4(MemoryStream ms, long alignmentBaseOffset = 0)
    {
        while (((ms.Position + alignmentBaseOffset) & 3) != 0)
        {
            ms.WriteByte(0);
        }
    }
}
