#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AssetStudio.Editing;
using AssetStudio.Live2D;

namespace AssetStudio.Avalonia.Services
{
    public sealed record Live2DGuiExportSummary(
        int ModelCount,
        int MotionCount,
        int ExpressionCount,
        int PhysicsCount,
        ExportOutcomeStatus Status,
        string? ReportPath,
        string StatusMessage);

    public sealed record TextAssetEditCopyResult(
        string EditedFilePath,
        string BackupFilePath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        string? SerializedEntryName,
        long PathId,
        int ReplacementByteCount,
        UnityFsCompressionMode CompressionMode = UnityFsCompressionMode.None,
        AddressablesCatalogUpdateResult? CatalogUpdate = null);

    public sealed record Texture2DEditCopyResult(
        string EditedFilePath,
        string BackupFilePath,
        string? SidecarResSPath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        string? SerializedEntryName,
        long PathId,
        int Width,
        int Height,
        TextureFormat Format,
        int MipCount,
        bool IsStreamed,
        UnityFsCompressionMode CompressionMode,
        AddressablesCatalogUpdateResult? CatalogUpdate = null);

    public sealed record MonoBehaviourEditCopyResult(
        string EditedFilePath,
        string BackupFilePath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        string? SerializedEntryName,
        long PathId,
        int PatchedFieldCount,
        UnityFsCompressionMode CompressionMode,
        AddressablesCatalogUpdateResult? CatalogUpdate = null);

    public sealed record MeshEditCopyResult(
        string EditedFilePath,
        string BackupFilePath,
        string? SidecarResSPath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        string? SerializedEntryName,
        long PathId,
        int VertexCount,
        int TriangleCount,
        int SubMeshCount,
        bool IsStreamed,
        UnityFsCompressionMode CompressionMode,
        AddressablesCatalogUpdateResult? CatalogUpdate = null);

    public sealed record MaterialEditCopyResult(
        string EditedFilePath,
        string BackupFilePath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        string? SerializedEntryName,
        long PathId,
        int PatchedPropertyCount,
        UnityFsCompressionMode CompressionMode,
        AddressablesCatalogUpdateResult? CatalogUpdate = null);

    public sealed record AudioClipEditCopyResult(
        string EditedFilePath,
        string BackupFilePath,
        string? SidecarResourcePath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        string? SerializedEntryName,
        long PathId,
        int Channels,
        int Frequency,
        int BitsPerSample,
        float LengthSeconds,
        AudioCompressionFormat CompressionFormat,
        bool IsStreamed,
        UnityFsCompressionMode CompressionMode,
        AddressablesCatalogUpdateResult? CatalogUpdate = null);

    public sealed record AnimationClipEditCopyResult(
        string EditedFilePath,
        string BackupFilePath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        string? SerializedEntryName,
        long PathId,
        string ClipName,
        float SampleRate,
        float DurationSeconds,
        int CurveCount,
        UnityFsCompressionMode CompressionMode,
        AddressablesCatalogUpdateResult? CatalogUpdate = null);

    public sealed record ExternalTypeTreeLoadSummary(
        string SourcePath,
        int LoadedEntryCount,
        int TotalExternalSchemaEntries);

    /// <summary>
    /// Pure (non-Avalonia) bridge service exposing core Live2D export and verified copy-editing
    /// workflows (TextAsset, Texture2D, MonoBehaviour, LZ4/LZ4HC UnityFS repacking, Addressables catalog CRC/size updates)
    /// to both MainWindow and headless MVVM tests.
    /// </summary>
    public static class GuiFeatureBridgeService
    {
        public const int MaxTextAssetEditBytes = 128 * 1024 * 1024;

        public static Live2DGuiExportSummary ExportLive2DModels(
            IReadOnlyList<SerializedFile> assetsFiles,
            string outputDirectory,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(assetsFiles);
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
            }

            string fullOutput = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullOutput);

            var result = Live2DExporter.ExportModels(assetsFiles, fullOutput, cancellationToken);
            string? reportPath = null;
            if (result.Models.Count > 0 || result.Report.Diagnostics.Count > 0)
            {
                reportPath = Path.Combine(fullOutput, "live2d_export_report.json");
                result.Report.WriteJson(reportPath);
            }

            int motions = result.Models.Sum(static m => m.MotionPaths.Count);
            int expressions = result.Models.Sum(static m => m.ExpressionPaths.Count);
            int physics = result.Models.Count(static m => !string.IsNullOrWhiteSpace(m.PhysicsPath));

