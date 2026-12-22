#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services.OpenGl;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Reusable zero-allocation offscreen OpenGL FBO fullscreen-blit presenter for verifying and
/// benchmarking Vulkan zero-copy GPU textures against CPU staging/TexSubImage2D upload paths
/// without any Avalonia window or OpenTK dependency.
/// </summary>
internal sealed unsafe class VulkanGlZeroCopyOffscreenPresenter : IDisposable
{
    private const string BlitVertexShaderGlsl = """
        #version 330 core
        out vec2 vUv;
        void main()
        {
            vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
            vUv = p;
            gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    // Matches MeshPreviewControl.fsSceneShaderUnifiedPresent (samples top-down Vulkan image at 1.0 - vUv.y).
    private const string BlitFragmentShaderGlsl = """
        #version 330 core
        in vec2 vUv;
        uniform sampler2D uColor;
        layout(location = 0) out vec4 fragColor;
        void main()
        {
            vec2 uv = vec2(vUv.x, 1.0 - vUv.y);
            fragColor = texture(uColor, uv);
        }
        """;

    private readonly OpenGlOffscreenContext _ctx;
    private readonly GlDispatchTable _gl;
    private uint _program;
    private int _uColorLoc;
    private uint _vao;
    private uint _fbo;
    private uint _fboColorTex;
    private int _fboWidth;
    private int _fboHeight;
    private uint _uploadTex;
    private int _uploadWidth;
    private int _uploadHeight;
    private bool _disposed;

    internal VulkanGlZeroCopyOffscreenPresenter(OpenGlOffscreenContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        _ctx = ctx;
        _gl = ctx.Gl;
        using (_ctx.EnterScope())
        {
            uint vs = 0;
            uint fs = 0;
            try
            {
                try
                {
                    vs = _gl.CompileShaderStage(GlDispatchTable.GL_VERTEX_SHADER, BlitVertexShaderGlsl);
                    fs = _gl.CompileShaderStage(GlDispatchTable.GL_FRAGMENT_SHADER, BlitFragmentShaderGlsl);
                    Span<uint> stages = stackalloc uint[] { vs, fs };
                    _program = _gl.LinkProgramStages(stages);
                }
                finally
                {
                    if (vs != 0) _gl.DeleteShader(vs);
                    if (fs != 0) _gl.DeleteShader(fs);
                }
                _uColorLoc = _gl.GetUniformLocationUtf8(_program, "uColor");
                _vao = _gl.GenVertexArray();
                _fbo = _gl.GenFramebuffer();
            }
            catch
            {
                if (_fbo != 0) { _gl.DeleteFramebuffer(_fbo); _fbo = 0; }
                if (_vao != 0) { _gl.DeleteVertexArray(_vao); _vao = 0; }
                if (_program != 0) { _gl.DeleteProgram(_program); _program = 0; }
                throw;
            }
        }
    }

    private void EnsureFbo(int width, int height)
    {
        if (_fboColorTex != 0 && _fboWidth == width && _fboHeight == height)
        {
            return;
        }
        if (_fboColorTex != 0)
        {
            _gl.DeleteTexture(_fboColorTex);
            _fboColorTex = 0;
        }
        _fboColorTex = _gl.GenTexture();
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, _fboColorTex);
        _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, (int)GlDispatchTable.GL_RGBA8, width, height, 0,
            GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_NEAREST);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_NEAREST);
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, _fbo);
        _gl.FramebufferTexture2D(GlDispatchTable.GL_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
            GlDispatchTable.GL_TEXTURE_2D, _fboColorTex, 0);
        uint status = _gl.CheckFramebufferStatus(GlDispatchTable.GL_FRAMEBUFFER);
        if (status != GlDispatchTable.GL_FRAMEBUFFER_COMPLETE)
        {
            throw new InvalidOperationException($"GL present FBO incomplete: 0x{status:X4}.");
        }
        _fboWidth = width;
        _fboHeight = height;
    }

    internal void EnsureUploadTexture(int width, int height)
    {
        if (_uploadTex != 0 && _uploadWidth == width && _uploadHeight == height)
        {
            return;
        }
        if (_uploadTex == 0)
        {
            _uploadTex = _gl.GenTexture();
        }
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, _uploadTex);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_BASE_LEVEL, 0);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MAX_LEVEL, 0);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_NEAREST);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_NEAREST);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
        _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, (int)GlDispatchTable.GL_RGBA8, width, height, 0,
            GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, 0);
        _uploadWidth = width;
        _uploadHeight = height;
    }

    internal void UploadCpuAndBlit(ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        EnsureUploadTexture(width, height);
        _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, _uploadTex);
        _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);
        fixed (byte* p = rgbaPixels)
        {
            _gl.TexSubImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, 0, 0, width, height,
                GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, p);
        }
        BlitOnly(_uploadTex, width, height);
        _gl.Finish();
    }

    internal void BlitOnly(uint sourceGlTex, int width, int height)
    {
        EnsureFbo(width, height);
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, _fbo);
        uint att = GlDispatchTable.GL_COLOR_ATTACHMENT0;
        _gl.DrawBuffers(1, &att);
        _gl.Viewport(0, 0, width, height);
        _gl.Disable(GlDispatchTable.GL_DEPTH_TEST);
        _gl.Disable(GlDispatchTable.GL_CULL_FACE);
        _gl.Disable(GlDispatchTable.GL_BLEND);

        _gl.UseProgram(_program);
        _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, sourceGlTex);
        if (_uColorLoc >= 0) _gl.Uniform1i(_uColorLoc, 0);
        _gl.BindVertexArray(_vao);
        _gl.DrawArrays(GlDispatchTable.GL_TRIANGLES, 0, 3);
        _gl.BindVertexArray(0);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, 0);
        _gl.UseProgram(0);
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0);
    }

    internal byte[] BlitAndReadTopDown(uint sourceGlTex, int width, int height)
    {
        BlitOnly(sourceGlTex, width, height);
        _gl.Finish();

        int rowBytes = checked(width * 4);
        var bottomUp = new byte[checked(rowBytes * height)];
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, _fbo);
        _gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
        _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
        fixed (byte* p = bottomUp)
        {
            _gl.ReadPixels(0, 0, width, height, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, p);
        }
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0);
        _gl.CheckError("BlitAndReadTopDown");

        // Flip GL bottom-up framebuffer readback back to top-down row order to compare with Vulkan ReadPixels.
        var topDown = new byte[bottomUp.Length];
        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(bottomUp, (height - 1 - y) * rowBytes, topDown, y * rowBytes, rowBytes);
        }
        return topDown;
    }

    public void Dispose()
    {
        if (_disposed) return;
        IDisposable scope;
        try
        {
            scope = _ctx.EnterScope();
        }
        catch (ObjectDisposedException)
        {
            _uploadTex = 0;
            _fboColorTex = 0;
            _fbo = 0;
            _vao = 0;
            _program = 0;
            _disposed = true;
            return;
        }
        using (scope)
        {
            _disposed = true;
            _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0);
            _gl.BindVertexArray(0);
            _gl.UseProgram(0);
            if (_uploadTex != 0) { _gl.DeleteTexture(_uploadTex); _uploadTex = 0; }
            if (_fboColorTex != 0) { _gl.DeleteTexture(_fboColorTex); _fboColorTex = 0; }
            if (_fbo != 0) { _gl.DeleteFramebuffer(_fbo); _fbo = 0; }
            if (_vao != 0) { _gl.DeleteVertexArray(_vao); _vao = 0; }
            if (_program != 0) { _gl.DeleteProgram(_program); _program = 0; }
        }
    }
}
