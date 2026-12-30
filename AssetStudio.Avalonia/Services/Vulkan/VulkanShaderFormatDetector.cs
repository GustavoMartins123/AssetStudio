using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AssetStudio.Avalonia.Services.Dxil;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal enum VulkanShaderOrigin
{
    Direct3D,
    UnityNativeSpirV,
    EngineSpirV
}

internal static class VulkanShaderFormatDetector
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Regex GlslIncludeRegex = new(
        @"#\s*include\b|GL_GOOGLE_include_directive|GL_ARB_shading_language_include",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static VulkanShaderOrigin ClassifyOrigin(PreviewShaderIrFormat format, bool isEngineSpirV = false) =>
        format switch
        {
            PreviewShaderIrFormat.Dxbc or PreviewShaderIrFormat.Dxil => VulkanShaderOrigin.Direct3D,
            PreviewShaderIrFormat.SpirV => isEngineSpirV ? VulkanShaderOrigin.EngineSpirV : VulkanShaderOrigin.UnityNativeSpirV,
            PreviewShaderIrFormat.GlslCore or PreviewShaderIrFormat.GlslEs => isEngineSpirV ? VulkanShaderOrigin.EngineSpirV : VulkanShaderOrigin.UnityNativeSpirV,
            _ => throw new NotSupportedException($"Unsupported shader IR format '{format}' for Vulkan shader origin classification.")
        };

    internal static PreviewShaderIrFormat Detect(ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty)
        {
            throw new InvalidDataException("Shader bytecode payload is empty.");
        }
        if (source.StartsWith("\x03\x02#\x07"u8))
        {
            return PreviewShaderIrFormat.SpirV;
        }
        if (source.StartsWith("DXBC"u8))
        {
            if (source.Length < 36)
            {
                throw new NotSupportedException("Incomplete DXBC container.");
            }
            return MultiIrShaderExtractor.DetectDxContainerFormat(source) switch
            {
                ShaderIrFormat.Dxbc => PreviewShaderIrFormat.Dxbc,
                ShaderIrFormat.Dxil => DxilContainerParser.TryPeekProgramHeader(source, out _)
                    ? PreviewShaderIrFormat.Dxil
                    : throw new NotSupportedException("Unsupported or truncated DXIL container (missing valid DXIL program header)."),
                _ => throw new InvalidDataException("Invalid Direct3D shader container.")
            };
        }

        if (source.Contains((byte)0))
        {
            throw new NotSupportedException("Unknown binary shader format.");
        }

        string glsl;
        try
        {
            glsl = StrictUtf8.GetString(source).TrimStart();
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Shader payload is neither valid binary IR nor UTF-8 GLSL source.", ex);
        }

        if (!glsl.StartsWith("#version", StringComparison.Ordinal))
        {
            throw new NotSupportedException("GLSL requires an explicit #version directive.");
        }
        int end = glsl.IndexOf('\n');
        var version = glsl.AsSpan(0, end >= 0 ? end : glsl.Length);
        if (glsl.Contains("include", StringComparison.Ordinal) && GlslIncludeRegex.IsMatch(glsl))
        {
            throw new NotSupportedException("Only self-contained GLSL is supported.");
        }
        return version.TrimEnd().EndsWith(" es", StringComparison.Ordinal)
            ? PreviewShaderIrFormat.GlslEs
            : PreviewShaderIrFormat.GlslCore;
    }
}
