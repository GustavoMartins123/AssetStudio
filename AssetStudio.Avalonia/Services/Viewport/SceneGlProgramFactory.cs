#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>Creates a linked program in the current context. Shader objects are
/// marked for deletion after attachment, including failure paths.</summary>
internal static unsafe class SceneGlProgramFactory
{
    private const string CacheTranslatorVersion = "scene-gl-v1";
    private static readonly ConcurrentDictionary<string, BinaryContextInfo> ContextBinarySupport = new(StringComparer.Ordinal);

    internal static int CreateShaderProgram(string glslVersion, string precision, string vertexSource,
        string fragmentSource, string programName)
    {
        string fullVertex = $"{glslVersion}\n{vertexSource}";
        string fullFragment = $"{glslVersion}\n{precision}\n{fragmentSource}";
        var hub = ShaderArtifactShareHub.Default;

        BinaryContextInfo? contextInfo = ProbeContextBinarySupport(hub.CodeFingerprint);
        ShaderContentDigest keyDigest = default;
        if (contextInfo is { Supported: true } info)
        {
            keyDigest = ComputeProgramKeyDigest(fullVertex, fullFragment, info.Identity, hub.CodeFingerprint);
            if (hub.DiskCache.TryRead(ShaderDiskArtifactKind.OpenGlProgramBinary, keyDigest, info.StampDigest, out byte[] payload))
            {
                long loadStart = Stopwatch.GetTimestamp();
                int cachedProgram = TryLoadProgramBinary(payload, info.SupportedFormats);
                if (cachedProgram != 0)
                {
                    hub.Telemetry.RecordStage(ShaderPipelineStage.PipelineCreation, Stopwatch.GetTimestamp() - loadStart, diskHit: true);
                    return cachedProgram;
                }

                hub.DiskCache.TryDelete(ShaderDiskArtifactKind.OpenGlProgramBinary, keyDigest);
                hub.Telemetry.RecordDiskInvalidation();
            }
        }

        long compileStart = Stopwatch.GetTimestamp();
        int program = GL.CreateProgram();
        try
        {
            Attach(program, ShaderType.VertexShader, fullVertex);
            Attach(program, ShaderType.FragmentShader, fullFragment);
            if (contextInfo is { Supported: true })
            {
                TrySetRetrievableHint(program);
            }
            GL.LinkProgram(program);
            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int status);
            if (status == 0)
                throw new InvalidOperationException($"Shader link error ({programName}): {GL.GetProgramInfoLog(program)}");

            hub.Telemetry.RecordStage(ShaderPipelineStage.ShaderCompilation, Stopwatch.GetTimestamp() - compileStart);

            if (contextInfo is { Supported: true } saveInfo)
            {
                byte[]? binaryPayload = TryExtractProgramBinary(program, saveInfo.SupportedFormats);
                if (binaryPayload != null)
                {
                    hub.DiskCache.QueueWrite(ShaderDiskArtifactKind.OpenGlProgramBinary, keyDigest, saveInfo.StampDigest, binaryPayload);
                }
            }
            return program;
        }
        catch
        {
            if (program != 0) GL.DeleteProgram(program);
            throw;
        }
    }

    private static void Attach(int program, ShaderType type, string source)
    {
        int shader = GL.CreateShader(type);
        try
        {
            GL.ShaderSource(shader, source);
            GL.CompileShader(shader);
            GL.GetShader(shader, ShaderParameter.CompileStatus, out int status);
            if (status == 0)
                throw new InvalidOperationException($"GL Shader compile error ({type}): {GL.GetShaderInfoLog(shader)}");
            GL.AttachShader(program, shader);
        }
        finally
        {
            if (shader != 0) GL.DeleteShader(shader);
        }
    }

    private static BinaryContextInfo? ProbeContextBinarySupport(string codeFingerprint)
    {
        string vendor;
        string renderer;
        string version;
        string slVersion;
        try
        {
            vendor = GL.GetString(StringName.Vendor) ?? string.Empty;
            renderer = GL.GetString(StringName.Renderer) ?? string.Empty;
            version = GL.GetString(StringName.Version) ?? string.Empty;
            slVersion = GL.GetString(StringName.ShadingLanguageVersion) ?? string.Empty;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidOperationException or NotSupportedException or DllNotFoundException)
        {
            return null;
        }

        string profileMaskSuffix = QueryContextProfileMaskSuffix();
        string identity = $"{vendor}|{renderer}|{version}|{slVersion}|{profileMaskSuffix}";
        string cacheKey = $"{identity}|{codeFingerprint}";
        if (ContextBinarySupport.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var hardware = new ShaderCacheHardwareFingerprint(
            VendorId: 0u,
            DeviceId: 0u,
            DriverVersion: 0u,
            DriverInfo: $"{vendor}|{version}|{slVersion}|{profileMaskSuffix}",
            PipelineCacheUuid: string.Empty,
            DeviceName: renderer);
        var stampDigest = ShaderCacheInvalidationStamp.Create(
            translatorVersion: CacheTranslatorVersion,
            backendKind: ShaderCacheBackendKind.OpenGl,
            configurationFingerprint: ShaderContentDigest.Zero,
            capabilityFingerprint: ShaderContentDigest.Zero,
            hardwareFingerprint: hardware.ComputeDigest(),
            externalToolFingerprint: null,
            codeFingerprintOverride: codeFingerprint).ComputeDigest();

        bool supported = false;
        uint[] formats = Array.Empty<uint>();
        if (OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache(vendor))
        {
            try
            {
                DrainErrors();
                bool hasProgramBinaryFeature = HasProgramBinaryExtensionOrVersion();
                if (hasProgramBinaryFeature)
                {
                    GL.GetInteger(GetPName.NumProgramBinaryFormats, out int numFormats);
                    if (GL.GetError() == ErrorCode.NoError && numFormats > 0)
                    {
                        int[] rawFormats = new int[numFormats];
                        GL.GetInteger(GetPName.ProgramBinaryFormats, rawFormats);
                        if (GL.GetError() == ErrorCode.NoError)
                        {
                            formats = new uint[rawFormats.Length];
                            for (int i = 0; i < rawFormats.Length; i++)
                            {
                                formats[i] = unchecked((uint)rawFormats[i]);
                            }
                            supported = true;
                        }
                        else
                        {
                            DrainErrors();
                        }
                    }
                    else
                    {
                        DrainErrors();
                    }
                }
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidOperationException or NotSupportedException or DllNotFoundException)
            {
                DrainErrorsQuietly();
                supported = false;
                formats = Array.Empty<uint>();
            }
        }

        var probed = new BinaryContextInfo(identity, stampDigest, supported, formats);
        ContextBinarySupport[cacheKey] = probed;
        return probed;
    }

    private static string QueryContextProfileMaskSuffix()
    {
        try
        {
            DrainErrors();
            GL.GetInteger(GetPName.MajorVersion, out int major);
            GL.GetInteger(GetPName.MinorVersion, out int minor);
            if (GL.GetError() == ErrorCode.NoError && (major > 3 || (major == 3 && minor >= 2)))
            {
                GL.GetInteger((GetPName)All.ContextProfileMask, out int profileMask);
                if (GL.GetError() == ErrorCode.NoError)
                {
                    return $"profile:0x{profileMask:X}";
                }
            }
            DrainErrors();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidOperationException or NotSupportedException or DllNotFoundException)
        {
            DrainErrorsQuietly();
        }
        return "profile:unknown";
    }

    private static bool HasProgramBinaryExtensionOrVersion()
    {
        GL.GetInteger(GetPName.MajorVersion, out int major);
        GL.GetInteger(GetPName.MinorVersion, out int minor);
        if (GL.GetError() == ErrorCode.NoError && (major > 4 || (major == 4 && minor >= 1)))
        {
            return true;
        }
        DrainErrors();

        GL.GetInteger(GetPName.NumExtensions, out int extCount);
        if (GL.GetError() != ErrorCode.NoError || extCount <= 0)
        {
            DrainErrors();
            return false;
        }

        for (int i = 0; i < extCount; i++)
        {
            string? ext = GL.GetString(StringNameIndexed.Extensions, i);
            if (string.Equals(ext, "GL_ARB_get_program_binary", StringComparison.Ordinal)
                || string.Equals(ext, "GL_OES_get_program_binary", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static ShaderContentDigest ComputeProgramKeyDigest(
        string fullVertex,
        string fullFragment,
        string contextIdentity,
        string codeFingerprint)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendUtf8("scene-gl");
        builder.AppendUtf8(CacheTranslatorVersion);
        builder.AppendUtf8(contextIdentity);
        builder.AppendUtf8(codeFingerprint);
        builder.AppendUtf8(fullVertex);
        builder.AppendUtf8(fullFragment);
        return builder.Finish();
    }

    private static void TrySetRetrievableHint(int program)
    {
        try
        {
            DrainErrors();
            GL.ProgramParameter(program, ProgramParameterName.ProgramBinaryRetrievableHint, 1);
            DrainErrors();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidOperationException or NotSupportedException or DllNotFoundException)
        {
            DrainErrorsQuietly();
        }
    }

    private static int TryLoadProgramBinary(ReadOnlySpan<byte> payload, uint[] supportedFormats)
    {
        if (payload.Length <= sizeof(uint) || supportedFormats.Length == 0)
        {
            return 0;
        }

        uint binaryFormat = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, sizeof(uint)));
        if (!IsFormatSupported(binaryFormat, supportedFormats))
        {
            return 0;
        }

        int program = 0;
        try
        {
            DrainErrors();
            program = GL.CreateProgram();
            if (program == 0)
            {
                DrainErrors();
                return 0;
            }

            var binarySpan = payload.Slice(sizeof(uint));
            fixed (byte* ptr = binarySpan)
            {
                GL.ProgramBinary(program, (BinaryFormat)unchecked((int)binaryFormat), (nint)ptr, binarySpan.Length);
            }
            if (GL.GetError() != ErrorCode.NoError)
            {
                DrainErrors();
                GL.DeleteProgram(program);
                return 0;
            }

            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int status);
            if (GL.GetError() != ErrorCode.NoError || status == 0)
            {
                DrainErrors();
                GL.DeleteProgram(program);
                return 0;
            }
            return program;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidOperationException or NotSupportedException or DllNotFoundException)
        {
            DrainErrorsQuietly();
            if (program != 0) GL.DeleteProgram(program);
            return 0;
        }
    }

    private static byte[]? TryExtractProgramBinary(int program, uint[] supportedFormats)
    {
        if (program == 0 || supportedFormats.Length == 0)
        {
            return null;
        }

        try
        {
            DrainErrors();
            GL.GetProgram(program, GetProgramParameterName.ProgramBinaryLength, out int binaryLength);
            if (GL.GetError() != ErrorCode.NoError || binaryLength <= 0)
            {
                DrainErrors();
                return null;
            }

            byte[] payload = new byte[sizeof(uint) + binaryLength];
            int written;
            BinaryFormat format;
            fixed (byte* ptr = payload)
            {
                GL.GetProgramBinary(program, binaryLength, out written, out format, (nint)(ptr + sizeof(uint)));
            }

            uint rawFormat = unchecked((uint)format);
            if (GL.GetError() != ErrorCode.NoError || written <= 0 || written > binaryLength || !IsFormatSupported(rawFormat, supportedFormats))
            {
                DrainErrors();
                return null;
            }

            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, sizeof(uint)), rawFormat);
            if (written < binaryLength)
            {
                return payload.AsSpan(0, sizeof(uint) + written).ToArray();
            }
            return payload;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidOperationException or NotSupportedException or DllNotFoundException)
        {
            DrainErrorsQuietly();
            return null;
        }
    }

    private static bool IsFormatSupported(uint format, uint[] supportedFormats)
    {
        for (int i = 0; i < supportedFormats.Length; i++)
        {
            if (supportedFormats[i] == format)
            {
                return true;
            }
        }
        return false;
    }

    private static void DrainErrors()
    {
        for (int i = 0; i < 32 && GL.GetError() != ErrorCode.NoError; i++)
        {
        }
    }

    private static void DrainErrorsQuietly()
    {
        try { DrainErrors(); } catch { }
    }

    private sealed record BinaryContextInfo(
        string Identity,
        ShaderContentDigest StampDigest,
        bool Supported,
        uint[] SupportedFormats);
}
