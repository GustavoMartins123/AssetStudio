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
    internal long VertexVboLogicalBytes;
    internal long VertexVboCapacityBytes;
    internal long ElementEboLogicalBytes;
    internal long ElementEboCapacityBytes;
    internal long WireframeEboLogicalBytes;
    internal long WireframeEboCapacityBytes;
    internal long DebugAttrVboLogicalBytes;
    internal long DebugAttrVboCapacityBytes;
    internal int BoundInstanceVboGeneration;
    internal bool IsResidentInStore;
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
    private const long BufferAlignmentBytes = 256L;
    private int sceneInstanceVbo;
    private int sceneInstanceVboCapacityInstances;
    private int _sceneInstanceVboGeneration;
    private long _vertexBufferBytes;
    private long _indexBufferBytes;
    private long _instanceBufferBytes;
    private long _instanceBufferLogicalBytes;
    private int _instanceConsecutiveUndersizedUpdates;
    private long _instancePeakRecentUsedBytes;
    internal bool IsReady => sceneInstanceVbo != 0;
    internal SceneUniqueGpuMesh[]? Meshes { get; private set; }
    internal int Revision { get; private set; }
    internal long VertexBufferBytes => SaturatingAdd(_vertexBufferBytes, _instanceBufferBytes);
    internal long IndexBufferBytes => _indexBufferBytes;
    internal long InstanceBufferCapacityBytes => _instanceBufferBytes;
    internal long InstanceBufferLogicalBytes => _instanceBufferLogicalBytes;

    internal GpuMemoryCategoryBreakdown CaptureMemoryBreakdown() => new(
        VertexBuffersBytes: SaturatingAdd(_vertexBufferBytes, _instanceBufferBytes),
        IndexBuffersBytes: _indexBufferBytes);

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
        if (old != null && old.Vao != 0 && old.VertexVbo != 0 && old.ElementEbo != 0)
        {
            long vertexBytes = checked((long)vertices.Length * sizeof(float));
            long indexBytes = checked((long)indices.Length * sizeof(int));
            try
            {
                GL.BindVertexArray(0);
                if (old.WireframeEbo != 0)
                {
                    GL.DeleteBuffer(old.WireframeEbo);
                    old.WireframeEbo = 0;
                    old.WireframeIndexCount = 0;
                    if (old.IsResidentInStore)
                    {
                        _indexBufferBytes = Math.Max(0L, _indexBufferBytes - old.WireframeEboCapacityBytes);
                    }
                    old.WireframeEboCapacityBytes = 0L;
                    old.WireframeEboLogicalBytes = 0L;
                }
                if (old.DebugAttrVbo != 0)
                {
                    GL.BindVertexArray(old.Vao);
                    GL.DisableVertexAttribArray(3);
                    GL.DeleteBuffer(old.DebugAttrVbo);
                    old.DebugAttrVbo = 0;
                    old.DebugAttrPopulated = false;
                    old.DebugAttrMode = Scene3DMeshDebugMode.None;
                    if (old.IsResidentInStore)
                    {
                        _vertexBufferBytes = Math.Max(0L, _vertexBufferBytes - old.DebugAttrVboCapacityBytes);
                    }
                    old.DebugAttrVboCapacityBytes = 0L;
                    old.DebugAttrVboLogicalBytes = 0L;
                }

                long prevVertexCap = old.VertexVboCapacityBytes;
                long prevIndexCap = old.ElementEboCapacityBytes;

                long newVertexCap = prevVertexCap;
                ExecuteWithGlOomRetry(() =>
                {
                    DrainGlErrors();
                    GL.BindBuffer(BufferTarget.ArrayBuffer, old.VertexVbo);
                    if (vertexBytes <= prevVertexCap)
                    {
                        if (vertexBytes > 0L)
                        {
                            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, checked((IntPtr)vertexBytes), vertices);
                        }
                        newVertexCap = prevVertexCap;
                    }
                    else
                    {
                        long targetCap = GpuBufferGrowthPolicy.ComputeBucketedCapacity(vertexBytes, prevVertexCap, BufferAlignmentBytes);
                        if (targetCap == vertexBytes)
                        {
                            GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)targetCap), vertices, BufferUsageHint.StaticDraw);
                        }
                        else
                        {
                            GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)targetCap), IntPtr.Zero, BufferUsageHint.StaticDraw);
                            if (vertexBytes > 0L)
                            {
                                GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, checked((IntPtr)vertexBytes), vertices);
                            }
                        }
                        newVertexCap = targetCap;
                    }
                    CheckGlError("SceneGlMeshStore.Replace.VertexVbo", newVertexCap);
                });

                long newIndexCap = prevIndexCap;
                ExecuteWithGlOomRetry(() =>
                {
                    DrainGlErrors();
                    GL.BindBuffer(BufferTarget.ElementArrayBuffer, old.ElementEbo);
                    if (indexBytes <= prevIndexCap)
                    {
                        if (indexBytes > 0L)
                        {
                            GL.BufferSubData(BufferTarget.ElementArrayBuffer, IntPtr.Zero, checked((IntPtr)indexBytes), indices);
                        }
                        newIndexCap = prevIndexCap;
                    }
                    else
                    {
                        long targetCap = GpuBufferGrowthPolicy.ComputeBucketedCapacity(indexBytes, prevIndexCap, BufferAlignmentBytes);
                        if (targetCap == indexBytes)
                        {
                            GL.BufferData(BufferTarget.ElementArrayBuffer, checked((IntPtr)targetCap), indices, BufferUsageHint.StaticDraw);
                        }
                        else
                        {
                            GL.BufferData(BufferTarget.ElementArrayBuffer, checked((IntPtr)targetCap), IntPtr.Zero, BufferUsageHint.StaticDraw);
                            if (indexBytes > 0L)
                            {
                                GL.BufferSubData(BufferTarget.ElementArrayBuffer, IntPtr.Zero, checked((IntPtr)indexBytes), indices);
                            }
                        }
                        newIndexCap = targetCap;
                    }
                    CheckGlError("SceneGlMeshStore.Replace.ElementEbo", newIndexCap);
                });

                if (old.IsResidentInStore)
                {
                    _vertexBufferBytes = Math.Max(0L, SaturatingAdd(_vertexBufferBytes - prevVertexCap, newVertexCap));
                    _indexBufferBytes = Math.Max(0L, SaturatingAdd(_indexBufferBytes - prevIndexCap, newIndexCap));
                }
                else
                {
                    _vertexBufferBytes = SaturatingAdd(_vertexBufferBytes, newVertexCap);
                    _indexBufferBytes = SaturatingAdd(_indexBufferBytes, newIndexCap);
                    old.IsResidentInStore = true;
                }

                old.VertexVboCapacityBytes = newVertexCap;
                old.VertexVboLogicalBytes = vertexBytes;
                old.ElementEboCapacityBytes = newIndexCap;
                old.ElementEboLogicalBytes = indexBytes;
                old.VertexCount = interleavedCount(vertices.Length);
                old.IndexCount = indices.Length;
                old.WireframeSourceIndices = isGles && indices.Length >= 3 ? indices : null;
                Revision++;
                return;
            }
            catch
            {
                RemoveMeshBytes(old);
                slots[index] = null!;
                try { Delete(old); } catch { }
                Revision++;
                throw;
            }
            finally
            {
                GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                GL.BindVertexArray(0);
            }
        }

        var created = Create(vertices, indices, isGles);
        created.IsResidentInStore = true;
        _vertexBufferBytes = SaturatingAdd(_vertexBufferBytes, SaturatingAdd(created.VertexVboCapacityBytes, created.DebugAttrVboCapacityBytes));
        _indexBufferBytes = SaturatingAdd(_indexBufferBytes, SaturatingAdd(created.ElementEboCapacityBytes, created.WireframeEboCapacityBytes));
        slots[index] = created;
        Revision++;
        if (old != null)
        {
            RemoveMeshBytes(old);
            Delete(old);
        }
    }

    public bool EvictMesh(int meshIndex)
    {
        var slots = Meshes;
        if (slots == null || (uint)meshIndex >= (uint)slots.Length)
        {
            return false;
        }

        var mesh = slots[meshIndex];
        if (mesh == null)
        {
            return false;
        }

        slots[meshIndex] = null!;
        RemoveMeshBytes(mesh);
        Revision++;
        Delete(mesh);
        return true;
    }

    internal void Release()
    {
        var meshes = Meshes;
        int instanceVbo = sceneInstanceVbo;
        Meshes = null;
        sceneInstanceVbo = 0;
        sceneInstanceVboCapacityInstances = 0;
        _vertexBufferBytes = 0L;
        _indexBufferBytes = 0L;
        _instanceBufferBytes = 0L;
        _instanceBufferLogicalBytes = 0L;
        _instanceConsecutiveUndersizedUpdates = 0;
        _instancePeakRecentUsedBytes = 0L;
        Revision++;

        if (meshes != null)
        {
            foreach (var mesh in meshes)
            {
                if (mesh != null)
                {
                    mesh.IsResidentInStore = false;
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
        mesh.IsResidentInStore = false;
        if (mesh.Vao != 0)
        {
            GL.DeleteVertexArray(mesh.Vao);
            mesh.Vao = 0;
        }
        if (mesh.VertexVbo != 0)
        {
            GL.DeleteBuffer(mesh.VertexVbo);
            mesh.VertexVbo = 0;
        }
        if (mesh.ElementEbo != 0)
        {
            GL.DeleteBuffer(mesh.ElementEbo);
            mesh.ElementEbo = 0;
        }
        if (mesh.WireframeEbo != 0)
        {
            GL.DeleteBuffer(mesh.WireframeEbo);
            mesh.WireframeEbo = 0;
        }
        mesh.WireframeIndexCount = 0;
        mesh.WireframeSourceIndices = null;
        if (mesh.DebugAttrVbo != 0)
        {
            GL.DeleteBuffer(mesh.DebugAttrVbo);
            mesh.DebugAttrVbo = 0;
        }
        mesh.DebugAttrPopulated = false;
        mesh.DebugAttrMode = Scene3DMeshDebugMode.None;
        mesh.VertexVboCapacityBytes = 0L;
        mesh.VertexVboLogicalBytes = 0L;
        mesh.ElementEboCapacityBytes = 0L;
        mesh.ElementEboLogicalBytes = 0L;
        mesh.WireframeEboCapacityBytes = 0L;
        mesh.WireframeEboLogicalBytes = 0L;
        mesh.DebugAttrVboCapacityBytes = 0L;
        mesh.DebugAttrVboLogicalBytes = 0L;
    }

    internal void UploadInstances(float[] data, int writeCursor)
    {
        if (writeCursor < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(writeCursor));
        }

        long requestedBytes = checked((long)writeCursor * InstanceByteStride);
        bool uploadedData = false;
        GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
        if (requestedBytes > _instanceBufferBytes)
        {
            long newCapacityBytes = GpuBufferGrowthPolicy.ComputeBucketedCapacity(
                requestedBytes,
                Math.Max(_instanceBufferBytes, 1024L * InstanceByteStride),
                InstanceByteStride);
            ExecuteWithGlOomRetry(() =>
            {
                DrainGlErrors();
                GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)newCapacityBytes), IntPtr.Zero, BufferUsageHint.StreamDraw);
                CheckGlError("SceneGlMeshStore.UploadInstances.Grow", newCapacityBytes);
            });
            _instanceBufferBytes = newCapacityBytes;
            sceneInstanceVboCapacityInstances = (int)Math.Min(int.MaxValue, newCapacityBytes / InstanceByteStride);
            _instanceConsecutiveUndersizedUpdates = 0;
            _instancePeakRecentUsedBytes = requestedBytes;
        }
        else
        {
            if (requestedBytes <= _instanceBufferBytes / 4L)
            {
                _instanceConsecutiveUndersizedUpdates++;
                _instancePeakRecentUsedBytes = _instanceConsecutiveUndersizedUpdates == 1
                    ? requestedBytes
                    : Math.Max(_instancePeakRecentUsedBytes, requestedBytes);
            }
            else
            {
                _instanceConsecutiveUndersizedUpdates = 0;
                _instancePeakRecentUsedBytes = requestedBytes;
            }

            if (GpuBufferGrowthPolicy.ShouldShrinkOversized(_instanceBufferBytes, _instancePeakRecentUsedBytes, _instanceConsecutiveUndersizedUpdates))
            {
                long minCapacity = 1024L * InstanceByteStride;
                long shrunkBytes = Math.Max(
                    minCapacity,
                    GpuBufferGrowthPolicy.ComputeShrunkCapacity(_instanceBufferBytes, _instancePeakRecentUsedBytes, InstanceByteStride));
                if (shrunkBytes < _instanceBufferBytes && shrunkBytes >= requestedBytes)
                {
                    int oldVbo = sceneInstanceVbo;
                    int replacement = 0;
                    try
                    {
                        GL.GenBuffers(1, out replacement);
                        DrainGlErrors();
                        GL.BindBuffer(BufferTarget.ArrayBuffer, replacement);
                        GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)shrunkBytes), IntPtr.Zero, BufferUsageHint.StreamDraw);
                        if (writeCursor > 0)
                        {
                            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, checked((IntPtr)requestedBytes), data);
                        }
                        CheckGlError("SceneGlMeshStore.UploadInstances.Shrink", shrunkBytes);

                        sceneInstanceVbo = replacement;
                        _sceneInstanceVboGeneration++;
                        _instanceBufferBytes = shrunkBytes;
                        sceneInstanceVboCapacityInstances = (int)Math.Min(int.MaxValue, shrunkBytes / InstanceByteStride);
                        _instanceConsecutiveUndersizedUpdates = 0;
                        _instancePeakRecentUsedBytes = requestedBytes;
                        uploadedData = true;
                        replacement = 0;

                        RebindResidentInstanceVbo();
                        GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
                        GL.DeleteBuffer(oldVbo);
                    }
                    catch
                    {
                        DrainGlErrors();
                        GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
                    }
                    finally
                    {
                        if (replacement != 0)
                        {
                            GL.DeleteBuffer(replacement);
                        }
                    }
                }
            }
        }

        if (!uploadedData && writeCursor > 0)
        {
            DrainGlErrors();
            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, checked((IntPtr)requestedBytes), data);
            CheckGlError("SceneGlMeshStore.UploadInstances.SubData", requestedBytes);
        }
        _instanceBufferLogicalBytes = requestedBytes;
    }

    private void RebindResidentInstanceVbo()
    {
        var meshes = Meshes;
        if (meshes == null || sceneInstanceVbo == 0)
        {
            return;
        }
        for (int i = 0; i < meshes.Length; i++)
        {
            var mesh = meshes[i];
            if (mesh == null || mesh.Vao == 0)
            {
                continue;
            }
            GL.BindVertexArray(mesh.Vao);
            BindInstanceAttributes(IntPtr.Zero);
            mesh.BoundInstanceVboGeneration = _sceneInstanceVboGeneration;
        }
        GL.BindVertexArray(0);
    }

    private void BindInstanceAttributes(IntPtr baseByteOffset)
    {
        GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
        for (int col = 0; col < 4; col++)
        {
            int loc = 4 + col;
            GL.EnableVertexAttribArray(loc);
            GL.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + col * 16);
            GL.VertexAttribDivisor(loc, 1);
        }
        GL.EnableVertexAttribArray(8);
        GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 64);
        GL.VertexAttribDivisor(8, 1);
        GL.EnableVertexAttribArray(9);
        GL.VertexAttribPointer(9, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 80);
        GL.VertexAttribDivisor(9, 1);
        GL.EnableVertexAttribArray(10);
        GL.VertexAttribPointer(10, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 96);
        GL.VertexAttribDivisor(10, 1);
        GL.EnableVertexAttribArray(11);
        GL.VertexAttribPointer(11, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 112);
        GL.VertexAttribDivisor(11, 1);
    }

    private void EnsureSceneInstanceVboAllocated()
    {
        if (sceneInstanceVbo != 0)
        {
            return;
        }

        const int initialInstanceCapacity = 1024;
        long initialBytes = (long)initialInstanceCapacity * InstanceByteStride;
        int vbo = 0;
        try
        {
            ExecuteWithGlOomRetry(() =>
            {
                if (vbo == 0)
                {
                    GL.GenBuffers(1, out vbo);
                }
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
                GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)initialBytes), IntPtr.Zero, BufferUsageHint.StreamDraw);
                CheckGlError("SceneGlMeshStore.EnsureSceneInstanceVboAllocated", initialBytes);
            });
            sceneInstanceVbo = vbo;
            _sceneInstanceVboGeneration++;
            sceneInstanceVboCapacityInstances = initialInstanceCapacity;
            _instanceBufferBytes = initialBytes;
            _instanceBufferLogicalBytes = 0L;
            _instanceConsecutiveUndersizedUpdates = 0;
            _instancePeakRecentUsedBytes = 0L;
            vbo = 0;
        }
        finally
        {
            if (vbo != 0)
            {
                GL.DeleteBuffer(vbo);
            }
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }
    }

    internal SceneUniqueGpuMesh Create(float[] interleavedPosNormUv, int[] indices, bool isGles)
    {
        long vertexBytes = checked((long)interleavedPosNormUv.Length * sizeof(float));
        long indexBytes = checked((long)indices.Length * sizeof(int));
        int meshVao = 0, vbo = 0, ebo = 0;
        try
        {
            ExecuteWithGlOomRetry(() =>
            {
                if (meshVao == 0)
                {
                    meshVao = GL.GenVertexArray();
                }
                GL.BindVertexArray(meshVao);

                if (vbo == 0)
                {
                    vbo = GL.GenBuffer();
                }
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
                GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)vertexBytes), interleavedPosNormUv, BufferUsageHint.StaticDraw);
                CheckGlError("SceneGlMeshStore.Create.VertexVbo", vertexBytes);
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 0);
                GL.EnableVertexAttribArray(1);
                GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 3 * sizeof(float));
                GL.EnableVertexAttribArray(2);
                GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, SceneVertexByteStride, 6 * sizeof(float));

                if (ebo == 0)
                {
                    ebo = GL.GenBuffer();
                }
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
                GL.BufferData(BufferTarget.ElementArrayBuffer, checked((IntPtr)indexBytes), indices, BufferUsageHint.StaticDraw);
                CheckGlError("SceneGlMeshStore.Create.ElementEbo", indexBytes);
            });

            // Enable per-instance attribute slots (4..11) on this VAO with divisor = 1
            BindInstanceAttributes(IntPtr.Zero);

            return new SceneUniqueGpuMesh
            {
                Vao = meshVao,
                VertexVbo = vbo,
                ElementEbo = ebo,
                VertexCount = interleavedCount(interleavedPosNormUv.Length),
                IndexCount = indices.Length,
                WireframeSourceIndices = isGles && indices.Length >= 3 ? indices : null,
                VertexVboLogicalBytes = vertexBytes,
                VertexVboCapacityBytes = vertexBytes,
                ElementEboLogicalBytes = indexBytes,
                ElementEboCapacityBytes = indexBytes,
                BoundInstanceVboGeneration = _sceneInstanceVboGeneration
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
        if (gpuMesh.BoundInstanceVboGeneration != _sceneInstanceVboGeneration)
        {
            BindInstanceAttributes(IntPtr.Zero);
            gpuMesh.BoundInstanceVboGeneration = _sceneInstanceVboGeneration;
        }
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

    private void EnsureWireframeEbo(SceneUniqueGpuMesh gpuMesh)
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

        long wireframeBytes = checked((long)lineIndices.Length * sizeof(int));
        int wireframeEbo = 0;
        try
        {
            ExecuteWithGlOomRetry(() =>
            {
                if (wireframeEbo == 0)
                {
                    wireframeEbo = GL.GenBuffer();
                }
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, wireframeEbo);
                GL.BufferData(BufferTarget.ElementArrayBuffer, checked((IntPtr)wireframeBytes), lineIndices, BufferUsageHint.StaticDraw);
                CheckGlError("SceneGlMeshStore.EnsureWireframeEbo", wireframeBytes);
            });
            gpuMesh.WireframeEbo = wireframeEbo;
            gpuMesh.WireframeIndexCount = lineIndices.Length;
            gpuMesh.WireframeEboLogicalBytes = wireframeBytes;
            gpuMesh.WireframeEboCapacityBytes = wireframeBytes;
            if (gpuMesh.IsResidentInStore)
            {
                _indexBufferBytes = SaturatingAdd(_indexBufferBytes, wireframeBytes);
            }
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
                if (m.IsResidentInStore)
                {
                    _vertexBufferBytes = Math.Max(0L, _vertexBufferBytes - m.DebugAttrVboCapacityBytes);
                }
                m.DebugAttrVboCapacityBytes = 0L;
                m.DebugAttrVboLogicalBytes = 0L;
            }
            m.DebugAttrPopulated = false;
            m.DebugAttrMode = Scene3DMeshDebugMode.None;
        }
        GL.BindVertexArray(0);
    }

    private void RemoveMeshBytes(SceneUniqueGpuMesh mesh)
    {
        if (!mesh.IsResidentInStore)
        {
            return;
        }
        mesh.IsResidentInStore = false;
        long vBytes = SaturatingAdd(mesh.VertexVboCapacityBytes, mesh.DebugAttrVboCapacityBytes);
        long iBytes = SaturatingAdd(mesh.ElementEboCapacityBytes, mesh.WireframeEboCapacityBytes);
        _vertexBufferBytes = Math.Max(0L, _vertexBufferBytes - vBytes);
        _indexBufferBytes = Math.Max(0L, _indexBufferBytes - iBytes);
    }

    private static int interleavedCount(int floatCount) => floatCount / SceneVertexFloatStride;

    private static long SaturatingAdd(long a, long b)
    {
        if (b <= 0L) return a;
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    private static void ExecuteWithGlOomRetry(Action action)
    {
        try
        {
            action();
        }
        catch (GpuMemoryAllocationException ex) when (ex.FailureKind == GpuAllocationFailureKind.OutOfDeviceMemory && !ex.RecoveryAttempted)
        {
            GL.Finish();
            DrainGlErrors();
            try
            {
                action();
            }
            catch (GpuMemoryAllocationException retryEx)
            {
                throw new GpuMemoryAllocationException(
                    retryEx.Message,
                    retryEx.FailureKind,
                    retryEx.BackendName,
                    requestedBytes: retryEx.RequestedBytes,
                    nativeErrorCode: retryEx.NativeErrorCode,
                    recoveryAttempted: true,
                    innerException: retryEx);
            }
        }
    }

    private static void DrainGlErrors()
    {
        for (int i = 0; i < 32 && GL.GetError() != ErrorCode.NoError; i++)
        {
        }
    }

    private static void CheckGlError(string operation, long requestedBytes = 0L)
    {
        ErrorCode firstError = ErrorCode.NoError;
        bool sawOom = false;
        for (int i = 0; i < 32; i++)
        {
            ErrorCode err = GL.GetError();
            if (err == ErrorCode.NoError)
            {
                break;
            }
            if (err == ErrorCode.OutOfMemory)
            {
                sawOom = true;
            }
            else if (firstError == ErrorCode.NoError)
            {
                firstError = err;
            }
        }

        if (sawOom)
        {
            throw new GpuMemoryAllocationException(
                $"OpenGL out of memory during {operation}.",
                GpuAllocationFailureKind.OutOfDeviceMemory,
                "OpenGL",
                requestedBytes: requestedBytes,
                nativeErrorCode: (int)ErrorCode.OutOfMemory);
        }
        if (firstError != ErrorCode.NoError)
        {
            throw new InvalidOperationException($"OpenGL error {firstError} during {operation}.");
        }
    }
}
