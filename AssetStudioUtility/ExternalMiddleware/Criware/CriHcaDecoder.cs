// SPDX-License-Identifier: MIT
// Pure-C# managed unencrypted CRIWARE HCA (v1.x / v2.0 / v3.0) decoder.
// Clean-room implementation based on public HCA codec documentation and
// permissive open-source references (VGAudio MIT / clHCA ISC).
// Strictly fails closed on encrypted streams (ciph != 0, masked header, or AWB subkey != 0).
#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Multimedia;

namespace AssetStudio.ExternalMiddleware.Criware
{
    public sealed class CriHcaDecodeResult
    {
        public bool Success { get; init; }
        public byte[] WavBytes { get; init; } = Array.Empty<byte>();
        public CriHcaHeader? Header { get; init; }
        public long DecodedSamplesPerChannel { get; init; }
        public bool SmplChunkWritten { get; init; }
        public bool IsProtectedOrEncrypted { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class CriHcaStreamDecodeResult
    {
        public bool Success { get; init; }
        public CriHcaHeader? Header { get; init; }
        public long BytesWritten { get; init; }
        public long DecodedSamplesPerChannel { get; init; }
        public bool SmplChunkWritten { get; init; }
        public bool IsTruncated { get; init; }
        public bool IsProtectedOrEncrypted { get; init; }
        public string? Diagnostic { get; init; }
    }

    public static class CriHcaDecoder
    {
        public const int SubframesPerFrame = 8;
        public const int SamplesPerSubframe = 128;
        public const int SamplesPerFrame = SubframesPerFrame * SamplesPerSubframe;
        public const int MaxChannels = 16;

        private const int MdctBits = 7;
        private const int HcaVersionV200 = 0x0200;
        private const byte AmbisonicsFlag = 0x80;

        private static class DctTables
        {
            internal static readonly double[][] SinTables = BuildAllSinTables(MdctBits);
            internal static readonly double[][] CosTables = BuildAllCosTables(MdctBits);
            internal static readonly int[] ShuffleTable = BuildShuffleTable(MdctBits);
        }
        private static readonly double ImcdtScale = Math.Sqrt(2.0 / SamplesPerSubframe);

        internal enum HcaChannelType : byte
        {
            Discrete = 0,
            StereoPrimary = 1,
            StereoSecondary = 2
        }

        internal sealed class ChannelState
        {
            public HcaChannelType Type;
            public int CodedScaleFactorCount;
            public int NoiseCount;
            public int ValidCount;
            public readonly int[] ScaleFactors = new int[SamplesPerSubframe];
            public readonly int[] Resolution = new int[SamplesPerSubframe];
            public readonly byte[] Noises = new byte[SamplesPerSubframe];
            public readonly int[] Intensity = new int[SubframesPerFrame];
            public readonly double[] Gain = new double[SamplesPerSubframe];
            public readonly double[][] Spectra = CreateSubframeArrays();
            public readonly double[][] Wave = CreateSubframeArrays();
            public readonly double[] ImdctPrevious = new double[SamplesPerSubframe];
            public readonly double[] ScratchMdct = new double[SamplesPerSubframe];
            public readonly double[] ScratchDct = new double[SamplesPerSubframe];

            private static double[][] CreateSubframeArrays()
            {
                var arr = new double[SubframesPerFrame][];
                for (int i = 0; i < SubframesPerFrame; i++)
                {
                    arr[i] = new double[SamplesPerSubframe];
                }
                return arr;
            }
        }

        public static ushort ComputeCrc16(ReadOnlySpan<byte> data) => CriHcaCipher.ComputeCrc16(data);

        public static bool TryResolveMatchingKeyProfile(
            CriHcaHeader header,
            Stream hcaStream,
            ushort containerSubkey,
            IReadOnlyList<CriwareHcaKeyProfile>? candidates,
            out CriwareHcaKeyProfile? matchedProfile,
            out ulong matchedKey,
            out ushort matchedSubkey,
            out string? diagnostic)
        {
            matchedProfile = null;
            matchedKey = 0;
            matchedSubkey = containerSubkey;
            diagnostic = null;

            if (candidates == null || candidates.Count == 0)
            {
                diagnostic = $"Encrypted HCA requires matching 64-bit key profile (cipher={header.CipherType}, subkey=0x{containerSubkey:X4}).";
                return false;
            }

            string? lastErr = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (candidate.CipherType.HasValue && header.CipherType != 0 && candidate.CipherType.Value != header.CipherType)
                {
                    continue;
                }

                ushort effectiveSubkey = containerSubkey != 0 ? containerSubkey : (candidate.SubKey ?? 0);
                if (CanDecode(header, hcaStream, out string? err, candidate.KeyCode, effectiveSubkey))
                {
                    matchedProfile = candidate;
                    matchedKey = candidate.KeyCode;
                    matchedSubkey = effectiveSubkey;
                    return true;
                }

                // Also try explicit profile subKey override when both container subkey and profile subkey are set and differ.
                if (candidate.SubKey.HasValue && candidate.SubKey.Value != effectiveSubkey)
                {
                    if (CanDecode(header, hcaStream, out err, candidate.KeyCode, candidate.SubKey.Value))
                    {
                        matchedProfile = candidate;
                        matchedKey = candidate.KeyCode;
                        matchedSubkey = candidate.SubKey.Value;
                        return true;
                    }
                }

                lastErr = err;
            }

            diagnostic = lastErr ?? $"Encrypted HCA requires matching 64-bit key profile (cipher={header.CipherType}, subkey=0x{containerSubkey:X4}).";
            return false;
        }

        public static bool CanDecode(CriHcaHeader header, ReadOnlySpan<byte> hcaData, out string? diagnostic)
        {
            return CanDecode(header, hcaData, decryptionKey: null, awbSubkey: 0, out diagnostic);
        }

        public static bool CanDecode(
            CriHcaHeader header,
            ReadOnlySpan<byte> hcaData,
            ulong? decryptionKey,
            ushort awbSubkey,
            out string? diagnostic)
        {
            if (!ValidateHeaderStructure(header, hcaData.Length, decryptionKey, out diagnostic))
            {
                return false;
            }

            ReadOnlySpan<byte> firstFrame = hcaData.Slice(header.HeaderSize, header.FrameSize);
            return ValidateFirstFrame(header, firstFrame, decryptionKey, awbSubkey, out diagnostic);
        }

        public static bool CanDecode(
            CriHcaHeader header,
            Stream hcaStream,
            out string? diagnostic,
            ulong? decryptionKey = null,
            ushort awbSubkey = 0)
        {
            diagnostic = null;
            if (hcaStream == null || !hcaStream.CanRead || !hcaStream.CanSeek)
            {
                diagnostic = "CRI HCA stream must be readable and seekable.";
                return false;
            }

            if (!ValidateHeaderStructure(header, hcaStream.Length, decryptionKey, out diagnostic))
            {
                return false;
            }

            byte[] frameBuf = ArrayPool<byte>.Shared.Rent(header.FrameSize);
            try
            {
                hcaStream.Position = header.HeaderSize;
                int got = ReadExactOrEof(hcaStream, frameBuf.AsSpan(0, header.FrameSize));
                if (got < header.FrameSize)
                {
                    diagnostic = $"CRI HCA payload is truncated (first frame read {got}/{header.FrameSize} bytes).";
                    return false;
                }

                return ValidateFirstFrame(header, frameBuf.AsSpan(0, header.FrameSize), decryptionKey, awbSubkey, out diagnostic);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frameBuf);
            }
        }

        private static bool ValidateHeaderStructure(
            CriHcaHeader? header,
            long streamLength,
            ulong? decryptionKey,
            out string? diagnostic)
        {
            diagnostic = null;
            if (header == null)
            {
                diagnostic = "CRI HCA header is missing.";
                return false;
            }

            if (header.IsEncrypted && !decryptionKey.HasValue)
            {
                diagnostic = $"Encrypted HCA requires matching 64-bit key profile (cipher={header.CipherType}, subkey={(header.HasAwbSubkey ? "present" : "none")}, masked={header.HasMaskedHeader}); decryption/protection bypass is not performed.";
                return false;
            }

            if (!header.HeaderCrcValid)
            {
                diagnostic = "CRI HCA header CRC16 checksum is invalid; stream cannot be decoded.";
                return false;
            }

            if (header.Channels < 1 || header.Channels > MaxChannels)
            {
                diagnostic = $"CRI HCA channel count ({header.Channels}) is outside supported range (1..{MaxChannels}).";
                return false;
            }

            if (header.SampleRate <= 0 || header.SampleRate > 0x7FFFFF)
            {
                diagnostic = $"CRI HCA sample rate ({header.SampleRate}) is invalid.";
                return false;
            }

            if (header.FrameCount == 0)
            {
                diagnostic = "CRI HCA stream declares zero frames.";
                return false;
            }

            if (header.FrameSize < 8)
            {
                diagnostic = $"CRI HCA frame size ({header.FrameSize}) is invalid or unsupported (VBR frame size 0 is unsupported).";
                return false;
            }

            if (header.MaxResolution == 0 || header.MaxResolution > 15 || header.MinResolution > header.MaxResolution)
            {
                diagnostic = $"CRI HCA resolution bounds ({header.MinResolution}..{header.MaxResolution}) are invalid.";
                return false;
            }

            int trackCount = Math.Max(1, (int)header.TrackCount);
            if (trackCount > header.Channels)
            {
                diagnostic = $"CRI HCA track count ({trackCount}) exceeds channel count ({header.Channels}).";
                return false;
            }

            if (header.TotalBandCount <= 0
                || header.TotalBandCount > SamplesPerSubframe
                || header.BaseBandCount + header.StereoBandCount <= 0
                || header.BaseBandCount + header.StereoBandCount > header.TotalBandCount
                || header.StereoBandCount > header.BaseBandCount
                || header.BandsPerHfrGroup > SamplesPerSubframe)
            {
                diagnostic = $"CRI HCA band configuration (total={header.TotalBandCount}, base={header.BaseBandCount}, stereo={header.StereoBandCount}, hfr={header.BandsPerHfrGroup}) is invalid.";
                return false;
            }

            if ((long)header.HeaderSize + header.FrameSize > streamLength)
            {
                diagnostic = $"CRI HCA payload is truncated (length={streamLength}, need at least {header.HeaderSize + header.FrameSize} bytes for first frame).";
                return false;
            }

            return true;
        }

