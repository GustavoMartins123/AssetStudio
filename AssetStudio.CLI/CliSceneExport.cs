#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.CLI
{
    internal static class CliSceneExport
    {
        public const string CommandName = "export-scene";

        public const string Usage =
            "export-scene <input> --output <dir or file> [--mode glb|gltf|fbx|unity-project|prefab|unitypackage] [--scene-name <name>] [--file <name or source path>] [--path-id <id>] [--filter <substring>] [--root <file> <id>] [--clip <file> <id>] [--material <file> <id>] [--texture <file> <id>] [--dependency <serialized file>] [--additive-scene <file>] [--assemblies <Managed folder>] [--also-package [path.unitypackage]] [--include-inactive|--active-only] [--lod lod0|all] [--render-pipeline builtin|auto|urp|hdrp] [--terrain-mode mesh|native] [--native-terrain] [--include-physics] [--script-recovery-mode none|recovered|stubs-for-missing|stubs-only] [--generate-stubs] [--il2cpp-dummy-dir <dir>] [--validate-ui-resolutions] [--verify-unity-editor] [--unity-editor-exe <path>] [--roundtrip-report <json>] [--no-ui] [--no-particles] [--no-timelines] [--no-prefab-variants] [--no-cameras-lights] [--no-manifest] [--ascii] [--combine-meshes] [--scale <float>] [--image-format png|webp|tga|jpeg|bmp] [--report <json>] [--format text|json] [--json]";

        public const string UnityRoundtripCommandName = "unity-roundtrip";

        public const string UnityRoundtripUsage =
            "unity-roundtrip <unity-project-dir> [--unity-editor-exe <path>] [--report <file.json>] [--require-editor] [--no-stub-compile-check] [--no-ui-validation] [--skip-auto-discovery] [--format text|json] [--json]";

        internal enum SceneTargetMode
        {
            Glb,
            Gltf,
            Fbx,
            UnityProject,
            Prefab,
            UnityPackage
        }

        private const int MaxFullSceneTextureExportWorkers = 12;

        private static readonly HashSet<string> UnityBuiltInVirtualResources = new(StringComparer.OrdinalIgnoreCase)
        {
            "unity default resources",
            "unity_builtin_extra",
            "tuanjie default resources",
            "tuanjie_builtin_extra"
        };

        internal static bool ShouldUseFullSceneUnityProjectTextureStreaming(SceneTargetMode mode, bool hasExplicitSelection)
        {
            return !hasExplicitSelection && (mode == SceneTargetMode.UnityProject || mode == SceneTargetMode.UnityPackage);
        }

        internal static int ComputeFullSceneTextureExportParallelism(int processorCount)
        {
            return Math.Clamp(Math.Max(1, processorCount), 1, MaxFullSceneTextureExportWorkers);
        }

        public static void PrintHelp(TextWriter stdout)
        {
            stdout.WriteLine("AssetStudio.CLI export-scene - Unified headless scene, prefab, UI/Particle, FBX, GLB, and UnityPackage exporter");
            stdout.WriteLine("Usage:");
            stdout.WriteLine($"  AssetStudio.CLI {Usage}");
            stdout.WriteLine();
            stdout.WriteLine("Modes (--mode / --target):");
            stdout.WriteLine("  glb               Export scene hierarchy via SceneGlbExporter (.glb + manifest) [default]");
            stdout.WriteLine("  gltf              Export scene hierarchy via SceneGlbExporter (.gltf + .bin + manifest)");
            stdout.WriteLine("  fbx               Export scene hierarchy via FbxSharpieExporter (.fbx)");
            stdout.WriteLine("  unity-project     Export openable Unity project (YAML .unity, meshes, materials, textures, UI Canvas, ParticleSystems)");
            stdout.WriteLine("  prefab            Export selected GameObject as Unity .prefab project (including UI Canvas & ParticleSystems)");
            stdout.WriteLine("  unitypackage      Export scene/prefab directly to .unitypackage (or pack an existing Unity project directory)");
            stdout.WriteLine();
            stdout.WriteLine("Selection & Options:");
            stdout.WriteLine("  --output, -o <path>            Destination directory or target file path (required)");
            stdout.WriteLine("  --scene-name <name>            Override exported scene/prefab name");
            stdout.WriteLine("  --file <name or path>          Restrict scene/selection to a matching serialized file");
            stdout.WriteLine("  --path-id <id>                 Select specific GameObject (or component owner) by PathID (repeatable)");
            stdout.WriteLine("  --filter, --name <substring>   Select GameObjects matching name substring (repeatable)");
            stdout.WriteLine("  --root <file> <id>             Explicit root GameObject reference (repeatable)");
            stdout.WriteLine("  --clip <file> <id>             AnimationClip to attach for GLB/glTF/FBX (repeatable)");
            stdout.WriteLine("  --material <file> <id>         Additional Material to embed/export (repeatable)");
            stdout.WriteLine("  --texture <file> <id>          Additional Texture2D to embed/export (repeatable)");
            stdout.WriteLine("  --dependency <file>            Additional serialized file dependency (repeatable)");
            stdout.WriteLine("  --additive-scene <file>        Additional chunk/additive scene file to export in the same Unity project (repeatable)");
            stdout.WriteLine("  --assemblies <Managed dir>     Managed assemblies directory for MonoBehaviour decoding");
            stdout.WriteLine("  --also-package [path]          Also build a .unitypackage alongside unity-project/prefab export");
            stdout.WriteLine("  --include-inactive             Include inactive GameObjects (default for unity-project/prefab)");
            stdout.WriteLine("  --active-only                  Exclude inactive GameObjects (default for glb/gltf when active roots exist)");
            stdout.WriteLine("  --lod lod0|all                 LOD filtering mode (default: lod0)");
            stdout.WriteLine("  --render-pipeline <mode>       Target Unity project material pipeline: builtin | auto | urp | hdrp (default: builtin)");
            stdout.WriteLine("  --terrain-mode mesh|native     Unity project terrain export mode: mesh (default) or native (.asset + .terrainlayer)");
            stdout.WriteLine("  --native-terrain               Shorthand for --terrain-mode native");
            stdout.WriteLine("  --include-physics              Export Rigidbody and Joint physics components in unity-project/prefab");
            stdout.WriteLine("  --script-recovery-mode <mode>  Script recovery mode: none | recovered | stubs-for-missing | stubs-only");
            stdout.WriteLine("  --generate-stubs               Generate compilable structural MonoBehaviour stubs for missing scripts");
            stdout.WriteLine("  --il2cpp-dummy-dir <dir>       IL2CPP DummyDll directory for structural MonoBehaviour field extraction");
            stdout.WriteLine("  --validate-ui-resolutions      Validate exported Canvas/TextMeshPro layouts across multi-resolution matrix");
            stdout.WriteLine("  --verify-unity-editor          Verify exported Unity project via Unity Editor batchmode or honest offline audit");
            stdout.WriteLine("  --unity-editor-exe <path>      Explicit Unity Editor binary path for --verify-unity-editor");
            stdout.WriteLine("  --roundtrip-report <file.json> Write UnityReconstructionIntegrityReport JSON after verification");
            stdout.WriteLine("  --no-ui                        Disable UI Canvas component export in unity-project/prefab");
            stdout.WriteLine("  --no-particles                 Disable ParticleSystem component export in unity-project/prefab");
            stdout.WriteLine("  --no-timelines                 Disable PlayableDirector and TimelineAsset export in unity-project/prefab");
            stdout.WriteLine("  --no-prefab-variants           Disable PrefabInstance and Prefab Variant reconstruction in unity-project/prefab");
            stdout.WriteLine("  --no-cameras-lights            Exclude Camera and Light components in glb/gltf");
            stdout.WriteLine("  --no-manifest                  Skip writing scene/project manifest JSON");
            stdout.WriteLine("  --ascii                        Write ASCII FBX instead of binary FBX (fbx mode)");
            stdout.WriteLine("  --combine-meshes               Combine meshes during FBX export");
            stdout.WriteLine("  --scale <float>                Scale factor for GLB/glTF/FBX (default: 1.0)");
            stdout.WriteLine("  --image-format <fmt>           png | webp | tga | jpeg | bmp (default: png)");
            stdout.WriteLine("  --report <file.json>           Write standardized ExportReport JSON file");
            stdout.WriteLine("  --format text|json | --json    Write pure ExportReport JSON to stdout (logs routed to stderr)");
            stdout.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 3=partial failure, 130=cancelled.");
        }

        public static int Run(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            bool useDecompressionCache,
            CancellationToken cancellationToken)
        {
            string? inputPath = null;
            string? outputPath = null;
            string? sceneNameOverride = null;
            string? fileFilter = null;
            string? assembliesDir = null;
            string? reportPath = null;
            string? alsoPackagePath = null;
            bool alsoPackage = false;
            bool jsonStdout = false;
            SceneTargetMode mode = SceneTargetMode.Glb;
            bool? includeInactiveOverride = null;
            SceneLodExportMode lodMode = SceneLodExportMode.Lod0Only;
            UnityProjectRenderPipelineMode renderPipelineMode = UnityProjectRenderPipelineMode.BuiltIn;
            UnityTerrainExportMode terrainExportMode = UnityTerrainExportMode.ConvertedMesh;
            UnityProjectScriptRecoveryMode scriptRecoveryMode = UnityProjectScriptRecoveryMode.None;
            bool generateStubs = false;
            string? il2CppDummyDir = null;
            bool validateUiResolutions = false;
            bool verifyUnityEditor = false;
            string? unityEditorExe = null;
            string? roundtripReportPath = null;
            bool exportUi = true;
            bool exportParticles = true;
            bool exportTimelines = true;
            bool exportPrefabVariants = true;
            bool exportPhysics = false;
            bool exportCamerasAndLights = true;
            bool writeManifest = true;
            bool asciiFbx = false;
            bool combineMeshes = false;
            float scaleFactor = 1f;
            ImageFormat imageFormat = ImageFormat.Png;

            var pathIds = new List<long>();
            var nameFilters = new List<string>();
            var explicitRoots = new List<(string File, long Id)>();
            var explicitClips = new List<(string File, long Id)>();
            var explicitMaterials = new List<(string File, long Id)>();
            var explicitTextures = new List<(string File, long Id)>();
            var explicitDependencies = new List<string>();
            var additiveSceneInputs = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputPath) || string.IsNullOrWhiteSpace(outputPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--mode", StringComparison.Ordinal) || string.Equals(arg, "--target", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawMode)
                        || !TryParseMode(rawMode!, out mode))
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported {arg} '{rawMode}'. Supported: glb, gltf, fbx, unity-project, prefab, unitypackage.");
                    }
                }
                else if (string.Equals(arg, "--scene-name", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out sceneNameOverride) || string.IsNullOrWhiteSpace(sceneNameOverride))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--file", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out fileFilter) || string.IsNullOrWhiteSpace(fileFilter))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--path-id", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawId)
                        || !long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedId))
                    {
                        return CliRunner.InvalidArg(stderr, "Invalid --path-id value.");
                    }
                    pathIds.Add(parsedId);
                }
                else if (string.Equals(arg, "--filter", StringComparison.Ordinal) || string.Equals(arg, "--name", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? filterVal) || string.IsNullOrWhiteSpace(filterVal))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    nameFilters.Add(filterVal);
                }
                else if (arg is "--root" or "--clip" or "--material" or "--texture")
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? refFile)
                        || string.IsNullOrWhiteSpace(refFile)
                        || ++i >= args.Length
                        || !long.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long refId))
                    {
                        return CliRunner.InvalidArg(stderr, $"Expected {arg} <serialized file> <PathID>.");
                    }
                    var targetList = arg switch
                    {
                        "--root" => explicitRoots,
                        "--clip" => explicitClips,
                        "--material" => explicitMaterials,
                        _ => explicitTextures
                    };
                    targetList.Add((refFile, refId));
                }
                else if (string.Equals(arg, "--dependency", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? depVal) || string.IsNullOrWhiteSpace(depVal))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    explicitDependencies.Add(depVal);
                }
                else if (string.Equals(arg, "--additive-scene", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? addSceneVal) || string.IsNullOrWhiteSpace(addSceneVal))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    additiveSceneInputs.Add(addSceneVal);
                }
                else if (string.Equals(arg, "--assemblies", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out assembliesDir) || string.IsNullOrWhiteSpace(assembliesDir))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--also-package", StringComparison.Ordinal))
                {
                    alsoPackage = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        string candidate = args[i + 1];
                        if (candidate.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase))
                        {
                            alsoPackagePath = candidate;
                            i++;
                        }
                    }
                }
                else if (string.Equals(arg, "--include-inactive", StringComparison.Ordinal))
                {
                    includeInactiveOverride = true;
                }
                else if (string.Equals(arg, "--active-only", StringComparison.Ordinal))
                {
                    includeInactiveOverride = false;
                }
                else if (string.Equals(arg, "--lod", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawLod))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    if (string.Equals(rawLod, "lod0", StringComparison.OrdinalIgnoreCase))
                    {
                        lodMode = SceneLodExportMode.Lod0Only;
                    }
                    else if (string.Equals(rawLod, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        lodMode = SceneLodExportMode.AllLods;
                    }
                    else
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --lod '{rawLod}'. Supported: lod0, all.");
                    }
                }
                else if (string.Equals(arg, "--render-pipeline", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawPipeline)
                        || !TryParseRenderPipelineMode(rawPipeline!, out renderPipelineMode))
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --render-pipeline '{rawPipeline}'. Supported: builtin, auto, urp, hdrp.");
                    }
                }
                else if (string.Equals(arg, "--terrain-mode", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawTerrainMode)
                        || !TryParseTerrainExportMode(rawTerrainMode!, out terrainExportMode))
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --terrain-mode '{rawTerrainMode}'. Supported: mesh, native.");
                    }
                }
                else if (string.Equals(arg, "--native-terrain", StringComparison.Ordinal))
                {
                    terrainExportMode = UnityTerrainExportMode.NativeTerrainData;
                }
                else if (string.Equals(arg, "--include-physics", StringComparison.Ordinal))
                {
                    exportPhysics = true;
                }
                else if (string.Equals(arg, "--script-recovery-mode", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawRecoveryMode)
                        || !TryParseScriptRecoveryMode(rawRecoveryMode!, out scriptRecoveryMode))
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --script-recovery-mode '{rawRecoveryMode}'. Supported: none, recovered, stubs-for-missing, stubs-only.");
                    }
                }
                else if (string.Equals(arg, "--generate-stubs", StringComparison.Ordinal))
                {
                    generateStubs = true;
                }
                else if (string.Equals(arg, "--il2cpp-dummy-dir", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out il2CppDummyDir) || string.IsNullOrWhiteSpace(il2CppDummyDir))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--validate-ui-resolutions", StringComparison.Ordinal))
                {
                    validateUiResolutions = true;
                }
                else if (string.Equals(arg, "--verify-unity-editor", StringComparison.Ordinal))
                {
                    verifyUnityEditor = true;
                }
                else if (string.Equals(arg, "--unity-editor-exe", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out unityEditorExe) || string.IsNullOrWhiteSpace(unityEditorExe))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--roundtrip-report", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out roundtripReportPath) || string.IsNullOrWhiteSpace(roundtripReportPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--no-ui", StringComparison.Ordinal))
                {
                    exportUi = false;
                }
                else if (string.Equals(arg, "--no-particles", StringComparison.Ordinal))
                {
                    exportParticles = false;
                }
                else if (string.Equals(arg, "--no-timelines", StringComparison.Ordinal))
                {
                    exportTimelines = false;
                }
                else if (string.Equals(arg, "--no-prefab-variants", StringComparison.Ordinal))
                {
                    exportPrefabVariants = false;
                }
                else if (string.Equals(arg, "--no-cameras-lights", StringComparison.Ordinal))
                {
                    exportCamerasAndLights = false;
                }
                else if (string.Equals(arg, "--no-manifest", StringComparison.Ordinal))
                {
                    writeManifest = false;
                }
                else if (string.Equals(arg, "--ascii", StringComparison.Ordinal))
                {
                    asciiFbx = true;
                }
                else if (string.Equals(arg, "--combine-meshes", StringComparison.Ordinal))
                {
                    combineMeshes = true;
                }
                else if (string.Equals(arg, "--scale", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawScale)
                        || !float.TryParse(rawScale, NumberStyles.Float, CultureInfo.InvariantCulture, out scaleFactor)
                        || scaleFactor <= 0f
                        || float.IsNaN(scaleFactor)
                        || float.IsInfinity(scaleFactor))
                    {
                        return CliRunner.InvalidArg(stderr, $"Invalid --scale value '{rawScale}'. Expected a positive number.");
                    }
                }
                else if (string.Equals(arg, "--image-format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawImg)
                        || !TryParseImageFormat(rawImg!, out imageFormat))
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --image-format '{rawImg}'. Supported: png, webp, tga, jpeg, bmp.");
                    }
                }
                else if (string.Equals(arg, "--report", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out reportPath) || string.IsNullOrWhiteSpace(reportPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    jsonStdout = true;
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawFmt))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    if (string.Equals(rawFmt, "json", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonStdout = true;
                    }
                    else if (string.Equals(rawFmt, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonStdout = false;
                    }
                    else
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --format '{rawFmt}'. Supported: text, json.");
                    }
                }
                else if (arg.StartsWith('-'))
                {
                    return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{CommandName}'.");
                }
                else if (inputPath == null)
                {
                    inputPath = arg;
                }
                else
                {
                    return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{CommandName}'.");
                }
            }

            if (string.IsNullOrWhiteSpace(inputPath))
            {
                return CliRunner.InvalidArg(stderr, $"Missing required <input> argument for '{CommandName}'.");
            }

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                return CliRunner.InvalidArg(stderr, $"Missing required --output <dir or file> option for '{CommandName}'.");
            }

            string modeLabel = FormatModeLabel(mode);
            string operation = $"CliSceneExport:{modeLabel}";
            var reportOptions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mode"] = modeLabel,
                ["lodMode"] = lodMode.ToString(),
                ["exportUiComponents"] = exportUi.ToString(CultureInfo.InvariantCulture),
                ["exportParticleSystems"] = exportParticles.ToString(CultureInfo.InvariantCulture),
                ["exportPlayableDirectors"] = exportTimelines.ToString(CultureInfo.InvariantCulture),
                ["exportPrefabInstances"] = exportPrefabVariants.ToString(CultureInfo.InvariantCulture),
                ["exportCamerasAndLights"] = exportCamerasAndLights.ToString(CultureInfo.InvariantCulture),
                ["imageFormat"] = imageFormat.ToString().ToLowerInvariant()
            };
            if (!string.IsNullOrWhiteSpace(fileFilter))
            {
                reportOptions["file"] = fileFilter;
            }
            if (!string.IsNullOrWhiteSpace(sceneNameOverride))
            {
                reportOptions["sceneName"] = sceneNameOverride;
            }
            if (renderPipelineMode != UnityProjectRenderPipelineMode.BuiltIn)
            {
                reportOptions["renderPipeline"] = renderPipelineMode.ToString().ToLowerInvariant();
            }
            if (terrainExportMode != UnityTerrainExportMode.ConvertedMesh)
            {
                reportOptions["terrainMode"] = "native";
            }
            if (exportPhysics)
            {
                reportOptions["includePhysics"] = "true";
            }
            if (scriptRecoveryMode != UnityProjectScriptRecoveryMode.None)
            {
                reportOptions["scriptRecoveryMode"] = scriptRecoveryMode.ToString();
            }
            if (generateStubs)
            {
                reportOptions["generateStubs"] = "true";
            }
            if (!string.IsNullOrWhiteSpace(il2CppDummyDir))
            {
                reportOptions["il2cppDummyDir"] = il2CppDummyDir;
            }
            if (validateUiResolutions)
            {
                reportOptions["validateUiResolutions"] = "true";
            }
            if (verifyUnityEditor)
            {
                reportOptions["verifyUnityEditor"] = "true";
            }
            if (additiveSceneInputs.Count > 0)
            {
                reportOptions["additiveScenes"] = additiveSceneInputs.Count.ToString(CultureInfo.InvariantCulture);
            }

            var sw = Stopwatch.StartNew();

            if (!File.Exists(inputPath) && !Directory.Exists(inputPath))
            {
                var missingReport = CliExportAutomation.BuildFailureReport(
                    operation,
                    inputPath,
                    outputPath,
                    "InputNotFound",
                    $"Input path does not exist: '{inputPath}'.",
                    sw.ElapsedMilliseconds,
                    reportOptions);
                return CliExportAutomation.EmitExportReportAndExit(missingReport, reportPath, jsonStdout, stdout, stderr);
            }

            // Direct Unity project directory -> .unitypackage mode via shared UnityPackageExporterService.
            if (mode == SceneTargetMode.UnityPackage
                && Directory.Exists(inputPath)
                && IsExistingUnityProjectDirectory(inputPath)
                && pathIds.Count == 0
                && explicitRoots.Count == 0
                && nameFilters.Count == 0
                && string.IsNullOrWhiteSpace(fileFilter))
            {
                return ExportExistingUnityProjectToPackage(
                    inputPath,
                    outputPath,
                    sceneNameOverride,
                    reportPath,
                    jsonStdout,
                    reportOptions,
                    sw,
                    stdout,
                    stderr,
                    cancellationToken);
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var manager = CliRunner.CreateHeadlessAssetsManager(useDecompressionCache, inputPath, stderr, lazyLoading: true);
                CliRunner.LoadPath(manager, inputPath, cancellationToken);
                int primaryLoadedCount = manager.assetsFileList.Count;
                var additiveSeedGroups = new List<(string InputPath, List<SerializedFile> Files)>();
                foreach (var addPath in additiveSceneInputs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!File.Exists(addPath) && !Directory.Exists(addPath))
                    {
                        throw new FileNotFoundException($"Additive scene input path does not exist: '{addPath}'.", addPath);
                    }
                    int beforeCount = manager.assetsFileList.Count;
                    CliRunner.LoadPath(manager, addPath, cancellationToken);
                    var addedFiles = manager.assetsFileList.Skip(beforeCount).ToList();
                    if (addedFiles.Count > 0)
                    {
                        additiveSeedGroups.Add((addPath, addedFiles));
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();

                if (manager.assetsFileList.Count == 0)
                {
                    var emptyReport = CliExportAutomation.BuildFailureReport(
                        operation,
                        inputPath,
                        outputPath,
                        "NoSerializedFiles",
                        $"No readable Unity serialized files were found in '{inputPath}'.",
                        sw.ElapsedMilliseconds,
                        reportOptions);
                    return CliExportAutomation.EmitExportReportAndExit(emptyReport, reportPath, jsonStdout, stdout, stderr);
                }

                using var lruSuspension = manager.LruCache.SuspendEviction();

                // Select seed serialized files.
                var seedFiles = new List<SerializedFile>();
                if (!string.IsNullOrWhiteSpace(fileFilter))
                {
                    seedFiles.AddRange(manager.assetsFileList.Where(f => MatchesFileFilter(f.fileName, f.originalPath, fileFilter)));
                    if (seedFiles.Count == 0)
                    {
                        throw new InvalidDataException($"No serialized file matched --file '{fileFilter}'.");
                    }
                }
                else
                {
                    seedFiles.AddRange(additiveSeedGroups.Count > 0
                        ? manager.assetsFileList.Take(primaryLoadedCount)
                        : manager.assetsFileList);
                }

                // Resolve explicit references and dependencies before materializing the graph.
                SerializedFile FindFile(string name, long? requiredPathId = null)
                {
                    var matches = manager.assetsFileList.Where(f =>
                        MatchesFileFilter(f.fileName, f.originalPath, name)
                        && (!requiredPathId.HasValue || f.ObjectInfoDic.ContainsKey(requiredPathId.Value)))
                        .Take(2)
                        .ToArray();
                    if (matches.Length != 1)
                    {
                        var target = requiredPathId.HasValue ? $"'{name}' with PathID {requiredPathId.Value}" : $"'{name}'";
                        throw new InvalidDataException($"Expected one serialized file matching {target}, found {(matches.Length == 0 ? "none" : "multiple")}.");
                    }
                    return matches[0];
                }

                var extraDeps = explicitDependencies.Select(name => FindFile(name)).Distinct().ToList();
                foreach (var dep in extraDeps)
                {
                    if (!seedFiles.Contains(dep))
                    {
                        seedFiles.Add(dep);
                    }
                }

                foreach (var r in explicitRoots.Concat(explicitClips).Concat(explicitMaterials).Concat(explicitTextures))
                {
                    var sf = FindFile(r.File, r.Id);
                    if (!seedFiles.Contains(sf))
                    {
                        seedFiles.Add(sf);
                    }
                }

                bool isUnityProjectFamily = mode is SceneTargetMode.UnityProject or SceneTargetMode.Prefab or SceneTargetMode.UnityPackage;
                var requiredTypes = BuildRequiredObjectTypes(
                    includeAnimations: explicitClips.Count > 0,
                    includeCamerasAndLights: exportCamerasAndLights,
                    includeUnityProjectExtras: isUnityProjectFamily,
                    includeUi: exportUi,
                    includeParticles: exportParticles);

                var allSeedFilesForClosure = additiveSeedGroups.Count > 0
                    ? seedFiles.Concat(additiveSeedGroups.SelectMany(static g => g.Files)).Distinct().ToList()
                    : seedFiles;

                var closure = SceneGlbExporter.ResolveAndLoadSceneDependencies(
                    manager,
                    allSeedFilesForClosure,
                    projectRoot: manager.ProjectRoot,
                    resolveSourcePathByFileName: fileName => ResolveSourcePathFromProjectIndex(manager, fileName),
                    cancellationToken: cancellationToken);

                var resolvedDeps = closure.ResolvedDependencies
                    .Concat(extraDeps.Select(static f => f.fileName))
                    .Where(static d => !string.IsNullOrWhiteSpace(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static d => d, StringComparer.Ordinal)
                    .ToList();

                var missingDeps = closure.MissingDependencies
                    .Where(static d => !string.IsNullOrWhiteSpace(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static d => d, StringComparer.Ordinal)
                    .ToList();

                foreach (var file in closure.AllLoadedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SceneGlbExporter.MaterializeSceneObjectsForFile(manager, file, requiredTypes, cancellationToken);
                }

                // Materialize scene-level NavMeshData & PrefabInstance only on seed scene files (never across external shared bundles).
                if (isUnityProjectFamily)
                {
                    var sceneLevelTypes = new HashSet<ClassIDType>
                    {
                        ClassIDType.NavMeshData,
                        ClassIDType.PrefabInstance
                    };
                    foreach (var seedFile in allSeedFilesForClosure)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        SceneGlbExporter.MaterializeSceneObjectsForFile(manager, seedFile, sceneLevelTypes, cancellationToken);
                    }
                }

                using var resolverContext = new HeadlessSceneResolverContext(manager);

                T ResolveTyped<T>((string File, long Id) selection) where T : Object
                {
                    var sf = FindFile(selection.File, selection.Id);
                    var obj = resolverContext.MaterializeFromFile(sf, selection.Id)
                        ?? throw new InvalidDataException($"Cannot resolve '{sf.fileName}' PathID {selection.Id}.");
                    return obj as T ?? throw new InvalidDataException($"'{sf.fileName}' PathID {selection.Id} is {obj.type}, expected {typeof(T).Name}.");
                }

                var clips = explicitClips.Select(ResolveTyped<AnimationClip>).ToArray();
                var materials = explicitMaterials.Select(ResolveTyped<Material>).ToArray();
                var textures = explicitTextures.Select(ResolveTyped<Texture2D>).ToArray();

                // Collect target GameObjects.
                var targetRoots = ResolveTargetGameObjects(
                    seedFiles,
                    explicitRoots,
                    pathIds,
                    nameFilters,
                    FindFile,
                    resolverContext,
                    cancellationToken);

                if (targetRoots.Count == 0)
                {
                    throw new InvalidDataException("No matching GameObjects were found in the input.");
                }

                foreach (var root in targetRoots)
                {
                    SceneGlbExporter.EnsureGameObjectComponentsLinked(root);
                }

                bool hasExplicitSelection = explicitRoots.Count > 0 || pathIds.Count > 0 || nameFilters.Count > 0;
                var roots = hasExplicitSelection
                    ? targetRoots.Distinct().ToList()
                    : SceneGlbExporter.GetTopLevelGameObjects(targetRoots);

                if (roots.Count == 0)
                {
                    roots = targetRoots.Distinct().ToList();
                }

                string defaultName = !string.IsNullOrWhiteSpace(sceneNameOverride)
                    ? sceneNameOverride
                    : (roots.Count == 1 && !string.IsNullOrWhiteSpace(roots[0].m_Name)
                        ? roots[0].m_Name
                        : Path.GetFileNameWithoutExtension(Path.GetFullPath(inputPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                if (string.IsNullOrWhiteSpace(defaultName))
                {
                    defaultName = "Scene";
                }
                string safeName = UnityProjectExporterService.SanitizeFileName(defaultName, "Scene");

                AssemblyLoader? assemblyLoader = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(assembliesDir))
                    {
                        if (!Directory.Exists(assembliesDir))
                        {
                            throw new DirectoryNotFoundException($"Assemblies directory does not exist: '{assembliesDir}'.");
                        }
                        assemblyLoader = new AssemblyLoader();
                        assemblyLoader.Load(assembliesDir);
                    }

                    using var textureResolverScope = ModelConverter.PushTextureResolver(resolverContext.ResolveTexture);

                    ExportReport report;
                    string successTextLine;
                    UnityProjectExportResult? unityExportResult = null;

                    switch (mode)
                    {
                        case SceneTargetMode.Glb:
                        case SceneTargetMode.Gltf:
                        {
                            bool isBinary = mode == SceneTargetMode.Glb;
                            string ext = isBinary ? ".glb" : ".gltf";
                            string resolvedFile = ResolveTargetFilePath(outputPath, safeName + ext, ext);
                            string? parent = Path.GetDirectoryName(resolvedFile);
                            if (!string.IsNullOrEmpty(parent))
                            {
                                Directory.CreateDirectory(parent);
                            }

                            bool includeInactive = includeInactiveOverride
                                ?? (hasExplicitSelection || !roots.Any(static g => g.m_IsActive));

                            var glbOptions = new SceneGlbExportOptions
                            {
                                OutputPath = resolvedFile,
                                SceneName = defaultName,
                                ScenePath = Path.GetFullPath(inputPath),
                                IncludeInactive = includeInactive,
                                LodMode = lodMode,
                                ExportCamerasAndLights = exportCamerasAndLights,
                                WriteManifest = writeManifest,
                                IncludeAnimations = clips.Length > 0,
                                SelectedClips = clips,
                                ScaleFactor = scaleFactor,
                                ImageFormat = imageFormat,
                                Binary = isBinary,
                                SceneSerializedFiles = closure.AllLoadedFiles,
                                SelectedMaterials = materials,
                                SelectedTextures = textures,
                                ResolvedDependencies = resolvedDeps,
                                MissingDependencies = missingDeps,
                                OnConversionCompleted = resolverContext.Clear,
                                ThrowOnCancellation = true
                            };

                            var glbResult = new SceneGlbExporter().ExportScene(
                                roots,
                                glbOptions,
                                textureResolver: resolverContext.ResolveTexture,
                                progressCallback: null,
                                cancellationToken: cancellationToken,
                                meshResolver: resolverContext.ResolveMesh,
                                materialResolver: resolverContext.ResolveMaterial);

                            if (!glbResult.Success)
                            {
                                report = glbResult.Report ?? CliExportAutomation.BuildFailureReport(
                                    operation,
                                    inputPath,
                                    resolvedFile,
                                    "SceneGlbExportFailed",
                                    glbResult.ErrorMessage ?? "Scene GLB export failed.",
                                    sw.ElapsedMilliseconds,
                                    reportOptions,
                                    missingDependencies: missingDeps);
                            }
                            else
                            {
                                report = glbResult.Report ?? BuildSuccessReport(
                                    operation,
                                    inputPath,
                                    resolvedFile,
                                    sw.ElapsedMilliseconds,
                                    reportOptions,
                                    exportedCount: Math.Max(1, glbResult.Stats.TotalNodes),
                                    missingDeps);
                            }
                            successTextLine = $"Exported scene to {resolvedFile}";
                            break;
                        }

                        case SceneTargetMode.Fbx:
                        {
                            string resolvedFile = ResolveTargetFilePath(outputPath, safeName + ".fbx", ".fbx");
                            string? parent = Path.GetDirectoryName(resolvedFile);
                            if (!string.IsNullOrEmpty(parent))
                            {
                                Directory.CreateDirectory(parent);
                            }

                            bool includeInactive = includeInactiveOverride
                                ?? (hasExplicitSelection || !roots.Any(static g => g.m_IsActive));

                            using var model = clips.Length > 0
                                ? new ModelConverter(
                                    defaultName,
                                    roots,
                                    imageFormat,
                                    clips,
                                    textureResolver: resolverContext.ResolveTexture,
                                    meshResolver: resolverContext.ResolveMesh,
                                    materialResolver: resolverContext.ResolveMaterial)
                                : ModelConverter.CreateForScene(
                                    sceneName: defaultName,
                                    rootGameObjects: roots,
                                    imageFormat: imageFormat,
                                    includeInactive: includeInactive,
                                    includeAnimations: false,
                                    textureResolver: resolverContext.ResolveTexture,
                                    progressCallback: null,
                                    cancellationToken: cancellationToken,
                                    meshResolver: resolverContext.ResolveMesh,
                                    materialResolver: resolverContext.ResolveMaterial,
                                    skipDisabledRenderers: true,
                                    sceneOptions: new SceneConversionOptions
                                    {
                                        LodExportMode = lodMode,
                                        IncludeCamerasAndLights = exportCamerasAndLights,
                                        SkipDisabledCamerasAndLights = true,
                                        HideAuxiliaryAndShadowOnlyRenderers = true,
                                        EnableTempSpillStorage = true
                                    });

                            SceneGlbExporter.ReleaseProcessedSceneMeshes(roots, closure.AllLoadedFiles);
                            resolverContext.Clear();
                            SkiaSharp.SKGraphics.PurgeAllCaches();
                            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

                            IImported fbxSource = combineMeshes && model.MeshList?.Count > 1
                                ? ModelConverter.CreateCombinedView(model) ?? (IImported)model
                                : model;

                            var fbxExporter = new FbxSharpieExporter(
                                Path.GetFileName(resolvedFile),
                                scaleFactor: scaleFactor,
                                versionIndex: 4,
                                isAscii: asciiFbx,
                                is60Fps: false,
                                exportSkins: true,
                                exportAnimations: clips.Length > 0,
                                exportBlendShape: true,
                                castToBone: false,
                                boneSize: 10f,
                                exportMeshes: true,
                                writeExportReport: writeManifest)
                            {
                                ReleaseImportedBuffersAfterEncode = true
                            };
                            fbxExporter.Export(fbxSource, resolvedFile);

                            var fbxDiags = BuildMissingDependencyDiagnostics(missingDeps, defaultName);
                            int partialCount = fbxDiags.Count;
                            var status = ExportReport.ComputeOutcomeStatus(
                                exportedCount: Math.Max(1, roots.Count),
                                skippedCount: 0,
                                partialCount: partialCount,
                                failedCount: 0);

                            sw.Stop();
                            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
                            report = new ExportReport
                            {
                                SchemaVersion = CliExportAutomation.CurrentExportReportSchemaVersion,
                                Operation = operation,
                                Status = status,
                                ExporterVersion = identity.DisplayVersion,
                            CommitHash = identity.CommitHash,
                            BuildChannel = identity.BuildChannel,
                            ElapsedMs = sw.ElapsedMilliseconds,
                            InputPath = Path.GetFullPath(inputPath),
                            OutputDirectory = resolvedFile,
                            Options = new SortedDictionary<string, string>(reportOptions, StringComparer.Ordinal)
                            {
                                ["ascii"] = asciiFbx.ToString(CultureInfo.InvariantCulture),
                                ["combineMeshes"] = combineMeshes.ToString(CultureInfo.InvariantCulture)
                            },
                            ExportedCount = Math.Max(1, roots.Count),
                            SkippedCount = 0,
                            PartialCount = partialCount,
                            FailedCount = 0,
                            CancelledCount = 0,
                            MissingDependencies = missingDeps,
                            Diagnostics = fbxDiags
                        };
                        successTextLine = $"Exported FBX scene to {resolvedFile}";
                        break;
                    }

                    case SceneTargetMode.UnityProject:
                    case SceneTargetMode.Prefab:
                    case SceneTargetMode.UnityPackage:
                    {
                        bool isPackageOnly = mode == SceneTargetMode.UnityPackage;
                        bool isPrefab = mode == SceneTargetMode.Prefab;

                        if (isPrefab && roots.Count > 1)
                        {
                            throw new InvalidDataException($"Prefab export expects a single root GameObject, but {roots.Count} matched. Narrow selection with --path-id, --root, or --filter.");
                        }

                        string? stagingDir = null;
                        string projectDir;
                        string? packageOutPath = null;
                        bool buildPackage = isPackageOnly || alsoPackage;

                        if (isPackageOnly)
                        {
                            packageOutPath = ResolveTargetFilePath(outputPath, safeName + ".unitypackage", ".unitypackage");
                            string pkgParent = Path.GetDirectoryName(packageOutPath) ?? Path.GetTempPath();
                            Directory.CreateDirectory(pkgParent);
                            stagingDir = Path.Combine(Path.GetTempPath(), $"AssetStudio_CliUnityPkg_{Guid.NewGuid():N}");
                            Directory.CreateDirectory(stagingDir);
                            projectDir = stagingDir;
                        }
                        else
                        {
                            projectDir = Path.GetFullPath(outputPath);
                            if (alsoPackage)
                            {
                                packageOutPath = !string.IsNullOrWhiteSpace(alsoPackagePath)
                                    ? Path.GetFullPath(alsoPackagePath)
                                    : Path.Combine(projectDir, safeName + ".unitypackage");
                            }
                        }

                        try
                        {
                            string unityVersion = roots[0].assetsFile?.unityVersion ?? string.Empty;
                            bool includeInactive = includeInactiveOverride ?? true;
                            bool useFullSceneTextureStreaming = ShouldUseFullSceneUnityProjectTextureStreaming(mode, hasExplicitSelection);
                            var unityOptions = new UnityProjectExportOptions
                            {
                                OutputDirectory = projectDir,
                                SceneName = defaultName,
                                ScenePath = Path.GetFullPath(inputPath),
                                UnityVersion = unityVersion,
                                IncludeInactive = includeInactive,
                                ExportMeshes = true,
                                ExportTextures = true,
                                ExportMaterials = true,
                                TargetRenderPipeline = renderPipelineMode,
                                ExportMonoBehaviours = true,
                                ExportTerrains = true,
                                TerrainExportMode = terrainExportMode,
                                ExportColliders = true,
                                ExportColliderAuxiliaryMeshes = true,
                                ExportUiComponents = exportUi,
                                ExportParticleSystems = exportParticles,
                                ExportPlayableDirectors = exportTimelines,
                                ExportPrefabInstances = exportPrefabVariants,
                                ExportPhysicsComponents = exportPhysics,
                                ScriptRecoveryMode = scriptRecoveryMode,
                                GenerateMonoBehaviourStubs = generateStubs,
                                Il2CppDummyDllDirectory = il2CppDummyDir,
                                ManagedAssembliesDirectory = assembliesDir,
                                ValidateMultiResolutionUi = validateUiResolutions,
                                TargetLodLevel = lodMode == SceneLodExportMode.Lod0Only ? 0 : null,
                                AlsoBuildUnityPackage = buildPackage,
                                UnityPackageOutputPath = packageOutPath,
                                WriteManifest = !isPackageOnly && writeManifest,
                                SelectedMaterials = materials,
                                SelectedTextures = textures,
                                ResolvedDependencies = resolvedDeps,
                                MissingDependencies = missingDeps,
                                AssemblyLoader = assemblyLoader,
                                MeshResolver = resolverContext.ResolveMesh,
                                MaterialResolver = resolverContext.ResolveMaterial,
                                TextureResolver = resolverContext.ResolveTexture,
                                ObjectResolver = resolverContext.ResolveObject,
                                MaxTextureExportParallelism = useFullSceneTextureStreaming
                                    ? ComputeFullSceneTextureExportParallelism(Environment.ProcessorCount)
                                    : null,
                                ThrowOnCancellation = true
                            };

                            var exporterService = new UnityProjectExporterService();
                            UnityProjectExportResult unityResult;
                            if (!isPrefab && additiveSeedGroups.Count > 0)
                            {
                                var additiveDescriptors = new List<UnityAdditiveSceneDescriptor>(1 + additiveSeedGroups.Count)
                                {
                                    new UnityAdditiveSceneDescriptor
                                    {
                                        SceneName = defaultName,
                                        ScenePath = Path.GetFullPath(inputPath),
                                        RootGameObjects = roots,
                                        IsPrimary = true
                                    }
                                };
                                for (int g = 0; g < additiveSeedGroups.Count; g++)
                                {
                                    var (addPath, addFiles) = additiveSeedGroups[g];
                                    var addGos = new List<GameObject>();
                                    foreach (var asf in addFiles)
                                    {
                                        foreach (var obj in asf.Objects)
                                        {
                                            if (obj is GameObject ago)
                                            {
                                                SceneGlbExporter.EnsureGameObjectComponentsLinked(ago);
                                                addGos.Add(ago);
                                            }
                                        }
                                    }
                                    var addRoots = SceneGlbExporter.GetTopLevelGameObjects(addGos);
                                    if (addRoots.Count == 0) addRoots = addGos;
                                    if (addRoots.Count > 0)
                                    {
                                        string addName = Path.GetFileNameWithoutExtension(Path.GetFullPath(addPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                                        additiveDescriptors.Add(new UnityAdditiveSceneDescriptor
                                        {
                                            SceneName = string.IsNullOrWhiteSpace(addName) ? $"Chunk_{g + 1}" : addName,
                                            ScenePath = Path.GetFullPath(addPath),
                                            RootGameObjects = addRoots,
                                            IsPrimary = false,
                                            ChunkId = $"chunk_{g + 1}"
                                        });
                                    }
                                }

                                unityResult = exporterService.ExportAdditiveScenesToUnityProject(
                                    additiveDescriptors,
                                    unityOptions,
                                    progressCallback: null,
                                    cancellationToken: cancellationToken);
                            }
                            else
                            {
                                unityResult = (isPrefab || (isPackageOnly && hasExplicitSelection && roots.Count == 1))
                                    ? exporterService.ExportPrefabToUnityProject(roots[0], unityOptions, progressCallback: null, cancellationToken: cancellationToken)
                                    : exporterService.ExportSceneToUnityProject(roots, unityOptions, progressCallback: null, cancellationToken: cancellationToken);
                            }
                            unityExportResult = unityResult;
                            resolverContext.ReleasePooledReaders();

                            string effectiveDestination = isPackageOnly && !string.IsNullOrWhiteSpace(packageOutPath)
                                ? packageOutPath
                                : projectDir;

                            if (!unityResult.Success)
                            {
                                report = unityResult.Report ?? CliExportAutomation.BuildFailureReport(
                                    operation,
                                    inputPath,
                                    effectiveDestination,
                                    "UnityProjectExportFailed",
                                    unityResult.ErrorMessage ?? "Unity project export failed.",
                                    sw.ElapsedMilliseconds,
                                    reportOptions,
                                    missingDependencies: missingDeps);
                            }
                            else
                            {
                                report = unityResult.Report ?? BuildSuccessReport(
                                    operation,
                                    inputPath,
                                    effectiveDestination,
                                    sw.ElapsedMilliseconds,
                                    reportOptions,
                                    exportedCount: Math.Max(1, unityResult.Manifest?.Statistics.GameObjects ?? roots.Count),
                                    missingDeps);

                                if (isPackageOnly && !string.IsNullOrWhiteSpace(packageOutPath))
                                {
                                    report = CliExportAutomation.NormalizeReport(
                                        report,
                                        fallbackOperation: operation,
                                        fallbackInputPath: Path.GetFullPath(inputPath),
                                        fallbackOutputDir: packageOutPath);
                                    report = new ExportReport
                                    {
                                        SchemaVersion = report.SchemaVersion,
                                        Operation = operation,
                                        Status = report.Status,
                                        ExporterVersion = report.ExporterVersion,
                                        CommitHash = report.CommitHash,
                                        BuildChannel = report.BuildChannel,
                                        TimestampUtc = report.TimestampUtc,
                                        ElapsedMs = sw.ElapsedMilliseconds,
                                        InputPath = Path.GetFullPath(inputPath),
                                        OutputDirectory = packageOutPath,
                                        DryRun = report.DryRun,
                                        Options = report.Options,
                                        ExportedCount = report.ExportedCount,
                                        SkippedCount = report.SkippedCount,
                                        PartialCount = report.PartialCount,
                                        FailedCount = report.FailedCount,
                                        CancelledCount = report.CancelledCount,
                                        MissingDependencies = report.MissingDependencies,
                                        Diagnostics = report.Diagnostics
                                    };
                                }
                            }

                            successTextLine = isPackageOnly && !string.IsNullOrWhiteSpace(packageOutPath)
                                ? $"Exported Unity package to {packageOutPath}"
                                : $"Exported Unity project to {projectDir}";

                            if (unityResult.Success
                                && !isPackageOnly
                                && (verifyUnityEditor || !string.IsNullOrWhiteSpace(roundtripReportPath)))
                            {
                                var roundtripService = new UnityEditorRoundtripAutomationService();
                                var integrityReport = roundtripService.RunRoundtripVerification(
                                    new UnityEditorRoundtripOptions
                                    {
                                        ProjectDirectory = projectDir,
                                        ExplicitUnityEditorPath = unityEditorExe,
                                        ReportOutputPath = roundtripReportPath,
                                        AllowOfflineValidationWhenEditorUnavailable = true,
                                        ValidateCSharpStubCompilation = true,
                                        ValidateMultiResolutionUi = true
                                    },
                                    cancellationToken);

                                reportOptions["roundtripStatus"] = integrityReport.EditorExecutionStatus.ToString();
                                reportOptions["roundtripPassed"] = integrityReport.Passed ? "true" : "false";
                                if (!string.IsNullOrWhiteSpace(roundtripReportPath))
                                {
                                    reportOptions["roundtripReport"] = Path.GetFullPath(roundtripReportPath);
                                }
                                successTextLine = $"{successTextLine} ({integrityReport.SummaryMessage})";

                                if (!integrityReport.Passed)
                                {
                                    var diags = report.Diagnostics != null
                                        ? new List<ExportDiagnostic>(report.Diagnostics)
                                        : new List<ExportDiagnostic>();
                                    foreach (var loss in integrityReport.LossRegister)
                                    {
                                        if (!string.Equals(loss.Severity, "Error", StringComparison.OrdinalIgnoreCase)) continue;
                                        diags.Add(new ExportDiagnostic
                                        {
                                            Severity = ExportDiagnosticSeverity.Error,
                                            Outcome = ExportItemOutcome.Failed,
                                            Code = loss.Code,
                                            AssetType = loss.LossCategory.ToString(),
                                            AssetName = loss.AssetPath,
                                            Message = loss.Message
                                        });
                                    }

                                    report = new ExportReport
                                    {
                                        SchemaVersion = report.SchemaVersion,
                                        Operation = report.Operation,
                                        Status = ExportOutcomeStatus.Failed,
                                        ExporterVersion = report.ExporterVersion,
                                        CommitHash = report.CommitHash,
                                        BuildChannel = report.BuildChannel,
                                        TimestampUtc = report.TimestampUtc,
                                        ElapsedMs = sw.ElapsedMilliseconds,
                                        InputPath = report.InputPath,
                                        OutputDirectory = report.OutputDirectory,
                                        DryRun = report.DryRun,
                                        Options = report.Options,
                                        ExportedCount = report.ExportedCount,
                                        SkippedCount = report.SkippedCount,
                                        PartialCount = report.PartialCount,
                                        FailedCount = Math.Max(1, report.FailedCount + 1),
                                        CancelledCount = report.CancelledCount,
                                        MissingDependencies = report.MissingDependencies,
                                        Diagnostics = diags
                                    };
                                }
                            }
                        }
                        finally
                        {
                            if (!string.IsNullOrWhiteSpace(stagingDir) && Directory.Exists(stagingDir))
                            {
                                try
                                {
                                    Directory.Delete(stagingDir, recursive: true);
                                }
                                catch
                                {
                                }
                            }
                        }
                        break;
                    }

                    default:
                        throw new InvalidDataException($"Unsupported mode '{mode}'.");
                }

                sw.Stop();
                var normalized = CliExportAutomation.NormalizeReport(
                    report,
                    fallbackOperation: operation,
                    fallbackInputPath: Path.GetFullPath(inputPath),
                    fallbackOutputDir: CliExportAutomation.SafeFullPath(outputPath),
                    extraOptions: reportOptions);

                    if (unityExportResult != null)
                    {
                        return EmitEnrichedUnityProjectReportAndExit(
                            normalized,
                            unityExportResult,
                            reportPath,
                            jsonStdout,
                            stdout,
                            stderr,
                            successTextLine);
                    }

                    return CliExportAutomation.EmitExportReportAndExit(
                        normalized,
                        reportPath,
                        jsonStdout,
                        stdout,
                        stderr,
                        textSuccessLine: successTextLine,
                        emitDiagnosticSummaryToStderr: true);
                }
                finally
                {
                    assemblyLoader?.Clear();
                    resolverContext.Clear();
                    SkiaSharp.SKGraphics.PurgeAllCaches();
                }
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var cancelledReport = CliExportAutomation.BuildCancelledReport(
                    operation,
                    inputPath,
                    outputPath,
                    "Scene export cancelled.",
                    sw.ElapsedMilliseconds,
                    options: reportOptions);
                return CliExportAutomation.EmitExportReportAndExit(cancelledReport, reportPath, jsonStdout, stdout, stderr);
            }
            catch (Exception ex)
            {
                sw.Stop();
                var failReport = CliExportAutomation.BuildFailureReport(
                    operation,
                    inputPath,
                    outputPath,
                    "SceneExportError",
                    ex.Message,
                    sw.ElapsedMilliseconds,
                    reportOptions);
                return CliExportAutomation.EmitExportReportAndExit(failReport, reportPath, jsonStdout, stdout, stderr);
            }
        }

        private static int ExportExistingUnityProjectToPackage(
            string sourceDir,
            string outputPath,
            string? sceneNameOverride,
            string? reportPath,
            bool jsonStdout,
            Dictionary<string, string> reportOptions,
            Stopwatch sw,
            TextWriter stdout,
            TextWriter stderr,
            CancellationToken cancellationToken)
        {
            const string operation = "CliSceneExport:unitypackage";
            try
            {
                string defaultName = !string.IsNullOrWhiteSpace(sceneNameOverride)
                    ? UnityProjectExporterService.SanitizeFileName(sceneNameOverride, "Package")
                    : UnityProjectExporterService.SanitizeFileName(
                        Path.GetFileName(Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                        "Package");
                string resolvedPackage = ResolveTargetFilePath(outputPath, defaultName + ".unitypackage", ".unitypackage");

                var service = new UnityPackageExporterService();
                var pkgResult = service.ExportFromUnityProjectDirectory(new UnityPackageExportOptions
                {
                    SourceProjectOrAssetsDirectory = sourceDir,
                    OutputPackagePath = resolvedPackage,
                    IncludeScripts = true,
                    OverwriteExisting = true,
                    ThrowOnCancellation = true
                }, progress: null, ct: cancellationToken);

                sw.Stop();
                var report = pkgResult.Report ?? (pkgResult.Success
                    ? BuildSuccessReport(operation, sourceDir, resolvedPackage, sw.ElapsedMilliseconds, reportOptions, Math.Max(1, pkgResult.TotalEntriesPacked), new List<string>())
                    : CliExportAutomation.BuildFailureReport(
                        operation,
                        sourceDir,
                        resolvedPackage,
                        "UnityPackageExportFailed",
                        pkgResult.ErrorMessage ?? "Unity package export failed.",
                        sw.ElapsedMilliseconds,
                        reportOptions,
                        existingDiagnostics: pkgResult.Diagnostics));

                return CliExportAutomation.EmitExportReportAndExit(
                    CliExportAutomation.NormalizeReport(report, operation, Path.GetFullPath(sourceDir), resolvedPackage, reportOptions),
                    reportPath,
                    jsonStdout,
                    stdout,
                    stderr,
                    textSuccessLine: $"Exported Unity package to {resolvedPackage}",
                    emitDiagnosticSummaryToStderr: true);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var cancelled = CliExportAutomation.BuildCancelledReport(operation, sourceDir, outputPath, "Unity package export cancelled.", sw.ElapsedMilliseconds, options: reportOptions);
                return CliExportAutomation.EmitExportReportAndExit(cancelled, reportPath, jsonStdout, stdout, stderr);
            }
            catch (Exception ex)
            {
                sw.Stop();
                var failed = CliExportAutomation.BuildFailureReport(operation, sourceDir, outputPath, "UnityPackageExportError", ex.Message, sw.ElapsedMilliseconds, reportOptions);
                return CliExportAutomation.EmitExportReportAndExit(failed, reportPath, jsonStdout, stdout, stderr);
            }
        }

        private static bool IsExistingUnityProjectDirectory(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (Directory.Exists(Path.Combine(full, "Assets")))
                {
                    return true;
                }

                string leaf = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.Equals(leaf, "Assets", StringComparison.OrdinalIgnoreCase)
                    && Directory.EnumerateFiles(full, "*.meta", SearchOption.AllDirectories).Any())
                {
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static List<GameObject> ResolveTargetGameObjects(
            IReadOnlyList<SerializedFile> seedFiles,
            IReadOnlyList<(string File, long Id)> explicitRoots,
            IReadOnlyList<long> pathIds,
            IReadOnlyList<string> nameFilters,
            Func<string, long?, SerializedFile> findFile,
            HeadlessSceneResolverContext resolver,
            CancellationToken cancellationToken)
        {
            var results = new List<GameObject>();
            var seen = new HashSet<GameObject>();

            void AddGo(GameObject? go)
            {
                if (go != null && seen.Add(go))
                {
                    results.Add(go);
                }
            }

            if (explicitRoots.Count > 0)
            {
                foreach (var (file, id) in explicitRoots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sf = findFile(file, id);
                    var go = ResolveOwnerGameObject(sf, id, resolver)
                        ?? throw new InvalidDataException($"'{sf.fileName}' PathID {id} is not a GameObject or Component with a GameObject owner.");
                    AddGo(go);
                }
            }

            if (pathIds.Count > 0)
            {
                foreach (var id in pathIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var matchedFiles = seedFiles.Where(f => f.ObjectInfoDic.ContainsKey(id)).ToList();
                    if (matchedFiles.Count == 0)
                    {
                        throw new InvalidDataException($"PathID {id} was not found in the selected serialized file(s).");
                    }
                    if (matchedFiles.Count > 1)
                    {
                        throw new InvalidDataException($"PathID {id} matches multiple serialized files. Disambiguate using --file or --root <file> <id>.");
                    }

                    var go = ResolveOwnerGameObject(matchedFiles[0], id, resolver)
                        ?? throw new InvalidDataException($"'{matchedFiles[0].fileName}' PathID {id} is not a GameObject or Component with a GameObject owner.");
                    AddGo(go);
                }
            }

            if (explicitRoots.Count == 0 && pathIds.Count == 0)
            {
                foreach (var sf in seedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var obj in sf.Objects)
                    {
                        if (obj is GameObject go)
                        {
                            if (nameFilters.Count == 0
                                || nameFilters.Any(f => !string.IsNullOrEmpty(go.m_Name) && go.m_Name.Contains(f, StringComparison.OrdinalIgnoreCase)))
                            {
                                AddGo(go);
                            }
                        }
                    }
                }
            }
            else if (nameFilters.Count > 0)
            {
                results = results
                    .Where(go => nameFilters.Any(f => !string.IsNullOrEmpty(go.m_Name) && go.m_Name.Contains(f, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            return results;
        }

        private static GameObject? ResolveOwnerGameObject(SerializedFile sf, long pathId, HeadlessSceneResolverContext resolver)
        {
            var obj = resolver.MaterializeFromFile(sf, pathId);
            if (obj is GameObject go)
            {
                return go;
            }

            if (obj is Component comp && comp.m_GameObject != null && !comp.m_GameObject.IsNull)
            {
                if (comp.m_GameObject.TryGet(out var owner) && owner != null)
                {
                    return owner;
                }

                return resolver.ResolveObject(sf, comp.m_GameObject.m_FileID, comp.m_GameObject.m_PathID) as GameObject;
            }

            // Fallback for native components materialized as base AssetStudio.Object (e.g., Canvas, ParticleSystem).
            foreach (var candidate in sf.Objects)
            {
                if (candidate is GameObject ownerGo && ownerGo.m_Components != null)
                {
                    for (int i = 0; i < ownerGo.m_Components.Length; i++)
                    {
                        var ptr = ownerGo.m_Components[i];
                        if (ptr != null && ptr.m_FileID == 0 && ptr.m_PathID == pathId)
                        {
                            return ownerGo;
                        }
                    }
                }
            }

            return null;
        }

        private static HashSet<ClassIDType> BuildRequiredObjectTypes(
            bool includeAnimations,
            bool includeCamerasAndLights,
            bool includeUnityProjectExtras,
            bool includeUi,
            bool includeParticles)
        {
            var types = SceneGlbExporter.GetRequiredSceneObjectTypes(
                includeAnimations: includeAnimations,
                exportCamerasAndLights: includeCamerasAndLights,
                resolveStaticScriptSpawns: includeUnityProjectExtras);

            if (includeUnityProjectExtras)
            {
                types.Add(ClassIDType.MonoBehaviour);
                types.Add(ClassIDType.MonoScript);
                types.Add(ClassIDType.Sprite);
                types.Add(ClassIDType.Font);
                if (includeUi)
                {
                    types.Add(ClassIDType.Canvas);
                    types.Add(ClassIDType.CanvasGroup);
                    types.Add(ClassIDType.CanvasRenderer);
                    types.Add(ClassIDType.RectTransform);
                }
                if (includeParticles)
                {
                    types.Add(ClassIDType.ParticleSystem);
                    types.Add(ClassIDType.ParticleSystemRenderer);
                }
            }

            return types;
        }

        private static int EmitEnrichedUnityProjectReportAndExit(
            ExportReport report,
            UnityProjectExportResult unityResult,
            string? reportPath,
            bool jsonStdout,
            TextWriter stdout,
            TextWriter stderr,
            string textSuccessLine)
        {
            var manifest = unityResult.Manifest;
            var stats = manifest?.Statistics;
            var additiveScenes = manifest?.AdditiveScenes ?? new List<UnityAdditiveSceneManifestEntry>();
            var prefabLineageNotes = manifest?.PrefabLineageNotes ?? new List<string>();
            var timelineExports = manifest?.TimelineExports ?? new List<UnityProjectTimelineExportEntry>();

            int terrains = stats?.Terrains ?? 0;
            int nativeTerrains = stats?.NativeTerrains ?? 0;
            int terrainLayers = stats?.TerrainLayers ?? 0;
            int prefabInstances = stats?.PrefabInstances ?? 0;
            int prefabVariants = stats?.PrefabVariants ?? 0;
            int playableDirectors = stats?.PlayableDirectors ?? 0;
            int timelineAssets = stats?.TimelineAssets ?? 0;
            int timelineTracks = stats?.TimelineTracks ?? 0;
            int timelineClips = stats?.TimelineClips ?? 0;

            var payload = new SceneExportReportPayload
            {
                SchemaVersion = report.SchemaVersion,
                Operation = report.Operation,
                Status = report.Status,
                ExporterVersion = report.ExporterVersion,
                CommitHash = report.CommitHash,
                BuildChannel = report.BuildChannel,
                TimestampUtc = report.TimestampUtc,
                ElapsedMs = report.ElapsedMs,
                InputPath = report.InputPath,
                OutputDirectory = report.OutputDirectory,
                DryRun = report.DryRun,
                Options = report.Options,
                ExportedCount = report.ExportedCount,
                SkippedCount = report.SkippedCount,
                PartialCount = report.PartialCount,
                FailedCount = report.FailedCount,
                CancelledCount = report.CancelledCount,
                MissingDependencies = report.MissingDependencies,
                Diagnostics = report.Diagnostics,
                AdditiveScenes = additiveScenes,
                NativeTerrains = nativeTerrains,
                TerrainLayers = terrainLayers,
                Terrains = terrains,
                PrefabInstances = prefabInstances,
                PrefabVariants = prefabVariants,
                PrefabLineageNotes = prefabLineageNotes,
                PlayableDirectors = playableDirectors,
                TimelineAssets = timelineAssets,
                TimelineTracks = timelineTracks,
                TimelineClips = timelineClips,
                TimelineExports = timelineExports
            };

            string json = System.Text.Json.JsonSerializer.Serialize(payload, ExportReport.JsonOptions);

            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                try
                {
                    var fullReportPath = Path.GetFullPath(reportPath);
                    var dir = Path.GetDirectoryName(fullReportPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    var tmpPath = fullReportPath + ".tmp." + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.WriteAllText(tmpPath, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                        File.Move(tmpPath, fullReportPath, overwrite: true);
                    }
                    catch
                    {
                        try
                        {
                            if (File.Exists(tmpPath)) File.Delete(tmpPath);
                        }
                        catch
                        {
                        }
                        throw;
                    }
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"Error: failed to write export report '{reportPath}': {ex.Message}");
                }
            }

            CliExportAutomation.EmitDiagnosticMessagesToStderr(report, stderr);

            if (jsonStdout)
            {
                stdout.WriteLine(json);
            }
            else
            {
                switch (report.Status)
                {
                    case ExportOutcomeStatus.Completed:
                        stdout.WriteLine(textSuccessLine);
                        WriteReconstructionMetricsSummary(
                            stdout,
                            additiveScenes,
                            terrains,
                            nativeTerrains,
                            terrainLayers,
                            prefabInstances,
                            prefabVariants,
                            prefabLineageNotes,
                            playableDirectors,
                            timelineAssets,
                            timelineTracks,
                            timelineClips);
                        break;
                    case ExportOutcomeStatus.Partial:
                        stdout.WriteLine(report.FormatSummaryLine());
                        WriteReconstructionMetricsSummary(
                            stdout,
                            additiveScenes,
                            terrains,
                            nativeTerrains,
                            terrainLayers,
                            prefabInstances,
                            prefabVariants,
                            prefabLineageNotes,
                            playableDirectors,
                            timelineAssets,
                            timelineTracks,
                            timelineClips);
                        break;
                    case ExportOutcomeStatus.Cancelled:
                        stderr.WriteLine(report.FormatSummaryLine());
                        break;
                    default:
                        break;
                }
            }

            return CliExportAutomation.MapExportOutcomeToExitCode(report.Status);
        }

        private static void WriteReconstructionMetricsSummary(
            TextWriter stdout,
            IReadOnlyList<UnityAdditiveSceneManifestEntry> additiveScenes,
            int terrains,
            int nativeTerrains,
            int terrainLayers,
            int prefabInstances,
            int prefabVariants,
            IReadOnlyList<string> prefabLineageNotes,
            int playableDirectors,
            int timelineAssets,
            int timelineTracks,
            int timelineClips)
        {
            if (additiveScenes.Count > 0)
            {
                stdout.WriteLine($"  AdditiveScenes: {additiveScenes.Count} ({string.Join(", ", additiveScenes.Select(static s => s.AssetPath))})");
            }
            if (terrains > 0 || nativeTerrains > 0 || terrainLayers > 0)
            {
                stdout.WriteLine($"  Terrains: {terrains} (native={nativeTerrains}, layers={terrainLayers})");
            }
            if (prefabInstances > 0 || prefabVariants > 0)
            {
                stdout.WriteLine($"  Prefabs: instances={prefabInstances}, variants={prefabVariants}");
            }
            for (int i = 0; i < prefabLineageNotes.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(prefabLineageNotes[i]))
                {
                    stdout.WriteLine($"  PrefabLineage: {prefabLineageNotes[i]}");
                }
            }
            if (playableDirectors > 0 || timelineAssets > 0 || timelineTracks > 0 || timelineClips > 0)
            {
                stdout.WriteLine($"  Timelines: directors={playableDirectors}, assets={timelineAssets}, tracks={timelineTracks}, clips={timelineClips}");
            }
        }

        private sealed class SceneExportReportPayload
        {
            public int SchemaVersion { get; init; }
            public string Operation { get; init; } = string.Empty;
            public ExportOutcomeStatus Status { get; init; }
            public string ExporterVersion { get; init; } = string.Empty;
            public string CommitHash { get; init; } = string.Empty;
            public string BuildChannel { get; init; } = string.Empty;
            public string TimestampUtc { get; init; } = string.Empty;
            public long ElapsedMs { get; init; }
            public string InputPath { get; init; } = string.Empty;
            public string OutputDirectory { get; init; } = string.Empty;
            public bool DryRun { get; init; }
            public SortedDictionary<string, string> Options { get; init; } = new(StringComparer.Ordinal);
            public int ExportedCount { get; init; }
            public int SkippedCount { get; init; }
            public int PartialCount { get; init; }
            public int FailedCount { get; init; }
            public int CancelledCount { get; init; }
            public List<string> MissingDependencies { get; init; } = new();
            public List<ExportDiagnostic> Diagnostics { get; init; } = new();
            public List<UnityAdditiveSceneManifestEntry> AdditiveScenes { get; init; } = new();
            public int NativeTerrains { get; init; }
            public int TerrainLayers { get; init; }
            public int Terrains { get; init; }
            public int PrefabInstances { get; init; }
            public int PrefabVariants { get; init; }
            public List<string> PrefabLineageNotes { get; init; } = new();
            public int PlayableDirectors { get; init; }
            public int TimelineAssets { get; init; }
            public int TimelineTracks { get; init; }
            public int TimelineClips { get; init; }
            public List<UnityProjectTimelineExportEntry> TimelineExports { get; init; } = new();
        }

        private static List<ExportDiagnostic> BuildMissingDependencyDiagnostics(IReadOnlyList<string> missingDeps, string sceneName)
        {
            var list = new List<ExportDiagnostic>(missingDeps.Count);
            for (int i = 0; i < missingDeps.Count; i++)
            {
                var dep = missingDeps[i];
                list.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "MissingSceneDependency",
                    AssetType = "SerializedFile",
                    AssetName = dep,
                    SourceFile = dep,
                    Message = $"External dependency '{dep}' referenced by scene '{sceneName}' could not be loaded."
                });
            }
            return list;
        }

        private static ExportReport BuildSuccessReport(
            string operation,
            string inputPath,
            string outputDirectory,
            long elapsedMs,
            IReadOnlyDictionary<string, string> options,
            int exportedCount,
            IReadOnlyList<string> missingDependencies)
        {
            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
            var diagnostics = BuildMissingDependencyDiagnostics(missingDependencies, Path.GetFileName(inputPath));
            var status = ExportReport.ComputeOutcomeStatus(
                exportedCount: Math.Max(1, exportedCount),
                skippedCount: 0,
                partialCount: diagnostics.Count,
                failedCount: 0);

            var sortedOptions = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var kvp in options)
            {
                sortedOptions[kvp.Key] = kvp.Value;
            }

            return new ExportReport
            {
                SchemaVersion = CliExportAutomation.CurrentExportReportSchemaVersion,
                Operation = operation,
                Status = status,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                ElapsedMs = elapsedMs,
                InputPath = Path.GetFullPath(inputPath),
                OutputDirectory = outputDirectory,
                Options = sortedOptions,
                ExportedCount = Math.Max(1, exportedCount),
                SkippedCount = 0,
                PartialCount = diagnostics.Count,
                FailedCount = 0,
                CancelledCount = 0,
                MissingDependencies = new List<string>(missingDependencies),
                Diagnostics = diagnostics
            };
        }

        private static string ResolveTargetFilePath(string outputOption, string defaultFileName, string requiredExtension)
        {
            string full = Path.GetFullPath(outputOption);
            if (full.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full))
            {
                return full;
            }

            return Path.Combine(full, defaultFileName);
        }

        private static bool MatchesFileFilter(string serializedFileName, string? originalPath, string fileFilter) =>
            string.Equals(serializedFileName, fileFilter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(originalPath, fileFilter, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static bool TryParseMode(string raw, out SceneTargetMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "glb":
                case "scene-glb":
                    mode = SceneTargetMode.Glb;
                    return true;
                case "gltf":
                case "scene-gltf":
                    mode = SceneTargetMode.Gltf;
                    return true;
                case "fbx":
                case "scene-fbx":
                    mode = SceneTargetMode.Fbx;
                    return true;
                case "unity-project":
                case "unityproject":
                case "unity":
                    mode = SceneTargetMode.UnityProject;
                    return true;
                case "prefab":
                    mode = SceneTargetMode.Prefab;
                    return true;
                case "unitypackage":
                case "unity-package":
                case "package":
                    mode = SceneTargetMode.UnityPackage;
                    return true;
                default:
                    mode = SceneTargetMode.Glb;
                    return false;
            }
        }

        private static string FormatModeLabel(SceneTargetMode mode) => mode switch
        {
            SceneTargetMode.Glb => "glb",
            SceneTargetMode.Gltf => "gltf",
            SceneTargetMode.Fbx => "fbx",
            SceneTargetMode.UnityProject => "unity-project",
            SceneTargetMode.Prefab => "prefab",
            SceneTargetMode.UnityPackage => "unitypackage",
            _ => "glb"
        };

        private static bool TryParseImageFormat(string raw, out ImageFormat format)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "png": format = ImageFormat.Png; return true;
                case "webp": format = ImageFormat.Webp; return true;
                case "tga": format = ImageFormat.Tga; return true;
                case "jpeg":
                case "jpg": format = ImageFormat.Jpeg; return true;
                case "bmp": format = ImageFormat.Bmp; return true;
                default: format = ImageFormat.Png; return false;
            }
        }

        private static bool TryParseTerrainExportMode(string raw, out UnityTerrainExportMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "mesh":
                case "fbx":
                case "converted":
                case "converted-mesh":
                    mode = UnityTerrainExportMode.ConvertedMesh;
                    return true;
                case "native":
                case "terraindata":
                case "terrain-data":
                    mode = UnityTerrainExportMode.NativeTerrainData;
                    return true;
                default:
                    mode = UnityTerrainExportMode.ConvertedMesh;
                    return false;
            }
        }

        public static void PrintUnityRoundtripHelp(TextWriter stdout)
        {
            stdout.WriteLine("AssetStudio.CLI unity-roundtrip - Verify reconstructed Unity projects (Built-in, URP, HDRP) via Unity Editor batchmode or honest offline audit");
            stdout.WriteLine("Usage:");
            stdout.WriteLine($"  AssetStudio.CLI {UnityRoundtripUsage}");
            stdout.WriteLine();
            stdout.WriteLine("Options:");
            stdout.WriteLine("  --unity-editor-exe <path>      Explicit Unity Editor binary path");
            stdout.WriteLine("  --report <file.json>           Write UnityReconstructionIntegrityReport JSON to file");
            stdout.WriteLine("  --require-editor               Fail instead of running offline validation if Unity Editor is not installed");
            stdout.WriteLine("  --no-stub-compile-check        Skip dotnet compilation check for exported C# scripts/stubs");
            stdout.WriteLine("  --no-ui-validation             Skip multi-resolution Canvas/TextMeshPro layout validation");
            stdout.WriteLine("  --skip-auto-discovery          Do not auto-discover Unity Editor installations");
            stdout.WriteLine("  --format text|json | --json    Write pure UnityReconstructionIntegrityReport JSON to stdout");
            stdout.WriteLine("Exit codes: 0=passed, 1=failed/error, 2=invalid arguments, 130=cancelled.");
        }

        public static int RunUnityRoundtrip(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            CancellationToken cancellationToken)
        {
            string? projectDir = null;
            string? unityEditorExe = null;
            string? reportPath = null;
            bool requireEditor = false;
            bool validateStubCompile = true;
            bool validateUi = true;
            bool skipAutoDiscovery = false;
            bool jsonStdout = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--unity-editor-exe", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out unityEditorExe) || string.IsNullOrWhiteSpace(unityEditorExe))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--report", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out reportPath) || string.IsNullOrWhiteSpace(reportPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--require-editor", StringComparison.Ordinal))
                {
                    requireEditor = true;
                }
                else if (string.Equals(arg, "--no-stub-compile-check", StringComparison.Ordinal))
                {
                    validateStubCompile = false;
                }
                else if (string.Equals(arg, "--no-ui-validation", StringComparison.Ordinal))
                {
                    validateUi = false;
                }
                else if (string.Equals(arg, "--skip-auto-discovery", StringComparison.Ordinal))
                {
                    skipAutoDiscovery = true;
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    jsonStdout = true;
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawFmt))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    if (string.Equals(rawFmt, "json", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonStdout = true;
                    }
                    else if (string.Equals(rawFmt, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonStdout = false;
                    }
                    else
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --format '{rawFmt}'. Supported: text, json.");
                    }
                }
                else if (arg.StartsWith('-'))
                {
                    return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{UnityRoundtripCommandName}'.");
                }
                else if (projectDir == null)
                {
                    projectDir = arg;
                }
                else
                {
                    return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{UnityRoundtripCommandName}'.");
                }
            }

            if (string.IsNullOrWhiteSpace(projectDir))
            {
                return CliRunner.InvalidArg(stderr, $"Missing required <unity-project-dir> argument for '{UnityRoundtripCommandName}'.");
            }

            if (!Directory.Exists(projectDir))
            {
                stderr.WriteLine($"Error: Unity project directory does not exist: '{projectDir}'.");
                return CliRunner.ExitRuntimeError;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var service = new UnityEditorRoundtripAutomationService();
                var integrityReport = service.RunRoundtripVerification(
                    new UnityEditorRoundtripOptions
                    {
                        ProjectDirectory = projectDir,
                        ExplicitUnityEditorPath = unityEditorExe,
                        ReportOutputPath = reportPath,
                        AllowOfflineValidationWhenEditorUnavailable = !requireEditor,
                        ValidateCSharpStubCompilation = validateStubCompile,
                        ValidateMultiResolutionUi = validateUi,
                        SkipAutoDiscovery = skipAutoDiscovery
                    },
                    cancellationToken);

                if (jsonStdout)
                {
                    stdout.WriteLine(integrityReport.ToJson());
                }
                else
                {
                    stdout.WriteLine(integrityReport.SummaryMessage);
                    if (integrityReport.LossRegister.Count > 0)
                    {
                        foreach (var loss in integrityReport.LossRegister)
                        {
                            stdout.WriteLine($"  [{loss.LossCategory}/{loss.Severity}] {loss.Code}: {loss.Message} ({loss.AssetPath})");
                        }
                    }
                }

                return integrityReport.Passed ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Unity roundtrip verification cancelled.");
                return CliRunner.ExitCancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error verifying Unity project '{projectDir}': {ex.Message}");
                return CliRunner.ExitRuntimeError;
            }
        }

        private static bool TryParseScriptRecoveryMode(string raw, out UnityProjectScriptRecoveryMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "none":
                case "off":
                    mode = UnityProjectScriptRecoveryMode.None;
                    return true;
                case "recovered":
                case "recovered-only":
                case "recoveredonly":
                    mode = UnityProjectScriptRecoveryMode.RecoveredOnly;
                    return true;
                case "stubs-for-missing":
                case "stubsformissing":
                case "missing-stubs":
                    mode = UnityProjectScriptRecoveryMode.StubsForMissing;
                    return true;
                case "stubs-only":
                case "stubsonly":
                case "stubs":
                    mode = UnityProjectScriptRecoveryMode.StubsOnly;
                    return true;
                default:
                    mode = UnityProjectScriptRecoveryMode.None;
                    return false;
            }
        }

        private static bool TryParseRenderPipelineMode(string raw, out UnityProjectRenderPipelineMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "builtin":
                case "built-in":
                case "standard":
                    mode = UnityProjectRenderPipelineMode.BuiltIn;
                    return true;
                case "auto":
                    mode = UnityProjectRenderPipelineMode.Auto;
                    return true;
                case "urp":
                case "universal":
                    mode = UnityProjectRenderPipelineMode.Urp;
                    return true;
                case "hdrp":
                case "hd":
                case "high-definition":
                    mode = UnityProjectRenderPipelineMode.Hdrp;
                    return true;
                default:
                    mode = UnityProjectRenderPipelineMode.BuiltIn;
                    return false;
            }
        }

        private static string? ResolveSourcePathFromProjectIndex(AssetsManager manager, string serializedFileName)
        {
            if (string.IsNullOrWhiteSpace(serializedFileName))
            {
                return null;
            }

            foreach (var candidate in BuildExternalLookupCandidates(serializedFileName))
            {
                foreach (var handle in manager.ProjectIndex.GetHandlesForFile(candidate))
                {
                    if (!string.IsNullOrWhiteSpace(handle?.OriginalPath) && File.Exists(handle.OriginalPath))
                    {
                        return handle.OriginalPath;
                    }
                }
            }

            return null;
        }

        private static List<string> BuildExternalLookupCandidates(string rawName)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<string>(4);

            void Add(string? value)
            {
                if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                {
                    list.Add(value);
                }
            }

            var trimmed = rawName.Trim();
            Add(trimmed);

            var leaf = SceneGlbExporter.NormalizeExternalLeafName(trimmed);
            Add(leaf);

            if (leaf.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
                && !leaf.StartsWith("CAB-", StringComparison.Ordinal))
            {
                Add("CAB-" + leaf[4..]);
            }

            return list;
        }

        private static bool IsUnityBuiltInVirtualResource(string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return false;
            }

            var leaf = SceneGlbExporter.NormalizeExternalLeafName(rawName.Trim());
            return UnityBuiltInVirtualResources.Contains(leaf);
        }

        /// <summary>
        /// Headless on-demand object/mesh/material/texture resolver matching GUI export behavior
        /// for SceneGlbExporter, UnityProjectExporterService (including UI Canvas &amp; ParticleSystems),
        /// and ModelConverter. Reuses one pooled cloned <see cref="FileReader"/> per touched
        /// <see cref="SerializedFile"/> during resolution and disposes all pooled readers in
        /// <see cref="ReleasePooledReaders"/> / <see cref="Clear"/> / <see cref="Dispose"/>.
        /// </summary>
        internal sealed class HeadlessSceneResolverContext : IDisposable
        {
            private sealed class PooledReaderEntry : IDisposable
            {
                public readonly object SyncRoot = new();
                public FileReader? Reader;

                public void Dispose()
                {
                    lock (SyncRoot)
                    {
                        Reader?.Dispose();
                        Reader = null;
                    }
                }
            }

            private readonly AssetsManager _manager;
            private readonly object _cacheLock = new();
            private readonly object _readerPoolLock = new();
            private readonly Dictionary<string, Mesh?> _meshCache = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Material?> _materialCache = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Texture2D?> _textureCache = new(StringComparer.Ordinal);
            private readonly Dictionary<(SerializedFile SourceFile, int FileId, long PathId), Object?> _objectCache = new();
            private readonly Dictionary<SerializedFile, PooledReaderEntry> _sharedFileReaders = new(ReferenceEqualityComparer.Instance);

            public HeadlessSceneResolverContext(AssetsManager manager)
            {
                _manager = manager;
            }

            internal int ActivePooledReaderCount
            {
                get
                {
                    lock (_readerPoolLock)
                    {
                        return _sharedFileReaders.Count;
                    }
                }
            }

            public void ReleasePooledReaders()
            {
                List<PooledReaderEntry>? toDispose = null;
                lock (_readerPoolLock)
                {
                    if (_sharedFileReaders.Count > 0)
                    {
                        toDispose = new List<PooledReaderEntry>(_sharedFileReaders.Values);
                        _sharedFileReaders.Clear();
                    }
                }

                if (toDispose != null)
                {
                    for (int i = 0; i < toDispose.Count; i++)
                    {
                        toDispose[i].Dispose();
                    }
                }
            }

            public void Clear()
            {
                lock (_cacheLock)
                {
                    _meshCache.Clear();
                    _materialCache.Clear();
                    _textureCache.Clear();
                    _objectCache.Clear();
                }

                ReleasePooledReaders();
            }

            public void Dispose()
            {
                Clear();
            }

            public Object? ResolveObject(SerializedFile sourceFile, int fileId, long pathId)
            {
                if (sourceFile == null || pathId == 0 || fileId < 0)
                {
                    return null;
                }

                var cacheKey = (sourceFile, fileId, pathId);
                lock (_cacheLock)
                {
                    if (_objectCache.TryGetValue(cacheKey, out var cached))
                    {
                        return cached;
                    }
                }

                Object? resolved = null;
                if (fileId == 0)
                {
                    resolved = MaterializeFromFile(sourceFile, pathId);
                }
                else
                {
                    bool skipBuiltIn = false;
                    if (sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
                    {
                        var ext = sourceFile.m_Externals[fileId - 1];
                        if (ext != null)
                        {
                            if (IsUnityBuiltInVirtualResource(ext.fileName) || IsUnityBuiltInVirtualResource(ext.pathName))
                            {
                                skipBuiltIn = true;
                            }
                            else if (_manager.TryFindSerializedFile(ext.fileName, ext.pathName, out var foundSf) && foundSf != null)
                            {
                                resolved = MaterializeFromFile(foundSf, pathId);
                            }
                        }
                    }

                    if (resolved == null && !skipBuiltIn)
                    {
                        resolved = TryResolveExternalObject<Object>(sourceFile, fileId, pathId, expectedType: null, directFile: null);
                    }
                }

                lock (_cacheLock)
                {
                    _objectCache[cacheKey] = resolved;
                }
                return resolved;
            }

            public Mesh? ResolveMesh(Renderer renderer)
            {
                if (renderer == null)
                {
                    return null;
                }

                PPtr<Mesh>? meshPtr = null;
                Object? meshOwner = null;
                if (renderer is SkinnedMeshRenderer smr)
                {
                    meshPtr = smr.m_Mesh;
                    meshOwner = smr;
                }
                else if (renderer.m_GameObject != null
                    && !renderer.m_GameObject.IsNull
                    && renderer.m_GameObject.TryGet(out var go)
                    && go != null)
                {
                    if (go.m_MeshFilter == null)
                    {
                        SceneGlbExporter.EnsureGameObjectComponentsLinked(go);
                    }

                    if (go.m_MeshFilter != null)
                    {
                        meshPtr = go.m_MeshFilter.m_Mesh;
                        meshOwner = go.m_MeshFilter;
                    }
                }

                if (meshPtr == null || meshPtr.IsNull || meshOwner == null)
                {
                    return null;
                }

                var cacheKey = $"{meshOwner.assetsFile?.fileName ?? string.Empty}|{meshPtr.m_FileID}|{meshPtr.m_PathID}";
                lock (_cacheLock)
                {
                    if (_meshCache.TryGetValue(cacheKey, out var cached))
                    {
                        return cached;
                    }
                }

                Mesh? resolved = null;
                if (!meshPtr.TryGet(out resolved))
                {
                    meshPtr.TryGetAssetsFile(out var directFile);
                    resolved = TryResolveExternalObject<Mesh>(meshOwner.assetsFile, meshPtr.m_FileID, meshPtr.m_PathID, ClassIDType.Mesh, directFile);
                }

                lock (_cacheLock)
                {
                    _meshCache[cacheKey] = resolved;
                }
                return resolved;
            }

            public Material? ResolveMaterial(Renderer renderer, Mesh mesh, int slotIndex)
            {
                if (renderer?.m_Materials == null || renderer.m_Materials.Length == 0 || slotIndex < 0)
                {
                    return null;
                }

                Material? TryResolveSlot(int idx)
                {
                    if (idx < 0 || idx >= renderer.m_Materials.Length)
                    {
                        return null;
                    }

                    var matPtr = renderer.m_Materials[idx];
                    if (matPtr == null || matPtr.IsNull)
                    {
                        return null;
                    }

                    var cacheKey = $"{renderer.assetsFile?.fileName ?? string.Empty}|{matPtr.m_FileID}|{matPtr.m_PathID}";
                    lock (_cacheLock)
                    {
                        if (_materialCache.TryGetValue(cacheKey, out var cached))
                        {
                            return cached;
                        }
                    }

                    Material? resolved = null;
                    if (!matPtr.TryGet(out resolved))
                    {
                        matPtr.TryGetAssetsFile(out var directFile);
                        resolved = TryResolveExternalObject<Material>(renderer.assetsFile, matPtr.m_FileID, matPtr.m_PathID, ClassIDType.Material, directFile);
                    }

                    lock (_cacheLock)
                    {
                        _materialCache[cacheKey] = resolved;
                    }
                    return resolved;
                }

                var material = TryResolveSlot(slotIndex);
                if (material == null && renderer.m_StaticBatchInfo?.subMeshCount > 0)
                {
                    material = TryResolveSlot(slotIndex + renderer.m_StaticBatchInfo.firstSubMesh);
                }
                if (material == null && slotIndex >= renderer.m_Materials.Length)
                {
                    material = TryResolveSlot(renderer.m_Materials.Length - 1);
                }

                return material;
            }

            public Texture2D? ResolveTexture(Material material, string propertyName, PPtr<Texture>? texPtr)
            {
                if (material == null || texPtr == null || texPtr.IsNull)
                {
                    return null;
                }

                var cacheKey = $"{material.assetsFile?.fileName ?? string.Empty}|{texPtr.m_FileID}|{texPtr.m_PathID}";
                lock (_cacheLock)
                {
                    if (_textureCache.TryGetValue(cacheKey, out var cached))
                    {
                        return cached;
                    }
                }

                Texture2D? resolved = null;
                if (texPtr.TryGetAssetsFile(out var directFile) && directFile != null)
                {
                    if (directFile.TryGetObject(texPtr.m_PathID, out var existingObj))
                    {
                        resolved = existingObj as Texture2D;
                    }
                    else
                    {
                        resolved = MaterializeFromFile(directFile, texPtr.m_PathID) as Texture2D;
                    }
                }

                if (resolved == null)
                {
                    if (texPtr.TryGet(out var directTex))
                    {
                        resolved = directTex as Texture2D;
                    }
                    else
                    {
                        resolved = TryResolveExternalObject<Texture2D>(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, ClassIDType.Texture2D, directFile);
                    }
                }

                lock (_cacheLock)
                {
                    _textureCache[cacheKey] = resolved;
                }
                return resolved;
            }

            private PooledReaderEntry? GetOrCreatePooledReader(SerializedFile file)
            {
                if (file.reader == null)
                {
                    return null;
                }

                lock (_readerPoolLock)
                {
                    if (_sharedFileReaders.TryGetValue(file, out var existing))
                    {
                        return existing;
                    }

                    var entry = new PooledReaderEntry
                    {
                        Reader = file.reader.Clone()
                    };
                    _sharedFileReaders[file] = entry;
                    return entry;
                }
            }

            public Object? MaterializeFromFile(SerializedFile file, long pathId)
            {
                if (file == null || pathId == 0)
                {
                    return null;
                }

                if (file.TryGetObject(pathId, out var loaded) && loaded != null)
                {
                    return loaded;
                }

                var handle = _manager.ProjectIndex.GetHandle(file, pathId);
                if (handle?.RealObject != null)
                {
                    return handle.RealObject;
                }

                ObjectInfo? info = null;
                bool hasObjectInfo = file.ObjectInfoDic != null
                    && file.ObjectInfoDic.TryGetValue(pathId, out info)
                    && info != null;
                if (handle == null && !hasObjectInfo)
                {
                    return null;
                }

                if (file.reader == null)
                {
                    return null;
                }

                PooledReaderEntry? readerEntry;
                try
                {
                    readerEntry = GetOrCreatePooledReader(file);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Headless scene resolver failed to open reader for '{file.fileName}': {ex.Message}");
                    return null;
                }

                if (readerEntry == null)
                {
                    return null;
                }

                lock (readerEntry.SyncRoot)
                {
                    if (file.TryGetObject(pathId, out loaded) && loaded != null)
                    {
                        return loaded;
                    }

                    if (readerEntry.Reader == null)
                    {
                        if (file.reader == null)
                        {
                            return null;
                        }
                        readerEntry.Reader = file.reader.Clone();
                    }

                    if (handle != null)
                    {
                        var resolved = _manager.ResolveHandle(handle, readerEntry.Reader);
                        if (resolved != null)
                        {
                            return resolved;
                        }
                    }

                    if (hasObjectInfo)
                    {
                        try
                        {
                            var objReader = new ObjectReader(readerEntry.Reader, file, info!);
                            var created = AssetsManager.CreateObjectFromReader(objReader);
                            created.DetachTemporaryReader();
                            file.AddObject(created);
                            if (handle != null)
                            {
                                handle.RealObject = created;
                                if (_manager.LazyLoading)
                                {
                                    _manager.LruCache.RecordAccess(handle);
                                }
                            }
                            return created;
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Headless scene resolver failed to materialize PathID={pathId} from '{file.fileName}': {ex.Message}");
                        }
                    }
                }

                return null;
            }

            private T? TryResolveExternalObject<T>(
                SerializedFile? ownerFile,
                int fileId,
                long pathId,
                ClassIDType? expectedType,
                SerializedFile? directFile) where T : Object
            {
                if (pathId == 0)
                {
                    return null;
                }

                if (directFile != null && MaterializeFromFile(directFile, pathId) is T fromDirect)
                {
                    return fromDirect;
                }

                if (ownerFile == null)
                {
                    return null;
                }

                var candidateNames = new List<string>();
                var seenNames = new HashSet<string>(StringComparer.Ordinal);
                void AddCandidates(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw) || IsUnityBuiltInVirtualResource(raw))
                    {
                        return;
                    }

                    foreach (var c in BuildExternalLookupCandidates(raw))
                    {
                        if (seenNames.Add(c))
                        {
                            candidateNames.Add(c);
                        }
                    }
                }

                if (fileId == 0)
                {
                    AddCandidates(ownerFile.fileName);
                }
                else if (fileId > 0 && ownerFile.m_Externals != null && fileId - 1 < ownerFile.m_Externals.Count)
                {
                    var ext = ownerFile.m_Externals[fileId - 1];
                    if (ext != null)
                    {
                        if (IsUnityBuiltInVirtualResource(ext.fileName) || IsUnityBuiltInVirtualResource(ext.pathName))
                        {
                            return null;
                        }

                        if (_manager.TryFindSerializedFile(ext.fileName, ext.pathName, out var foundSf) && foundSf != null)
                        {
                            if (MaterializeFromFile(foundSf, pathId) is T fromFound)
                            {
                                return fromFound;
                            }
                            // foundSf was already checked via O(1) ObjectsDic/ProjectIndex/ObjectInfoDic.
                            return null;
                        }

                        AddCandidates(ext.fileName);
                        AddCandidates(ext.pathName);
                    }
                }

                for (int i = 0; i < candidateNames.Count; i++)
                {
                    var candidate = candidateNames[i];
                    if (_manager.TryFindSerializedFile(candidate, null, out var loadedSf) && loadedSf != null)
                    {
                        if (MaterializeFromFile(loadedSf, pathId) is T fromLoaded)
                        {
                            return fromLoaded;
                        }
                        continue;
                    }

                    foreach (var handle in _manager.ProjectIndex.GetHandlesForFile(candidate))
                    {
                        if (handle == null || handle.PathID != pathId)
                        {
                            continue;
                        }
                        if (expectedType.HasValue && handle.Type != expectedType.Value)
                        {
                            continue;
                        }

                        if (handle.RealObject is T existing)
                        {
                            return existing;
                        }

                        if (handle.SourceFile != null && MaterializeFromFile(handle.SourceFile, handle.PathID) is T resolved)
                        {
                            return resolved;
                        }
                    }
                }

                return null;
            }
        }
    }
}
