using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AssetStudio.Interchange;
using AssetStudio.SpecializedExport;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests
{
    public sealed class UnityEditorExportImportTests
    {
        private const string RunEnvVar = "ASSETSTUDIO_RUN_UNITY_IMPORT_TESTS";
        private const string FilterEnvVar = "ASSETSTUDIO_UNITY_EDITOR_FILTER";
        private const string HubRootEnvVar = "ASSETSTUDIO_UNITY_HUB_ROOT";
        private const string AltHubRootEnvVar = "UNITY_HUB_EDITOR_ROOT";
        private const string UnityEditorPathEnvVar = "UNITY_EDITOR_PATH";
        private const string TuanjieRootEnvVar = "ASSETSTUDIO_TUANJIE_ROOT";
        private const string AltTuanjieRootEnvVar = "TUANJIE_HUB_EDITOR_ROOT";
        private const string WorkRootEnvVar = "ASSETSTUDIO_UNITY_IMPORT_WORK_ROOT";

        private static readonly TimeSpan PerEditorTimeout = TimeSpan.FromSeconds(240);

        private readonly ITestOutputHelper _output;

        public UnityEditorExportImportTests(ITestOutputHelper output)
        {
            _output = output;
        }

        public sealed record InstalledUnityEditor(
            string DisplayName,
            string Version,
            bool IsTuanjie,
            string ExecutablePath);

        public sealed record ExportedAssetBatch(
            IReadOnlyList<string> FbxFiles,
            IReadOnlyList<string> PngFiles,
            IReadOnlyList<string> ExrFiles,
            IReadOnlyList<string> HdrFiles,
            IReadOnlyList<string> WavFiles);

        public sealed record EditorValidationSummary(
            InstalledUnityEditor Editor,
            int ExitCode,
            bool IsLicenseBlocked,
            string? LicenseBlockedReason,
            int FbxCount,
            int MeshCount,
            int TotalVertices,
            int TotalTriangles,
            int TextureCount,
            int PngCount,
            int ExrCount,
            int HdrCount,
            int AudioClipCount,
            IReadOnlyList<string> LogErrors,
            TimeSpan Elapsed);

        public static IReadOnlyList<InstalledUnityEditor> DiscoverInstalledEditors(
            string? unityHubRoot = null,
            string? tuanjieRoot = null)
        {
            var results = new List<InstalledUnityEditor>();
            var seenExecutables = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            bool explicitHubRoot = !string.IsNullOrWhiteSpace(unityHubRoot);
            bool explicitTuanjieRoot = !string.IsNullOrWhiteSpace(tuanjieRoot);

            string? hubRoot = explicitHubRoot
                ? unityHubRoot
                : FirstNonEmpty(
                    Environment.GetEnvironmentVariable(HubRootEnvVar),
                    Environment.GetEnvironmentVariable(AltHubRootEnvVar),
                    GetDefaultUnityHubRoot());

            if (!string.IsNullOrWhiteSpace(hubRoot) && Directory.Exists(hubRoot))
            {
                foreach (string versionDir in Directory.GetDirectories(hubRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string version = Path.GetFileName(versionDir);
                    string? exePath = TryFindEditorExecutable(versionDir, isTuanjie: false);
                    if (exePath != null && seenExecutables.Add(Path.GetFullPath(exePath)))
                    {
                        results.Add(new InstalledUnityEditor(
                            DisplayName: $"Unity {version}",
                            Version: version,
                            IsTuanjie: false,
                            ExecutablePath: exePath));
                    }
                }
            }

            if (!explicitHubRoot)
            {
                string? directUnityExe = Environment.GetEnvironmentVariable(UnityEditorPathEnvVar);
                if (!string.IsNullOrWhiteSpace(directUnityExe) && File.Exists(directUnityExe))
                {
                    string fullExe = Path.GetFullPath(directUnityExe);
                    if (seenExecutables.Add(fullExe))
                    {
                        string version = InferEditorVersionFromExecutablePath(fullExe);
                        results.Add(new InstalledUnityEditor(
                            DisplayName: $"Unity {version}",
                            Version: version,
                            IsTuanjie: false,
                            ExecutablePath: fullExe));
                    }
                }
            }

            string? tjRoot = explicitTuanjieRoot
                ? tuanjieRoot
                : FirstNonEmpty(
                    Environment.GetEnvironmentVariable(TuanjieRootEnvVar),
                    Environment.GetEnvironmentVariable(AltTuanjieRootEnvVar),
                    GetDefaultTuanjieRoot());

            if (!string.IsNullOrWhiteSpace(tjRoot) && Directory.Exists(tjRoot))
            {
                foreach (string versionDir in Directory.GetDirectories(tjRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string version = Path.GetFileName(versionDir);
                    string? exePath = TryFindEditorExecutable(versionDir, isTuanjie: true);
                    if (exePath != null && seenExecutables.Add(Path.GetFullPath(exePath)))
                    {
                        results.Add(new InstalledUnityEditor(
                            DisplayName: $"Tuanjie {version}",
                            Version: version,
                            IsTuanjie: true,
                            ExecutablePath: exePath));
                    }
                }
            }

            return results;
        }

        private static string? FirstNonEmpty(params string?[] candidates)
        {
            foreach (string? candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    return candidate.Trim();
                }
            }

            return null;
        }

        private static string? GetDefaultUnityHubRoot()
        {
            if (OperatingSystem.IsWindows())
            {
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                return string.IsNullOrWhiteSpace(programFiles)
                    ? null
                    : Path.Combine(programFiles, "Unity", "Hub", "Editor");
            }

            if (OperatingSystem.IsMacOS())
            {
                return "/Applications/Unity/Hub/Editor";
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrWhiteSpace(userProfile)
                ? null
                : Path.Combine(userProfile, "Unity", "Hub", "Editor");
        }

        private static string? GetDefaultTuanjieRoot()
        {
            if (OperatingSystem.IsWindows())
            {
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                return string.IsNullOrWhiteSpace(programFiles)
                    ? null
                    : Path.Combine(programFiles, "Tuanjie", "Hub", "Editor");
            }

            if (OperatingSystem.IsMacOS())
            {
                return "/Applications/Tuanjie/Hub/Editor";
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrWhiteSpace(userProfile)
                ? null
                : Path.Combine(userProfile, "Tuanjie", "Hub", "Editor");
        }

        private static string? TryFindEditorExecutable(string versionDir, bool isTuanjie)
        {
            string[] candidates;
            if (OperatingSystem.IsWindows())
            {
                candidates = isTuanjie
                    ? new[]
                    {
                        Path.Combine(versionDir, "Editor", "Tuanjie.exe"),
                        Path.Combine(versionDir, "Editor", "Unity.exe")
                    }
                    : new[] { Path.Combine(versionDir, "Editor", "Unity.exe") };
            }
            else if (OperatingSystem.IsMacOS())
            {
                candidates = isTuanjie
                    ? new[]
                    {
                        Path.Combine(versionDir, "Tuanjie.app", "Contents", "MacOS", "Tuanjie"),
                        Path.Combine(versionDir, "Unity.app", "Contents", "MacOS", "Unity")
                    }
                    : new[] { Path.Combine(versionDir, "Unity.app", "Contents", "MacOS", "Unity") };
            }
            else
            {
                candidates = isTuanjie
                    ? new[]
                    {
                        Path.Combine(versionDir, "Editor", "Tuanjie"),
                        Path.Combine(versionDir, "Editor", "Unity")
                    }
                    : new[] { Path.Combine(versionDir, "Editor", "Unity") };
            }

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static string InferEditorVersionFromExecutablePath(string executablePath)
        {
            string? dir = Path.GetDirectoryName(executablePath);
            for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(dir); depth++)
            {
                string name = Path.GetFileName(dir);
                if (Regex.IsMatch(name, @"^\d+\.\d+"))
                {
                    return name;
                }

                dir = Path.GetDirectoryName(dir);
            }

            return "custom";
        }

        private static string FindUnityFixture(params string[] relativeParts)
        {
            string? dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(new[] { dir, "AssetStudio.Tests", "Fixtures", "Unity" }.Concat(relativeParts).ToArray());
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                candidate = Path.Combine(new[] { dir, "Fixtures", "Unity" }.Concat(relativeParts).ToArray());
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException($"Could not locate Unity fixture: {Path.Combine(relativeParts)}");
        }

        private static string SanitizeFileName(string name, string fallback)
        {
            string raw = string.IsNullOrWhiteSpace(name) ? fallback : name;
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);
            }

            string cleaned = sb.ToString().Trim('_');
            return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
        }

        public static ExportedAssetBatch ExportRealFixtureAssets(string exportRoot)
        {
            Directory.CreateDirectory(exportRoot);

            string modelsDir = Path.Combine(exportRoot, "Models");
            string texturesDir = Path.Combine(exportRoot, "Textures");
            string audioDir = Path.Combine(exportRoot, "Audio");
            Directory.CreateDirectory(modelsDir);
            Directory.CreateDirectory(texturesDir);
            Directory.CreateDirectory(audioDir);

            var fbxFiles = new List<string>();
            var pngFiles = new List<string>();
            var exrFiles = new List<string>();
            var hdrFiles = new List<string>();
            var wavFiles = new List<string>();

            // 1. Export FBX models (Unity profile), LDR PNG textures, and WAV audio from real Unity 2022.3 fixture
            string mainFixturePath = FindUnityFixture("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture");
            var mainManager = new AssetsManager();
            mainManager.LoadFiles(mainFixturePath);

            var allObjects = mainManager.assetsFileList.SelectMany(f => f.Objects).ToList();

            // Export GameObjects that own mesh geometry (MeshFilter or SkinnedMeshRenderer)
            var rootGameObjects = allObjects
                .OfType<GameObject>()
                .Where(go =>
                    go.m_Transform != null &&
                    !go.m_Transform.m_Father.TryGet(out _) &&
                    (go.m_MeshFilter != null || go.m_SkinnedMeshRenderer != null || HasChildMesh(go)))
                .ToList();

            if (rootGameObjects.Count == 0)
            {
                rootGameObjects = allObjects
                    .OfType<GameObject>()
                    .Where(go => go.m_MeshFilter != null || go.m_SkinnedMeshRenderer != null)
                    .Take(3)
                    .ToList();
            }

            int modelIndex = 0;
            foreach (var go in rootGameObjects.Take(3))
            {
                var converter = new ModelConverter(go, ImageFormat.Png);
                if (converter.MeshList.Count == 0)
                {
                    continue;
                }

                string safeName = SanitizeFileName(go.m_Name, $"model_{modelIndex}");
                string fbxPath = Path.Combine(modelsDir, $"{modelIndex:D2}_{safeName}.fbx");
                var report = ModelInterchangeExporter.Export(converter, fbxPath, ModelExportProfile.GameEngineUnity);
                Assert.True(report.IsValid, $"FBX export failed for {go.m_Name}: {string.Join("; ", report.FbxValidation?.Errors ?? new List<string>())}");
                Assert.True(File.Exists(fbxPath), $"FBX file was not created: {fbxPath}");
                fbxFiles.Add(fbxPath);
                modelIndex++;
            }

            // Export LDR PNG textures
            var ldrTextures = allObjects
                .OfType<Texture2D>()
                .Where(t => t.m_Width > 0 && t.m_Height > 0 && !HdrTextureExporter.IsHdrFormat(t.m_TextureFormat))
                .Take(3)
                .ToList();

            int texIndex = 0;
            foreach (var tex in ldrTextures)
            {
                string safeName = SanitizeFileName(tex.m_Name, $"tex_{texIndex}");
                var result = AdvancedTextureExporter.Export(
                    tex,
                    texturesDir,
                    $"{texIndex:D2}_{safeName}",
                    new TextureExportOptions
                    {
                        TargetFormat = TextureTargetFormat.Png,
                        WriteMetadataSidecar = false
                    });
                Assert.True(result.Success, $"PNG export failed for {tex.m_Name}: {result.ErrorMessage}");
                Assert.True(File.Exists(result.PrimaryOutputPath));
                pngFiles.Add(result.PrimaryOutputPath);
                texIndex++;
            }

            // Export WAV audio clips
            var audioClips = allObjects
                .OfType<AudioClip>()
                .Take(3)
                .ToList();

            int audioIndex = 0;
            foreach (var clip in audioClips)
            {
                string safeName = SanitizeFileName(clip.m_Name, $"audio_{audioIndex}");
                var result = AudioMetadataExporter.Export(
                    clip,
                    audioDir,
                    $"{audioIndex:D2}_{safeName}",
                    new AudioExportOptions
                    {
                        WriteMetadataSidecar = false
                    });
                if (result.Success &&
                    File.Exists(result.PrimaryOutputPath) &&
                    result.PrimaryOutputPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                {
                    wavFiles.Add(result.PrimaryOutputPath);
                    audioIndex++;
                }
            }

            // 2. Export HDR textures (EXR + Radiance HDR) from real Unity 6000.0 hdr-terrain fixture
            string hdrFixturePath = FindUnityFixture("6000.0", "StandaloneWindows64", "hdr-terrain");
            var hdrManager = new AssetsManager();
            hdrManager.LoadFiles(hdrFixturePath);

            var hdrTextures = hdrManager.assetsFileList
                .SelectMany(f => f.Objects)
                .OfType<Texture2D>()
                .Where(t => t.m_Width > 0 && t.m_Height > 0 && HdrTextureExporter.IsHdrFormat(t.m_TextureFormat))
                .Take(2)
                .ToList();

            int hdrIndex = 0;
            foreach (var hdrTex in hdrTextures)
            {
                string safeName = SanitizeFileName(hdrTex.m_Name, $"hdr_{hdrIndex}");

                var exrResult = AdvancedTextureExporter.Export(
                    hdrTex,
                    texturesDir,
                    $"hdr_{hdrIndex:D2}_{safeName}_exr",
                    new TextureExportOptions
                    {
                        TargetFormat = TextureTargetFormat.ExrHalf,
                        WriteMetadataSidecar = false
                    });
                Assert.True(exrResult.Success, $"EXR export failed for {hdrTex.m_Name}: {exrResult.ErrorMessage}");
                Assert.True(File.Exists(exrResult.PrimaryOutputPath));
                exrFiles.Add(exrResult.PrimaryOutputPath);

                var rgbeResult = AdvancedTextureExporter.Export(
                    hdrTex,
                    texturesDir,
                    $"hdr_{hdrIndex:D2}_{safeName}_rgbe",
                    new TextureExportOptions
                    {
                        TargetFormat = TextureTargetFormat.RadianceHdr,
                        WriteMetadataSidecar = false
                    });
                Assert.True(rgbeResult.Success, $"HDR export failed for {hdrTex.m_Name}: {rgbeResult.ErrorMessage}");
                Assert.True(File.Exists(rgbeResult.PrimaryOutputPath));
                hdrFiles.Add(rgbeResult.PrimaryOutputPath);

                hdrIndex++;
            }

            return new ExportedAssetBatch(fbxFiles, pngFiles, exrFiles, hdrFiles, wavFiles);
        }

        private static bool HasChildMesh(GameObject go)
        {
            if (go.m_Transform == null || go.m_Transform.m_Children == null)
            {
                return false;
            }

            foreach (var childPtr in go.m_Transform.m_Children)
            {
                if (childPtr.TryGet(out var childTransform) &&
                    childTransform.m_GameObject.TryGet(out var childGo))
                {
                    if (childGo.m_MeshFilter != null || childGo.m_SkinnedMeshRenderer != null || HasChildMesh(childGo))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        [Fact]
        public void DiscoverInstalledEditors_HandlesMissingDirectoriesGracefully()
        {
            string missingHub = Path.Combine(Path.GetTempPath(), "AssetStudio_MissingHub_" + Guid.NewGuid().ToString("N"));
            string missingTuanjie = Path.Combine(Path.GetTempPath(), "AssetStudio_MissingTuanjie_" + Guid.NewGuid().ToString("N"));

            var editors = DiscoverInstalledEditors(missingHub, missingTuanjie);
            Assert.Empty(editors);
        }

        [Fact]
        public void ExportRealFixtureAssets_ProducesValidFbxTexturesAndAudio()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_UnityExportBatch_" + Guid.NewGuid().ToString("N"));
            try
            {
                var batch = ExportRealFixtureAssets(tempDir);
                Assert.NotEmpty(batch.FbxFiles);
                Assert.NotEmpty(batch.PngFiles);
                Assert.NotEmpty(batch.ExrFiles);
                Assert.NotEmpty(batch.HdrFiles);
                Assert.NotEmpty(batch.WavFiles);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void UnityAndTuanjieEditors_ImportExportedAssetsCleanly()
        {
            if (!OperatingSystem.IsWindows())
            {
                _output.WriteLine("Skipping Unity/Tuanjie batchmode import validation on non-Windows platform.");
                return;
            }

            string? runFlag = Environment.GetEnvironmentVariable(RunEnvVar);
            if (!string.Equals(runFlag, "1", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(runFlag, "true", StringComparison.OrdinalIgnoreCase))
            {
                _output.WriteLine($"Skipping Unity/Tuanjie batchmode import validation because {RunEnvVar} is not enabled.");
                return;
            }

            var editors = DiscoverInstalledEditors(
                Environment.GetEnvironmentVariable(HubRootEnvVar),
                Environment.GetEnvironmentVariable(TuanjieRootEnvVar));

            if (editors.Count == 0)
            {
                _output.WriteLine("Skipping Unity/Tuanjie batchmode import validation because no installed editors were found.");
                return;
            }

            string? filterRaw = Environment.GetEnvironmentVariable(FilterEnvVar);
            if (!string.IsNullOrWhiteSpace(filterRaw))
            {
                var tokens = filterRaw
                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                editors = editors
                    .Where(e => tokens.Any(t =>
                        e.Version.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                        e.DisplayName.Contains(t, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            Assert.NotEmpty(editors);

            string? customWorkRoot = Environment.GetEnvironmentVariable(WorkRootEnvVar);
            string workRoot = string.IsNullOrWhiteSpace(customWorkRoot)
                ? Path.Combine(Path.GetTempPath(), "AssetStudio_UnityImportValidation_" + Guid.NewGuid().ToString("N"))
                : customWorkRoot;

            Directory.CreateDirectory(workRoot);

            var summaries = new List<EditorValidationSummary>();
            try
            {
                string sharedExportDir = Path.Combine(workRoot, "exported_assets");
                var batch = ExportRealFixtureAssets(sharedExportDir);
                Assert.NotEmpty(batch.FbxFiles);
                Assert.NotEmpty(batch.PngFiles);
                Assert.NotEmpty(batch.ExrFiles);
                Assert.NotEmpty(batch.HdrFiles);

                int expectedTextureCount = batch.PngFiles.Count + batch.ExrFiles.Count + batch.HdrFiles.Count;

                foreach (var editor in editors)
                {
                    var summary = RunSingleEditorValidation(editor, workRoot, sharedExportDir, batch, expectedTextureCount);
                    summaries.Add(summary);

                    string statusText = summary.IsLicenseBlocked
                        ? $"LICENSE_BLOCKED ({summary.LicenseBlockedReason})"
                        : (summary.ExitCode == 0 && summary.LogErrors.Count == 0 ? "PASS" : "FAIL");

                    _output.WriteLine(
                        $"{summary.Editor.DisplayName} | status={statusText} | exit={summary.ExitCode} | " +
                        $"fbx={summary.FbxCount} meshes={summary.MeshCount} (verts={summary.TotalVertices}, tris={summary.TotalTriangles}) | " +
                        $"textures={summary.TextureCount} (png={summary.PngCount}, exr={summary.ExrCount}, hdr={summary.HdrCount}) | " +
                        $"audio={summary.AudioClipCount} | logErrors={summary.LogErrors.Count} | elapsed={summary.Elapsed.TotalSeconds:F1}s" +
                        (summary.LogErrors.Count > 0 ? $" | details={string.Join(" ; ", summary.LogErrors)}" : string.Empty));
                }

                var licensedSummaries = summaries.Where(s => !s.IsLicenseBlocked).ToList();
                Assert.True(licensedSummaries.Count > 0, "All discovered Unity/Tuanjie editors were blocked by missing/mismatched local licenses.");

                foreach (var s in licensedSummaries)
                {
                    Assert.True(s.ExitCode == 0, $"{s.Editor.DisplayName} exited with code {s.ExitCode}. Errors: {string.Join(" | ", s.LogErrors)}");
                    Assert.True(s.FbxCount >= batch.FbxFiles.Count, $"{s.Editor.DisplayName} imported {s.FbxCount}/{batch.FbxFiles.Count} FBX files.");
                    Assert.True(s.MeshCount > 0, $"{s.Editor.DisplayName} imported 0 meshes.");
                    Assert.True(s.TotalVertices > 0, $"{s.Editor.DisplayName} imported 0 vertices.");
                    Assert.True(s.TotalTriangles > 0, $"{s.Editor.DisplayName} imported 0 triangles.");
                    Assert.True(s.TextureCount >= expectedTextureCount, $"{s.Editor.DisplayName} imported {s.TextureCount}/{expectedTextureCount} textures.");
                    Assert.True(s.AudioClipCount >= batch.WavFiles.Count, $"{s.Editor.DisplayName} imported {s.AudioClipCount}/{batch.WavFiles.Count} audio clips.");
                    Assert.Empty(s.LogErrors);
                }
            }
            finally
            {
                TryDeleteDirectory(workRoot);
            }
        }

        private static EditorValidationSummary RunSingleEditorValidation(
            InstalledUnityEditor editor,
            string workRoot,
            string sharedExportDir,
            ExportedAssetBatch batch,
            int expectedTextureCount)
        {
            string safeFolder = SanitizeFileName($"{(editor.IsTuanjie ? "tuanjie" : "unity")}_{editor.Version}", "editor");
            string projectDir = Path.Combine(workRoot, safeFolder);
            string logPath = Path.Combine(workRoot, $"{safeFolder}.log");
            string reportPath = Path.Combine(projectDir, "validation_report.txt");

            TryDeleteDirectory(projectDir);
            Directory.CreateDirectory(Path.Combine(projectDir, "Assets", "Editor"));
            Directory.CreateDirectory(Path.Combine(projectDir, "Assets", "Exported"));

            CopyDirectory(sharedExportDir, Path.Combine(projectDir, "Assets", "Exported"));

            // Minimal package manifest for Unity 2019+ (non-Tuanjie) to avoid downloading unnecessary packages.
            // Tuanjie initializes its own default package set cleanly when Packages/manifest.json is omitted.
            if (!editor.IsTuanjie && !editor.Version.StartsWith("5.", StringComparison.Ordinal))
            {
                string packagesDir = Path.Combine(projectDir, "Packages");
                Directory.CreateDirectory(packagesDir);
                File.WriteAllText(
                    Path.Combine(packagesDir, "manifest.json"),
                    "{\n  \"dependencies\": {\n    \"com.unity.modules.audio\": \"1.0.0\",\n    \"com.unity.modules.imageconversion\": \"1.0.0\"\n  }\n}\n",
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            File.WriteAllText(
                Path.Combine(projectDir, "Assets", "Editor", "ValidateImportedAssets.cs"),
                BuildValidatorScript(batch.FbxFiles.Count, expectedTextureCount, batch.WavFiles.Count),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var sw = Stopwatch.StartNew();
            var psi = new ProcessStartInfo
            {
                FileName = editor.ExecutablePath,
                Arguments = $"-batchmode -quit -nographics -projectPath \"{projectDir}\" -executeMethod ValidateImportedAssets.Run -logFile \"{logPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };

            using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {editor.ExecutablePath}");
            bool timedOut = !process.WaitForExit((int)PerEditorTimeout.TotalMilliseconds);
            if (timedOut)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Ignore kill races on timeout
                }
            }

            sw.Stop();
            int exitCode = timedOut ? -1 : process.ExitCode;

            var reportValues = ParseReportFile(reportPath);
            string? licenseBlockedReason = DetectLicenseBlock(logPath, exitCode);
            bool isLicenseBlocked = !File.Exists(reportPath) && !string.IsNullOrEmpty(licenseBlockedReason);
            var logErrors = isLicenseBlocked ? new List<string>() : ScanLogForImportErrors(logPath);

            if (timedOut && !isLicenseBlocked)
            {
                logErrors.Add($"{editor.DisplayName} timed out after {PerEditorTimeout.TotalSeconds:F0}s.");
            }
            else if (!isLicenseBlocked && !File.Exists(reportPath))
            {
                logErrors.Add($"Validation report was not written by {editor.DisplayName} (exit={exitCode}).");
            }
            else if (reportValues.TryGetValue("errors", out string? reportErrors) && !string.IsNullOrWhiteSpace(reportErrors))
            {
                logErrors.Add($"Validator errors: {reportErrors}");
            }

            return new EditorValidationSummary(
                Editor: editor,
                ExitCode: exitCode,
                IsLicenseBlocked: isLicenseBlocked,
                LicenseBlockedReason: licenseBlockedReason,
                FbxCount: ParseInt(reportValues, "fbx_files"),
                MeshCount: ParseInt(reportValues, "meshes"),
                TotalVertices: ParseInt(reportValues, "total_vertices"),
                TotalTriangles: ParseInt(reportValues, "total_triangles"),
                TextureCount: ParseInt(reportValues, "textures"),
                PngCount: ParseInt(reportValues, "png_textures"),
                ExrCount: ParseInt(reportValues, "exr_textures"),
                HdrCount: ParseInt(reportValues, "hdr_textures"),
                AudioClipCount: ParseInt(reportValues, "audio_clips"),
                LogErrors: logErrors,
                Elapsed: sw.Elapsed);
        }

        private static string BuildValidatorScript(int expectedFbx, int expectedTextures, int expectedAudio)
        {
            return $@"using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

public static class ValidateImportedAssets
{{
    public static void Run()
    {{
        var errors = new List<string>();
        int fbxCount = 0;
        int meshCount = 0;
        int totalVertices = 0;
        int totalTriangles = 0;
        int textureCount = 0;
        int pngCount = 0;
        int exrCount = 0;
        int hdrCount = 0;
        int audioCount = 0;

        string[] guids = AssetDatabase.FindAssets("""", new[] {{ ""Assets/Exported"" }});
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string guid in guids)
        {{
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path) || !seenPaths.Add(path) || AssetDatabase.IsValidFolder(path))
            {{
                continue;
            }}

            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == "".fbx"")
            {{
                fbxCount++;
                GameObject go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (go == null)
                {{
                    errors.Add(""FBX GameObject null: "" + path);
                    continue;
                }}

                UnityEngine.Object[] subAssets = AssetDatabase.LoadAllAssetsAtPath(path);
                int fbxMeshes = 0;
                foreach (UnityEngine.Object obj in subAssets)
                {{
                    Mesh mesh = obj as Mesh;
                    if (mesh != null)
                    {{
                        fbxMeshes++;
                        meshCount++;
                        int vc = mesh.vertexCount;
                        int tc = mesh.triangles != null ? mesh.triangles.Length : 0;
                        totalVertices += vc;
                        totalTriangles += tc;
                        if (vc <= 0 || tc <= 0)
                        {{
                            errors.Add(""Empty mesh in "" + path + "": "" + mesh.name);
                        }}
                    }}
                }}

                if (fbxMeshes == 0)
                {{
                    errors.Add(""No Mesh sub-assets found in FBX: "" + path);
                }}
            }}
            else if (ext == "".png"" || ext == "".exr"" || ext == "".hdr"")
            {{
                Texture2D tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                if (tex == null)
                {{
                    errors.Add(""Texture2D null: "" + path);
                    continue;
                }}

                if (tex.width <= 0 || tex.height <= 0)
                {{
                    errors.Add(""Invalid texture dimensions for "" + path + "": "" + tex.width + ""x"" + tex.height);
                    continue;
                }}

                textureCount++;
                if (ext == "".png"") pngCount++;
                else if (ext == "".exr"") exrCount++;
                else if (ext == "".hdr"") hdrCount++;
            }}
            else if (ext == "".wav"" || ext == "".ogg"")
            {{
                AudioClip clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path);
                if (clip == null)
                {{
                    errors.Add(""AudioClip null: "" + path);
                    continue;
                }}

                if (clip.channels <= 0 || clip.frequency <= 0 || clip.length <= 0f)
                {{
                    errors.Add(""Invalid AudioClip for "" + path + "": ch="" + clip.channels + "" freq="" + clip.frequency + "" len="" + clip.length);
                    continue;
                }}

                audioCount++;
            }}
        }}

        if (fbxCount < {expectedFbx})
        {{
            errors.Add(""Expected at least {expectedFbx} FBX files, found "" + fbxCount);
        }}
        if (textureCount < {expectedTextures})
        {{
            errors.Add(""Expected at least {expectedTextures} textures, found "" + textureCount);
        }}
        if (audioCount < {expectedAudio})
        {{
            errors.Add(""Expected at least {expectedAudio} audio clips, found "" + audioCount);
        }}

        string reportPath = Path.GetFullPath(Path.Combine(Path.Combine(Application.dataPath, ""..""), ""validation_report.txt""));
        var lines = new List<string>
        {{
            ""fbx_files="" + fbxCount,
            ""meshes="" + meshCount,
            ""total_vertices="" + totalVertices,
            ""total_triangles="" + totalTriangles,
            ""textures="" + textureCount,
            ""png_textures="" + pngCount,
            ""exr_textures="" + exrCount,
            ""hdr_textures="" + hdrCount,
            ""audio_clips="" + audioCount,
            ""errors="" + string.Join(""; "", errors.ToArray())
        }};
        File.WriteAllLines(reportPath, lines.ToArray());

        Debug.Log(""[ValidateImportedAssets] fbx="" + fbxCount + "" meshes="" + meshCount + "" textures="" + textureCount + "" audio="" + audioCount + "" errors="" + errors.Count);
        if (errors.Count > 0)
        {{
            foreach (string err in errors)
            {{
                Debug.LogError(""[ValidateImportedAssets] "" + err);
            }}
            EditorApplication.Exit(1);
        }}
    }}
}}
";
        }

        private static Dictionary<string, string> ParseReportFile(string reportPath)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(reportPath))
            {
                return values;
            }

            foreach (string line in File.ReadAllLines(reportPath))
            {
                int idx = line.IndexOf('=');
                if (idx > 0)
                {
                    string key = line.Substring(0, idx).Trim();
                    string val = line.Substring(idx + 1).Trim();
                    values[key] = val;
                }
            }

            return values;
        }

        private static int ParseInt(Dictionary<string, string> values, string key)
        {
            return values.TryGetValue(key, out string? raw) &&
                   int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : 0;
        }

        private static string? DetectLicenseBlock(string logPath, int exitCode)
        {
            if (File.Exists(logPath))
            {
                foreach (string line in ReadLinesShared(logPath))
                {
                    if (line.Contains("No valid Unity Editor license found", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("No valid Tuanjie Editor license found", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Machine bindings don't match", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("not been activated with a valid License", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Failed to activate/update license", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("License is not active", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("DisplayProgressbar: Unity license", StringComparison.OrdinalIgnoreCase))
                    {
                        return line.Trim();
                    }
                }
            }

            return exitCode == 198 ? "Editor licensing error (exit code 198)" : null;
        }

        private static List<string> ScanLogForImportErrors(string logPath)
        {
            var errors = new List<string>();
            if (!File.Exists(logPath))
            {
                errors.Add("Unity log file was not produced.");
                return errors;
            }

            var errorPatterns = new[]
            {
                new Regex(@"Assets/Exported/.*\b(error|failed)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                new Regex(@"\bError importing\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                new Regex(@"\bFailed to import\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                new Regex(@"\bImportFBX Errors\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                new Regex(@"\bFBX import failed\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                new Regex(@"\berror CS\d{4}\b", RegexOptions.Compiled),
                new Regex(@"\[ValidateImportedAssets\].*(null|Invalid|Empty|Expected|No Mesh)", RegexOptions.IgnoreCase | RegexOptions.Compiled)
            };

            foreach (string line in ReadLinesShared(logPath))
            {
                foreach (var rx in errorPatterns)
                {
                    if (rx.IsMatch(line))
                    {
                        errors.Add(line.Trim());
                        break;
                    }
                }
            }

            return errors;
        }

        private static List<string> ReadLinesShared(string path)
        {
            var lines = new List<string>();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    lines.Clear();
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    while (reader.ReadLine() is { } line)
                    {
                        lines.Add(line);
                    }

                    return lines;
                }
                catch (IOException) when (attempt < 4)
                {
                    System.Threading.Thread.Sleep(250);
                }
            }

            return lines;
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
            }

            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                CopyDirectory(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                    return;
                }
                catch
                {
                    System.Threading.Thread.Sleep(250);
                }
            }
        }
    }
}
