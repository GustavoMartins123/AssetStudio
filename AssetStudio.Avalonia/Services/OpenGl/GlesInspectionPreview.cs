using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed record GlesInspectionResult(string Context, string Diagnostics, IReadOnlyDictionary<int, ShaderPreviewFrame> Colors);

internal static unsafe class GlesInspectionPreview
{
    // The offscreen reference target uses 64 samples and a single triangle covering the viewport.
    private const int Size = 8;
    private const uint Framebuffer = 0x8D40, ColorAttachment = 0x8CE0, Renderbuffer = 0x8D41;

    internal static GlesInspectionResult Dispatch(InspectionInput input, EglInspectionProfile profile, string groupCount,
        string data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (profile.Language != GlslEsProfile.Es310 || input.Format != ShaderIrFormat.SpirV)
            throw new NotSupportedException("The EGL buffer preview requires GLES 3.1 and a SPIR-V kernel.");
        if (!uint.TryParse(groupCount, NumberStyles.None, CultureInfo.InvariantCulture, out uint groups) || groups == 0)
            throw new InvalidDataException("Enter a positive group count for X.");
        var desc = ShaderInspectionProbe.Compute(input);
        var words = ShaderInspectionCompute.ParseWords(data);
        ShaderInspectionCompute.Validate(desc, groups, words.Length, token);
        var source = DeviceShaderProgram.Compute(desc, ShaderArtifactShareHub.Default, ShaderTarget.GlslEs);
        var binding = source.Generated.Bindings.Single();
        using var gl = new EglInspectionContext(profile);
        int length = checked(words.Length * sizeof(uint));
        var read = (delegate* unmanaged<uint, uint, int*, void>)gl.Proc("glGetIntegeri_v");
        int maxGroups = 0, maxThreads = 0;
        read(0x91BE, 0, &maxGroups);
        read(0x91BF, 0, &maxThreads);
        if (groups > maxGroups || desc.Kernel.ThreadsX > maxThreads || desc.Kernel.ThreadsX > gl.Integer(0x90EB) ||
            length > gl.Integer(0x90DE) || binding.Slot >= gl.Integer(0x90DD))
            throw new NotSupportedException("GLES compute group, buffer size or binding limit exceeded.");
        var diagnostics = new StringBuilder();
        uint program = ((delegate* unmanaged<uint>)gl.Proc("glCreateProgram"))();
        Compile(gl, program, 0x91B9, source.Generated.Text, "compute", diagnostics);
        ((delegate* unmanaged<uint, void>)gl.Proc("glLinkProgram"))(program);
        CheckStatus(gl, program, false, "link", diagnostics);
        ((delegate* unmanaged<uint, void>)gl.Proc("glUseProgram"))(program);
        const uint target = 0x90D2;
        uint buffer;
        ((delegate* unmanaged<int, uint*, void>)gl.Proc("glGenBuffers"))(1, &buffer);
        ((delegate* unmanaged<uint, uint, void>)gl.Proc("glBindBuffer"))(target, buffer);
        fixed (uint* bytes = words)
            ((delegate* unmanaged<uint, nint, void*, uint, void>)gl.Proc("glBufferData"))(target, length, bytes, 0x88EA);
        ((delegate* unmanaged<uint, uint, uint, void>)gl.Proc("glBindBufferBase"))(target, binding.Slot, buffer);
        gl.Check("GLES compute upload");
        token.ThrowIfCancellationRequested();
        ((delegate* unmanaged<uint, uint, uint, void>)gl.Proc("glDispatchCompute"))(groups, 1, 1);
        ((delegate* unmanaged<uint, void>)gl.Proc("glMemoryBarrier"))(GlDispatchTable.GL_BUFFER_UPDATE_BARRIER_BIT);
        gl.Check("GLES dispatch");
        var ptr = ((delegate* unmanaged<uint, nint, nint, uint, void*>)gl.Proc("glMapBufferRange"))(target, 0, length, 1);
        if (ptr == null) throw new InvalidOperationException("GLES compute readback failed after dispatch.");
        try
        {
            var values = new ReadOnlySpan<uint>(ptr, words.Length);
            int invocations = checked((int)(groups * desc.Kernel.ThreadsX));
            if (!values[invocations..].SequenceEqual(words.AsSpan(invocations)))
                throw new InvalidDataException("The GLES dispatch modified data outside the requested range.");
            values.CopyTo(words);
        }
        finally
        {
            if (((delegate* unmanaged<uint, byte>)gl.Proc("glUnmapBuffer"))(target) == 0)
                throw new InvalidDataException("The GLES readback buffer became invalid.");
        }
        token.ThrowIfCancellationRequested();
        diagnostics.Append($" · CS {ShaderContentDigest.ComputeUtf8(source.Generated.Text)} · [{string.Join(", ", words)}]");
        return new(gl.Description, diagnostics.ToString(), new Dictionary<int, ShaderPreviewFrame>());
    }

