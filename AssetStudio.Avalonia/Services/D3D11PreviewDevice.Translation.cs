using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private readonly GraphicsRoute _route = GraphicsRouting.Current;
    private RegisterMap? _graphicsRegisters;
    private RegisterMap? _computeRegisters;
    bool IShaderPreviewDevice.TranslatesSpirvGraphics => _route.RequestsSource;
    bool IShaderPreviewDevice.TranslatesSpirvCompute => (_route.RequestsSource || _route.VerifiedComputeProgram != null) && Capabilities.SupportsCompute;

    private RegisterMap? Registers(ShaderPreviewProgramKind stage) =>
        stage == ShaderPreviewProgramKind.Compute ? _computeRegisters : _graphicsRegisters;

    private bool TranslateSlot(ShaderPreviewProgramKind stage, char bank, ref int slot)
    {
        var map = Registers(stage);
        if (map == null) return true;
        // Unity may supply bindings for inactive variants. They must not overwrite
        // a live, compacted register even if the two numbers happen to coincide.
        return map.Slots.TryGetValue((stage, bank, slot), out slot);
    }

    private sealed class RegisterMap
    {
        internal readonly Dictionary<(ShaderPreviewProgramKind Stage, char Bank, int Source), int> Slots = new();
        internal readonly Dictionary<(ShaderPreviewProgramKind Stage, int Source), List<int>> Samplers = new();

        internal void Validate(D3D11PreviewDevice device)
        {
            foreach (var ((stage, bank, input), register) in Slots)
            {
                bool supplied = bank switch
                {
                    'b' => device._boundCbs[(int)stage * ConstantBufferSlots + register].Buffer != 0,
                    't' => device._boundSrvs[(int)stage * ShaderResourceSlots + register].View != 0,
                    'u' => device._boundCsUavs[register] != 0,
                    _ => false
                };
                if (!supplied)
                    throw new InvalidDataException($"Missing {stage} {bank}{input}, required at {bank}{register}.");
            }
            foreach (var ((stage, slot), registers) in Samplers)
                foreach (int register in registers)
                    if (device._boundSamplers[(int)stage * SamplerSlots + register] == 0)
                        throw new InvalidDataException($"Missing {stage} sampler {slot}, required at s{register}.");
        }

        internal byte[] Compile(DeviceShaderSource source)
        {
            var shader = source.Generated;
            string profile = source.Kind switch
            {
                ShaderPreviewProgramKind.Vertex => "vs_5_0",
                ShaderPreviewProgramKind.Pixel => "ps_5_0",
                ShaderPreviewProgramKind.Compute => "cs_5_0",
                _ => throw new NotSupportedException($"HLSL does not provide a Shader Model 5 profile for {source.Kind}.")
            };
            if (shader.Profile != profile)
                throw new InvalidDataException($"Generated profile {shader.Profile} does not match {profile}.");
            foreach (var binding in shader.Bindings)
            {
                char bank = binding.Register.Single();
                if (bank == 'u' && source.Kind != ShaderPreviewProgramKind.Compute)
                    throw new NotSupportedException("The translated graphics pass cannot upload unordered access views.");
                var resource = source.Resource(binding.Id);
                int first = bank == 's' ? source.SamplerSlot(resource) : source.InputSlot(resource);
                for (int i = 0; i < checked((int)binding.Count); i++)
                {
                    int input = checked(first + i);
                    int target = checked((int)binding.Slot + i);
                    if (bank == 's')
                    {
                        if (!Samplers.TryGetValue((source.Kind, input), out var mapped))
                            Samplers.Add((source.Kind, input), mapped = []);
                        mapped.Add(target);
                    }
                    else if (!Slots.TryAdd((source.Kind, bank, input), target))
                        throw new InvalidDataException($"Conflicting {source.Kind} source register {bank}{input}.");
                }
            }
            return D3D11SourceCompiler.Compile(shader.Text, profile, shader.EntryPoint);
        }
    }

    private GpuGraphicsPipelineHandle BuildGeneratedGraphics(PreviewGraphicsPipelineDesc desc, out string sourceDigests)
    {
        if (desc.Geometry != null || desc.Domain != null || desc.Hull != null)
            throw new NotSupportedException("Generated HLSL graphics supports vertex and pixel profiles only.");
        var program = DeviceShaderProgram.Prepare(desc, ShaderArtifactShareHub.Default, ShaderTarget.Hlsl, Capabilities);
        sourceDigests = DeviceShaderProgram.SourceDigests(program.Stages);
        var registers = new RegisterMap();
        desc = program.Pipeline;
        var vertex = desc.Vertex with { Bytecode = registers.Compile(program.Stages[0]) };
        var fragment = desc.Fragment == null ? null : desc.Fragment with { Bytecode = registers.Compile(program.Stages[1]) };
        if (fragment != null) ValidateLinkage(vertex.Bytecode, fragment.Bytecode);
        return BuildGraphics(desc with { Vertex = vertex, Fragment = fragment }, registers);
    }

    internal static void ValidateLinkage(byte[] vertex, byte[] pixel)
    {
        var hub = ShaderArtifactShareHub.Default;
        var outputs = DxbcProgramCache.GetOrParse(hub, vertex, ShaderContentDigest.Compute(vertex)).Outputs;
        var inputs = DxbcProgramCache.GetOrParse(hub, pixel, ShaderContentDigest.Compute(pixel)).Inputs;
        foreach (var input in inputs)
        {
            if (input.ReadWriteMask == 0 || input.SystemValue is not (DxbcSystemValue.Undefined or DxbcSystemValue.Position))
                continue;
            var source = outputs.FirstOrDefault(o => o.SemanticIndex == input.SemanticIndex &&
                string.Equals(o.SemanticName, input.SemanticName, StringComparison.OrdinalIgnoreCase));
            if (source == null || source.Register != input.Register || source.ComponentType != input.ComponentType ||
                (source.Mask & input.ReadWriteMask) != input.ReadWriteMask ||
                (source.ReadWriteMask & input.ReadWriteMask) != 0)
                throw new NotSupportedException($"SM5 linkage mismatch for {input.SemanticName}{input.SemanticIndex} " +
                    $"at pixel register v{input.Register}, mask {input.ReadWriteMask:X}.");
        }
    }

    private GpuComputePipelineHandle BuildGeneratedCompute(PreviewComputePipelineDesc desc, out string sourceDigest)
    {
        if (!Capabilities.SupportsCompute)
            throw new NotSupportedException("Direct3D 11 compute is unavailable.");
        var source = DeviceShaderProgram.Compute(desc, ShaderArtifactShareHub.Default, ShaderTarget.Hlsl);
        sourceDigest = ShaderContentDigest.ComputeUtf8(source.Generated.Text).ToString();
        var group = source.Query.Interface.WorkgroupSize;
        if (group[0] > 1024 || group[1] > 1024 || group[2] > 64 || group[0] * group[1] * group[2] > 1024)
            throw new NotSupportedException("The workgroup exceeds the Direct3D 11 cs_5_0 limits.");
        var registers = new RegisterMap();
        return BuildCompute(registers.Compile(source), registers);
    }
}
