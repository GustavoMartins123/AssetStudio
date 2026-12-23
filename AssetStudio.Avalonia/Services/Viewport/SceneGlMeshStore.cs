#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia.Services.Viewport;

internal sealed class SceneUniqueGpuMesh
{
    public int Vao;
    public int VertexVbo;
    public int ElementEbo;
    public int VertexCount;
    public int IndexCount;
    public int WireframeEbo { get; internal set; }
    public int WireframeIndexCount { get; internal set; }
    internal int[]? WireframeSourceIndices;
    public int DebugAttrVbo;
    public Scene3DMeshDebugMode DebugAttrMode;
    public bool DebugAttrPopulated;
}

/// <summary>Render-thread owner of the resident mesh table and shared instance VBO.
/// Session and animation meshes borrow the VBO but are released by their respective caches
/// before Release is called. Destruction must run with the owning GL context current.</summary>
internal sealed class SceneGlMeshStore
{
    private const int SceneVertexFloatStride = 8; // 3 pos + 3 normal + 2 uv
    private const int SceneVertexByteStride = SceneVertexFloatStride * sizeof(float); // 32 bytes
    private const int InstanceFloatStride = 32; // 16 mat4 + 4 tint + 4 uvScaleOffset + 4 pbrParams + 4 emissionAndMode
    private const int InstanceByteStride = InstanceFloatStride * sizeof(float); // 128 bytes
    private int sceneInstanceVbo;
    private int sceneInstanceVboCapacityInstances;
    internal bool IsReady => sceneInstanceVbo != 0;
    internal SceneUniqueGpuMesh[]? Meshes { get; private set; }
    internal int Revision { get; private set; }

    internal void EnsureCapacity(int count)
    {
        EnsureSceneInstanceVboAllocated();
        if (count <= 0 || Meshes is { } current && current.Length >= count) return;
        var next = new SceneUniqueGpuMesh[count];
        if (Meshes is { } previous) Array.Copy(previous, next, previous.Length);
        Meshes = next;
        Revision++;
    }

    internal void Replace(int index, float[] vertices, int[] indices, bool isGles)
    {
        var slots = Meshes ?? throw new InvalidOperationException("Scene mesh storage is not initialized.");
        var old = slots[index];
        slots[index] = Create(vertices, indices, isGles);
        Revision++;
        if (old != null) Delete(old);
    }

    internal void Release()
    {
        var meshes = Meshes;
        int instanceVbo = sceneInstanceVbo;
        Meshes = null;
        sceneInstanceVbo = 0;
        sceneInstanceVboCapacityInstances = 0;
        Revision++;

        if (meshes != null)
        {
            foreach (var mesh in meshes)
            {
                if (mesh != null)
                {
                    try { Delete(mesh); } catch { }
                }
            }
        }
        if (instanceVbo != 0)
        {
            try { GL.DeleteBuffer(instanceVbo); } catch { }
        }
    }

    internal static void Delete(SceneUniqueGpuMesh mesh)
    {
        if (mesh.Vao != 0) GL.DeleteVertexArray(mesh.Vao);
        if (mesh.VertexVbo != 0) GL.DeleteBuffer(mesh.VertexVbo);
        if (mesh.ElementEbo != 0) GL.DeleteBuffer(mesh.ElementEbo);
        if (mesh.WireframeEbo != 0) GL.DeleteBuffer(mesh.WireframeEbo);
        mesh.WireframeSourceIndices = null;
        if (mesh.DebugAttrVbo != 0) GL.DeleteBuffer(mesh.DebugAttrVbo);
    }

