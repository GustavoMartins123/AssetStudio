using System.Collections.Generic;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    private readonly Dictionary<uint, bool> comparisonSamplers = [];

    private void FindSamplers()
    {
        if (IsGl) return;
        foreach (var function in query.Functions)
        {
            foreach (var d in function.Instructions)
            {
                if (d.Op != 86) continue;
                var (image, sampler) = query.SampledDescriptors(d);
                var imageType = Def(Def(Def(image)[0])[2]);
                bool depth = imageType[3] == 1;
                if (comparisonSamplers.TryGetValue(sampler, out var previous) && previous != depth)
                    throw Unsupported(d, "Ambiguous sampler association");
                comparisonSamplers[sampler] = depth;
            }
        }
    }

    internal static string CombinedSamplerName(SpirvStage stage, uint image, uint sampler)
        => $"{stage}_pair{image}_{sampler}";

    private void CombineTextures()
    {
        foreach (var slot in bindings)
        {
            if (slot.PairedImageId is not uint image) continue;
            uint sampler = slot.Id;
            var type = Def(Def(Def(image)[0])[2]);
            string name = CombinedSamplerName(Stage, image, sampler);
            names[sampler] = name;
            Line($"{SamplerLayout(slot)}uniform {(IsEs ? "highp " : "")}{GlSampler(type)} {name};");
        }
    }

    // ESSL 3.00 §4.4 has no binding qualifier. The host assigns the planned
    // texture units and uniform block indices after linking (ES 3.0 §2.11).
    private string SamplerLayout(ShaderBinding slot) => IsEs300 ? "" : $"layout(binding = {slot.Slot}) ";

    private static string GlPrefix(string scalar) => scalar switch
    {
        "uint" => "u",
        "int" => "i",
        _ => ""
    };

    // SPIR-V 1.6 Dim and OpTypeImage. Cube coordinates are directions. A
    // volume uses all three coordinates for filtering, including the gradient.
    private string SampleDimension(WordInstruction type) => type[2] switch
    {
        1 => "2D",
        2 when type[4] == 0 && type[3] != 1 => "3D",
        3 when type[4] == 0 => "Cube",
        _ => throw Unsupported(type, $"Image dimension {type[2]}, arrayed {type[4]}, depth {type[3]}")
    };

    private string GlSampler(WordInstruction type)
        => $"{GlPrefix(Type(type[1]))}sampler{SampleDimension(type)}{(type[4] == 1 ? "Array" : "")}{(type[3] == 1 ? "Shadow" : "")}";

    private void Texture(ShaderResource resource, string name)
    {
        var type = Def(resource.TypeId);
        string suffix = "";
        if (type.Op == 28)
        {
            if (IsMetal) throw Unsupported(type, "Metal array of texture arguments");
            suffix = $"[{query.Constant(type[2])}]";
            type = Def(type[1]);
        }
        if (type.Op == 26)
        {
            if (!IsGl)
                Sampler(resource, name, suffix, comparisonSamplers.GetValueOrDefault(resource.Id));
            return;
        }
        bool combined = type.Op == 27;
        if (combined)
            type = Def(type[1]);
        if (type.Op != 25 || type[5] > 1 || type[3] > 2)
            throw Unsupported(type, "Image type, multisampling or invalid depth mode");
        if (type[5] == 1)
        {
            if (IsEs300 || combined || type[2] != 1 || type[3] != 0 || type[4] > 1 || type[6] != 1 ||
                type[4] == 1 && (IsEs || IsMetal))
                throw Unsupported(type, "Multisample texture dimension, depth or storage");
            var component = Type(type[1]);
            string shape = type[4] == 1 ? "2DMSArray" : "2DMS";
            if (IsGl)
                Line($"layout(binding = {Slot(resource, "texture").Slot}) uniform highp {GlPrefix(component)}sampler{shape} {name}{suffix};");
            else if (IsHlsl)
                Line($"Texture{shape}<{VectorType(component, 4)}> {name}{suffix} : register(t{Slot(resource, "t").Slot});");
            else
                Parameter($"texture2d_ms<{component}, access::read>", name, $"[[texture({Slot(resource, "texture").Slot})]]");
            return;
        }
        if (resource.Kind == ResourceKind.StorageImage)
        {
            StorageImage(resource, type, name, suffix);
            return;
        }
        string dimension = SampleDimension(type);
        string scalar = Type(type[1]);
        bool array = type[4] == 1, depth = type[3] == 1;
        if (IsGl)
        {
            var slot = Slot(resource, "texture");
            Line($"{SamplerLayout(slot)}uniform {(IsEs ? "highp " : "")}{GlSampler(type)} {name}{suffix};");
            return;
        }
        if (IsMetal)
        {
            string t = $"{(depth ? "depth" : "texture")}{dimension.ToLowerInvariant()}{(array ? "_array" : "")}<{scalar}>";
            Parameter(t, name, $"[[texture({Slot(resource, "texture").Slot})]]");
        }
        else
        {
            string t = $"Texture{dimension}{(array ? "Array" : "")}<{(depth ? "float" : VectorType(scalar, 4))}>";
            Line($"{t} {name}{suffix} : register(t{Slot(resource, "t").Slot});");
        }
        if (!combined) return;
        string samplerName = $"s{resource.Id}";
        Sampler(resource, samplerName, suffix, depth);
        pairs[resource.Id] = (name, samplerName);
    }

    private void Sampler(ShaderResource resource, string name, string suffix, bool depth)
    {
        if (IsMetal)
            Parameter("sampler", name, $"[[sampler({Slot(resource, "sampler").Slot})]]");
        else
            Line($"Sampler{(depth ? "Comparison" : "")}State {name}{suffix} : register(s{Slot(resource, "s").Slot});");
    }

    private void StorageImage(ShaderResource resource, WordInstruction type, string name, string suffix)
    {
        if (type[2] != 1 || type[4] != 0 || type[3] != 0) throw Unsupported(type, "Only non-array 2D storage images");
        string scalar = Type(type[1]);
        if (IsGl)
        {
            string format = type[7] switch
            {
                1 => "rgba32f", 2 => "rgba16f", 3 => "r32f", 4 => "rgba8",
                21 => "rgba32i", 24 => "r32i", 30 => "rgba32ui", 33 => "r32ui",
                _ => throw Unsupported(type, "Storage image format")
            };
            string access = resource.Access switch
            {
                ShaderAccess.Read => "readonly ",
                ShaderAccess.Write => "writeonly ",
                _ => ""
            };
            Line($"layout({format}, binding = {Slot(resource, "image").Slot}) uniform {access}highp {GlPrefix(scalar)}image2D {name}{suffix};");
        }
        else if (IsHlsl)
        {
            if (type[7] is not (1 or 2 or 4 or 21 or 30))
                throw Unsupported(type, "SM5 storage image format");
            bool readOnly = resource.Access == ShaderAccess.Read;
            string bank = readOnly ? "t" : "u";
            Line($"{(readOnly ? "" : "RW")}Texture2D<{VectorType(scalar, 4)}> {name}{suffix} : register({bank}{Slot(resource, bank).Slot});");
        }
        else
        {
            string access = resource.Access switch
            {
                ShaderAccess.Read => "read",
                ShaderAccess.Write => "write",
                _ => "read_write"
            };
            Parameter($"texture2d<{scalar}, access::{access}>", name, $"[[texture({Slot(resource, "texture").Slot})]]");
        }
    }

    private void Pair(WordInstruction d)
    {
        string image = Value(d[2]), sampler = Value(d[3]);
        if (IsGl)
        {
            var original = query.SampledDescriptors(d);
            sampler = CombinedSamplerName(Stage, original.Image, original.Sampler);
            names[d[1]] = sampler;
        }
        aliases[d[1]] = IsGl ? sampler : image;
        pairs[d[1]] = (image, sampler);
    }

    // SPIR-V 1.6 Image Operands and Image Instructions, GLSL §8.9, SM5 texture methods and MSL §6.12.
    private string ImageRead(WordInstruction d)
    {
        var imageType = Def(Def(d[2])[0]);
        if (imageType.Op == 27)
            imageType = Def(imageType[1]);
        bool array = imageType[4] == 1;
        string image = Value(d[2]);
        if (imageType[5] == 1)
            return MultisampleRead(d, image, array);
        if (d.Op is 103 or 104)
            return ImageSize(d, image, imageType);
        string coordinate = Value(d[3]);
        if (imageType[2] != 1 && d.Op is 95 or 98)
            throw Unsupported(d, "Texel reads outside 2D images");
        if (d.Op == 98 && d.Count == 4)
            return IsGl ? $"imageLoad({image}, ivec2({coordinate}))"
                : IsMetal ? $"{image}.read(uint2({coordinate}))" : $"{image}[{coordinate}]";
        if (d.Op == 95 && d.Count == 6 && d[4] == 2 && imageType[3] == 0)
        {
            string level = Value(d[5]);
            if (IsGl) return $"texelFetch({image}, {(array ? "ivec3" : "ivec2")}({coordinate}), int({level}))";
            if (IsHlsl) return $"{image}.Load({(array ? "int4" : "int3")}({coordinate}, {level}))";
            return $"{image}.read(uint2({coordinate}.xy){(array ? $", uint({coordinate}.z)" : "")}, uint({level}))";
        }
        if (d.Op is 95 or 98)
            throw Unsupported(d, "Image read operands");
        return Sample(d, imageType, image, coordinate);
    }

    // SPIR-V 1.6 Image Operands Sample, OpImageQuerySize and OpImageQuerySamples.
    // A sample index is independent of the mip level and must never be filtered.
    private string MultisampleRead(WordInstruction d, string image, bool array)
    {
        if (d.Op == 95 && d.Count == 6 && d[4] == 64)
        {
            string xy = Value(d[3]), index = Value(d[5]);
            if (IsGl) return $"texelFetch({image}, {(array ? "ivec3" : "ivec2")}({xy}), int({index}))";
            if (IsHlsl) return $"{image}.Load({(array ? "int3" : "int2")}({xy}), int({index}))";
            return $"{image}.read(uint2({xy}), uint({index}))";
        }
        if (d.Op is not (104 or 107) || IsEs && d.Op == 107)
            throw Unsupported(d, "Multisample texture operation");
        bool samples = d.Op == 107;
        if (IsGl)
            return Construct(d[0], samples ? $"textureSamples({image})" : $"textureSize({image})");
        if (IsMetal)
            return Construct(d[0], samples ? $"{image}.get_num_samples()" : $"{image}.get_width(), {image}.get_height()");
        uint id = d[1];
        string dimensions = $"w{id}, h{id}" + (array ? $", layers{id}" : "");
        Line($"uint {dimensions}, samples{id};");
        Line($"{image}.GetDimensions({dimensions}, samples{id});");
        return Construct(d[0], samples ? $"samples{id}" : dimensions);
    }

    private string ImageSize(WordInstruction d, string image, WordInstruction type)
    {
        bool level = d.Op == 103, storage = type[6] == 2;
        if (type[4] != 0 || type[2] == 2 || storage == level)
            throw Unsupported(d, "Image size operands or array dimensions");
        string lod = level ? Value(d[3]) : "";
        if (IsGl)
            return Construct(d[0], storage ? $"imageSize({image})" : $"textureSize({image}, int({lod}))");
        if (IsMetal)
            return Construct(d[0], $"{image}.get_width({lod}), {image}.get_height({lod})");
        var id = d[1];
        Line($"uint w{id}, h{id}{(level ? $", levels{id}" : "")};");
        Line(level
            ? $"{image}.GetDimensions({lod}, w{id}, h{id}, levels{id});"
            : $"{image}.GetDimensions(w{id}, h{id});");
        return Construct(d[0], $"w{id}, h{id}");
    }

    private string Sample(WordInstruction d, WordInstruction type, string image, string coordinate)
    {
        bool depth = d.Op is 89 or 90, explicitLevel = d.Op is 88 or 90;
        if (depth != (type[3] == 1) || (!explicitLevel && Stage != SpirvStage.Fragment))
            throw Unsupported(d, "Comparison mode or implicit derivative outside a fragment shader");
        if (type[2] is 2 or 3)
        {
            var vector = Def(Def(d[3])[0]);
            if (vector.Op != 23 || vector[2] != 3 || Def(vector[1]).Op != 22)
                throw Unsupported(d, "Cube and volume filtering require a three-component floating coordinate");
        }
        int start = depth ? 5 : 4;
        uint mask = d.Count == start ? 0 : d[start];
        int extra = mask == 4 ? 2 : mask == 0 ? 0 : 1;
        if ((explicitLevel ? mask is not (2 or 4) : mask > 1) ||
            d.Count != start + (d.Count > start ? 1 : 0) + extra ||
            depth && (mask is 1 or 4 || mask == 2 && IsGl && (type[4] == 1 || type[2] == 3)))
            throw Unsupported(d, "Sampling operand combination");
        string reference = depth ? Value(d[4]) : "";
        string options = mask == 0 ? "" : Arguments(d, start + 1);
        bool array = type[4] == 1;
        if (IsGl)
        {
            var function = mask switch { 2 => "textureLod", 4 => "textureGrad", _ => "texture" };
            var coord = depth ? $"{(array || type[2] == 3 ? "vec4" : "vec3")}({coordinate}, {reference})" : coordinate;
            return $"{function}({image}, {coord}{(mask == 0 ? "" : ", " + options)})";
        }
        if (!pairs.TryGetValue(d[2], out var pair))
            throw Unsupported(d, "No sampler for this image");
        string tail = depth ? $", {reference}" : "";
        if (IsHlsl)
        {
            if (depth && mask == 2)
            {
                if (!query.Constants.TryGetValue(d[start + 1], out var bits) || (bits & 0x7fffffff) != 0)
                    throw Unsupported(d, "Shader Model 5 comparison sampling requires LOD zero");
                return $"{pair.Image}.SampleCmpLevelZero({pair.Sampler}, {coordinate}, {reference})";
            }
            var method = mask switch { 1 => "SampleBias", 2 => "SampleLevel", 4 => "SampleGrad", _ => depth ? "SampleCmp" : "Sample" };
            return $"{pair.Image}.{method}({pair.Sampler}, {coordinate}{tail}{(mask == 0 ? "" : ", " + options)})";
        }
        // Filtered array sampling takes a floating layer coordinate. Metal expects
        // the selected slice, unlike texel reads which already carry integer indices.
        string coords = array
            ? $"{coordinate}.xy, uint(clamp(floor({coordinate}.z + 0.5f), 0.0f, float({pair.Image}.get_array_size() - 1u)))"
            : coordinate;
        var modifier = mask switch
        {
            1 => "bias", 2 => "level",
            4 => type[2] switch { 2 => "gradient3d", 3 => "gradientcube", _ => "gradient2d" },
            _ => ""
        };
        string args = mask == 0 ? "" : $", {modifier}({options})";
        return $"{pair.Image}.{(depth ? "sample_compare" : "sample")}({pair.Sampler}, {coords}{tail}{args})";
    }

    private void ImageStore(WordInstruction d)
    {
        if (d.Count != 3)
            throw Unsupported(d, "Image write operands");
        string image = Value(d[0]), coordinate = Value(d[1]), texel = Value(d[2]);
        if (IsGl) Line($"imageStore({image}, ivec2({coordinate}), {texel});");
        else if (IsMetal) Line($"{image}.write({texel}, uint2({coordinate}));");
        else Line($"{image}[{coordinate}] = {texel};");
    }
}
