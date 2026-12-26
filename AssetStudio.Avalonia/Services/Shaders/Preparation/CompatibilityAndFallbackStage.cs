using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Reflection;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stages 17 and 18: Pass compatibility evaluation, compatibility failure diagnostics,
/// zero-usable-pass and secondary-unlit-only fail-closed gates, and active animation detection.
/// </summary>
internal static class CompatibilityAndFallbackStage
{
    internal static bool IsSceneCompatiblePass(LegacyShaderPreviewPass pass) =>
        D3D11ShaderPreviewRenderer.IsSceneCompatiblePass(pass)
        && !pass.Keywords.Any(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains);

    internal static string DescribePassIncompatibility(LegacyShaderPreviewPass pass)
    {
        if ((pass.Hull != null) != (pass.Domain != null))
        {
            return $"pass '{pass.PassName}' has an incomplete hull/domain tessellation stage pair";
        }

        for (int i = 0; i < pass.Keywords.Count; i++)
        {
            string kw = pass.Keywords[i];
            if (RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains(kw))
            {
                return $"pass '{pass.PassName}' requires unsupported variant keyword '{kw}'";
            }
        }

        if (!D3D11ShaderPreviewRenderer.IsSceneCompatiblePass(pass))
        {
            string kwList = pass.Keywords.Count > 0 ? string.Join(", ", pass.Keywords) : "<none>";
            return $"pass '{pass.PassName}' uses unsupported Scene 3D variant features (keywords: [{kwList}])";
        }

        string fallbackKeywords = pass.Keywords.Count > 0 ? string.Join(", ", pass.Keywords) : "<none>";
        return $"pass '{pass.PassName}' did not satisfy scene compatibility predicate (keywords: [{fallbackKeywords}])";
    }

    internal static void ValidatePreparedColorPasses(ShaderPreparationContext ctx)
    {
        if (ctx.PreparedDraws.Length == 0
            || (ctx.PrimaryUniversalForwardFailed
                && ctx.SrpPassErrors is { Count: > 0 }
                && ctx.PreparedDraws.All(ShaderPassFilter.IsSecondarySrpDefaultUnlit)))
        {
            string message = ctx.SrpPassErrors is { Count: > 0 }
                ? $"'{ctx.Reader.Name}' has no usable {ctx.PipelineProvider.DisplayName} pass. {string.Join(" ", ctx.SrpPassErrors)}"
                : $"'{ctx.Reader.Name}' has no D3D11 pass for the {ctx.PipelineProvider.DisplayName} preview scene.";
            throw new NotSupportedException(message);
        }
    }

