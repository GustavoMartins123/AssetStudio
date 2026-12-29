#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace AssetStudio.Tests;

public sealed class CiWorkflowAndSmokeScriptParityTests
{
    private const string Fixture6000_5 = "AssetStudio.Tests/Fixtures/Unity/6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture6000_7 = "AssetStudio.Tests/Fixtures/Unity/6000.7/fixture/StandaloneWindows64/lz4/fixture";

    private static readonly string[] ExpectedFuzzTargets =
    {
        "containers",
        "serialized-file",
        "typetrees",
        "assets",
        "compute-shader",
        "dxil-sm6",
        "external-middleware",
        "archive-security"
    };

    private static readonly string[] ExpectedRoundtripVersions =
    {
        "2022.3.62f3",
        "6000.0.85f2",
        "6000.3.18f1",
        "6000.7.1f1"
    };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing AssetStudio.sln.");
    }

    private static string ReadRepoFile(params string[] relativeParts)
    {
        var path = Path.Combine(new[] { FindRepoRoot() }.Concat(relativeParts).ToArray());
        Assert.True(File.Exists(path), $"Expected repository file missing: {string.Join('/', relativeParts)}");
        return File.ReadAllText(path);
    }

    private static string ExtractSection(string content, string startMarker, string? endMarker)
    {
        int start = content.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing section marker '{startMarker}'.");
        if (endMarker == null)
        {
            return content[start..];
        }
        int end = content.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker '{endMarker}' after '{startMarker}'.");
        return content[start..end];
    }

    private static void AssertBasicYamlIntegrity(string content, string fileName)
    {
        Assert.False(string.IsNullOrWhiteSpace(content), $"{fileName} is empty.");
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || line.TrimStart().StartsWith('#'))
            {
                continue;
            }
            int leadingWhitespace = line.Length - line.TrimStart().Length;
            Assert.False(
                line.Take(leadingWhitespace).Contains('\t'),
                $"{fileName}:{i + 1} uses tabs for YAML indentation.");
        }
        Assert.Contains("\nname:", "\n" + content, StringComparison.Ordinal);
        Assert.Contains("\non:", "\n" + content, StringComparison.Ordinal);
        Assert.Contains("\njobs:", "\n" + content, StringComparison.Ordinal);
    }

    [Fact]
    public void FuzzingWorkflow_ListsAllTargets_TriggersOnDxilAndHardeningTests_AndStagesFfmpeg()
    {
        var repoRoot = FindRepoRoot();
        var targetsDir = Path.Combine(repoRoot, "tools", "AssetStudio.Fuzzing", "Targets");
        var discoveredTargets = Directory.EnumerateFiles(targetsDir, "*.cs")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"public\s+string\s+Name\s*=>\s*""([^""]+)""\s*;")
                .Select(m => m.Groups[1].Value))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(ExpectedFuzzTargets.OrderBy(x => x, StringComparer.Ordinal), discoveredTargets);

        var yaml = ReadRepoFile(".github", "workflows", "fuzzing.yml");
        AssertBasicYamlIntegrity(yaml, "fuzzing.yml");

        var pushSection = ExtractSection(yaml, "\n  push:", "\n  pull_request:");
        var prSection = ExtractSection(yaml, "\n  pull_request:", "\n  schedule:");
        foreach (var (name, section) in new[] { ("push", pushSection), ("pull_request", prSection) })
        {
            Assert.True(
                section.Contains("'AssetStudio.Avalonia/Services/Dxil/**'", StringComparison.Ordinal),
                $"fuzzing.yml {name}.paths is missing AssetStudio.Avalonia/Services/Dxil/**");
            Assert.True(
                section.Contains("'AssetStudio.Tests/FuzzTargetsAndSecurityHardeningTests.cs'", StringComparison.Ordinal),
                $"fuzzing.yml {name}.paths is missing AssetStudio.Tests/FuzzTargetsAndSecurityHardeningTests.cs");
        }

        var dispatchSection = ExtractSection(yaml, "\n  workflow_dispatch:", "\npermissions:");
        var descriptionMatch = Regex.Match(dispatchSection, @"description:\s*'([^']+)'");
        Assert.True(descriptionMatch.Success, "Missing workflow_dispatch.inputs.target.description.");
        var description = descriptionMatch.Groups[1].Value;
        Assert.Contains("all", description, StringComparison.Ordinal);
        foreach (var target in ExpectedFuzzTargets)
        {
            Assert.Contains(target, description, StringComparison.Ordinal);
        }

        var smokeSection = ExtractSection(yaml, "\n  smoke:", "\n  campaign:");
        var campaignSection = ExtractSection(yaml, "\n  campaign:", null);
        foreach (var (jobName, section) in new[] { ("smoke", smokeSection), ("campaign", campaignSection) })
        {
            Assert.True(
                section.Contains("actions/cache@v4", StringComparison.Ordinal),
                $"fuzzing.yml {jobName} job must cache FFmpeg libraries.");
            Assert.True(
                section.Contains("AssetStudio.Avalonia/Libraries/x64/ffmpeg", StringComparison.Ordinal),
                $"fuzzing.yml {jobName} job must cache AssetStudio.Avalonia/Libraries/x64/ffmpeg.");
            Assert.True(
                section.Contains("scripts/publish-linux.sh --stage-ffmpeg-only", StringComparison.Ordinal),
                $"fuzzing.yml {jobName} job must stage FFmpeg via scripts/publish-linux.sh --stage-ffmpeg-only.");
            Assert.True(
                section.Contains("ASSETSTUDIO_FFMPEG_DIR:", StringComparison.Ordinal),
                $"fuzzing.yml {jobName} job must expose ASSETSTUDIO_FFMPEG_DIR.");

            int ffmpegStepIdx = section.IndexOf("--stage-ffmpeg-only", StringComparison.Ordinal);
            int runFuzzIdx = jobName == "smoke"
                ? section.IndexOf("--replay tools/AssetStudio.Fuzzing/Corpus", StringComparison.Ordinal)
                : section.IndexOf("Run continuous campaign", StringComparison.Ordinal);
            Assert.True(ffmpegStepIdx >= 0 && runFuzzIdx > ffmpegStepIdx,
                $"fuzzing.yml {jobName} job must stage FFmpeg before running the fuzzer.");
        }

        Assert.Contains(
            "FullyQualifiedName~ContinuousFuzzingRegressionTests|FullyQualifiedName~FuzzTargetsAndSecurityHardeningTests",
            smokeSection,
            StringComparison.Ordinal);

        var targetRegexMatch = Regex.Match(campaignSection, @"\[\[\s*""\$target""\s*=~\s*(.+?)\s*\]\]");
        Assert.True(targetRegexMatch.Success, "Missing target validation regex in fuzzing.yml campaign job.");
        var targetRegex = new Regex(targetRegexMatch.Groups[1].Value, RegexOptions.CultureInvariant);
        Assert.True(targetRegex.IsMatch("all"), $"Target regex '{targetRegex}' must accept 'all'.");
        foreach (var target in ExpectedFuzzTargets)
        {
            Assert.True(targetRegex.IsMatch(target), $"Target regex '{targetRegex}' must accept '{target}'.");
        }
        Assert.True(targetRegex.IsMatch("compute-shader,dxil-sm6"), $"Target regex '{targetRegex}' must accept comma-separated targets.");
        Assert.False(targetRegex.IsMatch("dxil-sm6;id"), $"Target regex '{targetRegex}' must reject shell metacharacters.");
        Assert.False(targetRegex.IsMatch("DXIL-SM6"), $"Target regex '{targetRegex}' must reject uppercase target names.");
        Assert.False(targetRegex.IsMatch(string.Empty), $"Target regex '{targetRegex}' must reject empty target.");
    }

    [Fact]
    public void CiWorkflows_SmokeTestBothUnity6000_5And6000_7Fixtures()
    {
        var repoRoot = FindRepoRoot();
        Assert.True(File.Exists(Path.Combine(repoRoot, Fixture6000_5.Replace('/', Path.DirectorySeparatorChar))));
        Assert.True(File.Exists(Path.Combine(repoRoot, Fixture6000_7.Replace('/', Path.DirectorySeparatorChar))));

        var manifestJson = JsonDocument.Parse(ReadRepoFile("AssetStudio.Tests", "Fixtures", "Unity", "manifest.json"));
        using (manifestJson)
        {
            var paths = manifestJson.RootElement.GetProperty("files")
                .EnumerateArray()
                .Select(e => e.GetProperty("path").GetString())
                .ToHashSet(StringComparer.Ordinal);
            Assert.Contains("6000.5/fixture/StandaloneWindows64/lz4/fixture", paths);
            Assert.Contains("6000.7/fixture/StandaloneWindows64/lz4/fixture", paths);
        }

        foreach (var workflowName in new[] { "build.yml", "avalonia.yml", "cli-portability.yml", "release.yml", "macos.yml" })
        {
            var yaml = ReadRepoFile(".github", "workflows", workflowName);
            AssertBasicYamlIntegrity(yaml, workflowName);
            Assert.Contains(Fixture6000_5, yaml, StringComparison.Ordinal);
            Assert.Contains(Fixture6000_7, yaml, StringComparison.Ordinal);
        }

        var portability = ReadRepoFile(".github", "workflows", "cli-portability.yml");
        Assert.Contains("compute inspect", portability, StringComparison.Ordinal);

        var macos = ReadRepoFile(".github", "workflows", "macos.yml");
        Assert.Contains("compute inspect", macos, StringComparison.Ordinal);
        Assert.Contains("middleware-modules", macos, StringComparison.Ordinal);

        var publishCliWin = ReadRepoFile("scripts", "publish-cli-windows.ps1");
        Assert.Contains("[string[]]$FixturePath", publishCliWin, StringComparison.Ordinal);
        var publishCliLinux = ReadRepoFile("scripts", "publish-cli-linux.sh");
        Assert.Contains("FIXTURE_PATHS+=(\"$2\")", publishCliLinux, StringComparison.Ordinal);
    }

    [Fact]
    public void CliSmokeScripts_PowerShellAndBash_MaintainMiddlewareAndComputeParity()
    {
        var ps1 = ReadRepoFile("scripts", "smoke-test-cli.ps1");
        var sh = ReadRepoFile("scripts", "smoke-test-cli.sh");

        var requiredTokens = new[]
        {
            "middleware-modules",
            "--format",
            "middleware-inspect",
            "middleware-export",
            "middleware-demux",
            "--key-profile",
            "--hca-subkey",
            "--fmod-key",
            "--fmod-xor-mode",
            "--decode-audio",
            "criware-audio",
            "external-auxiliary",
            "external-video",
            "fmod-audio",
            "wwise-audio",
            "ComputeShader",
            "compute inspect",
            "trailingBytes"
        };

        foreach (var token in requiredTokens)
        {
            Assert.True(ps1.Contains(token, StringComparison.Ordinal), $"smoke-test-cli.ps1 missing '{token}'.");
            Assert.True(sh.Contains(token, StringComparison.Ordinal), $"smoke-test-cli.sh missing '{token}'.");
        }

        Assert.Contains("[string]$FixturePath = \"\"", ps1, StringComparison.Ordinal);
        Assert.Contains("--fixture)", sh, StringComparison.Ordinal);
    }

    [Fact]
    public void UnityFixtureAndRoundtripScripts_IncludeUnity6000_7InVersionMatrix()
    {
        var generateSh = ReadRepoFile("tools", "unity-fixtures", "generate.sh");
        Assert.Contains("V67=6000.7.1f1", generateSh, StringComparison.Ordinal);
        Assert.Contains("P67=\"$WORK/asfix-$V67\"", generateSh, StringComparison.Ordinal);
        Assert.Contains("fixture_project \"$V67\"", generateSh, StringComparison.Ordinal);
        Assert.Contains("run_method \"$V67\" \"$P67\" \"$WIN\" MakeAllFixture.BuildBundles", generateSh, StringComparison.Ordinal);
        Assert.Contains("editor_roundtrip \"$V67\"", generateSh, StringComparison.Ordinal);
        Assert.Contains("6000.7/fixture/$WIN/lz4/fixture", generateSh, StringComparison.Ordinal);

        var roundtripPs1 = ReadRepoFile("tools", "unity-fixtures", "run-unity-roundtrip.ps1");
        var srpRoundtripSh = ReadRepoFile("tools", "unity-fixtures", "srp-roundtrip.sh");
        foreach (var version in ExpectedRoundtripVersions)
        {
            Assert.Contains(version, roundtripPs1, StringComparison.Ordinal);
            Assert.Contains(version, srpRoundtripSh, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CliProject_PublishExtraFiles_StagesNativeDecoderPerRuntimeIdentifier()
    {
        var doc = XDocument.Parse(ReadRepoFile("AssetStudio.CLI", "AssetStudio.CLI.csproj"));
        var publishTarget = doc.Root?.Elements("Target")
            .FirstOrDefault(t => string.Equals((string?)t.Attribute("Name"), "PublishExtraFiles", StringComparison.Ordinal));
        Assert.True(publishTarget != null, "AssetStudio.CLI.csproj is missing Target 'PublishExtraFiles'.");
        if (publishTarget == null)
        {
            return;
        }

        Assert.Equal("Publish", (string?)publishTarget.Attribute("AfterTargets"));

        var properties = publishTarget.Elements("PropertyGroup")
            .SelectMany(pg => pg.Elements())
            .GroupBy(e => e.Name.LocalName, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.Select(e => (Value: e.Value.Trim(), Condition: (string?)e.Attribute("Condition") ?? string.Empty)).ToList(),
                StringComparer.Ordinal);

        void AssertGate(string propertyName, string expectedRid, string expectedOsFallback)
        {
            Assert.True(properties.TryGetValue(propertyName, out var entries), $"Missing property '{propertyName}'.");
            if (entries == null)
            {
                return;
            }
            var entry = Assert.Single(entries);
            Assert.Equal("true", entry.Value);
            Assert.Contains($"'$(RuntimeIdentifier)' == '{expectedRid}'", entry.Condition, StringComparison.Ordinal);
            Assert.Contains(expectedOsFallback, entry.Condition, StringComparison.Ordinal);
        }

        AssertGate(
            "_ShouldPublishWinX64",
            "win-x64",
            "'$(RuntimeIdentifier)' == '' And $([MSBuild]::IsOSPlatform('Windows'))");
        AssertGate(
            "_ShouldPublishWinX86",
            "win-x86",
            "'$(RuntimeIdentifier)' == '' And $([MSBuild]::IsOSPlatform('Windows'))");
        AssertGate(
            "_ShouldPublishLinuxX64",
            "linux-x64",
            "'$(RuntimeIdentifier)' == '' And $([MSBuild]::IsOSPlatform('Linux')) And '$([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)' == 'X64'");
        AssertGate(
            "_ShouldPublishMacOsArm64",
            "osx-arm64",
            "'$(RuntimeIdentifier)' == '' And $([MSBuild]::IsOSPlatform('OSX'))");
        AssertGate(
            "_ShouldPublishMacOsX64",
            "osx-x64",
            "'$(RuntimeIdentifier)' == '' And $([MSBuild]::IsOSPlatform('OSX'))");

        Assert.Equal(
            new[]
            {
                "$(TargetDir)x64\\Texture2DDecoderNative.dll",
                "$(RepoRoot)Texture2DDecoderNative\\bin\\x64\\$(Configuration)\\Texture2DDecoderNative.dll",
                "$(RepoRoot)Texture2DDecoderNative\\bin\\x64\\Release\\Texture2DDecoderNative.dll"
            },
            properties["_PublishWinX64Dll"].Select(e => e.Value).ToArray());

        Assert.Equal(
            new[]
            {
                "$(TargetDir)x86\\Texture2DDecoderNative.dll",
                "$(RepoRoot)Texture2DDecoderNative\\bin\\Win32\\$(Configuration)\\Texture2DDecoderNative.dll",
                "$(RepoRoot)Texture2DDecoderNative\\bin\\Win32\\Release\\Texture2DDecoderNative.dll"
            },
            properties["_PublishWinX86Dll"].Select(e => e.Value).ToArray());

        Assert.Equal(
            new[]
            {
                "$(TargetDir)x64\\libTexture2DDecoderNative.so",
                "$(TargetDir)libTexture2DDecoderNative.so",
                "$(RepoRoot)Texture2DDecoderNative\\build\\libTexture2DDecoderNative.so"
            },
            properties["_PublishLinuxX64So"].Select(e => e.Value).ToArray());

        var copies = publishTarget.Elements("Copy")
            .Select(c => (
                Source: (string?)c.Attribute("SourceFiles") ?? string.Empty,
                Destination: (string?)c.Attribute("DestinationFolder") ?? string.Empty,
                Condition: (string?)c.Attribute("Condition") ?? string.Empty))
            .ToList();

        Assert.Equal(8, copies.Count);
        foreach (var copy in copies)
        {
            Assert.Contains("Exists(", copy.Condition, StringComparison.Ordinal);
            Assert.Contains("_ShouldPublish", copy.Condition, StringComparison.Ordinal);
        }

        Assert.Contains(copies, c =>
            c.Source == "$(_PublishWinX64Dll)" &&
            c.Destination == "$(PublishDir)x64" &&
            c.Condition.Contains("'$(_ShouldPublishWinX64)' == 'true'", StringComparison.Ordinal));
        Assert.Contains(copies, c =>
            c.Source == "$(_PublishWinX86Dll)" &&
            c.Destination == "$(PublishDir)x86" &&
            c.Condition.Contains("'$(_ShouldPublishWinX86)' == 'true'", StringComparison.Ordinal));
        Assert.Contains(copies, c =>
            c.Source == "$(_PublishLinuxX64So)" &&
            c.Destination == "$(PublishDir)x64" &&
            c.Condition.Contains("'$(_ShouldPublishLinuxX64)' == 'true'", StringComparison.Ordinal));
        Assert.Contains(copies, c =>
            c.Source == "$(_PublishLinuxX64So)" &&
            c.Destination == "$(PublishDir)" &&
            c.Condition.Contains("'$(_ShouldPublishLinuxX64)' == 'true'", StringComparison.Ordinal));
        Assert.Contains(copies, c =>
            c.Source == "$(_PublishMacOsArm64Dylib)" &&
            c.Destination == "$(PublishDir)arm64" &&
            c.Condition.Contains("'$(_ShouldPublishMacOsArm64)' == 'true'", StringComparison.Ordinal));
        Assert.Contains(copies, c =>
            c.Source == "$(_PublishMacOsArm64Dylib)" &&
            c.Destination == "$(PublishDir)" &&
            c.Condition.Contains("'$(_ShouldPublishMacOsArm64)' == 'true'", StringComparison.Ordinal) &&
            c.Condition.Contains("'$(_PublishMacOsNativeArch)' == 'arm64'", StringComparison.Ordinal));
        Assert.Contains(copies, c =>
            c.Source == "$(_PublishMacOsX64Dylib)" &&
            c.Destination == "$(PublishDir)x64" &&
            c.Condition.Contains("'$(_ShouldPublishMacOsX64)' == 'true'", StringComparison.Ordinal));
        Assert.Contains(copies, c =>
            c.Source == "$(_PublishMacOsX64Dylib)" &&
            c.Destination == "$(PublishDir)" &&
            c.Condition.Contains("'$(_ShouldPublishMacOsX64)' == 'true'", StringComparison.Ordinal) &&
            c.Condition.Contains("'$(_PublishMacOsNativeArch)' == 'x64'", StringComparison.Ordinal));
    }

    [Fact]
    public void CiWorkflows_SetupSpirvTools_AndExposeFfmpegDirOnLinuxTestRuns()
    {
        var actionYaml = ReadRepoFile(".github", "actions", "setup-spirv-tools", "action.yml");
        Assert.False(string.IsNullOrWhiteSpace(actionYaml), "setup-spirv-tools/action.yml is empty.");
        var actionLines = actionYaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < actionLines.Length; i++)
        {
            var line = actionLines[i];
            if (line.Length == 0 || line.TrimStart().StartsWith('#'))
            {
                continue;
            }
            int leadingWhitespace = line.Length - line.TrimStart().Length;
            Assert.False(
                line.Take(leadingWhitespace).Contains('\t'),
                $"setup-spirv-tools/action.yml:{i + 1} uses tabs for YAML indentation.");
        }

        Assert.Contains("using: composite", actionYaml, StringComparison.Ordinal);
        Assert.Contains("spirv-val --version", actionYaml, StringComparison.Ordinal);
        Assert.Contains("05b984f7279c82b5e4cee9db326ade1f759230fa07a37f5f1f486f158f3a4102", actionYaml, StringComparison.Ordinal);
        Assert.Contains("spirv-tools", ExtractSection(actionYaml, "runner.os == 'Linux'", null), StringComparison.Ordinal);

        var buildYaml = ReadRepoFile(".github", "workflows", "build.yml");
        var avaloniaYaml = ReadRepoFile(".github", "workflows", "avalonia.yml");
        var releaseYaml = ReadRepoFile(".github", "workflows", "release.yml");
        AssertBasicYamlIntegrity(buildYaml, "build.yml");
        AssertBasicYamlIntegrity(avaloniaYaml, "avalonia.yml");
        AssertBasicYamlIntegrity(releaseYaml, "release.yml");

        var releaseWin = ExtractSection(releaseYaml, "\n  build-windows-x64:", "\n  build-linux-x64:");
        var releaseLinux = ExtractSection(releaseYaml, "\n  build-linux-x64:", "\n  build-macos:");

        foreach (var (name, section) in new[]
        {
            ("build.yml", buildYaml),
            ("avalonia.yml", avaloniaYaml),
            ("release.yml build-windows-x64", releaseWin),
            ("release.yml build-linux-x64", releaseLinux)
        })
        {
            int spirvIdx = section.IndexOf("uses: ./.github/actions/setup-spirv-tools", StringComparison.Ordinal);
            int runTestsIdx = section.IndexOf("- name: Run Tests", StringComparison.Ordinal);
            Assert.True(
                spirvIdx >= 0 && runTestsIdx > spirvIdx,
                $"{name} must invoke ./.github/actions/setup-spirv-tools before Run Tests.");
        }

        foreach (var (name, section) in new[]
        {
            ("avalonia.yml", avaloniaYaml),
            ("release.yml build-linux-x64", releaseLinux)
        })
        {
            int stageFfmpegIdx = section.IndexOf("--stage-ffmpeg-only", StringComparison.Ordinal);
            int runTestsIdx = section.IndexOf("- name: Run Tests", StringComparison.Ordinal);
            Assert.True(
                stageFfmpegIdx >= 0 && runTestsIdx > stageFfmpegIdx,
                $"{name} must run --stage-ffmpeg-only before Run Tests.");

            var runTestsSection = ExtractSection(section, "- name: Run Tests", "\n      - name:");
            Assert.Contains(
                "ASSETSTUDIO_FFMPEG_DIR:",
                runTestsSection,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CiWorkflows_IncludeReproducibleVisualRegressionGateAndArtifactUpload()
    {
        var buildYaml = ReadRepoFile(".github", "workflows", "build.yml");
        var avaloniaYaml = ReadRepoFile(".github", "workflows", "avalonia.yml");
        var macosYaml = ReadRepoFile(".github", "workflows", "macos.yml");
        AssertBasicYamlIntegrity(buildYaml, "build.yml");
        AssertBasicYamlIntegrity(avaloniaYaml, "avalonia.yml");
        AssertBasicYamlIntegrity(macosYaml, "macos.yml");

        Assert.Contains("Category=VisualRegression", buildYaml, StringComparison.Ordinal);
        Assert.Contains("visual-regression-artifacts-windows", buildYaml, StringComparison.Ordinal);
        Assert.Contains("Category=VisualRegressionHeadless", avaloniaYaml, StringComparison.Ordinal);
        Assert.Contains("visual-regression-artifacts-linux", avaloniaYaml, StringComparison.Ordinal);
        Assert.Contains("Category=VisualRegressionHeadless", macosYaml, StringComparison.Ordinal);
    }
}
