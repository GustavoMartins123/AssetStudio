using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AssetStudio
{
    public interface IImported
    {
        ImportedFrame RootFrame { get; }
        List<ImportedMesh> MeshList { get; }
        List<ImportedMaterial> MaterialList { get; }
        List<ImportedTexture> TextureList { get; }
        List<ImportedKeyframedAnimation> AnimationList { get; }
        List<ImportedMorph> MorphList { get; }
        List<ImportedCamera> CameraList => new List<ImportedCamera>(0);
        List<ImportedLight> LightList => new List<ImportedLight>(0);
    }

    public class ImportedWrapper : IImported
    {
        public ImportedFrame RootFrame { get; set; }
        public List<ImportedMesh> MeshList { get; set; }
        public List<ImportedMaterial> MaterialList { get; set; }
        public List<ImportedTexture> TextureList { get; set; }
        public List<ImportedKeyframedAnimation> AnimationList { get; set; }
        public List<ImportedMorph> MorphList { get; set; }
        public List<ImportedCamera> CameraList { get; set; }
        public List<ImportedLight> LightList { get; set; }

        public ImportedWrapper(IImported source)
        {
            RootFrame = source.RootFrame;
            MeshList = source.MeshList;
            MaterialList = source.MaterialList;
            TextureList = source.TextureList;
            AnimationList = source.AnimationList;
            MorphList = source.MorphList;
            CameraList = source.CameraList;
            LightList = source.LightList;
        }
    }

    public sealed class ImportedScriptSpawnMetadata
    {
        public string ScriptClass { get; set; } = string.Empty;
        public string FieldPath { get; set; } = string.Empty;
        public string SourceKind { get; set; } = string.Empty;
        public string Confidence { get; set; } = string.Empty;
        public long OwnerPathId { get; set; }
        public long AnchorTransformPathId { get; set; }
        public string TargetFileName { get; set; } = string.Empty;
        public long TargetPathId { get; set; }
        public string TargetGuid { get; set; } = string.Empty;
    }

    public sealed class ImportedFrameExtras
    {
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public ushort Tag { get; set; }
        public int Layer { get; set; }
        public bool IsActive { get; set; } = true;
        public bool IsScriptSpawned { get; set; }
        public ImportedScriptSpawnMetadata? ScriptSpawn { get; set; }
    }

    public class ImportedCamera
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public ImportedFrame? TargetFrame { get; set; }
        public bool IsOrthographic { get; set; }
        public float FieldOfViewDegrees { get; set; } = 60f;
        public float OrthographicSize { get; set; } = 5f;
        public float AspectRatio { get; set; }
        public float NearClipPlane { get; set; } = 0.3f;
        public float FarClipPlane { get; set; } = 1000f;
        public uint ClearFlags { get; set; } = 1;
        public float Depth { get; set; }
        public bool Enabled { get; set; } = true;
    }

    public enum ImportedLightType
    {
        Directional = 0,
        Point = 1,
        Spot = 2,
        Area = 3
    }

    public class ImportedLight
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public ImportedFrame? TargetFrame { get; set; }
        public ImportedLightType Type { get; set; } = ImportedLightType.Point;
        public Color Color { get; set; } = new Color(1f, 1f, 1f, 1f);
        public float Intensity { get; set; } = 1f;
        public float Range { get; set; } = 10f;
        public float SpotAngleDegrees { get; set; } = 30f;
        public float InnerSpotAngleDegrees { get; set; }
        public int ShadowType { get; set; }
        public bool Enabled { get; set; } = true;
    }

    public class ImportedFrame
    {
        public string Name { get; set; } = string.Empty;
        public Vector3 LocalRotation { get; set; }
        public Vector3 LocalPosition { get; set; }
        public Vector3 LocalScale { get; set; }
        public ImportedFrame? Parent { get; set; }
        public ImportedFrameExtras? Extras { get; set; }
        public bool IsInitiallyHidden { get; set; }
        public string? HiddenReason { get; set; }

        private List<ImportedFrame> children;

        public ImportedFrame this[int i] => children[i];

        public int Count => children.Count;

        public string Path
        {
            get
            {
                var frame = this;
                var path = frame.Name;
                while (frame.Parent != null)
                {
                    frame = frame.Parent;
                    path = frame.Name + "/" + path;
                }
                return path;
            }
        }

        public ImportedFrame(int childrenCount = 0)
        {
            children = new List<ImportedFrame>(childrenCount);
        }

        public void AddChild(ImportedFrame obj)
        {
            children.Add(obj);
            obj.Parent?.Remove(obj);
            obj.Parent = this;
        }

        public void Remove(ImportedFrame frame)
        {
            children.Remove(frame);
        }

        public ImportedFrame? FindFrameByPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }
            var name = path.Substring(path.LastIndexOf('/') + 1);
            foreach (var frame in FindChilds(name))
            {
                var framePath = frame.Path;
                if (string.Equals(framePath, path, StringComparison.Ordinal)
                    || (framePath.Length > path.Length
                        && framePath[framePath.Length - path.Length - 1] == '/'
                        && framePath.EndsWith(path, StringComparison.Ordinal)))
                {
                    return frame;
                }
            }
            return null;
        }

        public ImportedFrame? FindRelativeFrameWithPath(string path)
        {
            var subs = path.Split(new[] { '/' }, 2);
            foreach (var child in children)
            {
                if (child.Name == subs[0])
                {
                    if (subs.Length == 1)
                    {
                        return child;
                    }
                    else
                    {
                        var result = child.FindRelativeFrameWithPath(subs[1]);
                        if (result != null)
                            return result;
                    }
                }
            }
            return null;
        }

        public ImportedFrame? FindFrame(string name)
        {
            if (Name == name)
            {
                return this;
            }
            foreach (var child in children)
            {
                var frame = child.FindFrame(name);
                if (frame != null)
                {
                    return frame;
                }
            }
            return null;
        }

        public ImportedFrame? FindChild(string name, bool recursive = true)
        {
            foreach (var child in children)
            {
                if (recursive)
                {
                    var frame = child.FindFrame(name);
                    if (frame != null)
                    {
                        return frame;
                    }
                }
                else
                {
                    if (child.Name == name)
                    {
                        return child;
                    }
                }
            }
            return null;
        }

        public IEnumerable<ImportedFrame> FindChilds(string name)
        {
            if (Name == name)
            {
                yield return this;
            }
            foreach (var child in children)
            {
                foreach (var item in child.FindChilds(name))
                {
                    yield return item;
                }
            }
        }
    }

    /// <summary>
    /// Thread-safe append-only temporary disk store for large export payloads (encoded textures and
    /// flat mesh geometry) so scene export does not pin gigabytes of LOH arrays in managed RAM.
    /// </summary>
    public sealed class ExportBinaryBlobStore : IDisposable
    {
        private const int BufferBytes = 65536;
        private readonly object _ioLock = new object();
        private FileStream? _stream;
        private long _length;
        private bool _disposed;

        public string TempFilePath { get; }
        public long TotalBytesWritten
        {
            get
            {
                lock (_ioLock)
                {
                    return _length;
                }
            }
        }

        public bool IsDisposed
        {
            get
            {
                lock (_ioLock)
                {
                    return _disposed;
                }
            }
        }

        public ExportBinaryBlobStore(string? tempDirectory = null)
        {
            var dir = !string.IsNullOrWhiteSpace(tempDirectory)
                ? tempDirectory
                : AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false);
            Directory.CreateDirectory(dir);
            TempFilePath = Path.Combine(dir, $"as_export_blob_{Guid.NewGuid():N}.tmp");
            _stream = new FileStream(
                TempFilePath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                BufferBytes,
                FileOptions.DeleteOnClose);
        }

        public (long Offset, int Length) Append(ReadOnlySpan<byte> bytes)
        {
            lock (_ioLock)
            {
                ObjectDisposedException.ThrowIf(_disposed || _stream == null, this);
                long offset = _length;
                if (bytes.Length > 0)
                {
                    if (_stream.Position != offset)
                    {
                        _stream.Position = offset;
                    }
                    _stream.Write(bytes);
                    _length += bytes.Length;
                }
                return (offset, bytes.Length);
            }
        }

        public (long Offset, int Length) AppendFromMemoryStream(MemoryStream source)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (source.TryGetBuffer(out ArraySegment<byte> segment))
            {
                return Append(segment.AsSpan());
            }

            long savedPos = source.Position;
            source.Position = 0;
            try
            {
                return AppendFromStream(source);
            }
            finally
            {
                source.Position = savedPos;
            }
        }

        public (long Offset, int Length) AppendFromStream(Stream source)
        {
            ArgumentNullException.ThrowIfNull(source);
            byte[] rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
            try
            {
                lock (_ioLock)
                {
                    ObjectDisposedException.ThrowIf(_disposed || _stream == null, this);
                    long offset = _length;
                    if (_stream.Position != offset)
                    {
                        _stream.Position = offset;
                    }

                    long written = 0;
                    int read;
                    while ((read = source.Read(rented, 0, BufferBytes)) > 0)
                    {
                        _stream.Write(rented, 0, read);
                        written += read;
                    }

                    _length += written;
                    return (offset, checked((int)written));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public long AppendFlatMeshData(ImportedFlatMeshData flatData)
        {
            ArgumentNullException.ThrowIfNull(flatData);
            lock (_ioLock)
            {
                ObjectDisposedException.ThrowIf(_disposed || _stream == null, this);
                long offset = _length;
                if (_stream.Position != offset)
                {
                    _stream.Position = offset;
                }

                void WriteFloats(float[]? arr)
                {
                    if (arr != null && arr.Length > 0)
                    {
                        var bytes = MemoryMarshal.AsBytes(arr.AsSpan());
                        _stream.Write(bytes);
                        _length += bytes.Length;
                    }
                }

                WriteFloats(flatData.Positions);
                WriteFloats(flatData.Normals);
                WriteFloats(flatData.Tangents);
                WriteFloats(flatData.Colors);
                if (flatData.Uvs != null)
                {
                    for (int u = 0; u < flatData.Uvs.Length; u++)
                    {
                        WriteFloats(flatData.Uvs[u]);
                    }
                }
                if (flatData.Indices != null && flatData.Indices.Length > 0)
                {
                    var idxBytes = MemoryMarshal.AsBytes(flatData.Indices.AsSpan());
                    _stream.Write(idxBytes);
                    _length += idxBytes.Length;
                }

                return offset;
            }
        }

        public ImportedFlatMeshData ReadFlatMeshData(ImportedSpilledFlatMesh descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            int vertexCount = descriptor.VertexCount;
            int indexCount = descriptor.IndexCount;

            var positions = new float[checked(vertexCount * 3)];
            float[]? normals = descriptor.HasNormals ? new float[checked(vertexCount * 3)] : null;
            float[]? tangents = descriptor.HasTangents ? new float[checked(vertexCount * 4)] : null;
            float[]? colors = descriptor.HasColors ? new float[checked(vertexCount * 4)] : null;
            float[]?[]? uvs = null;
            if (descriptor.UvMask != 0)
            {
                uvs = new float[8][];
                for (int u = 0; u < 8; u++)
                {
                    if ((descriptor.UvMask & (1 << u)) != 0)
                    {
                        uvs[u] = new float[checked(vertexCount * 2)];
                    }
                }
            }
            var indices = new int[indexCount];

            lock (_ioLock)
            {
                ObjectDisposedException.ThrowIf(_disposed || _stream == null, this);
                _stream.Position = descriptor.Offset;

                void ReadFloats(float[]? arr)
                {
                    if (arr != null && arr.Length > 0)
                    {
                        _stream.ReadExactly(MemoryMarshal.AsBytes(arr.AsSpan()));
                    }
                }

                ReadFloats(positions);
                ReadFloats(normals);
                ReadFloats(tangents);
                ReadFloats(colors);
                if (uvs != null)
                {
                    for (int u = 0; u < 8; u++)
                    {
                        ReadFloats(uvs[u]);
                    }
                }
                if (indices.Length > 0)
                {
                    _stream.ReadExactly(MemoryMarshal.AsBytes(indices.AsSpan()));
                }
            }

            return new ImportedFlatMeshData
            {
                VertexCount = vertexCount,
                Positions = positions,
                Normals = normals,
                Tangents = tangents,
                Colors = colors,
                Uvs = uvs,
                Indices = indices,
                Submeshes = descriptor.Submeshes
            };
        }

        public int ReadInto(long offset, Span<byte> destination)
        {
            if (destination.Length == 0)
            {
                return 0;
            }

            lock (_ioLock)
            {
                ObjectDisposedException.ThrowIf(_disposed || _stream == null, this);
                if (offset < 0 || offset >= _length)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(destination.Length, _length - offset);
                _stream.Position = offset;
                int totalRead = 0;
                while (totalRead < toRead)
                {
                    int read = _stream.Read(destination.Slice(totalRead, toRead - totalRead));
                    if (read <= 0)
                    {
                        break;
                    }
                    totalRead += read;
                }
                return totalRead;
            }
        }

        public byte[] ReadBytes(long offset, int length)
        {
            if (length <= 0)
            {
                return Array.Empty<byte>();
            }

            var bytes = new byte[length];
            int read = ReadInto(offset, bytes);
            if (read != length)
            {
                throw new EndOfStreamException($"Expected {length} bytes from export blob store at offset {offset}, read {read}.");
            }
            return bytes;
        }

        public void CopySliceTo(long offset, long length, Stream destination)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (length <= 0)
            {
                return;
            }

            int chunkSize = (int)Math.Min(BufferBytes, length);
            byte[] rented = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                lock (_ioLock)
                {
                    ObjectDisposedException.ThrowIf(_disposed || _stream == null, this);
                    _stream.Position = offset;
                    long remaining = length;
                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(chunkSize, remaining);
                        int read = _stream.Read(rented, 0, toRead);
                        if (read <= 0)
                        {
                            throw new EndOfStreamException($"Unexpected end of export blob store while copying {length} bytes from offset {offset}.");
                        }
                        destination.Write(rented, 0, read);
                        remaining -= read;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public void Dispose()
        {
            FileStream? streamToDispose;
            lock (_ioLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                streamToDispose = _stream;
                _stream = null;
            }

            try
            {
                streamToDispose?.Dispose();
            }
            catch
            {
            }

            try
            {
                if (!string.IsNullOrEmpty(TempFilePath) && File.Exists(TempFilePath))
                {
                    File.Delete(TempFilePath);
                }
            }
            catch
            {
            }
        }
    }

    public sealed class ImportedFlatSubmesh
    {
        public string Material { get; set; } = string.Empty;
        public int BaseVertex { get; set; }
        public int IndexOffset { get; set; }
        public int IndexCount { get; set; }
    }

    public sealed class ImportedFlatMeshData
    {
        public int VertexCount { get; set; }
        public float[] Positions { get; set; } = Array.Empty<float>();
        public float[]? Normals { get; set; }
        public float[]? Tangents { get; set; }
        public float[]? Colors { get; set; }
        public float[]?[]? Uvs { get; set; }
        public int[] Indices { get; set; } = Array.Empty<int>();
        public ImportedFlatSubmesh[] Submeshes { get; set; } = Array.Empty<ImportedFlatSubmesh>();

        public long EstimateByteSize()
        {
            long bytes = 0;
            if (Positions != null) bytes += (long)Positions.Length * sizeof(float);
            if (Normals != null) bytes += (long)Normals.Length * sizeof(float);
            if (Tangents != null) bytes += (long)Tangents.Length * sizeof(float);
            if (Colors != null) bytes += (long)Colors.Length * sizeof(float);
            if (Uvs != null)
            {
                for (int u = 0; u < Uvs.Length; u++)
                {
                    if (Uvs[u] != null) bytes += (long)Uvs[u]!.Length * sizeof(float);
                }
            }
            if (Indices != null) bytes += (long)Indices.Length * sizeof(int);
            return bytes;
        }
    }

    public sealed class ImportedSpilledFlatMesh
    {
        public ExportBinaryBlobStore Store { get; }
        public long Offset { get; }
        public int VertexCount { get; }
        public int IndexCount { get; }
        public bool HasNormals { get; }
        public bool HasTangents { get; }
        public bool HasColors { get; }
        public byte UvMask { get; }
        public ImportedFlatSubmesh[] Submeshes { get; }

        private ImportedSpilledFlatMesh(
            ExportBinaryBlobStore store,
            long offset,
            int vertexCount,
            int indexCount,
            bool hasNormals,
            bool hasTangents,
            bool hasColors,
            byte uvMask,
            ImportedFlatSubmesh[] submeshes)
        {
            Store = store;
            Offset = offset;
            VertexCount = vertexCount;
            IndexCount = indexCount;
            HasNormals = hasNormals;
            HasTangents = hasTangents;
            HasColors = hasColors;
            UvMask = uvMask;
            Submeshes = submeshes;
        }

        public static ImportedSpilledFlatMesh Spill(ExportBinaryBlobStore store, ImportedFlatMeshData flatData)
        {
            ArgumentNullException.ThrowIfNull(store);
            ArgumentNullException.ThrowIfNull(flatData);

            byte uvMask = 0;
            if (flatData.Uvs != null)
            {
                int uvLen = Math.Min(8, flatData.Uvs.Length);
                for (int u = 0; u < uvLen; u++)
                {
                    if (flatData.Uvs[u] != null && flatData.Uvs[u]!.Length > 0)
                    {
                        uvMask |= (byte)(1 << u);
                    }
                }
            }

            long offset = store.AppendFlatMeshData(flatData);
            return new ImportedSpilledFlatMesh(
                store,
                offset,
                flatData.VertexCount,
                flatData.Indices?.Length ?? 0,
                flatData.Normals != null && flatData.Normals.Length > 0,
                flatData.Tangents != null && flatData.Tangents.Length > 0,
                flatData.Colors != null && flatData.Colors.Length > 0,
                uvMask,
                flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>());
        }

        public ImportedSpilledFlatMesh WithSubmeshes(ImportedFlatSubmesh[] submeshes)
        {
            return new ImportedSpilledFlatMesh(
                Store,
                Offset,
                VertexCount,
                IndexCount,
                HasNormals,
                HasTangents,
                HasColors,
                UvMask,
                submeshes ?? Array.Empty<ImportedFlatSubmesh>());
        }

        public ImportedFlatMeshData ReadFlatData() => Store.ReadFlatMeshData(this);
    }

    public class ImportedMesh
    {
        private List<ImportedVertex>? _vertexList;
        private List<ImportedSubmesh>? _submeshList;

        public string Path { get; set; } = string.Empty;
        public string? SourceMeshName { get; set; }
        public string? GeometryKey { get; set; }
        public ImportedFrame? TargetFrame { get; set; }
        public ImportedFlatMeshData? FlatData { get; set; }
        public ImportedSpilledFlatMesh? SpilledFlatData { get; set; }
        public bool HasFlatData => FlatData != null || SpilledFlatData != null;

        public int EffectiveVertexCount =>
            FlatData?.VertexCount
            ?? SpilledFlatData?.VertexCount
            ?? _vertexList?.Count
            ?? 0;

        public List<ImportedVertex> VertexList
        {
            get
            {
                if (_vertexList == null)
                {
                    if (HasFlatData)
                    {
                        MaterializeLegacyListsFromFlatData();
                    }
                    else
                    {
                        _vertexList = new List<ImportedVertex>();
                    }
                }
                return _vertexList!;
            }
            set
            {
                _vertexList = value;
                FlatData = null;
                SpilledFlatData = null;
            }
        }

        public List<ImportedSubmesh> SubmeshList
        {
            get
            {
                if (_submeshList == null)
                {
                    if (HasFlatData)
                    {
                        MaterializeLegacyListsFromFlatData();
                    }
                    else
                    {
                        _submeshList = new List<ImportedSubmesh>();
                    }
                }
                return _submeshList!;
            }
            set
            {
                _submeshList = value;
                FlatData = null;
                SpilledFlatData = null;
            }
        }

        public List<ImportedBone>? BoneList { get; set; }
        public bool hasNormal { get; set; }
        public bool[] hasUV { get; set; } = Array.Empty<bool>();
        public bool hasTangent { get; set; }
        public bool hasColor { get; set; }

        public ImportedFlatSubmesh[]? GetFlatSubmeshes() => FlatData?.Submeshes ?? SpilledFlatData?.Submeshes;

        public ImportedFlatMeshData? TryReadFlatData()
        {
            if (FlatData != null)
            {
                return FlatData;
            }
            return SpilledFlatData?.ReadFlatData();
        }

        public bool HasAnySubmeshFaces()
        {
            var flatSubs = GetFlatSubmeshes();
            if (flatSubs != null)
            {
                for (int i = 0; i < flatSubs.Length; i++)
                {
                    if (flatSubs[i] != null && flatSubs[i].IndexCount >= 3)
                    {
                        return true;
                    }
                }
                return false;
            }

            if (_submeshList == null || _submeshList.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < _submeshList.Count; i++)
            {
                var faces = _submeshList[i]?.FaceList;
                if (faces != null && faces.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }

        public void SetFlatData(ImportedFlatMeshData flatData)
        {
            FlatData = flatData ?? throw new ArgumentNullException(nameof(flatData));
            SpilledFlatData = null;
            _vertexList = null;
            _submeshList = null;
        }

        public void SetSpilledFlatData(ImportedSpilledFlatMesh spilledData)
        {
            SpilledFlatData = spilledData ?? throw new ArgumentNullException(nameof(spilledData));
            FlatData = null;
            _vertexList = null;
            _submeshList = null;
        }

        public void ReleaseMeshPayload()
        {
            FlatData = null;
            SpilledFlatData = null;
            _vertexList = null;
            _submeshList = null;
        }

        private void MaterializeLegacyListsFromFlatData()
        {
            var flat = TryReadFlatData();
            if (flat == null)
            {
                _vertexList ??= new List<ImportedVertex>();
                _submeshList ??= new List<ImportedSubmesh>();
                return;
            }

            int vertexCount = flat.VertexCount;
            var vertices = new List<ImportedVertex>(vertexCount);
            var pos = flat.Positions;
            var norms = flat.Normals;
            var tans = flat.Tangents;
            var cols = flat.Colors;
            var uvs = flat.Uvs;

            for (int i = 0; i < vertexCount; i++)
            {
                int i3 = i * 3;
                int i4 = i * 4;
                var v = new ImportedVertex
                {
                    Vertex = new Vector3(pos[i3], pos[i3 + 1], pos[i3 + 2]),
                    UV = new float[8][]
                };
                if (norms != null && i3 + 2 < norms.Length)
                {
                    v.Normal = new Vector3(norms[i3], norms[i3 + 1], norms[i3 + 2]);
                }
                if (tans != null && i4 + 3 < tans.Length)
                {
                    v.Tangent = new Vector4(tans[i4], tans[i4 + 1], tans[i4 + 2], tans[i4 + 3]);
                }
                if (cols != null && i4 + 3 < cols.Length)
                {
                    v.Color = new Color(cols[i4], cols[i4 + 1], cols[i4 + 2], cols[i4 + 3]);
                }
                if (uvs != null)
                {
                    int i2 = i * 2;
                    for (int u = 0; u < 8 && u < uvs.Length; u++)
                    {
                        var uvArr = uvs[u];
                        if (uvArr != null && i2 + 1 < uvArr.Length)
                        {
                            v.UV[u] = new[] { uvArr[i2], uvArr[i2 + 1] };
                        }
                    }
                }
                vertices.Add(v);
            }

            var flatSubs = flat.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
            var submeshes = new List<ImportedSubmesh>(flatSubs.Length);
            var indices = flat.Indices ?? Array.Empty<int>();
            for (int s = 0; s < flatSubs.Length; s++)
            {
                var fs = flatSubs[s];
                int faceCount = fs.IndexCount / 3;
                var faces = new List<ImportedFace>(faceCount);
                int end = Math.Min(fs.IndexOffset + faceCount * 3, indices.Length);
                for (int idx = fs.IndexOffset; idx + 2 < end; idx += 3)
                {
                    faces.Add(new ImportedFace
                    {
                        VertexIndices = new[] { indices[idx], indices[idx + 1], indices[idx + 2] }
                    });
                }
                submeshes.Add(new ImportedSubmesh
                {
                    Material = fs.Material,
                    BaseVertex = fs.BaseVertex,
                    FaceList = faces
                });
            }

            _vertexList = vertices;
            _submeshList = submeshes;
            FlatData = null;
            SpilledFlatData = null;
        }
    }

    public class ImportedSubmesh
    {
        public List<ImportedFace> FaceList { get; set; } = new List<ImportedFace>();
        public string Material { get; set; } = string.Empty;
        public int BaseVertex { get; set; }
    }

    public class ImportedVertex
    {
        public Vector3 Vertex { get; set; }
        public Vector3 Normal { get; set; }
        public float[][] UV { get; set; } = Array.Empty<float[]>();
        public Vector4 Tangent { get; set; }
        public Color Color { get; set; }
        public float[] Weights { get; set; } = Array.Empty<float>();
        public int[] BoneIndices { get; set; } = Array.Empty<int>();
    }

    public class ImportedFace
    {
        public int[] VertexIndices { get; set; } = Array.Empty<int>();
    }

    public class ImportedBone
    {
        public string? Path { get; set; }
        public Matrix4x4 Matrix { get; set; }
    }

    public sealed class ImportedUnityShaderMetadata
    {
        public string ShaderName { get; set; } = string.Empty;
        public string Classification { get; set; } = string.Empty;
        public int? RenderQueue { get; set; }
        public string? RenderType { get; set; }
        public List<string> Keywords { get; set; } = new List<string>();
        public Dictionary<string, float> FloatProperties { get; set; } = new Dictionary<string, float>(StringComparer.Ordinal);
        public Dictionary<string, float[]> ColorProperties { get; set; } = new Dictionary<string, float[]>(StringComparer.Ordinal);
        public Dictionary<string, string> TextureProperties { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, float[]> TextureTransforms { get; set; } = new Dictionary<string, float[]>(StringComparer.Ordinal);
        public Dictionary<string, string> Tags { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public class ImportedMaterial
    {
        public string Name { get; set; } = string.Empty;
        public Color Diffuse { get; set; }
        public Color Ambient { get; set; }
        public Color Specular { get; set; }
        public Color Emissive { get; set; }
        public Color Reflection { get; set; }
        public float Shininess { get; set; }
        public float Transparency { get; set; }
        public float? Metallic { get; set; }
        public float? Smoothness { get; set; }
        public float? Roughness { get; set; }
        public float? AlphaCutoff { get; set; }
        public float? SurfaceMode { get; set; }
        public float? BumpScale { get; set; }
        public float? OcclusionStrength { get; set; }
        public float? TransmissionFactor { get; set; }
        public float? Ior { get; set; }
        public bool IsUnlit { get; set; }
        public bool DoubleSided { get; set; }
        public ImportedUnityShaderMetadata? UnityShaderMetadata { get; set; }
        public List<ImportedMaterialTexture> Textures { get; set; } = new List<ImportedMaterialTexture>();
    }

    public class ImportedMaterialTexture
    {
        public string Name { get; set; } = string.Empty;
        public int Dest { get; set; }
        public Vector2 Offset { get; set; }
        public Vector2 Scale { get; set; }
        public int UvChannel { get; set; }
        public int? WrapU { get; set; }
        public int? WrapV { get; set; }
        public int? FilterMode { get; set; }
        public int? AnisoLevel { get; set; }
        public float? MipBias { get; set; }
    }

    public class ImportedTexture
    {
        private byte[]? _data;
        private ExportBinaryBlobStore? _blobStore;
        private long _blobOffset;
        private int _blobLength;

        public bool ExplicitlySelected { get; set; }
        public string Name { get; set; }

        public bool HasData => (_data != null && _data.Length > 0) || (_blobStore != null && _blobLength > 0);
        public int DataLength => _data != null ? _data.Length : (_blobStore != null ? _blobLength : 0);
        public bool IsDiskBacked => _blobStore != null && _data == null;

        public byte[]? Data
        {
            get
            {
                if (_data != null)
                {
                    return _data;
                }
                if (_blobStore != null && _blobLength > 0)
                {
                    return _blobStore.ReadBytes(_blobOffset, _blobLength);
                }
                return null;
            }
            set
            {
                _data = value;
                _blobStore = null;
                _blobOffset = 0;
                _blobLength = 0;
            }
        }

        public ImportedTexture(MemoryStream stream, string name)
        {
            Name = name;
            _data = stream.ToArray();
        }

        public ImportedTexture(byte[] data, string name)
        {
            Name = name;
            _data = data;
        }

        public ImportedTexture(ExportBinaryBlobStore blobStore, long offset, int length, string name)
        {
            _blobStore = blobStore ?? throw new ArgumentNullException(nameof(blobStore));
            _blobOffset = offset;
            _blobLength = length;
            Name = name;
        }

        public int ReadHeader(Span<byte> buffer)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }
            if (_data != null)
            {
                int count = Math.Min(buffer.Length, _data.Length);
                _data.AsSpan(0, count).CopyTo(buffer);
                return count;
            }
            if (_blobStore != null && _blobLength > 0)
            {
                int count = Math.Min(buffer.Length, _blobLength);
                return _blobStore.ReadInto(_blobOffset, buffer.Slice(0, count));
            }
            return 0;
        }

        public void CopyDataTo(Stream destination)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (_data != null)
            {
                destination.Write(_data, 0, _data.Length);
                return;
            }
            if (_blobStore != null && _blobLength > 0)
            {
                _blobStore.CopySliceTo(_blobOffset, _blobLength, destination);
            }
        }

        public byte[]? ReadBytesTransient()
        {
            if (_data != null)
            {
                return _data;
            }
            if (_blobStore != null && _blobLength > 0)
            {
                return _blobStore.ReadBytes(_blobOffset, _blobLength);
            }
            return null;
        }

        public void ReleaseData()
        {
            _data = null;
            _blobStore = null;
            _blobOffset = 0;
            _blobLength = 0;
        }
    }

    public class ImportedKeyframedAnimation
    {
        public string Name { get; set; } = string.Empty;
        public float SampleRate { get; set; }
        public List<ImportedAnimationKeyframedTrack> TrackList { get; set; } = new List<ImportedAnimationKeyframedTrack>();

        public ImportedAnimationKeyframedTrack FindTrack(string? path)
        {
            var track = TrackList.Find(x => x.Path == path);
            if (track == null)
            {
                track = new ImportedAnimationKeyframedTrack { Path = path };
                TrackList.Add(track);
            }

            return track;
        }
    }

    public class ImportedAnimationKeyframedTrack
    {
        public string? Path { get; set; }
        public List<ImportedKeyframe<Vector3>> Scalings = new List<ImportedKeyframe<Vector3>>();
        public List<ImportedKeyframe<Vector3>> Rotations = new List<ImportedKeyframe<Vector3>>();
        public List<ImportedKeyframe<Vector3>> Translations = new List<ImportedKeyframe<Vector3>>();
        public List<ImportedKeyframe<float>> Visibilities = new List<ImportedKeyframe<float>>();
        public List<ImportedBlendShape> BlendShapes { get; set; } = new List<ImportedBlendShape>();

        public ImportedBlendShape? BlendShape
        {
            get => BlendShapes.Count > 0 ? BlendShapes[0] : null;
            set
            {
                if (value == null)
                {
                    BlendShapes.Clear();
                }
                else if (BlendShapes.Count == 0)
                {
                    BlendShapes.Add(value);
                }
                else
                {
                    BlendShapes[0] = value;
                }
            }
        }

        public ImportedBlendShape FindOrCreateBlendShape(string channelName)
        {
            for (int i = 0; i < BlendShapes.Count; i++)
            {
                if (string.Equals(BlendShapes[i].ChannelName, channelName, StringComparison.Ordinal))
                {
                    return BlendShapes[i];
                }
            }

            var blendShape = new ImportedBlendShape { ChannelName = channelName };
            BlendShapes.Add(blendShape);
            return blendShape;
        }
    }

    public class ImportedKeyframe<T>
    {
        public float time { get; set; }
        public T value { get; set; }
        public bool isStepped { get; set; }

        public ImportedKeyframe(float time, T value, bool isStepped = false)
        {
            this.time = time;
            this.value = value;
            this.isStepped = isStepped;
        }
    }

    public class ImportedBlendShape
    {
        public string ChannelName = string.Empty;
        public List<ImportedKeyframe<float>> Keyframes = new List<ImportedKeyframe<float>>();
    }

    public class ImportedMorph
    {
        public string Path { get; set; } = string.Empty;
        public List<ImportedMorphChannel> Channels { get; set; } = new List<ImportedMorphChannel>();
    }

    public class ImportedMorphChannel
    {
        public string Name { get; set; } = string.Empty;
        public List<ImportedMorphKeyframe> KeyframeList { get; set; } = new List<ImportedMorphKeyframe>();
    }

    public class ImportedMorphKeyframe
    {
        public bool hasNormals { get; set; }
        public bool hasTangents { get; set; }
        public float Weight { get; set; }
        public List<ImportedMorphVertex> VertexList { get; set; } = new List<ImportedMorphVertex>();
    }

    public class ImportedMorphVertex
    {
        public uint Index { get; set; }
        public ImportedVertex Vertex { get; set; } = new ImportedVertex();
    }

    public static class ImportedHelpers
    {
        public static ImportedMesh? FindMesh(string path, List<ImportedMesh> importedMeshList)
        {
            foreach (var mesh in importedMeshList)
            {
                if (mesh.Path == path)
                {
                    return mesh;
                }
            }

            return null;
        }

        public static ImportedMaterial? FindMaterial(string name, List<ImportedMaterial> importedMats)
        {
            foreach (var mat in importedMats)
            {
                if (mat.Name == name)
                {
                    return mat;
                }
            }

            return null;
        }

        public static ImportedTexture? FindTexture(string? name, List<ImportedTexture> importedTextureList)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            foreach (var tex in importedTextureList)
            {
                if (tex.Name == name)
                {
                    return tex;
                }
            }

            return null;
        }
    }
}
