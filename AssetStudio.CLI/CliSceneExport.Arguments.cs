#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AssetStudio.CLI
{
    internal static partial class CliSceneExport
    {
        private sealed class SceneArguments
        {
            private string? inputPath;
            internal string InputPath => inputPath ?? throw new InvalidOperationException("Missing inputPath.");
            private string? outputPath;
            internal string OutputPath => outputPath ?? throw new InvalidOperationException("Missing outputPath.");
            internal string? SceneNameOverride;
            internal string? FileFilter;
            internal string? AssembliesDir;
            internal string? ReportPath;
            internal string? AlsoPackagePath;
            internal bool AlsoPackage = false;
            internal bool JsonStdout = false;
            internal SceneTargetMode Mode = SceneTargetMode.Glb;
            internal bool? IncludeInactiveOverride;
            internal SceneLodExportMode LodMode = SceneLodExportMode.Lod0Only;
            internal UnityProjectRenderPipelineMode RenderPipelineMode = UnityProjectRenderPipelineMode.BuiltIn;
            internal bool ExplicitRenderPipeline;
            internal UnityTerrainExportMode TerrainExportMode = UnityTerrainExportMode.ConvertedMesh;
            internal UnityProjectScriptRecoveryMode ScriptRecoveryMode = UnityProjectScriptRecoveryMode.None;
            internal bool GenerateStubs = false;
            internal string? Il2CppDummyDir;
            internal bool ValidateUiResolutions = false;
            internal bool VerifyUnityEditor = false;
            internal string? UnityEditorExe;
            internal string? RoundtripReportPath;
            internal bool ExportUi = true;
            internal bool ExportParticles = true;
            internal bool ExportTimelines = true;
            internal bool ExportPrefabVariants = true;
            internal bool ExportPhysics = false;
            internal bool ExportCamerasAndLights = true;
            internal bool WriteManifest = true;
            internal bool AsciiFbx = false;
            internal bool CombineMeshes = false;
            internal float ScaleFactor = 1f;
            internal ImageFormat ImageFormat = ImageFormat.Png;
            internal readonly List<long> PathIds = new();
            internal readonly List<string> NameFilters = new();
            internal readonly List<(string File, long Id)> ExplicitRoots = new();
            internal readonly List<(string File, long Id)> ExplicitClips = new();
            internal readonly List<(string File, long Id)> ExplicitMaterials = new();
            internal readonly List<(string File, long Id)> ExplicitTextures = new();
            internal readonly List<string> ExplicitDependencies = new();
            internal readonly List<string> AdditiveSceneInputs = new();

            internal bool HasExplicitSelection => ExplicitRoots.Count > 0 || PathIds.Count > 0 || NameFilters.Count > 0;
            internal bool IsUnityTarget => Mode is SceneTargetMode.UnityProject or SceneTargetMode.Prefab or SceneTargetMode.UnityPackage;

            internal int Parse(string[] args, TextWriter stderr)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string arg = args[i];
                    if (TryApplyFlag(arg))
                        continue;

                    int result = arg switch
                    {
                        "--output" or "-o" => ReadString(args, ref i, stderr, out outputPath),
                        "--scene-name" => ReadString(args, ref i, stderr, out SceneNameOverride),
                        "--file" => ReadString(args, ref i, stderr, out FileFilter),
                        "--assemblies" => ReadString(args, ref i, stderr, out AssembliesDir),
                        "--il2cpp-dummy-dir" => ReadString(args, ref i, stderr, out Il2CppDummyDir),
                        "--unity-editor-exe" => ReadString(args, ref i, stderr, out UnityEditorExe),
                        "--roundtrip-report" => ReadString(args, ref i, stderr, out RoundtripReportPath),
                        "--report" => ReadString(args, ref i, stderr, out ReportPath),
                        "--filter" or "--name" => AppendString(args, ref i, stderr, NameFilters),
                        "--dependency" => AppendString(args, ref i, stderr, ExplicitDependencies),
                        "--additive-scene" => AppendString(args, ref i, stderr, AdditiveSceneInputs),
                        "--root" => AppendReference(args, ref i, stderr, ExplicitRoots),
                        "--clip" => AppendReference(args, ref i, stderr, ExplicitClips),
                        "--material" => AppendReference(args, ref i, stderr, ExplicitMaterials),
                        "--texture" => AppendReference(args, ref i, stderr, ExplicitTextures),
                        "--also-package" => RequestPackage(args, ref i),
                        "--mode" or "--target" or "--path-id" or "--lod" or "--render-pipeline"
                            or "--terrain-mode" or "--script-recovery-mode" or "--scale"
                            or "--image-format" or "--format" => ReadTypedValue(args, ref i, stderr),
                        _ => ReadInput(arg, stderr)
                    };
                    if (result != CliRunner.ExitSuccess)
                        return result;
                }

                if (string.IsNullOrWhiteSpace(inputPath))
                {
                    return CliRunner.InvalidArg(stderr, $"Missing required <input> argument for '{CommandName}'.");
                }

                if (string.IsNullOrWhiteSpace(outputPath))
                {
                    return CliRunner.InvalidArg(stderr, $"Missing required --output <dir or file> option for '{CommandName}'.");
                }
                return CliRunner.ExitSuccess;
            }

            private int ReadInput(string arg, TextWriter stderr)
            {
                if (arg.StartsWith('-'))
                    return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{CommandName}'.");
                if (inputPath != null)
                    return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{CommandName}'.");
                inputPath = arg;
                return CliRunner.ExitSuccess;
            }

            private bool TryApplyFlag(string arg)
            {
                switch (arg)
                {
                    case "--include-inactive": IncludeInactiveOverride = true; break;
                    case "--active-only": IncludeInactiveOverride = false; break;
                    case "--native-terrain": TerrainExportMode = UnityTerrainExportMode.NativeTerrainData; break;
                    case "--include-physics": ExportPhysics = true; break;
                    case "--generate-stubs": GenerateStubs = true; break;
                    case "--validate-ui-resolutions": ValidateUiResolutions = true; break;
                    case "--verify-unity-editor": VerifyUnityEditor = true; break;
                    case "--no-ui": ExportUi = false; break;
                    case "--no-particles": ExportParticles = false; break;
                    case "--no-timelines": ExportTimelines = false; break;
                    case "--no-prefab-variants": ExportPrefabVariants = false; break;
                    case "--no-cameras-lights": ExportCamerasAndLights = false; break;
                    case "--no-manifest": WriteManifest = false; break;
                    case "--ascii": AsciiFbx = true; break;
                    case "--combine-meshes": CombineMeshes = true; break;
                    case "--json": JsonStdout = true; break;
                    default: return false;
                }
                return true;
            }

            private static int ReadString(string[] args, ref int i, TextWriter stderr, out string? value) =>
                CliRunner.TryReadOptionValue(args, ref i, args[i], stderr, out value) && !string.IsNullOrWhiteSpace(value)
                    ? CliRunner.ExitSuccess
                    : CliRunner.ExitInvalidArguments;

            private static int AppendString(string[] args, ref int i, TextWriter stderr, List<string> values)
            {
                int result = ReadString(args, ref i, stderr, out string? value);
                if (result == CliRunner.ExitSuccess)
                    values.Add(value!);
                return result;
            }

            private static int AppendReference(string[] args, ref int i, TextWriter stderr, List<(string File, long Id)> values)
            {
                string arg = args[i];
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? refFile)
                    || string.IsNullOrWhiteSpace(refFile)
                    || ++i >= args.Length
                    || !long.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long refId))
                {
                    return CliRunner.InvalidArg(stderr, $"Expected {arg} <serialized file> <PathID>.");
                }
                values.Add((refFile, refId));
                return CliRunner.ExitSuccess;
            }

            private int RequestPackage(string[] args, ref int i)
            {
                AlsoPackage = true;
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-')
                    && args[i + 1].EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase))
                {
                    AlsoPackagePath = args[++i];
                }
                return CliRunner.ExitSuccess;
            }

            private int ReadTypedValue(string[] args, ref int i, TextWriter stderr)
            {
                string arg = args[i];
                bool hasValue = CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? value);
                switch (arg)
                {
                    case "--mode":
                    case "--target":
                        if (!hasValue
                            || !TryParseMode(value!, out Mode))
                        {
                            return CliRunner.InvalidArg(stderr, $"Unsupported {arg} '{value}'. Supported: glb, gltf, fbx, unity-project, prefab, unitypackage.");
                        }
                        break;
                    case "--path-id":
                        if (!hasValue
                            || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedId))
                        {
                            return CliRunner.InvalidArg(stderr, "Invalid --path-id value.");
                        }
                        PathIds.Add(parsedId);
                        break;
                    case "--lod":
                        if (!hasValue)
                        {
                            return CliRunner.ExitInvalidArguments;
                        }
                        if (string.Equals(value, "lod0", StringComparison.OrdinalIgnoreCase))
                        {
                            LodMode = SceneLodExportMode.Lod0Only;
                        }
                        else if (string.Equals(value, "all", StringComparison.OrdinalIgnoreCase))
                        {
                            LodMode = SceneLodExportMode.AllLods;
                        }
                        else
                        {
                            return CliRunner.InvalidArg(stderr, $"Unsupported --lod '{value}'. Supported: lod0, all.");
                        }
                        break;
                    case "--render-pipeline":
                        if (!hasValue
                            || !TryParseRenderPipelineMode(value!, out RenderPipelineMode))
                        {
                            return CliRunner.InvalidArg(stderr, $"Unsupported --render-pipeline '{value}'. Supported: builtin, auto, urp, hdrp.");
                        }
                        ExplicitRenderPipeline = true;
                        break;
                    case "--terrain-mode":
                        if (!hasValue
                            || !TryParseTerrainExportMode(value!, out TerrainExportMode))
                        {
                            return CliRunner.InvalidArg(stderr, $"Unsupported --terrain-mode '{value}'. Supported: mesh, native.");
                        }
                        break;
                    case "--script-recovery-mode":
                        if (!hasValue
                            || !TryParseScriptRecoveryMode(value!, out ScriptRecoveryMode))
                        {
                            return CliRunner.InvalidArg(stderr, $"Unsupported --script-recovery-mode '{value}'. Supported: none, recovered, stubs-for-missing, stubs-only.");
                        }
                        break;
                    case "--scale":
                        if (!hasValue
                            || !float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out ScaleFactor)
                            || ScaleFactor <= 0f
                            || float.IsNaN(ScaleFactor)
                            || float.IsInfinity(ScaleFactor))
                        {
                            return CliRunner.InvalidArg(stderr, $"Invalid --scale value '{value}'. Expected a positive number.");
                        }
                        break;
                    case "--image-format":
                        if (!hasValue
                            || !TryParseImageFormat(value!, out ImageFormat))
                        {
                            return CliRunner.InvalidArg(stderr, $"Unsupported --image-format '{value}'. Supported: png, webp, tga, jpeg, bmp.");
                        }
                        break;
                    case "--format":
                        if (!hasValue)
                        {
                            return CliRunner.ExitInvalidArguments;
                        }
                        if (string.Equals(value, "json", StringComparison.OrdinalIgnoreCase))
                        {
                            JsonStdout = true;
                        }
                        else if (string.Equals(value, "text", StringComparison.OrdinalIgnoreCase))
                        {
                            JsonStdout = false;
                        }
                        else
                        {
                            return CliRunner.InvalidArg(stderr, $"Unsupported --format '{value}'. Supported: text, json.");
                        }
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(arg), arg, "Unsupported typed option.");
                }
                return CliRunner.ExitSuccess;
            }

            internal Dictionary<string, string> BuildReportOptions()
            {
                string modeLabel = FormatModeLabel(Mode);
                var reportOptions = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["mode"] = modeLabel,
                    ["lodMode"] = LodMode.ToString(),
                    ["exportUiComponents"] = ExportUi.ToString(CultureInfo.InvariantCulture),
                    ["exportParticleSystems"] = ExportParticles.ToString(CultureInfo.InvariantCulture),
                    ["exportPlayableDirectors"] = ExportTimelines.ToString(CultureInfo.InvariantCulture),
                    ["exportPrefabInstances"] = ExportPrefabVariants.ToString(CultureInfo.InvariantCulture),
                    ["exportCamerasAndLights"] = ExportCamerasAndLights.ToString(CultureInfo.InvariantCulture),
                    ["imageFormat"] = ImageFormat.ToString().ToLowerInvariant()
                };
                if (!string.IsNullOrWhiteSpace(FileFilter))
                {
                    reportOptions["file"] = FileFilter;
                }
                if (!string.IsNullOrWhiteSpace(SceneNameOverride))
                {
                    reportOptions["sceneName"] = SceneNameOverride;
                }
                if (RenderPipelineMode != UnityProjectRenderPipelineMode.BuiltIn)
                {
                    reportOptions["renderPipeline"] = RenderPipelineMode.ToString().ToLowerInvariant();
                }
                if (TerrainExportMode != UnityTerrainExportMode.ConvertedMesh)
                {
                    reportOptions["terrainMode"] = "native";
                }
                if (ExportPhysics)
                {
                    reportOptions["includePhysics"] = "true";
                }
                if (ScriptRecoveryMode != UnityProjectScriptRecoveryMode.None)
                {
                    reportOptions["scriptRecoveryMode"] = ScriptRecoveryMode.ToString();
                }
                if (GenerateStubs)
                {
                    reportOptions["generateStubs"] = "true";
                }
                if (!string.IsNullOrWhiteSpace(Il2CppDummyDir))
                {
                    reportOptions["il2cppDummyDir"] = Il2CppDummyDir;
                }
                if (ValidateUiResolutions)
                {
                    reportOptions["validateUiResolutions"] = "true";
                }
                if (VerifyUnityEditor)
                {
                    reportOptions["verifyUnityEditor"] = "true";
                }
                if (AdditiveSceneInputs.Count > 0)
                {
                    reportOptions["additiveScenes"] = AdditiveSceneInputs.Count.ToString(CultureInfo.InvariantCulture);
                }
                return reportOptions;
            }
        }
    }
}