    internal static GlesInspectionResult Render(InspectionInput input, EglInspectionProfile profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pair = ShaderInspectionProbe.Graphics(input, forProbe: false);
        if (pair.Geometry != null || pair.Hull != null || pair.Domain != null)
            throw new NotSupportedException("This GLES preview requires a vertex and fragment pair.");
        var inspector = new ShaderInspectionService(ShaderArtifactShareHub.Default);
        var vertex = inspector.PrepareDeviceShader(pair.Vertex, ShaderPreviewProgramKind.Vertex,
            ShaderTarget.GlslEs, pair.SpecializationConstants, esProfile: profile.Language);
        token.ThrowIfCancellationRequested();
        var fragment = inspector.PrepareDeviceShader(pair.Fragment!, ShaderPreviewProgramKind.Pixel,
            ShaderTarget.GlslEs, pair.SpecializationConstants, esProfile: profile.Language);
        PreviewSpirv.Link(vertex.Query.Interface, fragment.Query.Interface);
        foreach (var stage in new[] { vertex, fragment })
        {
            var resource = stage.Query.Interface.Resources.FirstOrDefault(static r => r.Usage != ShaderUsage.Declared);
            if (resource != null)
                throw new NotSupportedException($"GLES reference triangle has no {resource.Kind} binding for %{resource.Id}.");
        }
        var attributes = vertex.Query.Interface.Inputs.Where(static a => a.Usage != ShaderUsage.Declared && a.BuiltIn == null).ToArray();
        if (attributes.Length > 1 || attributes.Length == 1 &&
            (attributes[0] is not { Width: 32, Scalar: "float", Components: >= 2 and <= 4, Location: not null } ||
             attributes[0].Component is > 0))
            throw new NotSupportedException("The reference triangle supplies one floating-point position attribute.");
        var targets = PreviewSpirv.Attachments(fragment.Query.Interface);
        if (targets.Count == 0 || targets.Coverage || targets.Depth)
            throw new NotSupportedException("The RGBA8 diagnostic requires color outputs without coverage or depth writes.");
        if (fragment.Query.Interface.Outputs.Any(static v => v.Usage != ShaderUsage.Declared && v.Scalar != "float"))
            throw new NotSupportedException("Integer outputs cannot be read from this RGBA8 target.");
        token.ThrowIfCancellationRequested();
        using var gl = new EglInspectionContext(profile);
        targets.Validate(gl.ColorTargets);
        var diagnostics = new StringBuilder();
        uint program = ((delegate* unmanaged<uint>)gl.Proc("glCreateProgram"))();
        Compile(gl, program, 0x8B31, vertex.Generated.Text, "vertex", diagnostics);
        Compile(gl, program, 0x8B30, fragment.Generated.Text, "fragment", diagnostics);
        token.ThrowIfCancellationRequested();
        ((delegate* unmanaged<uint, void>)gl.Proc("glLinkProgram"))(program);
        CheckStatus(gl, program, false, "link", diagnostics);
        ((delegate* unmanaged<uint, void>)gl.Proc("glUseProgram"))(program);
        SetupTarget(gl, targets);
        SetupTriangle(gl, attributes);
        token.ThrowIfCancellationRequested();
        ((delegate* unmanaged<int, int, int, int, void>)gl.Proc("glViewport"))(0, 0, Size, Size);
        ((delegate* unmanaged<uint, int, int, void>)gl.Proc("glDrawArrays"))(4, 0, 3);
        gl.Check("glDrawArrays");
        var colors = new Dictionary<int, ShaderPreviewFrame>();
        foreach (int location in targets.Locations)
        {
            token.ThrowIfCancellationRequested();
            var bytes = ReadColor(gl, location);
            colors.Add(location, new(Size, Size, bytes));
            diagnostics.Append($" · {location} RGBA8 {Size}×{Size} #{Convert.ToHexString(bytes, 0, 4)}");
        }
        diagnostics.Append($" · VS {ShaderContentDigest.ComputeUtf8(vertex.Generated.Text)}");
        diagnostics.Append($" · PS {ShaderContentDigest.ComputeUtf8(fragment.Generated.Text)}");
        return new(gl.Description, diagnostics.ToString(), colors);
    }

