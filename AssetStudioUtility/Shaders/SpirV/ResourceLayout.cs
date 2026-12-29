using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace AssetStudio.Shaders.SpirV;

// SPIR-V 1.6 §§3.7, 3.20, 3.42.6 and Vulkan 1.3 §14.5, explicit interface layout.
internal sealed partial class ShaderQuery
{
    private ShaderResource DescribeResource(uint id, uint pointerTarget, uint storage, ShaderUsage usage, CancellationToken token)
    {
        var type = Program.Definition(pointerTarget);
        bool selected = usage != ShaderUsage.Declared || Program.Entries.Length == 1;
        ulong? count = 1;
        while (storage != 4 && type.Op is 28 or 29)
        {
            token.ThrowIfCancellationRequested();
            count = !selected || type.Op == 29 ? null : checked(count * ArrayLength(type));
            type = Program.Definition(type[1]);
        }
        var kind = storage switch
        {
            2 => Program.Decoration(type[0], 3) != null ? ResourceKind.StorageBuffer : ResourceKind.UniformBuffer,
            4 => ResourceKind.Shared, 9 => ResourceKind.PushConstant, 12 => ResourceKind.StorageBuffer,
            _ => type.Op switch
            {
                25 when type[2] == 6 => ResourceKind.InputAttachment,
                25 when type[6] == 2 => ResourceKind.StorageImage, 25 => ResourceKind.Image,
                26 => ResourceKind.Sampler, 27 => ResourceKind.Combined,
                _ => throw new ShaderFault(ShaderStatus.Unsupported, "Unsupported resource type.", type)
            }
        };
        bool buffer = kind is ResourceKind.StorageBuffer or ResourceKind.UniformBuffer or ResourceKind.PushConstant;
        bool restricted(uint code) => Program.Decoration(id, code) != null || type.Op == 30 && type.Count > 1 &&
            Enumerable.Range(0, type.Count - 1).All(k => Program.Decoration(type[0], code, (uint)k) != null);
        var access = kind is not (ResourceKind.StorageBuffer or ResourceKind.StorageImage or ResourceKind.Shared) || restricted(24)
            ? ShaderAccess.Read : restricted(25) ? ShaderAccess.Write : ShaderAccess.ReadWrite;
        var layout = selected && buffer && type.Op == 30 ? ShapeOf(type[0], token) : null;
        return new(id, pointerTarget, Program.Names.GetValueOrDefault(id), kind, Program.Decoration(id, 34),
            Program.Decoration(id, 33), access, usage, count, layout);
    }

    private readonly record struct LayoutKey(uint Type, uint? Step, bool Row);
    private readonly record struct SpanInfo(ulong? End, ulong Minimum, ulong Alignment, ImmutableArray<BufferField> Fields);

    private BufferShape? ShapeOf(uint root, CancellationToken cancellation)
    {
        var known = new Dictionary<LayoutKey, SpanInfo>();
        var pending = new Stack<(LayoutKey Key, bool Finish)>();
        LayoutKey Field(uint type, uint owner, uint member) =>
            new(type, Program.Decoration(owner, 7, member), Program.Decoration(owner, 4, member) != null);
        var start = new LayoutKey(root, null, false);
        pending.Push((start, false));
        while (pending.TryPop(out var frame))
        {
            cancellation.ThrowIfCancellationRequested();
            var key = frame.Key;
            if (known.ContainsKey(key)) continue;
            uint id = key.Type;
            var t = Program.Definition(id);
            if (!frame.Finish)
            {
                pending.Push((key, true));
                if (t.Op is 23 or 24 or 28 or 29) pending.Push((key with { Type = t[1] }, false));
                if (t.Op == 30)
                    for (int j = 1; j < t.Count; j++) pending.Push((Field(t[j], id, (uint)j - 1), false));
                continue;
            }
            checked
            {
                switch (t.Op)
                {
                    case 21 or 22 when t[1] % 8 == 0:
                        ulong size = t[1] / 8;
                        known[key] = new(size, size, size, []);
                        break;
                    case 23:
                        ulong component = known[key with { Type = t[1] }].Minimum;
                        known[key] = new(component * t[2], component * t[2], component * (t[2] == 3 ? 4 : t[2]), []);
                        break;
                    case 24:
                        if (key.Step is not uint step) return null;
                        var column = Program.Definition(t[1]);
                        if (column.Op != 23) throw new ShaderFault(ShaderStatus.Invalid, "Invalid matrix column.", t);
                        ulong scalar = known[key with { Type = column[1] }].Minimum;
                        ulong lanes = key.Row ? t[2] : column[2], vectors = key.Row ? column[2] : t[2];
                        if (step < lanes * scalar) throw new ShaderFault(ShaderStatus.Invalid, "Matrix vectors overlap.", t);
                        ulong extent = (vectors - 1) * step + lanes * scalar;
                        known[key] = new(extent, extent, scalar * (lanes == 3 ? 4 : lanes), []);
                        break;
                    case 28 or 29:
                        if (Program.Decoration(id, 6) is not uint stride) return null;
                        var item = known[key with { Type = t[1] }];
                        if (item.End == null || stride < item.End || stride == 0)
                            throw new ShaderFault(ShaderStatus.Invalid, "Invalid array stride.", t);
                        ulong? end = t.Op == 29 ? null : (ArrayLength(t) - 1) * stride + item.End;
                        known[key] = new(end, end ?? 0, item.Alignment, item.Fields);
                        break;
                    case 30:
                        var fields = ImmutableArray.CreateBuilder<BufferField>();
                        ulong minimum = 0, alignment = 1;
                        bool dynamicLength = false;
                        for (int j = 1; j < t.Count; j++)
                        {
                            uint member = (uint)j - 1;
                            if (Program.Decoration(id, 35, member) is not uint offset) return null;
                            var child = Field(t[j], id, member);
                            var part = known[child];
                            if (part.End == null && j != t.Count - 1)
                                throw new ShaderFault(ShaderStatus.Invalid, "Unsized member must be last.", t);
                            dynamicLength |= !part.End.HasValue;
                            minimum = Math.Max(minimum, offset + part.Minimum);
                            alignment = Math.Max(alignment, Program.Decoration(id, 44, member) ?? part.Alignment);
                            fields.Add(new(member, Program.MemberName(id, member), t[j], offset, part.End,
                                Program.Decoration(t[j], 6), child.Step, child.Row, part.Fields));
                        }
                        ulong previous = 0;
                        foreach (var field in fields.OrderBy(f => f.Offset))
                        {
                            if (field.Offset < previous) throw new ShaderFault(ShaderStatus.Invalid, "Overlapping buffer fields.", t);
                            previous = field.Offset + (field.Size ?? 0);
                        }
                        known[key] = new(dynamicLength ? null : minimum, minimum, alignment, fields.ToImmutable());
                        break;
                    default: return null;
                }
            }
        }
        var shape = known[start];
        var a = shape.Alignment;
        if (a == 0) throw new ShaderFault(ShaderStatus.Invalid, "Invalid buffer alignment.");
        return new(shape.Fields, shape.Minimum, shape.End, checked((shape.End + a - 1) / a * a));
    }