        private static bool ValidateFirstFrame(
            CriHcaHeader header,
            ReadOnlySpan<byte> firstFrame,
            ulong? decryptionKey,
            ushort awbSubkey,
            out string? diagnostic)
        {
            diagnostic = null;
            if (firstFrame[0] != 0xFF || firstFrame[1] != 0xFF)
            {
                diagnostic = "CRI HCA first frame does not start with 0xFFFF sync word (stream may be corrupt or encrypted).";
                return false;
            }

            byte[]? cipherTable = CriHcaCipher.BuildTableForHeader(header, decryptionKey, awbSubkey);
            if (cipherTable != null)
            {
                byte[] copy = ArrayPool<byte>.Shared.Rent(firstFrame.Length);
                try
                {
                    firstFrame.CopyTo(copy.AsSpan(0, firstFrame.Length));
                    Span<byte> decryptedFrame = copy.AsSpan(0, firstFrame.Length);
                    if (!CriHcaCipher.TryDecryptFrameInPlace(decryptedFrame, cipherTable, out string? decErr))
                    {
                        diagnostic = $"Encrypted HCA requires matching 64-bit key profile: {decErr}";
                        return false;
                    }

                    // Validate decrypted frame bitstream & zero-padding to fail closed on wrong keys
                    // even when frame CRC16 was computed over encrypted bytes.
                    int hcaVersion = (header.VersionMajor << 8) | header.VersionMinor;
                    int trackCount = Math.Max(1, (int)header.TrackCount);
                    int hfrBandCount = Math.Max(0, header.TotalBandCount - header.BaseBandCount - header.StereoBandCount);
                    int hfrGroupCount = header.BandsPerHfrGroup > 0 && hfrBandCount > 0
                        ? (hfrBandCount + header.BandsPerHfrGroup - 1) / header.BandsPerHfrGroup
                        : 0;
                    var channelTypes = BuildChannelTypes(header.Channels, trackCount, header.ChannelConfig, header.StereoBandCount);
                    var channelStates = new ChannelState[header.Channels];
                    for (int c = 0; c < header.Channels; c++)
                    {
                        channelStates[c] = new ChannelState
                        {
                            Type = channelTypes[c],
                            CodedScaleFactorCount = channelTypes[c] == HcaChannelType.StereoSecondary
                                ? header.BaseBandCount
                                : header.BaseBandCount + header.StereoBandCount
                        };
                    }

                    byte[] athCurve = header.UseAthCurve
                        ? BuildScaledAthCurve(header.SampleRate)
                        : new byte[SamplesPerSubframe];

                    if (!UnpackFrame(
                        decryptedFrame,
                        channelStates,
                        athCurve,
                        hfrGroupCount,
                        hcaVersion,
                        header.MinResolution,
                        header.MaxResolution,
                        strictZeroPadding: true,
                        out string? frameErr))
                    {
                        diagnostic = $"Encrypted HCA requires matching 64-bit key profile: frame 0 validation failed ({frameErr}).";
                        return false;
                    }

                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(copy);
                }
            }

            if (ComputeCrc16(firstFrame) != 0)
            {
                diagnostic = "CRI HCA first frame CRC16 verification failed (stream may be corrupt or encrypted).";
                return false;
            }

            return true;
        }

        public static CriHcaDecodeResult DecodeToWav(
            ReadOnlySpan<byte> hcaData,
            ushort awbSubkey = 0,
            double? maxDurationSeconds = null,
            long? maxOutputBytes = null,
            bool embedSmplLoopChunk = true)
        {
            return DecodeToWav(hcaData, awbSubkey, decryptionKey: null, maxDurationSeconds, maxOutputBytes, embedSmplLoopChunk);
        }

        public static CriHcaDecodeResult DecodeToWav(
            ReadOnlySpan<byte> hcaData,
            ushort awbSubkey,
            ulong? decryptionKey,
            double? maxDurationSeconds = null,
            long? maxOutputBytes = null,
            bool embedSmplLoopChunk = true)
        {
            using var inputMs = new MemoryStream(hcaData.ToArray(), writable: false);
            using var outMs = new MemoryStream();
            var res = DecodeToStream(
                inputMs,
                outMs,
                awbSubkey,
                decryptionKey,
                maxDurationSeconds,
                maxOutputBytes,
                embedSmplLoopChunk);

            return new CriHcaDecodeResult
            {
                Success = res.Success,
                WavBytes = res.Success ? outMs.ToArray() : Array.Empty<byte>(),
                Header = res.Header,
                DecodedSamplesPerChannel = res.DecodedSamplesPerChannel,
                SmplChunkWritten = res.SmplChunkWritten,
                IsProtectedOrEncrypted = res.IsProtectedOrEncrypted,
                Diagnostic = res.Diagnostic
            };
        }

        /// <summary>
        /// Decodes a CRI HCA stream frame-by-frame directly into <paramref name="outputWavStream"/>
        /// using pooled buffers without buffering the input HCA or full decoded WAV in memory.
        /// Encrypted HCA streams are refused unless <paramref name="decryptionKey"/> is explicitly supplied.
        /// </summary>
        public static CriHcaStreamDecodeResult DecodeToStream(
            Stream hcaStream,
            Stream outputWavStream,
            ushort awbSubkey = 0,
            ulong? decryptionKey = null,
            double? maxDurationSeconds = null,
            long? maxOutputBytes = null,
            bool embedSmplLoopChunk = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(hcaStream);
            ArgumentNullException.ThrowIfNull(outputWavStream);

            if (!CriHcaInspector.TryInspect(hcaStream, awbSubkey, out var header, out string? inspectDiag) || header == null)
            {
                return new CriHcaStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = inspectDiag ?? "Failed to inspect CRI HCA header."
                };
            }

            if (header.IsEncrypted && !decryptionKey.HasValue)
            {
                return new CriHcaStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    IsProtectedOrEncrypted = true,
                    Diagnostic = $"Encrypted HCA requires matching 64-bit key profile (cipher={header.CipherType}, subkey=0x{awbSubkey:X4}, masked={header.HasMaskedHeader}); decryption/protection bypass is not performed."
                };
            }