    private static void Compile(EglInspectionContext gl, uint program, uint stage, string text, string name,
        StringBuilder diagnostics)
    {
        uint shader = ((delegate* unmanaged<uint, uint>)gl.Proc("glCreateShader"))(stage);
        var bytes = Encoding.UTF8.GetBytes(text);
        int length = bytes.Length;
        fixed (byte* ptr = bytes)
        {
            byte* source = ptr;
            ((delegate* unmanaged<uint, int, byte**, int*, void>)gl.Proc("glShaderSource"))(shader, 1, &source, &length);
        }
        ((delegate* unmanaged<uint, void>)gl.Proc("glCompileShader"))(shader);
        CheckStatus(gl, shader, true, name, diagnostics);
        ((delegate* unmanaged<uint, uint, void>)gl.Proc("glAttachShader"))(program, shader);
        ((delegate* unmanaged<uint, void>)gl.Proc("glDeleteShader"))(shader);
    }

    private static void CheckStatus(EglInspectionContext gl, uint id, bool shader, string name, StringBuilder diagnostics)
    {
        var get = (delegate* unmanaged<uint, uint, int*, void>)gl.Proc(shader ? "glGetShaderiv" : "glGetProgramiv");
        int success = 0, size = 0;
        get(id, shader ? 0x8B81u : 0x8B82u, &success);
        get(id, 0x8B84, &size);
        if (size > 1)
        {
            var bytes = new byte[size];
            int written = 0;
            var log = (delegate* unmanaged<uint, int, int*, byte*, void>)gl.Proc(shader ? "glGetShaderInfoLog" : "glGetProgramInfoLog");
            fixed (byte* ptr = bytes)
                log(id, size, &written, ptr);
            diagnostics.Append($"{name} · {Encoding.UTF8.GetString(bytes, 0, written)}");
        }
        if (success == 0)
            throw new InvalidDataException($"{gl.Description} · {name} failed · {diagnostics}");
        gl.Check(name);
    }

