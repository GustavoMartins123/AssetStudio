using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

// Pipeline tests own a temporary device. Only the explicit dispatch command submits a kernel.
internal sealed class ShaderInspectionProbe
{
    private readonly object _gate = new();
    private Task<string>? _inFlight;
    private readonly ComputeValidation _validation = new();

    internal Task<string> TestAsync(InspectionInput input, ShaderTranslationPolicy? policy, string ready, CancellationToken token)
    {
        var route = GraphicsRouting.Current.WithPolicy(policy) with { Token = token };
        if (policy.HasValue && route.Policy != policy)
            throw new InvalidOperationException($"The diagnostic environment requires {route.Policy}.");
        return RunOnce(() => Test(input, route, ready, token), token);
    }

    internal static (int Count, int Changed, int Maximum) CompareFrames(ShaderPreviewFrame original,
        ShaderPreviewFrame translated, CancellationToken token)
    {
        if (original.Width != translated.Width || original.Height != translated.Height ||
            original.Width <= 0 || original.Height <= 0 || original.RgbaPixels.Length != translated.RgbaPixels.Length ||
            checked(original.Width * original.Height * 4) != original.RgbaPixels.Length)
            throw new InvalidDataException("Expected two complete RGBA8 frames of the same size.");
        var first = original.RgbaPixels.AsSpan();
        var second = translated.RgbaPixels.AsSpan();
        int changed = 0, maximum = 0;
        int pitch = original.Width * 4;
        for (int row = 0; row < first.Length; row += pitch)
        {
            token.ThrowIfCancellationRequested();
            if (first.Slice(row, pitch).SequenceEqual(second.Slice(row, pitch))) continue;
            for (int pixel = row; pixel < row + pitch; pixel += 4)
            {
                int delta = 0;
                for (int channel = pixel; channel < pixel + 4; channel++)
                    delta = Math.Max(delta, Math.Abs(first[channel] - second[channel]));
                if (delta > 0) changed++;
                maximum = Math.Max(maximum, delta);
            }
        }
        return (first.Length / 4, changed, maximum);
    }

    internal Task<string> DispatchAsync(InspectionInput input, string groups, string data, CancellationToken token)
    {
        var route = GraphicsRouting.Current with { Token = token };
        return RunOnce(() => ShaderInspectionCompute.Dispatch(input, route, groups, data, _validation, token), token);
    }

    private Task<string> RunOnce(Func<string> operation, CancellationToken token)
    {
        lock (_gate)
        {
            if (_inFlight is { IsCompleted: false })
                throw new InvalidOperationException("The previous device probe is still completing.");
            _inFlight = Task.Run(operation, token);
            return _inFlight;
        }
    }

    private static string Test(InspectionInput input, GraphicsRoute route, string ready, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var scope = GraphicsRouting.Push(route);
        var factory = ShaderPreviewRendererFactory.Default;
        var decision = route.Decide(input.Format == ShaderIrFormat.SpirV, available: route.Backend ?? factory.PreferredBackend)
            .EnsureSupported();
        using var selection = GraphicsRouting.Push(route with { Backend = decision.Backend });
        var compute = input.Stage == ShaderStageKind.Compute ? Compute(input) : null;
        var graphics = compute == null ? Graphics(input, forProbe: true) : null;
        token.ThrowIfCancellationRequested();
        using var device = factory.CreateDevice();
        if (device.BackendKind != decision.Backend)
            throw new InvalidOperationException($"Requested {decision.Backend}, opened {device.BackendKind}.");
        using var context = device.EnterContextScope();
        token.ThrowIfCancellationRequested();
        if (compute != null)
        {
            if (!device.Capabilities.SupportsCompute)
                throw new NotSupportedException($"{device.BackendName} cannot execute compute.");
            var handle = device.CreateComputePipeline(compute);
            if (!handle.IsValid) throw new InvalidOperationException("Invalid compute pipeline.");
            device.DestroyComputePipeline(handle);
        }
        else
        {
            if (graphics!.EffectiveColorTargetCount > device.Capabilities.MaxColorAttachments)
                throw new NotSupportedException($"The pass requires {graphics.EffectiveColorTargetCount} color attachments.");
            var handle = device.CreateGraphicsPipeline(graphics);
            if (!handle.IsValid) throw new InvalidOperationException("Invalid graphics pipeline.");
            device.DestroyGraphicsPipeline(handle);
        }
        token.ThrowIfCancellationRequested();
        var result = route.LastExecution;
        if (route.Policy == ShaderTranslationPolicy.Require && result is not { Translated: true, Rejected: false })
            throw new InvalidOperationException("No independent translation was confirmed by the device.");
        string details = result == null ? "" : $" · {result.Origin} → {result.Profile} · {result.Program}";
        return $"{route.Policy} · {device.BackendName} · {ready}{details}" +
            (result?.Reason is { Length: > 0 } reason ? $" · {reason}" : "");
    }

