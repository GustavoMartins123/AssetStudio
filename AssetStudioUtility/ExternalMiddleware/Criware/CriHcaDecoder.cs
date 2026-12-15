// SPDX-License-Identifier: MIT
// Pure-C# managed unencrypted CRIWARE HCA (v1.x / v2.0 / v3.0) decoder.
// Clean-room implementation based on public HCA codec documentation and
// permissive open-source references (VGAudio MIT / clHCA ISC).
// Strictly fails closed on encrypted streams (ciph != 0, masked header, or AWB subkey != 0).
#nullable enable
using System;
using System.Buffers.Binary;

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

    public static class CriHcaDecoder
    {
        public const int SubframesPerFrame = 8;
        public const int SamplesPerSubframe = 128;
        public const int SamplesPerFrame = SubframesPerFrame * SamplesPerSubframe;
        public const int MaxChannels = 16;

        private const int MdctBits = 7;
        private const int HcaVersionV200 = 0x0200;
        private const byte AmbisonicsFlag = 0x80;

        // Physical ceiling only: WAV header (44) + PCM16 samples + optional smpl chunk (68) must fit in one byte[].
        private const long MaxManagedWavBytes = 0x7FFFFFC7L;

        private static readonly ushort[] Crc16Table = BuildCrc16Table(0x8005);
        private static readonly double[][] DctSinTables = BuildAllSinTables(MdctBits);
        private static readonly double[][] DctCosTables = BuildAllCosTables(MdctBits);
        private static readonly int[] DctShuffleTable = BuildShuffleTable(MdctBits);
        private static readonly double ImcdtScale = Math.Sqrt(2.0 / SamplesPerSubframe);

        private enum HcaChannelType : byte
        {
            Discrete = 0,
            StereoPrimary = 1,
            StereoSecondary = 2
        }

        private sealed class ChannelState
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

        public static ushort ComputeCrc16(ReadOnlySpan<byte> data)
        {
            ushort crc = 0;
            var table = Crc16Table;
            for (int i = 0; i < data.Length; i++)
            {
                crc = (ushort)((crc << 8) ^ table[(crc >> 8) ^ data[i]]);
            }
            return crc;
        }

        public static bool CanDecode(CriHcaHeader header, ReadOnlySpan<byte> hcaData, out string? diagnostic)
        {
            diagnostic = null;
            if (header == null)
            {
                diagnostic = "CRI HCA header is missing.";
                return false;
            }

            if (header.IsEncrypted)
            {
                diagnostic = $"CRI HCA stream is encrypted (cipher={header.CipherType}, subkey={(header.HasAwbSubkey ? "present" : "none")}, masked={header.HasMaskedHeader}); decryption/protection bypass is not performed.";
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

            if ((long)header.HeaderSize + header.FrameSize > hcaData.Length)
            {
                diagnostic = $"CRI HCA payload is truncated (length={hcaData.Length}, need at least {header.HeaderSize + header.FrameSize} bytes for first frame).";
                return false;
            }

            ReadOnlySpan<byte> firstFrame = hcaData.Slice(header.HeaderSize, header.FrameSize);
            if (firstFrame[0] != 0xFF || firstFrame[1] != 0xFF)
            {
                diagnostic = "CRI HCA first frame does not start with 0xFFFF sync word (stream may be corrupt or encrypted).";
                return false;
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
            if (!CriHcaInspector.TryInspect(hcaData, awbSubkey, out var header, out string? inspectDiag) || header == null)
            {
                return new CriHcaDecodeResult
                {
                    Success = false,
                    Diagnostic = inspectDiag ?? "Failed to inspect CRI HCA header."
                };
            }

            if (header.IsEncrypted)
            {
                return new CriHcaDecodeResult
                {
                    Success = false,
                    Header = header,
                    IsProtectedOrEncrypted = true,
                    Diagnostic = $"CRI HCA stream is encrypted (cipher={header.CipherType}, subkey=0x{awbSubkey:X4}, masked={header.HasMaskedHeader}); decryption/protection bypass is not performed."
                };
            }

            if (!CanDecode(header, hcaData, out string? canDiag))
            {
                return new CriHcaDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = canDiag ?? "CRI HCA stream is not decodable."
                };
            }

            int channels = header.Channels;
            int frameSize = header.FrameSize;
            int availableFrames = (hcaData.Length - header.HeaderSize) / frameSize;
            long framesToDecodeMax = Math.Min((long)header.FrameCount, availableFrames);
            if (framesToDecodeMax <= 0)
            {
                return new CriHcaDecodeResult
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

            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d)
            {
                long durCap = (long)Math.Floor(maxDurationSeconds.Value * header.SampleRate);
                if (durCap > 0 && durCap < targetSamples)
                {
                    targetSamples = durCap;
                }
            }

            int frameBytesPcm = channels * 2;
            long outputByteCap = MaxManagedWavBytes;
            if (maxOutputBytes.HasValue && maxOutputBytes.Value > 128 && maxOutputBytes.Value < outputByteCap)
            {
                outputByteCap = maxOutputBytes.Value;
            }

            long maxSamplesByMemory = Math.Max(0L, (outputByteCap - 44L - 68L) / frameBytesPcm);
            if (targetSamples > maxSamplesByMemory)
            {
                targetSamples = maxSamplesByMemory;
            }

            if (targetSamples <= 0)
            {
                return new CriHcaDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = "CRI HCA stream produced zero decodable samples within configured output limits."
                };
            }

            long framesNeeded = (targetSamples + header.EncoderDelay + SamplesPerFrame - 1L) / SamplesPerFrame;
            int frameLoopCount = (int)Math.Min(framesToDecodeMax, framesNeeded);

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
                && header.HasLoop
                && header.LoopEndSample > header.LoopStartSample
                && header.LoopEndSample <= targetSamples;

            int pcmDataBytes = checked((int)(targetSamples * frameBytesPcm));
            int smplBytes = writeSmpl ? 68 : 0;
            byte[] wav = new byte[44 + pcmDataBytes + smplBytes];
            WriteWavHeader(wav, header.SampleRate, channels, pcmDataBytes, smplBytes);

            uint lcgState = 1u;
            int hfrChannelLimit = (header.ChannelConfig & AmbisonicsFlag) != 0 ? 1 : channels;
            long writtenSamples = 0;

            for (int f = 0; f < frameLoopCount; f++)
            {
                ReadOnlySpan<byte> frameSpan = hcaData.Slice(header.HeaderSize + f * frameSize, frameSize);

                if (frameSpan[0] != 0xFF || frameSpan[1] != 0xFF)
                {
                    return new CriHcaDecodeResult
                    {
                        Success = false,
                        Header = header,
                        Diagnostic = $"CRI HCA frame {f} missing 0xFFFF sync word."
                    };
                }

                if (ComputeCrc16(frameSpan) != 0)
                {
                    return new CriHcaDecodeResult
                    {
                        Success = false,
                        Header = header,
                        Diagnostic = $"CRI HCA frame {f} CRC16 checksum mismatch."
                    };
                }

                if (!UnpackFrame(
                    frameSpan,
                    channelStates,
                    athCurve,
                    hfrGroupCount,
                    hcaVersion,
                    header.MinResolution,
                    header.MaxResolution,
                    out string? frameErr))
                {
                    return new CriHcaDecodeResult
                    {
                        Success = false,
                        Header = header,
                        Diagnostic = $"CRI HCA frame {f} decode error: {frameErr}"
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

                // Copy frame PCM16 samples directly into WAV output respecting EncoderDelay and targetSamples
                long frameStartSample = (long)f * SamplesPerFrame - header.EncoderDelay;
                int srcStart = frameStartSample < 0 ? (int)Math.Min(SamplesPerFrame, -frameStartSample) : 0;
                long destStart = Math.Max(0L, frameStartSample);
                long remaining = targetSamples - destStart;
                int copyLen = (int)Math.Min(SamplesPerFrame - srcStart, remaining);

                if (copyLen > 0)
                {
                    var wavSpan = wav.AsSpan();
                    int outBytePos = 44 + checked((int)(destStart * frameBytesPcm));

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

                            BinaryPrimitives.WriteInt16LittleEndian(wavSpan.Slice(outBytePos, 2), (short)pcm);
                            outBytePos += 2;
                        }
                    }

                    writtenSamples = Math.Max(writtenSamples, destStart + copyLen);
                }
            }

            if (writeSmpl)
            {
                WriteSmplChunk(wav.AsSpan(44 + pcmDataBytes, 68), header.SampleRate, header.LoopStartSample, header.LoopEndSample);
            }

            return new CriHcaDecodeResult
            {
                Success = true,
                WavBytes = wav,
                Header = header,
                DecodedSamplesPerChannel = writtenSamples,
                SmplChunkWritten = writeSmpl
            };
        }

        private static bool UnpackFrame(
            ReadOnlySpan<byte> frameSpan,
            ChannelState[] channels,
            byte[] athCurve,
            int hfrGroupCount,
            int version,
            int minResolution,
            int maxResolution,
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

            double[] sinTable = DctSinTables[MdctBits];
            double[] cosTable = DctCosTables[MdctBits];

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
                sinTable = DctSinTables[blockHalfSizeBits];
                cosTable = DctCosTables[blockHalfSizeBits];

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

            var shuffle = DctShuffleTable;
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

        private static ushort[] BuildCrc16Table(ushort polynomial)
        {
            var table = new ushort[256];
            for (int i = 0; i < 256; i++)
            {
                ushort cur = (ushort)(i << 8);
                for (int bit = 0; bit < 8; bit++)
                {
                    bool xorFlag = (cur & 0x8000) != 0;
                    cur <<= 1;
                    if (xorFlag) cur ^= polynomial;
                }
                table[i] = cur;
            }
            return table;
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

        private static void WriteWavHeader(byte[] wav, int sampleRate, int channels, int pcmDataBytes, int trailingBytes)
        {
            var span = wav.AsSpan();
            span[0] = (byte)'R';
            span[1] = (byte)'I';
            span[2] = (byte)'F';
            span[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)(36 + pcmDataBytes + trailingBytes));
            span[8] = (byte)'W';
            span[9] = (byte)'A';
            span[10] = (byte)'V';
            span[11] = (byte)'E';

            span[12] = (byte)'f';
            span[13] = (byte)'m';
            span[14] = (byte)'t';
            span[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), 1); // PCM
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 16);

            span[36] = (byte)'d';
            span[37] = (byte)'a';
            span[38] = (byte)'t';
            span[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), (uint)pcmDataBytes);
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
}