    internal static bool HasAnimatedOperationsCached(IReadOnlyList<ShaderPreviewOperation> operations)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not ShaderPreviewDraw draw)
            {
                continue;
            }
            if (draw.Billboard.HasValue)
            {
                return true;
            }
            foreach (var stage in draw.Pass.Stages)
            {
                if (HasActiveTimeUniformCached(stage))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static readonly string[] TimeUniformNames =
    [
        "_Time",
        "_SinTime",
        "_CosTime",
        "_TimeParameters",
        "_LastTimeParameters",
        "unity_DeltaTime",
        "_WaveOffset"
    ];

    internal static string ResolveTargetBackendLabel(ShaderCompilerPlatform platform) => platform switch
    {
        ShaderCompilerPlatform.Vulkan => "Vulkan",
        ShaderCompilerPlatform.D3D12 => "Direct3D12",
        ShaderCompilerPlatform.D3D11 => "Direct3D11",
        ShaderCompilerPlatform.OpenGLCore or ShaderCompilerPlatform.GLES3Plus or ShaderCompilerPlatform.GLES20 => "OpenGL",
        ShaderCompilerPlatform.Metal => "Metal",
        ShaderCompilerPlatform.WebGPU => "WebGPU",
        _ => platform.ToString()
    };

    private static bool HasActiveTimeUniformCached(ShaderPreviewStage stage)
    {
        Span<DxbcConstantRegisterTarget> inlineTargets = stackalloc DxbcConstantRegisterTarget[16];
        int count = 0;
        List<DxbcConstantRegisterTarget>? overflow = null;

        foreach (var buffer in stage.Buffers)
        {
            bool perFrameBoilerplate = buffer.Name is "UnityPerFrame" or "UnityPerCamera";
            foreach (var parameter in buffer.Parameters)
            {
                if (parameter.Name is "_Time" or "_SinTime" or "_CosTime" or "_TimeParameters" or "_LastTimeParameters" or "unity_DeltaTime" or "_WaveOffset")
                {
                    if (parameter.Offset < 0)
                    {
                        continue;
                    }
                    bool isBoilerplate = perFrameBoilerplate && parameter.Name is "_TimeParameters" or "_LastTimeParameters" or "unity_DeltaTime";
                    var target = new DxbcConstantRegisterTarget((uint)buffer.Slot, (uint)(parameter.Offset / 16), isBoilerplate);
                    if (overflow != null)
                    {
                        overflow.Add(target);
                    }
                    else if (count < inlineTargets.Length)
                    {
                        inlineTargets[count++] = target;
                    }
                    else
                    {
                        overflow = new List<DxbcConstantRegisterTarget>(inlineTargets.Length * 2);
                        for (int i = 0; i < count; i++)
                        {
                            overflow.Add(inlineTargets[i]);
                        }
                        overflow.Add(target);
                    }
                }
            }
        }

        bool hasReflectedTargets = count > 0 || overflow != null;

        if (stage.Bytecode != null && DxbcBytecodeInspector.TryGetProgramChunk(stage.Bytecode, out _))
        {
            if (!hasReflectedTargets)
            {
                return false;
            }
            ReadOnlySpan<DxbcConstantRegisterTarget> dxbcTargets = overflow != null
                ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(overflow)
                : inlineTargets[..count];
            byte[] bytecode = stage.Bytecode;
            ShaderContentDigest digest = ShaderContentDigest.Compute(bytecode);
            var hub = ShaderArtifactShareHub.Default;
            for (int i = 0; i < dxbcTargets.Length; i++)
            {
                int slot = (int)dxbcTargets[i].Slot;
                int register = (int)dxbcTargets[i].Register;
                if (slot < 0 || register < 0)
                {
                    continue;
                }
                if (hub.GetOrCheckDxbcActiveTime(digest, slot, register, () =>
                {
                    Span<DxbcConstantRegisterTarget> single = stackalloc DxbcConstantRegisterTarget[1];
                    single[0] = new DxbcConstantRegisterTarget((uint)slot, (uint)register, IsPerFrameBoilerplate: false);
                    bool valid = DxbcBytecodeInspector.TryCheckReadsAnyConstantRegister(bytecode, single, out bool readsTarget);
                    return (ShouldCache: valid, Value: valid && readsTarget);
                }))
                {
                    return true;
                }
            }
            return false;
        }

        if (stage.Bytecode is { Length: > 0 } nonDxbc)
        {
            string? irLabel = TryDetectStageIrLabel(nonDxbc);
            if (irLabel is "GLSL" or "GLSL-ES" or "WGSL")
            {
                string sourceText = StripShaderComments(System.Text.Encoding.UTF8.GetString(nonDxbc));
                if (hasReflectedTargets)
                {
                    for (int b = 0; b < stage.Buffers.Length; b++)
                    {
                        var buffer = stage.Buffers[b];
                        bool perFrameBoilerplate = buffer.Name is "UnityPerFrame" or "UnityPerCamera";
                        foreach (var parameter in buffer.Parameters)
                        {
                            if (parameter.Name is "_Time" or "_SinTime" or "_CosTime" or "_TimeParameters" or "_LastTimeParameters" or "unity_DeltaTime" or "_WaveOffset")
                            {
                                if (CountIdentifierOccurrences(sourceText, parameter.Name) > (perFrameBoilerplate ? 1 : 0))
                                {
                                    return true;
                                }
                            }
                        }
                    }
                    return false;
                }

                if (irLabel == "WGSL")
                {
                    for (int i = 0; i < TimeUniformNames.Length; i++)
                    {
                        if (CountIdentifierOccurrences(sourceText, TimeUniformNames[i]) > 0)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }
            if (!hasReflectedTargets)
            {
                return false;
            }
            if (irLabel is "DXIL" or "SPIR-V")
            {
                ReadOnlySpan<DxbcConstantRegisterTarget> irTargets = overflow != null
                    ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(overflow)
                    : inlineTargets[..count];
                for (int i = 0; i < irTargets.Length; i++)
                {
                    if (!irTargets[i].IsPerFrameBoilerplate)
                    {
                        return true;
                    }
                }
                return stage.Buffers.Length > 0 && HasAnyNonBoilerplateTimeParameter(stage.Buffers);
            }
        }

        if (!hasReflectedTargets)
        {
            return false;
        }
        ReadOnlySpan<DxbcConstantRegisterTarget> targets = overflow != null
            ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(overflow)
            : inlineTargets[..count];
        for (int i = 0; i < targets.Length; i++)
        {
            if (!targets[i].IsPerFrameBoilerplate)
            {
                return true;
            }
        }
        return false;
    }

    private static string StripShaderComments(string source)
    {
        var sb = new System.Text.StringBuilder(source.Length);
        int i = 0;
        while (i < source.Length)
        {
            char ch = source[i];
            if (ch == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                sb.Append(' ');
                i += 2;
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }
                continue;
            }
            if (ch == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                sb.Append(' ');
                i += 2;
                int depth = 1;
                while (i < source.Length && depth > 0)
                {
                    if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        if (source[i] == '\n')
                        {
                            sb.Append('\n');
                        }
                        i++;
                    }
                }
                continue;
            }
            sb.Append(ch);
            i++;
        }
        return sb.ToString();
    }

    private static bool HasAnyNonBoilerplateTimeParameter(ShaderPreviewBuffer[] buffers)
    {
        for (int b = 0; b < buffers.Length; b++)
        {
            foreach (var parameter in buffers[b].Parameters)
            {
                if (parameter.Name is "_Time" or "_SinTime" or "_CosTime" or "_WaveOffset")
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int CountIdentifierOccurrences(string text, string identifier)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(identifier, index, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = index == 0 || !IsIdentifierChar(text[index - 1]);
            int end = index + identifier.Length;
            bool rightOk = end >= text.Length || !IsIdentifierChar(text[end]);
            if (leftOk && rightOk)
            {
                count++;
            }
            index = end;
        }
        return count;
    }

    private static bool IsIdentifierChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';

    internal static ShaderVariantDiagnosticReport BuildVariantDiagnosticReport(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        LegacyShaderPreviewPass? compiledPass,
        ShaderExecutionMode executionMode,
        string targetBackend,
        IReadOnlySet<string> requestedKeywords,
        IReadOnlyList<ShaderVariantIncompatibility> incompatibilities,
        IReadOnlyList<string> notes)
    {
        int subIndex = -1;
        for (int i = 0; i < reader.SubShaders.Count; i++)
        {
            if (ReferenceEquals(reader.SubShaders[i], subShader))
            {
                subIndex = i;
                break;
            }
        }

        IReadOnlyList<string> matched = compiledPass?.Keywords ?? Array.Empty<string>();
        var matchedSet = new HashSet<string>(matched, StringComparer.Ordinal);
        var dropped = new List<string>();
        foreach (string kw in requestedKeywords)
        {
            if (!matchedSet.Contains(kw))
            {
                dropped.Add(kw);
            }
        }
        if (dropped.Count > 1)
        {
            dropped.Sort(StringComparer.Ordinal);
        }

        long requirements = 0;
        var localSet = new HashSet<string>(StringComparer.Ordinal);
        var globalSet = new HashSet<string>(StringComparer.Ordinal);
        string sourceIr = reader.Platform switch
        {
            ShaderCompilerPlatform.Vulkan => "SPIR-V",
            ShaderCompilerPlatform.D3D12 => "DXIL",
            ShaderCompilerPlatform.OpenGLCore => "GLSL",
            ShaderCompilerPlatform.GLES3Plus => "GLSL-ES",
            ShaderCompilerPlatform.Metal => "Metal",
            ShaderCompilerPlatform.WebGPU => "WGSL",
            _ => "DXBC"
        };

        if (compiledPass != null)
        {
            foreach (var stage in compiledPass.Stages)
            {
                requirements |= stage.ShaderRequirements;
                for (int i = 0; i < stage.LocalKeywords.Length; i++) localSet.Add(stage.LocalKeywords[i]);
                for (int i = 0; i < stage.GlobalKeywords.Length; i++) globalSet.Add(stage.GlobalKeywords[i]);
                if (stage.Bytecode is { Length: >= 4 })
                {
                    string? detectedIr = TryDetectStageIrLabel(stage.Bytecode);
                    if (detectedIr != null)
                    {
                        sourceIr = detectedIr;
                    }
                }
            }
        }

        var localKeywords = localSet.Count == 0 ? Array.Empty<string>() : new string[localSet.Count];
        if (localSet.Count > 0)
        {
            localSet.CopyTo(localKeywords);
            Array.Sort(localKeywords, StringComparer.Ordinal);
        }
        var globalKeywords = globalSet.Count == 0 ? Array.Empty<string>() : new string[globalSet.Count];
        if (globalSet.Count > 0)
        {
            globalSet.CopyTo(globalKeywords);
            Array.Sort(globalKeywords, StringComparer.Ordinal);
        }

        return new ShaderVariantDiagnosticReport(
            ShaderName: reader.Name,
            SubShaderIndex: subIndex,
            PassName: pass.Name,
            LightMode: pass.LightMode,
            ExecutionMode: executionMode,
            SourceIrFormat: sourceIr,
            TargetBackend: targetBackend,
            MatchedKeywords: matched,
            LocalKeywords: localKeywords,
            GlobalKeywords: globalKeywords,
            DroppedKeywords: dropped,
            ShaderRequirements: requirements,
            Platform: reader.Platform.ToString(),
            Incompatibilities: incompatibilities.Count == 0 ? Array.Empty<ShaderVariantIncompatibility>() : new List<ShaderVariantIncompatibility>(incompatibilities),
            Notes: notes.Count == 0 ? Array.Empty<string>() : new List<string>(notes));
    }

    internal static string? TryDetectStageIrLabel(ReadOnlySpan<byte> bytecode)
    {
        if (bytecode.Length < 4)
        {
            return null;
        }
        if (bytecode[..4].SequenceEqual("DXBC"u8))
        {
            return MultiIrShaderExtractor.DetectDxContainerFormat(bytecode) == ShaderIrFormat.Dxil
                ? "DXIL"
                : "DXBC";
        }
        uint magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytecode[..4]);
        if (magic == 0x07230203u || magic == 0x03022307u)
        {
            return "SPIR-V";
        }
        if (bytecode[..4].SequenceEqual("MTLB"u8))
        {
            return "MetalAir";
        }
        int versionPos = bytecode.IndexOf("#version "u8);
        if (versionPos >= 0)
        {
            var line = bytecode[versionPos..];
            int nl = line.IndexOfAny((byte)'\n', (byte)'\r');
            if (nl >= 0)
            {
                line = line[..nl];
            }
            return ContainsAsciiIgnoreCase(line, " es"u8) ? "GLSL-ES" : "GLSL";
        }
        if (bytecode.IndexOf("@vertex"u8) >= 0
            || bytecode.IndexOf("@fragment"u8) >= 0
            || bytecode.IndexOf("@compute"u8) >= 0)
        {
            return "WGSL";
        }
        if (bytecode.IndexOf("metal_stdlib"u8) >= 0)
        {
            return "Metal";
        }
        return null;
    }

    private static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0)
        {
            return true;
        }
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                byte a = haystack[i + j];
                byte b = needle[j];
                if (a >= 'A' && a <= 'Z') a = (byte)(a + 32);
                if (b >= 'A' && b <= 'Z') b = (byte)(b + 32);
                if (a != b)
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                return true;
            }
        }
        return false;
    }

    internal static void ComputeAnimationFlag(ShaderPreparationContext ctx)
    {
        // Order invariant: intentionally evaluated BEFORE shadowCasterDraw and forwardAddDraw
        // input preparation and excludes shadow/add passes so static meshes stay static.
        var imageEffect = ctx.ImageEffect;
        ctx.IsAnimated = ImageEffectPreview.HasAnimatedInput(imageEffect)
            || imageEffect is ImageEffectPass.SunShafts or ImageEffectPass.Noise
                or ImageEffectPass.SkinDeformation or ImageEffectPass.PostProcessingGrain
            || MotionPreview.UsesHistory(imageEffect)
            || ctx.Geometry == ShaderPreviewGeometry.Particles
            || HasAnimatedOperationsCached(ctx.Operations)
            || (ctx.HdrpDecalEmissiveDraw != null && HasAnimatedOperationsCached([ctx.HdrpDecalEmissiveDraw]))
            || (ctx.UrpDecalEmissiveDraw != null && HasAnimatedOperationsCached([ctx.UrpDecalEmissiveDraw]))
            || (ctx.HdrpDistortionDraw != null && !ctx.IsHdrpDistortionOnly && HasAnimatedOperationsCached([ctx.HdrpDistortionDraw]));
    }
}