    internal static PreviewComputePipelineDesc Compute(InspectionInput input)
    {
        if (input.ComputeReport == null || input.Kernel == null)
            throw new InvalidOperationException("No serialized compute variant selected.");
        var kernel = SerializedComputeShaderPreview.PrepareSelection(input.ComputeReport, input.Kernel);
        var stage = kernel.Stage;
        if (kernel.IrFormat == ShaderIrFormat.SpirV)
        {
            var name = input.Entry ?? stage.EntryPoint;
            var query = PreviewSpirv.Resolve(stage.Bytecode, name, ShaderPreviewProgramKind.Compute,
                ShaderContentDigest.Compute(stage.Bytecode), ShaderArtifactShareHub.Default, input.Overrides);
            var size = query.Interface.WorkgroupSize;
            if (size.Length != 3 || size.Any(static axis => axis == 0))
                throw new InvalidDataException($"Invalid size for kernel '{name}'.");
            kernel = kernel with
            {
                Stage = stage with { EntryPoint = name },
                ThreadsX = size[0], ThreadsY = size[1], ThreadsZ = size[2]
            };
        }
        return new(kernel, SpecializationConstants: input.Overrides);
    }

    internal static PreviewGraphicsPipelineDesc Graphics(InspectionInput input, bool forProbe)
    {
        var program = input.Program ?? throw new InvalidOperationException("No linked graphics program selected.");
        if (program.Vertex == null || program.Fragment == null)
            throw new InvalidDataException("A linked vertex and fragment pair is required.");
        if (program.Stages.Any(s => s.Format is not (ShaderIrFormat.Dxbc or ShaderIrFormat.Dxil or ShaderIrFormat.SpirV)))
            throw new NotSupportedException("This pipeline test requires DXBC, DXIL or SPIR-V stages.");
        var vertex = Stage(program.Vertex);
        var fragment = Stage(program.Fragment);
        int targets = forProbe ? ShaderPreviewRenderer.CountPixelColorTargets(fragment, input.Overrides) : 0;
        bool depthOnly = targets == 0 && program.Fragment.Format == ShaderIrFormat.SpirV;
        return new(vertex, fragment, new ShaderPreviewState(),
            forProbe ? ShaderPreviewRenderer.ExtractVertexAttributes(vertex, usesSecondaryUv: true, uiElements: false, input.Overrides) : [],
            ShaderPreviewRenderer.VertexStride,
            program.Geometry == null ? null : Stage(program.Geometry),
            program.Hull == null ? null : Stage(program.Hull),
            program.Domain == null ? null : Stage(program.Domain),
            DepthOnly: depthOnly, ColorTargetCount: depthOnly ? 0 : Math.Max(1, targets),
            SpecializationConstants: input.Overrides);

        ShaderPreviewStage Stage(ExtractedShaderStageIr stage) => new(stage.Payload, stage.Buffers, stage.Textures)
        {
            EntryPoint = stage.Stage == input.Stage && stage.Format == ShaderIrFormat.SpirV
                ? input.Entry ?? stage.EntryPoint : stage.EntryPoint,
            VertexChannels = stage.VertexChannels, StructuredBuffers = stage.StructuredBuffers,
            InlineSamplers = stage.InlineSamplers, Uavs = stage.Uavs, GpuProgramType = stage.GpuProgramType,
            SpecializationConstants = stage.SpecializationConstants, LocalKeywords = stage.LocalKeywords,
            GlobalKeywords = stage.GlobalKeywords, ShaderRequirements = stage.ShaderRequirements
        };
    }
}
