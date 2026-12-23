#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.CLI;
using AssetStudio.Editing;
using SevenZip;
using SevenZip.Compression.LZ;
using SkiaSharp;
using Xunit;
using LzmaDecoder = SevenZip.Compression.LZMA.Decoder;
using LzmaEncoder = SevenZip.Compression.LZMA.Encoder;

namespace AssetStudio.Tests
{
    public sealed class AllocationAndGcPressureTests
    {
        private const int TwoMiB = 2 * 1024 * 1024;
        private const int ThirtyThreeMiB = 33 * 1024 * 1024;
        private const int TestDictSize = 64 * 1024;

        private sealed class RefMarker
        {
            public int Value { get; set; }
        }

        private struct RefHolder
        {
            public int Id;
            public RefMarker? Target;
        }

        private struct UnmanagedEightByte
        {
            public long Value;
        }

        private sealed class TrackingArrayPool<T> : ArrayPool<T>
        {
            private readonly object _gate = new();
            private readonly HashSet<T[]> _live = new(ReferenceEqualityComparer.Instance);

            public int RentCount { get; private set; }
            public int ReturnCount { get; private set; }
            public int DoubleReturnCount { get; private set; }
            public int ForeignReturnCount { get; private set; }
            public int MaxLiveCount { get; private set; }

            public int OutstandingCount
            {
                get
                {
                    lock (_gate)
                    {
                        return _live.Count;
                    }
                }
            }

            public override T[] Rent(int minimumLength)
            {
                var buffer = ArrayPool<T>.Shared.Rent(minimumLength);
                lock (_gate)
                {
                    RentCount++;
                    _live.Add(buffer);
                    if (_live.Count > MaxLiveCount)
                    {
                        MaxLiveCount = _live.Count;
                    }
                }
                return buffer;
            }

            public override void Return(T[] array, bool clearArray = false)
            {
                lock (_gate)
                {
                    ReturnCount++;
                    if (!_live.Remove(array))
                    {
                        if (array.Length == 0)
                        {
                            ForeignReturnCount++;
                        }
                        else
                        {
                            DoubleReturnCount++;
                        }
                    }
                }
                ArrayPool<T>.Shared.Return(array, clearArray);
            }
        }

        private sealed class ThrowingWriteStream : Stream
        {
            public int WriteAttempts { get; private set; }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                WriteAttempts++;
                throw new IOException("Simulated destination write failure.");
            }
        }

        private sealed class CancellingProgress : ICodeProgress
        {
            private readonly CancellationTokenSource _cts;
            public int CallCount { get; private set; }

            public CancellingProgress(CancellationTokenSource cts)
            {
                _cts = cts;
            }

            public void SetProgress(long inSize, long outSize)
            {
                CallCount++;
                _cts.Cancel();
            }
        }

