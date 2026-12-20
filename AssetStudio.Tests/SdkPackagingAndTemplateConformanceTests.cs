#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SdkPackagingAndTemplateConformanceTests
{
    private static readonly Regex ForbiddenNarrativeRegex = new(
        @"\b(?:Phase|Fase|Wave|Bloco)\s*\d+\b|\b(?:PERF|BUNDLE|SDK|PLUG|GPU|UI|ARCH|SEC|MOD)-\d{2,}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ForbiddenLocalPathRegex = new(
        @"(?:[A-Za-z]:\\Users\\|[EFH]:\\|SteamLibrary)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [Fact]
    public void SdkNuGetPackage_PacksDeterministicallyWithXmlDocsReadmeAndMetadata()
    {
        using var sandbox = new TempSandbox("SdkPack");
        string repoRoot = LocateRepositoryRoot();
        string expectedVersion = ResolveExpectedReleaseVersion(repoRoot);
        string sdkProject = Path.Combine(repoRoot, "AssetStudio.Sdk", "AssetStudio.Sdk.csproj");
        string nupkgDir = Path.Combine(sandbox.RootPath, "nupkgs");
        string artifactsDir = Path.Combine(sandbox.RootPath, "artifacts");
        Directory.CreateDirectory(nupkgDir);

        CommandOutcome pack = RunDotNet(
            repoRoot,
            "pack",
            sdkProject,
            "-c", "Release",
            "-o", nupkgDir,
            "--disable-build-servers",
            "-p:TreatWarningsAsErrors=true",
            "-p:RestoreLockedMode=true",
            "-p:UseArtifactsOutput=true",
            $"-p:ArtifactsPath={artifactsDir}");

        Assert.True(pack.ExitCode == 0, $"dotnet pack AssetStudio.Sdk failed ({pack.ExitCode}):\n{pack.StdOut}\n{pack.StdErr}");

        string expectedNupkgPath = Path.Combine(nupkgDir, $"AssetStudio.Sdk.{expectedVersion}.nupkg");
        Assert.True(File.Exists(expectedNupkgPath), $"Expected package '{expectedNupkgPath}'. Found: {string.Join(", ", Directory.GetFiles(nupkgDir))}");
        Assert.DoesNotContain("0.17.1", Path.GetFileName(expectedNupkgPath), StringComparison.Ordinal);

        using var archive = ZipFile.OpenRead(expectedNupkgPath);

        ZipArchiveEntry? dllEntry = archive.GetEntry("lib/net11.0/AssetStudio.Sdk.dll");
        ZipArchiveEntry? xmlEntry = archive.GetEntry("lib/net11.0/AssetStudio.Sdk.xml");
        ZipArchiveEntry? readmeEntry = archive.GetEntry("README.md");
        ZipArchiveEntry? nuspecEntry = archive.GetEntry("AssetStudio.Sdk.nuspec");

        Assert.NotNull(dllEntry);
        Assert.True(dllEntry!.Length > 0);

        Assert.NotNull(xmlEntry);
        Assert.True(xmlEntry!.Length > 0);
        using (Stream xmlStream = xmlEntry.Open())
        {
            XDocument xmlDoc = XDocument.Load(xmlStream);
            HashSet<string> memberNames = xmlDoc
                .Descendants("member")
                .Select(m => (string?)m.Attribute("name") ?? string.Empty)
                .ToHashSet(StringComparer.Ordinal);

            Assert.Contains("T:AssetStudio.Extensions.IAssetStudioExtension", memberNames);
            Assert.Contains("T:AssetStudio.Extensions.IExtensionAnalyzer", memberNames);
            Assert.Contains("T:AssetStudio.Extensions.IExtensionAssetExporter", memberNames);
            Assert.Contains("T:AssetStudio.Extensions.IExtensionContainerReader", memberNames);
            Assert.Contains("T:AssetStudio.Extensions.ExtensionApiVersion", memberNames);
            Assert.Contains("T:AssetStudio.Extensions.ExtensionManifest", memberNames);
            Assert.Contains("T:AssetStudio.Extensions.ExtensionPackageVerifier", memberNames);
            Assert.Contains("T:AssetStudio.Extensions.OwnedBufferLease", memberNames);
            Assert.Contains("T:AssetStudio.Extensions.OwnedStreamLease", memberNames);
        }

        Assert.NotNull(readmeEntry);
        using (var sr = new StreamReader(readmeEntry!.Open(), Encoding.UTF8))
        {
            string packedReadme = sr.ReadToEnd();
            string sourceReadme = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Sdk", "README.md"), Encoding.UTF8);
            Assert.Equal(NormalizeLineEndings(sourceReadme), NormalizeLineEndings(packedReadme));
        }

        Assert.NotNull(nuspecEntry);
        using (Stream nuspecStream = nuspecEntry!.Open())
        {
            XDocument nuspecDoc = XDocument.Load(nuspecStream);
            XNamespace ns = nuspecDoc.Root!.Name.Namespace;
            XElement metadata = nuspecDoc.Root.Element(ns + "metadata")!;

            Assert.Equal("AssetStudio.Sdk", metadata.Element(ns + "id")?.Value);
            Assert.Equal(expectedVersion, metadata.Element(ns + "version")?.Value);
            Assert.Equal("MIT", metadata.Element(ns + "license")?.Value);
            Assert.Equal("expression", metadata.Element(ns + "license")?.Attribute("type")?.Value);
            Assert.Equal("README.md", metadata.Element(ns + "readme")?.Value);
            Assert.False(string.IsNullOrWhiteSpace(metadata.Element(ns + "description")?.Value));

            string tags = metadata.Element(ns + "tags")?.Value ?? string.Empty;
            Assert.Contains("unity", tags, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("assetstudio", tags, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("sdk", tags, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("plugins", tags, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("extensions", tags, StringComparison.OrdinalIgnoreCase);

            XElement? repository = metadata.Element(ns + "repository");
            Assert.NotNull(repository);
            Assert.Equal("git", repository!.Attribute("type")?.Value);
            Assert.Equal("https://github.com/GustavoMartins123/AssetStudio", repository.Attribute("url")?.Value);

            XElement? depGroup = metadata.Element(ns + "dependencies")?.Element(ns + "group");
            Assert.NotNull(depGroup);
            Assert.Equal("net11.0", depGroup!.Attribute("targetFramework")?.Value);
            Assert.Empty(depGroup.Elements(ns + "dependency"));
        }
    }

    [Fact]
    public void ExtensionTemplates_HaveValidTemplateConfigAndPackCleanly()
    {
        using var sandbox = new TempSandbox("TemplateConfig");
        string repoRoot = LocateRepositoryRoot();
        string templatesRoot = Path.Combine(repoRoot, "templates", "AssetStudio.Extension.Templates");
        string expectedVersion = ResolveExpectedReleaseVersion(repoRoot);

        string[] templateConfigs =
        {
            Path.Combine(templatesRoot, "analyzer", ".template.config", "template.json"),
            Path.Combine(templatesRoot, "exporter", ".template.config", "template.json")
        };

        var seenIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenShortNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string configPath in templateConfigs)
        {
            Assert.True(File.Exists(configPath), $"Missing template.json at '{configPath}'.");
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8));
            JsonElement root = doc.RootElement;

            string identity = root.GetProperty("identity").GetString() ?? string.Empty;
            string shortName = root.GetProperty("shortName").GetString() ?? string.Empty;
            string name = root.GetProperty("name").GetString() ?? string.Empty;
            string sourceName = root.GetProperty("sourceName").GetString() ?? string.Empty;

            Assert.False(string.IsNullOrWhiteSpace(identity));
            Assert.False(string.IsNullOrWhiteSpace(shortName));
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.False(string.IsNullOrWhiteSpace(sourceName));
            Assert.True(seenIdentities.Add(identity), $"Duplicate template identity '{identity}'.");
            Assert.True(seenShortNames.Add(shortName), $"Duplicate template shortName '{shortName}'.");

            JsonElement tags = root.GetProperty("tags");
            Assert.Equal("C#", tags.GetProperty("language").GetString());
            Assert.Equal("project", tags.GetProperty("type").GetString());

            JsonElement symbols = root.GetProperty("symbols");
            foreach (string requiredSymbol in new[] { "PluginId", "Publisher", "SdkVersion", "IsolationMode" })
            {
                Assert.True(symbols.TryGetProperty(requiredSymbol, out JsonElement sym), $"Missing symbol '{requiredSymbol}' in '{configPath}'.");
                Assert.Equal("parameter", sym.GetProperty("type").GetString());
                Assert.False(string.IsNullOrWhiteSpace(sym.GetProperty("defaultValue").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(sym.GetProperty("replaces").GetString()));
            }

            JsonElement isolationChoices = symbols.GetProperty("IsolationMode").GetProperty("choices");
            string[] choiceValues = isolationChoices.EnumerateArray().Select(c => c.GetProperty("choice").GetString() ?? string.Empty).ToArray();
            Assert.Contains(nameof(ExtensionIsolationMode.IsolatedOutOfProcess), choiceValues);
            Assert.Contains(nameof(ExtensionIsolationMode.TrustedInProcess), choiceValues);
        }

        Assert.Contains("assetstudio-analyzer", seenShortNames);
        Assert.Contains("assetstudio-exporter", seenShortNames);

        // Verify template pack builds cleanly and contains both template trees plus nuspec metadata.
        string templatesCsproj = Path.Combine(templatesRoot, "AssetStudio.Extension.Templates.csproj");
        string nupkgDir = Path.Combine(sandbox.RootPath, "nupkgs");
        string artifactsDir = Path.Combine(sandbox.RootPath, "artifacts");
        Directory.CreateDirectory(nupkgDir);

        CommandOutcome pack = RunDotNet(
            repoRoot,
            "pack",
            templatesCsproj,
            "-c", "Release",
            "-o", nupkgDir,
            "--disable-build-servers",
            "-p:TreatWarningsAsErrors=true",
            "-p:UseArtifactsOutput=true",
            $"-p:ArtifactsPath={artifactsDir}");
        Assert.True(pack.ExitCode == 0, $"dotnet pack templates failed ({pack.ExitCode}):\n{pack.StdOut}\n{pack.StdErr}");

        string templateNupkg = Path.Combine(nupkgDir, $"AssetStudio.Extension.Templates.{expectedVersion}.nupkg");
        Assert.True(File.Exists(templateNupkg), $"Expected template package '{templateNupkg}'.");

        using var archive = ZipFile.OpenRead(templateNupkg);
        Assert.NotNull(archive.GetEntry("content/analyzer/.template.config/template.json"));
        Assert.NotNull(archive.GetEntry("content/analyzer/SampleAnalyzerExtension.cs"));
        Assert.NotNull(archive.GetEntry("content/analyzer/extension.json"));
        Assert.NotNull(archive.GetEntry("content/exporter/.template.config/template.json"));
        Assert.NotNull(archive.GetEntry("content/exporter/SampleExporterExtension.cs"));
        Assert.NotNull(archive.GetEntry("content/exporter/extension.json"));
        Assert.NotNull(archive.GetEntry("README.md"));

        ZipArchiveEntry? nuspecEntry = archive.GetEntry("AssetStudio.Extension.Templates.nuspec");
        Assert.NotNull(nuspecEntry);
        using Stream nuspecStream = nuspecEntry!.Open();
        XDocument nuspecDoc = XDocument.Load(nuspecStream);
        XNamespace ns = nuspecDoc.Root!.Name.Namespace;
        XElement metadata = nuspecDoc.Root.Element(ns + "metadata")!;
        Assert.Equal("AssetStudio.Extension.Templates", metadata.Element(ns + "id")?.Value);
        Assert.Equal(expectedVersion, metadata.Element(ns + "version")?.Value);
        Assert.Equal("MIT", metadata.Element(ns + "license")?.Value);
        Assert.Contains(
            metadata.Descendants(ns + "packageType"),
            el => string.Equals(el.Attribute("name")?.Value, "Template", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExtensionTemplates_InstantiateBuildStampVerifyAndExecuteOutOfProcessEndToEnd_WithBenchmarks()
    {
        using var sandbox = new TempSandbox("TemplateE2E");
        string repoRoot = LocateRepositoryRoot();
        string expectedVersion = ResolveExpectedReleaseVersion(repoRoot);
        string feedDir = Path.Combine(sandbox.RootPath, "local-feed");
        string nugetCacheDir = Path.Combine(sandbox.RootPath, "nuget-cache");
        string hiveDir = Path.Combine(sandbox.RootPath, "template-hive");
        string workDir = Path.Combine(sandbox.RootPath, "work");
        string sdkArtifacts = Path.Combine(sandbox.RootPath, "art-sdk");
        string tplArtifacts = Path.Combine(sandbox.RootPath, "art-tpl");

        Directory.CreateDirectory(feedDir);
        Directory.CreateDirectory(nugetCacheDir);
        Directory.CreateDirectory(workDir);

        // 1. Pack AssetStudio.Sdk and AssetStudio.Extension.Templates into isolated local feed.
        string sdkProject = Path.Combine(repoRoot, "AssetStudio.Sdk", "AssetStudio.Sdk.csproj");
        var sdkPackSw = Stopwatch.StartNew();
        CommandOutcome sdkPack = RunDotNet(
            repoRoot,
            "pack",
            sdkProject,
            "-c", "Release",
            "-o", feedDir,
            "--disable-build-servers",
            "-p:TreatWarningsAsErrors=true",
            "-p:RestoreLockedMode=true",
            "-p:UseArtifactsOutput=true",
            $"-p:ArtifactsPath={sdkArtifacts}");
        sdkPackSw.Stop();
        Assert.True(sdkPack.ExitCode == 0, $"SDK pack failed:\n{sdkPack.StdOut}\n{sdkPack.StdErr}");

        string sdkNupkgPath = Path.Combine(feedDir, $"AssetStudio.Sdk.{expectedVersion}.nupkg");
        Assert.True(File.Exists(sdkNupkgPath));
        long sdkNupkgBytes = new FileInfo(sdkNupkgPath).Length;

        string templatesProject = Path.Combine(repoRoot, "templates", "AssetStudio.Extension.Templates", "AssetStudio.Extension.Templates.csproj");
        var tplPackSw = Stopwatch.StartNew();
        CommandOutcome tplPack = RunDotNet(
            repoRoot,
            "pack",
            templatesProject,
            "-c", "Release",
            "-o", feedDir,
            "--disable-build-servers",
            "-p:TreatWarningsAsErrors=true",
            "-p:UseArtifactsOutput=true",
            $"-p:ArtifactsPath={tplArtifacts}");
        tplPackSw.Stop();
        Assert.True(tplPack.ExitCode == 0, $"Templates pack failed:\n{tplPack.StdOut}\n{tplPack.StdErr}");

        string tplNupkgPath = Path.Combine(feedDir, $"AssetStudio.Extension.Templates.{expectedVersion}.nupkg");
        Assert.True(File.Exists(tplNupkgPath));
        long tplNupkgBytes = new FileInfo(tplNupkgPath).Length;

        // 2. Write hermetic nuget.config pointing ONLY to the local feed so template builds are 100% offline.
        string nugetConfigPath = Path.Combine(workDir, "nuget.config");
        File.WriteAllText(
            nugetConfigPath,
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="local-sdk-feed" value="{feedDir}" />
              </packageSources>
            </configuration>
            """,
            new UTF8Encoding(false));

        // 3. Install templates into isolated custom hive and instantiate both templates via dotnet new.
        CommandOutcome installRes = RunDotNet(
            workDir,
            "new", "install", tplNupkgPath,
            "--debug:custom-hive", hiveDir);
        Assert.True(installRes.ExitCode == 0, $"dotnet new install failed:\n{installRes.StdOut}\n{installRes.StdErr}");

        string analyzerDir = Path.Combine(workDir, "analyzer");
        string exporterDir = Path.Combine(workDir, "exporter");

        const string analyzerProjectName = "Smoke.AnalyzerExt";
        const string analyzerPluginId = "smoke.template.analyzer";
        const string exporterProjectName = "Smoke.ExporterExt";
        const string exporterPluginId = "smoke.template.exporter";

        CommandOutcome newAnalyzer = RunDotNet(
            workDir,
            "new", "assetstudio-analyzer",
            "-n", analyzerProjectName,
            "--PluginId", analyzerPluginId,
            "--Publisher", "Template Conformance CI",
            "--SdkVersion", expectedVersion,
            "-o", analyzerDir,
            "--debug:custom-hive", hiveDir);
        Assert.True(newAnalyzer.ExitCode == 0, $"dotnet new assetstudio-analyzer failed:\n{newAnalyzer.StdOut}\n{newAnalyzer.StdErr}");

        CommandOutcome newExporter = RunDotNet(
            workDir,
            "new", "assetstudio-exporter",
            "-n", exporterProjectName,
            "--PluginId", exporterPluginId,
            "--Publisher", "Template Conformance CI",
            "--SdkVersion", expectedVersion,
            "-o", exporterDir,
            "--debug:custom-hive", hiveDir);
        Assert.True(newExporter.ExitCode == 0, $"dotnet new assetstudio-exporter failed:\n{newExporter.StdOut}\n{newExporter.StdErr}");

        // Verify token substitution replaced default identifiers cleanly.
        string analyzerManifestSrc = File.ReadAllText(Path.Combine(analyzerDir, "extension.json"), Encoding.UTF8);
        Assert.Contains(analyzerPluginId, analyzerManifestSrc, StringComparison.Ordinal);
        Assert.Contains($"{analyzerProjectName}.dll", analyzerManifestSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("SampleAnalyzerPlugin", analyzerManifestSrc, StringComparison.Ordinal);

        string exporterManifestSrc = File.ReadAllText(Path.Combine(exporterDir, "extension.json"), Encoding.UTF8);
        Assert.Contains(exporterPluginId, exporterManifestSrc, StringComparison.Ordinal);
        Assert.Contains($"{exporterProjectName}.dll", exporterManifestSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("SampleExporterPlugin", exporterManifestSrc, StringComparison.Ordinal);

        // 4. Build BOTH instantiated plugins and their standalone conformance test executables against packed AssetStudio.Sdk.
        var isolatedEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["NUGET_PACKAGES"] = nugetCacheDir
        };

        string analyzerConfCsproj = Path.Combine(analyzerDir, "tests", $"{analyzerProjectName}.Conformance", $"{analyzerProjectName}.Conformance.csproj");
        var analyzerBuildSw = Stopwatch.StartNew();
        CommandOutcome buildAnalyzer = RunDotNet(
            analyzerDir,
            isolatedEnv,
            "build", analyzerConfCsproj,
            "-c", "Release",
            "--configfile", nugetConfigPath,
            "--disable-build-servers",
            "-p:TreatWarningsAsErrors=true");
        analyzerBuildSw.Stop();
        Assert.True(buildAnalyzer.ExitCode == 0, $"Analyzer template build failed:\n{buildAnalyzer.StdOut}\n{buildAnalyzer.StdErr}");

        string exporterConfCsproj = Path.Combine(exporterDir, "tests", $"{exporterProjectName}.Conformance", $"{exporterProjectName}.Conformance.csproj");
        var exporterBuildSw = Stopwatch.StartNew();
        CommandOutcome buildExporter = RunDotNet(
            exporterDir,
            isolatedEnv,
            "build", exporterConfCsproj,
            "-c", "Release",
            "--configfile", nugetConfigPath,
            "--disable-build-servers",
            "-p:TreatWarningsAsErrors=true");
        exporterBuildSw.Stop();
        Assert.True(buildExporter.ExitCode == 0, $"Exporter template build failed:\n{buildExporter.StdOut}\n{buildExporter.StdErr}");

        string analyzerPluginOutDir = Path.Combine(analyzerDir, "bin", "Release", "net11.0");
        string exporterPluginOutDir = Path.Combine(exporterDir, "bin", "Release", "net11.0");
        string analyzerConfDll = Path.Combine(analyzerDir, "tests", $"{analyzerProjectName}.Conformance", "bin", "Release", "net11.0", $"{analyzerProjectName}.Conformance.dll");
        string exporterConfDll = Path.Combine(exporterDir, "tests", $"{exporterProjectName}.Conformance", "bin", "Release", "net11.0", $"{exporterProjectName}.Conformance.dll");

        // Confirm ExcludeAssets="runtime" kept AssetStudio.Sdk.dll out of plugin output folders (preserving shared host ALC identity).
        Assert.False(File.Exists(Path.Combine(analyzerPluginOutDir, "AssetStudio.Sdk.dll")));
        Assert.False(File.Exists(Path.Combine(exporterPluginOutDir, "AssetStudio.Sdk.dll")));

        // 5. Execute each template's own standalone conformance runner.
        CommandOutcome analyzerSelfConf = RunDotNet(analyzerDir, isolatedEnv, analyzerConfDll);
        Assert.True(analyzerSelfConf.ExitCode == 0, $"Analyzer self-conformance failed:\n{analyzerSelfConf.StdOut}\n{analyzerSelfConf.StdErr}");
        Assert.Contains("PASS:", analyzerSelfConf.StdOut, StringComparison.Ordinal);

        CommandOutcome exporterSelfConf = RunDotNet(exporterDir, isolatedEnv, exporterConfDll);
        Assert.True(exporterSelfConf.ExitCode == 0, $"Exporter self-conformance failed:\n{exporterSelfConf.StdOut}\n{exporterSelfConf.StdErr}");
        Assert.Contains("PASS:", exporterSelfConf.StdOut, StringComparison.Ordinal);

        // 6. Stage clean plugin packages and stamp real SHA-256 into each package's extension.json via --stamp-manifest.
        string packagesRoot = Path.Combine(sandbox.RootPath, "staged-plugins");
        string analyzerPkgDir = Path.Combine(packagesRoot, "analyzer-pkg");
        string exporterPkgDir = Path.Combine(packagesRoot, "exporter-pkg");
        Directory.CreateDirectory(analyzerPkgDir);
        Directory.CreateDirectory(exporterPkgDir);

        string analyzerDll = Path.Combine(analyzerPkgDir, $"{analyzerProjectName}.dll");
        string analyzerManifestPath = Path.Combine(analyzerPkgDir, ExtensionRegistry.ManifestFileName);
        File.Copy(Path.Combine(analyzerPluginOutDir, $"{analyzerProjectName}.dll"), analyzerDll, overwrite: true);
        File.Copy(Path.Combine(analyzerPluginOutDir, ExtensionRegistry.ManifestFileName), analyzerManifestPath, overwrite: true);

        string exporterDll = Path.Combine(exporterPkgDir, $"{exporterProjectName}.dll");
        string exporterManifestPath = Path.Combine(exporterPkgDir, ExtensionRegistry.ManifestFileName);
        File.Copy(Path.Combine(exporterPluginOutDir, $"{exporterProjectName}.dll"), exporterDll, overwrite: true);
        File.Copy(Path.Combine(exporterPluginOutDir, ExtensionRegistry.ManifestFileName), exporterManifestPath, overwrite: true);

        CommandOutcome stampAnalyzer = RunDotNet(analyzerDir, isolatedEnv, analyzerConfDll, "--stamp-manifest", analyzerManifestPath, analyzerDll);
        Assert.True(stampAnalyzer.ExitCode == 0, $"Stamp analyzer failed:\n{stampAnalyzer.StdOut}\n{stampAnalyzer.StdErr}");

        CommandOutcome stampExporter = RunDotNet(exporterDir, isolatedEnv, exporterConfDll, "--stamp-manifest", exporterManifestPath, exporterDll);
        Assert.True(stampExporter.ExitCode == 0, $"Stamp exporter failed:\n{stampExporter.StdOut}\n{stampExporter.StdErr}");

        ExtensionManifest analyzerManifest = ExtensionManifest.FromJson(File.ReadAllText(analyzerManifestPath, Encoding.UTF8));
        ExtensionManifest exporterManifest = ExtensionManifest.FromJson(File.ReadAllText(exporterManifestPath, Encoding.UTF8));
        Assert.Equal(ExtensionPackageVerifier.ComputeFileSha256Hex(analyzerDll), analyzerManifest.Sha256);
        Assert.Equal(ExtensionPackageVerifier.ComputeFileSha256Hex(exporterDll), exporterManifest.Sha256);

        // 7. Run host ExtensionConformanceRunner out-of-process suite on BOTH compiled template plugins.
        var conformanceRunner = new ExtensionConformanceRunner();
        ExtensionConformanceReport analyzerOopConf = await conformanceRunner.RunOutOfProcessPackageAsync(
            analyzerManifest,
            analyzerPkgDir,
            requireIntegrityCheck: true);
        Assert.True(analyzerOopConf.AllPassed, FormatFailedChecks(analyzerOopConf));
        Assert.Contains(analyzerOopConf.Checks, c => c.CheckName == "OutOfProcessWorkerHealthPing" && c.Passed);
        Assert.Contains(analyzerOopConf.Checks, c => c.CheckName == "OutOfProcessContractRoundtrip" && c.Passed);
        Assert.Contains(analyzerOopConf.Checks, c => c.CheckName == "TamperIntegrityRejection" && c.Passed);

        ExtensionConformanceReport exporterOopConf = await conformanceRunner.RunOutOfProcessPackageAsync(
            exporterManifest,
            exporterPkgDir,
            requireIntegrityCheck: true);
        Assert.True(exporterOopConf.AllPassed, FormatFailedChecks(exporterOopConf));
        Assert.Contains(exporterOopConf.Checks, c => c.CheckName == "OutOfProcessWorkerHealthPing" && c.Passed);
        Assert.Contains(exporterOopConf.Checks, c => c.CheckName == "OutOfProcessContractRoundtrip" && c.Passed);
        Assert.Contains(exporterOopConf.Checks, c => c.CheckName == "TamperIntegrityRejection" && c.Passed);

        // 8. Execute BOTH compiled template plugins end-to-end through PluginRuntimeManager (real OS worker processes).
        double analyzerPingMs;
        double analyzerInvokeMs;
        double exporterPingMs;
        double exporterExportMs;
        double exporterContainerMs;

        string exportOutputDir = Path.Combine(sandbox.RootPath, "export-out");
        Directory.CreateDirectory(exportOutputDir);

        byte[] samplePayload = Encoding.UTF8.GetBytes("AssetStudio-Template-E2E-Payload-0123456789");
        string expectedPayloadSha = ExtensionPackageVerifier.ComputeBytesSha256Hex(samplePayload);
        var sampleAsset = new ExtensionAssetDescriptor("tpl-asset-1", "sample_asset.bin", "Binary", "generic-asset", samplePayload.Length);

        using (var manager = new PluginRuntimeManager(
                   configurationPath: Path.Combine(sandbox.RootPath, "plugin-config.json"),
                   middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
                   includeDefaultDirectories: false,
                   includeLegacyDecryptionDirectories: false,
                   transientPluginDirectories: new[] { packagesRoot }))
        {
            IReadOnlyList<PluginRuntimeEntry> discovered = manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
            Assert.Equal(2, discovered.Count);
            Assert.All(discovered, e =>
            {
                Assert.Equal(PluginRuntimeStatus.OutOfProcessReady, e.Status);
                Assert.NotNull(e.VerificationResult);
                Assert.True(e.VerificationResult!.IsValid);
                Assert.True(e.VerificationResult.IsIntegrityValid);
            });

            // Verify real OS worker isolation (distinct worker PID) + measure startup/ping latency.
            var analyzerPingSw = Stopwatch.StartNew();
            OutOfProcessInvocationResponse analyzerPing = await manager.InvokeOutOfProcessAsync(analyzerPluginId, "health.ping", "{}");
            analyzerPingSw.Stop();
            analyzerPingMs = analyzerPingSw.Elapsed.TotalMilliseconds;
            Assert.Equal(ExtensionOperationStatus.Succeeded, analyzerPing.Status);
            using (JsonDocument pingDoc = JsonDocument.Parse(analyzerPing.PayloadJson!))
            {
                int workerPid = pingDoc.RootElement.GetProperty("data").GetProperty("pid").GetInt32();
                Assert.True(workerPid > 0);
                Assert.NotEqual(Environment.ProcessId, workerPid);
            }

            var exporterPingSw = Stopwatch.StartNew();
            OutOfProcessInvocationResponse exporterPing = await manager.InvokeOutOfProcessAsync(exporterPluginId, "health.ping", "{}");
            exporterPingSw.Stop();
            exporterPingMs = exporterPingSw.Elapsed.TotalMilliseconds;
            Assert.Equal(ExtensionOperationStatus.Succeeded, exporterPing.Status);
            using (JsonDocument pingDoc = JsonDocument.Parse(exporterPing.PayloadJson!))
            {
                int workerPid = pingDoc.RootElement.GetProperty("data").GetProperty("pid").GetInt32();
                Assert.True(workerPid > 0);
                Assert.NotEqual(Environment.ProcessId, workerPid);
            }

            // Invoke Analyzer template plugin out-of-process.
            using (OwnedBufferLease payloadLease = OwnedBufferLease.CopyFrom(samplePayload))
            {
                var sw = Stopwatch.StartNew();
                ExtensionResult<ExtensionAnalysisReport> analyzeRes = await manager.InvokeAnalyzerAsync(
                    analyzerPluginId,
                    sampleAsset,
                    payloadLease);
                sw.Stop();
                analyzerInvokeMs = sw.Elapsed.TotalMilliseconds;

                Assert.True(analyzeRes.IsSuccess, analyzeRes.ErrorMessage);
                Assert.NotNull(analyzeRes.Value);
                ExtensionAnalysisFinding summaryFinding = Assert.Single(
                    analyzeRes.Value!.Findings,
                    f => string.Equals(f.RuleId, "ANALYZER_PAYLOAD_SUMMARY", StringComparison.Ordinal));
                Assert.NotNull(summaryFinding.Properties);
                Assert.Equal(expectedPayloadSha, summaryFinding.Properties!["sha256"]);
                Assert.False(payloadLease.IsDisposed);
            }

            // Invoke Exporter template plugin (IExtensionAssetExporter) out-of-process with scoped output write.
            using (OwnedBufferLease payloadLease = OwnedBufferLease.CopyFrom(samplePayload))
            {
                var exportReq = new ExtensionExportRequest(sampleAsset, "sample-export-json", payloadLease, "template_export");
                var sw = Stopwatch.StartNew();
                ExtensionResult<PluginExportWriteResult> exportRes = await manager.InvokeExporterAsync(
                    exporterPluginId,
                    exportReq,
                    exportOutputDir);
                sw.Stop();
                exporterExportMs = sw.Elapsed.TotalMilliseconds;

                Assert.True(exportRes.IsSuccess, exportRes.ErrorMessage);
                Assert.NotNull(exportRes.Value);
                Assert.True(File.Exists(exportRes.Value!.OutputPath));
                string exportedJson = File.ReadAllText(exportRes.Value.OutputPath, Encoding.UTF8);
                Assert.Contains($"\"exporterId\": \"{exporterPluginId}\"", exportedJson, StringComparison.Ordinal);
                Assert.Contains("\"assetId\": \"tpl-asset-1\"", exportedJson, StringComparison.Ordinal);
                Assert.Contains(expectedPayloadSha, exportedJson, StringComparison.Ordinal);
                Assert.False(payloadLease.IsDisposed);
            }

            // Invoke Exporter template plugin (IExtensionContainerReader) out-of-process on a real SPAK archive.
            byte[] spakArchive = BuildSpakContainer(new[]
            {
                ("textures/diffuse.tex", Encoding.UTF8.GetBytes("TEXTURE_PAYLOAD_01"), "texture"),
                ("meshes/character.mesh", Encoding.UTF8.GetBytes("MESH_PAYLOAD_02"), "mesh")
            });
            using (var archiveMs = new MemoryStream(spakArchive, writable: false))
            using (var streamLease = new OwnedStreamLease(archiveMs, leaveOpen: true))
            {
                var sw = Stopwatch.StartNew();
                ExtensionResult<ExtensionContainerContents> containerRes = await manager.InvokeContainerReaderAsync(
                    exporterPluginId,
                    streamLease,
                    "template.spak");
                sw.Stop();
                exporterContainerMs = sw.Elapsed.TotalMilliseconds;

                Assert.True(containerRes.IsSuccess, containerRes.ErrorMessage);
                Assert.NotNull(containerRes.Value);
                Assert.Equal("sample-pack", containerRes.Value!.ContainerFormatId);
                Assert.Equal(2, containerRes.Value.Entries.Count);
                Assert.Equal("textures/diffuse.tex", containerRes.Value.Entries[0].RelativePath);
                Assert.Equal("meshes/character.mesh", containerRes.Value.Entries[1].RelativePath);
                Assert.True(archiveMs.CanRead);
            }
        }

        // 9. Verify tampered template binary fails closed before execution.
        string tamperedRoot = Path.Combine(sandbox.RootPath, "tampered-plugins");
        string tamperedPkg = Path.Combine(tamperedRoot, "tampered-analyzer");
        Directory.CreateDirectory(tamperedPkg);
        string tamperedDll = Path.Combine(tamperedPkg, $"{analyzerProjectName}.dll");
        File.Copy(analyzerDll, tamperedDll, overwrite: true);
        File.Copy(analyzerManifestPath, Path.Combine(tamperedPkg, ExtensionRegistry.ManifestFileName), overwrite: true);
        using (var fs = new FileStream(tamperedDll, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek(-1, SeekOrigin.End);
            int lastByte = fs.ReadByte();
            fs.Seek(-1, SeekOrigin.End);
            fs.WriteByte((byte)(lastByte ^ 0xFF));
        }

        using (var tamperManager = new PluginRuntimeManager(
                   configurationPath: Path.Combine(sandbox.RootPath, "tamper-config.json"),
                   middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
                   includeDefaultDirectories: false,
                   includeLegacyDecryptionDirectories: false,
                   transientPluginDirectories: new[] { tamperedRoot }))
        {
            IReadOnlyList<PluginRuntimeEntry> tamperedEntries = tamperManager.DiscoverAndLoadAll(requireIntegrityCheck: true);
            PluginRuntimeEntry failed = Assert.Single(tamperedEntries);
            Assert.Equal(PluginRuntimeStatus.VerificationFailed, failed.Status);
            Assert.NotNull(failed.VerificationResult);
            Assert.Contains(failed.VerificationResult!.Diagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");
        }

        // 10. Persist real measured packaging, template build, and out-of-process latency benchmarks under gitignored scratch/.
        string benchDir = Path.Combine(repoRoot, "scratch", "benchmarks", "sdk-packaging");
        Directory.CreateDirectory(benchDir);
        string benchPath = Path.Combine(benchDir, "benchmarks.json");

        var benchmarkReport = new
        {
            timestampUtc = DateTimeOffset.UtcNow,
            sdkVersion = expectedVersion,
            packaging = new
            {
                sdkPackElapsedMs = Math.Round(sdkPackSw.Elapsed.TotalMilliseconds, 2),
                sdkNupkgBytes,
                templatesPackElapsedMs = Math.Round(tplPackSw.Elapsed.TotalMilliseconds, 2),
                templatesNupkgBytes = tplNupkgBytes
            },
            templateBuilds = new
            {
                analyzerBuildElapsedMs = Math.Round(analyzerBuildSw.Elapsed.TotalMilliseconds, 2),
                exporterBuildElapsedMs = Math.Round(exporterBuildSw.Elapsed.TotalMilliseconds, 2)
            },
            outOfProcessExecution = new
            {
                analyzerHealthPingMs = Math.Round(analyzerPingMs, 2),
                analyzerInvokeMs = Math.Round(analyzerInvokeMs, 2),
                exporterHealthPingMs = Math.Round(exporterPingMs, 2),
                exporterExportMs = Math.Round(exporterExportMs, 2),
                exporterContainerReadMs = Math.Round(exporterContainerMs, 2)
            }
        };

        File.WriteAllText(
            benchPath,
            JsonSerializer.Serialize(benchmarkReport, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        Assert.True(File.Exists(benchPath));
    }

    [Fact]
    public void PublicSdkDocumentationAndTemplates_ReferenceRealSymbolsAndContainNoForbiddenTerms()
    {
        string repoRoot = LocateRepositoryRoot();
        string sdkDocPath = Path.Combine(repoRoot, "docs", "SDK.md");
        string sdkReadmePath = Path.Combine(repoRoot, "AssetStudio.Sdk", "README.md");

        Assert.True(File.Exists(sdkDocPath), "Expected docs/SDK.md.");
        Assert.True(File.Exists(sdkReadmePath), "Expected AssetStudio.Sdk/README.md.");

        string sdkDoc = File.ReadAllText(sdkDocPath, Encoding.UTF8);
        string sdkReadme = File.ReadAllText(sdkReadmePath, Encoding.UTF8);

        string[] requiredDocSymbols =
        {
            "AssetStudio.Sdk",
            "ExtensionApiVersion",
            "ExtensionApiCompatibility",
            "IAssetStudioExtension",
            "IExtensionAnalyzer",
            "IExtensionAssetExporter",
            "IExtensionContainerReader",
            "OwnedBufferLease",
            "OwnedStreamLease",
            "ExtensionManifest",
            "ExtensionPackageVerifier",
            "ExtensionPermissions",
            "ProcessJsonRpcExtensionRunner",
            "PluginRuntimeManager",
            "ExtensionConformanceRunner",
            "assetstudio-analyzer",
            "assetstudio-exporter",
            "extension.json",
            "plugin-worker --jsonrpc-stdio"
        };

        foreach (string symbol in requiredDocSymbols)
        {
            Assert.Contains(symbol, sdkDoc, StringComparison.Ordinal);
        }

        string[] referencedRepoFiles =
        {
            Path.Combine(repoRoot, "AssetStudio.Sdk", "AssetStudio.Sdk.csproj"),
            Path.Combine(repoRoot, "AssetStudio.Sdk", "README.md"),
            Path.Combine(repoRoot, "templates", "AssetStudio.Extension.Templates", "AssetStudio.Extension.Templates.csproj"),
            Path.Combine(repoRoot, "templates", "AssetStudio.Extension.Templates", "analyzer", ".template.config", "template.json"),
            Path.Combine(repoRoot, "templates", "AssetStudio.Extension.Templates", "exporter", ".template.config", "template.json")
        };

        foreach (string path in referencedRepoFiles)
        {
            Assert.True(File.Exists(path), $"Referenced SDK file not found: '{path}'.");
        }

        var filesToAudit = new List<string>
        {
            sdkDocPath,
            sdkReadmePath,
            Path.Combine(repoRoot, "AssetStudio.Sdk", "AssetStudio.Sdk.csproj"),
            Path.Combine(repoRoot, "AssetStudio.Sdk", "ExtensionSdkContracts.cs"),
            Path.Combine(repoRoot, "AssetStudio.Sdk", "ExtensionManifestContracts.cs")
        };
        filesToAudit.AddRange(Directory.EnumerateFiles(
            Path.Combine(repoRoot, "templates", "AssetStudio.Extension.Templates"),
            "*",
            SearchOption.AllDirectories)
            .Where(p => !IsBuildOutput(p)));

        foreach (string file in filesToAudit)
        {
            string text = File.ReadAllText(file, Encoding.UTF8);
            Assert.False(ForbiddenNarrativeRegex.IsMatch(text), $"Forbidden narrative/ID pattern found in '{Path.GetRelativePath(repoRoot, file)}'.");
            Assert.False(ForbiddenLocalPathRegex.IsMatch(text), $"Forbidden local machine path found in '{Path.GetRelativePath(repoRoot, file)}'.");
        }

        Assert.Contains("AssetStudio.Sdk", sdkReadme, StringComparison.Ordinal);
        Assert.Contains("docs/SDK.md", sdkReadme, StringComparison.Ordinal);
    }

    private static byte[] BuildSpakContainer(IReadOnlyList<(string RelativePath, byte[] Content, string FormatId)> entries)
    {
        var encodedPaths = new byte[entries.Count][];
        var encodedFormats = new byte[entries.Count][];
        long headerSize = 12;

        for (int i = 0; i < entries.Count; i++)
        {
            encodedPaths[i] = Encoding.UTF8.GetBytes(entries[i].RelativePath);
            encodedFormats[i] = Encoding.UTF8.GetBytes(entries[i].FormatId);
            headerSize += 2 + encodedPaths[i].Length + 8 + 8 + 2 + encodedFormats[i].Length;
        }

        using var ms = new MemoryStream();
        Span<byte> u32 = stackalloc byte[4];
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> i64 = stackalloc byte[8];

        ms.Write(Encoding.ASCII.GetBytes("SPAK"));
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 1u);
        ms.Write(u32);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)entries.Count);
        ms.Write(u32);

        long dataOffset = headerSize;
        for (int i = 0; i < entries.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(u16, checked((ushort)encodedPaths[i].Length));
            ms.Write(u16);
            ms.Write(encodedPaths[i]);

            BinaryPrimitives.WriteInt64LittleEndian(i64, dataOffset);
            ms.Write(i64);
            BinaryPrimitives.WriteInt64LittleEndian(i64, entries[i].Content.Length);
            ms.Write(i64);

            BinaryPrimitives.WriteUInt16LittleEndian(u16, checked((ushort)encodedFormats[i].Length));
            ms.Write(u16);
            ms.Write(encodedFormats[i]);

            dataOffset += entries[i].Content.Length;
        }

        for (int i = 0; i < entries.Count; i++)
        {
            ms.Write(entries[i].Content);
        }

        return ms.ToArray();
    }

    private static CommandOutcome RunDotNet(string workingDirectory, params string[] args)
        => RunDotNet(workingDirectory, extraEnv: null, args);

    private static CommandOutcome RunDotNet(
        string workingDirectory,
        IReadOnlyDictionary<string, string>? extraEnv,
        params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        psi.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        if (extraEnv is not null)
        {
            foreach (KeyValuePair<string, string> kvp in extraEnv)
            {
                psi.Environment[kvp.Key] = kvp.Value;
            }
        }

        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (stdout)
                {
                    stdout.AppendLine(e.Data);
                }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (stderr)
                {
                    stderr.AppendLine(e.Data);
                }
            }
        };

        Assert.True(process.Start(), "Failed to start dotnet process.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        bool exited = process.WaitForExit(180_000);
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"dotnet {string.Join(' ', args)} timed out after 180s.");
        }

        process.WaitForExit();
        return new CommandOutcome(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static string ResolveExpectedReleaseVersion(string repoRoot)
    {
        string? envOverride = Environment.GetEnvironmentVariable("RELEASE_VERSION");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Regex.Replace(envOverride.Trim(), @"^[vV]+(?=[0-9])", string.Empty);
        }

        XDocument props = XDocument.Load(Path.Combine(repoRoot, "Directory.Build.props"));
        string defaultRelease = props.Descendants("DefaultReleaseVersion")
            .Select(e => e.Value.Trim())
            .First(v => !string.IsNullOrEmpty(v));
        return Regex.Replace(defaultRelease, @"^[vV]+(?=[0-9])", string.Empty);
    }

    private static string FormatFailedChecks(ExtensionConformanceReport report)
    {
        var sb = new StringBuilder();
        foreach (ExtensionConformanceCheckResult check in report.Checks)
        {
            if (!check.Passed)
            {
                sb.AppendLine($"{check.CheckName}: {check.Detail}");
            }
        }

        return sb.ToString();
    }

    private static string NormalizeLineEndings(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static bool IsBuildOutput(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Directory.Build.props")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private sealed record CommandOutcome(int ExitCode, string StdOut, string StdErr);

    private sealed class TempSandbox : IDisposable
    {
        public string RootPath { get; }

        public TempSandbox(string prefix)
        {
            RootPath = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(RootPath);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
