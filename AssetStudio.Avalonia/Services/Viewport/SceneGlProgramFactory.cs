#nullable enable
using System;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>Creates a linked program in the current context. Shader objects are
/// marked for deletion after attachment, including failure paths.</summary>
internal static class SceneGlProgramFactory
{
    internal static int CreateShaderProgram(string glslVersion, string precision, string vertexSource,
        string fragmentSource, string programName)
    {
        int program = GL.CreateProgram();
        try
        {
            Attach(program, ShaderType.VertexShader, $"{glslVersion}\n{vertexSource}");
            Attach(program, ShaderType.FragmentShader, $"{glslVersion}\n{precision}\n{fragmentSource}");
            GL.LinkProgram(program);
            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int status);
            if (status == 0)
                throw new InvalidOperationException($"Shader link error ({programName}): {GL.GetProgramInfoLog(program)}");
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
}