        private static void ForceFullCollection()
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (object[] Buffer, WeakReference[] Targets) RentPopulateAndReturnObjectArray(int length)
        {
            var buffer = BigArrayPool<object>.Shared.Rent(length);
            var targets = new WeakReference[9];
            for (int i = 0; i < 8; i++)
            {
                var item = new object();
                buffer[i] = item;
                targets[i] = new WeakReference(item);
            }

            var tail = new object();
            buffer[length - 1] = tail;
            targets[8] = new WeakReference(tail);

            BigArrayPool<object>.Shared.Return(buffer, clearArray: false);
            return (buffer, targets);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (RefMarker[] Buffer, WeakReference[] Targets) RentPopulateAndReturnRefMarkerArray(int length)
        {
            var buffer = BigArrayPool<RefMarker>.Shared.Rent(length);
            var targets = new WeakReference[9];
            for (int i = 0; i < 8; i++)
            {
                var item = new RefMarker { Value = i + 1 };
                buffer[i] = item;
                targets[i] = new WeakReference(item);
            }

            var tail = new RefMarker { Value = 999 };
            buffer[length - 1] = tail;
            targets[8] = new WeakReference(tail);

            BigArrayPool<RefMarker>.Shared.Return(buffer, clearArray: false);
            return (buffer, targets);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (RefHolder[] Buffer, WeakReference[] Targets) RentPopulateAndReturnRefHolderArray(int length)
        {
            var buffer = BigArrayPool<RefHolder>.Shared.Rent(length);
            var targets = new WeakReference[9];
            for (int i = 0; i < 8; i++)
            {
                var item = new RefMarker { Value = i + 10 };
                buffer[i] = new RefHolder { Id = i, Target = item };
                targets[i] = new WeakReference(item);
            }

            var tail = new RefMarker { Value = 777 };
            buffer[length - 1] = new RefHolder { Id = length - 1, Target = tail };
            targets[8] = new WeakReference(tail);

            BigArrayPool<RefHolder>.Shared.Return(buffer, clearArray: false);
            return (buffer, targets);
        }

        [Fact]
        public void BigArrayPool_ClearsReferenceAndReferenceStructArraysEvenWhenClearArrayIsFalse()
        {
            int largeObjLength = TwoMiB / Unsafe.SizeOf<object>();
            int largeRefLength = TwoMiB / Unsafe.SizeOf<RefMarker>();
            int largeStructLength = TwoMiB / Unsafe.SizeOf<RefHolder>();

            try
            {
                var (smallObjBuf, smallObjRefs) = RentPopulateAndReturnObjectArray(64);
                var (largeObjBuf, largeObjRefs) = RentPopulateAndReturnObjectArray(largeObjLength);
                var (smallMarkerBuf, smallMarkerRefs) = RentPopulateAndReturnRefMarkerArray(64);
                var (largeMarkerBuf, largeMarkerRefs) = RentPopulateAndReturnRefMarkerArray(largeRefLength);
                var (smallStructBuf, smallStructRefs) = RentPopulateAndReturnRefHolderArray(64);
                var (largeStructBuf, largeStructRefs) = RentPopulateAndReturnRefHolderArray(largeStructLength);

                ForceFullCollection();

                foreach (var weak in smallObjRefs.Concat(largeObjRefs)
                    .Concat(smallMarkerRefs).Concat(largeMarkerRefs)
                    .Concat(smallStructRefs).Concat(largeStructRefs))
                {
                    Assert.False(weak.IsAlive);
                }

                GC.KeepAlive(smallObjBuf);
                GC.KeepAlive(largeObjBuf);
                GC.KeepAlive(smallMarkerBuf);
                GC.KeepAlive(largeMarkerBuf);
                GC.KeepAlive(smallStructBuf);
                GC.KeepAlive(largeStructBuf);
            }
            finally
            {
                BigArrayPool<object>.TrimLargeBuffers();
                BigArrayPool<RefMarker>.TrimLargeBuffers();
                BigArrayPool<RefHolder>.TrimLargeBuffers();
            }
        }

        [Fact]
        public void BigArrayPool_AllowsOversizedBuffersWithoutRetainingThemAndReusesBoundedLohBuffers()
        {
            int elemSize = Unsafe.SizeOf<UnmanagedEightByte>();
            int twoMiBLength = TwoMiB / elemSize;
            int thirtyThreeMiBLength = ThirtyThreeMiB / elemSize;

            BigArrayPool<UnmanagedEightByte>.TrimLargeBuffers();
            try
            {
                Assert.Equal(0, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferCount);
                Assert.Equal(0L, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferBytes);

                var oversized = BigArrayPool<UnmanagedEightByte>.Shared.Rent(thirtyThreeMiBLength);
                Assert.True(oversized.Length >= thirtyThreeMiBLength);
                oversized[0] = new UnmanagedEightByte { Value = 0x11223344L };
                oversized[^1] = new UnmanagedEightByte { Value = 0x55667788L };
                BigArrayPool<UnmanagedEightByte>.Shared.Return(oversized, clearArray: false);

                Assert.Equal(0, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferCount);
                Assert.Equal(0L, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferBytes);
                GC.KeepAlive(oversized);

                var oversizedBytes = BigArrayPool<byte>.Shared.Rent(ThirtyThreeMiB);
                Assert.True(oversizedBytes.Length >= ThirtyThreeMiB);
                oversizedBytes[0] = 0x5A;
                oversizedBytes[^1] = 0xA5;
                BigArrayPool<byte>.Shared.Return(oversizedBytes, clearArray: false);

                var first = BigArrayPool<UnmanagedEightByte>.Shared.Rent(twoMiBLength);
                BigArrayPool<UnmanagedEightByte>.Shared.Return(first, clearArray: false);

                Assert.Equal(1, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferCount);
                Assert.Equal((long)first.Length * elemSize, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferBytes);

                var reused = BigArrayPool<UnmanagedEightByte>.Shared.Rent(twoMiBLength);
                Assert.Same(first, reused);
                Assert.Equal(0, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferCount);

                BigArrayPool<UnmanagedEightByte>.Shared.Return(reused, clearArray: false);
                Assert.Equal(1, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferCount);

                var extra1 = BigArrayPool<UnmanagedEightByte>.Shared.Rent(twoMiBLength + 1);
                var extra2 = BigArrayPool<UnmanagedEightByte>.Shared.Rent(twoMiBLength + 2);
                var extra3 = BigArrayPool<UnmanagedEightByte>.Shared.Rent(twoMiBLength + 3);
                BigArrayPool<UnmanagedEightByte>.Shared.Return(extra1, clearArray: false);
                BigArrayPool<UnmanagedEightByte>.Shared.Return(extra2, clearArray: false);
                BigArrayPool<UnmanagedEightByte>.Shared.Return(extra3, clearArray: false);

                Assert.InRange(BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferCount, 1, BigArrayPool<UnmanagedEightByte>.LargeBufferMaxRetainedCount);
                Assert.InRange(BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferBytes, 1L, BigArrayPool<UnmanagedEightByte>.LargeBufferMaxRetainedBytes);

                BigArrayPool<UnmanagedEightByte>.TrimLargeBuffers();
                Assert.Equal(0, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferCount);
                Assert.Equal(0L, BigArrayPool<UnmanagedEightByte>.RetainedLargeBufferBytes);

                GC.KeepAlive(first);
                GC.KeepAlive(extra1);
                GC.KeepAlive(extra2);
                GC.KeepAlive(extra3);
            }
            finally
            {
                BigArrayPool<UnmanagedEightByte>.TrimLargeBuffers();
            }
        }

        private static (byte[] Properties, byte[] Compressed) EncodeLzma(byte[] payload, int dictionarySize = TestDictSize, bool writeEndMarker = false)
        {
            using var input = new MemoryStream(payload, writable: false);
            using var propsStream = new MemoryStream(5);
            using var compressed = new MemoryStream();
            using var encoder = new LzmaEncoder();
            encoder.Configure(dictionarySize: dictionarySize, lc: 3, lp: 0, pb: 2, numFastBytes: 32, writeEndMarker: writeEndMarker);
            encoder.WriteCoderProperties(propsStream);
            encoder.Code(input, compressed, payload.Length, -1, progress: null);
            return (propsStream.ToArray(), compressed.ToArray());
        }

        private static byte[] BuildDeterministicCompressiblePayload(int length)
        {
            var data = new byte[length];
            var rng = new Random(1337);
            int pos = 0;
            while (pos < length)
            {
                int runLen = Math.Min(length - pos, 32 + rng.Next(64));
                byte seed = (byte)rng.Next(256);
                for (int i = 0; i < runLen; i++)
                {
                    data[pos + i] = (byte)(seed + (i & 7));
                }
                pos += runLen;
            }
            return data;
        }

        private static byte[] BuildIncompressiblePayload(int length)
        {
            var data = new byte[length];
            new Random(424242).NextBytes(data);
            return data;
        }

        [Fact]
        public void LzmaDecoder_ReturnsOutWindowBuffersOnRoundtripCorruptedPayloadAndWriteFailure()
        {
            byte[] payload = BuildDeterministicCompressiblePayload(12 * 1024);
            var (props, compressed) = EncodeLzma(payload, TestDictSize);

            var roundtripPool = new TrackingArrayPool<byte>();
            using (var input = new MemoryStream(compressed, writable: false))
            using (var output = new MemoryStream(payload.Length))
            using (var decoder = new LzmaDecoder(roundtripPool))
            {
                decoder.SetDecoderProperties(props);
                decoder.Code(input, output, compressed.Length, payload.Length, progress: null);
                Assert.Equal(payload, output.ToArray());
            }

            Assert.True(roundtripPool.RentCount > 0);
            Assert.Equal(0, roundtripPool.OutstandingCount);
            Assert.Equal(0, roundtripPool.DoubleReturnCount);
            Assert.Equal(0, roundtripPool.ForeignReturnCount);

            // Initial range bytes 0x00, 0x00, 0xCF, 0xF8, 0x00 decode literal 0x01 into OutWindow
            // (renting a buffer), then decode match posSlot 62 (distance >= 0x80000000) which throws DataErrorException.
            byte[] corruptPayload = new byte[64];
            corruptPayload[2] = 0xCF;
            corruptPayload[3] = 0xF8;
            byte[] defaultProps = [0x5D, 0x00, 0x00, 0x01, 0x00];

            var corruptPool = new TrackingArrayPool<byte>();
            using (var corruptInput = new MemoryStream(corruptPayload, writable: false))
            using (var corruptOutput = new MemoryStream())
            {
                using (var decoder = new LzmaDecoder(corruptPool))
                {
                    decoder.SetDecoderProperties(defaultProps);
                    Assert.Throws<DataErrorException>(() =>
                        decoder.Code(corruptInput, corruptOutput, corruptPayload.Length, 1024, progress: null));
                }

                Assert.Equal(0L, corruptOutput.Length);
            }

            Assert.True(corruptPool.RentCount > 0);
            Assert.Equal(0, corruptPool.OutstandingCount);
            Assert.Equal(0, corruptPool.DoubleReturnCount);
            Assert.Equal(0, corruptPool.ForeignReturnCount);

            var outWindowErrorPool = new TrackingArrayPool<byte>();
            using (var uncommittedOutput = new MemoryStream())
            {
                using (var window = new OutWindow(outWindowErrorPool))
                {
                    window.Create(TestDictSize);
                    window.Init(uncommittedOutput, solid: false);
                    window.PutByte(0xAB);
                    window.PutByte(0xCD);
                    Assert.Throws<DataErrorException>(() => window.CopyBlock(TestDictSize, 4));
                }

                Assert.Equal(0L, uncommittedOutput.Length);
            }

            Assert.True(outWindowErrorPool.RentCount > 0);
            Assert.Equal(0, outWindowErrorPool.OutstandingCount);
            Assert.Equal(0, outWindowErrorPool.DoubleReturnCount);
            Assert.Equal(0, outWindowErrorPool.ForeignReturnCount);

            var throwStreamPool = new TrackingArrayPool<byte>();
            var throwingStream = new ThrowingWriteStream();
            using (var input = new MemoryStream(compressed, writable: false))
            using (var decoder = new LzmaDecoder(throwStreamPool))
            {
                decoder.SetDecoderProperties(props);
                Assert.Throws<IOException>(() =>
                    decoder.Code(input, throwingStream, compressed.Length, payload.Length, progress: null));
            }

            Assert.True(throwingStream.WriteAttempts > 0);
            Assert.True(throwStreamPool.RentCount > 0);
            Assert.Equal(0, throwStreamPool.OutstandingCount);
            Assert.Equal(0, throwStreamPool.DoubleReturnCount);
            Assert.Equal(0, throwStreamPool.ForeignReturnCount);

            var releaseStreamPool = new TrackingArrayPool<byte>();
            var releaseThrowingStream = new ThrowingWriteStream();
            var directWindow = new OutWindow(releaseStreamPool);
            directWindow.Create(TestDictSize);
            directWindow.Init(releaseThrowingStream, solid: false);
            directWindow.PutByte(0x42);
            Assert.Throws<IOException>(() => directWindow.ReleaseStream());
            Assert.Equal(1, releaseThrowingStream.WriteAttempts);
            Assert.True(releaseStreamPool.RentCount > 0);
            Assert.Equal(0, releaseStreamPool.OutstandingCount);
            Assert.Equal(0, releaseStreamPool.DoubleReturnCount);
            directWindow.Dispose();
            Assert.Equal(0, releaseStreamPool.OutstandingCount);
            Assert.Equal(0, releaseStreamPool.DoubleReturnCount);
        }

        [Fact]
        public void LzmaEncoder_ReturnsBinTreeSonBuffersOnSuccessCancellationAndEarlyDispose()
        {
            byte[] payload = BuildDeterministicCompressiblePayload(16 * 1024);

            var normalPool = new TrackingArrayPool<uint>();
            byte[] props;
            byte[] compressed;
            using (var input = new MemoryStream(payload, writable: false))
            using (var propsStream = new MemoryStream(5))
            using (var output = new MemoryStream())
            using (var encoder = new LzmaEncoder(normalPool))
            {
                encoder.Configure(dictionarySize: TestDictSize, writeEndMarker: true);
                encoder.WriteCoderProperties(propsStream);
                encoder.Code(input, output, payload.Length, -1, progress: null);
                props = propsStream.ToArray();
                compressed = output.ToArray();
            }

            Assert.True(normalPool.RentCount > 0);
            Assert.Equal(0, normalPool.OutstandingCount);
            Assert.Equal(0, normalPool.DoubleReturnCount);
            Assert.Equal(0, normalPool.ForeignReturnCount);

            using (var verifyIn = new MemoryStream(compressed, writable: false))
            using (var verifyOut = new MemoryStream(payload.Length))
            using (var decoder = new LzmaDecoder())
            {
                decoder.SetDecoderProperties(props);
                decoder.Code(verifyIn, verifyOut, compressed.Length, payload.Length, progress: null);
                Assert.Equal(payload, verifyOut.ToArray());
            }

            var preCancelPool = new TrackingArrayPool<uint>();
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                using var input = new MemoryStream(payload, writable: false);
                using var output = new MemoryStream();
                using var encoder = new LzmaEncoder(preCancelPool);
                encoder.Configure(dictionarySize: TestDictSize, writeEndMarker: false);
                Assert.Throws<OperationCanceledException>(() =>
                    encoder.Code(input, output, payload.Length, -1, progress: null, cts.Token));
            }

            Assert.True(preCancelPool.RentCount > 0);
            Assert.Equal(0, preCancelPool.OutstandingCount);
            Assert.Equal(0, preCancelPool.DoubleReturnCount);
            Assert.Equal(0, preCancelPool.ForeignReturnCount);

            byte[] incompressible = BuildIncompressiblePayload(32 * 1024);
            var midCancelPool = new TrackingArrayPool<uint>();
            using (var cts = new CancellationTokenSource())
            {
                var progress = new CancellingProgress(cts);
                using var input = new MemoryStream(incompressible, writable: false);
                using var output = new MemoryStream();
                var encoder = new LzmaEncoder(midCancelPool);
                encoder.Configure(dictionarySize: TestDictSize, writeEndMarker: false);
                Assert.Throws<OperationCanceledException>(() =>
                    encoder.Code(input, output, incompressible.Length, -1, progress, cts.Token));
                Assert.True(progress.CallCount >= 1);
                Assert.True(midCancelPool.OutstandingCount > 0);
                encoder.Dispose();
                encoder.Dispose();
            }

            Assert.True(midCancelPool.RentCount > 0);
            Assert.Equal(0, midCancelPool.OutstandingCount);
            Assert.Equal(0, midCancelPool.DoubleReturnCount);
            Assert.Equal(0, midCancelPool.ForeignReturnCount);
        }

        [Fact]
        public void StagedAssetNames_SupportsMultiPageDrainEarlyDisposeAndRepeatedDispose()
        {
            var expectedNames = new List<string>
            {
                string.Empty,
                "a",
                new('b', 254),
                new('c', 255),
                new('d', 256),
                "日本語_Texture_café_ſ_K",
                new('e', 80 * 1024)
            };

            for (int i = 0; i < 600; i++)
            {
                expectedNames.Add($"Assets/Generated/Chunk_{i:D4}/MeshVariant_{i % 13}");
            }

            using (var staged = new StagedAssetNames())
            {
                for (int i = 0; i < expectedNames.Count; i++)
                {
                    if ((i & 1) == 0)
                    {
                        staged.Append(expectedNames[i].AsSpan());
                    }
                    else
                    {
                        staged.AppendUtf8(Encoding.UTF8.GetBytes(expectedNames[i]));
                    }
                }

                Assert.Equal(expectedNames.Count, staged.Count);
                for (int i = 0; i < expectedNames.Count; i++)
                {
                    string actual = Encoding.UTF8.GetString(staged.Take());
                    Assert.Equal(expectedNames[i], actual);
                }

                Assert.Equal(0, staged.Count);
                Assert.Throws<InvalidOperationException>(() => staged.Take());
            }

            var partial = new StagedAssetNames();
            partial.Append(new string('x', 70 * 1024).AsSpan());
            partial.Append("second_page_item".AsSpan());
            partial.Append(new string('y', 70 * 1024).AsSpan());
            Assert.Equal(3, partial.Count);
            Assert.Equal(70 * 1024, partial.Take().Length);
            Assert.Equal(2, partial.Count);
            partial.Dispose();
            Assert.Equal(0, partial.Count);
            Assert.Throws<InvalidOperationException>(() => partial.Take());
            partial.Dispose();
            partial.Dispose();
        }

        [Fact]
        public void CliNdjsonWriter_StreamsOversizedRecordsWithoutTruncationAndTrimsRetainedBuffers()
        {
            string oversizedText = new string('M', 512 * 1024) + "_café_日本語";
            const string smallText = "small_ok";

            byte[] streamBytes;
            using (var sink = new MemoryStream())
            {
                var writer = new CliNdjsonWriter(sink, leaveOpen: true, autoFlush: false);
                long seq1 = writer.WriteRecord("large", new { text = oversizedText });
                Assert.Equal(1L, seq1);
                AssertBufferTrimmed(writer, expectCharBufferNull: true);

                long seq2 = writer.WriteRecord("small", new { text = smallText });
                Assert.Equal(2L, seq2);
                AssertBufferTrimmed(writer, expectCharBufferNull: true);

                writer.Dispose();
                writer.Dispose();
                AssertBufferReleasedOnDispose(writer);
                Assert.Throws<ObjectDisposedException>(() => writer.WriteRecord("after", new { ok = false }));

                streamBytes = sink.ToArray();
            }

            AssertTwoNdjsonLinesMatch(Encoding.UTF8.GetString(streamBytes), oversizedText, smallText);

            string textOutput;
            using (var stringWriter = new StringWriter())
            {
                var writer = new CliNdjsonWriter(stringWriter, leaveOpen: true, autoFlush: false);
                Assert.Equal(1L, writer.WriteRecord("large", new { text = oversizedText }));
                AssertBufferTrimmed(writer, expectCharBufferNull: true);

                Assert.Equal(2L, writer.WriteRecord("small", new { text = smallText }));
                AssertBufferTrimmed(writer, expectCharBufferNull: false);

                writer.Dispose();
                writer.Dispose();
                AssertBufferReleasedOnDispose(writer);
                Assert.Throws<ObjectDisposedException>(() => writer.WriteRecord("after", new { ok = false }));

                textOutput = stringWriter.ToString();
            }

            AssertTwoNdjsonLinesMatch(textOutput, oversizedText, smallText);
        }

        private static void AssertBufferTrimmed(CliNdjsonWriter writer, bool expectCharBufferNull)
        {
            FieldInfo? bufferWriterField = typeof(CliNdjsonWriter).GetField("_bufferWriter", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(bufferWriterField);
            object? bufferWriter = bufferWriterField.GetValue(writer);
            Assert.NotNull(bufferWriter);

            FieldInfo? bufferField = bufferWriter.GetType().GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(bufferField);
            var backingBuffer = bufferField.GetValue(bufferWriter) as byte[];
            Assert.NotNull(backingBuffer);
            Assert.InRange(backingBuffer.Length, 1, 256 * 1024);

            FieldInfo? charBufferField = typeof(CliNdjsonWriter).GetField("_charBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(charBufferField);
            if (expectCharBufferNull)
            {
                Assert.Null(charBufferField.GetValue(writer));
            }
            else if (charBufferField.GetValue(writer) is char[] charBuffer)
            {
                Assert.InRange(charBuffer.Length, 1, 64 * 1024);
            }
        }

        private static void AssertBufferReleasedOnDispose(CliNdjsonWriter writer)
        {
            FieldInfo? bufferWriterField = typeof(CliNdjsonWriter).GetField("_bufferWriter", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(bufferWriterField);
            object? bufferWriter = bufferWriterField.GetValue(writer);
            Assert.NotNull(bufferWriter);

            FieldInfo? bufferField = bufferWriter.GetType().GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(bufferField);
            var backingBuffer = bufferField.GetValue(bufferWriter) as byte[];
            Assert.NotNull(backingBuffer);
            Assert.Empty(backingBuffer);

            FieldInfo? charBufferField = typeof(CliNdjsonWriter).GetField("_charBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(charBufferField);
            Assert.Null(charBufferField.GetValue(writer));
        }

        private static void AssertTwoNdjsonLinesMatch(string content, string expectedLarge, string expectedSmall)
        {
            string[] lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, lines.Length);

            using (var doc1 = JsonDocument.Parse(lines[0]))
            {
                Assert.Equal(1, doc1.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("large", doc1.RootElement.GetProperty("recordType").GetString());
                Assert.Equal(1L, doc1.RootElement.GetProperty("seq").GetInt64());
                Assert.Equal(expectedLarge, doc1.RootElement.GetProperty("payload").GetProperty("text").GetString());
            }

            using (var doc2 = JsonDocument.Parse(lines[1]))
            {
                Assert.Equal(1, doc2.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("small", doc2.RootElement.GetProperty("recordType").GetString());
                Assert.Equal(2L, doc2.RootElement.GetProperty("seq").GetInt64());
                Assert.Equal(expectedSmall, doc2.RootElement.GetProperty("payload").GetProperty("text").GetString());
            }
        }

        private static SerializedFile CreateVersionOnlySerializedFile(string unityVersion)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.unityVersion = unityVersion;
            return sf;
        }

        private static (AssetIndexArena Arena, List<AssetItem> ReferenceItems) BuildParityArena()
        {
            var sf2022 = CreateVersionOnlySerializedFile("2022.3.0f1");
            var sf2021 = CreateVersionOnlySerializedFile("2021.3.0f1");
            var arena = new AssetIndexArena(64);

            (string File, long PathId, string Name, ClassIDType Type, string Container, long Size, SerializedFile Sf)[] rows =
            [
                ("bundle_a.assets", 10, "hero_mesh", ClassIDType.Mesh, @"assets\characters\Hero.FBX\body", 1024, sf2022),
                ("bundle_a.assets", 11, "HERO_Mesh", ClassIDType.Mesh, "assets/models/crate.fbx/lod0", 2048, sf2021),
                ("bundle_a.assets", 12, "alpha", ClassIDType.Material, "assets/models/crate.fbx2", 512, sf2022),
                ("bundle_a.assets", 13, "Alpha", ClassIDType.Texture2D, "assets/models/crate_fbx", 4096, sf2022),
                ("bundle_a.assets", 14, "zebra", ClassIDType.GameObject, string.Empty, 256, sf2022),
                ("bundle_a.assets", 15, "a_b", ClassIDType.Transform, "dir/a_b", 128, sf2022),
                ("bundle_a.assets", 16, "a[b", ClassIDType.MonoBehaviour, "dir/a[b", 128, sf2022),
                ("bundle_a.assets", 17, "a\\b", ClassIDType.PrefabInstance, "dir/a\\b", 128, sf2022),
                ("bundle_a.assets", 18, "a]b", ClassIDType.Mesh, "dir/a]b", 128, sf2022),
                ("bundle_a.assets", 19, "a^b", ClassIDType.Mesh, "dir/a^b", 128, sf2022),
                ("bundle_a.assets", 20, "a`b", ClassIDType.Mesh, "dir/a`b", 128, sf2022),
                ("bundle_a.assets", 21, "A_B", ClassIDType.Mesh, "dir/A_B", 128, sf2022),
                ("bundle_a.assets", 22, "aZb", ClassIDType.Mesh, "dir/aZb", 128, sf2022),
                ("bundle_a.assets", 23, "ſmall", ClassIDType.Texture2D, "unicode/ſ_item", 300, sf2022),
                ("bundle_a.assets", 24, "Small", ClassIDType.Texture2D, "unicode/s_item", 300, sf2022),
                ("bundle_a.assets", 25, "Kelvin", ClassIDType.Material, "unicode/K_item", 400, sf2022),
                ("bundle_a.assets", 26, "kelvin", ClassIDType.Material, "unicode/k_item", 400, sf2022),
                ("bundle_a.assets", 27, "café", ClassIDType.Mesh, "unicode/café.fbx/sub", 600, sf2022),
                ("bundle_a.assets", 28, "CAFÉ", ClassIDType.Mesh, "unicode/CAFÉ.prefab", 600, sf2021),
                ("bundle_a.assets", 29, "日本語メッシュ", ClassIDType.Mesh, "unicode/日本語/asset", 900, sf2022),
                ("bundle_a.assets", 30, "mesh_日本語", ClassIDType.Mesh, "unicode/jp/item", 900, sf2022),
                ("bundle_a.assets", 1234567890L, "path_match_target", ClassIDType.Texture2D, "assets/ui/icon.png", 64, sf2022),
                ("bundle_a.assets", 42, "dup_name", ClassIDType.Mesh, "assets/dup/same", 777, sf2022),
                ("bundle_b.assets", 42, "dup_name", ClassIDType.Mesh, "assets/dup/same", 777, sf2022),
                ("bundle_c.assets", 42, "DUP_NAME", ClassIDType.Mesh, "assets/dup/SAME", 777, sf2022),
                ("bundle_d.assets", 42, string.Empty, ClassIDType.Material, string.Empty, 777, sf2022),
                ("bundle_e.assets", 42, "dup_name", ClassIDType.Mesh, "assets/dup/same", 777, sf2021),
            ];

            for (int i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                arena.AddRecord(
                    serializedFileName: r.File,
                    originalPath: $"C:/data/{r.File}",
                    pathId: r.PathId,
                    name: r.Name,
                    type: r.Type,
                    container: r.Container,
                    byteStart: i * 16L,
                    byteSize: r.Size,
                    unityVersion: r.Sf.unityVersion,
                    sourceFile: r.Sf);
            }

            var referenceItems = new List<AssetItem>(arena.Count);
            for (int i = 0; i < arena.Count; i++)
            {
                referenceItems.Add(new AssetItem(arena.MaterializeHandle(i), i));
            }

            return (arena, referenceItems);
        }

        [Fact]
        public void AssetIndexArena_And_AssetListQuery_FilterAndSortMatchReferenceExactly()
        {
            var (arena, referenceItems) = BuildParityArena();
            int[] allIndices = Enumerable.Range(0, arena.Count).ToArray();

            var meshAndMat = new HashSet<ClassIDType> { ClassIDType.Mesh, ClassIDType.Material };
            var emptyTypes = new HashSet<ClassIDType>();
            var classFilter2022Mesh = new AssetClassItem
            {
                ClassID = (int)ClassIDType.Mesh,
                UnityVersion = "2022.3.0f1"
            };

            (AssetClassItem? ClassFilter, HashSet<ClassIDType>? Types, string? Query)[] filterCases =
            [
                (null, null, null),
                (null, null, "hero"),
                (null, null, "HERO"),
                (null, null, "a_b"),
                (null, null, "a["),
                (null, null, "a\\"),
                (null, null, "a]"),
                (null, null, "a^"),
                (null, null, "a`"),
                (null, null, ".fbx"),
                (null, null, "FBX sub-asset"),
                (null, null, "hero mesh"),
                (null, null, "crate lod0"),
                (null, null, "fbx mesh"),
                (null, null, "1234567890"),
                (null, null, "s"),
                (null, null, "ſ"),
                (null, null, "k"),
                (null, null, "K"),
                (null, null, "café"),
                (null, null, "CAFÉ"),
                (null, null, "日本語"),
                (null, meshAndMat, "mesh"),
                (null, meshAndMat, null),
                (null, emptyTypes, null),
                (classFilter2022Mesh, null, null),
                (classFilter2022Mesh, null, "fbx"),
            ];

            foreach (var testCase in filterCases)
            {
                int[] actual = AssetListQuery.FilterArena(
                    arena,
                    allIndices,
                    allIndices.Length,
                    testCase.ClassFilter,
                    testCase.Types,
                    testCase.Query,
                    CancellationToken.None);

                List<AssetItem> expected = AssetListQuery.Filter(
                    referenceItems,
                    testCase.ClassFilter,
                    testCase.Types,
                    testCase.Query,
                    CancellationToken.None);

                int[] expectedIndices = expected.Select(item => int.Parse(item.UniqueID.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                Assert.Equal(expectedIndices, actual);
            }

            string[] sortMembers = ["Name", "Container", "PathID", "FullSize", "DisplayType"];
            foreach (string sortMember in sortMembers)
            {
                foreach (bool descending in new[] { false, true })
                {
                    int[] actualSorted = (int[])allIndices.Clone();
                    AssetListQuery.SortArenaInPlace(arena, actualSorted, sortMember, descending);

                    var expectedSorted = new List<AssetItem>(referenceItems);
                    AssetListQuery.SortInPlace(expectedSorted, sortMember, descending);
                    int[] expectedIndices = expectedSorted.Select(item => int.Parse(item.UniqueID.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture)).ToArray();

                    Assert.Equal(expectedIndices, actualSorted);
                }
            }
        }

        [Fact]
        public void AssetListQuery_FilterArena_TwentyThousandEntriesHasBoundedSteadyStateAllocations()
        {
            const int entryCount = 20_000;
            const int matchStride = 200;
            var arena = new AssetIndexArena(entryCount);

            for (int i = 0; i < entryCount; i++)
            {
                bool isMatch = (i % matchStride) == 0;
                string name = isMatch ? $"target_alpha_{i:D5}" : $"prop_mesh_{i:D5}";
                string container = $"assets/world/sector_{i % 32:D2}/item_{i:D5}.prefab";
                ClassIDType type = (i % 3) switch
                {
                    0 => ClassIDType.Mesh,
                    1 => ClassIDType.Material,
                    _ => ClassIDType.Texture2D
                };

                arena.AddRecord(
                    serializedFileName: "world.assets",
                    originalPath: "C:/data/world.assets",
                    pathId: i + 1,
                    name: name,
                    type: type,
                    container: container,
                    byteSize: 256 + (i % 512));
            }

            int[] sourceIndices = Enumerable.Range(0, entryCount).ToArray();
            int expectedMatches = entryCount / matchStride;

            int[] warmup = AssetListQuery.FilterArena(
                arena,
                sourceIndices,
                entryCount,
                classFilter: null,
                selectedTypes: null,
                filterText: "target_alpha",
                CancellationToken.None);
            Assert.Equal(expectedMatches, warmup.Length);

            long contentionBefore = Monitor.LockContentionCount;
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

            int[] matches = AssetListQuery.FilterArena(
                arena,
                sourceIndices,
                entryCount,
                classFilter: null,
                selectedTypes: null,
                filterText: "target_alpha",
                CancellationToken.None);

            long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();
            long contentionDelta = Monitor.LockContentionCount - contentionBefore;
            long allocatedBytes = allocatedAfter - allocatedBefore;

            Assert.Equal(expectedMatches, matches.Length);
            Assert.True(
                allocatedBytes < 256_000L,
                $"Expected steady-state FilterArena allocation well below 256 KiB for {entryCount} entries, got {allocatedBytes} bytes.");
            Assert.True(
                contentionDelta < 200,
                $"Expected minimal lock contention during FilterArena, got delta {contentionDelta}.");
        }

        [Fact]
        public void Texture2DReplacementSpec_FromRgba32_GeneratesExactFlipAndMipChain()
        {
            const int width = 8;
            const int height = 4;
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int o = (y * width + x) * 4;
                    pixels[o] = (byte)(x * 31);
                    pixels[o + 1] = (byte)(y * 63);
                    pixels[o + 2] = (byte)(x * 17 + y * 29);
                    pixels[o + 3] = (byte)(128 + x * 10 + y * 5);
                }
            }

            var noMipNoFlip = Texture2DReplacementSpec.FromRgba32(width, height, pixels, generateMipmaps: false, flipVerticalForUnity: false);
            Assert.Equal(1, noMipNoFlip.MipCount);
            Assert.Equal(pixels, noMipNoFlip.ImageData);

            var spec = Texture2DReplacementSpec.FromRgba32(width, height, pixels, generateMipmaps: true, flipVerticalForUnity: true);
            Assert.Equal(4, spec.MipCount);
            Assert.Equal(width, spec.Width);
            Assert.Equal(height, spec.Height);
            Assert.Equal(TextureFormat.RGBA32, spec.Format);
            Assert.Equal((8 * 4 + 4 * 2 + 2 * 1 + 1 * 1) * 4, spec.ImageData.Length);

            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> expectedRow = pixels.AsSpan((height - 1 - y) * rowBytes, rowBytes);
                ReadOnlySpan<byte> actualRow = spec.ImageData.AsSpan(y * rowBytes, rowBytes);
                Assert.True(expectedRow.SequenceEqual(actualRow));
            }

            int prevOffset = 0;
            int dstOffset = width * height * 4;
            int curW = width;
            int curH = height;
            while (curW > 1 || curH > 1)
            {
                int nextW = Math.Max(1, curW >> 1);
                int nextH = Math.Max(1, curH >> 1);
                for (int y = 0; y < nextH; y++)
                {
                    int sy0 = Math.Min(curH - 1, y * 2);
                    int sy1 = Math.Min(curH - 1, sy0 + 1);
                    for (int x = 0; x < nextW; x++)
                    {
                        int sx0 = Math.Min(curW - 1, x * 2);
                        int sx1 = Math.Min(curW - 1, sx0 + 1);
                        int o00 = prevOffset + (sy0 * curW + sx0) * 4;
                        int o10 = prevOffset + (sy0 * curW + sx1) * 4;
                        int o01 = prevOffset + (sy1 * curW + sx0) * 4;
                        int o11 = prevOffset + (sy1 * curW + sx1) * 4;
                        int dst = dstOffset + (y * nextW + x) * 4;

                        for (int c = 0; c < 4; c++)
                        {
                            byte expected = (byte)((spec.ImageData[o00 + c] + spec.ImageData[o10 + c] + spec.ImageData[o01 + c] + spec.ImageData[o11 + c] + 2) >> 2);
                            Assert.Equal(expected, spec.ImageData[dst + c]);
                        }
                    }
                }

                prevOffset = dstOffset;
                dstOffset += nextW * nextH * 4;
                curW = nextW;
                curH = nextH;
            }

            var square = new byte[4 * 4 * 4];
            var squareSpec = Texture2DReplacementSpec.FromRgba32(4, 4, square, generateMipmaps: true, flipVerticalForUnity: false);
            Assert.Equal(3, squareSpec.MipCount);
            Assert.Equal((16 + 4 + 1) * 4, squareSpec.ImageData.Length);
        }

        private static byte[] ExtractCompactBgraPixels(SKBitmap bitmap)
        {
            int rowLength = bitmap.Width * 4;
            var result = new byte[rowLength * bitmap.Height];
            ReadOnlySpan<byte> src = bitmap.GetPixelSpan();
            int srcRowBytes = bitmap.RowBytes;
            for (int y = 0; y < bitmap.Height; y++)
            {
                src.Slice(y * srcRowBytes, rowLength).CopyTo(result.AsSpan(y * rowLength, rowLength));
            }
            GC.KeepAlive(bitmap);
            return result;
        }

        private static byte[] RgbaToExpectedBgra(ReadOnlySpan<byte> rgba, int width, int height, bool flipVertical)
        {
            int rowBytes = width * 4;
            var expected = new byte[rowBytes * height];
            for (int y = 0; y < height; y++)
            {
                int srcY = flipVertical ? (height - 1 - y) : y;
                for (int x = 0; x < width; x++)
                {
                    int srcOff = srcY * rowBytes + x * 4;
                    int dstOff = y * rowBytes + x * 4;
                    expected[dstOff] = rgba[srcOff + 2];
                    expected[dstOff + 1] = rgba[srcOff + 1];
                    expected[dstOff + 2] = rgba[srcOff];
                    expected[dstOff + 3] = rgba[srcOff + 3];
                }
            }
            return expected;
        }

        [Fact]
        public void Texture2DExtensions_And_TextureMipmapService_PreservePixelsAndFlipParityWithZeroAllocFlip()
        {
            const int width = 5;
            const int height = 3;
            const int mip1Width = 2;
            const int mip1Height = 1;
            int mip0Bytes = width * height * 4;
            int mip1Bytes = mip1Width * mip1Height * 4;
            var raw = new byte[mip0Bytes + mip1Bytes];
            for (int i = 0; i < raw.Length; i++)
            {
                raw[i] = (byte)((i * 37 + 13) & 0xFF);
            }

            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = "FlipParityTex";
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = TextureFormat.RGBA32;
            tex.m_MipCount = 2;
            tex.m_MipMap = true;
            tex.version = [2022, 3, 0, 0];
            tex.platform = BuildTarget.StandaloneWindows64;
            tex.image_data = new ResourceReader(raw);
            tex.m_PathID = 99;
            tex.type = ClassIDType.Texture2D;

            byte[] expectedMip0Unflipped = RgbaToExpectedBgra(raw.AsSpan(0, mip0Bytes), width, height, flipVertical: false);
            byte[] expectedMip0Flipped = RgbaToExpectedBgra(raw.AsSpan(0, mip0Bytes), width, height, flipVertical: true);
            byte[] expectedMip1Unflipped = RgbaToExpectedBgra(raw.AsSpan(mip0Bytes, mip1Bytes), mip1Width, mip1Height, flipVertical: false);

            using (var unflipped = tex.ConvertToImage(flip: false, unpackNormalMap: false))
            using (var flipped = tex.ConvertToImage(flip: true, unpackNormalMap: false))
            using (var mip0Unflipped = TextureMipmapService.DecodeMipLevel(tex, 0, flip: false, unpackNormalMap: false))
            using (var mip0Flipped = TextureMipmapService.DecodeMipLevel(tex, 0, flip: true, unpackNormalMap: false))
            using (var mip1Unflipped = TextureMipmapService.DecodeMipLevel(tex, 1, flip: false, unpackNormalMap: false))
            {
                Assert.NotNull(unflipped);
                Assert.NotNull(flipped);
                Assert.NotNull(mip0Unflipped);
                Assert.NotNull(mip0Flipped);
                Assert.NotNull(mip1Unflipped);

                Assert.Equal(expectedMip0Unflipped, ExtractCompactBgraPixels(unflipped));
                Assert.Equal(expectedMip0Flipped, ExtractCompactBgraPixels(flipped));
                Assert.Equal(expectedMip0Unflipped, ExtractCompactBgraPixels(mip0Unflipped));
                Assert.Equal(expectedMip0Flipped, ExtractCompactBgraPixels(mip0Flipped));
                Assert.Equal(expectedMip1Unflipped, ExtractCompactBgraPixels(mip1Unflipped));
            }

            const int simdWidth = 33;
            const int simdHeight = 5;
            int simdRowBytes = simdWidth * 4;
            var flipBuffer = new byte[simdRowBytes * simdHeight];
            new Random(999).NextBytes(flipBuffer);
            var originalCopy = (byte[])flipBuffer.Clone();

            ImageExtensions.FlipVerticalInPlace(flipBuffer.AsSpan(), simdRowBytes, simdRowBytes, simdHeight);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            ImageExtensions.FlipVerticalInPlace(flipBuffer.AsSpan(), simdRowBytes, simdRowBytes, simdHeight);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(0L, allocAfter - allocBefore);
            Assert.Equal(originalCopy, flipBuffer);
        }

        private static byte[] BuildSyntheticFsb5(
            UnityAudioCodec codec,
            uint frequencyId,
            bool stereo,
            uint sampleCountPerChannel,
            byte[] samplePayload)
        {
            const int headerSize = 60;
            const int sampleHeaderSize = 8;
            var result = new byte[headerSize + sampleHeaderSize + samplePayload.Length];
            Span<byte> span = result;

            "FSB5"u8.CopyTo(span.Slice(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), (uint)sampleHeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), (uint)samplePayload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)codec);

            ulong packedMeta = ((ulong)(frequencyId & 0xFu) << 1)
                | ((stereo ? 1UL : 0UL) << 5)
                | ((ulong)(sampleCountPerChannel & 0x3FFFFFFFu) << 34);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(headerSize, 8), packedMeta);
            samplePayload.CopyTo(span.Slice(headerSize + sampleHeaderSize));
            return result;
        }

        private static void AssertValidRiffWaveHeader(ReadOnlySpan<byte> wav, int expectedSampleRate, int expectedChannels, int expectedSampleCountTotal)
        {
            int expectedDataLength = expectedSampleCountTotal * 2;
            Assert.Equal(44 + expectedDataLength, wav.Length);
            Assert.True(wav.Slice(0, 4).SequenceEqual("RIFF"u8));
            Assert.Equal((uint)(expectedDataLength + 36), BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(4, 4)));
            Assert.True(wav.Slice(8, 4).SequenceEqual("WAVE"u8));
            Assert.True(wav.Slice(12, 4).SequenceEqual("fmt "u8));
            Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(16, 4)));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.Slice(20, 2)));
            Assert.Equal((ushort)expectedChannels, BinaryPrimitives.ReadUInt16LittleEndian(wav.Slice(22, 2)));
            Assert.Equal((uint)expectedSampleRate, BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(24, 4)));
            Assert.Equal((uint)(expectedSampleRate * expectedChannels * 2), BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(28, 4)));
            Assert.Equal((ushort)(expectedChannels * 2), BinaryPrimitives.ReadUInt16LittleEndian(wav.Slice(32, 2)));
            Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.Slice(34, 2)));
            Assert.True(wav.Slice(36, 4).SequenceEqual("data"u8));
            Assert.Equal((uint)expectedDataLength, BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(40, 4)));
        }

        [Fact]
        public void UnityAudioDecoder_ParsesFsb5Pcm16Pcm8AndFloatIntoBitExactWav()
        {
            short[] pcm16Samples = [short.MinValue, -12345, -1, 0, 1, 12345, short.MaxValue, 42];
            var pcm16Bytes = new byte[pcm16Samples.Length * 2];
            for (int i = 0; i < pcm16Samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(pcm16Bytes.AsSpan(i * 2, 2), pcm16Samples[i]);
            }

            byte[] fsb16 = BuildSyntheticFsb5(UnityAudioCodec.Pcm16, frequencyId: 9u, stereo: true, sampleCountPerChannel: 4u, pcm16Bytes);
            Assert.Equal(UnityAudioCodec.Pcm16, UnityAudioDecoder.DetectFsb5Codec(fsb16));
            byte[]? wav16 = UnityAudioDecoder.ConvertToWav(fsb16);
            Assert.NotNull(wav16);
            AssertValidRiffWaveHeader(wav16, expectedSampleRate: 48000, expectedChannels: 2, expectedSampleCountTotal: pcm16Samples.Length);
            Assert.Equal(pcm16Bytes, wav16.AsSpan(44).ToArray());

            byte[] pcm8Bytes = [0, 1, 64, 127, 128, 129, 192, 255];
            byte[] fsb8 = BuildSyntheticFsb5(UnityAudioCodec.Pcm8, frequencyId: 8u, stereo: false, sampleCountPerChannel: (uint)pcm8Bytes.Length, pcm8Bytes);
            Assert.Equal(UnityAudioCodec.Pcm8, UnityAudioDecoder.DetectFsb5Codec(fsb8));
            byte[]? wav8 = UnityAudioDecoder.ConvertToWav(fsb8);
            Assert.NotNull(wav8);
            AssertValidRiffWaveHeader(wav8, expectedSampleRate: 44100, expectedChannels: 1, expectedSampleCountTotal: pcm8Bytes.Length);
            for (int i = 0; i < pcm8Bytes.Length; i++)
            {
                short expected = (short)((pcm8Bytes[i] - 128) * 256);
                short actual = BinaryPrimitives.ReadInt16LittleEndian(wav8.AsSpan(44 + i * 2, 2));
                Assert.Equal(expected, actual);
            }

            float[] floatSamples = [-1.5f, -1.0f, -0.5f, 0.0f, 0.5f, 1.0f, 1.5f, float.NaN, float.NegativeInfinity, float.PositiveInfinity];
            var floatBytes = new byte[floatSamples.Length * 4];
            for (int i = 0; i < floatSamples.Length; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(floatBytes.AsSpan(i * 4, 4), floatSamples[i]);
            }

            byte[] fsbFloat = BuildSyntheticFsb5(UnityAudioCodec.PcmFloat, frequencyId: 4u, stereo: false, sampleCountPerChannel: (uint)floatSamples.Length, floatBytes);
            Assert.Equal(UnityAudioCodec.PcmFloat, UnityAudioDecoder.DetectFsb5Codec(fsbFloat));
            Assert.True(UnityAudioDecoder.TryDecode(fsbFloat, 0, out byte[] wavFloat, out string extension));
            Assert.Equal(".wav", extension);
            AssertValidRiffWaveHeader(wavFloat, expectedSampleRate: 16000, expectedChannels: 1, expectedSampleCountTotal: floatSamples.Length);
            for (int i = 0; i < floatSamples.Length; i++)
            {
                float f = floatSamples[i];
                short expected = 0;
                if (!float.IsNaN(f))
                {
                    float clamped = Math.Clamp(f, -1f, 1f);
                    float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                    expected = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                }

                short actual = BinaryPrimitives.ReadInt16LittleEndian(wavFloat.AsSpan(44 + i * 2, 2));
                Assert.Equal(expected, actual);
            }

            Assert.Equal(UnityAudioCodec.None, UnityAudioDecoder.DetectFsb5Codec(fsb16.AsSpan(0, 12).ToArray()));
            Assert.Null(UnityAudioDecoder.ConvertToWav(fsb16.AsSpan(0, 62).ToArray()));
        }

        [Fact]
        public void D3D11ShaderPreviewRenderer_ResolveHdrToRgba8_SpanOverloadMatchesByteArrayAndAllocatesZeroBytes()
        {
            Half[] hdr =
            [
                (Half)0.0f, (Half)0.25f, (Half)0.5f, (Half)1.0f,
                (Half)(-0.5f), (Half)2.5f, (Half)12.0f, (Half)0.4f,
                Half.NaN, Half.PositiveInfinity, Half.NegativeInfinity, (Half)0.8f,
                (Half)0.0f, (Half)0.0f, (Half)0.0f, (Half)0.0f,
                (Half)0.2f, (Half)0.1f, (Half)0.05f, (Half)0.0f,
                (Half)0.7f, (Half)0.3f, (Half)0.9f, (Half)0.5f,
            ];

            int providedPixels = hdr.Length / 4;
            int totalPixels = providedPixels + 3;
            float[] unblendedDepth = [0.25f, 1.0f, 0.5f, 0.1f, 1.0f, 0.75f, 0.0f, 0.0f, 0.0f];
            float[]? nullDepth = null;

            byte[] expectedOpaque = D3D11ShaderPreviewRenderer.ResolveHdrToRgba8(hdr, totalPixels, transparent: false, nullDepth);
            byte[] expectedTransparent = D3D11ShaderPreviewRenderer.ResolveHdrToRgba8(hdr, totalPixels, transparent: true, unblendedDepth);

            byte[] actualOpaque = new byte[totalPixels * 4];
            byte[] actualTransparent = new byte[totalPixels * 4];
            Array.Fill(actualOpaque, (byte)0xCC);
            Array.Fill(actualTransparent, (byte)0xCC);

            D3D11ShaderPreviewRenderer.ResolveHdrToRgba8(hdr.AsSpan(), totalPixels, transparent: false, actualOpaque.AsSpan(), nullDepth);
            D3D11ShaderPreviewRenderer.ResolveHdrToRgba8(hdr.AsSpan(), totalPixels, transparent: true, actualTransparent.AsSpan(), unblendedDepth);

            Assert.Equal(expectedOpaque, actualOpaque);
            Assert.Equal(expectedTransparent, actualTransparent);
            Assert.All(actualOpaque.AsSpan(providedPixels * 4).ToArray(), static b => Assert.Equal((byte)0, b));
            Assert.All(actualTransparent.AsSpan(providedPixels * 4).ToArray(), static b => Assert.Equal((byte)0, b));

            long allocBeforeOpaque = GC.GetAllocatedBytesForCurrentThread();
            D3D11ShaderPreviewRenderer.ResolveHdrToRgba8(hdr.AsSpan(), totalPixels, transparent: false, actualOpaque.AsSpan(), nullDepth);
            long allocAfterOpaque = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, allocAfterOpaque - allocBeforeOpaque);

            long allocBeforeTransparent = GC.GetAllocatedBytesForCurrentThread();
            D3D11ShaderPreviewRenderer.ResolveHdrToRgba8(hdr.AsSpan(), totalPixels, transparent: true, actualTransparent.AsSpan(), unblendedDepth);
            long allocAfterTransparent = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, allocAfterTransparent - allocBeforeTransparent);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint FakeOodleDecompressDelegate(
            IntPtr compBuf,
            nint compBufSize,
            IntPtr rawBuf,
            nint rawLen,
            int fuzzSafe,
            int checkCrc,
            int verbosity,
            IntPtr decBufBase,
            nint decBufSize,
            IntPtr fpCallback,
            IntPtr callbackUserData,
            IntPtr decoderMemory,
            nint decoderMemorySize,
            int threadMode);

        [Fact]
        public void OodleBlockCompressionProvider_InvokeNativeDecompress_PinsSpansDirectlyWithZeroAllocationAndHandlesEmptySpans()
        {
            IntPtr observedCompPtr = IntPtr.Zero;
            IntPtr observedRawPtr = IntPtr.Zero;
            nint observedCompLen = -1;
            nint observedRawLen = -1;
            int observedFuzzSafe = -1;
            int forceReturnOverride = -1;

            FakeOodleDecompressDelegate fakeNative = (
                compBuf, compBufSize, rawBuf, rawLen,
                fuzzSafe, checkCrc, verbosity,
                decBufBase, decBufSize,
                fpCallback, callbackUserData,
                decoderMemory, decoderMemorySize,
                threadMode) =>
            {
                observedCompPtr = compBuf;
                observedRawPtr = rawBuf;
                observedCompLen = compBufSize;
                observedRawLen = rawLen;
                observedFuzzSafe = fuzzSafe;

                if (forceReturnOverride >= 0)
                {
                    return forceReturnOverride;
                }

                int copyLen = (int)Math.Min(compBufSize, rawLen);
                for (int i = 0; i < copyLen; i++)
                {
                    byte b = Marshal.ReadByte(compBuf, i);
                    Marshal.WriteByte(rawBuf, i, (byte)(b ^ 0x5A));
                }

                return rawLen;
            };

            IntPtr fnPtr = Marshal.GetFunctionPointerForDelegate(fakeNative);
            try
            {
                byte[] src = new byte[64];
                byte[] dst = new byte[64];
                for (int i = 0; i < src.Length; i++)
                {
                    src[i] = (byte)(i * 3 + 1);
                }

                int written = OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, src.AsSpan(8, 32), dst.AsSpan(12, 32));
                Assert.Equal(32, written);
                Assert.Equal(32, observedCompLen);
                Assert.Equal(32, observedRawLen);
                Assert.Equal(1, observedFuzzSafe);
                Assert.NotEqual(IntPtr.Zero, observedCompPtr);
                Assert.NotEqual(IntPtr.Zero, observedRawPtr);

                for (int i = 0; i < 32; i++)
                {
                    Assert.Equal((byte)(src[8 + i] ^ 0x5A), dst[12 + i]);
                }

                // Verify direct pointer pinning (no intermediate copy into rented pool arrays)
                GCHandle srcCheck = GCHandle.Alloc(src, GCHandleType.Pinned);
                GCHandle dstCheck = GCHandle.Alloc(dst, GCHandleType.Pinned);
                try
                {
                    IntPtr expectedSrc = IntPtr.Add(srcCheck.AddrOfPinnedObject(), 8);
                    IntPtr expectedDst = IntPtr.Add(dstCheck.AddrOfPinnedObject(), 12);
                    int writtenPinned = OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, src.AsSpan(8, 32), dst.AsSpan(12, 32));
                    Assert.Equal(32, writtenPinned);
                    Assert.Equal(expectedSrc, observedCompPtr);
                    Assert.Equal(expectedDst, observedRawPtr);
                }
                finally
                {
                    srcCheck.Free();
                    dstCheck.Free();
                }

                // Verify zero managed heap allocations in steady state
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                int writtenSteady = OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, src.AsSpan(8, 32), dst.AsSpan(12, 32));
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(32, writtenSteady);
                Assert.Equal(0L, allocAfter - allocBefore);

                // Verify empty spans pass valid non-null pointers to native code
                observedCompPtr = IntPtr.Zero;
                observedRawPtr = IntPtr.Zero;
                int emptyWritten = OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, ReadOnlySpan<byte>.Empty, Span<byte>.Empty);
                Assert.Equal(0, emptyWritten);
                Assert.NotEqual(IntPtr.Zero, observedCompPtr);
                Assert.NotEqual(IntPtr.Zero, observedRawPtr);

                // Verify mismatched native return throws IOException
                forceReturnOverride = 7;
                Assert.Throws<IOException>(() =>
                    OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, src.AsSpan(0, 16), dst.AsSpan(0, 16)));
            }
            finally
            {
                GC.KeepAlive(fakeNative);
            }
        }

        [Fact]
        public void OodleBlockCompressionProvider_InvokeNativeDecompress_SelectsFuzzSafeZeroOnlyForLznaWithZeroAllocation()
        {
            int observedFuzzSafe = -1;
            FakeOodleDecompressDelegate fakeNative = (
                compBuf, compBufSize, rawBuf, rawLen,
                fuzzSafe, checkCrc, verbosity,
                decBufBase, decBufSize,
                fpCallback, callbackUserData,
                decoderMemory, decoderMemorySize,
                threadMode) =>
            {
                observedFuzzSafe = fuzzSafe;
                return rawLen;
            };

            IntPtr fnPtr = Marshal.GetFunctionPointerForDelegate(fakeNative);
            try
            {
                byte[] dst = new byte[16];
                byte[] lznaHeader = [0x8C, 0x05, 0x11, 0x22];
                byte[] lznaRawHeader = [0xCC, 0x05, 0x11, 0x22];
                byte[] lznaHeaderChecksumOnly = [0x8C, 0x85, 0x11, 0x22];
                byte[] lznaChecksumHeader = [0xCC, 0x85, 0x11, 0x22];
                byte[] nonOodleLznaAlgo = [0x00, 0x05, 0x11, 0x22];
                byte[] continuationLznaAlgo = [0x0C, 0x05, 0x11, 0x22];
                byte[] krakenHeader = [0x8C, 0x06, 0x11, 0x22];
                byte[] krakenChecksumHeader = [0xCC, 0x86, 0x11, 0x22];
                byte[] mermaidHeader = [0x8C, 0x0A, 0x11, 0x22];
                byte[] bitKnitHeader = [0x8C, 0x0B, 0x11, 0x22];
                byte[] leviathanHeader = [0x8C, 0x0C, 0x11, 0x22];
                byte[] reservedBitsHeader = [0x8C, 0x15, 0x11, 0x22];
                byte[] shortHeader = [0x8C];

                Assert.True(OodleBlockCompressionProvider.IsOodleFrame(lznaHeader));
                Assert.True(OodleBlockCompressionProvider.IsOodleFrame(lznaRawHeader));
                Assert.True(OodleBlockCompressionProvider.IsOodleFrame(lznaHeaderChecksumOnly));
                Assert.True(OodleBlockCompressionProvider.IsOodleFrame(lznaChecksumHeader));
                Assert.False(OodleBlockCompressionProvider.IsOodleFrame(nonOodleLznaAlgo));
                Assert.False(OodleBlockCompressionProvider.IsOodleFrame(continuationLznaAlgo));
                Assert.False(OodleBlockCompressionProvider.IsOodleFrame(reservedBitsHeader));

                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, lznaHeader, dst));
                Assert.Equal(0, observedFuzzSafe);
                long allocBeforeLzna = GC.GetAllocatedBytesForCurrentThread();
                int lznaWritten = OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, lznaHeader, dst);
                long allocAfterLzna = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(16, lznaWritten);
                Assert.Equal(0L, allocAfterLzna - allocBeforeLzna);
                Assert.Equal(0, observedFuzzSafe);

                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, lznaRawHeader, dst));
                Assert.Equal(0, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, lznaHeaderChecksumOnly, dst));
                Assert.Equal(0, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, lznaChecksumHeader, dst));
                Assert.Equal(0, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, nonOodleLznaAlgo, dst));
                Assert.Equal(1, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, continuationLznaAlgo, dst));
                Assert.Equal(1, observedFuzzSafe);

                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, krakenHeader, dst));
                Assert.Equal(1, observedFuzzSafe);
                long allocBeforeKraken = GC.GetAllocatedBytesForCurrentThread();
                int krakenWritten = OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, krakenHeader, dst);
                long allocAfterKraken = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(16, krakenWritten);
                Assert.Equal(0L, allocAfterKraken - allocBeforeKraken);
                Assert.Equal(1, observedFuzzSafe);

                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, krakenChecksumHeader, dst));
                Assert.Equal(1, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, mermaidHeader, dst));
                Assert.Equal(1, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, bitKnitHeader, dst));
                Assert.Equal(1, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, leviathanHeader, dst));
                Assert.Equal(1, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, reservedBitsHeader, dst));
                Assert.Equal(1, observedFuzzSafe);
                Assert.Equal(16, OodleBlockCompressionProvider.InvokeNativeDecompress(fnPtr, shortHeader, dst));
                Assert.Equal(1, observedFuzzSafe);
            }
            finally
            {
                GC.KeepAlive(fakeNative);
            }
        }

        [Fact]
        public void SceneExportPlan_TryRelieveMemoryPressureIfNeeded_DoesNotTriggerGen2Collection()
        {
            _ = SceneExportPlan.TryRelieveMemoryPressureIfNeeded();
            int gen2Before = GC.CollectionCount(2);

            for (int i = 0; i < 5; i++)
            {
                _ = SceneExportPlan.TryRelieveMemoryPressureIfNeeded();
            }

            Assert.Equal(gen2Before, GC.CollectionCount(2));
        }
    }
}
