using System;
using System.Buffers.Binary;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class CliObjectExportTests : IDisposable
{
    private const string Cab = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const string Root = "1937407742484253533";
    private const string Clip = "-5925461301914238921";
    private static string Fixture => UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
    private readonly string temp = Directory.CreateTempSubdirectory("assetstudio-cli-object-").FullName;
    private string Output => Path.Combine(temp, "output");

    private int Run(params string[] args)
    {
        using var log = new StringWriter();
        int exit = CliRunner.Run(args.Concat(new[] { "--no-local-profiles", "--no-decompression-cache" }).ToArray(), log, log);
        Assert.True(exit == CliRunner.ExitSuccess, log.ToString());
        return exit;
    }

    private void Export(string mode, string id, params string[] options) =>
        Run(new[] { "export-object", Fixture, mode, "--file", Cab, "--path-id", id, "--output", Output }.Concat(options).ToArray());

    [Fact]
    public void MipmapsWriteEveryDeclaredLevel()
    {
        Export("mipmaps", "5246637078146430652");
        using var json = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(Output, "*.json").Single()));
        var images = Directory.GetFiles(Output, "*.png");
        Assert.True(images.Length > 1);
        Assert.Equal(json.RootElement.GetProperty("declaredMipCount").GetInt32(), images.Length);
    }

    [Fact]
    public void AtlasExportsPackedSpritesAndManifest()
    {
        Run("export-object", UnityFixtureCorpus.File("6000.5/StandaloneWindows64/sprites"), "atlas",
            "--file", "CAB-a16ea31b80f3996fc0c4193e6011c5f2", "--path-id", "5042989902975013176", "--output", Output);
        Assert.NotEmpty(Directory.GetFiles(Output, "*.png"));
        Assert.Single(Directory.GetFiles(Output, "*_manifest.json"));
    }

    [Theory]
    [InlineData("exr", 20000630)]
    [InlineData("tiff", 0x002a4949)]
    public void HdrExportsSerializedFloatTexture(string mode, int signature)
    {
        var tex = FormatsAndCliTests.BuildTexture2DBinary("hdr", 1, 1, TextureFormat.RGBAFloat,
            new[] { -1f, 2.5f, 0f, 1f }.SelectMany(BitConverter.GetBytes).ToArray());
        string source = Path.Combine(temp, "hdr.assets");
        File.WriteAllBytes(source, FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1",
            new[] { (1L, (int)ClassIDType.Texture2D, tex, false) }));
        Run("export-object", source, mode, "--file", "hdr.assets", "--path-id", "1", "--output", Output);
        Assert.Equal(signature, BinaryPrimitives.ReadInt32LittleEndian(File.ReadAllBytes(Directory.GetFiles(Output).Single())));
    }

    [Fact]
    public void RawAndDumpReadSelectedSerializedObject()
    {
        Export("raw", "6536223139857824099");
        var raw = File.ReadAllBytes(Path.Combine(Output, "object.bin"));
        Assert.Equal(76, raw.Length);
        Assert.Equal("notes", Encoding.UTF8.GetString(raw, 4, 5));
        var dump = Path.Combine(temp, "dump");
        Run("export-object", Fixture, "dump", "--file", Cab, "--path-id", "6536223139857824099", "--output", dump);
        Assert.Contains("notes", File.ReadAllText(Path.Combine(dump, "object.txt")));
    }

    [Fact]
    public void BundleExtractionWritesSerializedFileAndResourceStream()
    {
        Run("extract-bundle", Fixture, "--output", Output);
        Assert.True(File.Exists(Path.Combine(Output, "fixture_unpacked", Cab)));
        Assert.NotEmpty(Directory.GetFiles(Output, "*.resS", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("scene-glb")]
    [InlineData("merge-glb")]
    [InlineData("split-glb")]
    public void HierarchyExportsGlbWithSelectedAnimation(string mode)
    {
        if (mode == "scene-glb") Export(mode, Root);
        else Export(mode, Root, "--clip", Cab, Clip);
        byte[] glb = File.ReadAllBytes(Directory.GetFiles(Output, "*.glb").Single());
        Assert.Equal("glTF", Encoding.ASCII.GetString(glb, 0, 4));
        using var json = JsonDocument.Parse(glb.AsMemory(20, BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12))));
        Assert.True(json.RootElement.GetProperty("nodes").GetArrayLength() > 1);
        if (mode != "scene-glb")
            Assert.Contains(json.RootElement.GetProperty("animations").EnumerateArray(), a => a.GetProperty("name").GetString() == "fixture_move");
    }

    [Theory]
    [InlineData("prefab")]
    [InlineData("unitypackage")]
    public async Task CliExecutableExportsPrefabWithHierarchyAndReferences(string mode)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "AssetStudio.CLI.exe" : "AssetStudio.CLI"))
        {
            UseShellExecute = false,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "export-object", Fixture, mode, "--file", Cab, "--path-id", Root,
            "--material", Cab, "6870802820410144989", "--texture", Cab, "364381391042425936",
            "--dependency", Cab, "--output", Output, "--no-local-profiles", "--no-decompression-cache" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
        Assert.Single(Directory.GetFiles(Output, "tex_npot.png", SearchOption.AllDirectories));
        Assert.Single(Directory.GetFiles(Output, "*Font*Material*.mat", SearchOption.AllDirectories));
        var prefab = Directory.GetFiles(Output, "*.prefab", SearchOption.AllDirectories).Single();
        Assert.Contains("FixtureRoot", File.ReadAllText(prefab));
        Assert.True(File.Exists(prefab + ".meta"));
        Assert.DoesNotContain(".assetstudio-", File.ReadAllText(Path.Combine(Output, "ExportManifest.json")));
        if (mode == "unitypackage")
        {
            var package = UnityPackageExporterService.InspectUnityPackage(Path.Combine(Output, "prefab.unitypackage"));
            Assert.True(package.IsValid, package.ErrorMessage);
            Assert.Contains(package.Pathnames, p => p.EndsWith(".prefab", StringComparison.Ordinal));
            Assert.Contains(package.Pathnames, p => p.EndsWith("tex_npot.png", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("scene-glb")]
    [InlineData("merge-glb")]
    [InlineData("split-glb")]
    public void ExplicitSceneAssetsAreEmbeddedInGlb(string mode)
    {
        Export(mode, Root, "--material", Cab, "6870802820410144989", "--texture", Cab, "364381391042425936",
            "--dependency", Cab);
        var glb = File.ReadAllBytes(Directory.GetFiles(Output, "*.glb").Single());
        using var json = JsonDocument.Parse(glb.AsMemory(20, BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12))));
        Assert.Contains(json.RootElement.GetProperty("materials").EnumerateArray(), m => m.GetProperty("name").GetString() == "Font Material");
        Assert.Contains(json.RootElement.GetProperty("images").EnumerateArray(), i =>
            i.GetProperty("name").GetString() == "tex_npot" && i.TryGetProperty("bufferView", out _));
    }

    [Fact]
    public void AdditionalSerializedFileAppearsInSceneManifest()
    {
        const string dependency = "another.assets";
        var inputs = Directory.CreateDirectory(Path.Combine(temp, "inputs")).FullName;
        File.Copy(Fixture, Path.Combine(inputs, "fixture"));
        var payload = FormatsAndCliTests.BuildTexture2DBinary("explicit_texture", 1, 1, TextureFormat.RGBA32,
            new byte[] { 1, 2, 3, 255 });
        File.WriteAllBytes(Path.Combine(inputs, dependency), FormatsAndCliTests.BuildSerializedFileWithObjects(
            "2021.3.16f1", new[] { (1L, (int)ClassIDType.Texture2D, payload, false) }));
        Run("export-object", inputs, "scene-glb", "--file", Cab, "--path-id", Root, "--output", Output,
            "--dependency", dependency, "--texture", dependency, "1");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Output, "scene.manifest.json")));
        Assert.Contains(manifest.RootElement.GetProperty("resolvedDependencies").EnumerateArray(),
            file => file.GetString() == dependency);
    }

    [Theory]
    [InlineData("--texture", "6870802820410144989")]
    [InlineData("--material", "364381391042425936")]
    [InlineData("--dependency", "missing.assets")]
    public void InvalidSceneSelectionLeavesDestinationAbsent(string option, string value)
    {
        using var log = new StringWriter();
        var selection = option == "--dependency" ? new[] { option, value } : new[] { option, Cab, value };
        var args = new[] { "export-object", Fixture, "scene-glb", "--file", Cab, "--path-id", Root,
            "--output", Output, "--no-local-profiles", "--no-decompression-cache" };
        Assert.Equal(CliRunner.ExitRuntimeError, CliRunner.Run(args.Concat(selection).ToArray(), log, log));
        Assert.False(Directory.Exists(Output));
    }

    public void Dispose() => Directory.Delete(temp, recursive: true);
}
