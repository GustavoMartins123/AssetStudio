#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AssetStudio.Editing;

public sealed class TransformEditSpec
{
    public Quaternion? LocalRotation { get; init; }
    public Vector3? LocalPosition { get; init; }
    public Vector3? LocalScale { get; init; }
    public bool HasChanges => LocalRotation.HasValue || LocalPosition.HasValue || LocalScale.HasValue;
}

public sealed class GameObjectEditSpec
{
    public bool? IsActive { get; init; }
    public int? Layer { get; init; }
    public string? Name { get; init; }
    public bool HasChanges => IsActive.HasValue || Layer.HasValue || Name != null;
}

public sealed record TransformEditResult(
    string OutputFilePath,
    long PathId,
    UnityFsRepackResult? BundleRepackResult = null,
    AddressablesCatalogUpdateResult? CatalogUpdate = null);

public sealed record GameObjectEditResult(
    string OutputFilePath,
    long PathId,
    UnityFsRepackResult? BundleRepackResult = null,
    AddressablesCatalogUpdateResult? CatalogUpdate = null);

/// <summary>
/// Verified binary editor for Unity <see cref="Transform"/>, <see cref="RectTransform"/>, and
/// <see cref="GameObject"/> assets across standalone SerializedFiles (formats 2-3, 5-23, 26, 28)
/// and UnityFS, UnityWeb, and UnityRaw bundles (plaintext or reversible encrypted profiles), with
/// optional Addressables catalog update and mandatory read-back verification.
/// </summary>
public static class TransformGameObjectEditor
{
    private const int MaxGameObjectNameByteLength = 65535;
    private const float QuaternionZeroLengthSqThreshold = 1e-12f;

    public static byte[] PatchTransformBytes(
        byte[] originalObjectBytes,
        SerializedFile sourceFile,
        ObjectInfo objInfo,
        TransformEditSpec spec)
    {
        ArgumentNullException.ThrowIfNull(originalObjectBytes);
        ArgumentNullException.ThrowIfNull(sourceFile);
        ArgumentNullException.ThrowIfNull(objInfo);
        ValidateTransformSpec(spec);

        if (objInfo.classID is not ((int)ClassIDType.Transform or (int)ClassIDType.RectTransform))
        {
            throw new InvalidDataException(
                $"PathID {objInfo.m_PathID} has class {(ClassIDType)objInfo.classID}, expected Transform or RectTransform.");
        }

        var profile = UnityFormatProfile.FromSerializedFile(sourceFile);
        bool isBigEndian = profile.IsBigEndian;
        int pptrSize = profile.PPtrByteSize;
        int offset = profile.GetEditorExtensionPrefixByteSize();
        offset += pptrSize; // Component.m_GameObject

        const int transformCoreBytes = 16 + 12 + 12; // m_LocalRotation + m_LocalPosition + m_LocalScale
        if (originalObjectBytes.Length < offset + transformCoreBytes)
        {
            throw new InvalidDataException(
                $"Transform payload for PathID {objInfo.m_PathID} is too short ({originalObjectBytes.Length} bytes, need at least {offset + transformCoreBytes}).");
        }

        byte[] patched = (byte[])originalObjectBytes.Clone();

        if (spec.LocalRotation.HasValue)
        {
            Quaternion normalized = NormalizeRotationIfNonZero(spec.LocalRotation.Value);
            WriteSingle(patched.AsSpan(offset + 0, 4), normalized.X, isBigEndian);
            WriteSingle(patched.AsSpan(offset + 4, 4), normalized.Y, isBigEndian);
            WriteSingle(patched.AsSpan(offset + 8, 4), normalized.Z, isBigEndian);
            WriteSingle(patched.AsSpan(offset + 12, 4), normalized.W, isBigEndian);
        }

        if (spec.LocalPosition.HasValue)
        {
            Vector3 pos = spec.LocalPosition.Value;
            WriteSingle(patched.AsSpan(offset + 16, 4), pos.X, isBigEndian);
            WriteSingle(patched.AsSpan(offset + 20, 4), pos.Y, isBigEndian);
            WriteSingle(patched.AsSpan(offset + 24, 4), pos.Z, isBigEndian);
        }

        if (spec.LocalScale.HasValue)
        {
            Vector3 scale = spec.LocalScale.Value;
            WriteSingle(patched.AsSpan(offset + 28, 4), scale.X, isBigEndian);
            WriteSingle(patched.AsSpan(offset + 32, 4), scale.Y, isBigEndian);
            WriteSingle(patched.AsSpan(offset + 36, 4), scale.Z, isBigEndian);
        }

        return patched;
    }

