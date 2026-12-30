using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;

namespace AssetStudio.Avalonia.ViewModels;

public sealed partial class ShaderPreviewViewModel
{
    internal ShaderPreviewFrame? TestedFrame { get; private set; }

    internal sealed record VariantSnapshot(ShaderPreviewScene Scene, ShaderPreviewCamera Camera, float Time, GraphicsRoute Route);

    internal VariantSnapshot? CaptureVariant(InspectionInput input) => CanTestVariant(input)
        ? new(_scene!, _camera, _time, GraphicsRouting.Current) : null;

    internal ShaderPreviewFrame? TakeTestedFrame()
    {
        var frame = TestedFrame;
        TestedFrame = null;
        return frame;
    }

    internal bool CanTestVariant(InspectionInput input) => IsActive && _scene is { HdrpLitPreview: null } scene &&
        input.Program != null && !scene.Operations.Any(o => o is ShaderPreviewDispatch) &&
        scene.Operations.OfType<ShaderPreviewDraw>().Any(d => Matches(d.Pass, input.Program));

    private static bool Matches(LegacyShaderPreviewPass pass, ExtractedMultiIrProgram program) =>
        pass.ShaderName == program.ShaderName && pass.PassName == program.PassName &&
        (pass.DiagnosticReport == null || pass.DiagnosticReport.SubShaderIndex == program.SubShaderIndex) &&
        (string.IsNullOrEmpty(program.LightMode) || pass.LightMode == program.LightMode);

    internal async Task<string> TestVariantAsync(VariantSnapshot snapshot, InspectionInput input,
        ShaderTranslationPolicy? policy, CancellationToken token)
    {
        TestedFrame = null;
        var (current, camera, time, session) = snapshot;
        if (!ReferenceEquals(_scene, current) || session.Generation != GraphicsRouting.Current.Generation)
            throw new InvalidOperationException("The active preview changed. Select the pass again.");
        var route = session.WithPolicy(policy) with { Token = token };
        if (policy.HasValue && policy != route.Policy)
            throw new InvalidOperationException($"The diagnostic environment requires {route.Policy}.");
        var result = await Task.Run(() =>
        {
            using var scope = GraphicsRouting.Push(route);
            var candidate = SelectProgram(current, input);
            token.ThrowIfCancellationRequested();
            using var renderer = ShaderPreviewRendererFactory.Default.Create(candidate);
            var frame = renderer.Render(camera, token, time);
            var desc = ShaderInspectionProbe.Graphics(input, forProbe: false);
            var id = DevicePipelineRoute.Graphics(route, renderer.BackendKind, desc);
            var record = route.Executions.Find(renderer.BackendKind, id.Program, id.Stage);
            if (record == null || record.Rejected || (route.Policy == ShaderTranslationPolicy.Require && !record.Translated))
                throw new InvalidOperationException(record?.Reason ?? "No matching pipeline was used for the selected program.");
            var digest = ShaderContentDigest.Compute(frame.RgbaPixels);
            return (frame, text: $"{route.Policy} · {input.Variant} · {renderer.BackendName} · {record.Origin} → {record.Profile} · {frame.Width} × {frame.Height} · RGBA {digest} {record.Reason}");
        }, token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed || !ReferenceEquals(_scene, current)) throw new OperationCanceledException(token);
        TestedFrame = result.frame;
        return result.text;
    }

    internal static ShaderPreviewScene SelectProgram(ShaderPreviewScene scene, InspectionInput input)
    {
        var program = input.Program ?? throw new InvalidOperationException("Missing linked variant.");
        var desc = ShaderInspectionProbe.Graphics(input, forProbe: false);
        var operations = scene.Operations.ToArray();
        LegacyShaderPreviewPass? selected = null;
        for (int i = 0; i < operations.Length; i++)
        {
            if (operations[i] is ShaderPreviewDispatch)
                throw new NotSupportedException("An inspection comparison cannot repeat a compute dispatch.");
            if (operations[i] is not ShaderPreviewDraw draw || !Matches(draw.Pass, program)) continue;
            if (selected != null) throw new InvalidOperationException("Multiple preview operations match the selected pass.");
            selected = draw.Pass with
            {
                Vertex = PreviewSpirv.PrepareSamplers(desc.Vertex, ShaderPreviewProgramKind.Vertex),
                Fragment = PreviewSpirv.PrepareSamplers(desc.Fragment!, ShaderPreviewProgramKind.Pixel),
                Geometry = desc.Geometry, Hull = desc.Hull, Domain = desc.Domain,
                Keywords = program.Keywords, Platform = program.Platform.ToString(), DiagnosticReport = null
            };
            if (PreviewSpirv.IsModule(selected.Vertex.Bytecode)) PreviewSpirv.ValidatePass(selected, input.Overrides);
            operations[i] = draw with { Pass = selected };
        }
        if (selected == null) throw new InvalidOperationException("No matching preview pass.");
        return scene with { Operations = operations, PreviewOverrides = input.Overrides, OverridePass = selected };
    }
}