            string message = result.Models.Count == 0
                ? "No Live2D Cubism (.moc3) models were found in the loaded files."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Exported {result.Models.Count} Live2D model(s) ({motions} motion(s), {expressions} expression(s), {physics} physics file(s)) — status: {result.Report.Status}.");

            return new Live2DGuiExportSummary(
                ModelCount: result.Models.Count,
                MotionCount: motions,
                ExpressionCount: expressions,
                PhysicsCount: physics,
                Status: result.Report.Status,
                ReportPath: reportPath,
                StatusMessage: message);
        }

        public static TextAssetEditCopyResult CreateVerifiedTextAssetEditedCopy(
            string sourceFilePath,
            string? serializedEntryName,
            long pathId,
            string replacementFilePath,
            string destinationRootDirectory,
            CancellationToken cancellationToken = default,
            UnityFsCompressionMode compression = UnityFsCompressionMode.None,
            string? catalogPath = null)
        {
            ValidateCommonPaths(sourceFilePath, destinationRootDirectory);
            if (string.IsNullOrWhiteSpace(replacementFilePath))
            {
                throw new ArgumentException("Replacement file path is required.", nameof(replacementFilePath));
            }

            cancellationToken.ThrowIfCancellationRequested();

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullReplacement = Path.GetFullPath(replacementFilePath);
            string fullDestinationRoot = Path.GetFullPath(destinationRootDirectory);

            if (!File.Exists(fullSource)) throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);
            if (!File.Exists(fullReplacement)) throw new FileNotFoundException($"Replacement file not found: '{fullReplacement}'.", fullReplacement);

            Directory.CreateDirectory(fullDestinationRoot);

            bool isBundle = ProbeIsUnityFsBundle(fullSource);
            if (isBundle && string.IsNullOrWhiteSpace(serializedEntryName))
            {
                throw new InvalidDataException("UnityFS bundle editing requires the serialized entry name containing the TextAsset.");
            }

            byte[] replacementBytes;
            using (var replacementStream = File.Open(fullReplacement, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (replacementStream.Length > MaxTextAssetEditBytes)
                {
                    throw new NotSupportedException("Replacement file must be at most 128 MiB.");
                }
                replacementBytes = new byte[checked((int)replacementStream.Length)];
                replacementStream.ReadExactly(replacementBytes);
            }

            string sourceFileName = Path.GetFileName(fullSource);
            string outputDir = AllocateUniqueEditDirectory(fullDestinationRoot, "edited", sourceFileName, pathId);
            string stagingDir = Path.Combine(fullDestinationRoot, $".assetstudio-edit-{Guid.NewGuid():N}");
            string stagedEdited = Path.Combine(stagingDir, sourceFileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(stagingDir);

            bool committed = false;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(fullSource, stagedBackup);
                cancellationToken.ThrowIfCancellationRequested();

                if (isBundle)
                {
                    BundleTextAssetEditor.WriteRepackedCopy(stagedBackup, serializedEntryName!, pathId, replacementBytes, stagedEdited, compression);
                }
                else
                {
                    TextAssetEditor.WriteEditedCopy(stagedBackup, pathId, replacementBytes, stagedEdited);
                }

                if (isBundle && !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
                {
                    string stagedCatalog = Path.Combine(stagingDir, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, stagedEdited, stagedCatalog);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingDir, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(outputDir, sourceFileName);
            return new TextAssetEditCopyResult(
                EditedFilePath: finalEdited,
                BackupFilePath: finalEdited + ".bak",
                OutputDirectory: outputDir,
                IsUnityFsBundle: isBundle,
                SerializedEntryName: isBundle ? serializedEntryName : null,
                PathId: pathId,
                ReplacementByteCount: replacementBytes.Length,
                CompressionMode: isBundle ? compression : UnityFsCompressionMode.None,
                CatalogUpdate: RelocateCatalogResult(catalogResult, outputDir));
        }

        public static Texture2DEditCopyResult CreateVerifiedTexture2DEditedCopy(
            string sourceFilePath,
            string? serializedEntryName,
            long pathId,
            string replacementImagePath,
            string destinationRootDirectory,
            bool generateMipmaps = false,
            bool? writeToStreamedResS = null,
            UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
            string? catalogPath = null,
            CancellationToken cancellationToken = default)
        {
            ValidateCommonPaths(sourceFilePath, destinationRootDirectory);
            if (string.IsNullOrWhiteSpace(replacementImagePath))
            {
                throw new ArgumentException("Replacement image path is required.", nameof(replacementImagePath));
            }

            cancellationToken.ThrowIfCancellationRequested();

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullDestinationRoot = Path.GetFullPath(destinationRootDirectory);
            if (!File.Exists(fullSource)) throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);

            Directory.CreateDirectory(fullDestinationRoot);
            bool isBundle = ProbeIsUnityFsBundle(fullSource);
            if (isBundle && string.IsNullOrWhiteSpace(serializedEntryName))
            {
                throw new InvalidDataException("UnityFS bundle editing requires the serialized entry name containing the Texture2D.");
            }

            var spec = Texture2DImageLoader.LoadFromImageFile(replacementImagePath, generateMipmaps, writeToStreamedResS);
            string sourceFileName = Path.GetFileName(fullSource);
            string outputDir = AllocateUniqueEditDirectory(fullDestinationRoot, "edited_tex", sourceFileName, pathId);
            string stagingDir = Path.Combine(fullDestinationRoot, $".assetstudio-edit-{Guid.NewGuid():N}");
            string stagedEdited = Path.Combine(stagingDir, sourceFileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(stagingDir);

            bool committed = false;
            Texture2DEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(fullSource, stagedBackup);
                cancellationToken.ThrowIfCancellationRequested();

                editResult = isBundle
                    ? Texture2DEditor.WriteBundleEditedCopy(stagedBackup, serializedEntryName!, pathId, spec, stagedEdited, compression)
                    : Texture2DEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (isBundle && !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
                {
                    string stagedCatalog = Path.Combine(stagingDir, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, stagedEdited, stagedCatalog);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingDir, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(outputDir, sourceFileName);
            string? finalSidecar = !isBundle && !string.IsNullOrEmpty(editResult.SidecarResSPath)
                ? Path.Combine(outputDir, Path.GetFileName(editResult.SidecarResSPath))
                : editResult.SidecarResSPath;

            return new Texture2DEditCopyResult(
                EditedFilePath: finalEdited,
                BackupFilePath: finalEdited + ".bak",
                SidecarResSPath: finalSidecar,
                OutputDirectory: outputDir,
                IsUnityFsBundle: isBundle,
                SerializedEntryName: isBundle ? serializedEntryName : null,
                PathId: pathId,
                Width: editResult.Width,
                Height: editResult.Height,
                Format: editResult.Format,
                MipCount: editResult.MipCount,
                IsStreamed: editResult.IsStreamed,
                CompressionMode: isBundle ? compression : UnityFsCompressionMode.None,
                CatalogUpdate: RelocateCatalogResult(catalogResult, outputDir));
        }

        public static MonoBehaviourEditCopyResult CreateVerifiedMonoBehaviourEditedCopy(
            string sourceFilePath,
            string? serializedEntryName,
            long pathId,
            IReadOnlyList<MonoBehaviourFieldPatch> patches,
            string destinationRootDirectory,
            UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
            string? catalogPath = null,
            CancellationToken cancellationToken = default)
        {
            ValidateCommonPaths(sourceFilePath, destinationRootDirectory);
            if (patches == null || patches.Count == 0)
            {
                throw new ArgumentException("At least one field patch is required.", nameof(patches));
            }

            cancellationToken.ThrowIfCancellationRequested();

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullDestinationRoot = Path.GetFullPath(destinationRootDirectory);
            if (!File.Exists(fullSource)) throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);

            Directory.CreateDirectory(fullDestinationRoot);
            bool isBundle = ProbeIsUnityFsBundle(fullSource);
            if (isBundle && string.IsNullOrWhiteSpace(serializedEntryName))
            {
                throw new InvalidDataException("UnityFS bundle editing requires the serialized entry name containing the MonoBehaviour.");
            }

            string sourceFileName = Path.GetFileName(fullSource);
            string outputDir = AllocateUniqueEditDirectory(fullDestinationRoot, "edited_mb", sourceFileName, pathId);
            string stagingDir = Path.Combine(fullDestinationRoot, $".assetstudio-edit-{Guid.NewGuid():N}");
            string stagedEdited = Path.Combine(stagingDir, sourceFileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(stagingDir);

            bool committed = false;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(fullSource, stagedBackup);
                cancellationToken.ThrowIfCancellationRequested();

                if (isBundle)
                {
                    MonoBehaviourFieldEditor.WriteBundleEditedCopy(stagedBackup, serializedEntryName!, pathId, patches, stagedEdited, compression);
                }
                else
                {
                    MonoBehaviourFieldEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, patches, stagedEdited);
                }

                if (isBundle && !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
                {
                    string stagedCatalog = Path.Combine(stagingDir, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, stagedEdited, stagedCatalog);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingDir, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(outputDir, sourceFileName);
            return new MonoBehaviourEditCopyResult(
                EditedFilePath: finalEdited,
                BackupFilePath: finalEdited + ".bak",
                OutputDirectory: outputDir,
                IsUnityFsBundle: isBundle,
                SerializedEntryName: isBundle ? serializedEntryName : null,
                PathId: pathId,
                PatchedFieldCount: patches.Count,
                CompressionMode: isBundle ? compression : UnityFsCompressionMode.None,
                CatalogUpdate: RelocateCatalogResult(catalogResult, outputDir));
        }

        public static MeshEditCopyResult CreateVerifiedMeshEditedCopy(
            string sourceFilePath,
            string? serializedEntryName,
            long pathId,
            string replacementGltfOrGlbPath,
            string destinationRootDirectory,
            int meshIndex = 0,
            bool mergeAllMeshes = false,
            bool? writeToStreamedResS = null,
            UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
            string? catalogPath = null,
            CancellationToken cancellationToken = default)
        {
            ValidateCommonPaths(sourceFilePath, destinationRootDirectory);
            if (string.IsNullOrWhiteSpace(replacementGltfOrGlbPath))
            {
                throw new ArgumentException("Replacement GLB/glTF path is required.", nameof(replacementGltfOrGlbPath));
            }

            cancellationToken.ThrowIfCancellationRequested();

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullDestinationRoot = Path.GetFullPath(destinationRootDirectory);
            if (!File.Exists(fullSource)) throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);

            Directory.CreateDirectory(fullDestinationRoot);
            bool isBundle = ProbeIsUnityFsBundle(fullSource);
            if (isBundle && string.IsNullOrWhiteSpace(serializedEntryName))
            {
                throw new InvalidDataException("UnityFS bundle editing requires the serialized entry name containing the Mesh.");
            }

            var spec = GltfMeshImporter.LoadFromFile(replacementGltfOrGlbPath, meshIndex, mergeAllMeshes, writeToStreamedResS);
            string sourceFileName = Path.GetFileName(fullSource);
            string outputDir = AllocateUniqueEditDirectory(fullDestinationRoot, "edited_mesh", sourceFileName, pathId);
            string stagingDir = Path.Combine(fullDestinationRoot, $".assetstudio-edit-{Guid.NewGuid():N}");
            string stagedEdited = Path.Combine(stagingDir, sourceFileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(stagingDir);

            bool committed = false;
            MeshEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(fullSource, stagedBackup);
                cancellationToken.ThrowIfCancellationRequested();

                editResult = isBundle
                    ? MeshEditor.WriteBundleEditedCopy(stagedBackup, serializedEntryName!, pathId, spec, stagedEdited, compression)
                    : MeshEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (isBundle && !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
                {
                    string stagedCatalog = Path.Combine(stagingDir, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, stagedEdited, stagedCatalog);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingDir, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(outputDir, sourceFileName);
            string? finalSidecar = !isBundle && !string.IsNullOrEmpty(editResult.SidecarResSPath)
                ? Path.Combine(outputDir, Path.GetFileName(editResult.SidecarResSPath))
                : editResult.SidecarResSPath;

            return new MeshEditCopyResult(
                EditedFilePath: finalEdited,
                BackupFilePath: finalEdited + ".bak",
                SidecarResSPath: finalSidecar,
                OutputDirectory: outputDir,
                IsUnityFsBundle: isBundle,
                SerializedEntryName: isBundle ? serializedEntryName : null,
                PathId: pathId,
                VertexCount: editResult.VertexCount,
                TriangleCount: editResult.TriangleCount,
                SubMeshCount: editResult.SubMeshCount,
                IsStreamed: editResult.IsStreamed,
                CompressionMode: isBundle ? compression : UnityFsCompressionMode.None,
                CatalogUpdate: RelocateCatalogResult(catalogResult, outputDir));
        }

        public static MaterialEditCopyResult CreateVerifiedMaterialEditedCopy(
            string sourceFilePath,
            string? serializedEntryName,
            long pathId,
            MaterialEditSpec spec,
            string destinationRootDirectory,
            UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
            string? catalogPath = null,
            CancellationToken cancellationToken = default)
        {
            ValidateCommonPaths(sourceFilePath, destinationRootDirectory);
            ArgumentNullException.ThrowIfNull(spec);
            cancellationToken.ThrowIfCancellationRequested();

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullDestinationRoot = Path.GetFullPath(destinationRootDirectory);
            if (!File.Exists(fullSource)) throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);

            Directory.CreateDirectory(fullDestinationRoot);
            bool isBundle = ProbeIsUnityFsBundle(fullSource);
            if (isBundle && string.IsNullOrWhiteSpace(serializedEntryName))
                throw new InvalidDataException("UnityFS bundle editing requires the serialized entry name containing the Material.");

            string sourceFileName = Path.GetFileName(fullSource);
            string outputDir = AllocateUniqueEditDirectory(fullDestinationRoot, "edited_mat", sourceFileName, pathId);
            string stagingDir = Path.Combine(fullDestinationRoot, $".assetstudio-edit-{Guid.NewGuid():N}");
            string stagedEdited = Path.Combine(stagingDir, sourceFileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(stagingDir);

            bool committed = false;
            MaterialEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(fullSource, stagedBackup);
                cancellationToken.ThrowIfCancellationRequested();

                editResult = isBundle
                    ? MaterialEditor.WriteBundleEditedCopy(stagedBackup, serializedEntryName!, pathId, spec, stagedEdited, compression)
                    : MaterialEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (isBundle && !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
                {
                    string stagedCatalog = Path.Combine(stagingDir, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, stagedEdited, stagedCatalog);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingDir, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(outputDir, sourceFileName);
            return new MaterialEditCopyResult(
                EditedFilePath: finalEdited,
                BackupFilePath: finalEdited + ".bak",
                OutputDirectory: outputDir,
                IsUnityFsBundle: isBundle,
                SerializedEntryName: isBundle ? serializedEntryName : null,
                PathId: pathId,
                PatchedPropertyCount: editResult.PatchedPropertyCount,
                CompressionMode: isBundle ? compression : UnityFsCompressionMode.None,
                CatalogUpdate: RelocateCatalogResult(catalogResult, outputDir));
        }

        public static AudioClipEditCopyResult CreateVerifiedAudioClipEditedCopy(
            string sourceFilePath,
            string? serializedEntryName,
            long pathId,
            string replacementAudioPath,
            string destinationRootDirectory,
            bool? writeToStreamedResource = null,
            UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
            string? catalogPath = null,
            CancellationToken cancellationToken = default)
        {
            ValidateCommonPaths(sourceFilePath, destinationRootDirectory);
            if (string.IsNullOrWhiteSpace(replacementAudioPath))
                throw new ArgumentException("Replacement audio file path is required.", nameof(replacementAudioPath));
            cancellationToken.ThrowIfCancellationRequested();

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullAudio = Path.GetFullPath(replacementAudioPath);
            string fullDestinationRoot = Path.GetFullPath(destinationRootDirectory);
            if (!File.Exists(fullSource)) throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);
            if (!File.Exists(fullAudio)) throw new FileNotFoundException($"Replacement audio file not found: '{fullAudio}'.", fullAudio);

            Directory.CreateDirectory(fullDestinationRoot);
            bool isBundle = ProbeIsUnityFsBundle(fullSource);
            if (isBundle && string.IsNullOrWhiteSpace(serializedEntryName))
                throw new InvalidDataException("UnityFS bundle editing requires the serialized entry name containing the AudioClip.");

            byte[] audioBytes = File.ReadAllBytes(fullAudio);
            bool isFsb5 = audioBytes.Length >= 4 && audioBytes[0] == 'F' && audioBytes[1] == 'S' && audioBytes[2] == 'B' && audioBytes[3] == '5';
            var spec = isFsb5
                ? AudioClipReplacementSpec.FromFsb5Bytes(audioBytes, writeToStreamedResource)
                : AudioClipReplacementSpec.FromWavBytes(audioBytes, writeToStreamedResource);

            string sourceFileName = Path.GetFileName(fullSource);
            string outputDir = AllocateUniqueEditDirectory(fullDestinationRoot, "edited_audio", sourceFileName, pathId);
            string stagingDir = Path.Combine(fullDestinationRoot, $".assetstudio-edit-{Guid.NewGuid():N}");
            string stagedEdited = Path.Combine(stagingDir, sourceFileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(stagingDir);

            bool committed = false;
            AudioClipEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(fullSource, stagedBackup);
                cancellationToken.ThrowIfCancellationRequested();

                editResult = isBundle
                    ? AudioClipEditor.WriteBundleEditedCopy(stagedBackup, serializedEntryName!, pathId, spec, stagedEdited, compression)
                    : AudioClipEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (isBundle && !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
                {
                    string stagedCatalog = Path.Combine(stagingDir, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, stagedEdited, stagedCatalog);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingDir, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(outputDir, sourceFileName);
            string? finalSidecar = !isBundle && !string.IsNullOrEmpty(editResult.SidecarResourcePath)
                ? Path.Combine(outputDir, Path.GetFileName(editResult.SidecarResourcePath))
                : editResult.SidecarResourcePath;

            return new AudioClipEditCopyResult(
                EditedFilePath: finalEdited,
                BackupFilePath: finalEdited + ".bak",
                SidecarResourcePath: finalSidecar,
                OutputDirectory: outputDir,
                IsUnityFsBundle: isBundle,
                SerializedEntryName: isBundle ? serializedEntryName : null,
                PathId: pathId,
                Channels: editResult.Channels,
                Frequency: editResult.Frequency,
                BitsPerSample: editResult.BitsPerSample,
                LengthSeconds: editResult.LengthSeconds,
                CompressionFormat: editResult.CompressionFormat,
                IsStreamed: editResult.IsStreamed,
                CompressionMode: isBundle ? compression : UnityFsCompressionMode.None,
                CatalogUpdate: RelocateCatalogResult(catalogResult, outputDir));
        }

        public static AnimationClipEditCopyResult CreateVerifiedAnimationClipEditedCopy(
            string sourceFilePath,
            string? serializedEntryName,
            long pathId,
            string replacementAnimYamlPath,
            string destinationRootDirectory,
            UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
            string? catalogPath = null,
            CancellationToken cancellationToken = default)
        {
            ValidateCommonPaths(sourceFilePath, destinationRootDirectory);
            if (string.IsNullOrWhiteSpace(replacementAnimYamlPath))
                throw new ArgumentException("Replacement .anim YAML path is required.", nameof(replacementAnimYamlPath));
            cancellationToken.ThrowIfCancellationRequested();

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullAnim = Path.GetFullPath(replacementAnimYamlPath);
            string fullDestinationRoot = Path.GetFullPath(destinationRootDirectory);
            if (!File.Exists(fullSource)) throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);
            if (!File.Exists(fullAnim)) throw new FileNotFoundException($"Replacement .anim file not found: '{fullAnim}'.", fullAnim);

            Directory.CreateDirectory(fullDestinationRoot);
            bool isBundle = ProbeIsUnityFsBundle(fullSource);
            if (isBundle && string.IsNullOrWhiteSpace(serializedEntryName))
                throw new InvalidDataException("UnityFS bundle editing requires the serialized entry name containing the AnimationClip.");

            var spec = AnimationClipReplacementSpec.FromUnityAnimFile(fullAnim);
            string sourceFileName = Path.GetFileName(fullSource);
            string outputDir = AllocateUniqueEditDirectory(fullDestinationRoot, "edited_anim", sourceFileName, pathId);
            string stagingDir = Path.Combine(fullDestinationRoot, $".assetstudio-edit-{Guid.NewGuid():N}");
            string stagedEdited = Path.Combine(stagingDir, sourceFileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(stagingDir);

            bool committed = false;
            AnimationClipEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(fullSource, stagedBackup);
                cancellationToken.ThrowIfCancellationRequested();

                editResult = isBundle
                    ? AnimationClipEditor.WriteBundleEditedCopy(stagedBackup, serializedEntryName!, pathId, spec, stagedEdited, compression)
                    : AnimationClipEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (isBundle && !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
                {
                    string stagedCatalog = Path.Combine(stagingDir, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, stagedEdited, stagedCatalog);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingDir, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(outputDir, sourceFileName);
            return new AnimationClipEditCopyResult(
                EditedFilePath: finalEdited,
                BackupFilePath: finalEdited + ".bak",
                OutputDirectory: outputDir,
                IsUnityFsBundle: isBundle,
                SerializedEntryName: isBundle ? serializedEntryName : null,
                PathId: pathId,
                ClipName: editResult.ClipName,
                SampleRate: editResult.SampleRate,
                DurationSeconds: editResult.DurationSeconds,
                CurveCount: editResult.CurveCount,
                CompressionMode: isBundle ? compression : UnityFsCompressionMode.None,
                CatalogUpdate: RelocateCatalogResult(catalogResult, outputDir));
        }

        public static MaterialEditSpec ParseMaterialEditSpecFromJsonFile(string patchFilePath)
        {
            if (string.IsNullOrWhiteSpace(patchFilePath) || !File.Exists(patchFilePath))
                throw new FileNotFoundException($"Material patch file not found: '{patchFilePath}'.", patchFilePath);

            using var doc = JsonDocument.Parse(File.ReadAllText(patchFilePath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Material patch JSON root must be an object.");

            Dictionary<string, Color>? colors = null;
            Dictionary<string, float>? floats = null;
            Dictionary<string, int>? ints = null;
            List<MaterialTexturePatch>? textures = null;
            List<string>? removeProps = null;
            List<string>? addKeywords = null;
            List<string>? removeKeywords = null;
            (int FileId, long PathId)? shaderPPtr = null;
            int? renderQueue = null;
            bool? instancing = null;
            bool? doubleSidedGi = null;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                switch (prop.Name.ToLowerInvariant())
                {
                    case "colors":
                        colors = new Dictionary<string, Color>(StringComparer.Ordinal);
                        foreach (var c in prop.Value.EnumerateObject())
                        {
                            if (c.Value.ValueKind == JsonValueKind.Array)
                            {
                                var vals = c.Value.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                                if (vals.Length != 4) throw new InvalidDataException($"Color '{c.Name}' must have 4 components [r,g,b,a].");
                                colors[c.Name] = new Color(vals[0], vals[1], vals[2], vals[3]);
                            }
                            else if (c.Value.ValueKind == JsonValueKind.Object)
                            {
                                colors[c.Name] = new Color(
                                    c.Value.GetProperty("r").GetSingle(),
                                    c.Value.GetProperty("g").GetSingle(),
                                    c.Value.GetProperty("b").GetSingle(),
                                    c.Value.GetProperty("a").GetSingle());
                            }
                            else throw new InvalidDataException($"Invalid color value for '{c.Name}'.");
                        }
                        break;
                    case "floats":
                        floats = new Dictionary<string, float>(StringComparer.Ordinal);
                        foreach (var f in prop.Value.EnumerateObject())
                            floats[f.Name] = f.Value.GetSingle();
                        break;
                    case "ints":
                        ints = new Dictionary<string, int>(StringComparer.Ordinal);
                        foreach (var iv in prop.Value.EnumerateObject())
                            ints[iv.Name] = iv.Value.GetInt32();
                        break;
                    case "textures":
                        textures = new List<MaterialTexturePatch>();
                        foreach (var t in prop.Value.EnumerateObject())
                        {
                            var o = t.Value;
                            int? fId = o.TryGetProperty("fileId", out var fe) ? fe.GetInt32() : null;
                            long? pId = o.TryGetProperty("pathId", out var pe) ? pe.GetInt64() : null;
                            Vector2? scale = o.TryGetProperty("scale", out var se) ? ParseJsonVec2(se) : null;
                            Vector2? offset = o.TryGetProperty("offset", out var oe) ? ParseJsonVec2(oe) : null;
                            textures.Add(new MaterialTexturePatch(t.Name, fId, pId, scale, offset));
                        }
                        break;
                    case "removeproperties":
                        removeProps = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                        break;
                    case "addvalidkeywords":
                        addKeywords = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                        break;
                    case "removevalidkeywords":
                        removeKeywords = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                        break;
                    case "shader":
                        shaderPPtr = (prop.Value.GetProperty("fileId").GetInt32(), prop.Value.GetProperty("pathId").GetInt64());
                        break;
                    case "customrenderqueue":
                        renderQueue = prop.Value.GetInt32();
                        break;
                    case "enableinstancingvariants":
                        instancing = prop.Value.GetBoolean();
                        break;
                    case "doublesidedgi":
                        doubleSidedGi = prop.Value.GetBoolean();
                        break;
                }
            }

            return new MaterialEditSpec
            {
                Colors = colors,
                Floats = floats,
                Ints = ints,
                Textures = textures,
                RemoveProperties = removeProps,
                ShaderPPtr = shaderPPtr,
                CustomRenderQueue = renderQueue,
                EnableInstancingVariants = instancing,
                DoubleSidedGI = doubleSidedGi,
                AddValidKeywords = addKeywords,
                RemoveValidKeywords = removeKeywords
            };
        }

        private static Vector2 ParseJsonVec2(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Array)
            {
                var vals = el.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                if (vals.Length != 2) throw new InvalidDataException("Vector2 JSON array must have 2 elements.");
                return new Vector2(vals[0], vals[1]);
            }
            return new Vector2(el.GetProperty("x").GetSingle(), el.GetProperty("y").GetSingle());
        }

        public static ModPatchManifest CreateModPatchPackageFromDiff(
            string originalRootDirectory,
            string modifiedRootDirectory,
            ModPatchMetadata metadata,
            string outputPackagePath,
            bool asZipArchive = true)
            => ModPatchPackage.CreatePackageFromDirectoryDiff(originalRootDirectory, modifiedRootDirectory, metadata, outputPackagePath, asZipArchive);

        public static ModCompatibilityReport ValidateModPatchPackage(string packagePath, string targetGameRoot)
            => ModPatchManager.ValidateCompatibility(packagePath, targetGameRoot);

        public static ModApplyResult ApplyModPatchPackage(
            string packagePath,
            string targetGameRoot,
            string backupRootDirectory,
            bool allowOriginalHashMismatch = false)
            => ModPatchManager.Apply(packagePath, targetGameRoot, backupRootDirectory, allowOriginalHashMismatch);

        public static ModRestoreResult RestoreModPatchPackage(
            string restoreManifestPath,
            string targetGameRoot,
            bool deleteBackupAfterRestore = false)
            => ModPatchManager.Restore(restoreManifestPath, targetGameRoot, deleteBackupAfterRestore);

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

        public static IReadOnlyList<MonoBehaviourFieldPatch> ParseMonoBehaviourPatchesFromFile(string patchFilePath)
        {
            if (string.IsNullOrWhiteSpace(patchFilePath) || !File.Exists(patchFilePath))
            {
                throw new FileNotFoundException($"Field patch file not found: '{patchFilePath}'.", patchFilePath);
            }

            string text = File.ReadAllText(patchFilePath).Trim();
            if (string.IsNullOrEmpty(text))
            {
                throw new InvalidDataException("Field patch file is empty.");
            }

            var result = new List<MonoBehaviourFieldPatch>();
            if (text.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("JSON patch file must be an object mapping field paths to scalar values.");
                }

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    string valueText = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Number => prop.Value.GetRawText(),
                        _ => throw new NotSupportedException($"Unsupported JSON patch value kind '{prop.Value.ValueKind}' for '{prop.Name}'.")
                    };
                    result.Add(new MonoBehaviourFieldPatch(prop.Name, valueText));
                }
            }
            else
            {
                foreach (var rawLine in text.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                    {
                        throw new InvalidDataException($"Invalid patch line '{line}'. Expected 'fieldPath=value'.");
                    }
                    result.Add(new MonoBehaviourFieldPatch(line[..eq].Trim(), line[(eq + 1)..]));
                }
            }

            if (result.Count == 0)
            {
                throw new InvalidDataException("No field patches were found in the selected file.");
            }
            return result;
        }

        private static void ValidateCommonPaths(string sourceFilePath, string destinationRootDirectory)
        {
            if (string.IsNullOrWhiteSpace(sourceFilePath))
                throw new ArgumentException("Source file path is required.", nameof(sourceFilePath));
            if (string.IsNullOrWhiteSpace(destinationRootDirectory))
                throw new ArgumentException("Destination directory is required.", nameof(destinationRootDirectory));
        }

        private static bool ProbeIsUnityFsBundle(string fullSource)
        {
            using var sourceStream = File.Open(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (sourceStream.Length > MaxTextAssetEditBytes)
            {
                throw new NotSupportedException("Source file must be at most 128 MiB.");
            }
            int probeLen = (int)Math.Min(256, sourceStream.Length);
            byte[] headerBytes = new byte[probeLen];
            if (probeLen > 0)
            {
                sourceStream.ReadExactly(headerBytes);
            }
            return UnityHeaderProbe.TryParseUnityBundleHeader(
                headerBytes,
                0,
                sourceStream.Length,
                out _,
                out _,
                out _,
                out _,
                requireStrictValidation: true);
        }

        private static void CopyExactBackup(string fullSource, string stagedBackup)
        {
            using var sourceStream = File.Open(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var backupStream = new FileStream(stagedBackup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            sourceStream.CopyTo(backupStream);
            backupStream.Flush(flushToDisk: true);
        }

        private static AddressablesCatalogUpdateResult? RelocateCatalogResult(AddressablesCatalogUpdateResult? staged, string finalOutputDir)
        {
            if (staged == null) return null;
            string finalCat = Path.Combine(finalOutputDir, Path.GetFileName(staged.OutputCatalogPath));
            return staged with
            {
                OutputCatalogPath = finalCat,
                BackupCatalogPath = finalCat + ".bak"
            };
        }

        private static string AllocateUniqueEditDirectory(string rootDir, string prefix, string sourceFileName, long pathId)
        {
            string safeBase = AssetExportHelper.FixFileName(Path.GetFileNameWithoutExtension(sourceFileName));
            if (string.IsNullOrWhiteSpace(safeBase)) safeBase = "asset";
            return AllocateUniqueSubdirectory(rootDir, $"{prefix}_{safeBase}_{pathId.ToString(CultureInfo.InvariantCulture)}");
        }

        private static string AllocateUniqueSubdirectory(string rootDir, string baseName)
        {
            string candidate = Path.Combine(rootDir, baseName);
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                return candidate;
            }

            for (int i = 1; i < 10_000; i++)
            {
                candidate = Path.Combine(rootDir, $"{baseName}_{i}");
                if (!Directory.Exists(candidate) && !File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(rootDir, $"{baseName}_{Guid.NewGuid():N}");
        }
    }
}
