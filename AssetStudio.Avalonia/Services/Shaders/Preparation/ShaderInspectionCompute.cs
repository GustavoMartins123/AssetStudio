using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

internal static class ShaderInspectionCompute
{
    internal static string Dispatch(InspectionInput input, GraphicsRoute route, string groupsText, string wordsText,
        ComputeValidation validation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!uint.TryParse(groupsText, NumberStyles.None, CultureInfo.InvariantCulture, out uint groups) || groups == 0)
            throw new InvalidDataException("Enter a positive group count for X.");
        if (input.Format != ShaderIrFormat.SpirV)
            throw new NotSupportedException("The interactive buffer preview requires a SPIR-V compute entry.");
        using var session = GraphicsRouting.Push(route);
        var factory = ShaderPreviewRendererFactory.Default;
        var desc = ShaderInspectionProbe.Compute(input);
        var words = ParseWords(wordsText);
        var output = Validate(desc, groups, words.Length, token);
        token.ThrowIfCancellationRequested();
        var bytes = MemoryMarshal.AsBytes(words.AsSpan());
        var identity = DevicePipelineRoute.Compute(route, route.Backend ?? ShaderPreviewBackendKind.Vulkan, desc);
        var request = new ComputeValidation.Experiment(identity.Program, identity.Stage, groups, desc.Kernel.ThreadsX,
            output.Slot, ShaderContentDigest.Compute(bytes));
        var prior = route.Policy == ShaderTranslationPolicy.Automatic ? validation.Allowed(request, route.Backend) : null;
        var decision = route.Decide(true, available: route.Backend ?? factory.PreferredBackend, validatedTranslation: prior.HasValue);
        if (decision.Rejected && route.Policy == ShaderTranslationPolicy.Automatic && route.Error == null)
            throw new NotSupportedException("For automatic compute, first run this input on Vulkan and verify it with required translation on the target device.");
        decision.EnsureSupported();
        using var scope = GraphicsRouting.Push(route with { Backend = decision.Backend,
            VerifiedComputeProgram = prior.HasValue ? identity.Program : null });
        using var device = factory.CreateDevice();
        if (device.BackendKind != decision.Backend || !device.Capabilities.SupportsCompute ||
            device is not IPreviewComputeReadback transfer)
            throw new NotSupportedException($"{device.BackendName} cannot run this buffer preview.");
        using var context = device.EnterContextScope();
        var hardware = ComputeValidation.Identify(device);
        if (prior is { } expected && expected != hardware)
        {
            validation.Invalidate(hardware.Backend);
            throw new NotSupportedException("Device capabilities changed. Repeat the compute comparison.");
        }
        transfer.ValidateComputeRange(groups, desc.Kernel.ThreadsX, bytes.Length);
        token.ThrowIfCancellationRequested();
        var pipeline = device.CreateComputePipeline(desc);
        if (!pipeline.IsValid) throw new InvalidOperationException("Invalid compute pipeline.");
        try
        {
            var pipelineRecord = route.Executions.Find(device.BackendKind, identity.Program, identity.Stage);
            if (pipelineRecord == null || pipelineRecord.Backend != device.BackendKind || pipelineRecord.Rejected ||
                (route.Policy == ShaderTranslationPolicy.Require || prior.HasValue) && !pipelineRecord.Translated)
                throw new NotSupportedException("The requested compute pipeline was not confirmed.");
            token.ThrowIfCancellationRequested();
            var buffer = device.CreateComputeBuffer(words.Length, sizeof(uint));
            try
            {
                transfer.WriteComputeBuffer(buffer, bytes);
                device.ClearBindings();
                device.BindComputePipeline(pipeline);
                device.SetComputeOutput(output.Slot, buffer);
                token.ThrowIfCancellationRequested();
                validation.BeginSubmission(request, hardware);
                device.Dispatch(groups, 1, 1);
                device.ClearBindings();
                var readback = transfer.ReadComputeBuffer(buffer);
                token.ThrowIfCancellationRequested();
                if (readback.Length != bytes.Length)
                    throw new InvalidDataException("Incomplete compute readback. The kernel was already submitted.");
                var values = MemoryMarshal.Cast<byte, uint>(readback.AsSpan());
                int written = checked((int)(groups * desc.Kernel.ThreadsX));
                if (!values[written..].SequenceEqual(words.AsSpan(written)))
                    throw new InvalidDataException("The kernel changed data beyond the dispatch extent.");
                var report = new StringBuilder($"{device.BackendName} · {pipelineRecord.Profile} · {desc.Kernel.Stage.EntryPoint} · " +
                    $"{groups} × {desc.Kernel.ThreadsX} · {output.Name}[{output.Slot}] = [");
                for (int i = 0; i < values.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (i != 0) report.Append(", ");
                    report.Append(values[i]);
                }
                token.ThrowIfCancellationRequested();
                validation.Observe(request, hardware, pipelineRecord.Translated, ShaderContentDigest.Compute(readback));
                if (prior.HasValue) report.Insert(0, "Automatic · Vulkan reference verified · ");
                return report.Append(']').ToString();
            }
            finally { device.DestroyComputeBuffer(buffer); }
        }
        finally { device.DestroyComputePipeline(pipeline); }
    }

    internal static uint[] ParseWords(string text)
    {
        int count = checked(1 + text.AsSpan().Count(','));
        _ = checked(count * sizeof(uint));
        var words = new uint[count];
        int index = 0;
        foreach (var range in text.AsSpan().Split(','))
        {
            var field = text.AsSpan()[range].Trim();
            bool hex = field.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (!uint.TryParse(hex ? field[2..] : field, hex ? NumberStyles.HexNumber : NumberStyles.None,
                CultureInfo.InvariantCulture, out words[index++]))
                throw new InvalidDataException("Expected comma-separated UInt32 words in decimal or hexadecimal.");
        }
        return words;
    }

    internal static ShaderPreviewComputeOutput Validate(PreviewComputePipelineDesc desc, uint groups, int wordCount,
        CancellationToken token)
    {
        var kernel = desc.Kernel;
        var stage = kernel.Stage;
        if (kernel.ThreadsX == 0 || kernel.ThreadsY != 1 || kernel.ThreadsZ != 1 ||
            groups == 0 || wordCount <= 0 || (ulong)groups * kernel.ThreadsX > (ulong)wordCount)
            throw new InvalidDataException("One-dimensional dispatch requires at least one word per invocation.");
        if (kernel.Outputs.Length != 1 || kernel.Outputs[0] is not
            { Kind: ShaderPreviewComputeBufferKind.RWStructuredBuffer, HasCounter: false, Dimension: null } output ||
            stage.StructuredBuffers.Length != 0 || stage.Buffers.Length != 0 || stage.Textures.Length != 0 ||
            kernel.Counters.Length != 0 || kernel.IndirectArgsBuffers.Length != 0)
            throw new NotSupportedException("The buffer preview needs one writable structured buffer and no other resources.");
        var dispatch = new ShaderPreviewDispatch(kernel, checked(groups * kernel.ThreadsX), 1)
        {
            ComputeBuffers = new Dictionary<string, ShaderPreviewComputeBuffer>
            {
                [output.Name] = new(output.Name, wordCount, sizeof(uint))
            }
        };
        ComputeShaderRules.ValidateDispatch(dispatch, static (op, _) =>
            ComputeShaderRules.ValidateStructuredBufferInputs(op, new HashSet<ShaderPreviewComputeBuffer>()), [], [], 0);
        var query = PreviewSpirv.Resolve(stage.Bytecode, stage.EntryPoint, ShaderPreviewProgramKind.Compute,
            ShaderContentDigest.Compute(stage.Bytecode), ShaderArtifactShareHub.Default, desc.SpecializationConstants);
        var resources = query.Interface.Resources.Where(static r => r.Usage != ShaderUsage.Declared).ToArray();
        if (resources.Length != 1 || resources[0] is not { Kind: ResourceKind.StorageBuffer, Set: { } set,
            Binding: { } binding, Layout.Fields.Length: 1 } buffer || buffer.Access == ShaderAccess.Read ||
            DeviceShaderSource.Pack(set, binding) != output.Slot)
            throw new InvalidDataException("The Unity binding does not match a single writable SPIR-V storage buffer.");
        var field = buffer.Layout.Fields[0];
        var array = query.Program.Definition(field.TypeId);
        if (field.Offset != 0 || field.ArrayStride != sizeof(uint) || array.Op != 29 ||
            query.Program.Definition(array[1]) is not { Op: 21 } scalar || scalar[1] != 32 || scalar[2] != 0)
            throw new NotSupportedException("The buffer element must be an unsigned 32-bit scalar with stride 4.");
        ProveBounds(query, buffer.Id, token);
        return output;
    }

    // SPIR-V 1.6, GlobalInvocationId, OpCompositeExtract and OpAccessChain. Only the X lane is
    // bounded by this editor's one-dimensional input. Reject other offsets, aliases and control flow.
    private static void ProveBounds(ShaderQuery query, uint buffer, CancellationToken token)
    {
        var inputs = query.Interface.Inputs.Where(static v => v.Usage == ShaderUsage.Used).ToArray();
        if (inputs.Length != 1 || inputs[0].BuiltIn != 28 || query.Functions.Length != 1)
            throw new NotSupportedException("Expected one kernel indexed by GlobalInvocationId.x.");
        var ids = new HashSet<uint>();
        var lanes = new HashSet<uint>();
        var pointers = new HashSet<uint>();
        bool written = false;
        foreach (var op in query.Functions[0].Instructions)
        {
            token.ThrowIfCancellationRequested();
            switch (op.Op)
            {
                case 61 when op[2] == inputs[0].Id: ids.Add(op[1]); break;
                case 81 when op.Count == 4 && ids.Contains(op[2]) && op[3] == 0: lanes.Add(op[1]); break;
                case 65 or 66 when op.Count == 5 && op[2] == buffer && query.Constant(op[3]) == 0 && lanes.Contains(op[4]):
                    pointers.Add(op[1]); break;
                case 61 when pointers.Contains(op[2]): break;
                case 62 when pointers.Contains(op[0]): written = true; break;
                case 0 or 8 or 54 or 56 or 248 or 253 or 317 or 128 or 130 or 132 or 197 or 198 or 199 or 200: break;
                default: throw new NotSupportedException($"Unproven buffer access or operation {op.Op} at word {op.Word}.");
            }
        }
        if (!written) throw new InvalidDataException("No bounded buffer write in this kernel.");
    }
}
