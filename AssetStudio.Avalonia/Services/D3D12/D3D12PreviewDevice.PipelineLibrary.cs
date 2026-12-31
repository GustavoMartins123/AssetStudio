using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private readonly string? _libraryDirectory = Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY");
    private PipelineLibrary? _pipelineLibrary;
    internal long PipelineLibraryHits { get; private set; }
    internal string? PipelineLibraryDiagnostic { get; private set; }
    internal bool SupportsPipelineLibrary => (Optional(19, 1, 0).GetValueOrDefault() & 2) != 0;

    internal static ShaderContentDigest LibraryIdentity(long luid, string driver, bool software, int shaderModel, int rootVersion)
        => ShaderContentDigest.ComputeUtf8(FormattableString.Invariant(
            $"D3D12-PSO-1/{RuntimeInformation.ProcessArchitecture}/{luid:X16}/{driver}/{software}/{shaderModel:X}/{rootVersion}"));

    private void EnsurePipelineLibrary()
    {
        if (_pipelineLibrary == null && _libraryDirectory != null) OpenPipelineLibrary(_libraryDirectory);
    }

    internal void OpenPipelineLibrary(string directory)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pipelineLibrary != null || _pipelineStates.Count != 0)
            throw new InvalidOperationException("Select the D3D12 pipeline library before creating any PSOs.");
        if (!Path.IsPathFullyQualified(directory) || new Uri(Path.GetFullPath(directory)).IsUnc)
            throw new ArgumentException("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY requires an absolute local directory.");
        if (!SupportsPipelineLibrary)
            throw new NotSupportedException("D3D12_SHADER_CACHE_SUPPORT_LIBRARY is unavailable on this device.");
        if (!Version.TryParse(DriverVersion, out _))
            throw new NotSupportedException("D3D12 pipeline library requires a verified driver version.");
        var identity = LibraryIdentity(AdapterLuid, DriverVersion, IsSoftware, ShaderModel, RootSignatureVersion);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, identity.ToHexString() + ".pso");
        long start = Stopwatch.GetTimestamp();
        try { _pipelineLibrary = new PipelineLibrary(_device, path, identity); }
        finally { PipelineLibraryMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
        PipelineLibraryDiagnostic = _pipelineLibrary.Diagnostic;
    }

    private void ClosePipelineLibrary(bool save)
    {
        using var library = _pipelineLibrary;
        _pipelineLibrary = null;
        if (save) library?.Save();
    }

    // A single writer owns the index and native blob together. A known key that fails to
    // load is an error, not a cache miss. The index also avoids expected misses in InfoQueue.
    private sealed class PipelineLibrary : IDisposable
    {
        private const int HeaderSize = 96;
        private readonly FileStream _lease;
        private readonly string _path;
        private readonly ShaderContentDigest _identity;
        private readonly HashSet<ShaderContentDigest> _keys = [];
        private MemoryMappedViewAccessor? _view;
        private nint _library;
        private bool _dirty;
        internal string? Diagnostic { get; private set; }

        internal PipelineLibrary(nint device, string path, ShaderContentDigest identity)
        {
            _path = path;
            _identity = identity;
            _lease = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            nint device1 = 0;
            try
            {
                Guid iid = new("77acce80-638e-4e65-8895-c1f23386863e");
                Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(device)[0])
                    (device, &iid, &device1), "ID3D12Device1");
                if (File.Exists(path))
                {
                    try { Read(device1); }
                    catch (InvalidDataException failure)
                    {
                        ReleaseNative();
                        _keys.Clear();
                        Diagnostic = $"Rebuilding the D3D12 pipeline library. {failure.Message}";
                        Logger.Warning(Diagnostic);
                    }
                }
                if (_library == 0) Check(Create(device1, null, 0), "CreatePipelineLibrary");
            }
            catch { Dispose(); throw; }
            finally { Release(device1); }
        }

        private int Create(nint device, byte* data, nuint length)
        {
            Guid iid = new("c64226a8-9201-46af-b4cc-53fb9ff7414f");
            nint library = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, byte*, nuint, Guid*, nint*, int>)V(device)[44])
                (device, data, length, &iid, &library);
            if (hr >= 0) _library = library;
            return hr;
        }

        private void Read(nint device)
        {
            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[HeaderSize];
            if (stream.Length < header.Length) throw new InvalidDataException("Truncated PSO header.");
            stream.ReadExactly(header);
            int count = BinaryPrimitives.ReadInt32LittleEndian(header[72..]);
            long length = BinaryPrimitives.ReadInt64LittleEndian(header[80..]);
            long offset = HeaderSize + (long)count * ShaderContentDigest.ByteSize;
            if (!header[32..40].SequenceEqual("ASPSO001"u8) || ShaderContentDigest.ReadFrom(header[40..]) != _identity ||
                count <= 0 || length <= 0 || stream.Length - offset != length)
                throw new InvalidDataException("Incompatible or truncated PSO index or driver blob.");
            Span<byte> digest = stackalloc byte[ShaderContentDigest.ByteSize];
            stream.Position = digest.Length;
            SHA256.HashData(stream, digest);
            if (!digest.SequenceEqual(header[..digest.Length])) throw new InvalidDataException("PSO checksum mismatch.");
            stream.Position = HeaderSize;
            for (int i = 0; i < count; ++i)
            {
                stream.ReadExactly(digest);
                if (!_keys.Add(ShaderContentDigest.ReadFrom(digest)))
                    throw new InvalidDataException("Duplicate key in the PSO index.");
            }

            using var file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read,
                HandleInheritability.None, leaveOpen: true);
            var view = file.CreateViewAccessor(offset, length, MemoryMappedFileAccess.Read);
            byte* address = null;
            try { view.SafeMemoryMappedViewHandle.AcquirePointer(ref address); }
            catch { view.Dispose(); throw; }
            // CreatePipelineLibrary borrows this address. Hold the view and its pointer until COM Release.
            _view = view;
            int result = Create(device, address + view.PointerOffset, checked((nuint)length));
            if ((uint)result is 0x80070057 or 0x887e0001 or 0x887e0002)
                throw new InvalidDataException($"Driver rejected the PSO library (0x{result:X8}).");
            Check(result, "CreatePipelineLibrary from disk");
        }

        internal bool Contains(ShaderContentDigest key) => _keys.Contains(key);

        internal int Load(ShaderContentDigest key, void* desc, bool compute, Guid* iid, nint* state)
        {
            fixed (char* name = key.ToHexString())
                return ((delegate* unmanaged[Stdcall]<nint, char*, void*, Guid*, nint*, int>)V(_library)[compute ? 10 : 9])
                    (_library, name, desc, iid, state);
        }

        internal void Store(ShaderContentDigest key, nint state)
        {
            fixed (char* name = key.ToHexString())
                Check(((delegate* unmanaged[Stdcall]<nint, char*, nint, int>)V(_library)[8])
                    (_library, name, state), "StorePipeline");
            _keys.Add(key);
            _dirty = true;
        }

        internal void Save()
        {
            if (!_dirty) return;
            long length = checked((long)((delegate* unmanaged[Stdcall]<nint, nuint>)V(_library)[11])(_library));
            if (length == 0) throw new InvalidDataException("D3D12 returned an empty serialized PSO library.");
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            try
            {
                using (stream) Write(stream, length);
                ReleaseNative();
                File.Move(temporary, _path, overwrite: true);
            }
            catch { File.Delete(temporary); throw; }
        }

        private void Write(FileStream stream, long length)
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            header.Clear();
            "ASPSO001"u8.CopyTo(header[32..]);
            _identity.WriteTo(header[40..]);
            BinaryPrimitives.WriteInt32LittleEndian(header[72..], _keys.Count);
            BinaryPrimitives.WriteInt64LittleEndian(header[80..], length);
            stream.Write(header);
            Span<byte> digest = stackalloc byte[ShaderContentDigest.ByteSize];
            foreach (var key in _keys)
            {
                key.WriteTo(digest);
                stream.Write(digest);
            }
            long offset = stream.Position;
            stream.SetLength(checked(offset + length));
            stream.Flush();
            using (var file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.ReadWrite,
                       HandleInheritability.None, leaveOpen: true))
            using (var view = file.CreateViewAccessor(offset, length, MemoryMappedFileAccess.ReadWrite))
            {
                byte* address = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
                try
                {
                    Check(((delegate* unmanaged[Stdcall]<nint, byte*, nuint, int>)V(_library)[12])
                        (_library, address + view.PointerOffset, checked((nuint)length)), "SerializePipelineLibrary");
                }
                finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
                view.Flush();
            }
            stream.Position = digest.Length;
            SHA256.HashData(stream, digest);
            stream.Position = 0;
            stream.Write(digest);
            stream.Flush(flushToDisk: true);
        }

        private void ReleaseNative()
        {
            Release(_library);
            _library = 0;
            if (_view == null) return;
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _view = null;
        }

        public void Dispose()
        {
            ReleaseNative();
            _lease.Dispose();
        }
    }
}