    public static byte[] PatchGameObjectBytes(
        byte[] originalObjectBytes,
        SerializedFile sourceFile,
        ObjectInfo objInfo,
        GameObjectEditSpec spec)
    {
        ArgumentNullException.ThrowIfNull(originalObjectBytes);
        ArgumentNullException.ThrowIfNull(sourceFile);
        ArgumentNullException.ThrowIfNull(objInfo);
        ValidateGameObjectSpec(spec);

        if (objInfo.classID != (int)ClassIDType.GameObject)
        {
            throw new InvalidDataException(
                $"PathID {objInfo.m_PathID} has class {(ClassIDType)objInfo.classID}, expected GameObject.");
        }

        var profile = UnityFormatProfile.FromSerializedFile(sourceFile);
        bool isBigEndian = profile.IsBigEndian;
        int pptrSize = profile.PPtrByteSize;
        int pos = profile.GetEditorExtensionPrefixByteSize();
        long alignBase = objInfo.byteStart & 3L;

        EnsureReadable(originalObjectBytes.Length, pos, 4, "GameObject m_Component count");
        int componentCount = ReadInt32(originalObjectBytes.AsSpan(pos, 4), isBigEndian);
        pos += 4;
        if (componentCount < 0)
        {
            throw new InvalidDataException($"Invalid negative GameObject m_Component count ({componentCount}).");
        }

        bool hasComponentPair = profile.IsStrippedVersion
            ? profile.Format < SerializedFileFormatVersion.RefactoredClassId
            : profile.HasGameObjectComponentPair;
        int componentEntrySize = hasComponentPair ? 4 + pptrSize : pptrSize;
        long componentsByteLength = (long)componentCount * componentEntrySize;
        if (componentsByteLength > originalObjectBytes.Length - pos)
        {
            throw new InvalidDataException(
                $"GameObject m_Component array ({componentCount} entries, {componentsByteLength} bytes) exceeds payload length.");
        }

        pos += checked((int)componentsByteLength);
        int layerOffset = pos;

        EnsureReadable(originalObjectBytes.Length, pos, 4, "GameObject m_Layer");
        int originalLayer = ReadInt32(originalObjectBytes.AsSpan(pos, 4), isBigEndian);
        pos += 4;

        int tuanjieStart = pos;
        if (profile.IsTuanjie)
        {
            EnsureReadable(originalObjectBytes.Length, pos, 1, "GameObject Tuanjie m_HasEditorInfo");
            pos += 1;
            int pad = (int)((4L - ((alignBase + pos) & 3L)) & 3L);
            EnsureReadable(originalObjectBytes.Length, pos, pad, "GameObject Tuanjie alignment padding");
            pos += pad;
        }
        int tuanjieLength = pos - tuanjieStart;

        int nameStart = pos;
        EnsureReadable(originalObjectBytes.Length, pos, 4, "GameObject m_Name length");
        int origNameByteLen = ReadInt32(originalObjectBytes.AsSpan(pos, 4), isBigEndian);
        pos += 4;
        if (origNameByteLen < 0 || origNameByteLen > originalObjectBytes.Length - pos)
        {
            throw new InvalidDataException($"Invalid GameObject m_Name length ({origNameByteLen}).");
        }
        pos += origNameByteLen;
        if (origNameByteLen > 0)
        {
            int namePad = (int)((4L - ((alignBase + pos) & 3L)) & 3L);
            EnsureReadable(originalObjectBytes.Length, pos, namePad, "GameObject m_Name alignment padding");
            pos += namePad;
        }
        int nameSectionEnd = pos;

        EnsureReadable(originalObjectBytes.Length, pos, 2, "GameObject m_Tag");
        ushort tag = ReadUInt16(originalObjectBytes.AsSpan(pos, 2), isBigEndian);
        pos += 2;

        EnsureReadable(originalObjectBytes.Length, pos, 1, "GameObject m_IsActive");
        byte originalIsActive = originalObjectBytes[pos];
        pos += 1;

        int trailingStart = pos;
        int trailingLength = originalObjectBytes.Length - trailingStart;

        using var outMs = new MemoryStream(originalObjectBytes.Length + 64);

        // Copy EditorExtension prefix + m_Component array verbatim.
        outMs.Write(originalObjectBytes, 0, layerOffset);

        // Write m_Layer.
        int finalLayer = spec.Layer ?? originalLayer;
        WriteInt32(outMs, finalLayer, isBigEndian);

        // Preserve Tuanjie m_HasEditorInfo + alignment verbatim.
        if (tuanjieLength > 0)
        {
            outMs.Write(originalObjectBytes, tuanjieStart, tuanjieLength);
        }

        // Write m_Name (aligned string) or preserve original section verbatim.
        if (spec.Name != null)
        {
            byte[] newNameBytes = Encoding.UTF8.GetBytes(spec.Name);
            WriteInt32(outMs, newNameBytes.Length, isBigEndian);
            if (newNameBytes.Length > 0)
            {
                outMs.Write(newNameBytes);
                while (((alignBase + outMs.Position) & 3L) != 0)
                {
                    outMs.WriteByte(0);
                }
            }
        }
        else
        {
            outMs.Write(originalObjectBytes, nameStart, nameSectionEnd - nameStart);
        }

        // Preserve m_Tag verbatim.
        WriteUInt16(outMs, tag, isBigEndian);

        // Write m_IsActive.
        byte finalIsActive = spec.IsActive.HasValue
            ? (spec.IsActive.Value ? (byte)1 : (byte)0)
            : originalIsActive;
        outMs.WriteByte(finalIsActive);

        // Preserve any trailing bytes verbatim.
        if (trailingLength > 0)
        {
            outMs.Write(originalObjectBytes, trailingStart, trailingLength);
        }

        return outMs.ToArray();
    }

