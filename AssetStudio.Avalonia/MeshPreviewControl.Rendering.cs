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

        private Scene3DResolvedSurface[]? skinnedSubMeshSurfaces;
        private int[]? skinnedNormalTexIds;
        private int[]? skinnedMaskTexIds;
        private int[]? skinnedEmissionTexIds;
        private List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? pendingSkinnedSecondaryMaps;
        private List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? cachedSkinnedSecondaryMaps;
        private bool hasPendingSkinnedSecondaryMaps;
        private bool pendingClearSkinnedPbrTextures;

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

        public void SetMaterialPbrPreview(MaterialPbrPreviewPayload payload)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));

            var effectiveMask = payload.MaskOrMetallicRoughness ?? payload.Occlusion;
            bool hasBaseTex = payload.BaseColor != null && payload.BaseColor.Width > 0 && payload.BaseColor.Height > 0 && payload.BaseColor.RgbaBytes is { Length: > 0 };
            bool hasNormalTex = payload.Normal != null && payload.Normal.Width > 0 && payload.Normal.Height > 0 && payload.Normal.RgbaBytes is { Length: > 0 };
            bool hasMaskTex = effectiveMask != null && effectiveMask.Width > 0 && effectiveMask.Height > 0 && effectiveMask.RgbaBytes is { Length: > 0 };
            bool hasEmissionTex = payload.Emission != null && payload.Emission.Width > 0 && payload.Emission.Height > 0 && payload.Emission.RgbaBytes is { Length: > 0 };
            var inferredAlphaMode = Scene3DSceneBuilder.InferSceneAlphaMode(payload.Surface, payload.Surface.MaterialName, payload.Surface.ShaderName);
            bool baseHasAlpha = hasBaseTex && inferredAlphaMode != MaterialPbrAlphaMode.Opaque && HasTransparentPixels(payload.BaseColor!.RgbaBytes);

            var snapshot = UnifiedSingleAssetSceneBuilder.BuildMaterialSphereSnapshot(
                surface: payload.Surface,
                materialSourceFileName: payload.MaterialSourceFileName,
                materialPathId: payload.MaterialPathId,
                hasBaseColorTexture: hasBaseTex,
                hasNormalTexture: hasNormalTex,
                hasMaskTexture: hasMaskTex,
                hasEmissionTexture: hasEmissionTex,
                baseColorHasAlpha: baseHasAlpha,
                materialAssetId: payload.MaterialAssetId,
                diffusionProfile: payload.DiffusionProfile);

            var initialTextures = new List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>(4);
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

            var effectiveMask = payload.MaskOrMetallicRoughness ?? payload.Occlusion;
            var origMask = orig?.MaskOrMetallicRoughness ?? orig?.Occlusion;

            var (baseMode, baseLiveTex) = ResolveSingleLivePbrChannel(
                payload.BaseColor, orig?.BaseColor, ref cachedLivePbrBaseSource, ref cachedLivePbrBaseConverted);
            var (normalMode, normalLiveTex) = ResolveSingleLivePbrChannel(
                payload.Normal, orig?.Normal, ref cachedLivePbrNormalSource, ref cachedLivePbrNormalConverted);
            var (maskMode, maskLiveTex) = ResolveSingleLivePbrChannel(
                effectiveMask, origMask, ref cachedLivePbrMaskSource, ref cachedLivePbrMaskConverted);
            var (emissionMode, emissionLiveTex) = ResolveSingleLivePbrChannel(
                payload.Emission, orig?.Emission, ref cachedLivePbrEmissionSource, ref cachedLivePbrEmissionConverted);

            bool hasEffectiveBase = baseMode == LiveTextureOverrideMode.Replace
                || (baseMode == LiveTextureOverrideMode.KeepOriginal && orig?.BaseColor != null);
            bool hasEffectiveNormal = normalMode == LiveTextureOverrideMode.Replace
                || (normalMode == LiveTextureOverrideMode.KeepOriginal && orig?.Normal != null);
            bool hasEffectiveMask = maskMode == LiveTextureOverrideMode.Replace
                || (maskMode == LiveTextureOverrideMode.KeepOriginal && origMask != null);
            bool hasEffectiveEmission = emissionMode == LiveTextureOverrideMode.Replace
                || (emissionMode == LiveTextureOverrideMode.KeepOriginal && orig?.Emission != null);

            var resolved = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
                pbr: payload.Surface,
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
                Surface = payload.Surface,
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
                EmissionTexture = emissionLiveTex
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
        }

        protected override void OnOpenGlRender(GlInterface gl, int fb)
        {
            try
            {
                TryCleanupPendingScene3DGpuResources();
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
            List<byte[]?>? subTexBytes = null;
            List<int>? subTexW = null;
            List<int>? subTexH = null;
            int[]? subTexMap = null;
            List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? secondaryMaps = null;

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
                DeleteSkinnedPbrTextures();
            }

            if (updateSkinnedPbr && secondaryMaps != null && secondaryMaps.Count > 0)
            {
                DeleteSkinnedPbrTextures();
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

                        if (entry.NormalRgba != null && entry.NormalW > 0 && entry.NormalH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedNormalTexIds[entry.SlotIndex]);
                            skinnedNormalTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.NormalRgba, entry.NormalW, entry.NormalH);
                        }

                        if (entry.MaskRgba != null && entry.MaskW > 0 && entry.MaskH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedMaskTexIds[entry.SlotIndex]);
                            skinnedMaskTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.MaskRgba, entry.MaskW, entry.MaskH);
                        }

                        if (entry.EmissionRgba != null && entry.EmissionW > 0 && entry.EmissionH > 0)
                        {
                            DeleteTextureIfCreated(ref skinnedEmissionTexIds[entry.SlotIndex]);
                            skinnedEmissionTexIds[entry.SlotIndex] = UploadSkinnedSecondaryTexture(entry.EmissionRgba, entry.EmissionW, entry.EmissionH);
                        }
                    }

                    GL.BindTexture(TextureTarget.Texture2D, 0);
                    uploadedAny = true;
                }
            }

            if (!updateTex || subTexBytes == null)
            {
                return uploadedAny;
            }

            DeleteBasePreviewTextures();

            previewTextureIds = new int[subTexBytes.Count];
            previewTextureHasAlpha = new bool[subTexBytes.Count];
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
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, tw, th, 0, uploadPixelFormat, PixelType.UnsignedByte, tBytes);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            }

            GL.BindTexture(TextureTarget.Texture2D, 0);
            vao = 0;
            return true;
        }

        private static int UploadSkinnedSecondaryTexture(byte[] rgbaBytes, int width, int height)
        {
            if (rgbaBytes == null || width <= 0 || height <= 0 || rgbaBytes.Length < width * height * 4)
            {
                return 0;
            }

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
            GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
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
            if (uniformSkinnedPbrBaseMap >= 0) GL.Uniform1(uniformSkinnedPbrBaseMap, 0);
            if (uniformSkinnedPbrNormalMap >= 0) GL.Uniform1(uniformSkinnedPbrNormalMap, 1);
            if (uniformSkinnedPbrMaskMap >= 0) GL.Uniform1(uniformSkinnedPbrMaskMap, 2);
            if (uniformSkinnedPbrEmissionMap >= 0) GL.Uniform1(uniformSkinnedPbrEmissionMap, 3);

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

                int effectiveBaseTexId = 0;
                int effectiveNormalTexId = 0;
                int effectiveMaskTexId = 0;
                int effectiveEmissionTexId = 0;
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
                    }
                    else
                    {
                        effectiveBaseTexId = origBaseTexId;
                        effectiveNormalTexId = origNormalTexId;
                        effectiveMaskTexId = origMaskTexId;
                        effectiveEmissionTexId = origEmissionTexId;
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

                // Single-asset Avatar / AnimationClip previews keep backface culling off so thin cloth, hair,
                // and mirrored bone parts never turn see-through or inside-out (matching CCW OpenGL winding).
                GL.FrontFace(FrontFaceDirection.Ccw);
                GL.Disable(EnableCap.CullFace);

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
                for (int unit = 3; unit >= 0; unit--)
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
            }
            skinnedSubMeshSurfaces = null;
            cachedSkinnedSecondaryMaps = null;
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
        }

        private void DeleteSkinnedPbrTextures()
        {
            DeleteTextureArray(ref skinnedNormalTexIds);
            DeleteTextureArray(ref skinnedMaskTexIds);
            DeleteTextureArray(ref skinnedEmissionTexIds);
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