    internal void UploadInstances(float[] data, int writeCursor)
    {
        // Reuse persistent VBO capacity with BufferSubData instead of reallocating BufferData every frame
        GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
        if (writeCursor > sceneInstanceVboCapacityInstances)
        {
            int newCapacity = Math.Max(writeCursor, Math.Max(1024, sceneInstanceVboCapacityInstances * 2));
            sceneInstanceVboCapacityInstances = newCapacity;
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(newCapacity * InstanceByteStride), IntPtr.Zero, BufferUsageHint.StreamDraw);
        }
        GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(writeCursor * InstanceByteStride), data);
    }

    private void EnsureSceneInstanceVboAllocated()
    {
        if (sceneInstanceVbo != 0)
        {
            return;
        }

        const int initialInstanceCapacity = 1024;
        GL.GenBuffers(1, out sceneInstanceVbo);
        try
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(initialInstanceCapacity * InstanceByteStride), IntPtr.Zero, BufferUsageHint.StreamDraw);
            sceneInstanceVboCapacityInstances = initialInstanceCapacity;
        }
        catch
        {
            GL.DeleteBuffer(sceneInstanceVbo);
            sceneInstanceVbo = 0;
            throw;
        }
        finally
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }
    }

    internal SceneUniqueGpuMesh Create(float[] interleavedPosNormUv, int[] indices, bool isGles)
    {
        int meshVao = 0, vbo = 0, ebo = 0;
        try
        {
            meshVao = GL.GenVertexArray();
            GL.BindVertexArray(meshVao);

            vbo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(interleavedPosNormUv.Length * sizeof(float)), interleavedPosNormUv, BufferUsageHint.StaticDraw);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 0);
            GL.EnableVertexAttribArray(1);
            GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 3 * sizeof(float));
            GL.EnableVertexAttribArray(2);
            GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, SceneVertexByteStride, 6 * sizeof(float));

            ebo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
            GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(indices.Length * sizeof(int)), indices, BufferUsageHint.StaticDraw);

            // Enable per-instance attribute slots (4..11) on this VAO with divisor = 1
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            for (int col = 0; col < 4; col++)
            {
                int loc = 4 + col;
                GL.EnableVertexAttribArray(loc);
                GL.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, InstanceByteStride, col * 16);
                GL.VertexAttribDivisor(loc, 1);
            }
            GL.EnableVertexAttribArray(8);
            GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 64);
            GL.VertexAttribDivisor(8, 1);
            GL.EnableVertexAttribArray(9);
            GL.VertexAttribPointer(9, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 80);
            GL.VertexAttribDivisor(9, 1);
            GL.EnableVertexAttribArray(10);
            GL.VertexAttribPointer(10, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 96);
            GL.VertexAttribDivisor(10, 1);
            GL.EnableVertexAttribArray(11);
            GL.VertexAttribPointer(11, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 112);
            GL.VertexAttribDivisor(11, 1);

            return new SceneUniqueGpuMesh
            {
                Vao = meshVao,
                VertexVbo = vbo,
                ElementEbo = ebo,
                VertexCount = interleavedPosNormUv.Length / SceneVertexFloatStride,
                IndexCount = indices.Length,
                WireframeSourceIndices = isGles && indices.Length >= 3 ? indices : null
            };
        }
        catch
        {
            if (meshVao != 0) GL.DeleteVertexArray(meshVao);
            if (vbo != 0) GL.DeleteBuffer(vbo);
            if (ebo != 0) GL.DeleteBuffer(ebo);
            throw;
        }
        finally
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
            GL.BindVertexArray(0);
        }
    }

    internal void Draw(SceneUniqueGpuMesh gpuMesh, int baseInstance, int instanceCount, bool drawLines, bool supportsBaseInstanceDraw)
    {
        GL.BindVertexArray(gpuMesh.Vao);
        if (drawLines && gpuMesh.WireframeEbo == 0 && gpuMesh.WireframeSourceIndices != null)
        {
            EnsureWireframeEbo(gpuMesh);
        }
        bool useWireframeLines = drawLines && gpuMesh.WireframeEbo != 0 && gpuMesh.WireframeIndexCount >= 2;
        PrimitiveType primitiveType = useWireframeLines ? PrimitiveType.Lines : PrimitiveType.Triangles;
        int drawCount = useWireframeLines ? gpuMesh.WireframeIndexCount : gpuMesh.IndexCount;

        if (useWireframeLines)
        {
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, gpuMesh.WireframeEbo);
        }

        try
        {
            if (supportsBaseInstanceDraw)
            {
                GL.DrawElementsInstancedBaseInstance(
                    primitiveType,
                    drawCount,
                    DrawElementsType.UnsignedInt,
                    IntPtr.Zero,
                    instanceCount,
                    baseInstance);
                return;
            }

            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            IntPtr baseByteOffset = (IntPtr)(baseInstance * InstanceByteStride);
            GL.VertexAttribPointer(4, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 0);
            GL.VertexAttribPointer(5, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 16);
            GL.VertexAttribPointer(6, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 32);
            GL.VertexAttribPointer(7, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 48);
            GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 64);
            GL.VertexAttribPointer(9, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 80);
            GL.VertexAttribPointer(10, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 96);
            GL.VertexAttribPointer(11, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 112);

            GL.DrawElementsInstanced(primitiveType, drawCount, DrawElementsType.UnsignedInt, IntPtr.Zero, instanceCount);
        }
        finally
        {
            if (useWireframeLines)
            {
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, gpuMesh.ElementEbo);
            }
        }
    }

    private static void EnsureWireframeEbo(SceneUniqueGpuMesh gpuMesh)
    {
        var sourceIndices = gpuMesh.WireframeSourceIndices;
        gpuMesh.WireframeSourceIndices = null;
        if (gpuMesh.WireframeEbo != 0 || sourceIndices == null || sourceIndices.Length < 3)
        {
            return;
        }

        var lineIndices = BuildTriangleEdgeLineIndices(sourceIndices);
        if (lineIndices.Length < 2)
        {
            return;
        }

        int wireframeEbo = 0;
        try
        {
            wireframeEbo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, wireframeEbo);
            GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(lineIndices.Length * sizeof(int)), lineIndices, BufferUsageHint.StaticDraw);
            gpuMesh.WireframeEbo = wireframeEbo;
            gpuMesh.WireframeIndexCount = lineIndices.Length;
            wireframeEbo = 0;
        }
        finally
        {
            if (wireframeEbo != 0)
            {
                GL.DeleteBuffer(wireframeEbo);
            }
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, gpuMesh.ElementEbo);
        }
    }

    internal static int[] BuildTriangleEdgeLineIndices(int[]? triangleIndices)
        => triangleIndices == null ? Array.Empty<int>() : BuildTriangleEdgeLineIndices(triangleIndices.AsSpan());

    internal static int[] BuildTriangleEdgeLineIndices(ReadOnlySpan<int> triangleIndices)
    {
        int triCount = triangleIndices.Length / 3;
        if (triCount <= 0)
        {
            return Array.Empty<int>();
        }
        var lineIndices = new int[triCount * 6];
        int dst = 0;
        int limit = triCount * 3;
        for (int i = 0; i < limit; i += 3)
        {
            int a = triangleIndices[i];
            int b = triangleIndices[i + 1];
            int c = triangleIndices[i + 2];
            lineIndices[dst] = a;
            lineIndices[dst + 1] = b;
            lineIndices[dst + 2] = b;
            lineIndices[dst + 3] = c;
            lineIndices[dst + 4] = c;
            lineIndices[dst + 5] = a;
            dst += 6;
        }

        return lineIndices;
    }

    internal void ReleaseDebugAttributes()
    {
        var meshes = Meshes;
        if (meshes == null) return;
        for (int i = 0; i < meshes.Length; i++)
        {
            var m = meshes[i];
            if (m == null) continue;
            if (m.DebugAttrVbo != 0)
            {
                if (m.Vao != 0)
                {
                    GL.BindVertexArray(m.Vao);
                    GL.DisableVertexAttribArray(3);
                }
                GL.DeleteBuffer(m.DebugAttrVbo);
                m.DebugAttrVbo = 0;
            }
            m.DebugAttrPopulated = false;
            m.DebugAttrMode = Scene3DMeshDebugMode.None;
        }
        GL.BindVertexArray(0);
    }
}