    private static void SetupTriangle(EglInspectionContext gl, ShaderVariable[] attributes)
    {
        uint vao;
        ((delegate* unmanaged<int, uint*, void>)gl.Proc("glGenVertexArrays"))(1, &vao);
        ((delegate* unmanaged<uint, void>)gl.Proc("glBindVertexArray"))(vao);
        if (attributes.Length == 0) return;
        var attribute = attributes[0];
        uint index = attribute.Location!.Value;
        if (index >= gl.Attributes)
            throw new NotSupportedException($"Vertex attribute {index} exceeds the GLES device limit.");
        uint buffer;
        ((delegate* unmanaged<int, uint*, void>)gl.Proc("glGenBuffers"))(1, &buffer);
        ((delegate* unmanaged<uint, uint, void>)gl.Proc("glBindBuffer"))(0x8892, buffer);
        float* triangle = stackalloc float[] { -1, -1, 0, 1, 3, -1, 0, 1, -1, 3, 0, 1 };
        ((delegate* unmanaged<uint, nint, void*, uint, void>)gl.Proc("glBufferData"))(0x8892, 12 * sizeof(float), triangle, 0x88E4);
        ((delegate* unmanaged<uint, int, uint, byte, int, nint, void>)gl.Proc("glVertexAttribPointer"))(
            index, attribute.Components, 0x1406, 0, 4 * sizeof(float), 0);
        ((delegate* unmanaged<uint, void>)gl.Proc("glEnableVertexAttribArray"))(index);
        gl.Check("GLES triangle");
    }

    private static void SetupTarget(EglInspectionContext gl, FragmentAttachments targets)
    {
        uint framebuffer;
        ((delegate* unmanaged<int, uint*, void>)gl.Proc("glGenFramebuffers"))(1, &framebuffer);
        ((delegate* unmanaged<uint, uint, void>)gl.Proc("glBindFramebuffer"))(Framebuffer, framebuffer);
        var locations = new uint[targets.Extent];
        foreach (var index in targets.Locations)
        {
            uint renderbuffer;
            ((delegate* unmanaged<int, uint*, void>)gl.Proc("glGenRenderbuffers"))(1, &renderbuffer);
            ((delegate* unmanaged<uint, uint, void>)gl.Proc("glBindRenderbuffer"))(Renderbuffer, renderbuffer);
            ((delegate* unmanaged<uint, uint, int, int, void>)gl.Proc("glRenderbufferStorage"))(Renderbuffer, 0x8058, Size, Size);
            locations[index] = ColorAttachment + (uint)index;
            ((delegate* unmanaged<uint, uint, uint, uint, void>)gl.Proc("glFramebufferRenderbuffer"))(
                Framebuffer, locations[index], Renderbuffer, renderbuffer);
        }
        fixed (uint* ptr = locations)
            ((delegate* unmanaged<int, uint*, void>)gl.Proc("glDrawBuffers"))(locations.Length, ptr);
        ((delegate* unmanaged<uint, void>)gl.Proc("glReadBuffer"))(locations[targets.Locations[0]]);
        uint status = ((delegate* unmanaged<uint, uint>)gl.Proc("glCheckFramebufferStatus"))(Framebuffer);
        if (status != 0x8CD5) throw new InvalidOperationException($"Incomplete GLES framebuffer 0x{status:X}.");
        ((delegate* unmanaged<uint, void>)gl.Proc("glClear"))(0x4000);
        gl.Check("GLES color attachments");
    }

    private static byte[] ReadColor(EglInspectionContext gl, int index)
    {
        ((delegate* unmanaged<uint, void>)gl.Proc("glReadBuffer"))(ColorAttachment + (uint)index);
        var bytes = new byte[Size * Size * 4];
        fixed (byte* ptr = bytes)
            ((delegate* unmanaged<int, int, int, int, uint, uint, byte*, void>)gl.Proc("glReadPixels"))(
                0, 0, Size, Size, 0x1908, 0x1401, ptr);
        gl.Check($"glReadPixels {index}");
        const int stride = Size * 4;
        Span<byte> row = stackalloc byte[stride];
        for (int y = 0; y < Size / 2; ++y)
        {
            var first = bytes.AsSpan(y * stride, stride);
            var last = bytes.AsSpan((Size - 1 - y) * stride, stride);
            first.CopyTo(row);
            last.CopyTo(first);
            row.CopyTo(last);
        }
        return bytes;
    }
}