            if (!CanDecode(header, hcaStream, out string? canDiag, decryptionKey, awbSubkey))
            {
                return new CriHcaStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    IsProtectedOrEncrypted = header.IsEncrypted,
                    Diagnostic = canDiag ?? "CRI HCA stream is not decodable."
                };
            }

            int channels = header.Channels;
            int frameSize = header.FrameSize;
            long availableFrames = (hcaStream.Length - header.HeaderSize) / frameSize;
            long framesToDecodeMax = Math.Min((long)header.FrameCount, availableFrames);
            if (framesToDecodeMax <= 0)
            {
                return new CriHcaStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = "CRI HCA stream contains no complete frames."
                };
            }

            long totalDeclaredSamples = header.SampleCount > 0
                ? header.SampleCount
                : Math.Max(0L, framesToDecodeMax * SamplesPerFrame - header.EncoderDelay - header.EncoderPadding);
            long maxAvailableSamples = Math.Max(0L, framesToDecodeMax * SamplesPerFrame - header.EncoderDelay);
            long targetSamples = Math.Min(totalDeclaredSamples, maxAvailableSamples);
            bool truncated = false;

            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && double.IsFinite(maxDurationSeconds.Value))
            {
                double rawCap = maxDurationSeconds.Value * header.SampleRate;
                if (double.IsFinite(rawCap) && rawCap < targetSamples)
                {
                    long durCap = (long)Math.Floor(rawCap);
                    if (durCap > 0 && durCap < targetSamples)
                    {
                        targetSamples = durCap;
                        truncated = true;
                    }
                }
            }

            int frameBytesPcm = channels * 2;
            long outputByteCap = maxOutputBytes.HasValue && maxOutputBytes.Value > 128
                ? maxOutputBytes.Value
                : uint.MaxValue;

            long maxSamplesByCap = Math.Max(0L, (outputByteCap - 44L - 68L) / frameBytesPcm);
            if (targetSamples > maxSamplesByCap)
            {
                targetSamples = maxSamplesByCap;
                truncated = true;
            }

            if (targetSamples <= 0)
            {
                return new CriHcaStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = "CRI HCA stream produced zero decodable samples within configured output limits."
                };
            }

            long framesNeeded = (targetSamples + header.EncoderDelay + SamplesPerFrame - 1L) / SamplesPerFrame;
            long frameLoopCount = Math.Min(framesToDecodeMax, framesNeeded);

            int hcaVersion = (header.VersionMajor << 8) | header.VersionMinor;
            int trackCount = Math.Max(1, (int)header.TrackCount);
            int hfrBandCount = Math.Max(0, header.TotalBandCount - header.BaseBandCount - header.StereoBandCount);
            int hfrGroupCount = header.BandsPerHfrGroup > 0 && hfrBandCount > 0
                ? (hfrBandCount + header.BandsPerHfrGroup - 1) / header.BandsPerHfrGroup
                : 0;

            var channelTypes = BuildChannelTypes(channels, trackCount, header.ChannelConfig, header.StereoBandCount);
            var channelStates = new ChannelState[channels];
            for (int c = 0; c < channels; c++)
            {
                channelStates[c] = new ChannelState
                {
                    Type = channelTypes[c],
                    CodedScaleFactorCount = channelTypes[c] == HcaChannelType.StereoSecondary
                        ? header.BaseBandCount
                        : header.BaseBandCount + header.StereoBandCount
                };
            }

            byte[] athCurve = header.UseAthCurve
                ? BuildScaledAthCurve(header.SampleRate)
                : new byte[SamplesPerSubframe];

            bool writeSmpl = embedSmplLoopChunk
                && !truncated
                && header.HasLoop
                && header.LoopEndSample > header.LoopStartSample
                && header.LoopEndSample <= targetSamples;

            long pcmDataBytes = checked(targetSamples * frameBytesPcm);
            int smplBytes = writeSmpl ? 68 : 0;
            if (36L + pcmDataBytes + smplBytes > uint.MaxValue)
            {
                return new CriHcaStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = "Decoded HCA WAV output exceeds 4 GiB RIFF/WAVE limit."
                };
            }

            byte[]? cipherTable = CriHcaCipher.BuildTableForHeader(header, decryptionKey, awbSubkey);

            Span<byte> wavHdr = stackalloc byte[44];
            WriteWavHeaderSpan(wavHdr, header.SampleRate, channels, (uint)pcmDataBytes, (uint)(36L + pcmDataBytes + smplBytes));
            outputWavStream.Write(wavHdr);

            byte[] frameBuf = ArrayPool<byte>.Shared.Rent(frameSize);
            byte[] pcmFrameBuf = ArrayPool<byte>.Shared.Rent(SamplesPerFrame * frameBytesPcm);

            try
            {
                hcaStream.Position = header.HeaderSize;
                uint lcgState = 1u;
                int hfrChannelLimit = (header.ChannelConfig & AmbisonicsFlag) != 0 ? 1 : channels;
                long writtenSamples = 0;

                for (long f = 0; f < frameLoopCount; f++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = ReadExactOrEof(hcaStream, frameBuf.AsSpan(0, frameSize));
                    if (read < frameSize)
                    {
                        return new CriHcaStreamDecodeResult
                        {
                            Success = false,
                            Header = header,
                            Diagnostic = $"CRI HCA frame {f} is truncated ({read}/{frameSize} bytes)."
                        };
                    }

                    Span<byte> frameSpan = frameBuf.AsSpan(0, frameSize);
                    if (cipherTable != null)
                    {
                        if (!CriHcaCipher.TryDecryptFrameInPlace(frameSpan, cipherTable, out string? decErr))
                        {
                            return new CriHcaStreamDecodeResult
                            {
                                Success = false,
                                Header = header,
                                IsProtectedOrEncrypted = true,
                                Diagnostic = $"Encrypted HCA requires matching 64-bit key profile (frame {f}: {decErr})"
                            };
                        }
                    }
                    else
                    {
                        if (frameSpan[0] != 0xFF || frameSpan[1] != 0xFF)
                        {
                            return new CriHcaStreamDecodeResult
                            {
                                Success = false,
                                Header = header,
                                Diagnostic = $"CRI HCA frame {f} missing 0xFFFF sync word."
                            };
                        }

                        if (ComputeCrc16(frameSpan) != 0)
                        {
                            return new CriHcaStreamDecodeResult
                            {
                                Success = false,
                                Header = header,
                                Diagnostic = $"CRI HCA frame {f} CRC16 checksum mismatch."
                            };
                        }
                    }

                    if (!UnpackFrame(
                        frameSpan,
                        channelStates,
                        athCurve,
                        hfrGroupCount,
                        hcaVersion,
                        header.MinResolution,
                        header.MaxResolution,
                        strictZeroPadding: cipherTable != null,
                        out string? frameErr))
                    {
                        return new CriHcaStreamDecodeResult
                        {
                            Success = false,
                            Header = header,
                            IsProtectedOrEncrypted = cipherTable != null,
                            Diagnostic = cipherTable != null
                                ? $"Encrypted HCA requires matching 64-bit key profile (frame {f} decode error: {frameErr})"
                                : $"CRI HCA frame {f} decode error: {frameErr}"
                        };
                    }

                    TransformFrame(
                        channelStates,
                        header.MinResolution,
                        header.MsStereo,
                        hfrChannelLimit,
                        hfrGroupCount,
                        header.BandsPerHfrGroup,
                        header.BaseBandCount,
                        header.StereoBandCount,
                        header.TotalBandCount,
                        hcaVersion,
                        ref lcgState);

                    long frameStartSample = f * SamplesPerFrame - header.EncoderDelay;
                    int srcStart = frameStartSample < 0 ? (int)Math.Min(SamplesPerFrame, -frameStartSample) : 0;
                    long destStart = Math.Max(0L, frameStartSample);
                    long remaining = targetSamples - destStart;
                    int copyLen = (int)Math.Min(SamplesPerFrame - srcStart, remaining);

                    if (copyLen > 0)
                    {
                        int outBytePos = 0;
                        var outSpan = pcmFrameBuf.AsSpan(0, copyLen * frameBytesPcm);

                        for (int s = srcStart; s < srcStart + copyLen; s++)
                        {
                            int sf = s >> MdctBits;
                            int idx = s & (SamplesPerSubframe - 1);
                            for (int c = 0; c < channels; c++)
                            {
                                double val = channelStates[c].Wave[sf][idx] * 32768.0;
                                int pcm;
                                if (double.IsNaN(val))
                                {
                                    pcm = 0;
                                }
                                else if (val >= 32767.0)
                                {
                                    pcm = 32767;
                                }
                                else if (val <= -32768.0)
                                {
                                    pcm = -32768;
                                }
                                else
                                {
                                    pcm = (int)val;
                                }

                                BinaryPrimitives.WriteInt16LittleEndian(outSpan.Slice(outBytePos, 2), (short)pcm);
                                outBytePos += 2;
                            }
                        }

                        outputWavStream.Write(pcmFrameBuf, 0, outBytePos);
                        writtenSamples = Math.Max(writtenSamples, destStart + copyLen);
                    }
                }

                if (writeSmpl)
                {
                    Span<byte> smplSpan = stackalloc byte[68];
                    WriteSmplChunk(smplSpan, header.SampleRate, header.LoopStartSample, header.LoopEndSample);
                    outputWavStream.Write(smplSpan);
                }

                return new CriHcaStreamDecodeResult
                {
                    Success = true,
                    Header = header,
                    BytesWritten = 44L + writtenSamples * frameBytesPcm + smplBytes,
                    DecodedSamplesPerChannel = writtenSamples,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated || writtenSamples < header.SampleCount
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frameBuf);
                ArrayPool<byte>.Shared.Return(pcmFrameBuf);
            }
        }

        internal static int ReadExactOrEofInternal(Stream stream, Span<byte> destination) =>
            ReadExactOrEof(stream, destination);

        internal static ChannelState[] CreateChannelStates(CriHcaHeader header)
        {
            int trackCount = Math.Max(1, (int)header.TrackCount);
            var channelTypes = BuildChannelTypes(header.Channels, trackCount, header.ChannelConfig, header.StereoBandCount);
            var channelStates = new ChannelState[header.Channels];
            for (int c = 0; c < header.Channels; c++)
            {
                channelStates[c] = new ChannelState
                {
                    Type = channelTypes[c],
                    CodedScaleFactorCount = channelTypes[c] == HcaChannelType.StereoSecondary
                        ? header.BaseBandCount
                        : header.BaseBandCount + header.StereoBandCount
                };
            }

            return channelStates;
        }

        internal static byte[] BuildAthCurveForHeader(CriHcaHeader header) =>
            header.UseAthCurve ? BuildScaledAthCurve(header.SampleRate) : new byte[SamplesPerSubframe];

        internal static int ComputeHfrGroupCount(CriHcaHeader header)
        {
            int hfrBandCount = Math.Max(0, header.TotalBandCount - header.BaseBandCount - header.StereoBandCount);
            return header.BandsPerHfrGroup > 0 && hfrBandCount > 0
                ? (hfrBandCount + header.BandsPerHfrGroup - 1) / header.BandsPerHfrGroup
                : 0;
        }

        internal static bool UnpackFrameInternal(
            ReadOnlySpan<byte> frameSpan,
            ChannelState[] channels,
            byte[] athCurve,
            int hfrGroupCount,
            int version,
            int minResolution,
            int maxResolution,
            bool strictZeroPadding,
            out string? error) =>
            UnpackFrame(frameSpan, channels, athCurve, hfrGroupCount, version, minResolution, maxResolution, strictZeroPadding, out error);

        internal static void TransformFrameInternal(
            ChannelState[] channels,
            int minResolution,
            int msStereo,
            int hfrChannelLimit,
            int hfrGroupCount,
            int bandsPerHfrGroup,
            int baseBandCount,
            int stereoBandCount,
            int totalBandCount,
            int version,
            ref uint lcgState) =>
            TransformFrame(channels, minResolution, msStereo, hfrChannelLimit, hfrGroupCount, bandsPerHfrGroup, baseBandCount, stereoBandCount, totalBandCount, version, ref lcgState);

        internal static byte AmbisonicsFlagValue => AmbisonicsFlag;
        internal static int MdctBitsValue => MdctBits;

        private static int ReadExactOrEof(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int n = stream.Read(destination.Slice(total));
                if (n <= 0)
                {
                    break;
                }
                total += n;
            }
            return total;
        }

        private static void WriteWavHeaderSpan(Span<byte> span, int sampleRate, int channels, uint pcmDataBytes, uint riffSize)
        {
            span[0] = (byte)'R';
            span[1] = (byte)'I';
            span[2] = (byte)'F';
            span[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), riffSize);
            span[8] = (byte)'W';
            span[9] = (byte)'A';
            span[10] = (byte)'V';
            span[11] = (byte)'E';

            span[12] = (byte)'f';
            span[13] = (byte)'m';
            span[14] = (byte)'t';
            span[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 16);

            span[36] = (byte)'d';
            span[37] = (byte)'a';
            span[38] = (byte)'t';
            span[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), pcmDataBytes);
        }

        private static bool UnpackFrame(
            ReadOnlySpan<byte> frameSpan,
            ChannelState[] channels,
            byte[] athCurve,
            int hfrGroupCount,
            int version,
            int minResolution,
            int maxResolution,
            bool strictZeroPadding,
            out string? error)
        {
            error = null;
            var reader = new MsbBitReader(frameSpan);

            int sync = reader.ReadInt(16);
            if (sync != 0xFFFF)
            {
                error = "invalid sync word.";
                return false;
            }

            int acceptableNoiseLevel = reader.ReadInt(9);
            int evaluationBoundary = reader.ReadInt(7);
            int packedNoiseLevel = (acceptableNoiseLevel << 8) - evaluationBoundary;

            for (int c = 0; c < channels.Length; c++)
            {
                var ch = channels[c];
                if (!UnpackScaleFactors(ch, ref reader, hfrGroupCount, version))
                {
                    error = $"corrupt scale factor stream on channel {c}.";
                    return false;
                }

                if (!UnpackIntensityOrHfr(ch, ref reader, hfrGroupCount, version))
                {
                    error = $"corrupt intensity/HFR stream on channel {c}.";
                    return false;
                }

                CalculateResolutions(ch, packedNoiseLevel, athCurve, minResolution, maxResolution);
                CalculateGain(ch);
            }

            for (int sf = 0; sf < SubframesPerFrame; sf++)
            {
                for (int c = 0; c < channels.Length; c++)
                {
                    DequantizeSubframe(channels[c], ref reader, sf);
                }
            }

            // Allow up to 2 bits overlap into checksum padding per clHCA compatibility note (14b instead of 16b).
            if (reader.Position + 14 > reader.LengthBits)
            {
                error = $"bitstream overrun (read {reader.Position} bits of {reader.LengthBits}).";
                return false;
            }

            if (strictZeroPadding && !HasZeroTrailingPaddingBits(frameSpan, reader.Position))
            {
                error = "non-zero trailing padding bits detected after unpacked bitstream (wrong key or corrupt frame).";
                return false;
            }

            return true;
        }

        private static bool HasZeroTrailingPaddingBits(ReadOnlySpan<byte> frameSpan, int bitPosition)
        {
            int payloadEndBytes = frameSpan.Length - 2;
            int payloadEndBits = payloadEndBytes * 8;
            if (bitPosition >= payloadEndBits)
            {
                return true;
            }

            int byteIdx = bitPosition >> 3;
            int bitOffset = bitPosition & 7;
            if (bitOffset != 0)
            {
                byte mask = (byte)(0xFF >> bitOffset);
                if ((frameSpan[byteIdx] & mask) != 0)
                {
                    return false;
                }

                byteIdx++;
            }

            for (int i = byteIdx; i < payloadEndBytes; i++)
            {
                if (frameSpan[i] != 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool UnpackScaleFactors(ChannelState ch, ref MsbBitReader reader, int hfrGroupCount, int version)
        {
            int csCount = ch.CodedScaleFactorCount;
            int hsCount = (ch.Type == HcaChannelType.StereoSecondary || hfrGroupCount == 0 || version <= HcaVersionV200)
                ? 0
                : hfrGroupCount;
            int sfCount = csCount + hsCount;
            if (sfCount <= 0 || sfCount > SamplesPerSubframe)
            {
                return false;
            }

            int deltaBits = reader.ReadInt(3);
            if (deltaBits == 0)
            {
                Array.Clear(ch.ScaleFactors, 0, SamplesPerSubframe);
                return true;
            }

            if (deltaBits >= 6)
            {
                for (int i = 0; i < sfCount; i++)
                {
                    ch.ScaleFactors[i] = reader.ReadInt(6);
                }
            }
            else
            {
                int escape = (1 << deltaBits) - 1;
                int bias = escape >> 1;
                int value = reader.ReadInt(6);
                ch.ScaleFactors[0] = value;

                for (int i = 1; i < sfCount; i++)
                {
                    int delta = reader.ReadInt(deltaBits);
                    if (delta == escape)
                    {
                        value = reader.ReadInt(6);
                    }
                    else
                    {
                        int nextVal = value + (delta - bias);
                        if (nextVal < 0 || nextVal >= 64)
                        {
                            return false;
                        }
                        value = nextVal;
                    }
                    ch.ScaleFactors[i] = value;
                }
            }

            // Copy v3.0 HFR group scale factors to the end of ScaleFactors[128 - hsCount .. 127].
            for (int i = hsCount; i > 0; i--)
            {
                ch.ScaleFactors[SamplesPerSubframe - 1 - hsCount + i] = ch.ScaleFactors[csCount - 1 + i];
            }

            return true;
        }

        private static bool UnpackIntensityOrHfr(ChannelState ch, ref MsbBitReader reader, int hfrGroupCount, int version)
        {
            if (ch.Type == HcaChannelType.StereoSecondary)
            {
                if (version <= HcaVersionV200)
                {
                    int first = reader.PeekInt(4);
                    ch.Intensity[0] = first;
                    if (first < 15)
                    {
                        reader.Position += 4;
                        for (int sf = 1; sf < SubframesPerFrame; sf++)
                        {
                            ch.Intensity[sf] = reader.ReadInt(4);
                        }
                    }
                }
                else
                {
                    int value = reader.ReadInt(4);
                    if (value < 15)
                    {
                        int deltaBits = reader.ReadInt(2);
                        ch.Intensity[0] = value;
                        if (deltaBits == 3)
                        {
                            for (int sf = 1; sf < SubframesPerFrame; sf++)
                            {
                                ch.Intensity[sf] = reader.ReadInt(4);
                            }
                        }
                        else
                        {
                            int bits = deltaBits + 1;
                            int escape = (2 << deltaBits) - 1;
                            int bias = escape >> 1;
                            for (int sf = 1; sf < SubframesPerFrame; sf++)
                            {
                                int delta = reader.ReadInt(bits);
                                if (delta == escape)
                                {
                                    value = reader.ReadInt(4);
                                }
                                else
                                {
                                    value = value - bias + delta;
                                    if ((uint)value > 15u)
                                    {
                                        return false;
                                    }
                                }
                                ch.Intensity[sf] = value;
                            }
                        }
                    }
                    else
                    {
                        for (int sf = 0; sf < SubframesPerFrame; sf++)
                        {
                            ch.Intensity[sf] = 7;
                        }
                    }
                }
            }
            else if (version <= HcaVersionV200 && hfrGroupCount > 0)
            {
                int hfrOffset = SamplesPerSubframe - hfrGroupCount;
                for (int g = 0; g < hfrGroupCount; g++)
                {
                    ch.ScaleFactors[hfrOffset + g] = reader.ReadInt(6);
                }
            }

            return true;
        }

        private static void CalculateResolutions(
            ChannelState ch,
            int packedNoiseLevel,
            byte[] athCurve,
            int minResolution,
            int maxResolution)
        {
            int count = ch.CodedScaleFactorCount;
            int noiseCount = 0;
            int validCount = 0;
            var curve = CriHcaTables.ScaleToResolutionCurve;

            for (int i = 0; i < count; i++)
            {
                int sf = ch.ScaleFactors[i];
                int res = 0;
                if (sf > 0)
                {
                    int noiseLevel = athCurve[i] + ((packedNoiseLevel + i) >> 8);
                    int curvePos = noiseLevel + 1 - ((5 * sf) >> 1);
                    if (curvePos < 0)
                    {
                        res = 15;
                    }
                    else if (curvePos < curve.Length)
                    {
                        res = curve[curvePos];
                    }
                    else
                    {
                        res = 0;
                    }

                    if (res > maxResolution)
                    {
                        res = maxResolution;
                    }
                    else if (res < minResolution)
                    {
                        res = minResolution;
                    }

                    if (res == 0)
                    {
                        ch.Noises[noiseCount++] = (byte)i;
                    }
                    else
                    {
                        ch.Noises[SamplesPerSubframe - 1 - validCount] = (byte)i;
                        validCount++;
                    }
                }

                ch.Resolution[i] = res;
            }

            ch.NoiseCount = noiseCount;
            ch.ValidCount = validCount;
            if (count < SamplesPerSubframe)
            {
                Array.Clear(ch.Resolution, count, SamplesPerSubframe - count);
            }
        }

        private static void CalculateGain(ChannelState ch)
        {
            var scaleTable = CriHcaTables.DequantizerScalingTable;
            var stepTable = CriHcaTables.QuantizerStepSize;
            int count = ch.CodedScaleFactorCount;
            for (int i = 0; i < count; i++)
            {
                ch.Gain[i] = scaleTable[ch.ScaleFactors[i] & 0x3F] * stepTable[ch.Resolution[i] & 0x0F];
            }
        }

        private static void DequantizeSubframe(ChannelState ch, ref MsbBitReader reader, int subframe)
        {
            int count = ch.CodedScaleFactorCount;
            double[] spectra = ch.Spectra[subframe];
            var maxBitsTable = CriHcaTables.QuantizedSpectrumMaxBits;
            var specBitsTable = CriHcaTables.QuantizedSpectrumBits;
            var specValTable = CriHcaTables.QuantizedSpectrumValue;

            for (int i = 0; i < count; i++)
            {
                int res = ch.Resolution[i];
                int maxBits = maxBitsTable[res];
                if (maxBits == 0)
                {
                    spectra[i] = 0.0;
                    continue;
                }

                int code = reader.PeekInt(maxBits);
                int q;
                if (res < 8)
                {
                    int actualBits = specBitsTable[res][code];
                    q = specValTable[res][code];
                    reader.Position += actualBits;
                }
                else
                {
                    int mag = code >> 1;
                    if (mag == 0)
                    {
                        q = 0;
                        reader.Position += maxBits - 1;
                    }
                    else
                    {
                        q = (code & 1) != 0 ? -mag : mag;
                        reader.Position += maxBits;
                    }
                }

                spectra[i] = q * ch.Gain[i];
            }

            if (count < SamplesPerSubframe)
            {
                Array.Clear(spectra, count, SamplesPerSubframe - count);
            }
        }

        private static void TransformFrame(
            ChannelState[] channels,
            int minResolution,
            int msStereo,
            int hfrChannelLimit,
            int hfrGroupCount,
            int bandsPerHfrGroup,
            int baseBandCount,
            int stereoBandCount,
            int totalBandCount,
            int version,
            ref uint lcgState)
        {
            for (int sf = 0; sf < SubframesPerFrame; sf++)
            {
                for (int c = 0; c < hfrChannelLimit; c++)
                {
                    ReconstructNoise(channels[c], minResolution, msStereo, ref lcgState, sf);
                    ReconstructHighFrequency(
                        channels[c],
                        hfrGroupCount,
                        bandsPerHfrGroup,
                        stereoBandCount,
                        baseBandCount,
                        totalBandCount,
                        version,
                        sf);
                }

                if (stereoBandCount > 0)
                {
                    for (int c = 0; c < channels.Length - 1; c++)
                    {
                        if (channels[c].Type != HcaChannelType.StereoPrimary)
                        {
                            continue;
                        }

                        ApplyIntensityStereo(channels[c], channels[c + 1], sf, baseBandCount, totalBandCount);
                        if (msStereo != 0)
                        {
                            ApplyMsStereo(channels[c], channels[c + 1], sf, baseBandCount);
                        }
                    }
                }

                for (int c = 0; c < channels.Length; c++)
                {
                    RunImdct(channels[c], sf);
                }
            }
        }

        private static void ReconstructNoise(
            ChannelState ch,
            int minResolution,
            int msStereo,
            ref uint lcgState,
            int subframe)
        {
            if (minResolution > 0 || ch.ValidCount == 0 || ch.NoiseCount == 0)
            {
                return;
            }

            if (msStereo != 0 && ch.Type != HcaChannelType.StereoPrimary)
            {
                return;
            }

            uint random = lcgState;
            double[] spectra = ch.Spectra[subframe];
            var convTable = CriHcaTables.ScaleConversionTable;

            for (int i = 0; i < ch.NoiseCount; i++)
            {
                random = unchecked(0x343FDu * random + 0x269EC3u);
                int rand15 = (int)((random >> 16) & 0x7FFFu);
                int randomIndex = SamplesPerSubframe - ch.ValidCount + ((rand15 * ch.ValidCount) >> 15);
                int targetIndex = ch.Noises[i];
                int sourceIndex = ch.Noises[randomIndex];

                int scIndex = ch.ScaleFactors[targetIndex] - ch.ScaleFactors[sourceIndex] + 62;
                scIndex = Math.Clamp(scIndex, 0, convTable.Length - 1);
                spectra[targetIndex] = convTable[scIndex] * spectra[sourceIndex];
            }

            lcgState = random;
        }

        private static void ReconstructHighFrequency(
            ChannelState ch,
            int hfrGroupCount,
            int bandsPerHfrGroup,
            int stereoBandCount,
            int baseBandCount,
            int totalBandCount,
            int version,
            int subframe)
        {
            if (bandsPerHfrGroup <= 0 || hfrGroupCount <= 0 || ch.Type == HcaChannelType.StereoSecondary)
            {
                return;
            }

            int startBand = baseBandCount + stereoBandCount;
            int highBand = startBand;
            int lowBand = startBand - 1;
            int hfrOffset = SamplesPerSubframe - hfrGroupCount;
            int groupLimit = version <= HcaVersionV200 ? hfrGroupCount : (hfrGroupCount >> 1);

            double[] spectra = ch.Spectra[subframe];
            var convTable = CriHcaTables.ScaleConversionTable;

            for (int group = 0; group < hfrGroupCount; group++)
            {
                int lowStep = group < groupLimit ? -1 : 1;
                if (highBand >= totalBandCount || lowBand < 0 || lowBand >= SamplesPerSubframe)
                {
                    break;
                }

                for (int i = 0; i < bandsPerHfrGroup; i++)
                {
                    if (highBand >= totalBandCount || lowBand < 0 || lowBand >= SamplesPerSubframe)
                    {
                        break;
                    }

                    int scIndex = ch.ScaleFactors[hfrOffset + group] - ch.ScaleFactors[lowBand] + 63;
                    scIndex = Math.Clamp(scIndex, 0, convTable.Length - 1);
                    spectra[highBand] = convTable[scIndex] * spectra[lowBand];

                    highBand++;
                    lowBand += lowStep;
                }
            }

            if (highBand > 0 && highBand <= SamplesPerSubframe)
            {
                spectra[highBand - 1] = 0.0;
            }
        }

        private static void ApplyIntensityStereo(
            ChannelState primary,
            ChannelState secondary,
            int subframe,
            int baseBandCount,
            int totalBandCount)
        {
            double ratioL = CriHcaTables.IntensityRatioTable[secondary.Intensity[subframe] & 0x0F];
            double ratioR = 2.0 - ratioL;
            double[] spL = primary.Spectra[subframe];
            double[] spR = secondary.Spectra[subframe];

            for (int b = baseBandCount; b < totalBandCount; b++)
            {
                double val = spL[b];
                spL[b] = val * ratioL;
                spR[b] = val * ratioR;
            }
        }

        private static void ApplyMsStereo(
            ChannelState primary,
            ChannelState secondary,
            int subframe,
            int baseBandCount)
        {
            const double invSqrt2 = 0.70710678118654752440;
            double[] spL = primary.Spectra[subframe];
            double[] spR = secondary.Spectra[subframe];

            for (int b = 0; b < baseBandCount; b++)
            {
                double m = spL[b];
                double s = spR[b];
                spL[b] = (m + s) * invSqrt2;
                spR[b] = (m - s) * invSqrt2;
            }
        }

        private static void RunImdct(ChannelState ch, int subframe)
        {
            const int size = SamplesPerSubframe;
            const int half = size / 2;

            double[] dctOut = ch.ScratchMdct;
            RunDct4(ch.Spectra[subframe], dctOut, ch.ScratchDct);

            double[] window = CriHcaTables.MdctWindow;
            double[] output = ch.Wave[subframe];
            double[] prev = ch.ImdctPrevious;

            for (int i = 0; i < half; i++)
            {
                output[i] = window[i] * dctOut[i + half] + prev[i];
                output[i + half] = window[i + half] * -dctOut[size - 1 - i] - prev[i + half];
                prev[i] = window[size - 1 - i] * -dctOut[half - i - 1];
                prev[i + half] = window[half - i - 1] * dctOut[i];
            }
        }

        private static void RunDct4(double[] input, double[] output, double[] dctTemp)
        {
            const int size = SamplesPerSubframe;
            const int lastIndex = size - 1;
            const int halfSize = size / 2;

            double[] sinTable = DctTables.SinTables[MdctBits];
            double[] cosTable = DctTables.CosTables[MdctBits];

            for (int i = 0; i < halfSize; i++)
            {
                int i2 = i * 2;
                double a = input[i2];
                double b = input[lastIndex - i2];
                double sin = sinTable[i];
                double cos = cosTable[i];
                dctTemp[i2] = a * cos + b * sin;
                dctTemp[i2 + 1] = a * sin - b * cos;
            }

            const int stageCount = MdctBits - 1;
            for (int stage = 0; stage < stageCount; stage++)
            {
                int blockCount = 1 << stage;
                int blockSizeBits = stageCount - stage;
                int blockHalfSizeBits = blockSizeBits - 1;
                int blockSize = 1 << blockSizeBits;
                int blockHalfSize = 1 << blockHalfSizeBits;
                sinTable = DctTables.SinTables[blockHalfSizeBits];
                cosTable = DctTables.CosTables[blockHalfSizeBits];

                for (int block = 0; block < blockCount; block++)
                {
                    int blockBase = block * blockSize;
                    for (int i = 0; i < blockHalfSize; i++)
                    {
                        int frontPos = (blockBase + i) * 2;
                        int backPos = frontPos + blockSize;
                        double a = dctTemp[frontPos] - dctTemp[backPos];
                        double b = dctTemp[frontPos + 1] - dctTemp[backPos + 1];
                        double sin = sinTable[i];
                        double cos = cosTable[i];
                        dctTemp[frontPos] += dctTemp[backPos];
                        dctTemp[frontPos + 1] += dctTemp[backPos + 1];
                        dctTemp[backPos] = a * cos + b * sin;
                        dctTemp[backPos + 1] = a * sin - b * cos;
                    }
                }
            }

            var shuffle = DctTables.ShuffleTable;
            double scale = ImcdtScale;
            for (int i = 0; i < size; i++)
            {
                output[i] = dctTemp[shuffle[i]] * scale;
            }
        }

        private static HcaChannelType[] BuildChannelTypes(int channels, int trackCount, int channelConfig, int stereoBandCount)
        {
            var result = new HcaChannelType[channels];
            int channelsPerTrack = channels / Math.Max(1, trackCount);
            if (stereoBandCount <= 0 || channelsPerTrack <= 1)
            {
                return result;
            }

            for (int t = 0; t < trackCount; t++)
            {
                int baseIdx = t * channelsPerTrack;
                if (baseIdx + channelsPerTrack > channels)
                {
                    break;
                }

                switch (channelsPerTrack)
                {
                    case 2:
                        result[baseIdx + 0] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 1] = HcaChannelType.StereoSecondary;
                        break;
                    case 3:
                        result[baseIdx + 0] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 1] = HcaChannelType.StereoSecondary;
                        result[baseIdx + 2] = HcaChannelType.Discrete;
                        break;
                    case 4:
                        result[baseIdx + 0] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 1] = HcaChannelType.StereoSecondary;
                        if (channelConfig == 0)
                        {
                            result[baseIdx + 2] = HcaChannelType.StereoPrimary;
                            result[baseIdx + 3] = HcaChannelType.StereoSecondary;
                        }
                        break;
                    case 5:
                        result[baseIdx + 0] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 1] = HcaChannelType.StereoSecondary;
                        result[baseIdx + 2] = HcaChannelType.Discrete;
                        if (channelConfig <= 2)
                        {
                            result[baseIdx + 3] = HcaChannelType.StereoPrimary;
                            result[baseIdx + 4] = HcaChannelType.StereoSecondary;
                        }
                        break;
                    case 6:
                        result[baseIdx + 0] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 1] = HcaChannelType.StereoSecondary;
                        result[baseIdx + 2] = HcaChannelType.Discrete;
                        result[baseIdx + 3] = HcaChannelType.Discrete;
                        result[baseIdx + 4] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 5] = HcaChannelType.StereoSecondary;
                        break;
                    case 7:
                        result[baseIdx + 0] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 1] = HcaChannelType.StereoSecondary;
                        result[baseIdx + 2] = HcaChannelType.Discrete;
                        result[baseIdx + 3] = HcaChannelType.Discrete;
                        result[baseIdx + 4] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 5] = HcaChannelType.StereoSecondary;
                        result[baseIdx + 6] = HcaChannelType.Discrete;
                        break;
                    case 8:
                        result[baseIdx + 0] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 1] = HcaChannelType.StereoSecondary;
                        result[baseIdx + 2] = HcaChannelType.Discrete;
                        result[baseIdx + 3] = HcaChannelType.Discrete;
                        result[baseIdx + 4] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 5] = HcaChannelType.StereoSecondary;
                        result[baseIdx + 6] = HcaChannelType.StereoPrimary;
                        result[baseIdx + 7] = HcaChannelType.StereoSecondary;
                        break;
                }
            }

            return result;
        }

        private static byte[] BuildScaledAthCurve(int sampleRate)
        {
            var ath = new byte[SamplesPerSubframe];
            var baseCurve = CriHcaTables.AthCurve;
            int acc = 0;
            int i;
            for (i = 0; i < ath.Length; i++)
            {
                acc += sampleRate;
                int index = acc >> 13;
                if (index >= baseCurve.Length)
                {
                    break;
                }
                ath[i] = baseCurve[index];
            }

            for (; i < ath.Length; i++)
            {
                ath[i] = 0xFF;
            }

            return ath;
        }

        private static double[][] BuildAllSinTables(int maxBits)
        {
            var tables = new double[maxBits + 1][];
            for (int bits = 0; bits <= maxBits; bits++)
            {
                int size = 1 << bits;
                var sin = new double[size];
                for (int i = 0; i < size; i++)
                {
                    sin[i] = Math.Sin(Math.PI * (4 * i + 1) / (4 * size));
                }
                tables[bits] = sin;
            }
            return tables;
        }

        private static double[][] BuildAllCosTables(int maxBits)
        {
            var tables = new double[maxBits + 1][];
            for (int bits = 0; bits <= maxBits; bits++)
            {
                int size = 1 << bits;
                var cos = new double[size];
                for (int i = 0; i < size; i++)
                {
                    cos[i] = Math.Cos(Math.PI * (4 * i + 1) / (4 * size));
                }
                tables[bits] = cos;
            }
            return tables;
        }

        private static int[] BuildShuffleTable(int sizeBits)
        {
            int size = 1 << sizeBits;
            var table = new int[size];
            for (int i = 0; i < size; i++)
            {
                int v = i ^ (i >> 1);
                int rev = 0;
                for (int b = 0; b < sizeBits; b++)
                {
                    rev = (rev << 1) | ((v >> b) & 1);
                }
                table[i] = rev;
            }
            return table;
        }

        private static void WriteSmplChunk(Span<byte> span, int sampleRate, uint loopStartSample, uint loopEndSample)
        {
            span.Clear();
            span[0] = (byte)'s';
            span[1] = (byte)'m';
            span[2] = (byte)'p';
            span[3] = (byte)'l';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), 60u);
            uint samplePeriodNs = sampleRate > 0 ? (uint)Math.Round(1_000_000_000.0 / sampleRate) : 0u;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), samplePeriodNs);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), 60u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(36, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(52, 4), loopStartSample);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(56, 4), loopEndSample);
        }

        private ref struct MsbBitReader
        {
            private readonly ReadOnlySpan<byte> _data;
            public int LengthBits { get; }
            public int Position;

            public MsbBitReader(ReadOnlySpan<byte> data)
            {
                _data = data;
                LengthBits = data.Length * 8;
                Position = 0;
            }

            public int ReadInt(int bitCount)
            {
                int val = PeekInt(bitCount);
                Position += bitCount;
                return val;
            }

            public int PeekInt(int bitCount)
            {
                if (bitCount <= 0)
                {
                    return 0;
                }

                int remaining = LengthBits - Position;
                if (remaining <= 0)
                {
                    return 0;
                }

                if (bitCount > remaining)
                {
                    int extraBits = bitCount - remaining;
                    return PeekFallback(remaining) << extraBits;
                }

                int byteIndex = Position >> 3;
                int bitIndex = Position & 7;

                if (bitCount <= 9 && remaining >= 16)
                {
                    int value = (_data[byteIndex] << 8) | _data[byteIndex + 1];
                    value &= 0xFFFF >> bitIndex;
                    value >>= 16 - bitCount - bitIndex;
                    return value;
                }

                if (bitCount <= 17 && remaining >= 24)
                {
                    int value = (_data[byteIndex] << 16) | (_data[byteIndex + 1] << 8) | _data[byteIndex + 2];
                    value &= 0xFFFFFF >> bitIndex;
                    value >>= 24 - bitCount - bitIndex;
                    return value;
                }

                return PeekFallback(bitCount);
            }

            private int PeekFallback(int bitCount)
            {
                int value = 0;
                int byteIndex = Position >> 3;
                int bitIndex = Position & 7;
                int rem = bitCount;

                while (rem > 0)
                {
                    if (bitIndex >= 8)
                    {
                        bitIndex = 0;
                        byteIndex++;
                    }

                    int take = Math.Min(rem, 8 - bitIndex);
                    int mask = 0xFF >> bitIndex;
                    int bits = (mask & _data[byteIndex]) >> (8 - bitIndex - take);
                    value = (value << take) | bits;
                    bitIndex += take;
                    rem -= take;
                }

                return value;
            }
        }
    }

    public sealed class CriHcaPcmStream : IAudioPcmStream
    {
        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly CriHcaHeader _header;
        private readonly int _sourceChannels;
        private readonly int _outputChannels;
        private readonly bool _downmixToStereo;
        private readonly long _framesToDecodeMax;
        private readonly long _totalFrames;
        private readonly bool _hasLoop;
        private readonly long _loopStartFrame;
        private readonly long _loopEndFrame;
        private readonly int _hcaVersion;
        private readonly int _hfrGroupCount;
        private readonly int _hfrChannelLimit;
        private readonly byte[]? _cipherTable;
        private readonly byte[] _athCurve;
        private readonly CriHcaDecoder.ChannelState[] _channelStates;

        private byte[]? _frameBuf;
        private short[]? _pcmFrame;
        private int _frameOffset;
        private int _frameCount;
        private long _nextHcaFrame;
        private uint _lcgState = 1u;
        private long _positionFrames;
        private bool _disposed;

        private CriHcaPcmStream(
            Stream stream,
            bool leaveOpen,
            CriHcaHeader header,
            int sourceChannels,
            int outputChannels,
            bool downmixToStereo,
            long framesToDecodeMax,
            long totalFrames,
            bool hasLoop,
            long loopStartFrame,
            long loopEndFrame,
            int hcaVersion,
            int hfrGroupCount,
            int hfrChannelLimit,
            byte[]? cipherTable,
            byte[] athCurve,
            CriHcaDecoder.ChannelState[] channelStates)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;
            _header = header;
            _sourceChannels = sourceChannels;
            _outputChannels = outputChannels;
            _downmixToStereo = downmixToStereo;
            _framesToDecodeMax = framesToDecodeMax;
            _totalFrames = totalFrames;
            _hasLoop = hasLoop;
            _loopStartFrame = loopStartFrame;
            _loopEndFrame = loopEndFrame;
            _hcaVersion = hcaVersion;
            _hfrGroupCount = hfrGroupCount;
            _hfrChannelLimit = hfrChannelLimit;
            _cipherTable = cipherTable;
            _athCurve = athCurve;
            _channelStates = channelStates;

            _frameBuf = ArrayPool<byte>.Shared.Rent(header.FrameSize);
            _pcmFrame = ArrayPool<short>.Shared.Rent(CriHcaDecoder.SamplesPerFrame * sourceChannels);

            if (_stream.CanSeek)
            {
                _stream.Position = header.HeaderSize;
            }
        }

        public CriHcaHeader Header => _header;
        public int SampleRate => _header.SampleRate;
        public int Channels => _outputChannels;
        public long TotalFrames => _totalFrames;
        public long PositionFrames => _positionFrames;
        public bool CanSeek => !_disposed && _stream.CanSeek;
        public bool HasLoop => _hasLoop;
        public long LoopStartFrame => _loopStartFrame;
        public long LoopEndFrame => _loopEndFrame;

        public static bool TryOpen(
            Stream hcaStream,
            bool leaveOpen,
            out CriHcaPcmStream? pcmStream,
            out bool isProtected,
            out string? error,
            ushort awbSubkey = 0,
            ulong? decryptionKey = null,
            double? maxDurationSeconds = null,
            bool downmixToStereo = false)
        {
            pcmStream = null;
            isProtected = false;
            error = null;

            if (hcaStream == null)
            {
                error = "CRI HCA stream cannot be null.";
                return false;
            }

            if (!CriHcaInspector.TryInspect(hcaStream, awbSubkey, out var header, out string? inspectDiag) || header == null)
            {
                error = inspectDiag ?? "Failed to inspect CRI HCA header.";
                return FailOpen(hcaStream, leaveOpen);
            }

            if (header.IsEncrypted && !decryptionKey.HasValue)
            {
                isProtected = true;
                error = $"Encrypted HCA requires matching 64-bit key profile (cipher={header.CipherType}, subkey=0x{awbSubkey:X4}, masked={header.HasMaskedHeader}); decryption/protection bypass is not performed.";
                return FailOpen(hcaStream, leaveOpen);
            }

            if (!CriHcaDecoder.CanDecode(header, hcaStream, out string? canDiag, decryptionKey, awbSubkey))
            {
                isProtected = header.IsEncrypted;
                error = canDiag ?? "CRI HCA stream is not decodable.";
                return FailOpen(hcaStream, leaveOpen);
            }

            long availableFrames = (hcaStream.Length - header.HeaderSize) / header.FrameSize;
            long framesToDecodeMax = Math.Min((long)header.FrameCount, availableFrames);
            if (framesToDecodeMax <= 0)
            {
                error = "CRI HCA stream contains no complete frames.";
                return FailOpen(hcaStream, leaveOpen);
            }

            long totalDeclaredSamples = header.SampleCount > 0
                ? header.SampleCount
                : Math.Max(0L, framesToDecodeMax * CriHcaDecoder.SamplesPerFrame - header.EncoderDelay - header.EncoderPadding);
            long maxAvailableSamples = Math.Max(0L, framesToDecodeMax * CriHcaDecoder.SamplesPerFrame - header.EncoderDelay);
            long totalFrames = Math.Min(totalDeclaredSamples, maxAvailableSamples);

            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && double.IsFinite(maxDurationSeconds.Value))
            {
                double rawCap = maxDurationSeconds.Value * header.SampleRate;
                if (double.IsFinite(rawCap) && rawCap < totalFrames)
                {
                    long durCap = (long)Math.Floor(rawCap);
                    if (durCap > 0 && durCap < totalFrames)
                    {
                        totalFrames = durCap;
                    }
                }
            }

            if (totalFrames <= 0)
            {
                error = "CRI HCA stream contains zero decodable samples.";
                return FailOpen(hcaStream, leaveOpen);
            }

            bool hasLoop = header.HasLoop
                && header.LoopEndSample > header.LoopStartSample
                && header.LoopStartSample < totalFrames;
            long loopStart = hasLoop ? header.LoopStartSample : 0L;
            long loopEnd = hasLoop ? Math.Min(header.LoopEndSample, totalFrames - 1L) : 0L;

            int hcaVersion = (header.VersionMajor << 8) | header.VersionMinor;
            int hfrGroupCount = CriHcaDecoder.ComputeHfrGroupCount(header);
            int hfrChannelLimit = (header.ChannelConfig & CriHcaDecoder.AmbisonicsFlagValue) != 0 ? 1 : header.Channels;
            byte[] athCurve = CriHcaDecoder.BuildAthCurveForHeader(header);
            CriHcaDecoder.ChannelState[] channelStates = CriHcaDecoder.CreateChannelStates(header);
            byte[]? cipherTable = CriHcaCipher.BuildTableForHeader(header, decryptionKey, awbSubkey);

            bool doDownmix = downmixToStereo && header.Channels > 2;
            int outChannels = doDownmix ? 2 : header.Channels;

            pcmStream = new CriHcaPcmStream(
                hcaStream,
                leaveOpen,
                header,
                header.Channels,
                outChannels,
                doDownmix,
                framesToDecodeMax,
                totalFrames,
                hasLoop,
                loopStart,
                loopEnd,
                hcaVersion,
                hfrGroupCount,
                hfrChannelLimit,
                cipherTable,
                athCurve,
                channelStates);
            return true;
        }

        public int ReadFrames(Span<short> interleavedPcm16)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int maxFrames = interleavedPcm16.Length / _outputChannels;
            if (maxFrames <= 0 || _positionFrames >= _totalFrames)
            {
                return 0;
            }

            int remainingCaller = (int)Math.Min(maxFrames, _totalFrames - _positionFrames);
            int framesWritten = 0;
            short[] pcmBuf = _pcmFrame!;

            while (framesWritten < remainingCaller && _positionFrames < _totalFrames)
            {
                if (_frameOffset < _frameCount)
                {
                    int available = _frameCount - _frameOffset;
                    int take = Math.Min(available, remainingCaller - framesWritten);
                    WriteOutputFrames(
                        pcmBuf.AsSpan(_frameOffset * _sourceChannels, take * _sourceChannels),
                        take,
                        interleavedPcm16.Slice(framesWritten * _outputChannels, take * _outputChannels));
                    _frameOffset += take;
                    framesWritten += take;
                    _positionFrames += take;
                    continue;
                }

                if (_nextHcaFrame >= _framesToDecodeMax)
                {
                    break;
                }

                if (!DecodeHcaFrame(_nextHcaFrame, writeOutput: true))
                {
                    break;
                }
            }

            return framesWritten;
        }

        public bool TrySeekFrame(long frameIndex)
        {
            if (_disposed || !_stream.CanSeek || frameIndex < 0)
            {
                return false;
            }

            long target = Math.Min(frameIndex, _totalFrames);
            if (target >= _totalFrames)
            {
                _frameOffset = 0;
                _frameCount = 0;
                _nextHcaFrame = _framesToDecodeMax;
                _positionFrames = _totalFrames;
                return true;
            }

            long hcaSample = target + _header.EncoderDelay;
            long targetHcaFrame = hcaSample / CriHcaDecoder.SamplesPerFrame;
            if (targetHcaFrame >= _framesToDecodeMax)
            {
                return false;
            }

            for (int c = 0; c < _channelStates.Length; c++)
            {
                Array.Clear(_channelStates[c].ImdctPrevious, 0, _channelStates[c].ImdctPrevious.Length);
            }

            _lcgState = 1u;
            _frameOffset = 0;
            _frameCount = 0;

            if (targetHcaFrame > 0)
            {
                if (!DecodeHcaFrame(targetHcaFrame - 1, writeOutput: false))
                {
                    return false;
                }
            }

            if (!DecodeHcaFrame(targetHcaFrame, writeOutput: true))
            {
                return false;
            }

            long destStart = Math.Max(0L, targetHcaFrame * CriHcaDecoder.SamplesPerFrame - _header.EncoderDelay);
            _frameOffset = (int)Math.Clamp(target - destStart, 0L, _frameCount);
            _positionFrames = target;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            byte[]? frameBuf = _frameBuf;
            _frameBuf = null;
            if (frameBuf != null)
            {
                ArrayPool<byte>.Shared.Return(frameBuf);
            }

            short[]? pcmFrame = _pcmFrame;
            _pcmFrame = null;
            if (pcmFrame != null)
            {
                ArrayPool<short>.Shared.Return(pcmFrame);
            }

            if (!_leaveOpen)
            {
                _stream.Dispose();
            }
        }

        private bool DecodeHcaFrame(long hcaFrameIndex, bool writeOutput)
        {
            int frameSize = _header.FrameSize;
            long fileOffset = _header.HeaderSize + hcaFrameIndex * frameSize;
            if (fileOffset < 0 || fileOffset + frameSize > _stream.Length)
            {
                return false;
            }

            if (_stream.Position != fileOffset)
            {
                _stream.Position = fileOffset;
            }

            byte[] frameBuf = _frameBuf!;
            int read = CriHcaDecoder.ReadExactOrEofInternal(_stream, frameBuf.AsSpan(0, frameSize));
            if (read < frameSize)
            {
                return false;
            }

            Span<byte> frameSpan = frameBuf.AsSpan(0, frameSize);
            if (_cipherTable != null)
            {
                if (!CriHcaCipher.TryDecryptFrameInPlace(frameSpan, _cipherTable, out _))
                {
                    return false;
                }
            }
            else
            {
                if (frameSpan[0] != 0xFF || frameSpan[1] != 0xFF)
                {
                    return false;
                }

                if (CriHcaDecoder.ComputeCrc16(frameSpan) != 0)
                {
                    return false;
                }
            }

            if (!CriHcaDecoder.UnpackFrameInternal(
                frameSpan,
                _channelStates,
                _athCurve,
                _hfrGroupCount,
                _hcaVersion,
                _header.MinResolution,
                _header.MaxResolution,
                strictZeroPadding: _cipherTable != null,
                out _))
            {
                return false;
            }

            CriHcaDecoder.TransformFrameInternal(
                _channelStates,
                _header.MinResolution,
                _header.MsStereo,
                _hfrChannelLimit,
                _hfrGroupCount,
                _header.BandsPerHfrGroup,
                _header.BaseBandCount,
                _header.StereoBandCount,
                _header.TotalBandCount,
                _hcaVersion,
                ref _lcgState);

            _nextHcaFrame = hcaFrameIndex + 1;
            if (!writeOutput)
            {
                return true;
            }

            long frameStartSample = hcaFrameIndex * CriHcaDecoder.SamplesPerFrame - _header.EncoderDelay;
            int srcStart = frameStartSample < 0 ? (int)Math.Min(CriHcaDecoder.SamplesPerFrame, -frameStartSample) : 0;
            long destStart = Math.Max(0L, frameStartSample);
            long remaining = _totalFrames - destStart;
            int copyLen = (int)Math.Min(CriHcaDecoder.SamplesPerFrame - srcStart, Math.Max(0L, remaining));

            short[] outBuf = _pcmFrame!;
            int outIndex = 0;
            int mdctBits = CriHcaDecoder.MdctBitsValue;
            int subframeMask = CriHcaDecoder.SamplesPerSubframe - 1;

            for (int s = srcStart; s < srcStart + copyLen; s++)
            {
                int sf = s >> mdctBits;
                int idx = s & subframeMask;
                for (int c = 0; c < _sourceChannels; c++)
                {
                    double val = _channelStates[c].Wave[sf][idx] * 32768.0;
                    int pcm;
                    if (double.IsNaN(val))
                    {
                        pcm = 0;
                    }
                    else if (val >= 32767.0)
                    {
                        pcm = 32767;
                    }
                    else if (val <= -32768.0)
                    {
                        pcm = -32768;
                    }
                    else
                    {
                        pcm = (int)val;
                    }

                    outBuf[outIndex++] = (short)pcm;
                }
            }

            _frameOffset = 0;
            _frameCount = copyLen;
            return true;
        }

        private void WriteOutputFrames(ReadOnlySpan<short> source, int frameCount, Span<short> destination)
        {
            if (!_downmixToStereo)
            {
                source.Slice(0, frameCount * _sourceChannels).CopyTo(destination.Slice(0, frameCount * _sourceChannels));
                return;
            }

            float leftNorm = 1f;
            float rightNorm = 1f;
            for (int ch = 2; ch < _sourceChannels; ch++)
            {
                if (ch == 2 && _sourceChannels != 4)
                {
                    leftNorm += 0.70710677f;
                    rightNorm += 0.70710677f;
                }
                else if (ch == 3 && _sourceChannels >= 5) continue;
                else if ((ch & 1) == 0) leftNorm += 0.70710677f;
                else rightNorm += 0.70710677f;
            }
            leftNorm = leftNorm > 1f ? 1f / leftNorm : 1f;
            rightNorm = rightNorm > 1f ? 1f / rightNorm : 1f;

            for (int f = 0; f < frameCount; f++)
            {
                int baseIdx = f * _sourceChannels;
                float left = 0f;
                float right = 0f;
                for (int ch = 0; ch < _sourceChannels; ch++)
                {
                    float s = source[baseIdx + ch] / 32768f;
                    if (ch == 0) left += s;
                    else if (ch == 1) right += s;
                    else if (ch == 2 && _sourceChannels != 4)
                    {
                        left += s * 0.70710677f;
                        right += s * 0.70710677f;
                    }
                    else if (ch == 3 && _sourceChannels >= 5) continue;
                    else if ((ch & 1) == 0) left += s * 0.70710677f;
                    else right += s * 0.70710677f;
                }

                destination[f * 2] = FloatToInt16(left * leftNorm);
                destination[f * 2 + 1] = FloatToInt16(right * rightNorm);
            }
        }

        private static short FloatToInt16(float value)
        {
            if (float.IsNaN(value))
            {
                return 0;
            }

            float clamped = Math.Clamp(value, -1f, 1f);
            float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
            return (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
        }

        private static bool FailOpen(Stream stream, bool leaveOpen)
        {
            if (!leaveOpen)
            {
                stream.Dispose();
            }

            return false;
        }
    }
}