    public static TransformEditResult WriteStandaloneTransformEditedCopy(
        string sourcePath,
        long pathId,
        TransformEditSpec spec,
        string outputPath)
    {
        ValidateTransformSpec(spec);
        ValidateStandalonePaths(ref sourcePath, ref outputPath);

        PatchTransformSingleObjectFile(sourcePath, outputPath, pathId, spec);
        return new TransformEditResult(outputPath, pathId);
    }

    public static TransformEditResult WriteBundleTransformEditedCopy(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        TransformEditSpec spec,
        string outputPath,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null)
    {
        ValidateTransformSpec(spec);
        ValidateBundlePaths(ref sourcePath, ref outputPath);

        var staging = Directory.CreateTempSubdirectory("AssetStudioTransform-");
        UnityFsRepackResult repack;
        try
        {
            repack = BundleRepackDispatcher.RepackBundleStreaming(
                sourcePath,
                outputPath,
                bundle =>
                {
                    var target = ResolveSerializedEntryNode(bundle, serializedEntryName);
                    string original = Path.Combine(staging.FullName, "original.assets");
                    string edited = Path.Combine(staging.FullName, "edited.assets");
                    using (var entry = new SubStream(bundle.BlocksStream!, target.offset, target.size))
                    using (var file = new FileStream(original, FileMode.CreateNew, FileAccess.Write, FileShare.None, UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
                    {
                        StreamCopyHelper.CopyPooled(entry, file);
                    }

                    PatchTransformSingleObjectFile(original, edited, pathId, spec);
                    return new[] { UnityFsStreamEntryMutation.FromFile(target.path, edited) };
                },
                compression);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }

        AddressablesCatalogUpdateResult? catalogUpdate = TryUpdateCatalogOrRollback(outputPath, catalogPath);
        return new TransformEditResult(outputPath, pathId, repack, catalogUpdate);
    }

    public static GameObjectEditResult WriteStandaloneGameObjectEditedCopy(
        string sourcePath,
        long pathId,
        GameObjectEditSpec spec,
        string outputPath)
    {
        ValidateGameObjectSpec(spec);
        ValidateStandalonePaths(ref sourcePath, ref outputPath);

        PatchGameObjectSingleObjectFile(sourcePath, outputPath, pathId, spec);
        return new GameObjectEditResult(outputPath, pathId);
    }

    public static GameObjectEditResult WriteBundleGameObjectEditedCopy(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        GameObjectEditSpec spec,
        string outputPath,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null)
    {
        ValidateGameObjectSpec(spec);
        ValidateBundlePaths(ref sourcePath, ref outputPath);

        var staging = Directory.CreateTempSubdirectory("AssetStudioGameObject-");
        UnityFsRepackResult repack;
        try
        {
            repack = BundleRepackDispatcher.RepackBundleStreaming(
                sourcePath,
                outputPath,
                bundle =>
                {
                    var target = ResolveSerializedEntryNode(bundle, serializedEntryName);
                    string original = Path.Combine(staging.FullName, "original.assets");
                    string edited = Path.Combine(staging.FullName, "edited.assets");
                    using (var entry = new SubStream(bundle.BlocksStream!, target.offset, target.size))
                    using (var file = new FileStream(original, FileMode.CreateNew, FileAccess.Write, FileShare.None, UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
                    {
                        StreamCopyHelper.CopyPooled(entry, file);
                    }

                    PatchGameObjectSingleObjectFile(original, edited, pathId, spec);
                    return new[] { UnityFsStreamEntryMutation.FromFile(target.path, edited) };
                },
                compression);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }

        AddressablesCatalogUpdateResult? catalogUpdate = TryUpdateCatalogOrRollback(outputPath, catalogPath);
        return new GameObjectEditResult(outputPath, pathId, repack, catalogUpdate);
    }

    internal static void PatchTransformSingleObjectFile(
        string sourcePath,
        string outputPath,
        long pathId,
        TransformEditSpec spec,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        ValidateTransformSpec(spec);
        bool allowBigEndian = AllowBigEndianForFile(sourcePath);
        SerializedFileObjectPatcher.PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            ClassIDType.UnknownType,
            ctx =>
            {
                if (ctx.TargetInfo.classID is not ((int)ClassIDType.Transform or (int)ClassIDType.RectTransform))
                {
                    throw new InvalidDataException(
                        $"PathID {pathId} has class {(ClassIDType)ctx.TargetInfo.classID}, expected Transform or RectTransform.");
                }

                byte[] objectBytes = ctx.ReadTargetObjectBytes();
                return PatchTransformBytes(objectBytes, ctx.SerializedFile, ctx.TargetInfo, spec);
            },
            verifyEditedObject: verifiedCtx => VerifyEditedTransform(verifiedCtx, spec),
            overwriteOutput: overwriteOutput,
            cancellationToken: cancellationToken,
            allowBigEndian: allowBigEndian);
    }

    internal static void PatchGameObjectSingleObjectFile(
        string sourcePath,
        string outputPath,
        long pathId,
        GameObjectEditSpec spec,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        ValidateGameObjectSpec(spec);
        bool allowBigEndian = AllowBigEndianForFile(sourcePath);
        SerializedFileObjectPatcher.PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            ClassIDType.GameObject,
            ctx =>
            {
                byte[] objectBytes = ctx.ReadTargetObjectBytes();
                return PatchGameObjectBytes(objectBytes, ctx.SerializedFile, ctx.TargetInfo, spec);
            },
            verifyEditedObject: verifiedCtx => VerifyEditedGameObject(verifiedCtx, spec),
            overwriteOutput: overwriteOutput,
            cancellationToken: cancellationToken,
            allowBigEndian: allowBigEndian);
    }

    internal static byte[] PatchTransformSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        TransformEditSpec spec)
    {
        ValidateTransformSpec(spec);
        bool allowBigEndian = AllowBigEndianForHeader(originalSerializedBytes);

        return SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            ClassIDType.UnknownType,
            ctx =>
            {
                if (ctx.TargetInfo.classID is not ((int)ClassIDType.Transform or (int)ClassIDType.RectTransform))
                {
                    throw new InvalidDataException(
                        $"PathID {pathId} has class {(ClassIDType)ctx.TargetInfo.classID}, expected Transform or RectTransform.");
                }

                byte[] objectBytes = ctx.FileBytes
                    .AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize))
                    .ToArray();
                return PatchTransformBytes(objectBytes, ctx.SerializedFile, ctx.TargetInfo, spec);
            },
            verifyEditedObject: (verifiedCtx, _) => VerifyEditedTransform(verifiedCtx, spec),
            allowBigEndian: allowBigEndian);
    }

    internal static byte[] PatchGameObjectSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        GameObjectEditSpec spec)
    {
        ValidateGameObjectSpec(spec);
        bool allowBigEndian = AllowBigEndianForHeader(originalSerializedBytes);

        return SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            ClassIDType.GameObject,
            ctx =>
            {
                byte[] objectBytes = ctx.FileBytes
                    .AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize))
                    .ToArray();
                return PatchGameObjectBytes(objectBytes, ctx.SerializedFile, ctx.TargetInfo, spec);
            },
            verifyEditedObject: (verifiedCtx, _) => VerifyEditedGameObject(verifiedCtx, spec),
            allowBigEndian: allowBigEndian);
    }

    internal static void ValidateTransformSpec(TransformEditSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!spec.HasChanges)
        {
            throw new ArgumentException("TransformEditSpec must specify at least one change.", nameof(spec));
        }

        if (spec.LocalRotation.HasValue)
        {
            var r = spec.LocalRotation.Value;
            if (!float.IsFinite(r.X) || !float.IsFinite(r.Y) || !float.IsFinite(r.Z) || !float.IsFinite(r.W))
            {
                throw new ArgumentException("Transform LocalRotation components must be finite floats.", nameof(spec));
            }
        }

        if (spec.LocalPosition.HasValue)
        {
            var p = spec.LocalPosition.Value;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
            {
                throw new ArgumentException("Transform LocalPosition components must be finite floats.", nameof(spec));
            }
        }

        if (spec.LocalScale.HasValue)
        {
            var s = spec.LocalScale.Value;
            if (!float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.Z))
            {
                throw new ArgumentException("Transform LocalScale components must be finite floats.", nameof(spec));
            }
        }
    }

    internal static void ValidateGameObjectSpec(GameObjectEditSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!spec.HasChanges)
        {
            throw new ArgumentException("GameObjectEditSpec must specify at least one change.", nameof(spec));
        }

        if (spec.Layer.HasValue && (spec.Layer.Value < 0 || spec.Layer.Value > 31))
        {
            throw new ArgumentOutOfRangeException(nameof(spec), spec.Layer.Value, "GameObject Layer must be in range [0, 31].");
        }

        if (spec.Name != null)
        {
            int utf8Len = Encoding.UTF8.GetByteCount(spec.Name);
            if (utf8Len > MaxGameObjectNameByteLength)
            {
                throw new ArgumentException(
                    $"GameObject Name UTF-8 byte length ({utf8Len}) exceeds limit ({MaxGameObjectNameByteLength}).",
                    nameof(spec));
            }
        }
    }

    internal static Quaternion NormalizeRotationIfNonZero(Quaternion q)
    {
        float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
        if (lenSq > QuaternionZeroLengthSqThreshold)
        {
            float invLen = 1.0f / MathF.Sqrt(lenSq);
            return new Quaternion(q.X * invLen, q.Y * invLen, q.Z * invLen, q.W * invLen);
        }
        return q;
    }

    internal static string DescribeTransformSpec(TransformEditSpec spec)
    {
        var parts = new List<string>(3);
        if (spec.LocalPosition.HasValue)
        {
            var p = spec.LocalPosition.Value;
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"pos=({p.X:0.###}, {p.Y:0.###}, {p.Z:0.###})"));
        }
        if (spec.LocalRotation.HasValue)
        {
            var r = NormalizeRotationIfNonZero(spec.LocalRotation.Value);
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"rot=({r.X:0.###}, {r.Y:0.###}, {r.Z:0.###}, {r.W:0.###})"));
        }
        if (spec.LocalScale.HasValue)
        {
            var s = spec.LocalScale.Value;
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"scale=({s.X:0.###}, {s.Y:0.###}, {s.Z:0.###})"));
        }
        return parts.Count > 0 ? string.Join(", ", parts) : "Transform";
    }

    internal static string DescribeGameObjectSpec(GameObjectEditSpec spec)
    {
        var parts = new List<string>(3);
        if (spec.IsActive.HasValue)
        {
            parts.Add(spec.IsActive.Value ? "active=true" : "active=false");
        }
        if (spec.Layer.HasValue)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"layer={spec.Layer.Value}"));
        }
        if (spec.Name != null)
        {
            parts.Add($"name='{spec.Name}'");
        }
        return parts.Count > 0 ? string.Join(", ", parts) : "GameObject";
    }

    internal static void VerifyTransformMatchesSpec(Transform transform, TransformEditSpec spec, long pathId)
    {
        if (spec.LocalRotation.HasValue)
        {
            var expectedRot = NormalizeRotationIfNonZero(spec.LocalRotation.Value);
            if (!QuaternionBitEqual(transform.m_LocalRotation, expectedRot))
            {
                throw new InvalidDataException($"Edited Transform PathID {pathId} m_LocalRotation failed read-back verification.");
            }
        }

        if (spec.LocalPosition.HasValue && !Vector3BitEqual(transform.m_LocalPosition, spec.LocalPosition.Value))
        {
            throw new InvalidDataException($"Edited Transform PathID {pathId} m_LocalPosition failed read-back verification.");
        }

        if (spec.LocalScale.HasValue && !Vector3BitEqual(transform.m_LocalScale, spec.LocalScale.Value))
        {
            throw new InvalidDataException($"Edited Transform PathID {pathId} m_LocalScale failed read-back verification.");
        }
    }

    internal static void VerifyGameObjectMatchesSpec(GameObject gameObject, GameObjectEditSpec spec, long pathId)
    {
        if (spec.IsActive.HasValue && gameObject.m_IsActive != spec.IsActive.Value)
        {
            throw new InvalidDataException($"Edited GameObject PathID {pathId} m_IsActive failed read-back verification.");
        }

        if (spec.Layer.HasValue && gameObject.m_Layer != spec.Layer.Value)
        {
            throw new InvalidDataException($"Edited GameObject PathID {pathId} m_Layer failed read-back verification.");
        }

        if (spec.Name != null && !string.Equals(gameObject.m_Name ?? string.Empty, spec.Name, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Edited GameObject PathID {pathId} m_Name failed read-back verification.");
        }
    }

    private static void VerifyEditedTransform(SerializedObjectContext ctx, TransformEditSpec spec)
    {
        var profile = UnityFormatProfile.FromSerializedFile(ctx.SerializedFile);
        using var ms = new ReadOnlyMemoryStream(ctx.FileBytes);
        using var fr = FileReader.OpenPlain("transform_verify.assets", ms);
        fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;

        VerifyEditedTransform(ctx.SerializedFile, ctx.TargetInfo, fr, spec);
    }

    private static void VerifyEditedTransform(SerializedFileStreamObjectContext ctx, TransformEditSpec spec)
    {
        var profile = UnityFormatProfile.FromSerializedFile(ctx.SerializedFile);
        using var fr = ctx.SerializedFile.reader.Clone();
        fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;

        VerifyEditedTransform(ctx.SerializedFile, ctx.TargetInfo, fr, spec);
    }

    private static void VerifyEditedTransform(SerializedFile serializedFile, ObjectInfo targetInfo, FileReader fr, TransformEditSpec spec)
    {
        var profile = UnityFormatProfile.FromSerializedFile(serializedFile);
        if (profile.Platform == BuildTarget.NoTarget && profile.VersionAtLeast(2018, 3))
        {
            var objReader = new ObjectReader(fr, serializedFile, targetInfo);
            objReader.Position = checked(targetInfo.byteStart + profile.GetEditorExtensionPrefixByteSize() + profile.PPtrByteSize);
            Quaternion rot = objReader.ReadQuaternion();
            Vector3 pos = objReader.ReadVector3();
            Vector3 scale = objReader.ReadVector3();

            if (spec.LocalRotation.HasValue)
            {
                var expectedRot = NormalizeRotationIfNonZero(spec.LocalRotation.Value);
                if (!QuaternionBitEqual(rot, expectedRot))
                {
                    throw new InvalidDataException($"Edited Transform PathID {targetInfo.m_PathID} m_LocalRotation failed read-back verification.");
                }
            }
            if (spec.LocalPosition.HasValue && !Vector3BitEqual(pos, spec.LocalPosition.Value))
            {
                throw new InvalidDataException($"Edited Transform PathID {targetInfo.m_PathID} m_LocalPosition failed read-back verification.");
            }
            if (spec.LocalScale.HasValue && !Vector3BitEqual(scale, spec.LocalScale.Value))
            {
                throw new InvalidDataException($"Edited Transform PathID {targetInfo.m_PathID} m_LocalScale failed read-back verification.");
            }
        }
        else
        {
            var objReader = new ObjectReader(fr, serializedFile, targetInfo);
            objReader.Reset();
            Transform parsed = targetInfo.classID == (int)ClassIDType.RectTransform
                ? new RectTransform(objReader)
                : new Transform(objReader);

            VerifyTransformMatchesSpec(parsed, spec, targetInfo.m_PathID);
        }

        VerifyTypeTreeConsumptionIfPresent(serializedFile, targetInfo, fr);
    }

    private static void VerifyEditedGameObject(SerializedObjectContext ctx, GameObjectEditSpec spec)
    {
        var profile = UnityFormatProfile.FromSerializedFile(ctx.SerializedFile);
        using var ms = new ReadOnlyMemoryStream(ctx.FileBytes);
        using var fr = FileReader.OpenPlain("gameobject_verify.assets", ms);
        fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;

        VerifyEditedGameObject(ctx.SerializedFile, ctx.TargetInfo, fr, spec);
    }

    private static void VerifyEditedGameObject(SerializedFileStreamObjectContext ctx, GameObjectEditSpec spec)
    {
        var profile = UnityFormatProfile.FromSerializedFile(ctx.SerializedFile);
        using var fr = ctx.SerializedFile.reader.Clone();
        fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;

        VerifyEditedGameObject(ctx.SerializedFile, ctx.TargetInfo, fr, spec);
    }

    private static void VerifyEditedGameObject(SerializedFile serializedFile, ObjectInfo targetInfo, FileReader fr, GameObjectEditSpec spec)
    {
        var profile = UnityFormatProfile.FromSerializedFile(serializedFile);
        if (profile.Platform == BuildTarget.NoTarget && profile.VersionAtLeast(2018, 3))
        {
            var objReader = new ObjectReader(fr, serializedFile, targetInfo);
            objReader.Position = checked(targetInfo.byteStart + profile.GetEditorExtensionPrefixByteSize());
            int compCount = objReader.ReadInt32();
            objReader.CheckArrayLength(compCount);
            bool hasComponentPair = profile.IsStrippedVersion
                ? profile.Format < SerializedFileFormatVersion.RefactoredClassId
                : profile.HasGameObjectComponentPair;
            int entrySize = hasComponentPair ? 4 + profile.PPtrByteSize : profile.PPtrByteSize;
            objReader.Position = checked(objReader.Position + (long)compCount * entrySize);
            int layer = objReader.ReadInt32();
            if (profile.IsTuanjie)
            {
                _ = objReader.ReadBoolean();
                objReader.AlignStream();
            }
            string name = objReader.ReadAlignedString();
            _ = objReader.ReadUInt16();
            bool isActive = objReader.ReadBoolean();

            if (spec.IsActive.HasValue && isActive != spec.IsActive.Value)
            {
                throw new InvalidDataException($"Edited GameObject PathID {targetInfo.m_PathID} m_IsActive failed read-back verification.");
            }
            if (spec.Layer.HasValue && layer != spec.Layer.Value)
            {
                throw new InvalidDataException($"Edited GameObject PathID {targetInfo.m_PathID} m_Layer failed read-back verification.");
            }
            if (spec.Name != null && !string.Equals(name, spec.Name, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Edited GameObject PathID {targetInfo.m_PathID} m_Name failed read-back verification.");
            }
        }
        else
        {
            var objReader = new ObjectReader(fr, serializedFile, targetInfo);
            objReader.Reset();
            var parsed = new GameObject(objReader);

            VerifyGameObjectMatchesSpec(parsed, spec, targetInfo.m_PathID);
        }

        VerifyTypeTreeConsumptionIfPresent(serializedFile, targetInfo, fr);
    }

    private static void VerifyTypeTreeConsumptionIfPresent(SerializedFile serializedFile, ObjectInfo targetInfo, FileReader fr)
    {
        if (targetInfo.serializedType?.m_Type is not { m_Nodes.Count: > 0 } typeTree)
        {
            return;
        }

        var ttReader = new ObjectReader(fr, serializedFile, targetInfo);
        ttReader.Reset();
        TypeTreeHelper.ReadType(typeTree, ttReader);
        if (ttReader.Position - targetInfo.byteStart != targetInfo.byteSize)
        {
            throw new InvalidDataException(
                $"Edited {(ClassIDType)targetInfo.classID} PathID {targetInfo.m_PathID} TypeTree consumed {ttReader.Position - targetInfo.byteStart} of {targetInfo.byteSize} bytes.");
        }
    }

    private static BundleFile.Node ResolveSerializedEntryNode(BundleFile bundle, string? serializedEntryName)
    {
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            var serializedNodes = bundle.DirectoryNodes.Where(n => UnityFsEditEntries.IsSerializedNode(bundle, n)).ToList();
            if (serializedNodes.Count == 1)
            {
                return serializedNodes[0];
            }

            throw new InvalidDataException(
                $"Bundle contains {serializedNodes.Count} serialized entries; specify an explicit serializedEntryName.");
        }

        return UnityFsEditEntries.SerializedNode(bundle, serializedEntryName.Trim());
    }

    private static AddressablesCatalogUpdateResult? TryUpdateCatalogOrRollback(string outputBundlePath, string? catalogPath)
    {
        if (string.IsNullOrWhiteSpace(catalogPath))
        {
            return null;
        }

        string fullCatalog = Path.GetFullPath(catalogPath.Trim());
        string outputDir = Path.GetDirectoryName(outputBundlePath)
            ?? throw new ArgumentException($"Invalid output bundle path: '{outputBundlePath}'.", nameof(outputBundlePath));
        string outputCatalogPath = Path.Combine(outputDir, Path.GetFileName(fullCatalog));

        try
        {
            return AddressablesCatalogUpdater.UpdateCatalogForBundle(fullCatalog, outputBundlePath, outputCatalogPath);
        }
        catch
        {
            try
            {
                if (File.Exists(outputBundlePath))
                {
                    File.Delete(outputBundlePath);
                }
            }
            catch
            {
            }
            throw;
        }
    }

    private static void ValidateStandalonePaths(ref string sourcePath, ref string outputPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source path is required.", nameof(sourcePath));
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }

        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }
    }

    private static void ValidateBundlePaths(ref string sourcePath, ref string outputPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source bundle path is required.", nameof(sourcePath));
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output bundle path is required.", nameof(outputPath));
        }

        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
    }

    private static void EnsureReadable(int length, int offset, int count, string fieldName)
    {
        if (offset < 0 || count < 0 || offset > length - count)
        {
            throw new InvalidDataException($"Unexpected end of object bytes while reading {fieldName} at offset {offset} (length {length}).");
        }
    }

    private static int ReadInt32(ReadOnlySpan<byte> span, bool isBigEndian) =>
        isBigEndian
            ? BinaryPrimitives.ReadInt32BigEndian(span)
            : BinaryPrimitives.ReadInt32LittleEndian(span);

    private static ushort ReadUInt16(ReadOnlySpan<byte> span, bool isBigEndian) =>
        isBigEndian
            ? BinaryPrimitives.ReadUInt16BigEndian(span)
            : BinaryPrimitives.ReadUInt16LittleEndian(span);

    private static void WriteSingle(Span<byte> span, float value, bool isBigEndian)
    {
        if (isBigEndian)
        {
            BinaryPrimitives.WriteSingleBigEndian(span, value);
        }
        else
        {
            BinaryPrimitives.WriteSingleLittleEndian(span, value);
        }
    }

    private static void WriteInt32(Stream s, int value, bool isBigEndian)
    {
        Span<byte> buf = stackalloc byte[4];
        if (isBigEndian)
        {
            BinaryPrimitives.WriteInt32BigEndian(buf, value);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        }
        s.Write(buf);
    }

    private static void WriteUInt16(Stream s, ushort value, bool isBigEndian)
    {
        Span<byte> buf = stackalloc byte[2];
        if (isBigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
        }
        s.Write(buf);
    }

    private static bool FloatBitEqual(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private static bool Vector3BitEqual(Vector3 a, Vector3 b) =>
        FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y) && FloatBitEqual(a.Z, b.Z);

    private static bool QuaternionBitEqual(Quaternion a, Quaternion b) =>
        FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y) && FloatBitEqual(a.Z, b.Z) && FloatBitEqual(a.W, b.W);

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
}
