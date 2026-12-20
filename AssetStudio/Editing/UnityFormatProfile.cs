#nullable enable
using System;

namespace AssetStudio.Editing;

public enum MaterialKeywordStyle
{
    None = 0,
    StringArray = 1,
    SingleString = 2,
    ValidInvalidArrays = 3
}

public enum MeshChannelSchema
{
    LegacyArrays = 0,
    Channels6_4x = 1,
    Channels8_5xTo2017 = 2,
    Channels14_2018Plus = 3
}

public enum MeshVertexFormatVersion
{
    ChannelFormat_4xTo5x = 0,
    Format2017_To2018 = 1,
    Format2019Plus = 2
}

/// <summary>
/// Zero-allocation resolver for versioned Unity <see cref="SerializedFile"/> container rules
/// and engine-version binary asset layouts across legacy (Unity 1.x-5.x, 2017-2019) and modern
/// (Unity 2020-7000, Tuanjie) builds.
/// </summary>
public readonly record struct UnityFormatProfile
{
    public SerializedFileFormatVersion Format { get; }
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public int Revision { get; }
    public BuildTarget Platform { get; }
    public bool IsBigEndian { get; }
    public bool IsTuanjie { get; }

    public UnityFormatProfile(
        SerializedFileFormatVersion format,
        int[]? engineVersion,
        BuildTarget platform,
        bool isBigEndian,
        bool isTuanjie = false)
        : this(
            format,
            engineVersion is { Length: > 0 } ? engineVersion[0] : 0,
            engineVersion is { Length: > 1 } ? engineVersion[1] : 0,
            engineVersion is { Length: > 2 } ? engineVersion[2] : 0,
            engineVersion is { Length: > 3 } ? engineVersion[3] : 0,
            platform,
            isBigEndian,
            isTuanjie)
    {
    }

    public UnityFormatProfile(
        SerializedFileFormatVersion format,
        int major,
        int minor,
        int patch,
        int revision,
        BuildTarget platform,
        bool isBigEndian,
        bool isTuanjie = false)
    {
        Format = format;
        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        Platform = platform;
        IsBigEndian = isBigEndian;
        IsTuanjie = isTuanjie;
    }

    public static UnityFormatProfile FromSerializedFile(SerializedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new UnityFormatProfile(
            file.header.m_Version,
            file.EffectiveVersion,
            file.m_TargetPlatform,
            file.IsBigEndian,
            file.IsTuanjie);
    }

    public static UnityFormatProfile FromObjectReader(ObjectReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new UnityFormatProfile(
            reader.m_Version,
            reader.version,
            reader.platform,
            reader.Endian == EndianType.BigEndian,
            reader.IsTuanjie);
    }

    public static bool VersionAtLeast(int[]? version, int major, int minor = 0, int patch = 0)
    {
        int v0 = version is { Length: > 0 } ? version[0] : 0;
        int v1 = version is { Length: > 1 } ? version[1] : 0;
        int v2 = version is { Length: > 2 } ? version[2] : 0;
        if (v0 != major) return v0 > major;
        if (v1 != minor) return v1 > minor;
        return v2 >= patch;
    }

    public static bool VersionLessThan(int[]? version, int major, int minor = 0, int patch = 0)
        => !VersionAtLeast(version, major, minor, patch);

    public bool VersionAtLeast(int major, int minor = 0, int patch = 0)
    {
        if (Major != major) return Major > major;
        if (Minor != minor) return Minor > minor;
        return Patch >= patch;
    }

    public bool VersionLessThan(int major, int minor = 0, int patch = 0)
        => !VersionAtLeast(major, minor, patch);

    public bool IsStrippedVersion => Major == 0 && Minor == 0 && Patch == 0;

    public int HeaderSize => Format switch
    {
        < SerializedFileFormatVersion.Unknown_9 => 16,
        < SerializedFileFormatVersion.LargeFilesSupport => 20,
        _ => 48
    };

    public bool MetadataAtEnd => Format < SerializedFileFormatVersion.Unknown_9;

    public bool Uses64BitHeaderSizes => Format >= SerializedFileFormatVersion.LargeFilesSupport;

    public bool Uses64BitObjectOffsets => Format >= SerializedFileFormatVersion.LargeFilesSupport;

    public int ObjectOffsetFieldSize => Uses64BitObjectOffsets ? 8 : 4;

    public int FileSizeHeaderOffset => Uses64BitHeaderSizes ? 24 : 4;

    public long MaxRepresentableFileSize => Uses64BitHeaderSizes ? long.MaxValue : uint.MaxValue;

    public long MaxRepresentableObjectOffset => Uses64BitObjectOffsets ? long.MaxValue : uint.MaxValue;

    public int ObjectDataAlignment => Format switch
    {
        >= SerializedFileFormatVersion.LargeFilesSupport => 8,
        >= SerializedFileFormatVersion.Unknown_9 => 4,
        _ => 1
    };

    public bool ObjectInfoAlignsPathId => Format >= SerializedFileFormatVersion.Unknown_14;

    public bool Uses64BitPathId(bool bigIdEnabled)
        => Format >= SerializedFileFormatVersion.Unknown_14
            || (Format >= SerializedFileFormatVersion.Unknown_7 && bigIdEnabled);

    public bool HasUnityVersion => Format >= SerializedFileFormatVersion.Unknown_7;

    public bool HasTargetPlatform => Format >= SerializedFileFormatVersion.Unknown_8;

    public bool HasBigIdEnabledField => Format is >= SerializedFileFormatVersion.Unknown_7 and < SerializedFileFormatVersion.Unknown_14;

    public bool HasTypeTreeFlag => Format >= SerializedFileFormatVersion.HasTypeTreeHashes;

    public bool HasTypeTreeHashes => Format >= SerializedFileFormatVersion.HasTypeTreeHashes;

    public bool HasStrippedTypeFlag => Format >= SerializedFileFormatVersion.RefactoredClassId;

    public bool HasTypeScriptIndex => Format >= SerializedFileFormatVersion.RefactorTypeData;

    public bool HasObjectClassIdField => Format < SerializedFileFormatVersion.RefactoredClassId;

    public bool HasObjectScriptIndex => Format is >= SerializedFileFormatVersion.HasScriptTypeIndex and < SerializedFileFormatVersion.RefactorTypeData;

    public bool HasObjectIsDestroyed => Format < SerializedFileFormatVersion.HasScriptTypeIndex;

    public bool HasObjectStrippedFlag => Format is SerializedFileFormatVersion.SupportsStrippedObject or SerializedFileFormatVersion.RefactoredClassId;

    public bool UsesTypeTreeBlob => Format == SerializedFileFormatVersion.Unknown_10 || Format >= SerializedFileFormatVersion.Unknown_12;

    public int TypeTreeNodeByteSize => Format >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags ? 32 : 24;

    public bool UsesTthmTypeTreeBlock => Format is
        SerializedFileFormatVersion.ExtractableTypeTree
        or SerializedFileFormatVersion.SharedTypeTreesFormat26
        or SerializedFileFormatVersion.SharedTypeTrees;

    public bool UsesSharedTypeTrees => Format is
        SerializedFileFormatVersion.SharedTypeTreesFormat26
        or SerializedFileFormatVersion.SharedTypeTrees;

    public bool HasScriptTypes => Format >= SerializedFileFormatVersion.HasScriptTypeIndex;

    public bool HasRefTypes => Format >= SerializedFileFormatVersion.SupportsRefObject;

    public bool HasTypeDependencies => Format >= SerializedFileFormatVersion.StoresTypeDependencies;

    public bool HasUserInformation => Format >= SerializedFileFormatVersion.Unknown_5;

    public bool HasPPtr64BitPathId => Format >= SerializedFileFormatVersion.Unknown_14;

    public int PPtrByteSize => HasPPtr64BitPathId ? 12 : 8;

    public int GetEditorExtensionPrefixByteSize()
    {
        if (Platform != BuildTarget.NoTarget)
        {
            return 0;
        }

        int pptrCount = VersionAtLeast(2018, 3) ? 3 : 2;
        return 4 + (pptrCount * PPtrByteSize);
    }

    public bool HasTextAssetPathName => Major > 0
        ? Major < 2017
        : Format < SerializedFileFormatVersion.RefactorShareableTypeTreeData;

    public bool HasTextureMipCount => VersionAtLeast(5, 2);

    public bool HasTextureStreamData => VersionAtLeast(5, 3);

    public bool HasTextureWrapUVW => Major >= 2017;

    public bool HasTextureMipsStripped => Major >= 2020;

    public bool HasTextureIsReadable => VersionAtLeast(2, 6);

    public bool HasTextureIsPreProcessed => Major >= 2020;

    public bool HasTextureReadAllowed => Major >= 3 && VersionLessThan(5, 5);

    public bool HasTextureStreamingMipmaps => VersionAtLeast(2018, 2);

    public bool HasTextureLightmapFormat => Major >= 3;

    public bool HasTextureColorSpace => VersionAtLeast(3, 5);

    public bool HasTexturePlatformBlob => VersionAtLeast(2020, 2);

    public bool HasTextureIgnoreMasterTextureLimit => VersionAtLeast(2019, 3) && VersionLessThan(2022, 2);

    public bool HasTextureMipmapLimitGroup => VersionAtLeast(2022, 2);

    public bool HasStreamingInfo64BitOffset => Major >= 2020;

    public long MaxStreamingInfoOffset => HasStreamingInfo64BitOffset ? long.MaxValue : uint.MaxValue;

    public bool HasAudioClipV5 => Major >= 5;

    public bool HasAudioClipStreamField => VersionAtLeast(3, 2) && Major < 5;

    public bool HasGameObjectComponentPair => VersionLessThan(5, 5);

    /// <summary>
    /// Resolves Material keyword binary serialization style, aligned with <see cref="Material"/> binary reading:
    /// None (&lt; 4.1), StringArray (4.1..4.7), SingleString (5.0..2021.2), ValidInvalidArrays (&gt;= 2021.3).
    /// </summary>
    public MaterialKeywordStyle MaterialKeywordStyle
    {
        get
        {
            if (VersionAtLeast(2021, 3)) return global::AssetStudio.Editing.MaterialKeywordStyle.ValidInvalidArrays;
            if (Major >= 5) return global::AssetStudio.Editing.MaterialKeywordStyle.SingleString;
            if (VersionAtLeast(4, 1)) return global::AssetStudio.Editing.MaterialKeywordStyle.StringArray;
            return global::AssetStudio.Editing.MaterialKeywordStyle.None;
        }
    }

    public bool HasMaterialCustomRenderQueue => VersionAtLeast(4, 3);

    public bool HasMaterialLightmapFlags => Major >= 5;

    public bool HasMaterialStringTagMap => VersionAtLeast(5, 1);

    public bool HasMaterialInstancingAndDisabledPasses => VersionAtLeast(5, 6);

    public bool HasMaterialDoubleSidedGI => Major >= 2017;

    public bool HasMaterialBuildTextureStacks => Major >= 2020;

    public bool HasMaterialInts => Major >= 2021;

    public bool HasAnimationClipV5LegacyFlag => Major >= 5;

    public bool HasAnimationClipV4AnimationType => Major == 4;

    public bool HasAnimationClipUseHighQualityCurve => VersionAtLeast(4, 3);

    public bool HasAnimationClipEulerCurves => VersionAtLeast(5, 3);

    public bool HasAnimationClipPPtrCurves => VersionAtLeast(4, 3);

    public bool HasAnimationClipClipBindingConstant => VersionAtLeast(4, 3);

    public bool HasAnimationClipGenericBindingInt32TypeId => VersionAtLeast(5, 6);

    public bool HasAnimationClipWeightedMode => Major >= 2018;

    public bool HasAnimationClipCurveRotationOrder => VersionAtLeast(5, 3);

    public bool HasAnimationClipBounds => VersionAtLeast(3, 4);

    public bool HasAnimationClipMuscleClip => Major >= 4;

    public bool HasAnimationClipGenericRootTransform => VersionAtLeast(2018, 3);

    public bool HasAnimationClipCurveFlags => VersionAtLeast(2022, 2);

    public bool HasMeshVertexData => VersionAtLeast(3, 5);

    public bool HasMeshStreams => VersionAtLeast(3, 5) && Major < 5;

    public bool HasMeshCurrentChannels => VersionAtLeast(3, 5) && Major < 2018;

    public bool HasMeshSubMeshBaseVertex => VersionAtLeast(2017, 3);

    public bool HasMeshSubMeshTriangleCount => Major > 0 && Major < 4;

    public bool HasMeshBlendShapes => VersionAtLeast(4, 1);

    public bool HasMeshBlendShapesV43 => VersionAtLeast(4, 3);

    public bool HasMeshBindPoseHashes => VersionAtLeast(4, 3);

    public bool HasMeshBonesAabb => Major >= 2019;

    public bool HasMeshStreamCompression => Major == 4;

    public bool HasMeshIndexFormat => VersionAtLeast(2017, 3);

    public bool HasMeshTopLevelSkin => VersionLessThan(2018, 2);

    public bool HasMeshBakedCollision => Major >= 5;

    public bool HasMeshMetrics => VersionAtLeast(2018, 2);

    public bool HasMeshStreamData => VersionAtLeast(2018, 3);

    public MeshChannelSchema MeshChannelSchema
    {
        get
        {
            if (VersionLessThan(3, 5)) return global::AssetStudio.Editing.MeshChannelSchema.LegacyArrays;
            if (Major < 5) return global::AssetStudio.Editing.MeshChannelSchema.Channels6_4x;
            if (Major < 2018) return global::AssetStudio.Editing.MeshChannelSchema.Channels8_5xTo2017;
            return global::AssetStudio.Editing.MeshChannelSchema.Channels14_2018Plus;
        }
    }

    public MeshVertexFormatVersion MeshVertexFormatVersion
    {
        get
        {
            if (Major < 2017) return global::AssetStudio.Editing.MeshVertexFormatVersion.ChannelFormat_4xTo5x;
            if (Major < 2019) return global::AssetStudio.Editing.MeshVertexFormatVersion.Format2017_To2018;
            return global::AssetStudio.Editing.MeshVertexFormatVersion.Format2019Plus;
        }
    }
}