    internal (uint Image, uint Sampler) SampledDescriptors(WordInstruction pair)
    {
        uint Descriptor(uint id, int expectedType)
        {
            var variable = Program.Definition(id);
            if (variable.Op == 61)
                variable = Program.Definition(variable[2]);
            if (variable.Op != 59)
                throw new ShaderFault(ShaderStatus.Unsupported, "Dynamic selection of independent texture/sampler pairs.", pair);
            if (Program.Definition(Program.Definition(variable[0])[2]).Op != expectedType)
                throw new ShaderFault(ShaderStatus.Invalid, "Invalid image or sampler for OpSampledImage.", pair);
            return variable[1];
        }

        return (Descriptor(pair[2], 25), Descriptor(pair[3], 26));
    }

    // A GL texture unit identifies a pair, including when several images
    // share one filtering state. Repeated operations reuse the same unit.
    private Dictionary<uint, SortedSet<uint>>? GlSamplerImages()
    {
        if (!Interface.Resources.Any(static r => r.Kind == ResourceKind.Sampler && r.Usage != ShaderUsage.Declared))
            return null;
        var images = new Dictionary<uint, SortedSet<uint>>();
        foreach (var function in Functions)
        foreach (var operation in function.Instructions)
        {
            if (operation.Op != 86) continue;
            var (image, sampler) = SampledDescriptors(operation);
            if (!images.TryGetValue(sampler, out var associated))
                images[sampler] = associated = [];
            associated.Add(image);
        }
        return images;
    }

    private ImmutableArray<ShaderBinding> PlanResources(ShaderTarget target)
    {
        var images = target is ShaderTarget.Glsl or ShaderTarget.GlslEs ? GlSamplerImages() : null;
        var slots = new Dictionary<string, uint>();
        var plan = ImmutableArray.CreateBuilder<ShaderBinding>();
        foreach (var resource in Interface.Resources.Where(r => r.Usage != ShaderUsage.Declared && r.Kind != ResourceKind.Shared)
            .OrderBy(r => r.Set).ThenBy(r => r.Binding).ThenBy(r => r.Id))
        {
            if (resource.Count is not ulong count)
                throw new ShaderFault(ShaderStatus.Unsupported, "Unbounded descriptor array.", Program.Definition(resource.Id));
            bool writable = resource.Access != ShaderAccess.Read;
            string register = target switch
            {
                ShaderTarget.Hlsl => resource.Kind switch
                {
                    ResourceKind.UniformBuffer or ResourceKind.PushConstant => "b", ResourceKind.Sampler => "s",
                    _ => writable ? "u" : "t"
                },
                ShaderTarget.Msl => resource.Kind switch
                {
                    ResourceKind.UniformBuffer or ResourceKind.StorageBuffer or ResourceKind.PushConstant => "buffer",
                    ResourceKind.Sampler => "sampler", _ => "texture"
                },
                _ => resource.Kind switch
                {
                    ResourceKind.UniformBuffer or ResourceKind.PushConstant => "uniform",
                    ResourceKind.StorageBuffer => "storage", ResourceKind.StorageImage => "image", _ => "texture"
                }
            };
            if (images is not null && images.TryGetValue(resource.Id, out var partners))
            {
                foreach (var image in partners)
                    Assign(register, image);
            }
            else
                Assign(register);
            if (resource.Kind == ResourceKind.Combined && target is ShaderTarget.Hlsl or ShaderTarget.Msl)
                Assign(target == ShaderTarget.Hlsl ? "s" : "sampler");

            void Assign(string bank, uint? paired = null)
            {
                uint slot = slots.GetValueOrDefault(bank);
                uint next = checked(slot + (uint)count);
                if (target == ShaderTarget.Hlsl && next > (bank switch { "b" => 14u, "s" => 16u, "u" => 8u, _ => 128u }))
                    throw new ShaderFault(ShaderStatus.Limit, $"Shader Model 5.0 register range {bank} exceeded.", Program.Definition(resource.Id));
                slots[bank] = next;
                plan.Add(new(resource.Id, bank, slot, count, resource.Set, resource.Binding, Entry.Stage, resource.Access, paired));
            }
        }
        return plan.ToImmutable();
    }
}
