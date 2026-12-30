using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class GlesInspectionPreviewTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> Requests()
    {
        yield return ["NoFragment"];
        if (Environment.GetEnvironmentVariable("ASSETSTUDIO_EGL_DRIVER") is { Length: > 0 } driver)
            yield return [driver];
    }

    [Theory]
    [MemberData(nameof(Requests))]
    [Trait("Category", "Graphics")]
    public void ContextAndReadbackAreRequiredForTheRequestedDriver(string request)
    {
        var input = ShaderInspectionRouteTests.Graphics();
        if (request == "NoFragment")
        {
            var missing = input with { Program = input.Program! with { Stages = [input.Program.Vertex!] } };
            Assert.Throws<InvalidDataException>(() =>
                GlesInspectionPreview.Render(missing, new(GlslEsProfile.Es300, EglDriver.Native), default));
            output.WriteLine("Negative case only. Select ASSETSTUDIO_EGL_DRIVER=Native, AngleD3D11 or AngleVulkan for device execution.");
        }
        else
        {
            var driver = Enum.Parse<EglDriver>(request);
            Assert.True(Enum.IsDefined(driver));
            if (Environment.GetEnvironmentVariable("ASSETSTUDIO_EGL_LIBRARY") is { Length: > 0 } path)
            {
                Assert.True(Path.IsPathFullyQualified(path));
                NativeLibrary.Load(path, typeof(GlesInspectionPreviewTests).Assembly,
                    DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories);
            }
            var profile = new EglInspectionProfile(driver == EglDriver.AngleD3D11 ? GlslEsProfile.Es300 : GlslEsProfile.Es310, driver);
            var result = GlesInspectionPreview.Render(input, profile, default);
            Assert.Contains("OpenGL ES", result.Context, StringComparison.Ordinal);
            Assert.Equal(new[] { 0, 2 }, result.Colors.Keys.Order());
            foreach (var (slot, frame) in result.Colors)
            {
                Assert.Equal(8, frame.Width);
                Assert.Equal(8, frame.Height);
                Assert.Equal(64 * 4, frame.RgbaPixels.Length);
                byte[] expected = slot == 0 ? [255, 0, 0, 255] : [0, 255, 0, 255];
                for (int offset = 0; offset < frame.RgbaPixels.Length; offset += 4)
                    Assert.True(expected.AsSpan().SequenceEqual(frame.RgbaPixels.AsSpan(offset, 4)));
            }
            output.WriteLine(result.Context + result.Diagnostics);
            var report = ShaderInspectionRouteTests.SampleReport();
            var kernel = report.Variants[0].KernelParents[0].UniqueVariants[0];
            var compute = ShaderInspectionCatalog.Compute("Grid", 0, 0, kernel) with { Entry = "main", ComputeReport = report };
            const string words = "0,1,7,15,0x12345678,0xAABBCCDD";
            if (profile.Language == GlslEsProfile.Es310)
            {
                var dispatch = GlesInspectionPreview.Dispatch(compute, profile, "4", words, default);
                Assert.EndsWith("[1, 4, 22, 46, 305419896, 2864434397]", dispatch.Diagnostics, StringComparison.Ordinal);
                output.WriteLine(dispatch.Context + dispatch.Diagnostics);
            }
            else
                Assert.Throws<NotSupportedException>(() => GlesInspectionPreview.Dispatch(compute, profile, "4", words, default));
        }
    }
}
