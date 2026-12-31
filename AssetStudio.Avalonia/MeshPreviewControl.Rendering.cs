using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Avalonia;
using Avalonia.OpenGL;
using AssetStudio.Avalonia.Services;
using OpenTK.Mathematics;
using OpenTK.Graphics.OpenGL;
using SkiaSharp;

namespace AssetStudio.Avalonia
{
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Vector4 = OpenTK.Mathematics.Vector4;

    public sealed class MaterialPbrTexturePayload
    {
        public MaterialPbrTexturePayload(int width, int height, byte[] rgbaBytes)
        {
            Width = width;
            Height = height;
            RgbaBytes = rgbaBytes;
        }

        public int Width { get; }
        public int Height { get; }
        public byte[] RgbaBytes { get; }

        public static MaterialPbrTexturePayload? FromSkBitmap(SKBitmap? bitmap)
        {
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return null;
            }

            var rgba = new byte[checked(bitmap.Width * bitmap.Height * 4)];
            bitmap.CopyBgraPixelsTo(rgba);
            MeshPreviewControl.SwapBgraRgbaInPlace(rgba);

            return new MaterialPbrTexturePayload(bitmap.Width, bitmap.Height, rgba);
        }
    }

    public sealed class MaterialPbrPreviewPayload
    {
        public MaterialPbrPreviewPayload(
            MaterialPbrSurface surface,
            MaterialPbrTexturePayload? baseColor = null,
            MaterialPbrTexturePayload? normal = null,
            MaterialPbrTexturePayload? maskOrMetallicRoughness = null,
            MaterialPbrTexturePayload? occlusion = null,
            MaterialPbrTexturePayload? emission = null,
            string materialSourceFileName = "",
            long materialPathId = 0)
        {
            Surface = surface ?? throw new ArgumentNullException(nameof(surface));
            BaseColor = baseColor;
            Normal = normal;
            MaskOrMetallicRoughness = maskOrMetallicRoughness;
            Occlusion = occlusion;
            Emission = emission;
            MaterialSourceFileName = materialSourceFileName ?? string.Empty;
            MaterialPathId = materialPathId;
        }

        public MaterialPbrSurface Surface { get; }
        public MaterialPbrTexturePayload? BaseColor { get; }
        public MaterialPbrTexturePayload? Normal { get; }
        public MaterialPbrTexturePayload? MaskOrMetallicRoughness { get; }
        public MaterialPbrTexturePayload? Occlusion { get; }
        public MaterialPbrTexturePayload? Emission { get; }
        public MaterialPbrTexturePayload? DetailAlbedo { get; init; }
        public MaterialPbrTexturePayload? DetailNormal { get; init; }
        public MaterialPbrTexturePayload? Height { get; init; }
        public MaterialPbrTexturePayload[] HdrpMaps { get; init; } = [];
        public Scene3DHdrpDiffusionProfile? DiffusionProfile { get; init; }
        public string MaterialSourceFileName { get; }
        public string MaterialAssetId { get; init; } = string.Empty;
        public long MaterialPathId { get; }
    }

    public partial class MeshPreviewControl
    {
        public static readonly StyledProperty<bool> IsMaterialShaderPreviewProperty =
            AvaloniaProperty.Register<MeshPreviewControl, bool>(nameof(IsMaterialShaderPreview));

        public static readonly StyledProperty<ShaderPreviewFrame?> MaterialShaderFrameProperty =
            AvaloniaProperty.Register<MeshPreviewControl, ShaderPreviewFrame?>(nameof(MaterialShaderFrame));

        private ShaderPreviewFrame? uploadedMaterialShaderFrame;
        private int materialShaderTexture, materialShaderFramebuffer;
        private bool pendingDeleteMaterialShaderFrame;
        private bool[]? previewTextureHasAlpha;

        // Unified material PBR live preview cache & skinned Avatar/AnimationClip PBR state
        private MaterialPbrPreviewPayload? originalMaterialPbrPayload;
        private MaterialPbrTexturePayload? cachedLivePbrBaseSource;
        private MaterialLiveTexturePayload? cachedLivePbrBaseConverted;
        private MaterialPbrTexturePayload? cachedLivePbrNormalSource;
        private MaterialLiveTexturePayload? cachedLivePbrNormalConverted;
        private MaterialPbrTexturePayload? cachedLivePbrMaskSource;
        private MaterialLiveTexturePayload? cachedLivePbrMaskConverted;
        private MaterialPbrTexturePayload? cachedLivePbrEmissionSource;
        private MaterialLiveTexturePayload? cachedLivePbrEmissionConverted;
        private MaterialPbrTexturePayload? cachedLivePbrDetailAlbedoSource;
        private MaterialLiveTexturePayload? cachedLivePbrDetailAlbedoConverted;
        private MaterialPbrTexturePayload? cachedLivePbrDetailNormalSource;
        private MaterialLiveTexturePayload? cachedLivePbrDetailNormalConverted;
        private MaterialPbrTexturePayload? cachedLivePbrHeightSource;
        private MaterialLiveTexturePayload? cachedLivePbrHeightConverted;

        private Scene3DResolvedSurface[]? skinnedSubMeshSurfaces;
        private int[]? skinnedNormalTexIds;
        private int[]? skinnedMaskTexIds;
        private int[]? skinnedEmissionTexIds;
        private int[]? skinnedDetailAlbedoTexIds;
        private int[]? skinnedDetailNormalTexIds;
        private int[]? skinnedHeightTexIds;
        private List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? pendingSkinnedSecondaryMaps;
        private List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? cachedSkinnedSecondaryMaps;
        private List<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>? pendingSkinnedExtendedMaps;
        private List<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>? cachedSkinnedExtendedMaps;
        private bool hasPendingSkinnedSecondaryMaps;
        private bool pendingClearSkinnedPbrTextures;
        private bool hasPendingSkinnedExtendedMaps;
        private bool pendingClearSkinnedExtendedTextures;
        private bool pendingReapplySkinnedBaseSamplers;
        private bool[]? skinnedBaseTexHasMipmaps;

        public bool IsMaterialPbrModeActive => isUnifiedAssetPreviewMode;

        public MaterialPbrPreviewPayload? GetOriginalMaterialPbrPayload() => originalMaterialPbrPayload;

        internal static void SwapBgraRgbaInPlace(byte[] pixels)
        {
            int i = 0;
            if (Vector256.IsHardwareAccelerated && pixels.Length >= 32)
            {
                var mask256 = Vector256.Create(
                    (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                    18, 17, 16, 19, 22, 21, 20, 23, 26, 25, 24, 27, 30, 29, 28, 31);
                ref byte dataRef = ref MemoryMarshal.GetArrayDataReference(pixels);
                int simdLimit = pixels.Length - 32;
                while (i <= simdLimit)
                {
                    Vector256.Shuffle(Vector256.LoadUnsafe(ref dataRef, (nuint)i), mask256)
                        .StoreUnsafe(ref dataRef, (nuint)i);
                    i += 32;
                }
            }
            if (Vector128.IsHardwareAccelerated && i <= pixels.Length - 16)
            {
                var mask128 = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                ref byte dataRef = ref MemoryMarshal.GetArrayDataReference(pixels);
                int simdLimit = pixels.Length - 16;
                while (i <= simdLimit)
                {
                    Vector128.Shuffle(Vector128.LoadUnsafe(ref dataRef, (nuint)i), mask128)
                        .StoreUnsafe(ref dataRef, (nuint)i);
                    i += 16;
                }
            }
            for (; i + 3 < pixels.Length; i += 4)
            {
                (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            }
        }

        internal static bool HasTransparentPixels(byte[]? rgbaBytes)
        {
            if (rgbaBytes == null || rgbaBytes.Length < 4)
            {
                return false;
            }

            int p = 0;
            int length = rgbaBytes.Length;
            if (Vector256.IsHardwareAccelerated && length >= 32)
            {
                var threshold256 = Vector256.Create((byte)250);
                var alphaMask256 = Vector256.Create(
                    (byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255,
                    0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
                ref byte dataRef = ref MemoryMarshal.GetArrayDataReference(rgbaBytes);
                int simdLimit = length - 32;
                while (p <= simdLimit)
                {
                    var vec = Vector256.LoadUnsafe(ref dataRef, (nuint)p);
                    if (Vector256.ExtractMostSignificantBits(Vector256.LessThan(vec, threshold256) & alphaMask256) != 0u)
                    {
                        return true;
                    }
                    p += 32;
                }
            }
            if (Vector128.IsHardwareAccelerated && p <= length - 16)
            {
                var threshold128 = Vector128.Create((byte)250);
                var alphaMask128 = Vector128.Create((byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
                ref byte dataRef = ref MemoryMarshal.GetArrayDataReference(rgbaBytes);
                int simdLimit = length - 16;
                while (p <= simdLimit)
                {
                    var vec = Vector128.LoadUnsafe(ref dataRef, (nuint)p);
                    if (Vector128.ExtractMostSignificantBits(Vector128.LessThan(vec, threshold128) & alphaMask128) != 0u)
                    {
                        return true;
                    }
                    p += 16;
                }
            }

            for (p += 3; p < length; p += 4)
            {
                if (rgbaBytes[p] < 250)
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsSubMeshTransparent(
            int subMeshIndex,
            int[]? subMeshTextureMap,
            bool[]? textureHasAlpha,
            Vector4 tint)
        {
            if (tint.W < 0.99f)
            {
                return true;
            }

            if (textureHasAlpha == null || textureHasAlpha.Length == 0 || subMeshIndex < 0)
            {
                return false;
            }

            if (subMeshTextureMap != null)
            {
                if (subMeshIndex >= subMeshTextureMap.Length)
                {
                    return false;
                }

                int mappedIndex = subMeshTextureMap[subMeshIndex];
                return mappedIndex >= 0 && mappedIndex < textureHasAlpha.Length && textureHasAlpha[mappedIndex];
            }

            int directIndex = subMeshIndex < textureHasAlpha.Length ? subMeshIndex : 0;
            return textureHasAlpha[directIndex];
        }

        internal static void PartitionSubMeshDrawOrder(
            int subMeshCount,
            Func<int, bool> isTransparentSubMesh,
            out List<int> opaqueSubMeshes,
            out List<int> transparentSubMeshes)
        {
            opaqueSubMeshes = new List<int>(Math.Max(0, subMeshCount));
            transparentSubMeshes = new List<int>();
            for (int i = 0; i < subMeshCount; i++)
            {
                if (isTransparentSubMesh(i))
                {
                    transparentSubMeshes.Add(i);
                }
                else
                {
                    opaqueSubMeshes.Add(i);
                }
            }
        }

        public bool IsMaterialShaderPreview
        {
            get => GetValue(IsMaterialShaderPreviewProperty);
            set => SetValue(IsMaterialShaderPreviewProperty, value);
        }

        public ShaderPreviewFrame? MaterialShaderFrame
        {
            get => GetValue(MaterialShaderFrameProperty);
            set => SetValue(MaterialShaderFrameProperty, value);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == IsMaterialShaderPreviewProperty)
            {
                if (IsMaterialShaderPreview)
                {
                    pendingDeleteMaterialShaderFrame = false;
                    ClearScene3DMode();
                    ++meshLoadCounter;
                    ClearAvatarPreviewState();
                    ClearMeshPreviewSource();
                    SetInitialPreviewFrame(Matrix4.Identity, Matrix4.Identity);
                }
                else
                {
                    StopAnimation();
                    uploadedMaterialShaderFrame = null;
                    pendingDeleteMaterialShaderFrame = true;
                    originalMaterialPbrPayload = null;
                    ClearCachedSingleLivePbrTextures();
                }
                InvalidatePreviewCamera();
            }
            else if (change.Property == MaterialShaderFrameProperty)
            {
                RequestNextFrameRendering();
            }
        }

        public void SetMaterialOverrides(IReadOnlyList<Vector4>? materialTints)
        {
            materialTintOverrides = materialTints == null || materialTints.Count == 0
                ? null
                : materialTints.ToArray();
            RequestNextFrameRendering();
        }

        public void ApplyMeshTextures(List<byte[]?>? subMeshTextures, List<int>? subMeshTexWidths, List<int>? subMeshTexHeights)
        {
            ApplyMeshTextures(null, subMeshTextures, subMeshTexWidths, subMeshTexHeights, null);
        }

        public void ApplyMeshTextures(List<byte[]?>? subMeshTextures, List<int>? subMeshTexWidths, List<int>? subMeshTexHeights, int[]? subMeshToTextureIndex)
        {
            ApplyMeshTextures(null, subMeshTextures, subMeshTexWidths, subMeshTexHeights, subMeshToTextureIndex);
        }

        public void ApplyMeshTextures(Mesh? expectedMesh, List<byte[]?>? subMeshTextures, List<int>? subMeshTexWidths, List<int>? subMeshTexHeights)
        {
            ApplyMeshTextures(expectedMesh, subMeshTextures, subMeshTexWidths, subMeshTexHeights, null);
        }

        public void ApplyMeshTextures(Mesh? expectedMesh, List<byte[]?>? subMeshTextures, List<int>? subMeshTexWidths, List<int>? subMeshTexHeights, int[]? subMeshToTextureIndex)
        {
            if (subMeshTextures == null || !subMeshTextures.Any(t => t != null))
            {
                return;
            }

            if (expectedMesh != null
                && !ReferenceEquals(meshPreviewSource, expectedMesh)
                && !(avatarCompositeParts?.Any(p => ReferenceEquals(p.Mesh, expectedMesh)) ?? false))
            {
                return;
            }

            if (meshGroupPreviewSources != null && meshGroupPreviewSources.Count > 0 && expectedMesh == null)
            {
                meshGroupPreviewSourceSubMeshTextures = subMeshTextures;
                meshGroupPreviewSourceSubMeshTexWidths = subMeshTexWidths;
                meshGroupPreviewSourceSubMeshTexHeights = subMeshTexHeights;
                meshGroupPreviewSourceSubMeshTextureMap = subMeshToTextureIndex;
            }
            else
            {
                meshPreviewSourceSubMeshTextures = subMeshTextures;
                meshPreviewSourceSubMeshTexWidths = subMeshTexWidths;
                meshPreviewSourceSubMeshTexHeights = subMeshTexHeights;
                meshPreviewSourceSubMeshTextureMap = subMeshToTextureIndex;
            }

            keepExistingTextures = true;
            normalRebindForcedKeepTextures = false;
            previewMaterialMode = true;

            lock (textureLock)
            {
                pendingSubMeshTextures = subMeshTextures;
                pendingSubMeshTexWidths = subMeshTexWidths;
                pendingSubMeshTexHeights = subMeshTexHeights;
                pendingSubMeshTextureMap = subMeshToTextureIndex;
                hasPendingSubMeshTextures = true;
            }

            RequestNextFrameRendering();
        }

        public void ApplySkinnedMeshPbrMetadata(
            Mesh? expectedMesh,
            IReadOnlyList<Scene3DResolvedSurface>? subMeshSurfaces,
            IReadOnlyList<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? secondaryMaps = null)
        {
            if (expectedMesh != null
                && !ReferenceEquals(meshPreviewSource, expectedMesh)
                && !ReferenceEquals(avatarReferenceMeshSource, expectedMesh)
                && !(avatarCompositeParts?.Any(p => ReferenceEquals(p.Mesh, expectedMesh)) ?? false))
            {
                return;
            }

            skinnedSubMeshSurfaces = subMeshSurfaces != null && subMeshSurfaces.Count > 0
                ? subMeshSurfaces.ToArray()
                : null;

            if (skinnedSubMeshSurfaces != null)
            {
                keepExistingTextures = true;
                normalRebindForcedKeepTextures = false;
                previewMaterialMode = true;
                pendingReapplySkinnedBaseSamplers = true;
            }

            List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? mapCopy =
                secondaryMaps != null && secondaryMaps.Count > 0
                    ? new List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>(secondaryMaps)
                    : null;

            cachedSkinnedSecondaryMaps = mapCopy;

            lock (textureLock)
            {
                if (mapCopy != null)
                {
                    pendingSkinnedSecondaryMaps = mapCopy;
                    hasPendingSkinnedSecondaryMaps = true;
                    pendingClearSkinnedPbrTextures = false;
                }
                else
                {
                    pendingSkinnedSecondaryMaps = null;
                    hasPendingSkinnedSecondaryMaps = false;
                    pendingClearSkinnedPbrTextures = true;
                }
            }

            RequestNextFrameRendering();
        }

        public void ApplySkinnedMeshExtendedMaps(
            Mesh? expectedMesh,
            IReadOnlyList<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>? extendedMaps)
        {
            if (expectedMesh != null
                && !ReferenceEquals(meshPreviewSource, expectedMesh)
                && !ReferenceEquals(avatarReferenceMeshSource, expectedMesh)
                && !(avatarCompositeParts?.Any(p => ReferenceEquals(p.Mesh, expectedMesh)) ?? false))
            {
                return;
            }

            List<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>? mapCopy =
                extendedMaps != null && extendedMaps.Count > 0
                    ? new List<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>(extendedMaps)
                    : null;

            cachedSkinnedExtendedMaps = mapCopy;

            lock (textureLock)
            {
                if (mapCopy != null)
                {
                    pendingSkinnedExtendedMaps = mapCopy;
                    hasPendingSkinnedExtendedMaps = true;
                    pendingClearSkinnedExtendedTextures = false;
                }
                else
                {
                    pendingSkinnedExtendedMaps = null;
                    hasPendingSkinnedExtendedMaps = false;
                    pendingClearSkinnedExtendedTextures = true;
                }
            }

            RequestNextFrameRendering();
        }

        public void SetMaterialTexture(SKBitmap image)
        {
            ClearScene3DMode();
            ++meshLoadCounter;
            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            materialTintOverrides = null;

            lock (textureLock)
            {
                pendingTextureWidth = image.Width;
                pendingTextureHeight = image.Height;
                pendingTextureData = new byte[checked(image.Width * image.Height * 4)];
                image.CopyBgraPixelsTo(pendingTextureData);
                pendingTextureIsBgra = true;
                hasPendingTexture = true;
            }

            GenerateSphere(32, 32);
            previewMaterialMode = true;

            vao = 0;
            RequestNextFrameRendering();
        }

        private static MaterialPbrSurface CloneSurfaceWithMaskOverride(
            MaterialPbrSurface source,
            MaskMapPackingKind maskPacking,
            string slotPropertyName,
            PackedChannelMapKind? packedKind)
        {
            ReconstructedMaterial? updatedRecon = null;
            if (source.Reconstructed != null)
            {
                var updatedBindings = new Dictionary<string, MaterialTextureBinding>(source.Reconstructed.TextureBindings, StringComparer.OrdinalIgnoreCase);
                string targetSlot = packedKind == PackedChannelMapKind.UrpOcclusionGreen ? "Occlusion" : "MetallicRoughness";
                if (updatedBindings.TryGetValue("MetallicRoughness", out var existingMr))
                {
                    PackedChannelLayout? nextLayout = packedKind.HasValue
                        ? (existingMr.PackedLayout != null
                            ? existingMr.PackedLayout with { Kind = packedKind.Value, SlotPropertyName = slotPropertyName }
                            : new PackedChannelLayout(packedKind.Value, slotPropertyName, source.Reconstructed.Pipeline, source.Reconstructed.UnityVersionLabel, existingMr.TextureFormat, Array.Empty<PackedChannelBinding>(), true, "Combined mask and occlusion"))
                        : null;
                    updatedBindings["MetallicRoughness"] = existingMr with
                    {
                        PropertyName = slotPropertyName,
                        PackedLayout = nextLayout
                    };
                }
                else if (packedKind == PackedChannelMapKind.UrpOcclusionGreen
                    && updatedBindings.TryGetValue("Occlusion", out var existingOcc))
                {
                    PackedChannelLayout nextLayout = existingOcc.PackedLayout != null
                        ? existingOcc.PackedLayout with { Kind = PackedChannelMapKind.UrpOcclusionGreen, SlotPropertyName = slotPropertyName }
                        : new PackedChannelLayout(PackedChannelMapKind.UrpOcclusionGreen, slotPropertyName, source.Reconstructed.Pipeline, source.Reconstructed.UnityVersionLabel, existingOcc.TextureFormat, Array.Empty<PackedChannelBinding>(), true, "Occlusion map");
                    updatedBindings[targetSlot] = existingOcc with
                    {
                        PropertyName = slotPropertyName,
                        PackedLayout = nextLayout
                    };
                }
                else if (updatedBindings.TryGetValue("MaskMap", out var existingMask))
                {
                    PackedChannelLayout? nextLayout = packedKind.HasValue
                        ? (existingMask.PackedLayout != null
                            ? existingMask.PackedLayout with { Kind = packedKind.Value, SlotPropertyName = slotPropertyName }
                            : new PackedChannelLayout(packedKind.Value, slotPropertyName, source.Reconstructed.Pipeline, source.Reconstructed.UnityVersionLabel, existingMask.TextureFormat, Array.Empty<PackedChannelBinding>(), true, "Combined mask and occlusion"))
                        : null;
                    updatedBindings["MaskMap"] = existingMask with
                    {
                        PropertyName = slotPropertyName,
                        PackedLayout = nextLayout
                    };
                }

                updatedRecon = source.Reconstructed with
                {
                    MaskPacking = maskPacking,
                    TextureBindings = updatedBindings
                };
            }

            var prevSlot = source.MetallicRoughnessOrMaskSlot ?? source.OcclusionSlot;
            var nextSlot = new MaterialPbrTextureSlot
            {
                PropertyName = slotPropertyName,
                Scale = prevSlot?.Scale ?? System.Numerics.Vector2.One,
                Offset = prevSlot?.Offset ?? System.Numerics.Vector2.Zero,
                Packing = maskPacking,
                IsInvertedSmoothness = packedKind == PackedChannelMapKind.OrmMap || (prevSlot?.IsInvertedSmoothness ?? false),
                HasAssignedTexture = true,
                TextureName = prevSlot?.TextureName
            };

            return new MaterialPbrSurface
            {
                Reconstructed = updatedRecon,
                HdrpLit = source.HdrpLit,
                MaterialName = source.MaterialName,
                ShaderName = source.ShaderName,
                ShaderFamily = source.ShaderFamily,
                SubFamily = source.SubFamily,
                SubFamilyLabel = source.SubFamilyLabel,
                Workflow = source.Workflow,
                AlphaMode = source.AlphaMode,
                IsUnlit = source.IsUnlit,
                IsDoubleSided = source.IsDoubleSided,
                IsFromShaderDefaults = source.IsFromShaderDefaults,
                CanRenderVisualPreview = source.CanRenderVisualPreview,
                VisualPreviewUnavailableReason = source.VisualPreviewUnavailableReason,
                BaseColor = source.BaseColor,
                BaseColorScale = source.BaseColorScale,
                BaseColorOffset = source.BaseColorOffset,
                Metallic = source.Metallic,
                Roughness = source.Roughness,
                Smoothness = source.Smoothness,
                MetallicRemapMin = source.MetallicRemapMin,
                MetallicRemapMax = source.MetallicRemapMax,
                SmoothnessRemapMin = source.SmoothnessRemapMin,
                SmoothnessRemapMax = source.SmoothnessRemapMax,
                AoRemapMin = source.AoRemapMin,
                AoRemapMax = source.AoRemapMax,
                NormalScale = source.NormalScale,
                OcclusionStrength = source.OcclusionStrength,
                EmissionColor = source.EmissionColor,
                AlphaCutoff = source.AlphaCutoff,
                ClearCoat = source.ClearCoat,
                ClearCoatRoughness = source.ClearCoatRoughness,
                SpecularColor = source.SpecularColor,
                Transmission = source.Transmission,
                Ior = source.Ior,
                MaskPacking = maskPacking,
                BaseColorSlot = source.BaseColorSlot,
                NormalSlot = source.NormalSlot,
                MetallicRoughnessOrMaskSlot = nextSlot,
                OcclusionSlot = source.OcclusionSlot,
                EmissionSlot = source.EmissionSlot,
                SpecularSlot = source.SpecularSlot,
                PreservedVisualChannels = source.PreservedVisualChannels,
                ApproximatedFeatures = source.ApproximatedFeatures,
                UnsupportedFeatures = source.UnsupportedFeatures,
                UnmappedTextureSlots = source.UnmappedTextureSlots,
                Composite = source.Composite
            };
        }

        private static MaterialPbrTexturePayload? CombineMaskAndOcclusion(
            MaterialPbrSurface surface,
            MaterialPbrTexturePayload? mask,
            MaterialPbrTexturePayload? occlusion,
            out MaterialPbrSurface effectiveSurface)
        {
            effectiveSurface = surface;
            if (mask == null || mask.Width <= 0 || mask.Height <= 0 || mask.RgbaBytes is not { Length: > 0 })
            {
                if (occlusion != null && occlusion.Width > 0 && occlusion.Height > 0 && occlusion.RgbaBytes is { Length: > 0 })
                {
                    effectiveSurface = CloneSurfaceWithMaskOverride(
                        surface,
                        MaskMapPackingKind.None,
                        "_OcclusionMap",
                        PackedChannelMapKind.UrpOcclusionGreen);
                    return occlusion;
                }
                return null;
            }

            if (occlusion == null || occlusion.Width <= 0 || occlusion.Height <= 0 || occlusion.RgbaBytes is not { Length: > 0 })
            {
                return mask;
            }

            var maskBinding = surface.Reconstructed?.GetTextureBinding("MetallicRoughness")
                ?? surface.Reconstructed?.GetTextureBinding("MaskMap");
            var packedKind = maskBinding?.PackedLayout?.Kind;
            string slotName = surface.MetallicRoughnessOrMaskSlot?.PropertyName ?? string.Empty;

            if (surface.MaskPacking == MaskMapPackingKind.HdrpMaskMapRgba
                || packedKind is PackedChannelMapKind.HdrpMaskMap
                    or PackedChannelMapKind.OrmMap
                    or PackedChannelMapKind.RmaMap
                    or PackedChannelMapKind.MraoMap)
            {
                return mask;
            }

            bool isGltfMr = packedKind == PackedChannelMapKind.GltfMetallicRoughness
                || slotName.Contains("MetallicRoughness", StringComparison.OrdinalIgnoreCase);

            if (!isGltfMr && surface.MaskPacking != MaskMapPackingKind.UnityMetallicAlphaSmoothness)
            {
                return mask;
            }

            int w = mask.Width;
            int h = mask.Height;
            int pixelCount = checked(w * h);
            if (mask.RgbaBytes.Length < checked(pixelCount * 4))
            {
                return mask;
            }

            var combined = new byte[checked(pixelCount * 4)];
            System.Buffer.BlockCopy(mask.RgbaBytes, 0, combined, 0, combined.Length);
            int occW = occlusion.Width;
            int occH = occlusion.Height;
            var occBytes = occlusion.RgbaBytes;

            for (int y = 0; y < h; y++)
            {
                int sy = occH == h ? y : Math.Clamp((int)((long)y * occH / h), 0, occH - 1);
                for (int x = 0; x < w; x++)
                {
                    int sx = occW == w ? x : Math.Clamp((int)((long)x * occW / w), 0, occW - 1);
                    int occOff = (sy * occW + sx) * 4;
                    byte ao = occOff + 1 < occBytes.Length ? occBytes[occOff + 1] : (byte)255;
                    int dstOff = (y * w + x) * 4;
                    if (isGltfMr)
                    {
                        combined[dstOff] = ao;
                    }
                    else
                    {
                        combined[dstOff + 1] = ao;
                        combined[dstOff + 2] = 255;
                    }
                }
            }

            effectiveSurface = isGltfMr
                ? CloneSurfaceWithMaskOverride(surface, MaskMapPackingKind.None, "_ORMMap", PackedChannelMapKind.OrmMap)
                : CloneSurfaceWithMaskOverride(surface, MaskMapPackingKind.HdrpMaskMapRgba, "_MaskMap", PackedChannelMapKind.HdrpMaskMap);
            return new MaterialPbrTexturePayload(w, h, combined);
        }

        public void SetMaterialPbrPreview(MaterialPbrPreviewPayload payload)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));

            var effectiveMask = CombineMaskAndOcclusion(payload.Surface, payload.MaskOrMetallicRoughness, payload.Occlusion, out var effectiveSurface);

            bool hasBaseTex = payload.BaseColor != null && payload.BaseColor.Width > 0 && payload.BaseColor.Height > 0 && payload.BaseColor.RgbaBytes is { Length: > 0 };
            bool hasNormalTex = payload.Normal != null && payload.Normal.Width > 0 && payload.Normal.Height > 0 && payload.Normal.RgbaBytes is { Length: > 0 };
            bool hasMaskTex = effectiveMask != null && effectiveMask.Width > 0 && effectiveMask.Height > 0 && effectiveMask.RgbaBytes is { Length: > 0 };
            bool hasEmissionTex = payload.Emission != null && payload.Emission.Width > 0 && payload.Emission.Height > 0 && payload.Emission.RgbaBytes is { Length: > 0 };
            bool hasDetailAlbedoTex = payload.DetailAlbedo != null && payload.DetailAlbedo.Width > 0 && payload.DetailAlbedo.Height > 0 && payload.DetailAlbedo.RgbaBytes is { Length: > 0 };
            bool hasDetailNormalTex = payload.DetailNormal != null && payload.DetailNormal.Width > 0 && payload.DetailNormal.Height > 0 && payload.DetailNormal.RgbaBytes is { Length: > 0 };
            bool hasHeightTex = payload.Height != null && payload.Height.Width > 0 && payload.Height.Height > 0 && payload.Height.RgbaBytes is { Length: > 0 };
            var inferredAlphaMode = Scene3DSceneBuilder.InferSceneAlphaMode(effectiveSurface, effectiveSurface.MaterialName, effectiveSurface.ShaderName);
            bool baseHasAlpha = hasBaseTex && inferredAlphaMode != MaterialPbrAlphaMode.Opaque && HasTransparentPixels(payload.BaseColor!.RgbaBytes);

            var snapshot = UnifiedSingleAssetSceneBuilder.BuildMaterialSphereSnapshot(
                surface: effectiveSurface,
                materialSourceFileName: payload.MaterialSourceFileName,
                materialPathId: payload.MaterialPathId,
                hasBaseColorTexture: hasBaseTex,
                hasNormalTexture: hasNormalTex,
                hasMaskTexture: hasMaskTex,
                hasEmissionTexture: hasEmissionTex,
                baseColorHasAlpha: baseHasAlpha,
                materialAssetId: payload.MaterialAssetId,
                diffusionProfile: payload.DiffusionProfile,
                hasDetailAlbedoTexture: hasDetailAlbedoTex,
                hasDetailNormalTexture: hasDetailNormalTex,
                hasHeightTexture: hasHeightTex);

            var initialTextures = new List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>(7);
            int texIdx = 0;
            if (hasBaseTex)
            {
                bool preserveBaseAlpha = snapshot.UniqueTextures[texIdx].PreserveAlpha;
                initialTextures.Add((texIdx++, payload.BaseColor!.RgbaBytes, payload.BaseColor.Width, payload.BaseColor.Height, preserveBaseAlpha));
            }
            if (hasNormalTex)
            {
                initialTextures.Add((texIdx++, payload.Normal!.RgbaBytes, payload.Normal.Width, payload.Normal.Height, true));
            }
            if (hasMaskTex)
            {
                initialTextures.Add((texIdx++, effectiveMask!.RgbaBytes, effectiveMask.Width, effectiveMask.Height, true));
            }
            if (hasEmissionTex)
            {
                initialTextures.Add((texIdx++, payload.Emission!.RgbaBytes, payload.Emission.Width, payload.Emission.Height, false));
            }
            if (hasDetailAlbedoTex)
            {
                initialTextures.Add((texIdx++, payload.DetailAlbedo!.RgbaBytes, payload.DetailAlbedo.Width, payload.DetailAlbedo.Height, false));
            }
            if (hasDetailNormalTex)
            {
                initialTextures.Add((texIdx++, payload.DetailNormal!.RgbaBytes, payload.DetailNormal.Width, payload.DetailNormal.Height, true));
            }
            if (hasHeightTex)
            {
                initialTextures.Add((texIdx++, payload.Height!.RgbaBytes, payload.Height.Width, payload.Height.Height, false));
            }
            foreach (var map in payload.HdrpMaps)
                initialTextures.Add((texIdx++, map.RgbaBytes, map.Width, map.Height, true));

            LoadUnifiedAssetScene(snapshot, initialTextures, preserveCamera: false);

            originalMaterialPbrPayload = payload;
            previewMaterialMode = true;
            ClearCachedSingleLivePbrTextures();
        }

        public void ApplySingleMaterialPbrLivePreview(MaterialPbrPreviewPayload? payload)
        {
            if (payload == null)
            {
                RestoreOriginalMaterialPbrPreview();
                return;
            }

            if (!isUnifiedAssetPreviewMode)
            {
                return;
            }

            var orig = originalMaterialPbrPayload;
            var firstItem = activeSceneSnapshot?.Items is { Count: > 0 } items ? items[0] : null;
            string sourceFileName = !string.IsNullOrWhiteSpace(payload.MaterialSourceFileName)
                ? payload.MaterialSourceFileName
                : (!string.IsNullOrWhiteSpace(orig?.MaterialSourceFileName)
                    ? orig.MaterialSourceFileName
                    : (firstItem?.MaterialSourceFileName ?? string.Empty));
            long pathId = payload.MaterialPathId != 0
                ? payload.MaterialPathId
                : (orig != null && orig.MaterialPathId != 0
                    ? orig.MaterialPathId
                    : (firstItem?.MaterialPathId ?? 0));
            string materialName = !string.IsNullOrWhiteSpace(firstItem?.MaterialName)
                ? firstItem.MaterialName
                : (!string.IsNullOrWhiteSpace(payload.Surface.MaterialName) ? payload.Surface.MaterialName : "Material");

            var effectiveMask = CombineMaskAndOcclusion(payload.Surface, payload.MaskOrMetallicRoughness, payload.Occlusion, out var effectiveSurface);
            var origMask = orig != null
                ? CombineMaskAndOcclusion(orig.Surface, orig.MaskOrMetallicRoughness, orig.Occlusion, out _)
                : null;

            var (baseMode, baseLiveTex) = ResolveSingleLivePbrChannel(
                payload.BaseColor, orig?.BaseColor, ref cachedLivePbrBaseSource, ref cachedLivePbrBaseConverted);
            var (normalMode, normalLiveTex) = ResolveSingleLivePbrChannel(
                payload.Normal, orig?.Normal, ref cachedLivePbrNormalSource, ref cachedLivePbrNormalConverted);
            var (maskMode, maskLiveTex) = ResolveSingleLivePbrChannel(
                effectiveMask, origMask, ref cachedLivePbrMaskSource, ref cachedLivePbrMaskConverted);
            var (emissionMode, emissionLiveTex) = ResolveSingleLivePbrChannel(
                payload.Emission, orig?.Emission, ref cachedLivePbrEmissionSource, ref cachedLivePbrEmissionConverted);
            var (detailAlbedoMode, detailAlbedoLiveTex) = ResolveSingleLivePbrChannel(
                payload.DetailAlbedo, orig?.DetailAlbedo, ref cachedLivePbrDetailAlbedoSource, ref cachedLivePbrDetailAlbedoConverted);
            var (detailNormalMode, detailNormalLiveTex) = ResolveSingleLivePbrChannel(
                payload.DetailNormal, orig?.DetailNormal, ref cachedLivePbrDetailNormalSource, ref cachedLivePbrDetailNormalConverted);
            var (heightMode, heightLiveTex) = ResolveSingleLivePbrChannel(
                payload.Height, orig?.Height, ref cachedLivePbrHeightSource, ref cachedLivePbrHeightConverted);

            var shaderTextureOverrides = new Dictionary<string, MaterialLiveTexturePayload?>(StringComparer.OrdinalIgnoreCase);
            void RecordSecondaryOverride(string slotKey, string fallbackPropertyName, LiveTextureOverrideMode mode, MaterialLiveTexturePayload? liveTex)
            {
                if (mode == LiveTextureOverrideMode.KeepOriginal)
                {
                    return;
                }

                string propName = effectiveSurface.Reconstructed?.GetTextureBinding(slotKey)?.PropertyName
                    ?? orig?.Surface.Reconstructed?.GetTextureBinding(slotKey)?.PropertyName
                    ?? fallbackPropertyName;
                shaderTextureOverrides[propName] = mode == LiveTextureOverrideMode.Replace ? liveTex : null;
            }

            RecordSecondaryOverride("DetailAlbedo", "_DetailAlbedoMap", detailAlbedoMode, detailAlbedoLiveTex);
            RecordSecondaryOverride("DetailNormal", "_DetailNormalMap", detailNormalMode, detailNormalLiveTex);
            RecordSecondaryOverride("Height", "_ParallaxMap", heightMode, heightLiveTex);

            bool hasEffectiveBase = baseMode == LiveTextureOverrideMode.Replace
                || (baseMode == LiveTextureOverrideMode.KeepOriginal && orig?.BaseColor != null);
            bool hasEffectiveNormal = normalMode == LiveTextureOverrideMode.Replace
                || (normalMode == LiveTextureOverrideMode.KeepOriginal && orig?.Normal != null);
            bool hasEffectiveMask = maskMode == LiveTextureOverrideMode.Replace
                || (maskMode == LiveTextureOverrideMode.KeepOriginal && origMask != null);
            bool hasEffectiveEmission = emissionMode == LiveTextureOverrideMode.Replace
                || (emissionMode == LiveTextureOverrideMode.KeepOriginal && orig?.Emission != null);

            var resolved = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
                pbr: effectiveSurface,
                materialName: materialName,
                materialSourceFileName: sourceFileName,
                materialPathId: pathId,
                baseTexAssetId: hasEffectiveBase ? "live:base" : string.Empty,
                normalTexAssetId: hasEffectiveNormal ? "live:normal" : string.Empty,
                maskTexAssetId: hasEffectiveMask ? "live:mask" : string.Empty,
                emissionTexAssetId: hasEffectiveEmission ? "live:emission" : string.Empty);

            var liveOverride = new MaterialLivePreviewOverride
            {
                MaterialSourceFileName = sourceFileName,
                MaterialPathId = pathId,
                MaterialName = materialName,
                Surface = effectiveSurface,
                Tint = resolved.BaseColor,
                UvScaleOffset = resolved.UvScaleOffset,
                Metallic = resolved.Metallic,
                Roughness = resolved.Roughness,
                AlphaCutoff = resolved.AlphaCutoff,
                AlphaMode = resolved.AlphaMode,
                IsUnlit = resolved.IsUnlit,
                IsDoubleSided = resolved.IsDoubleSided,
                IsToon = resolved.IsToon,
                NormalScale = resolved.NormalScale,
                MaskPackingKind = resolved.MaskPackingKind,
                ShadingMode = resolved.ShadingMode,
                EmissionColor = resolved.EmissionColor,
                BaseColorTextureMode = baseMode,
                BaseColorTexture = baseLiveTex,
                NormalTextureMode = normalMode,
                NormalTexture = normalLiveTex,
                MaskTextureMode = maskMode,
                MaskTexture = maskLiveTex,
                EmissionTextureMode = emissionMode,
                EmissionTexture = emissionLiveTex,
                ShaderTextureOverrides = shaderTextureOverrides
            };

            ApplyScene3DLiveMaterialOverride(liveOverride);
        }

        public void RestoreOriginalMaterialPbrPreview()
        {
            if (!isUnifiedAssetPreviewMode)
            {
                return;
            }

            ClearCachedSingleLivePbrTextures();
            ClearScene3DLiveMaterialOverrides();
        }

        private static (LiveTextureOverrideMode Mode, MaterialLiveTexturePayload? Texture) ResolveSingleLivePbrChannel(
            MaterialPbrTexturePayload? desired,
            MaterialPbrTexturePayload? original,
            ref MaterialPbrTexturePayload? cachedSrc,
            ref MaterialLiveTexturePayload? cachedDst)
        {
            if (ReferenceEquals(desired, original))
            {
                return (LiveTextureOverrideMode.KeepOriginal, null);
            }

            if (desired == null || desired.RgbaBytes == null || desired.Width <= 0 || desired.Height <= 0)
            {
                cachedSrc = null;
                cachedDst = null;
                return (LiveTextureOverrideMode.Clear, null);
            }

            if (!ReferenceEquals(desired, cachedSrc) || cachedDst == null)
            {
                cachedSrc = desired;
                cachedDst = new MaterialLiveTexturePayload(
                    desired.Width,
                    desired.Height,
                    desired.RgbaBytes,
                    HasTransparentPixels(desired.RgbaBytes));
            }

            return (LiveTextureOverrideMode.Replace, cachedDst);
        }

        private void ClearCachedSingleLivePbrTextures()
        {
            cachedLivePbrBaseSource = null;
            cachedLivePbrBaseConverted = null;
            cachedLivePbrNormalSource = null;
            cachedLivePbrNormalConverted = null;
            cachedLivePbrMaskSource = null;
            cachedLivePbrMaskConverted = null;
            cachedLivePbrEmissionSource = null;
            cachedLivePbrEmissionConverted = null;
            cachedLivePbrDetailAlbedoSource = null;
            cachedLivePbrDetailAlbedoConverted = null;
            cachedLivePbrDetailNormalSource = null;
            cachedLivePbrDetailNormalConverted = null;
            cachedLivePbrHeightSource = null;
            cachedLivePbrHeightConverted = null;
        }

        protected override void OnOpenGlRender(GlInterface gl, int fb)
        {
            try
            {
                TryCleanupPendingScene3DGpuResources();
                if (!isScene3DMode && !IsMaterialShaderPreview && showMesh && HasDirect3D12MeshImage
                    && System.Threading.Volatile.Read(ref _direct3D12MeshImage) is { } image)
                {
                    GL.BindFramebuffer(FramebufferTarget.Framebuffer, fb);
                    DrawDirect3D12Mesh(image);
                    return;
                }
                if (((NativeScenePresentationActive || scene3DSuspendedByHiddenTab) && isScene3DMode || NativeMeshPresentationActive)
                    && !IsMaterialShaderPreview)
                {
                    if (scene3DSuspendedByHiddenTab && isScene3DMode)
                    {
                        GL.ClearColor(0.3f, 0.4f, 0.5f, 1.0f);
                        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                    }
                    return;
                }
                if (IsMaterialShaderPreview)
                {
                    RenderMaterialShaderFrame(fb);
                    return;
                }
                var indices = indiceData;
                bool hasScene3DGeometry = ShouldRenderUnifiedScene3DPass();
                bool hasMeshGeometry = vertexData != null && vertexData.Length > 0 && indices != null && indices.Length > 0;
                bool hasSkeletonGeometry = isAvatarMode && (boneLinesVertexCount > 0 || jointPointsVertexCount > 0 || pendingSkeletonVertices != null);
                if (!hasScene3DGeometry && !hasMeshGeometry && !hasSkeletonGeometry)
                {
                    GL.ClearColor(0.3f, 0.4f, 0.5f, 1.0f);
                    GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                    return;
                }

                bool updatedTextures = TryUploadPendingTextures();

                if (Bounds.Width != lastWidth || Bounds.Height != lastHeight)
                {
                    lastWidth = Bounds.Width;
                    lastHeight = Bounds.Height;
                    ChangeGLSize(lastWidth, lastHeight);
                }

                if (hasScene3DGeometry)
                {
                    TryUploadPendingScene3DMeshes();
                    if (TryGetActiveUnitySceneCamera() is { } activeUnityCamera)
                    {
                        RenderScene3DWithUnityCamera(activeUnityCamera);
                    }
                    else
                    {
                        GL.ClearColor(0.3f, 0.4f, 0.5f, 1.0f);
                        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                        GL.Enable(EnableCap.DepthTest);
                        GL.DepthFunc(DepthFunction.Lequal);
                        GL.Enable(EnableCap.Blend);
                        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                        RenderFullScene3DInstancedPass();
                    }
                    GL.BindVertexArray(0);
                    GL.Flush();
                    return;
                }

                GL.ClearColor(0.3f, 0.4f, 0.5f, 1.0f);
                GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                GL.Enable(EnableCap.DepthTest);
                GL.DepthFunc(DepthFunction.Lequal);
                GL.Enable(EnableCap.Blend);
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

                if (vao == 0)
                {
                    if (!updatedTextures && !keepExistingTextures)
                    {
                        DeletePreviewTextures();
                    }
                    CreateVAO();
                }

                if (isAvatarMode)
                {
                    UploadPendingDynamicGeometry();
                }

                if (showMesh && hasMeshGeometry && indices != null)
                {
                    SyncLiveOverrideGpuTextures();
                    GL.BindVertexArray(vao);

                    if (wireFrameMode == 0 || wireFrameMode == 2)
                    {
                        bool pushSolidDepthForWire = wireFrameMode == 2;
                        if (pushSolidDepthForWire)
                        {
                            GL.Enable(EnableCap.PolygonOffsetFill);
                            GL.PolygonOffset(1.0f, 1.0f);
                        }
                        try
                        {
                            RenderMeshSolidPass(indices);
                        }
                        finally
                        {
                            if (pushSolidDepthForWire)
                            {
                                GL.Disable(EnableCap.PolygonOffsetFill);
                            }
                        }
                    }

                    if (wireFrameMode == 1 || wireFrameMode == 2)
                    {
                        RenderWireframeOverlay(indices, useGreenWireframe: isAvatarMode && wireFrameMode == 1);
                    }
                }

                if (isAvatarMode && showSkeleton && vaoSkeleton != 0 && (boneLinesVertexCount > 0 || jointPointsVertexCount > 0))
                {
                    RenderSkeletonOverlay();
                }

                GL.BindVertexArray(0);
                GL.Flush();
            }
            catch (Exception ex)
            {
                GpuErrorOccurred?.Invoke($"OpenGL rendering failed: {ex.Message}");
            }
        }

        private void RenderMaterialShaderFrame(int framebuffer)
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, framebuffer);
            GL.ClearColor(0.3f, 0.4f, 0.5f, 1.0f);
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            if (MaterialShaderFrame is not { } frame)
            {
                return;
            }

            if (materialShaderTexture == 0 || materialShaderFramebuffer == 0)
            {
                DeleteMaterialShaderFrame();
                int tex = 0;
                int fbo = 0;
                try
                {
                    tex = GL.GenTexture();
                    fbo = GL.GenFramebuffer();
                    GL.BindTexture(TextureTarget.Texture2D, tex);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                    materialShaderTexture = tex;
                    materialShaderFramebuffer = fbo;
                    tex = 0;
                    fbo = 0;
                }
                finally
                {
                    GL.BindTexture(TextureTarget.Texture2D, 0);
                    if (fbo != 0) GL.DeleteFramebuffer(fbo);
                    if (tex != 0) GL.DeleteTexture(tex);
                }
            }
            if (!ReferenceEquals(uploadedMaterialShaderFrame, frame))
            {
                GL.BindTexture(TextureTarget.Texture2D, materialShaderTexture);
                if (uploadedMaterialShaderFrame is { } previous && previous.Width == frame.Width && previous.Height == frame.Height)
                {
                    GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, frame.Width, frame.Height, PixelFormat.Rgba, PixelType.UnsignedByte, frame.RgbaPixels);
                }
                else
                {
                    GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, frame.Width, frame.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, frame.RgbaPixels);
                    GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, materialShaderFramebuffer);
                    GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, materialShaderTexture, 0);
                }
                uploadedMaterialShaderFrame = frame;
            }

            double scale = global::Avalonia.Controls.TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            int width = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale));
            int height = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scale));
            int size = Math.Min(width, height);
            int x = (width - size) / 2, y = (height - size) / 2;
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, materialShaderFramebuffer);
            GL.BlitFramebuffer(0, frame.Height, frame.Width, 0, x, y, x + size, y + size, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, framebuffer);
            GL.Flush();
        }

        private void DeleteMaterialShaderFrame()
        {
            if (materialShaderFramebuffer != 0)
            {
                GL.DeleteFramebuffer(materialShaderFramebuffer);
                materialShaderFramebuffer = 0;
            }
            if (materialShaderTexture != 0)
            {
                GL.DeleteTexture(materialShaderTexture);
                materialShaderTexture = 0;
            }
            uploadedMaterialShaderFrame = null;
        }

        private bool TryUploadPendingTextures()
        {
            bool updateTex = false;
            bool uploadedAsBgra = false;
            bool clearSkinnedPbr = false;
            bool updateSkinnedPbr = false;
            bool clearSkinnedExtended = false;
            bool updateSkinnedExtended = false;
            List<byte[]?>? subTexBytes = null;
            List<int>? subTexW = null;
            List<int>? subTexH = null;
            int[]? subTexMap = null;
            List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? secondaryMaps = null;
            List<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>? extendedMaps = null;

            lock (textureLock)
            {
                if (pendingClearSkinnedPbrTextures)
                {
                    clearSkinnedPbr = true;
                    pendingClearSkinnedPbrTextures = false;
                }

                if (hasPendingSkinnedSecondaryMaps)
                {
                    updateSkinnedPbr = true;
                    secondaryMaps = pendingSkinnedSecondaryMaps;
                    hasPendingSkinnedSecondaryMaps = false;
                    pendingSkinnedSecondaryMaps = null;
                }

                if (pendingClearSkinnedExtendedTextures)
                {
                    clearSkinnedExtended = true;
                    pendingClearSkinnedExtendedTextures = false;
                }

                if (hasPendingSkinnedExtendedMaps)
                {
                    updateSkinnedExtended = true;
                    extendedMaps = pendingSkinnedExtendedMaps;
                    hasPendingSkinnedExtendedMaps = false;
                    pendingSkinnedExtendedMaps = null;
                }

                if (hasPendingSubMeshTextures)
                {
                    updateTex = true;
                    subTexBytes = pendingSubMeshTextures;
                    subTexW = pendingSubMeshTexWidths;
                    subTexH = pendingSubMeshTexHeights;
                    subTexMap = pendingSubMeshTextureMap;
                    hasPendingSubMeshTextures = false;
                    pendingSubMeshTextures = null;
                    pendingSubMeshTexWidths = null;
                    pendingSubMeshTexHeights = null;
                    pendingSubMeshTextureMap = null;
                }
                else if (hasPendingTexture)
                {
                    updateTex = true;
                    uploadedAsBgra = pendingTextureIsBgra;
                    pendingTextureIsBgra = false;
                    hasPendingTexture = false;
                    subTexBytes = new List<byte[]?> { pendingTextureData };
                    subTexW = new List<int> { pendingTextureWidth };
                    subTexH = new List<int> { pendingTextureHeight };
                    subTexMap = null;
                    pendingTextureData = null;
                }
            }

            bool uploadedAny = false;

            if (clearSkinnedPbr)
            {
                DeleteSkinnedSecondaryTextures();
            }

            if (updateSkinnedPbr && secondaryMaps != null && secondaryMaps.Count > 0)
            {
                DeleteSkinnedSecondaryTextures();
                int slotCount = skinnedSubMeshSurfaces?.Length ?? 0;
                for (int i = 0; i < secondaryMaps.Count; i++)
                {
                    if (secondaryMaps[i].SlotIndex + 1 > slotCount)
                    {
                        slotCount = secondaryMaps[i].SlotIndex + 1;
                    }
                }

                if (slotCount > 0)
                {
                    skinnedNormalTexIds = new int[slotCount];
                    skinnedMaskTexIds = new int[slotCount];
                    skinnedEmissionTexIds = new int[slotCount];

                    for (int i = 0; i < secondaryMaps.Count; i++)
                    {
                        var entry = secondaryMaps[i];
                        if ((uint)entry.SlotIndex >= (uint)slotCount)
                        {
                            continue;
                        }

                        var surfaceForSlot = skinnedSubMeshSurfaces != null && (uint)entry.SlotIndex < (uint)skinnedSubMeshSurfaces.Length
                            ? skinnedSubMeshSurfaces[entry.SlotIndex]
                            : null;
                        var samplerCaps = _sceneTextures.SamplerCapabilities;

                        if (entry.NormalRgba != null && entry.NormalW > 0 && entry.NormalH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedNormalTexIds[entry.SlotIndex]);
                            var normSampler = surfaceForSlot?.NormalSampler ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("Normal")?.Sampler;
                            skinnedNormalTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.NormalRgba, entry.NormalW, entry.NormalH, normSampler, samplerCaps);
                        }

                        if (entry.MaskRgba != null && entry.MaskW > 0 && entry.MaskH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedMaskTexIds[entry.SlotIndex]);
                            var maskSampler = surfaceForSlot?.MaskSampler
                                ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("MetallicRoughness")?.Sampler
                                ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("MaskMap")?.Sampler
                                ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("Occlusion")?.Sampler
                                ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("Specular")?.Sampler;
                            skinnedMaskTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.MaskRgba, entry.MaskW, entry.MaskH, maskSampler, samplerCaps);
                        }

                        if (entry.EmissionRgba != null && entry.EmissionW > 0 && entry.EmissionH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedEmissionTexIds[entry.SlotIndex]);
                            var emSampler = surfaceForSlot?.EmissionSampler ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("Emission")?.Sampler;
                            skinnedEmissionTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.EmissionRgba, entry.EmissionW, entry.EmissionH, emSampler, samplerCaps);
                        }
                    }

                    GL.BindTexture(TextureTarget.Texture2D, 0);
                    uploadedAny = true;
                }
            }

            if (clearSkinnedExtended)
            {
                DeleteSkinnedExtendedTextures();
            }

            if (updateSkinnedExtended && extendedMaps != null && extendedMaps.Count > 0)
            {
                DeleteSkinnedExtendedTextures();
                int slotCount = skinnedSubMeshSurfaces?.Length ?? 0;
                for (int i = 0; i < extendedMaps.Count; i++)
                {
                    if (extendedMaps[i].SlotIndex + 1 > slotCount)
                    {
                        slotCount = extendedMaps[i].SlotIndex + 1;
                    }
                }

                if (slotCount > 0)
                {
                    skinnedDetailAlbedoTexIds = new int[slotCount];
                    skinnedDetailNormalTexIds = new int[slotCount];
                    skinnedHeightTexIds = new int[slotCount];
                    var samplerCaps = _sceneTextures.SamplerCapabilities;

                    for (int i = 0; i < extendedMaps.Count; i++)
                    {
                        var entry = extendedMaps[i];
                        if ((uint)entry.SlotIndex >= (uint)slotCount)
                        {
                            continue;
                        }

                        var surfaceForSlot = skinnedSubMeshSurfaces != null && (uint)entry.SlotIndex < (uint)skinnedSubMeshSurfaces.Length
                            ? skinnedSubMeshSurfaces[entry.SlotIndex]
                            : null;

                        if (entry.DetailAlbedoRgba != null && entry.DetailAlbedoW > 0 && entry.DetailAlbedoH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedDetailAlbedoTexIds[entry.SlotIndex]);
                            var detailAlbSampler = surfaceForSlot?.DetailAlbedoSampler
                                ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("DetailAlbedo")?.Sampler;
                            skinnedDetailAlbedoTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.DetailAlbedoRgba, entry.DetailAlbedoW, entry.DetailAlbedoH, detailAlbSampler, samplerCaps);
                        }

                        if (entry.DetailNormalRgba != null && entry.DetailNormalW > 0 && entry.DetailNormalH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedDetailNormalTexIds[entry.SlotIndex]);
                            var detailNormSampler = surfaceForSlot?.DetailNormalSampler
                                ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("DetailNormal")?.Sampler;
                            skinnedDetailNormalTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.DetailNormalRgba, entry.DetailNormalW, entry.DetailNormalH, detailNormSampler, samplerCaps);
                        }

                        if (entry.HeightRgba != null && entry.HeightW > 0 && entry.HeightH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedHeightTexIds[entry.SlotIndex]);
                            var heightSampler = surfaceForSlot?.HeightSampler
                                ?? surfaceForSlot?.ReconstructedMaterial?.GetTextureBinding("Height")?.Sampler;
                            skinnedHeightTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.HeightRgba, entry.HeightW, entry.HeightH, heightSampler, samplerCaps);
                        }
                    }

                    GL.BindTexture(TextureTarget.Texture2D, 0);
                    uploadedAny = true;
                }
            }

            if (!updateTex || subTexBytes == null)
            {
                if (pendingReapplySkinnedBaseSamplers && previewTextureIds != null && skinnedSubMeshSurfaces != null)
                {
                    pendingReapplySkinnedBaseSamplers = false;
                    var caps = _sceneTextures.SamplerCapabilities;
                    for (int i = 0; i < previewTextureIds.Length; i++)
                    {
                        int id = previewTextureIds[i];
                        if (id == 0) continue;
                        var baseSampler = ResolveBaseSamplerForTextureSlot(i, previewSubMeshTextureMap, skinnedSubMeshSurfaces);
                        if (baseSampler == null || !baseSampler.HasExplicitSettings) continue;
                        bool genMips = Services.Viewport.SceneGlTextureStore.ShouldGenerateMipmaps(baseSampler);
                        bool hasMips = skinnedBaseTexHasMipmaps != null && i < skinnedBaseTexHasMipmaps.Length && skinnedBaseTexHasMipmaps[i];
                        GL.BindTexture(TextureTarget.Texture2D, id);
                        if (genMips && !hasMips)
                        {
                            GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                            if (skinnedBaseTexHasMipmaps != null && i < skinnedBaseTexHasMipmaps.Length)
                            {
                                skinnedBaseTexHasMipmaps[i] = true;
                            }
                            hasMips = true;
                        }
                        Services.Viewport.SceneGlTextureStore.ApplySamplerSettings(baseSampler, caps, hasMips);
                    }
                    GL.BindTexture(TextureTarget.Texture2D, 0);
                }
                return uploadedAny;
            }

            DeleteBasePreviewTextures();
            pendingReapplySkinnedBaseSamplers = false;

            var baseSamplerCaps = _sceneTextures.SamplerCapabilities;
            previewTextureIds = new int[subTexBytes.Count];
            previewTextureHasAlpha = new bool[subTexBytes.Count];
            skinnedBaseTexHasMipmaps = new bool[subTexBytes.Count];
            previewSubMeshTextureMap = subTexMap;
            for (int i = 0; i < subTexBytes.Count; i++)
            {
                var tBytes = subTexBytes[i];
                if (tBytes == null)
                {
                    continue;
                }

                previewTextureHasAlpha[i] = HasTransparentPixels(tBytes);

                int tw = subTexW![i];
                int th = subTexH![i];

                var baseSampler = ResolveBaseSamplerForTextureSlot(i, subTexMap, skinnedSubMeshSurfaces);
                bool generateMips = Services.Viewport.SceneGlTextureStore.ShouldGenerateMipmaps(baseSampler);

                int id = GL.GenTexture();
                previewTextureIds[i] = id;
                GL.BindTexture(TextureTarget.Texture2D, id);
                PixelFormat uploadPixelFormat = PixelFormat.Rgba;
                if (uploadedAsBgra)
                {
                    if (!isGles)
                    {
                        uploadPixelFormat = PixelFormat.Bgra;
                    }
                    else
                    {
                        SwapBgraRgbaInPlace(tBytes);
                    }
                }
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, tw, th, 0, uploadPixelFormat, PixelType.UnsignedByte, tBytes);
                if (generateMips)
                {
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                }
                skinnedBaseTexHasMipmaps[i] = generateMips;
                Services.Viewport.SceneGlTextureStore.ApplySamplerSettings(baseSampler, baseSamplerCaps, generateMips);
            }

            GL.BindTexture(TextureTarget.Texture2D, 0);
            vao = 0;
            return true;
        }

        private static MaterialSamplerSettings? ResolveBaseSamplerForTextureSlot(
            int texSlotIndex,
            int[]? subMeshTexMap,
            Scene3DResolvedSurface[]? surfaces)
        {
            if (surfaces == null || surfaces.Length == 0)
            {
                return null;
            }

            if (subMeshTexMap != null)
            {
                for (int s = 0; s < subMeshTexMap.Length && s < surfaces.Length; s++)
                {
                    if (subMeshTexMap[s] == texSlotIndex)
                    {
                        return surfaces[s].BaseSampler ?? surfaces[s].ReconstructedMaterial?.GetTextureBinding("BaseColor")?.Sampler;
                    }
                }
            }
            else if ((uint)texSlotIndex < (uint)surfaces.Length)
            {
                return surfaces[texSlotIndex].BaseSampler ?? surfaces[texSlotIndex].ReconstructedMaterial?.GetTextureBinding("BaseColor")?.Sampler;
            }

            return null;
        }

        private static int UploadSkinnedSecondaryTexture(
            byte[] rgbaBytes,
            int width,
            int height,
            MaterialSamplerSettings? sampler = null,
            Services.Viewport.GlSamplerCapabilities? samplerCaps = null)
        {
            if (rgbaBytes == null || width <= 0 || height <= 0 || rgbaBytes.Length < width * height * 4)
            {
                return 0;
            }

            bool generateMips = Services.Viewport.SceneGlTextureStore.ShouldGenerateMipmaps(sampler);
            int texId = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, texId);
            GL.TexImage2D(
                TextureTarget.Texture2D,
                0,
                PixelInternalFormat.Rgba8,
                width,
                height,
                0,
                PixelFormat.Rgba,
                PixelType.UnsignedByte,
                rgbaBytes);
            if (generateMips)
            {
                GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
            }
            Services.Viewport.SceneGlTextureStore.ApplySamplerSettings(
                sampler,
                samplerCaps ?? Services.Viewport.GlSamplerCapabilities.Default,
                generateMips);
            return texId;
        }

        private int _trackedVaoSkeleton;
        private int _trackedVboSkeleton;
        private int _vboSkeletonCapacityBytes;
        private int _trackedVaoPosition;
        private int _trackedVboPosition;
        private int _vboPositionCapacityBytes;
        private int _trackedVaoNormal;
        private int _trackedVboNormal;
        private int _vboNormalCapacityBytes;

        private void ResetDynamicVboCapacityTracking()
        {
            _trackedVaoPosition = 0;
            _trackedVboPosition = 0;
            _vboPositionCapacityBytes = 0;
            _trackedVaoNormal = 0;
            _trackedVboNormal = 0;
            _vboNormalCapacityBytes = 0;
            ResetDynamicSkeletonVboCapacityTracking();
        }

        private void ResetDynamicSkeletonVboCapacityTracking()
        {
            _trackedVaoSkeleton = 0;
            _trackedVboSkeleton = 0;
            _vboSkeletonCapacityBytes = 0;
        }

        private static void UploadDynamicArrayBuffer(
            int vaoHandle,
            int vboHandle,
            Vector3[] data,
            ref int trackedVao,
            ref int trackedVbo,
            ref int capacityBytes)
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, vboHandle);
            if (trackedVao != vaoHandle || trackedVbo != vboHandle)
            {
                GL.GetBufferParameter(BufferTarget.ArrayBuffer, BufferParameterName.BufferSize, out int existingSize);
                trackedVao = vaoHandle;
                trackedVbo = vboHandle;
                capacityBytes = Math.Max(0, existingSize);
            }

            int requiredBytes = checked(data.Length * 12);
            if (capacityBytes >= requiredBytes)
            {
                GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)requiredBytes, data);
            }
            else
            {
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)requiredBytes, data, BufferUsageHint.DynamicDraw);
                capacityBytes = requiredBytes;
            }
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }

        private void UploadPendingDynamicGeometry()
        {
            Vector3[]? localSkeletonVerts = null;
            int uploadingSkeletonSlot = -1;
            lock (skeletonLock)
            {
                if (pendingSkeletonVertices != null)
                {
                    localSkeletonVerts = pendingSkeletonVertices;
                    pendingSkeletonVertices = null;
                    uploadingSkeletonSlot = _skeletonPendingSlot;
                    _skeletonPendingSlot = -1;
                    _skeletonUploadingSlot = uploadingSkeletonSlot;
                }
            }

            if (localSkeletonVerts != null)
            {
                try
                {
                    if (vaoSkeleton != 0 && vboSkeleton != 0 && localSkeletonVerts.Length > 0)
                    {
                        UploadDynamicArrayBuffer(
                            vaoSkeleton,
                            vboSkeleton,
                            localSkeletonVerts,
                            ref _trackedVaoSkeleton,
                            ref _trackedVboSkeleton,
                            ref _vboSkeletonCapacityBytes);
                    }
                    else
                    {
                        CreateSkeletonVAO(localSkeletonVerts);
                        ResetDynamicSkeletonVboCapacityTracking();
                    }
                }
                finally
                {
                    lock (skeletonLock)
                    {
                        if (_skeletonUploadingSlot == uploadingSkeletonSlot)
                        {
                            _skeletonUploadingSlot = -1;
                        }
                    }
                }
            }

            Vector3[]? localMeshVerts = null;
            Vector3[]? localMeshNormals = null;
            lock (meshLock)
            {
                if (pendingMeshVertices != null)
                {
                    localMeshVerts = pendingMeshVertices;
                    pendingMeshVertices = null;
                }
                if (pendingMeshNormals != null)
                {
                    localMeshNormals = pendingMeshNormals;
                    pendingMeshNormals = null;
                }
            }

            if (localMeshVerts != null && vboPosition != 0)
            {
                UploadDynamicArrayBuffer(
                    vao,
                    vboPosition,
                    localMeshVerts,
                    ref _trackedVaoPosition,
                    ref _trackedVboPosition,
                    ref _vboPositionCapacityBytes);
            }

            if (localMeshNormals != null && vboNormal != 0)
            {
                UploadDynamicArrayBuffer(
                    vao,
                    vboNormal,
                    localMeshNormals,
                    ref _trackedVaoNormal,
                    ref _trackedVboNormal,
                    ref _vboNormalCapacityBytes);
            }
        }

        private void RenderSkeletonOverlay()
        {
            if (skeletonXRay)
            {
                GL.Disable(EnableCap.DepthTest);
            }

            GL.BindVertexArray(vaoSkeleton);

            if (boneLinesVertexCount > 0)
            {
                GL.UseProgram(pgmYellowID);
                GL.UniformMatrix4(uniformModelMatrixYellow, false, ref modelMatrixData);
                GL.UniformMatrix4(uniformViewMatrixYellow, false, ref viewMatrixData);
                GL.UniformMatrix4(uniformProjMatrixYellow, false, ref projMatrixData);
                GL.DrawArrays(PrimitiveType.Lines, 0, boneLinesVertexCount);
            }

            if (jointPointsVertexCount > 0)
            {
                GL.UseProgram(pgmRedID);
                GL.UniformMatrix4(uniformModelMatrixRed, false, ref modelMatrixData);
                GL.UniformMatrix4(uniformViewMatrixRed, false, ref viewMatrixData);
                GL.UniformMatrix4(uniformProjMatrixRed, false, ref projMatrixData);
                GL.DrawArrays(PrimitiveType.Lines, boneLinesVertexCount, jointPointsVertexCount);
            }

            if (skeletonXRay)
            {
                GL.Enable(EnableCap.DepthTest);
            }
        }

        internal readonly record struct SolidDrawRange(int Offset, int Count, int Texture, Vector4 Tint);

        private readonly List<SolidDrawRange> solidOpaqueRanges = new();
        private readonly List<SolidDrawRange> solidTransparentRanges = new();
        private readonly List<(int SubMeshIndex, int OffsetElements, int IndexCount)> skinnedOpaqueRanges = new();
        private readonly List<(int SubMeshIndex, int OffsetElements, int IndexCount)> skinnedTransparentRanges = new();

        internal static void BuildSolidDrawRanges(int indexLength, int[] counts, Vector4[]? tints,
            int[]? textures, int[]? textureMap, bool[]? hasAlpha,
            List<SolidDrawRange> opaque, List<SolidDrawRange> transparent)
        {
            opaque.Clear();
            transparent.Clear();
            int offset = 0;
            for (int i = 0; i < counts.Length && offset < indexLength; i++)
            {
                int count = Math.Min(counts[i], indexLength - offset);
                if (count <= 0) continue;
                int texture = ResolveSubMeshTextureId(textures, textureMap, i);
                var tint = tints != null && i < tints.Length ? tints[i] : Vector4.One;
                var ranges = IsSubMeshTransparent(i, textureMap, hasAlpha, tint) ? transparent : opaque;
                // Keep both pass orders stable. A partial triangle must never join the next range.
                if (ranges.Count > 0 && ranges[^1] is var last && last.Offset + last.Count == offset
                    && last.Count % 3 == 0 && last.Texture == texture && last.Tint == tint)
                {
                    ranges[^1] = last with { Count = last.Count + count };
                }
                else
                {
                    ranges.Add(new SolidDrawRange(offset, count, texture, tint));
                }
                offset += count;
            }
        }

        private void RenderMeshSolidPass(int[] indices)
        {
            if (!isGles)
            {
                GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Fill);
            }

            MaterialLivePreviewOverride? liveOverride;
            lock (scene3DUploadLock)
            {
                liveOverride = activeSceneLiveMaterialOverride;
            }

            if (pgmSkinnedPbrID != 0 && uvData != null && (skinnedSubMeshSurfaces != null || liveOverride != null))
            {
                RenderSkinnedMeshPbrPass(indices, liveOverride);
                return;
            }

            var localTextureIds = previewTextureIds;
            var localTextureHasAlpha = previewTextureHasAlpha;
            var localMaterialTints = materialTintOverrides;
            var localSubMeshIndexCounts = previewSubMeshIndexCounts;
            bool effectiveTextures = useTextures && previewMaterialMode;
            bool drawBySubMesh = localSubMeshIndexCounts != null
                && localSubMeshIndexCounts.Length > 0
                && ((effectiveTextures && localTextureIds != null) || (localMaterialTints != null && localMaterialTints.Length > 0));

            if (drawBySubMesh && localSubMeshIndexCounts != null)
            {
                BuildSolidDrawRanges(indices.Length, localSubMeshIndexCounts, localMaterialTints,
                    effectiveTextures ? localTextureIds : null, previewSubMeshTextureMap,
                    effectiveTextures ? localTextureHasAlpha : null, solidOpaqueRanges, solidTransparentRanges);

                // The VAO and camera matrices stay fixed for this entire pass.
                int boundTexture = -1;
                GL.DepthMask(true);
                DrawRanges(solidOpaqueRanges);
                if (solidTransparentRanges.Count > 0)
                {
                    GL.DepthMask(solidOpaqueRanges.Count == 0);
                    GL.Enable(EnableCap.PolygonOffsetFill);
                    GL.PolygonOffset(-1.0f, -1.0f);
                    DrawRanges(solidTransparentRanges);
                    GL.Disable(EnableCap.PolygonOffsetFill);
                    GL.DepthMask(true);
                }
                return;

                void DrawRanges(List<SolidDrawRange> ranges)
                {
                    foreach (var range in ranges)
                    {
                        int texture = uvData == null ? 0 : range.Texture;
                        if (texture != boundTexture)
                        {
                            BindMeshShaderProgram(texture, range.Tint);
                            boundTexture = texture;
                        }
                        else
                        {
                            SetMaterialTint(texture != 0 ? uniformMaterialTintTex :
                                shadeMode == 0 ? uniformMaterialTint : uniformMaterialTintColor, range.Tint);
                        }
                        GL.DrawElements(PrimitiveType.Triangles, range.Count, DrawElementsType.UnsignedInt,
                            (IntPtr)(range.Offset * sizeof(int)));
                    }
                }
            }

            GL.DepthMask(true);
            var defaultTint = GetMaterialTint(0);
            int defaultTexId = localTextureIds != null && localTextureIds.Length > 0 ? localTextureIds[0] : 0;
            BindMeshShaderProgram(defaultTexId, defaultTint);
            GL.DrawElements(PrimitiveType.Triangles, indices.Length, DrawElementsType.UnsignedInt, 0);
        }

        private void BindMeshShaderProgram(int textureId, Vector4 tint)
        {
            if (useTextures && previewMaterialMode && textureId != 0 && uvData != null)
            {
                GL.UseProgram(pgmTexID);
                GL.ActiveTexture(TextureUnit.Texture0);
                GL.BindTexture(TextureTarget.Texture2D, textureId);
                GL.Uniform1(uniformTexture, 0);
                GL.UniformMatrix4(uniformModelMatrixTex, false, ref modelMatrixData);
                GL.UniformMatrix4(uniformViewMatrixTex, false, ref viewMatrixData);
                GL.UniformMatrix4(uniformProjMatrixTex, false, ref projMatrixData);
                SetMaterialTint(uniformMaterialTintTex, tint);
                return;
            }

            if (shadeMode == 0)
            {
                GL.UseProgram(pgmID);
                GL.UniformMatrix4(uniformModelMatrix, false, ref modelMatrixData);
                GL.UniformMatrix4(uniformViewMatrix, false, ref viewMatrixData);
                GL.UniformMatrix4(uniformProjMatrix, false, ref projMatrixData);
                SetMaterialTint(uniformMaterialTint, tint);
            }
            else
            {
                GL.UseProgram(pgmColorID);
                GL.UniformMatrix4(uniformModelMatrixColor, false, ref modelMatrixData);
                GL.UniformMatrix4(uniformViewMatrixColor, false, ref viewMatrixData);
                GL.UniformMatrix4(uniformProjMatrixColor, false, ref projMatrixData);
                SetMaterialTint(uniformMaterialTintColor, tint);
            }
        }

        private void RenderWireframeOverlay(int[] indices, bool useGreenWireframe = false)
        {
            EnsureWireframeVAO();
            if (vaoWireframe == 0)
            {
                return;
            }

            if (!isGles)
            {
                GL.Enable(EnableCap.PolygonOffsetLine);
                GL.PolygonOffset(-1.0f, -1.0f);
            }

            if (useGreenWireframe)
            {
                GL.UseProgram(pgmGreenID);
                GL.UniformMatrix4(uniformModelMatrixGreen, false, ref modelMatrixData);
                GL.UniformMatrix4(uniformViewMatrixGreen, false, ref viewMatrixData);
                GL.UniformMatrix4(uniformProjMatrixGreen, false, ref projMatrixData);
            }
            else
            {
                GL.UseProgram(pgmBlackID);
                GL.UniformMatrix4(uniformModelMatrixBlack, false, ref modelMatrixData);
                GL.UniformMatrix4(uniformViewMatrixBlack, false, ref viewMatrixData);
                GL.UniformMatrix4(uniformProjMatrixBlack, false, ref projMatrixData);
            }

            GL.BindVertexArray(vaoWireframe);

            int lineCount = (indices.Length / 3) * 6;
            if (lineCount > 0)
            {
                GL.DrawElements(BeginMode.Lines, lineCount, DrawElementsType.UnsignedInt, 0);
            }

            if (!isGles)
            {
                GL.Disable(EnableCap.PolygonOffsetLine);
            }
        }

        internal static int ResolveSubMeshTextureId(int[]? textureIds, int[]? subMeshTextureMap, int subMeshIndex)
        {
            if (textureIds == null || textureIds.Length == 0 || subMeshIndex < 0)
            {
                return 0;
            }

            if (subMeshTextureMap != null)
            {
                if (subMeshIndex >= subMeshTextureMap.Length)
                {
                    return 0;
                }

                var mappedIndex = subMeshTextureMap[subMeshIndex];
                return mappedIndex >= 0 && mappedIndex < textureIds.Length ? textureIds[mappedIndex] : 0;
            }

            int directIndex = subMeshIndex < textureIds.Length ? subMeshIndex : 0;
            return textureIds[directIndex];
        }

        internal static bool MatchesSkinnedSurface(Scene3DResolvedSurface? surface, MaterialLivePreviewOverride? liveOverride)
        {
            if (surface == null || liveOverride == null)
            {
                return false;
            }

            if (liveOverride.MaterialPathId != 0)
            {
                if (surface.MaterialPathId != liveOverride.MaterialPathId)
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(liveOverride.MaterialSourceFileName)
                    || string.IsNullOrWhiteSpace(surface.MaterialSourceFileName))
                {
                    return true;
                }

                return string.Equals(
                    GetFileNameCrossPlatform(surface.MaterialSourceFileName),
                    GetFileNameCrossPlatform(liveOverride.MaterialSourceFileName),
                    StringComparison.OrdinalIgnoreCase);
            }

            return !string.IsNullOrWhiteSpace(liveOverride.MaterialName)
                && string.Equals(surface.MaterialName, liveOverride.MaterialName, StringComparison.OrdinalIgnoreCase);
        }

        private Vector3 ComputeSkinnedCameraWorldPosition()
        {
            try
            {
                var invView = viewMatrixData.Inverted();
                var camDir4 = new Vector4(0f, 0f, -1f, 0f) * invView;
                var dir = camDir4.Xyz;
                if (dir.LengthSquared > 1e-8f)
                {
                    return Vector3.Normalize(dir) * 1000f;
                }
            }
            catch
            {
            }

            return new Vector3(0f, 0f, -1000f);
        }

        private void RenderSkinnedMeshPbrPass(int[] indices, MaterialLivePreviewOverride? liveOverride)
        {
            var localTextureIds = previewTextureIds;
            var localTextureHasAlpha = previewTextureHasAlpha;
            var localSurfaces = skinnedSubMeshSurfaces;
            var localNormalIds = skinnedNormalTexIds;
            var localMaskIds = skinnedMaskTexIds;
            var localEmissionIds = skinnedEmissionTexIds;
            var localDetailAlbedoIds = skinnedDetailAlbedoTexIds;
            var localDetailNormalIds = skinnedDetailNormalTexIds;
            var localHeightIds = skinnedHeightTexIds;
            var localSubMeshIndexCounts = previewSubMeshIndexCounts;
            bool enableMaps = useTextures && (previewMaterialMode || liveOverride != null);

            GL.UseProgram(pgmSkinnedPbrID);
            GL.UniformMatrix4(uniformModelMatrixSkinnedPbr, false, ref modelMatrixData);
            GL.UniformMatrix4(uniformViewMatrixSkinnedPbr, false, ref viewMatrixData);
            GL.UniformMatrix4(uniformProjMatrixSkinnedPbr, false, ref projMatrixData);

            var camWorldPos = ComputeSkinnedCameraWorldPosition();
            if (uniformSkinnedPbrCameraPos >= 0)
            {
                GL.Uniform3(uniformSkinnedPbrCameraPos, camWorldPos.X, camWorldPos.Y, camWorldPos.Z);
            }
            bool hasUv1Attr = uv1Data != null && vertexData != null && uv1Data.Length == vertexData.Length;
            if (uniformSkinnedPbrHasUv1 >= 0) GL.Uniform1(uniformSkinnedPbrHasUv1, hasUv1Attr ? 1 : 0);
            if (!hasUv1Attr) GL.VertexAttrib2(LocationTexCoord1, 0f, 0f);
            if (tangentData == null || vertexData == null || tangentData.Length != vertexData.Length)
            {
                GL.VertexAttrib4(LocationTangent, 0f, 0f, 0f, 0f);
            }
            if (uniformSkinnedPbrBaseMap >= 0) GL.Uniform1(uniformSkinnedPbrBaseMap, 0);
            if (uniformSkinnedPbrNormalMap >= 0) GL.Uniform1(uniformSkinnedPbrNormalMap, 1);
            if (uniformSkinnedPbrMaskMap >= 0) GL.Uniform1(uniformSkinnedPbrMaskMap, 2);
            if (uniformSkinnedPbrEmissionMap >= 0) GL.Uniform1(uniformSkinnedPbrEmissionMap, 3);
            if (uniformSkinnedPbrDetailAlbedoMap >= 0) GL.Uniform1(uniformSkinnedPbrDetailAlbedoMap, 4);
            if (uniformSkinnedPbrDetailNormalMap >= 0) GL.Uniform1(uniformSkinnedPbrDetailNormalMap, 5);
            if (uniformSkinnedPbrHeightMap >= 0) GL.Uniform1(uniformSkinnedPbrHeightMap, 6);
            if (uniformSkinnedPbrBaseIsSrgbTex >= 0) GL.Uniform1(uniformSkinnedPbrBaseIsSrgbTex, 0);
            if (uniformSkinnedPbrMaskIsSrgbTex >= 0) GL.Uniform1(uniformSkinnedPbrMaskIsSrgbTex, 0);
            if (uniformSkinnedPbrEmissionIsSrgbTex >= 0) GL.Uniform1(uniformSkinnedPbrEmissionIsSrgbTex, 0);
            if (uniformSkinnedPbrDetailAlbedoIsSrgbTex >= 0) GL.Uniform1(uniformSkinnedPbrDetailAlbedoIsSrgbTex, 0);
            if (uniformSkinnedPbrHasDetailAlbedoMap >= 0) GL.Uniform1(uniformSkinnedPbrHasDetailAlbedoMap, 0.0f);
            if (uniformSkinnedPbrHasDetailNormalMap >= 0) GL.Uniform1(uniformSkinnedPbrHasDetailNormalMap, 0.0f);
            if (uniformSkinnedPbrHasHeightMap >= 0) GL.Uniform1(uniformSkinnedPbrHasHeightMap, 0.0f);

            int subMeshCount = localSubMeshIndexCounts != null && localSubMeshIndexCounts.Length > 0
                ? localSubMeshIndexCounts.Length
                : 1;

            var opaqueRanges = skinnedOpaqueRanges;
            var transparentRanges = skinnedTransparentRanges;
            opaqueRanges.Clear();
            transparentRanges.Clear();

            int flatOffset = 0;
            for (int i = 0; i < subMeshCount; i++)
            {
                int indexCount = localSubMeshIndexCounts != null && localSubMeshIndexCounts.Length > 0
                    ? localSubMeshIndexCounts[i]
                    : indices.Length;
                if (indexCount <= 0)
                {
                    continue;
                }
                if (flatOffset >= indices.Length)
                {
                    break;
                }

                indexCount = Math.Min(indexCount, indices.Length - flatOffset);
                var surface = localSurfaces != null && i < localSurfaces.Length ? localSurfaces[i] : null;
                bool isLiveOverridden = liveOverride != null
                    && (localSurfaces == null || MatchesSkinnedSurface(surface, liveOverride));

                int alphaMode = isLiveOverridden ? liveOverride!.AlphaMode : (surface?.AlphaMode ?? 0);
                float tintW = isLiveOverridden
                    ? liveOverride!.Tint.W
                    : (surface != null ? surface.BaseColor.W : 1f) * GetMaterialTint(i).W;

                bool isTransparent = alphaMode == 2
                    || tintW < 0.99f
                    || (alphaMode == 0 && surface == null && !isLiveOverridden
                        && IsSubMeshTransparent(i, previewSubMeshTextureMap, enableMaps ? localTextureHasAlpha : null, GetMaterialTint(i)));

                if (isTransparent)
                {
                    transparentRanges.Add((i, flatOffset, indexCount));
                }
                else
                {
                    opaqueRanges.Add((i, flatOffset, indexCount));
                }

                flatOffset += indexCount;
            }

            void DrawSkinnedSubMesh(int subMeshIndex, int offsetElements, int indexCount)
            {
                var surface = localSurfaces != null && subMeshIndex < localSurfaces.Length ? localSurfaces[subMeshIndex] : null;
                bool isLiveOverridden = liveOverride != null
                    && (localSurfaces == null || MatchesSkinnedSurface(surface, liveOverride));

                int origBaseTexId = ResolveSubMeshTextureId(localTextureIds, previewSubMeshTextureMap, subMeshIndex);
                int origNormalTexId = localNormalIds != null && (uint)subMeshIndex < (uint)localNormalIds.Length ? localNormalIds[subMeshIndex] : 0;
                int origMaskTexId = localMaskIds != null && (uint)subMeshIndex < (uint)localMaskIds.Length ? localMaskIds[subMeshIndex] : 0;
                int origEmissionTexId = localEmissionIds != null && (uint)subMeshIndex < (uint)localEmissionIds.Length ? localEmissionIds[subMeshIndex] : 0;
                int origDetailAlbedoTexId = localDetailAlbedoIds != null && (uint)subMeshIndex < (uint)localDetailAlbedoIds.Length ? localDetailAlbedoIds[subMeshIndex] : 0;
                int origDetailNormalTexId = localDetailNormalIds != null && (uint)subMeshIndex < (uint)localDetailNormalIds.Length ? localDetailNormalIds[subMeshIndex] : 0;
                int origHeightTexId = localHeightIds != null && (uint)subMeshIndex < (uint)localHeightIds.Length ? localHeightIds[subMeshIndex] : 0;

                var recon = (isLiveOverridden ? liveOverride?.Surface.Reconstructed : null) ?? surface?.ReconstructedMaterial;

                int effectiveBaseTexId = 0;
                int effectiveNormalTexId = 0;
                int effectiveMaskTexId = 0;
                int effectiveEmissionTexId = 0;
                int effectiveDetailAlbedoTexId = 0;
                int effectiveDetailNormalTexId = 0;
                int effectiveHeightTexId = 0;
                bool baseHasAlpha = false;

                if (enableMaps)
                {
                    if (isLiveOverridden)
                    {
                        effectiveBaseTexId = liveOverride!.BaseColorTextureMode switch
                        {
                            LiveTextureOverrideMode.Clear => 0,
                            LiveTextureOverrideMode.Replace => liveOverrideBaseTexId != 0 ? liveOverrideBaseTexId : origBaseTexId,
                            _ => origBaseTexId
                        };
                        baseHasAlpha = liveOverride.BaseColorTextureMode == LiveTextureOverrideMode.Replace && liveOverrideBaseTexId != 0
                            ? liveOverrideBaseHasAlpha
                            : (effectiveBaseTexId != 0 && IsSubMeshTransparent(subMeshIndex, previewSubMeshTextureMap, localTextureHasAlpha, Vector4.One));

                        effectiveNormalTexId = liveOverride.NormalTextureMode switch
                        {
                            LiveTextureOverrideMode.Clear => 0,
                            LiveTextureOverrideMode.Replace => liveOverrideNormalTexId != 0 ? liveOverrideNormalTexId : origNormalTexId,
                            _ => origNormalTexId
                        };
                        effectiveMaskTexId = liveOverride.MaskTextureMode switch
                        {
                            LiveTextureOverrideMode.Clear => 0,
                            LiveTextureOverrideMode.Replace => liveOverrideMaskTexId != 0 ? liveOverrideMaskTexId : origMaskTexId,
                            _ => origMaskTexId
                        };
                        effectiveEmissionTexId = liveOverride.EmissionTextureMode switch
                        {
                            LiveTextureOverrideMode.Clear => 0,
                            LiveTextureOverrideMode.Replace => liveOverrideEmissionTexId != 0 ? liveOverrideEmissionTexId : origEmissionTexId,
                            _ => origEmissionTexId
                        };
                        effectiveDetailAlbedoTexId = Services.Viewport.SceneDrawPlanner.TryResolveSecondaryTextureOverride(
                            liveOverride,
                            recon?.GetTextureBinding("DetailAlbedo")?.PropertyName,
                            Services.Scene3D.SceneMaterialResolver.DetailAlbedoTextureSlotOrder,
                            out var detAlbOv)
                            ? (detAlbOv != null ? (liveOverrideDetailAlbedoTexId != 0 ? liveOverrideDetailAlbedoTexId : origDetailAlbedoTexId) : 0)
                            : origDetailAlbedoTexId;
                        effectiveDetailNormalTexId = Services.Viewport.SceneDrawPlanner.TryResolveSecondaryTextureOverride(
                            liveOverride,
                            recon?.GetTextureBinding("DetailNormal")?.PropertyName,
                            Services.Scene3D.SceneMaterialResolver.DetailNormalTextureSlotOrder,
                            out var detNormOv)
                            ? (detNormOv != null ? (liveOverrideDetailNormalTexId != 0 ? liveOverrideDetailNormalTexId : origDetailNormalTexId) : 0)
                            : origDetailNormalTexId;
                        effectiveHeightTexId = Services.Viewport.SceneDrawPlanner.TryResolveSecondaryTextureOverride(
                            liveOverride,
                            recon?.GetTextureBinding("Height")?.PropertyName,
                            Services.Scene3D.SceneMaterialResolver.HeightTextureSlotOrder,
                            out var heightOv)
                            ? (heightOv != null ? (liveOverrideHeightTexId != 0 ? liveOverrideHeightTexId : origHeightTexId) : 0)
                            : origHeightTexId;
                    }
                    else
                    {
                        effectiveBaseTexId = origBaseTexId;
                        effectiveNormalTexId = origNormalTexId;
                        effectiveMaskTexId = origMaskTexId;
                        effectiveEmissionTexId = origEmissionTexId;
                        effectiveDetailAlbedoTexId = origDetailAlbedoTexId;
                        effectiveDetailNormalTexId = origDetailNormalTexId;
                        effectiveHeightTexId = origHeightTexId;
                        baseHasAlpha = effectiveBaseTexId != 0
                            && (surface?.PreserveAlpha ?? true)
                            && IsSubMeshTransparent(subMeshIndex, previewSubMeshTextureMap, localTextureHasAlpha, Vector4.One);
                    }
                }

                System.Numerics.Vector4 tint;
                if (isLiveOverridden)
                {
                    tint = liveOverride!.Tint;
                }
                else
                {
                    var baseTint = surface?.BaseColor ?? System.Numerics.Vector4.One;
                    var slotTint = GetMaterialTint(subMeshIndex);
                    tint = new System.Numerics.Vector4(
                        baseTint.X * slotTint.X,
                        baseTint.Y * slotTint.Y,
                        baseTint.Z * slotTint.Z,
                        baseTint.W * slotTint.W);
                }

                var uvScaleOffset = isLiveOverridden
                    ? liveOverride!.UvScaleOffset
                    : (surface?.UvScaleOffset ?? new System.Numerics.Vector4(1f, 1f, 0f, 0f));
                float metallic = isLiveOverridden ? liveOverride!.Metallic : (surface?.Metallic ?? 0f);
                float roughness = isLiveOverridden ? liveOverride!.Roughness : (surface?.Roughness ?? 0.65f);
                float alphaCutoff = isLiveOverridden ? liveOverride!.AlphaCutoff : (surface?.AlphaCutoff ?? 0.5f);
                int isUnlit = (isLiveOverridden ? liveOverride!.IsUnlit : (surface?.IsUnlit ?? false)) ? 1 : 0;
                int alphaMode = isLiveOverridden ? liveOverride!.AlphaMode : (surface?.AlphaMode ?? 0);
                var emissionColor = isLiveOverridden ? liveOverride!.EmissionColor : (surface?.EmissionColor ?? System.Numerics.Vector3.Zero);
                float normalScale = isLiveOverridden ? liveOverride!.NormalScale : (surface?.NormalScale ?? 1f);
                bool isDoubleSided = isLiveOverridden ? liveOverride!.IsDoubleSided : (surface?.IsDoubleSided ?? false);
                bool isToon = isLiveOverridden ? liveOverride!.IsToon : (surface?.IsToon ?? false);

                int maskPackingKind = 0;
                if (effectiveMaskTexId != 0)
                {
                    if (isLiveOverridden)
                    {
                        maskPackingKind = liveOverride!.MaskPackingKind > 0
                            ? liveOverride.MaskPackingKind
                            : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                                ? ((surface?.MaskPackingKind ?? 0) > 0 ? surface!.MaskPackingKind : 1)
                                : (surface?.MaskPackingKind ?? 0));
                    }
                    else
                    {
                        maskPackingKind = surface?.MaskPackingKind ?? 0;
                    }
                }

                BindSkinnedPbrTextureUnitInt(TextureUnit.Texture0, effectiveBaseTexId, uniformSkinnedPbrHasTexture);
                if (uniformSkinnedPbrAlphaTest >= 0) GL.Uniform1(uniformSkinnedPbrAlphaTest, (effectiveBaseTexId != 0 && baseHasAlpha) ? 1 : 0);

                BindSkinnedPbrTextureUnitFloat(TextureUnit.Texture1, effectiveNormalTexId, uniformSkinnedPbrHasNormalMap);
                if (uniformSkinnedPbrNormalScale >= 0) GL.Uniform1(uniformSkinnedPbrNormalScale, normalScale);

                BindSkinnedPbrTextureUnitFloat(TextureUnit.Texture2, maskPackingKind > 0 ? effectiveMaskTexId : 0, uniformSkinnedPbrHasMaskMap);
                if (uniformSkinnedPbrMaskPackingKind >= 0) GL.Uniform1(uniformSkinnedPbrMaskPackingKind, maskPackingKind);

                BindSkinnedPbrTextureUnitFloat(TextureUnit.Texture3, effectiveEmissionTexId, uniformSkinnedPbrHasEmissionMap);
                BindSkinnedPbrTextureUnitFloat(TextureUnit.Texture4, effectiveDetailAlbedoTexId, uniformSkinnedPbrHasDetailAlbedoMap);
                BindSkinnedPbrTextureUnitFloat(TextureUnit.Texture5, effectiveDetailNormalTexId, uniformSkinnedPbrHasDetailNormalMap);
                BindSkinnedPbrTextureUnitFloat(TextureUnit.Texture6, effectiveHeightTexId, uniformSkinnedPbrHasHeightMap);

                var liveSurface = isLiveOverridden && liveOverride != null
                    && (liveOverride.Surface.Reconstructed != null || !string.IsNullOrEmpty(liveOverride.Surface.ShaderName))
                    ? liveOverride.Surface
                    : null;

                static int EncodeNormalDesc(NormalMapDescriptor? desc) => desc == null
                    ? 0
                    : desc.Space == NormalMapSpace.ObjectSpace || desc.Encoding == NormalMapEncoding.ObjectSpaceRgb
                        ? 2
                        : 0;

                static bool ShouldFlipGreen(NormalMapDescriptor? desc)
                    => desc != null
                        && desc.Space != NormalMapSpace.ObjectSpace
                        && desc.Encoding != NormalMapEncoding.ObjectSpaceRgb
                        && desc.VerticalOrientation == NormalMapVerticalOrientation.DirectXNegativeY;

                static System.Numerics.Vector4 SafeSt(System.Numerics.Vector4 st)
                    => MathF.Abs(st.X) <= 1e-6f && MathF.Abs(st.Y) <= 1e-6f
                        ? new System.Numerics.Vector4(
                            1f,
                            1f,
                            float.IsFinite(st.Z) ? st.Z : 0f,
                            float.IsFinite(st.W) ? st.W : 0f)
                        : st;

                static System.Numerics.Vector4 BindingOrSt(MaterialTextureBinding? b, System.Numerics.Vector4? fallback)
                {
                    if (b != null) return SafeSt(new System.Numerics.Vector4(b.Scale.X, b.Scale.Y, b.Offset.X, b.Offset.Y));
                    return SafeSt(fallback ?? new System.Numerics.Vector4(1f, 1f, 0f, 0f));
                }

                static float SrgbCh(float c)
                {
                    float x = MathF.Max(c, 0f);
                    return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
                }

                var normalBinding = recon?.GetTextureBinding("Normal");
                var maskBinding = recon?.GetTextureBinding("MetallicRoughness")
                    ?? recon?.GetTextureBinding("MaskMap")
                    ?? recon?.GetTextureBinding("Occlusion")
                    ?? recon?.GetTextureBinding("Specular");
                var emBinding = recon?.GetTextureBinding("Emission");
                var baseBinding = recon?.GetTextureBinding("BaseColor");
                var detailAlbBinding = recon?.GetTextureBinding("DetailAlbedo");
                var detailNormBinding = recon?.GetTextureBinding("DetailNormal");
                var heightBinding = recon?.GetTextureBinding("Height");

                var normDesc = normalBinding?.NormalMap ?? surface?.NormalMapDescriptor;
                var detailNormDesc = detailNormBinding?.NormalMap ?? surface?.DetailNormalMapDescriptor;
                if (uniformSkinnedPbrNormalEncoding >= 0) GL.Uniform1(uniformSkinnedPbrNormalEncoding, EncodeNormalDesc(normDesc));
                if (uniformSkinnedPbrNormalFlipGreen >= 0) GL.Uniform1(uniformSkinnedPbrNormalFlipGreen, ShouldFlipGreen(normDesc) ? 1 : 0);
                if (uniformSkinnedPbrDetailNormalEncoding >= 0) GL.Uniform1(uniformSkinnedPbrDetailNormalEncoding, EncodeNormalDesc(detailNormDesc));
                if (uniformSkinnedPbrDetailNormalFlipGreen >= 0) GL.Uniform1(uniformSkinnedPbrDetailNormalFlipGreen, ShouldFlipGreen(detailNormDesc) ? 1 : 0);

                var nSt = BindingOrSt(normalBinding, surface?.NormalUvScaleOffset);
                var mSt = BindingOrSt(maskBinding, surface?.MaskUvScaleOffset);
                var eSt = BindingOrSt(emBinding, surface?.EmissionUvScaleOffset);
                var dSt = BindingOrSt(detailAlbBinding ?? detailNormBinding, surface?.DetailUvScaleOffset);
                var hSt = BindingOrSt(heightBinding, surface?.HeightUvScaleOffset);
                if (uniformSkinnedPbrNormalUvScaleOffset >= 0) GL.Uniform4(uniformSkinnedPbrNormalUvScaleOffset, nSt.X, nSt.Y, nSt.Z, nSt.W);
                if (uniformSkinnedPbrMaskUvScaleOffset >= 0) GL.Uniform4(uniformSkinnedPbrMaskUvScaleOffset, mSt.X, mSt.Y, mSt.Z, mSt.W);
                if (uniformSkinnedPbrEmissionUvScaleOffset >= 0) GL.Uniform4(uniformSkinnedPbrEmissionUvScaleOffset, eSt.X, eSt.Y, eSt.Z, eSt.W);
                if (uniformSkinnedPbrDetailUvScaleOffset >= 0) GL.Uniform4(uniformSkinnedPbrDetailUvScaleOffset, dSt.X, dSt.Y, dSt.Z, dSt.W);
                if (uniformSkinnedPbrHeightUvScaleOffset >= 0) GL.Uniform4(uniformSkinnedPbrHeightUvScaleOffset, hSt.X, hSt.Y, hSt.Z, hSt.W);

                int baseUsesUv1 = ((baseBinding?.UvChannel ?? surface?.BaseUvChannel ?? 0) == 1) ? 1 : 0;
                int detailUsesUv1 = ((detailAlbBinding?.UvChannel ?? detailNormBinding?.UvChannel ?? surface?.DetailUvChannel ?? 0) == 1) ? 1 : 0;
                if (uniformSkinnedPbrBaseUsesUv1 >= 0) GL.Uniform1(uniformSkinnedPbrBaseUsesUv1, baseUsesUv1);
                if (uniformSkinnedPbrDetailUsesUv1 >= 0) GL.Uniform1(uniformSkinnedPbrDetailUsesUv1, detailUsesUv1);

                int effectiveMaskKindForSmoothness = isLiveOverridden
                    ? (liveOverride!.MaskPackingKind > 0 ? liveOverride.MaskPackingKind : (surface?.MaskPackingKind ?? 0))
                    : (surface?.MaskPackingKind ?? 0);
                bool smoothFromAlpha = (recon != null && recon.SmoothnessTextureChannel == 1)
                    || (surface?.SmoothnessFromAlbedoAlpha ?? false)
                    || effectiveMaskKindForSmoothness == 9;
                if (uniformSkinnedPbrSmoothnessFromAlbedoAlpha >= 0) GL.Uniform1(uniformSkinnedPbrSmoothnessFromAlbedoAlpha, smoothFromAlpha ? 1 : 0);

                float occStrength = liveSurface != null ? liveSurface.OcclusionStrength : (surface?.OcclusionStrength ?? 1f);
                if (uniformSkinnedPbrOcclusionStrength >= 0) GL.Uniform1(uniformSkinnedPbrOcclusionStrength, Math.Clamp(occStrength, 0f, 1f));

                var metRemap = liveSurface != null ? new System.Numerics.Vector2(liveSurface.MetallicRemapMin, liveSurface.MetallicRemapMax) : (surface?.MetallicRemap ?? new System.Numerics.Vector2(0f, 1f));
                var aoRemap = liveSurface != null ? new System.Numerics.Vector2(liveSurface.AoRemapMin, liveSurface.AoRemapMax) : (surface?.AoRemap ?? new System.Numerics.Vector2(0f, 1f));
                var smRemap = liveSurface != null ? new System.Numerics.Vector2(liveSurface.SmoothnessRemapMin, liveSurface.SmoothnessRemapMax) : (surface?.SmoothnessRemap ?? new System.Numerics.Vector2(0f, 1f));
                if (uniformSkinnedPbrMetallicRemap >= 0) GL.Uniform2(uniformSkinnedPbrMetallicRemap, metRemap.X, metRemap.X == 0f && metRemap.Y == 0f ? 1f : metRemap.Y);
                if (uniformSkinnedPbrAoRemap >= 0) GL.Uniform2(uniformSkinnedPbrAoRemap, aoRemap.X, aoRemap.X == 0f && aoRemap.Y == 0f ? 1f : aoRemap.Y);
                if (uniformSkinnedPbrSmoothnessRemap >= 0) GL.Uniform2(uniformSkinnedPbrSmoothnessRemap, smRemap.X, smRemap.X == 0f && smRemap.Y == 0f ? 1f : smRemap.Y);

                bool isSpec = liveSurface != null
                    ? (liveSurface.Workflow == MaterialPbrWorkflow.SpecularGlossiness || recon?.Workflow == MaterialPbrWorkflow.SpecularGlossiness)
                    : (surface?.IsSpecularWorkflow ?? false);
                var specCol = liveSurface != null ? liveSurface.SpecularColor : (surface?.SpecularColor ?? new System.Numerics.Vector3(0.2f, 0.2f, 0.2f));
                var sssCol = surface?.SubsurfaceColor ?? System.Numerics.Vector3.One;
                if (uniformSkinnedPbrIsSpecularWorkflow >= 0) GL.Uniform1(uniformSkinnedPbrIsSpecularWorkflow, isSpec ? 1 : 0);
                if (uniformSkinnedPbrSpecularColorLinear >= 0) GL.Uniform3(uniformSkinnedPbrSpecularColorLinear, SrgbCh(specCol.X), SrgbCh(specCol.Y), SrgbCh(specCol.Z));

                float detailAlbScale = recon != null
                    ? AssetStudio.Avalonia.Services.Scene3D.SceneMaterialResolver.ResolveDetailAlbedoScale(recon, floatMap: null, surface?.DetailAlbedoScale ?? 1f)
                    : (surface?.DetailAlbedoScale ?? 1f);
                if (uniformSkinnedPbrDetailAlbedoScale >= 0) GL.Uniform1(uniformSkinnedPbrDetailAlbedoScale, detailAlbScale);
                if (uniformSkinnedPbrDetailNormalScale >= 0) GL.Uniform1(uniformSkinnedPbrDetailNormalScale, recon?.DetailNormal ?? surface?.DetailNormalScale ?? 1f);
                if (uniformSkinnedPbrHeightScale >= 0) GL.Uniform1(uniformSkinnedPbrHeightScale, recon?.Height ?? surface?.HeightScale ?? 0f);
                if (uniformSkinnedPbrParallaxScale >= 0) GL.Uniform1(uniformSkinnedPbrParallaxScale, recon?.Parallax ?? surface?.ParallaxScale ?? 0f);
                if (uniformSkinnedPbrClearCoat >= 0) GL.Uniform1(uniformSkinnedPbrClearCoat, Math.Clamp(liveSurface?.ClearCoat ?? surface?.ClearCoat ?? 0f, 0f, 1f));
                if (uniformSkinnedPbrClearCoatRoughness >= 0) GL.Uniform1(uniformSkinnedPbrClearCoatRoughness, Math.Clamp(liveSurface?.ClearCoatRoughness ?? surface?.ClearCoatRoughness ?? 0.15f, 0.04f, 1f));
                if (uniformSkinnedPbrAnisotropy >= 0) GL.Uniform1(uniformSkinnedPbrAnisotropy, Math.Clamp(recon?.Anisotropy ?? surface?.Anisotropy ?? 0f, -1f, 1f));
                if (uniformSkinnedPbrTransmission >= 0) GL.Uniform1(uniformSkinnedPbrTransmission, Math.Clamp(liveSurface?.Transmission ?? surface?.Transmission ?? 0f, 0f, 1f));
                float iorVal = liveSurface?.Ior ?? surface?.Ior ?? 1.5f;
                if (uniformSkinnedPbrIor >= 0) GL.Uniform1(uniformSkinnedPbrIor, iorVal > 1f ? iorVal : 1.5f);
                if (uniformSkinnedPbrSubsurfaceMask >= 0) GL.Uniform1(uniformSkinnedPbrSubsurfaceMask, Math.Clamp(recon?.SubsurfaceScattering ?? surface?.SubsurfaceMask ?? 0f, 0f, 1f));
                if (uniformSkinnedPbrSubsurfaceColorLinear >= 0) GL.Uniform3(uniformSkinnedPbrSubsurfaceColorLinear, SrgbCh(sssCol.X), SrgbCh(sssCol.Y), SrgbCh(sssCol.Z));

                if (uniformSkinnedPbrTint >= 0) GL.Uniform4(uniformSkinnedPbrTint, tint.X, tint.Y, tint.Z, tint.W);
                if (uniformSkinnedPbrUvScaleOffset >= 0) GL.Uniform4(uniformSkinnedPbrUvScaleOffset, uvScaleOffset.X, uvScaleOffset.Y, uvScaleOffset.Z, uvScaleOffset.W);
                if (uniformSkinnedPbrMetallic >= 0) GL.Uniform1(uniformSkinnedPbrMetallic, metallic);
                if (uniformSkinnedPbrRoughness >= 0) GL.Uniform1(uniformSkinnedPbrRoughness, roughness);
                if (uniformSkinnedPbrAlphaCutoff >= 0) GL.Uniform1(uniformSkinnedPbrAlphaCutoff, alphaCutoff);
                if (uniformSkinnedPbrIsUnlit >= 0) GL.Uniform1(uniformSkinnedPbrIsUnlit, isUnlit);
                if (uniformSkinnedPbrAlphaMode >= 0) GL.Uniform1(uniformSkinnedPbrAlphaMode, alphaMode);
                if (uniformSkinnedPbrEmissionColor >= 0) GL.Uniform3(uniformSkinnedPbrEmissionColor, emissionColor.X, emissionColor.Y, emissionColor.Z);
                if (uniformSkinnedPbrIsDoubleSided >= 0) GL.Uniform1(uniformSkinnedPbrIsDoubleSided, isDoubleSided ? 1.0f : 0.0f);
                if (uniformSkinnedPbrIsToon >= 0) GL.Uniform1(uniformSkinnedPbrIsToon, isToon ? 1.0f : 0.0f);

                bool canCullBack = !isDoubleSided && surface != null && alphaMode == 0 && !baseHasAlpha;
                if (canCullBack)
                {
                    var m3 = new OpenTK.Mathematics.Matrix3(modelMatrixData);
                    GL.FrontFace(m3.Determinant < 0f ? FrontFaceDirection.Cw : FrontFaceDirection.Ccw);
                    GL.CullFace(CullFaceMode.Back);
                    GL.Enable(EnableCap.CullFace);
                }
                else
                {
                    GL.FrontFace(FrontFaceDirection.Ccw);
                    GL.Disable(EnableCap.CullFace);
                }

                GL.DrawElements(PrimitiveType.Triangles, indexCount, DrawElementsType.UnsignedInt, (IntPtr)(offsetElements * 4));
            }

            try
            {
                GL.DepthMask(true);
                for (int i = 0; i < opaqueRanges.Count; i++)
                {
                    var r = opaqueRanges[i];
                    DrawSkinnedSubMesh(r.SubMeshIndex, r.OffsetElements, r.IndexCount);
                }

                if (transparentRanges.Count > 0)
                {
                    GL.DepthMask(opaqueRanges.Count == 0);
                    GL.Enable(EnableCap.PolygonOffsetFill);
                    GL.PolygonOffset(-1.0f, -1.0f);

                    for (int i = 0; i < transparentRanges.Count; i++)
                    {
                        var r = transparentRanges[i];
                        DrawSkinnedSubMesh(r.SubMeshIndex, r.OffsetElements, r.IndexCount);
                    }

                    GL.Disable(EnableCap.PolygonOffsetFill);
                    GL.DepthMask(true);
                }
            }
            finally
            {
                GL.FrontFace(FrontFaceDirection.Ccw);
                GL.Disable(EnableCap.CullFace);
                for (int unit = 6; unit >= 0; unit--)
                {
                    GL.ActiveTexture(TextureUnit.Texture0 + unit);
                    GL.BindTexture(TextureTarget.Texture2D, 0);
                }
            }
        }

        private static void BindSkinnedPbrTextureUnitInt(TextureUnit unit, int textureId, int hasFlagLoc)
        {
            if (textureId != 0)
            {
                GL.ActiveTexture(unit);
                GL.BindTexture(TextureTarget.Texture2D, textureId);
                if (hasFlagLoc >= 0) GL.Uniform1(hasFlagLoc, 1);
            }
            else
            {
                if (hasFlagLoc >= 0) GL.Uniform1(hasFlagLoc, 0);
            }
        }

        private static void BindSkinnedPbrTextureUnitFloat(TextureUnit unit, int textureId, int hasFlagLoc)
        {
            if (textureId != 0)
            {
                GL.ActiveTexture(unit);
                GL.BindTexture(TextureTarget.Texture2D, textureId);
                if (hasFlagLoc >= 0) GL.Uniform1(hasFlagLoc, 1.0f);
            }
            else
            {
                if (hasFlagLoc >= 0) GL.Uniform1(hasFlagLoc, 0.0f);
            }
        }

        private void ClearPendingTextureUploads()
        {
            lock (textureLock)
            {
                pendingTextureData = null;
                pendingTextureWidth = 0;
                pendingTextureHeight = 0;
                pendingTextureIsBgra = false;
                hasPendingTexture = false;
                pendingSubMeshTextures = null;
                pendingSubMeshTexWidths = null;
                pendingSubMeshTexHeights = null;
                pendingSubMeshTextureMap = null;
                hasPendingSubMeshTextures = false;
                pendingSkinnedSecondaryMaps = null;
                hasPendingSkinnedSecondaryMaps = false;
                pendingClearSkinnedPbrTextures = true;
                pendingSkinnedExtendedMaps = null;
                hasPendingSkinnedExtendedMaps = false;
                pendingClearSkinnedExtendedTextures = true;
            }
            skinnedSubMeshSurfaces = null;
            cachedSkinnedSecondaryMaps = null;
            cachedSkinnedExtendedMaps = null;
            originalMaterialPbrPayload = null;
            ClearCachedSingleLivePbrTextures();
        }

        private bool HasPreviewTexture()
        {
            return previewTextureId != 0
                || previewTextureIds?.Any(id => id != 0) == true
                || (isUnifiedAssetPreviewMode && _sceneTextures.Ids?.Any(id => id != 0) == true);
        }

        private void DeleteBasePreviewTextures()
        {
            if (previewTextureId != 0)
            {
                GL.DeleteTexture(previewTextureId);
                previewTextureId = 0;
            }

            if (previewTextureIds != null)
            {
                foreach (var id in previewTextureIds)
                {
                    if (id != 0)
                    {
                        GL.DeleteTexture(id);
                    }
                }
                previewTextureIds = null;
            }

            previewSubMeshTextureMap = null;
            previewTextureHasAlpha = null;
            skinnedBaseTexHasMipmaps = null;
        }

        private void DeleteSkinnedSecondaryTextures()
        {
            DeleteTextureArray(ref skinnedNormalTexIds);
            DeleteTextureArray(ref skinnedMaskTexIds);
            DeleteTextureArray(ref skinnedEmissionTexIds);
        }

        private void DeleteSkinnedExtendedTextures()
        {
            DeleteTextureArray(ref skinnedDetailAlbedoTexIds);
            DeleteTextureArray(ref skinnedDetailNormalTexIds);
            DeleteTextureArray(ref skinnedHeightTexIds);
        }

        private void DeleteSkinnedPbrTextures()
        {
            DeleteSkinnedSecondaryTextures();
            DeleteSkinnedExtendedTextures();
        }

        private static void DeleteTextureArray(ref int[]? textureIds)
        {
            if (textureIds == null)
            {
                return;
            }

            for (int i = 0; i < textureIds.Length; i++)
            {
                if (textureIds[i] != 0)
                {
                    GL.DeleteTexture(textureIds[i]);
                }
            }
            textureIds = null;
        }

        private void DeletePreviewTextures()
        {
            DeleteBasePreviewTextures();
            DeleteSkinnedPbrTextures();
        }

        private static void DeleteTextureIfCreated(ref int textureId)
        {
            if (textureId != 0)
            {
                GL.DeleteTexture(textureId);
                textureId = 0;
            }
        }

        private Vector4 GetMaterialTint(int materialIndex)
        {
            var tints = materialTintOverrides;
            if (tints != null && materialIndex >= 0 && materialIndex < tints.Length)
            {
                return tints[materialIndex];
            }

            return Vector4.One;
        }

        private static void SetMaterialTint(int uniformLocation, Vector4 tint)
        {
            if (uniformLocation >= 0)
            {
                GL.Uniform4(uniformLocation, tint.X, tint.Y, tint.Z, tint.W);
            }
        }
    }
}
