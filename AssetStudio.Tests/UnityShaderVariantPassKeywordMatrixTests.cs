#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;
using Xunit;

namespace AssetStudio.Tests;

/// <summary>
/// Executable coverage matrix for the serialized shader graph found in the
/// committed Unity and Tuanjie fixtures.  The assertions deliberately inspect
/// the serialized passes and variant records instead of synthetic shader data.
/// </summary>
public sealed class UnityShaderVariantPassKeywordMatrixTests
{
    public static IEnumerable<object[]> RealFixtures()
    {
        yield return Case("2019.4/fixture/StandaloneWindows64/lz4/fixture", false,
            ShaderCompilerPlatform.D3D11);
        yield return Case("2020.3/fixture/StandaloneWindows64/lz4/fixture", false,
            ShaderCompilerPlatform.D3D11);
        yield return Case("2021.3/fixture/StandaloneWindows64/lz4/fixture", true,
            ShaderCompilerPlatform.D3D11);
        yield return Case("2022.3/fixture/StandaloneWindows64/lz4/fixture", true,
            ShaderCompilerPlatform.D3D11);
        yield return Case("6000.0/fixture/StandaloneWindows64/lz4/fixture", true,
            ShaderCompilerPlatform.D3D11);
        yield return Case("6000.3/fixture/StandaloneWindows64/lz4/fixture", true,
            ShaderCompilerPlatform.D3D11);
        yield return Case("6000.5/fixture/StandaloneWindows64/lz4/fixture", true,
            ShaderCompilerPlatform.D3D11);
        yield return Case("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture", true,
            ShaderCompilerPlatform.D3D11, ShaderCompilerPlatform.D3D12);
        yield return Case("2022.3/fixture/Android/lz4/fixture", true,
            ShaderCompilerPlatform.Vulkan, ShaderCompilerPlatform.GLES3Plus);
        yield return Case("6000.5/fixture/Android/lz4/fixture", true,
            ShaderCompilerPlatform.Vulkan, ShaderCompilerPlatform.GLES3Plus);
        yield return Case("2022.3/fixture/StandaloneLinux64/lz4/fixture", true,
            ShaderCompilerPlatform.OpenGLCore, ShaderCompilerPlatform.Vulkan);
        yield return Case("Tuanjie/2022.3.62t19/lz4/fixture", true,
            ShaderCompilerPlatform.D3D11);
    }

    [Theory]
    [MemberData(nameof(RealFixtures))]
    public void RealFixture_ShaderGraph_PreservesVariantsPassesAndKeywordIndices(
        string fixturePath,
        bool modernKeywordTable,
        ShaderCompilerPlatform[] expectedPlatforms)
    {
        string source = fixturePath.StartsWith("Tuanjie/", StringComparison.Ordinal)
            ? Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests",
                "Fixtures", fixturePath.Replace('/', Path.DirectorySeparatorChar))
            : UnityFixtureCorpus.File(fixturePath);
        Assert.True(File.Exists(source), $"Shader fixture missing: {fixturePath}");

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(source);
        var shaders = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.NotEmpty(shaders);

        bool sawKeywordName = false;
        bool sawPlayerVariant = false;
        bool sawPassVariant = false;
        foreach (var shader in shaders)
        {
            foreach (var platform in expectedPlatforms)
                Assert.Contains(platform, shader.platforms);

            var form = shader.m_ParsedForm;
            Assert.NotNull(form);
            Assert.NotEmpty(form!.m_SubShaders);
            var keywordNames = form.m_KeywordNames ?? Array.Empty<string>();
            Assert.Equal(keywordNames.Length, keywordNames.Distinct(StringComparer.Ordinal).Count());
            if (keywordNames.Length > 0)
                sawKeywordName = true;

            foreach (var subShader in form.m_SubShaders)
            {
                Assert.NotEmpty(subShader.m_Passes);
                foreach (var pass in subShader.m_Passes)
                {
                    var programs = new[]
                    {
                        pass.progVertex, pass.progFragment, pass.progGeometry,
                        pass.progHull, pass.progDomain
                    };
                    int subProgramCount = programs.Sum(static p => p.m_SubPrograms.Length);
                    int playerProgramCount = programs.Sum(static p =>
                        p.m_PlayerSubPrograms.Sum(static tier => tier.Length));
                    Assert.True(subProgramCount + playerProgramCount > 0,
                        $"{shader.m_Name}/{pass.m_Name} has no serialized variant program");
                    sawPassVariant = true;
                    sawPlayerVariant |= playerProgramCount > 0;

                    foreach (var program in programs)
                    {
                        foreach (var variant in program.m_SubPrograms)
                            AssertKeywordIndices(shader, keywordNames, variant.m_KeywordIndices,
                                fixturePath, pass.m_Name);
                        foreach (var tier in program.m_PlayerSubPrograms)
                            foreach (var variant in tier)
                                AssertKeywordIndices(shader, keywordNames, variant.m_KeywordIndices,
                                    fixturePath, pass.m_Name);
                    }
                }
            }
        }

        Assert.True(sawPassVariant);
        if (modernKeywordTable)
        {
            Assert.True(sawKeywordName, $"{fixturePath} did not expose a Unity keyword table");
            Assert.True(sawPlayerVariant, $"{fixturePath} did not expose player shader variants");
        }

        // Material keyword sets are real serialized inputs to the variant
        // selector.  Keep valid and invalid sets disjoint for every fixture.
        foreach (var handle in manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material).Take(32))
        {
            var material = Assert.IsType<Material>(manager.ResolveHandle(handle));
            var valid = material.m_ValidKeywords ?? Array.Empty<string>();
            var invalid = material.m_InvalidKeywords ?? Array.Empty<string>();
            Assert.All(valid, keyword => Assert.False(string.IsNullOrWhiteSpace(keyword)));
            Assert.All(invalid, keyword => Assert.False(string.IsNullOrWhiteSpace(keyword)));
            Assert.Empty(valid.Intersect(invalid, StringComparer.Ordinal));
        }
    }

    private static object[] Case(string fixturePath, bool modernKeywordTable,
        params ShaderCompilerPlatform[] expectedPlatforms) =>
        [fixturePath, modernKeywordTable, expectedPlatforms];

    private static void AssertKeywordIndices(Shader shader, string[] keywordNames,
        ushort[] indices, string fixturePath, string passName)
    {
        // Unity versions before 2021.2 do not serialize m_KeywordNames. Their
        // indices remain useful variant metadata but cannot be name-resolved.
        if (keywordNames.Length == 0)
            return;
        foreach (ushort index in indices)
            Assert.True(index < keywordNames.Length,
                $"{fixturePath}/{shader.m_Name}/{passName} references keyword index {index} " +
                $"outside table length {keywordNames.Length}");
    }
}
