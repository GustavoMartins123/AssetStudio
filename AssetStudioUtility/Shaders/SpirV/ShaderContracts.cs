using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace AssetStudio.Shaders.SpirV;

internal enum SpirvStage { Vertex, Hull, Domain, Geometry, Fragment, Compute }
internal enum ShaderTarget { Glsl, GlslEs, Hlsl, Msl }
internal enum GlslEsProfile { Es300 = 300, Es310 = 310 }
internal enum ShaderStatus { Invalid, Ambiguous, Unsupported, Limit, Cancelled, Emission }
internal enum ShaderUsage { Declared, Possible, Used }
internal enum ShaderAccess { Read, Write, ReadWrite }
internal enum ResourceKind { UniformBuffer, StorageBuffer, PushConstant, Image, StorageImage, Sampler, Combined, InputAttachment, Shared }

internal sealed record ShaderIssue(ShaderStatus Status, string Message, int? Word = null,
    int? Opcode = null, string? Entry = null, SpirvStage? Stage = null, ShaderTarget? Target = null,
    string? Operation = null, IReadOnlyList<ShaderEntry>? Candidates = null);

internal sealed class ShaderFault(ShaderIssue issue) : Exception(issue.Message)
{
    internal ShaderIssue Issue => issue;
    internal ShaderFault(ShaderStatus status, string message, WordInstruction? instruction = null)
        : this(new ShaderIssue(status, message, instruction?.Word, instruction?.Op)) { }
}

internal sealed class ShaderResult<T> where T : class
{
    private readonly T? value;
    public ShaderIssue? Error { get; }
    public bool IsSuccess => Error is null;
    public T Value => value ?? throw new ShaderFault(Error!);
    internal ShaderResult(T result) => value = result;
    internal ShaderResult(ShaderIssue failure) => Error = failure;
}

internal readonly record struct WordInstruction(int Word, int Op, ReadOnlyMemory<uint> Operands)
{
    public uint this[int index] => Operands.Span[index];
    public int Count => Operands.Length;
}

internal sealed record ShaderEntry(string Name, SpirvStage Stage, uint Function, ImmutableArray<uint> Interfaces);
internal sealed record ShaderFunction(uint Id, ImmutableArray<WordInstruction> Instructions);
internal sealed record ShaderVariable(uint Id, uint TypeId, string? Name, uint? Location, uint? Component,
    uint? Index, uint? BuiltIn, string Scalar, int Width, int Components, ShaderUsage Usage,
    string Interpolation, uint? Member = null);
internal sealed record BufferField(uint Member, string? Name, uint TypeId, ulong Offset, ulong? Size,
    ulong? ArrayStride, ulong? MatrixStride, bool RowMajor, ImmutableArray<BufferField> Members);
internal sealed record BufferShape(ImmutableArray<BufferField> Fields, ulong MinimumSize, ulong? End, ulong? AlignedSize);
internal sealed record ShaderResource(uint Id, uint TypeId, string? Name, ResourceKind Kind, uint? Set,
    uint? Binding, ShaderAccess Access, ShaderUsage Usage, ulong? Count, BufferShape? Layout);
internal sealed record ShaderBinding(uint Id, string Register, uint Slot, ulong Count, uint? Set, uint? Binding,
    SpirvStage Stage, ShaderAccess Access, uint? PairedImageId = null);
internal sealed record ShaderInterface(ShaderEntry Entry, ImmutableArray<ShaderVariable> Inputs,
    ImmutableArray<ShaderVariable> Outputs, ImmutableArray<ShaderResource> Resources, ImmutableArray<uint> WorkgroupSize,
    IReadOnlyDictionary<uint, ulong> Specializations, ImmutableArray<WordInstruction> Modes);
internal sealed record GeneratedShader(string Text, string EntryPoint, string Profile,
    IReadOnlyList<ShaderBinding> Bindings, IReadOnlyDictionary<uint, string> Names);

internal sealed partial class SpirvProgram
{
    public uint Version { get; }
    public uint Bound { get; }
    public ImmutableArray<ShaderEntry> Entries { get; }
    public ImmutableArray<WordInstruction> Instructions { get; }
    public IReadOnlyDictionary<uint, WordInstruction> Definitions { get; }
    public IReadOnlyDictionary<uint, ShaderFunction> Functions { get; }
    public IReadOnlyDictionary<uint, string> Names { get; }
    public bool IsPartial { get; }
    public static ShaderResult<SpirvProgram> Read(ReadOnlySpan<byte> bytes, CancellationToken cancellation = default)
        => ReadModule(bytes, cancellation);
    public ShaderResult<ShaderQuery> Select(string? name, SpirvStage? stage,
        IReadOnlyDictionary<uint, ulong>? overrides = null, CancellationToken cancellation = default)
        => Resolve(name, stage, overrides, cancellation);
    public uint? Decoration(uint id, uint code, uint? member = null) => FindDecoration(id, code, member);
    public string? MemberName(uint id, uint member) => memberNames.GetValueOrDefault((id, member));
    public WordInstruction Definition(uint id) => Definitions.TryGetValue(id, out var value)
        ? value : throw new ShaderFault(ShaderStatus.Invalid, $"Undefined ID %{id}.");
}

internal sealed partial class ShaderQuery
{
    public SpirvProgram Program { get; }
    public ShaderEntry Entry { get; }
    public ShaderInterface Interface { get; }
    public ImmutableArray<ShaderFunction> Functions { get; }
    public IReadOnlyDictionary<uint, ulong> Constants { get; }
    public ulong Constant(uint id) => Constants.TryGetValue(id, out var bits) ? bits
        : throw new ShaderFault(ShaderStatus.Unsupported, $"Unresolved scalar %{id}.", Program.Definition(id));
    public ImmutableArray<ShaderBinding> Bindings(ShaderTarget target) => PlanResources(target);
    public ShaderResult<GeneratedShader> Emit(ShaderTarget target, CancellationToken cancellation = default)
        => Translate(target, cancellation);
    public ShaderResult<GeneratedShader> EmitGlslEs(GlslEsProfile profile, CancellationToken cancellation = default)
        => Translate(ShaderTarget.GlslEs, cancellation, profile);
}
