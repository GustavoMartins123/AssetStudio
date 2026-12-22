#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AssetStudio.Adapters;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.CLI;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;
using CecilMethodAttributes = Mono.Cecil.MethodAttributes;
using CecilPropertyAttributes = Mono.Cecil.PropertyAttributes;
using CecilTypeAttributes = Mono.Cecil.TypeAttributes;

namespace AssetStudio.Tests;

public sealed class SolutionArchitectureAndSdkParityTests
{
    private static readonly string[] MainProjectNames =
    {
        "AssetStudio",
        "AssetStudio.Sdk",
        "Texture2DDecoderWrapper",
        "AssetStudioUtility",
        "AssetStudio.Models",
        "AssetStudio.Indexing",
        "AssetStudio.Analysis",
        "AssetStudio.Scripting",
        "AssetStudio.ProjectStorage",
        "AssetStudio.Modding",
        "AssetStudio.UseCases",
        "AssetStudio.Avalonia",
        "AssetStudio.CLI"
    };

    private static readonly string[] DomainLibraryProjectNames =
    {
        "AssetStudio",
        "AssetStudio.Sdk",
        "Texture2DDecoderWrapper",
        "AssetStudioUtility",
        "AssetStudio.Models",
        "AssetStudio.Indexing",
        "AssetStudio.Analysis",
        "AssetStudio.Scripting",
        "AssetStudio.ProjectStorage",
        "AssetStudio.Modding",
        "AssetStudio.UseCases"
    };

    private static readonly (string Name, string RelativeCsprojPath)[] AllGraphProjects =
    {
        ("AssetStudio", "AssetStudio/AssetStudio.csproj"),
        ("AssetStudio.Sdk", "AssetStudio.Sdk/AssetStudio.Sdk.csproj"),
        ("Texture2DDecoderWrapper", "Texture2DDecoderWrapper/Texture2DDecoderWrapper.csproj"),
        ("AssetStudioUtility", "AssetStudioUtility/AssetStudioUtility.csproj"),
        ("AssetStudio.Models", "AssetStudio.Models/AssetStudio.Models.csproj"),
        ("AssetStudio.Indexing", "AssetStudio.Indexing/AssetStudio.Indexing.csproj"),
        ("AssetStudio.Analysis", "AssetStudio.Analysis/AssetStudio.Analysis.csproj"),
        ("AssetStudio.Scripting", "AssetStudio.Scripting/AssetStudio.Scripting.csproj"),
        ("AssetStudio.ProjectStorage", "AssetStudio.ProjectStorage/AssetStudio.ProjectStorage.csproj"),
        ("AssetStudio.Modding", "AssetStudio.Modding/AssetStudio.Modding.csproj"),
        ("AssetStudio.UseCases", "AssetStudio.UseCases/AssetStudio.UseCases.csproj"),
        ("AssetStudio.Avalonia", "AssetStudio.Avalonia/AssetStudio.Avalonia.csproj"),
        ("AssetStudio.CLI", "AssetStudio.CLI/AssetStudio.CLI.csproj"),
        ("AssetStudio.Tests", "AssetStudio.Tests/AssetStudio.Tests.csproj"),
        ("AssetStudio.Fuzzing", "tools/AssetStudio.Fuzzing/AssetStudio.Fuzzing.csproj")
    };

    private static readonly string[] ExpectedProductionInternalsVisibleTo =
    {
        "AssetStudio->AssetStudio.Modding",
        "AssetStudio.Analysis->AssetStudio.Avalonia",
        "AssetStudio.Analysis->AssetStudio.CLI",
        "AssetStudio.Indexing->AssetStudio.Analysis",
        "AssetStudio.Indexing->AssetStudio.Avalonia",
        "AssetStudio.Indexing->AssetStudio.Modding",
        "AssetStudio.Indexing->AssetStudio.ProjectStorage",
        "AssetStudio.Modding->AssetStudio.Avalonia",
        "AssetStudio.Modding->AssetStudio.CLI",
        "AssetStudio.Models->AssetStudio.Avalonia",
        "AssetStudio.Models->AssetStudio.CLI",
        "AssetStudio.Models->AssetStudio.Modding",
        "AssetStudio.ProjectStorage->AssetStudio.Avalonia",
        "AssetStudioUtility->AssetStudio.Avalonia",
        "AssetStudioUtility->AssetStudio.CLI",
        "AssetStudioUtility->AssetStudio.Modding"
    };

