using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SpirvProgram
{
    private long estimatedBytes;

    internal long EstimatedBytes
    {
        get
        {
            long size = Volatile.Read(ref estimatedBytes);
            if (size != 0) return size;
            size = SpirvResidency.Module(this, memberNames, annotations.Count);
            Volatile.Write(ref estimatedBytes, size);
            return size;
        }
    }
}

// Estimates include the managed object header, alignment and backing storage.
// Exact bucket counts and padding depend on the CLR and dictionary specialization.
internal static class SpirvResidency
{
    private static int Pointer => IntPtr.Size;
    private static int OptionalId => Unsafe.SizeOf<uint?>();
    private static int OptionalSize => Unsafe.SizeOf<ulong?>();

    private static long Instance(long fields)
    {
        long size = 2L * Pointer + Math.Max(Pointer, fields);
        return (size + Pointer - 1) & -(long)Pointer;
    }

    private static long ArrayBytes<T>(int count) =>
        count == 0 ? 0 : Instance(Pointer + (long)count * Unsafe.SizeOf<T>());

    internal static long Text(string text) => Instance(sizeof(int) + (text.Length + 1L) * sizeof(char));

    // Allow one hash and one pair of bucket boundaries per live key in addition
    // to the key and value arrays. Empty frozen tables use a shared singleton.
    private static long Frozen<TKey, TValue>(int count) => count == 0 ? 0 :
        Instance(4 * Pointer + sizeof(ulong)) + ArrayBytes<TKey>(count) + ArrayBytes<TValue>(count)
        + ArrayBytes<int>(count) + ArrayBytes<(int, int)>(count);

    internal static long Module(SpirvProgram program, IReadOnlyDictionary<(uint, uint), string> members, int annotations)
    {
        // All instruction operands slice a single owned word array, including
        // instructions indexed again by definition and by function.
        var last = program.Instructions[^1];
        long size = Instance(7 * Pointer + 2 * sizeof(uint) + sizeof(bool) + sizeof(long) + Unsafe.SizeOf<WordInstruction?>())
            + ArrayBytes<uint>(last.Word + 1 + last.Count)
            + ArrayBytes<WordInstruction>(program.Instructions.Length)
            + ArrayBytes<ShaderEntry>(program.Entries.Length)
            + Frozen<uint, WordInstruction>(program.Definitions.Count)
            + Frozen<uint, ShaderFunction>(program.Functions.Count)
            + Frozen<uint, string>(program.Names.Count)
            + Frozen<(uint, uint), string>(members.Count)
            + Frozen<(uint, uint?, uint), uint>(annotations);
        foreach (var entry in program.Entries)
            size += Instance(2 * Pointer + 2 * sizeof(uint)) + Text(entry.Name) + ArrayBytes<uint>(entry.Interfaces.Length);
        foreach (var function in program.Functions.Values)
            size += Instance(Pointer + sizeof(uint)) + ArrayBytes<WordInstruction>(function.Instructions.Length);
        foreach (var name in program.Names.Values) size += Text(name);
        foreach (var name in members.Values) size += Text(name);
        return size;
    }

    internal static long Query(ShaderQuery query)
    {
        // The module cache can evict independently of a query. Each query budget
        // must therefore cover the module it pins. Names, entries and functions
        // within this query are shared with that module and charged there.
        var signature = query.Interface;
        long size = query.Program.EstimatedBytes + Instance(5 * Pointer) + Instance(7 * Pointer)
            + ArrayBytes<ShaderFunction>(query.Functions.Length)
            + Frozen<uint, ulong>(query.Constants.Count)
            + Frozen<uint, ulong>(signature.Specializations.Count)
            + ArrayBytes<WordInstruction>(signature.Modes.Length)
            + ArrayBytes<uint>(signature.WorkgroupSize.Length)
            + ArrayBytes<ShaderVariable>(signature.Inputs.Length)
            + ArrayBytes<ShaderVariable>(signature.Outputs.Length)
            + ArrayBytes<ShaderResource>(signature.Resources.Length);
        long variable = Instance(3 * Pointer + 5 * sizeof(uint) + 5 * OptionalId);
        size += (signature.Inputs.Length + (long)signature.Outputs.Length) * variable;
        long resource = Instance(2 * Pointer + 5 * sizeof(uint) + 2 * OptionalId + OptionalSize);
        foreach (var item in signature.Resources)
            size += resource + (item.Layout is { } layout ? Layout(layout) : 0);
        return size;
    }

    private static long Layout(BufferShape layout)
    {
        long size = Instance(Pointer + sizeof(ulong) + 2 * OptionalSize);
        long field = Instance(2 * Pointer + 2 * sizeof(uint) + sizeof(ulong) + 3 * OptionalSize + sizeof(bool));
        var fields = layout.Fields;
        // Repeated structure types may share their member arrays. Walk each
        // backing array once without expanding the type graph recursively.
        HashSet<ImmutableArray<BufferField>>? seen = null;
        Stack<ImmutableArray<BufferField>>? pending = null;
        do
        {
            size += ArrayBytes<BufferField>(fields.Length) + fields.Length * field;
            foreach (var item in fields)
            {
                if (item.Members.IsDefaultOrEmpty || !(seen ??= []).Add(item.Members)) continue;
                (pending ??= new()).Push(item.Members);
            }
        } while (pending != null && pending.TryPop(out fields));
        return size;
    }

    internal static long Generated(GeneratedShader shader)
    {
        long binding = Instance(Pointer + 4 * sizeof(uint) + sizeof(ulong) + 3 * OptionalId);
        long size = Instance(5 * Pointer) + Text(shader.Text) + Text(shader.EntryPoint) + Text(shader.Profile)
            + Instance(Pointer) + ArrayBytes<ShaderBinding>(shader.Bindings.Count) + binding * shader.Bindings.Count;
        // Generated names are in an immutable tree keyed by distinct uint hashes.
        long node = Instance(3 * Pointer + sizeof(int) + Unsafe.SizeOf<KeyValuePair<uint, string>>() + 2 * sizeof(byte));
        size += Instance(2 * Pointer + sizeof(int)) + node * shader.Names.Count;
        foreach (var name in shader.Names.Values) size += Text(name);
        return size;
    }
}