    private static readonly Regex AssemblyInternalsVisibleToRegex = new(
        @"^\s*\[\s*assembly\s*:\s*(?:global::)?(?:System\.Runtime\.CompilerServices\.)?InternalsVisibleTo\s*\(",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex ForbiddenUiIncludeTokenRegex = new(
        @"(^|[\\/])(AssetStudio\.Avalonia|AssetStudio\.CLI|Avalonia|OpenTK|FFmpegVideoPlayer\.Avalonia)([\\/.]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [Fact]
    public void SolutionProjects_FormAcyclicDag_WithRequiredLayerBoundaries()
    {
        string repoRoot = LocateRepositoryRoot();
        var graph = LoadProjectGraph(repoRoot);

        Assert.Equal(AllGraphProjects.Length, graph.Count);

        // Kahn's topological sort detects any direct or transitive cycle across all 15 projects.
        var inDegree = graph.Keys.ToDictionary(static k => k, static _ => 0, StringComparer.Ordinal);
        var dependents = graph.Keys.ToDictionary(static k => k, static _ => new List<string>(), StringComparer.Ordinal);

        foreach (var (project, info) in graph)
        {
            foreach (string dependency in info.ProjectReferences)
            {
                Assert.True(
                    graph.ContainsKey(dependency),
                    $"Project '{project}' references unknown project '{dependency}'.");
                inDegree[project]++;
                dependents[dependency].Add(project);
            }
        }

        var queue = new Queue<string>(
            inDegree.Where(static kv => kv.Value == 0)
                .Select(static kv => kv.Key)
                .OrderBy(static k => k, StringComparer.Ordinal));

        int visitedCount = 0;
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            visitedCount++;

            foreach (string dependent in dependents[current])
            {
                inDegree[dependent]--;
                if (inDegree[dependent] == 0)
                {
                    queue.Enqueue(dependent);
                }
            }
        }

        Assert.Equal(graph.Count, visitedCount);

        AssertNoTransitiveDependency(graph, "AssetStudio.ProjectStorage", "AssetStudio.Scripting");
        AssertNoTransitiveDependency(graph, "AssetStudio.Modding", "AssetStudio.Scripting");
        AssertNoTransitiveDependency(graph, "AssetStudio.UseCases", "AssetStudio.Scripting");
        AssertNoTransitiveDependency(graph, "AssetStudio.Modding", "AssetStudio.Analysis");
        AssertNoTransitiveDependency(graph, "AssetStudio.Modding", "AssetStudio.ProjectStorage");
        AssertNoTransitiveDependency(graph, "AssetStudio.Fuzzing", "AssetStudio.Modding");
    }

    [Fact]
    public void DomainLibraries_HaveNoUiReferences_AndSdkHasNoDependencies()
    {
        string repoRoot = LocateRepositoryRoot();
        var graph = LoadProjectGraph(repoRoot);

        foreach (string library in DomainLibraryProjectNames)
        {
            ProjectMetadata info = graph[library];

            foreach (string projectRef in info.ProjectReferences)
            {
                Assert.False(
                    string.Equals(projectRef, "AssetStudio.Avalonia", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(projectRef, "AssetStudio.CLI", StringComparison.OrdinalIgnoreCase),
                    $"Domain library '{library}' must not reference host project '{projectRef}'.");
            }

            foreach (string packageRef in info.PackageReferences)
            {
                Assert.False(
                    IsForbiddenUiPackage(packageRef),
                    $"Domain library '{library}' must not reference UI package '{packageRef}'.");
            }

            foreach (string includedPath in info.IncludedItems)
            {
                Assert.False(
                    ForbiddenUiIncludeTokenRegex.IsMatch(includedPath),
                    $"Domain library '{library}' must not include UI or host item '{includedPath}'.");
            }
        }

        ProjectMetadata sdk = graph["AssetStudio.Sdk"];
        Assert.Empty(sdk.ProjectReferences);
        Assert.Empty(sdk.PackageReferences);
        Assert.Empty(sdk.InternalsVisibleTo);
        Assert.Empty(sdk.AssemblyReferences);

        Assembly sdkAssembly = typeof(IAssetStudioExtension).Assembly;
        foreach (AssemblyName refName in sdkAssembly.GetReferencedAssemblies())
        {
            string name = refName.Name ?? string.Empty;
            Assert.True(
                name.Equals("netstandard", StringComparison.Ordinal)
                || name.Equals("System.Runtime", StringComparison.Ordinal)
                || name.StartsWith("System.", StringComparison.Ordinal),
                $"AssetStudio.Sdk must only reference runtime/System assemblies, found '{name}'.");
        }
    }

    [Fact]
    public void InternalsVisibleTo_ExistsOnlyInProjectFilesOrAvaloniaAssemblyInfo_AndMatchesExpectedProductionSet()
    {
        string repoRoot = LocateRepositoryRoot();
        var graph = LoadProjectGraph(repoRoot);

        var sourceDirsToScan = MainProjectNames
            .Concat(new[] { "tools/AssetStudio.Fuzzing" })
            .ToArray();

        var attributeFiles = new List<string>();
        foreach (string relDir in sourceDirsToScan)
        {
            string fullDir = Path.Combine(repoRoot, relDir.Replace('/', Path.DirectorySeparatorChar));
            foreach (string csFile in Directory.EnumerateFiles(fullDir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildOutputPath(csFile))
                {
                    continue;
                }

                string content = File.ReadAllText(csFile);
                if (AssemblyInternalsVisibleToRegex.IsMatch(content))
                {
                    string normalizedRel = Path.GetRelativePath(repoRoot, csFile).Replace('\\', '/');
                    attributeFiles.Add(normalizedRel);
                }
            }
        }

        string singleAllowedFile = Assert.Single(attributeFiles);
        Assert.Equal("AssetStudio.Avalonia/AssemblyInfo.cs", singleAllowedFile);

        var productionIvts = new List<string>();
        foreach (string projectName in MainProjectNames)
        {
            foreach (string target in graph[projectName].InternalsVisibleTo)
            {
                if (!string.Equals(target, "AssetStudio.Tests", StringComparison.Ordinal))
                {
                    productionIvts.Add($"{projectName}->{target}");
                }
            }
        }

        productionIvts.Sort(StringComparer.Ordinal);
        Assert.Equal(ExpectedProductionInternalsVisibleTo, productionIvts.ToArray());

        Assert.Empty(graph["AssetStudio.Sdk"].InternalsVisibleTo);
        Assert.DoesNotContain(graph["AssetStudio.Scripting"].InternalsVisibleTo, static t => t != "AssetStudio.Tests");
        Assert.DoesNotContain(graph["AssetStudio.UseCases"].InternalsVisibleTo, static t => t != "AssetStudio.Tests");
    }

    [Fact]
    public void AssetStudioSdk_AllPublicTypesForwardIdenticallyFromAssetStudioUtility_AndCoreContractsExist()
    {
        Assembly sdkAssembly = typeof(IAssetStudioExtension).Assembly;
        Assembly utilityAssembly = typeof(PluginRuntimeManager).Assembly;

        Assert.Equal("AssetStudio.Sdk", sdkAssembly.GetName().Name);
        Assert.Equal("AssetStudioUtility", utilityAssembly.GetName().Name);

        Type[] publicTypes = sdkAssembly.GetExportedTypes();
        Assert.True(publicTypes.Length >= 51, $"Expected at least 51 public SDK types, found {publicTypes.Length}.");
        Assert.Contains(typeof(ExtensionAssetMetadataKeys), publicTypes);

        foreach (Type sdkType in publicTypes)
        {
            string? fullName = sdkType.FullName;
            Assert.False(string.IsNullOrWhiteSpace(fullName));

            Type? forwardedType = utilityAssembly.GetType(fullName!, throwOnError: false);
            Assert.NotNull(forwardedType);
            Assert.Same(sdkType, forwardedType);
        }

        Assert.True(typeof(IStreamTransformProvider).IsInterface && typeof(IStreamTransformProvider).IsPublic);
        Assert.True(typeof(IGameVariantAdapter).IsInterface && typeof(IGameVariantAdapter).IsPublic);
        Assert.True(typeof(IExternalMiddlewareModule).IsInterface && typeof(IExternalMiddlewareModule).IsPublic);
        Assert.True(typeof(IExportReportSummary).IsInterface && typeof(IExportReportSummary).IsPublic);
        Assert.True(typeof(IExportReportSummary).IsAssignableFrom(typeof(ExportReport)));
        Assert.True(typeof(IExtensionPluginContributions).IsInterface && typeof(IExtensionPluginContributions).IsPublic);
    }

    [Fact]
    public void PluginAssemblyLoadContext_SharesHostSdkIdentity_AcrossCollectibleContext()
    {
        Assert.Contains("AssetStudio.Sdk", PluginAssemblyLoadContext.SharedHostAssemblyNames);
        Assert.Contains("AssetStudio", PluginAssemblyLoadContext.SharedHostAssemblyNames);
        Assert.Contains("AssetStudioUtility", PluginAssemblyLoadContext.SharedHostAssemblyNames);

        string tempDir = CreateTempDirectory("sdk-alc-identity");
        try
        {
            string sdkLocation = typeof(IAssetStudioExtension).Assembly.Location;
            string copiedSdkPath = Path.Combine(tempDir, "AssetStudio.Sdk.dll");
            File.Copy(sdkLocation, copiedSdkPath, overwrite: true);

            string pluginDllPath = Path.Combine(tempDir, "SyntheticSdkIdentityPlugin.dll");
            EmitSyntheticExtensionPluginDll(pluginDllPath, "SyntheticSdkIdentityPlugin");

            LoadAndVerifySharedSdkIdentity(pluginDllPath);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SdkPathSecurity_MatchesSafePathValidator_ForUnsafeAndValidPaths()
    {
        string tempRoot = CreateTempDirectory("sdk-path-parity");
        try
        {
            ExtensionManifest writeManifest = CreateTestManifest("plugin.dll");

            (string Label, string Candidate, bool CheckDirectContainment)[] unsafePaths =
            {
                ("parent traversal slash", "../escape.bin", true),
                ("nested parent traversal", "sub/../../escape.bin", true),
                ("parent traversal backslash", @"..\escape.bin", OperatingSystem.IsWindows()),
                ("current directory segment", ".", true),
                ("parent directory segment", "..", true),
                ("posix rooted path", "/etc/passwd", true),
                ("backslash rooted path", @"\Windows\System32\cmd.exe", OperatingSystem.IsWindows()),
                ("drive rooted backslash", @"C:\temp\out.bin", OperatingSystem.IsWindows()),
                ("drive rooted slash", "C:/temp/out.bin", OperatingSystem.IsWindows()),
                ("unc backslash path", @"\\server\share\file.bin", OperatingSystem.IsWindows()),
                ("unc slash path", "//server/share/file.bin", true),
                ("extended win32 path", @"\\?\C:\temp\file.bin", OperatingSystem.IsWindows()),
                ("device namespace path", @"\\.\CON", OperatingSystem.IsWindows()),
                ("embedded nul character", "safe\0name.bin", true),
                ("embedded newline", "safe\nname.bin", true),
                ("embedded carriage return", "safe\rname.bin", true),
                ("embedded tab", "safe\tname.bin", true),
                ("embedded unit separator", "safe\x1fname.bin", true),
                ("reserved CON bare", "CON", false),
                ("reserved CON with ext", "con.txt", false),
                ("reserved PRN", "PRN", false),
                ("reserved AUX with ext", "AUX.json", false),
                ("reserved NUL", "NUL", false),
                ("reserved COM1", "COM1", false),
                ("reserved com9 with ext", "com9.dat", false),
                ("reserved LPT1", "LPT1", false),
                ("reserved lpt9 with ext", "lpt9.log", false),
                ("reserved superscript COM2", "sub/COM\u00B2.txt", false),
                ("reserved superscript LPT3", "sub/LPT\u00B3", false)
            };

            foreach (var (label, candidate, checkDirectContainment) in unsafePaths)
            {
                bool sdkWriteAllowed = ExtensionPackageVerifier.VerifyScopedWritePath(
                    writeManifest,
                    tempRoot,
                    candidate,
                    out _,
                    out ExtensionDiagnostic? writeDiagnostic);
                Assert.False(sdkWriteAllowed, $"SDK VerifyScopedWritePath must reject {label}: '{candidate}'.");
                Assert.NotNull(writeDiagnostic);
                Assert.Equal("EXT_PATH_TRAVERSAL_DENIED", writeDiagnostic!.Code);

                ExtensionPackageVerificationResult manifestResult = ExtensionPackageVerifier.VerifyManifest(
                    CreateTestManifest(candidate),
                    ExtensionApiVersion.CurrentApiVersion,
                    packageRootDirectory: null,
                    requireIntegrityCheck: false);
                Assert.False(manifestResult.IsValid, $"SDK VerifyManifest must reject {label}: '{candidate}'.");
                Assert.Contains(manifestResult.Diagnostics, static d => d.Code == "EXT_MANIFEST_ENTRY_ASSEMBLY");

                bool coreSafeAllowed = SafePathValidator.TryResolveSafeOutputPath(
                    tempRoot,
                    candidate,
                    out _,
                    out string? coreError);
                Assert.False(coreSafeAllowed, $"SafePathValidator.TryResolveSafeOutputPath must reject {label}: '{candidate}'.");
                Assert.False(string.IsNullOrWhiteSpace(coreError));

                if (checkDirectContainment)
                {
                    bool contained = SafePathValidator.TryValidateTargetWithinRoot(
                        tempRoot,
                        Path.Combine(tempRoot, candidate),
                        out string? containmentError);
                    Assert.False(contained, $"SafePathValidator.TryValidateTargetWithinRoot must reject {label}: '{candidate}'.");
                    Assert.False(string.IsNullOrWhiteSpace(containmentError));
                }
            }

            const string validRelative = "sub/output.json";
            Assert.True(ExtensionPackageVerifier.VerifyScopedWritePath(
                writeManifest,
                tempRoot,
                validRelative,
                out string sdkResolved,
                out ExtensionDiagnostic? okDiag));
            Assert.Null(okDiag);

            Assert.True(SafePathValidator.TryResolveSafeOutputPath(
                tempRoot,
                validRelative,
                out string coreResolved,
                out string? coreOkError));
            Assert.Null(coreOkError);
            Assert.Equal(coreResolved, sdkResolved);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void AssetItem_DisplayType_MatchesAssetListQuery_AcrossNormalFbxComponentAndUndefinedTypes()
    {
        ClassIDType[] testTypes =
        {
            ClassIDType.Texture2D,
            ClassIDType.Mesh,
            ClassIDType.Material,
            ClassIDType.GameObject,
            ClassIDType.PrefabInstance,
            ClassIDType.MonoBehaviour,
            ClassIDType.Transform,
            ClassIDType.MeshRenderer,
            ClassIDType.SkinnedMeshRenderer,
            ClassIDType.RectTransform,
            ClassIDType.Behaviour,
            (ClassIDType)99999
        };

        foreach (ClassIDType classId in testTypes)
        {
            var normalHandle = AssetHandle.CreateCanonical(
                AssetHandleOrigin.Empty,
                pathId: (int)classId + 100L,
                name: "normal_item",
                type: classId,
                container: "Assets/Data/item.asset");
            var normalItem = new AssetItem(normalHandle);

            Assert.False(normalItem.IsFbxSubAsset());
            Assert.Equal(AssetListQuery.GetCachedDisplayType(classId, isFbx: false), normalItem.DisplayType);
            Assert.Equal(
                AssetListQuery.FormatDisplayType(classId, AssetItem.GetCachedTypeString(classId), isFbx: false),
                normalItem.DisplayType);

            normalItem.Container = "Assets/Models/sample.FBX/submesh";
            Assert.True(normalItem.IsFbxSubAsset());
            Assert.Equal(AssetListQuery.GetCachedDisplayType(classId, isFbx: true), normalItem.DisplayType);
            Assert.Equal(
                AssetListQuery.FormatDisplayType(classId, AssetItem.GetCachedTypeString(classId), isFbx: true),
                normalItem.DisplayType);

            normalItem.TypeString = "CustomDisplayName";
            Assert.Equal(
                AssetListQuery.FormatDisplayType(classId, "CustomDisplayName", isFbx: true),
                normalItem.DisplayType);
        }
    }

    [Fact]
    public void ExportBuildIdentity_AndAppVersionInfo_ReturnIdenticalVersions()
    {
        ExportBuildIdentity avaloniaIdentity = ExportBuildIdentity.Resolve(typeof(AppVersionInfo).Assembly);
        ExportBuildIdentity utilityIdentity = ExportBuildIdentity.Resolve(typeof(ExportBuildIdentity).Assembly);

        Assert.Equal(ExportBuildIdentity.FallbackVersion, AppVersionInfo.FallbackVersion);
        Assert.Equal(avaloniaIdentity.Version, AppVersionInfo.Version);
        Assert.Equal(utilityIdentity.Version, AppVersionInfo.Version);
        Assert.Equal(avaloniaIdentity.DisplayVersion, AppVersionInfo.FullBuildVersion);
        Assert.Equal(avaloniaIdentity.Version, AppVersionInfo.DisplayVersion);
        Assert.Equal($"v{avaloniaIdentity.Version}", AppVersionInfo.PrefixedDisplayVersion);

        Assert.Equal(
            ExportBuildIdentity.ResolveVersion("v1.2.3-rc1+deadbeef", new Version(1, 2, 3, 0)),
            AppVersionInfo.ResolveVersion("v1.2.3-rc1+deadbeef", new Version(1, 2, 3, 0)));
        Assert.Equal(
            ExportBuildIdentity.ResolveVersion(null, new Version(2, 3, 4, 5)),
            AppVersionInfo.ResolveVersion(null, new Version(2, 3, 4, 5)));
        Assert.Equal(
            ExportBuildIdentity.FormatInformationalVersion("V0.26.1+abcdef0"),
            AppVersionInfo.FormatInformationalVersion("V0.26.1+abcdef0"));
        Assert.Equal(
            ExportBuildIdentity.FormatAssemblyVersion(new Version(3, 4, 5, 6)),
            AppVersionInfo.FormatAssemblyVersion(new Version(3, 4, 5, 6)));
    }

    [Fact]
    public void SdkExtensionAssetDescriptorBuilder_PopulatesMetadataKeysAndNormalizedFormats()
    {
        SerializedFile littleEndianFile = CreateSyntheticSerializedFile();
        List<ExtensionAssetDescriptor> littleDescriptors = SdkExtensionAssetDescriptorBuilder.BuildCandidateDescriptors(
            assetUniqueId: "TextAsset#42",
            displayName: "sample.TXT",
            assetKind: "TextAsset",
            classId: ClassIDType.TextAsset,
            pathId: 42,
            containerPath: "bundle/item.BIN",
            sourceFileName: "level0",
            serializedFile: littleEndianFile,
            payloadLength: 256,
            explicitFormatId: " .MYFMT ",
            fileExtension: ".DAT",
            externalSourcePath: "dir/file.EXT");

        string[] expectedFormats =
        {
            "myfmt",
            "dat",
            "ext",
            "bin",
            "txt",
            "textasset",
            "text",
            "binary",
            MetadataSummaryAnalyzerExtension.FormatIdGeneric
        };

        Assert.Equal(expectedFormats, littleDescriptors.Select(static d => d.FormatId).ToArray());

        foreach (ExtensionAssetDescriptor descriptor in littleDescriptors)
        {
            Assert.NotNull(descriptor.Metadata);
            Assert.Equal("2022.3.20f1", descriptor.Metadata![ExtensionAssetMetadataKeys.UnityVersion]);
            Assert.Equal(
                ((int)littleEndianFile.header.m_Version).ToString(CultureInfo.InvariantCulture),
                descriptor.Metadata[ExtensionAssetMetadataKeys.SerializedFormatVersion]);
            Assert.Equal("LittleEndian", descriptor.Metadata[ExtensionAssetMetadataKeys.Endianness]);
            Assert.Equal(256L, descriptor.ByteLength);
        }

        SerializedFile bigEndianFile = CreateSyntheticSerializedFile();
        bigEndianFile.header.m_Endianess = 1;
        List<ExtensionAssetDescriptor> bigDescriptors = SdkExtensionAssetDescriptorBuilder.BuildCandidateDescriptors(
            assetUniqueId: null,
            displayName: null,
            assetKind: null,
            classId: ClassIDType.TextAsset,
            pathId: 7,
            containerPath: null,
            sourceFileName: null,
            serializedFile: bigEndianFile,
            payloadLength: 64);

        Assert.NotEmpty(bigDescriptors);
        Assert.Equal("BigEndian", bigDescriptors[0].Metadata![ExtensionAssetMetadataKeys.Endianness]);
    }

    [Fact]
    public void DiagnosticReportUseCases_BuildReportFromLogFile_HonorsCustomAndDefaultCrashLogHeader()
    {
        string tempDir = CreateTempDirectory("diagnostic-crash-header");
        try
        {
            string defaultLogPath = Path.Combine(tempDir, "default-crash.log");
            File.WriteAllLines(
                defaultLogPath,
                new[]
                {
                    DiagnosticReportUseCases.DefaultCrashLogHeader,
                    "Created at: 2026-01-02T03:04:05Z",
                    "HostCrashSource",
                    "Unhandled default failure",
                    "================"
                },
                Encoding.UTF8);

            var nullHeaderReport = DiagnosticReportUseCases.BuildReportFromLogFile(
                defaultLogPath,
                appVersion: "1.0.0",
                sanitization: null,
                maxHeadEntries: 10,
                maxTailEntries: 10,
                crashLogHeader: null);
            var nullHeaderEntry = Assert.Single(nullHeaderReport.ErrorEntries);
            Assert.Equal("HostCrashSource", nullHeaderEntry.Source);
            Assert.Equal("Unhandled default failure", nullHeaderEntry.Message);
            Assert.Equal("Error", nullHeaderEntry.Severity);
            Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), nullHeaderEntry.TimestampUtc);

            var whitespaceHeaderReport = DiagnosticReportUseCases.BuildReportFromLogFile(
                defaultLogPath,
                appVersion: "1.0.0",
                sanitization: null,
                maxHeadEntries: 10,
                maxTailEntries: 10,
                crashLogHeader: "   ");
            var whitespaceHeaderEntry = Assert.Single(whitespaceHeaderReport.ErrorEntries);
            Assert.Equal("HostCrashSource", whitespaceHeaderEntry.Source);
            Assert.Equal("Unhandled default failure", whitespaceHeaderEntry.Message);

            const string customHeader = "Custom Host Crash Report";
            string customLogPath = Path.Combine(tempDir, "custom-crash.log");
            File.WriteAllLines(
                customLogPath,
                new[]
                {
                    customHeader,
                    "Created at: 2026-01-02T04:05:06Z",
                    "CustomCrashSource",
                    "Unhandled custom failure",
                    "================"
                },
                Encoding.UTF8);

            var customHeaderReport = DiagnosticReportUseCases.BuildReportFromLogFile(
                customLogPath,
                appVersion: "1.0.0",
                sanitization: null,
                maxHeadEntries: 10,
                maxTailEntries: 10,
                crashLogHeader: customHeader);
            var customHeaderEntry = Assert.Single(customHeaderReport.ErrorEntries);
            Assert.Equal("CustomCrashSource", customHeaderEntry.Source);
            Assert.Equal("Unhandled custom failure", customHeaderEntry.Message);
            Assert.Equal(new DateTimeOffset(2026, 1, 2, 4, 5, 6, TimeSpan.Zero), customHeaderEntry.TimestampUtc);

            var mismatchHeaderReport = DiagnosticReportUseCases.BuildReportFromLogFile(
                customLogPath,
                appVersion: "1.0.0",
                sanitization: null,
                maxHeadEntries: 10,
                maxTailEntries: 10,
                crashLogHeader: null);
            Assert.DoesNotContain(
                mismatchHeaderReport.ErrorEntries,
                static e => string.Equals(e.Source, "CustomCrashSource", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void OperationDiagnosticRecord_RoundTripsAssetDiagnostic_AndFallsBackForUnknownEnums()
    {
        var original = new AssetDiagnostic(
            Code: AssetDiagnosticCode.DecodeFailed,
            Stage: AssetOperationStage.Decoding,
            Severity: AssetDiagnosticSeverity.Error,
            Message: "Failed to decode payload",
            FilePath: "assets/test.assets",
            ObjectPathId: 1234567890123L,
            AssetType: ClassIDType.Texture2D);

        OperationDiagnosticRecord record = OperationDiagnosticRecord.FromAssetDiagnostic(original);
        AssetDiagnostic roundTripped = record.ToAssetDiagnostic();

        Assert.Equal(original.Code, roundTripped.Code);
        Assert.Equal(original.Stage, roundTripped.Stage);
        Assert.Equal(original.Severity, roundTripped.Severity);
        Assert.Equal(original.Message, roundTripped.Message);
        Assert.Equal(original.FilePath, roundTripped.FilePath);
        Assert.Equal(original.ObjectPathId, roundTripped.ObjectPathId);
        Assert.Equal(original.AssetType, roundTripped.AssetType);

        var minimal = new AssetDiagnostic(
            Code: AssetDiagnosticCode.ReadTruncated,
            Stage: AssetOperationStage.Read,
            Severity: AssetDiagnosticSeverity.Info,
            Message: "Truncated stream");
        AssetDiagnostic minimalRoundTripped = OperationDiagnosticRecord.FromAssetDiagnostic(minimal).ToAssetDiagnostic();
        Assert.Null(minimalRoundTripped.FilePath);
        Assert.Null(minimalRoundTripped.ObjectPathId);
        Assert.Null(minimalRoundTripped.AssetType);

        var unknownRecord = new OperationDiagnosticRecord(
            Code: "UNKNOWN",
            Stage: "NotAStage",
            Severity: "NotASeverity",
            Message: "Fallback check",
            AssetType: "NotAClassId");
        AssetDiagnostic fallback = unknownRecord.ToAssetDiagnostic();
        Assert.Equal(AssetOperationStage.Read, fallback.Stage);
        Assert.Equal(AssetDiagnosticSeverity.Warning, fallback.Severity);
        Assert.Null(fallback.AssetType);
    }

    [Fact]
    public void SceneExportReportPayload_ImplementsIExportReportSummary_AndMatchesExportReportJsonKeyOrder()
    {
        Type? payloadType = typeof(CliSceneExport).GetNestedType("SceneExportReportPayload", BindingFlags.NonPublic);
        Assert.NotNull(payloadType);
        Assert.True(typeof(IExportReportSummary).IsAssignableFrom(payloadType));

        PropertyInfo[] summaryProperties = typeof(IExportReportSummary).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(19, summaryProperties.Length);

        var report = new ExportReport
        {
            SchemaVersion = 1,
            Operation = "export-scene",
            Status = ExportOutcomeStatus.Partial,
            ExporterVersion = "0.26.0",
            CommitHash = "abc1234",
            BuildChannel = "dev",
            TimestampUtc = "2026-01-02T03:04:05.0000000Z",
            ElapsedMs = 42,
            InputPath = "input/scene.assets",
            OutputDirectory = "output/scene",
            DryRun = false,
            Options = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["mode"] = "unity-project" },
            ExportedCount = 10,
            SkippedCount = 2,
            PartialCount = 1,
            FailedCount = 0,
            CancelledCount = 0,
            MissingDependencies = new List<string> { "sharedassets1.assets" },
            Diagnostics = new List<ExportDiagnostic>
            {
                new()
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "MissingSceneDependency",
                    Message = "Missing dependency"
                }
            }
        };

        object payload = Activator.CreateInstance(payloadType!, report)!;

        string reportJson = JsonSerializer.Serialize(report, ExportReport.JsonOptions);
        string payloadJson = JsonSerializer.Serialize(payload, payloadType!, ExportReport.JsonOptions);

        using JsonDocument reportDoc = JsonDocument.Parse(reportJson);
        using JsonDocument payloadDoc = JsonDocument.Parse(payloadJson);

        JsonProperty[] reportProps = reportDoc.RootElement.EnumerateObject().ToArray();
        JsonProperty[] payloadProps = payloadDoc.RootElement.EnumerateObject().ToArray();

        Assert.Equal(19, reportProps.Length);
        Assert.True(payloadProps.Length >= 19);

        string[] reportKeys = reportProps.Select(static p => p.Name).ToArray();
        string[] payloadSharedKeys = payloadProps.Take(19).Select(static p => p.Name).ToArray();
        Assert.Equal(reportKeys, payloadSharedKeys);

        for (int i = 0; i < 19; i++)
        {
            Assert.Equal(reportProps[i].Value.GetRawText(), payloadProps[i].Value.GetRawText());
        }
    }

    private sealed record ProjectMetadata(
        string Name,
        List<string> ProjectReferences,
        List<string> PackageReferences,
        List<string> IncludedItems,
        List<string> InternalsVisibleTo,
        List<string> AssemblyReferences);

    private static Dictionary<string, ProjectMetadata> LoadProjectGraph(string repoRoot)
    {
        var result = new Dictionary<string, ProjectMetadata>(StringComparer.Ordinal);
        foreach (var (name, relativePath) in AllGraphProjects)
        {
            string fullPath = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Expected project file not found: '{relativePath}'.");

            XDocument doc = XDocument.Load(fullPath);

            var projectRefs = doc.Descendants("ProjectReference")
                .Select(static e => (string?)e.Attribute("Include"))
                .Where(static inc => !string.IsNullOrWhiteSpace(inc))
                .Select(static inc => Path.GetFileNameWithoutExtension(inc!.Replace('\\', '/')))
                .ToList();

            var packageRefs = doc.Descendants("PackageReference")
                .Select(static e => (string?)e.Attribute("Include"))
                .Where(static inc => !string.IsNullOrWhiteSpace(inc))
                .Select(static inc => inc!)
                .ToList();

            var includedItems = doc.Descendants()
                .Where(static e => e.Name.LocalName is "Compile" or "None" or "Content")
                .Select(static e => (string?)e.Attribute("Include"))
                .Where(static inc => !string.IsNullOrWhiteSpace(inc))
                .Select(static inc => inc!)
                .ToList();

            var ivts = doc.Descendants("InternalsVisibleTo")
                .Select(static e => (string?)e.Attribute("Include"))
                .Where(static inc => !string.IsNullOrWhiteSpace(inc))
                .Select(static inc => inc!)
                .ToList();

            var assemblyRefs = doc.Descendants("Reference")
                .Select(static e => (string?)e.Attribute("Include"))
                .Where(static inc => !string.IsNullOrWhiteSpace(inc))
                .Select(static inc => inc!)
                .ToList();

            result[name] = new ProjectMetadata(name, projectRefs, packageRefs, includedItems, ivts, assemblyRefs);
        }

        return result;
    }

    private static void AssertNoTransitiveDependency(
        IReadOnlyDictionary<string, ProjectMetadata> graph,
        string sourceProject,
        string forbiddenDependency)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(sourceProject);

        while (pending.Count > 0)
        {
            string current = pending.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            foreach (string dep in graph[current].ProjectReferences)
            {
                Assert.NotEqual(forbiddenDependency, dep);
                pending.Push(dep);
            }
        }
    }

    private static bool IsForbiddenUiPackage(string packageName)
    {
        return packageName.Equals("Avalonia", StringComparison.OrdinalIgnoreCase)
            || packageName.StartsWith("Avalonia.", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("OpenTK", StringComparison.OrdinalIgnoreCase)
            || packageName.StartsWith("OpenTK.", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("FFmpegVideoPlayer.Avalonia", StringComparison.OrdinalIgnoreCase)
            || packageName.StartsWith("FFmpegVideoPlayer.Avalonia.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBuildOutputPath(string path)
    {
        string normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LoadAndVerifySharedSdkIdentity(string pluginDllPath)
    {
        var alc = new PluginAssemblyLoadContext(pluginDllPath, "SyntheticSdkIdentityContext");
        try
        {
            Assert.True(alc.IsCollectible);

            using var stream = new MemoryStream(File.ReadAllBytes(pluginDllPath), writable: false);
            Assembly pluginAssembly = alc.LoadFromStream(stream);
            Type pluginType = pluginAssembly.GetType("SyntheticSdkPlugin.SampleExtension", throwOnError: true)!;

            Type? resolvedInterface = pluginType.GetInterface(typeof(IAssetStudioExtension).FullName!);
            Assert.NotNull(resolvedInterface);
            Assert.Same(typeof(IAssetStudioExtension), resolvedInterface);
            Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(resolvedInterface!.Assembly));
            Assert.True(typeof(IAssetStudioExtension).IsAssignableFrom(pluginType));

            Assembly loadedSdk = alc.LoadFromAssemblyName(new AssemblyName("AssetStudio.Sdk"));
            Assert.Same(typeof(IAssetStudioExtension).Assembly, loadedSdk);
            Assert.DoesNotContain(
                alc.Assemblies,
                static asm => string.Equals(asm.GetName().Name, "AssetStudio.Sdk", StringComparison.OrdinalIgnoreCase));

            object? instance = Activator.CreateInstance(pluginType);
            IAssetStudioExtension extension = Assert.IsAssignableFrom<IAssetStudioExtension>(instance);
            Assert.Equal("synthetic.sdk.identity", extension.Id);
            extension.Dispose();
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void EmitSyntheticExtensionPluginDll(string dllPath, string assemblyName)
    {
        string sdkLocation = typeof(IAssetStudioExtension).Assembly.Location;
        using AssemblyDefinition sdkAsm = AssemblyDefinition.ReadAssembly(sdkLocation);
        TypeDefinition ifaceDef = sdkAsm.MainModule.GetType("AssetStudio.Extensions.IAssetStudioExtension")
            ?? throw new InvalidOperationException("Unable to locate IAssetStudioExtension metadata.");

        using var pluginAsm = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(assemblyName, new Version(1, 0, 0, 0)),
            assemblyName + ".dll",
            ModuleKind.Dll);

        ModuleDefinition module = pluginAsm.MainModule;
        TypeReference objectRef = module.TypeSystem.Object;
        TypeReference voidRef = module.TypeSystem.Void;
        TypeReference ifaceRef = module.ImportReference(ifaceDef);
        TypeReference disposableRef = module.ImportReference(typeof(IDisposable));
        var objectCtor = new MethodReference(".ctor", voidRef, objectRef) { HasThis = true };

        var pluginType = new TypeDefinition(
            "SyntheticSdkPlugin",
            "SampleExtension",
            CecilTypeAttributes.Public | CecilTypeAttributes.Class | CecilTypeAttributes.Sealed,
            objectRef);
        pluginType.Interfaces.Add(new InterfaceImplementation(ifaceRef));
        pluginType.Interfaces.Add(new InterfaceImplementation(disposableRef));
        module.Types.Add(pluginType);

        var ctor = new MethodDefinition(
            ".ctor",
            CecilMethodAttributes.Public
            | CecilMethodAttributes.HideBySig
            | CecilMethodAttributes.SpecialName
            | CecilMethodAttributes.RTSpecialName,
            voidRef);
        ILProcessor ctorIl = ctor.Body.GetILProcessor();
        ctorIl.Append(ctorIl.Create(OpCodes.Ldarg_0));
        ctorIl.Append(ctorIl.Create(OpCodes.Call, objectCtor));
        ctorIl.Append(ctorIl.Create(OpCodes.Ret));
        pluginType.Methods.Add(ctor);

        const CecilMethodAttributes ifaceMethodAttrs =
            CecilMethodAttributes.Public
            | CecilMethodAttributes.Virtual
            | CecilMethodAttributes.Final
            | CecilMethodAttributes.HideBySig
            | CecilMethodAttributes.NewSlot;

        foreach (MethodDefinition ifaceMethod in ifaceDef.Methods)
        {
            TypeReference returnType = module.ImportReference(ifaceMethod.ReturnType);
            CecilMethodAttributes attrs = ifaceMethod.IsSpecialName
                ? ifaceMethodAttrs | CecilMethodAttributes.SpecialName
                : ifaceMethodAttrs;
            var method = new MethodDefinition(ifaceMethod.Name, attrs, returnType);

            foreach (ParameterDefinition param in ifaceMethod.Parameters)
            {
                method.Parameters.Add(new ParameterDefinition(
                    param.Name,
                    param.Attributes,
                    module.ImportReference(param.ParameterType)));
            }

            ILProcessor il = method.Body.GetILProcessor();
            switch (ifaceMethod.Name)
            {
                case "get_Id":
                    il.Append(il.Create(OpCodes.Ldstr, "synthetic.sdk.identity"));
                    il.Append(il.Create(OpCodes.Ret));
                    pluginType.Properties.Add(new PropertyDefinition("Id", CecilPropertyAttributes.None, returnType) { GetMethod = method });
                    break;
                case "get_Name":
                    il.Append(il.Create(OpCodes.Ldstr, "Synthetic SDK Identity"));
                    il.Append(il.Create(OpCodes.Ret));
                    pluginType.Properties.Add(new PropertyDefinition("Name", CecilPropertyAttributes.None, returnType) { GetMethod = method });
                    break;
                case "get_Version":
                    EmitDefaultValueReturn(method, returnType, il);
                    pluginType.Properties.Add(new PropertyDefinition("Version", CecilPropertyAttributes.None, returnType) { GetMethod = method });
                    break;
                case "get_TargetApiVersion":
                    EmitDefaultValueReturn(method, returnType, il);
                    pluginType.Properties.Add(new PropertyDefinition("TargetApiVersion", CecilPropertyAttributes.None, returnType) { GetMethod = method });
                    break;
                case "get_Capabilities":
                    il.Append(il.Create(OpCodes.Ldnull));
                    il.Append(il.Create(OpCodes.Ret));
                    pluginType.Properties.Add(new PropertyDefinition("Capabilities", CecilPropertyAttributes.None, returnType) { GetMethod = method });
                    break;
                case "InitializeAsync":
                    EmitDefaultValueReturn(method, returnType, il);
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected interface method '{ifaceMethod.Name}' on IAssetStudioExtension.");
            }

            pluginType.Methods.Add(method);
        }

        var disposeMethod = new MethodDefinition("Dispose", ifaceMethodAttrs, voidRef);
        ILProcessor disposeIl = disposeMethod.Body.GetILProcessor();
        disposeIl.Append(disposeIl.Create(OpCodes.Ret));
        pluginType.Methods.Add(disposeMethod);

        pluginAsm.Write(dllPath);
    }

    private static void EmitDefaultValueReturn(MethodDefinition method, TypeReference returnType, ILProcessor il)
    {
        var local = new VariableDefinition(returnType);
        method.Body.InitLocals = true;
        method.Body.Variables.Add(local);
        il.Append(il.Create(OpCodes.Ldloca, local));
        il.Append(il.Create(OpCodes.Initobj, returnType));
        il.Append(il.Create(OpCodes.Ldloc, local));
        il.Append(il.Create(OpCodes.Ret));
    }

    private static ExtensionManifest CreateTestManifest(string entryAssembly)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = "test.path.security",
            Name = "Path Security Test",
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            EntryAssembly = entryAssembly,
            EntryType = "Test.Entry",
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
            Publisher = "Test Publisher",
            LicenseSpdx = "MIT",
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetExporter,
                    FormatIds = new[] { "test-fmt" },
                    SupportedExtensions = new[] { ".tst" },
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.WriteOutputFiles) }
        };
    }

    private static SerializedFile CreateSyntheticSerializedFile()
    {
        byte[] bytes = SyntheticSerializedFile.BuildTextAssets(
            new[] { (PathId: 42L, Name: "sample", Script: "hello") },
            out _);
        var stream = new MemoryStream(bytes, writable: false);
        var reader = new FileReader("level0", stream);
        return new SerializedFile(reader, new AssetsManager());
    }

    private static string CreateTempDirectory(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"assetstudio-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }
}
