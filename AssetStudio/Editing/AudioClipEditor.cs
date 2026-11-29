#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace AssetStudio.Editing;

/// <summary>
/// Replacement payload specification for Unity <see cref="AudioClip"/> editing.
/// Can wrap standard RIFF/WAVE PCM or IEEE-float audio into a valid FMOD FSB5 PCM16 container,
/// or accept a pre-encoded FSB5 container directly.
/// </summary>
public sealed class AudioClipReplacementSpec
{
    private const uint Fsb5Magic = 0x35425346u; // "FSB5" LE
    private const uint Fsb5CodecPcm8 = 1u;
    private const uint Fsb5CodecPcm16 = 2u;
    private const uint Fsb5CodecPcm24 = 3u;
    private const uint Fsb5CodecPcm32 = 4u;
    private const uint Fsb5CodecPcmFloat = 5u;
    private const uint Fsb5CodecGcadpcm = 6u;
    private const uint Fsb5CodecImaAdpcm = 7u;
    private const uint Fsb5CodecVag = 8u;
    private const uint Fsb5CodecHevag = 9u;
    private const uint Fsb5CodecXma = 10u;
    private const uint Fsb5CodecMpeg = 11u;
    private const uint Fsb5CodecAt9 = 13u;
    private const uint Fsb5CodecVorbis = 15u;
    private const uint Fsb5CodecFadpcm = 16u;

    private const uint Fsb5ChunkChannels = 1u;
    private const uint Fsb5ChunkFrequency = 2u;

    private static readonly int[] Fsb5StandardFrequencies =
    {
        4000, 8000, 11000, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 96000
    };

    private static readonly byte[] WaveSubFormatPcm =
    {
        0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
        0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
    };

    private static readonly byte[] WaveSubFormatIeeeFloat =
    {
        0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
        0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
    };

    public AudioClipReplacementSpec(
        int channels,
        int frequency,
        int bitsPerSample,
        float lengthSeconds,
        AudioCompressionFormat compressionFormat,
        byte[] payloadBytes,
        bool? writeToStreamedResource = null,
        string? resourceFileName = null)
    {
        if (channels < 1 || channels > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Audio channel count must be between 1 and 16.");
        }
        if (frequency < 1000 || frequency > 384000)
        {
            throw new ArgumentOutOfRangeException(nameof(frequency), "Audio sample rate must be between 1000 and 384000 Hz.");
        }
        if (bitsPerSample is not (8 or 16 or 24 or 32))
        {
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample), "Audio bits per sample must be 8, 16, 24, or 32.");
        }
        if (!float.IsFinite(lengthSeconds) || lengthSeconds <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(lengthSeconds), "Audio clip duration must be a finite positive number.");
        }
        if (payloadBytes == null || payloadBytes.Length == 0)
        {
            throw new ArgumentException("Replacement audio payload cannot be empty.", nameof(payloadBytes));
        }

        Channels = channels;
        Frequency = frequency;
        BitsPerSample = bitsPerSample;
        LengthSeconds = lengthSeconds;
        CompressionFormat = compressionFormat;
        PayloadBytes = payloadBytes;
        WriteToStreamedResource = writeToStreamedResource;
        ResourceFileName = resourceFileName;
    }

    public int Channels { get; }
    public int Frequency { get; }
    public int BitsPerSample { get; }
    public float LengthSeconds { get; }
    public AudioCompressionFormat CompressionFormat { get; }
    public byte[] PayloadBytes { get; }
    public bool? WriteToStreamedResource { get; }
    public string? ResourceFileName { get; }

    public static AudioClipReplacementSpec FromWavFile(
        string wavFilePath,
        bool? writeToStreamedResource = null,
        string? resourceFileName = null)
    {
        if (string.IsNullOrWhiteSpace(wavFilePath))
        {
            throw new ArgumentException("WAV file path is required.", nameof(wavFilePath));
        }

        byte[] wavBytes = AudioClipEditor.ReadBoundedFile(Path.GetFullPath(wavFilePath));
        return FromWavBytes(wavBytes, writeToStreamedResource, resourceFileName);
    }

    /// <summary>
    /// Parses a standard RIFF/WAVE payload (8-bit unsigned, 16/24/32-bit signed PCM, or 32-bit IEEE float),
    /// normalizes samples to little-endian signed 16-bit PCM, and wraps them in a valid FMOD FSB5 v1 PCM16 container.
    /// </summary>
    public static AudioClipReplacementSpec FromWavBytes(
        ReadOnlySpan<byte> wavBytes,
        bool? writeToStreamedResource = null,
        string? resourceFileName = null)
    {
        if (wavBytes.Length < 44
            || !wavBytes.Slice(0, 4).SequenceEqual("RIFF"u8)
            || !wavBytes.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("Input is not a valid RIFF/WAVE audio file.");
        }

        bool foundFmt = false;
        bool foundData = false;
        ushort audioFormat = 0;
        ushort channels = 0;
        uint sampleRate = 0;
        ushort bitsPerSample = 0;
        int dataOffset = 0;
        int dataLength = 0;

        int pos = 12;
        while (pos + 8 <= wavBytes.Length)
        {
            var chunkId = wavBytes.Slice(pos, 4);
            uint chunkSizeU32 = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(pos + 4, 4));
            pos += 8;

            if (chunkSizeU32 > (uint)(wavBytes.Length - pos))
            {
                throw new InvalidDataException("RIFF/WAVE chunk size exceeds input length.");
            }

            int chunkSize = checked((int)chunkSizeU32);
            if (chunkId.SequenceEqual("fmt "u8))
            {
                if (chunkSize < 16)
                {
                    throw new InvalidDataException("RIFF/WAVE fmt chunk is truncated.");
                }

                ushort rawFormat = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos + 2, 2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(pos + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos + 14, 2));

                if (rawFormat == 0xFFFE) // WAVE_FORMAT_EXTENSIBLE
                {
                    if (chunkSize < 40)
                    {
                        throw new InvalidDataException("WAVE_FORMAT_EXTENSIBLE fmt chunk is truncated.");
                    }
                    var subFormat = wavBytes.Slice(pos + 24, 16);
                    if (subFormat.SequenceEqual(WaveSubFormatPcm))
                    {
                        audioFormat = 1;
                    }
                    else if (subFormat.SequenceEqual(WaveSubFormatIeeeFloat))
                    {
                        audioFormat = 3;
                    }
                    else
                    {
                        throw new NotSupportedException("Unsupported WAVE_FORMAT_EXTENSIBLE sub-format; only PCM and IEEE float are supported.");
                    }
                }
                else
                {
                    audioFormat = rawFormat;
                }

                foundFmt = true;
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataOffset = pos;
                dataLength = chunkSize;
                foundData = true;
            }

            pos += chunkSize;
            if ((chunkSize & 1) != 0 && pos < wavBytes.Length)
            {
                pos++;
            }
        }

        if (!foundFmt || !foundData)
        {
            throw new InvalidDataException("RIFF/WAVE file is missing a required 'fmt ' or 'data' chunk.");
        }
        if (channels < 1 || channels > 16)
        {
            throw new NotSupportedException($"Unsupported WAV channel count {channels} (expected 1..16).");
        }
        if (sampleRate < 1000 || sampleRate > 384000)
        {
            throw new NotSupportedException($"Unsupported WAV sample rate {sampleRate} Hz.");
        }

        bool isPcm = audioFormat == 1 && bitsPerSample is (8 or 16 or 24 or 32);
        bool isFloat32 = audioFormat == 3 && bitsPerSample == 32;
        if (!isPcm && !isFloat32)
        {
            throw new NotSupportedException(
                $"Unsupported WAV format tag {audioFormat} with {bitsPerSample} bits per sample. Supported: PCM 8/16/24/32-bit and IEEE float 32-bit.");
        }

        int bytesPerInputSample = bitsPerSample / 8;
        int frameBytes = checked(channels * bytesPerInputSample);
        if (dataLength < frameBytes || dataLength % frameBytes != 0)
        {
            throw new InvalidDataException("WAV data chunk length is empty or not aligned to a whole sample frame.");
        }

        int sampleFrames = dataLength / frameBytes;
        if ((uint)sampleFrames > 0x3FFFFFFFu)
        {
            throw new NotSupportedException("WAV audio exceeds the FSB5 30-bit sample count limit.");
        }

        int totalSamples = checked(sampleFrames * channels);
        byte[] pcm16Bytes = new byte[checked(totalSamples * 2)];
        ReadOnlySpan<byte> rawSamples = wavBytes.Slice(dataOffset, dataLength);

        if (isPcm && bitsPerSample == 16)
        {
            rawSamples.CopyTo(pcm16Bytes);
        }
        else if (isPcm && bitsPerSample == 8)
        {
            for (int i = 0; i < totalSamples; i++)
            {
                short s = (short)((rawSamples[i] - 128) * 256);
                BinaryPrimitives.WriteInt16LittleEndian(pcm16Bytes.AsSpan(i * 2, 2), s);
            }
        }
        else if (isPcm && bitsPerSample == 24)
        {
            for (int i = 0; i < totalSamples; i++)
            {
                int src = i * 3;
                short s = (short)(rawSamples[src + 1] | (rawSamples[src + 2] << 8));
                BinaryPrimitives.WriteInt16LittleEndian(pcm16Bytes.AsSpan(i * 2, 2), s);
            }
        }
        else if (isPcm && bitsPerSample == 32)
        {
            for (int i = 0; i < totalSamples; i++)
            {
                int v = BinaryPrimitives.ReadInt32LittleEndian(rawSamples.Slice(i * 4, 4));
                short s = (short)(v >> 16);
                BinaryPrimitives.WriteInt16LittleEndian(pcm16Bytes.AsSpan(i * 2, 2), s);
            }
        }
        else // 32-bit IEEE float
        {
            for (int i = 0; i < totalSamples; i++)
            {
                float f = BinaryPrimitives.ReadSingleLittleEndian(rawSamples.Slice(i * 4, 4));
                short s;
                if (float.IsNaN(f))
                {
                    s = 0;
                }
                else
                {
                    float clamped = Math.Clamp(f, -1f, 1f);
                    float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                    s = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                }
                BinaryPrimitives.WriteInt16LittleEndian(pcm16Bytes.AsSpan(i * 2, 2), s);
            }
        }

        byte[] fsb5Bytes = BuildFsb5Pcm16Container(pcm16Bytes, channels, (int)sampleRate, (uint)sampleFrames);
        float lengthSeconds = (float)((double)sampleFrames / sampleRate);

        return new AudioClipReplacementSpec(
            channels: channels,
            frequency: (int)sampleRate,
            bitsPerSample: 16,
            lengthSeconds: lengthSeconds,
            compressionFormat: AudioCompressionFormat.PCM,
            payloadBytes: fsb5Bytes,
            writeToStreamedResource: writeToStreamedResource,
            resourceFileName: resourceFileName);
    }

    /// <summary>
    /// Parses an existing FMOD FSB5 container header and extracts channel count, sample rate,
    /// sample duration, bits per sample, and Unity <see cref="AudioCompressionFormat"/>.
    /// </summary>
    public static AudioClipReplacementSpec FromFsb5Bytes(
        ReadOnlySpan<byte> fsb5Bytes,
        bool? writeToStreamedResource = null,
        string? resourceFileName = null)
    {
        var parsed = ParseFsb5Header(fsb5Bytes, subsoundIndex: 0);
        float lengthSeconds = (float)((double)parsed.SampleCount / parsed.Frequency);

        return new AudioClipReplacementSpec(
            channels: parsed.Channels,
            frequency: parsed.Frequency,
            bitsPerSample: parsed.BitsPerSample,
            lengthSeconds: lengthSeconds,
            compressionFormat: parsed.CompressionFormat,
            payloadBytes: fsb5Bytes.ToArray(),
            writeToStreamedResource: writeToStreamedResource,
            resourceFileName: resourceFileName);
    }

    internal readonly record struct ParsedFsb5Info(
        uint Version,
        uint NumSamples,
        uint Codec,
        AudioCompressionFormat CompressionFormat,
        int BitsPerSample,
        int Channels,
        int Frequency,
        uint SampleCount,
        int SampleDataOffset,
        int SampleDataSize);

    internal static ParsedFsb5Info ParseFsb5Header(ReadOnlySpan<byte> fsb5Bytes, int subsoundIndex)
    {
        if (fsb5Bytes.Length < 60 || BinaryPrimitives.ReadUInt32LittleEndian(fsb5Bytes.Slice(0, 4)) != Fsb5Magic)
        {
            throw new InvalidDataException("Input is not a valid FSB5 audio container.");
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(fsb5Bytes.Slice(4, 4));
        if (version > 1)
        {
            throw new NotSupportedException($"Unsupported FSB5 version {version}.");
        }

        uint headerSize = version == 0 ? 64u : 60u;
        if (fsb5Bytes.Length < headerSize)
        {
            throw new InvalidDataException("FSB5 header is truncated.");
        }

        uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(fsb5Bytes.Slice(8, 4));
        uint sizeOfSampleHeaders = BinaryPrimitives.ReadUInt32LittleEndian(fsb5Bytes.Slice(12, 4));
        uint sizeOfNameTable = BinaryPrimitives.ReadUInt32LittleEndian(fsb5Bytes.Slice(16, 4));
        uint sizeOfData = BinaryPrimitives.ReadUInt32LittleEndian(fsb5Bytes.Slice(20, 4));
        uint codec = BinaryPrimitives.ReadUInt32LittleEndian(fsb5Bytes.Slice(24, 4));

        long sampleHeadersEnd = (long)headerSize + sizeOfSampleHeaders;
        long audioDataStart = sampleHeadersEnd + sizeOfNameTable;
        if (numSamples == 0
            || subsoundIndex < 0
            || subsoundIndex >= numSamples
            || (long)numSamples * 8 > sizeOfSampleHeaders
            || sampleHeadersEnd > fsb5Bytes.Length
            || audioDataStart > fsb5Bytes.Length)
        {
            throw new InvalidDataException("FSB5 container header bounds or subsound index are invalid.");
        }

        (AudioCompressionFormat compressionFormat, int bitsPerSample) = codec switch
        {
            Fsb5CodecPcm8 => (AudioCompressionFormat.PCM, 8),
            Fsb5CodecPcm16 => (AudioCompressionFormat.PCM, 16),
            Fsb5CodecPcm24 => (AudioCompressionFormat.PCM, 24),
            Fsb5CodecPcm32 => (AudioCompressionFormat.PCM, 32),
            Fsb5CodecPcmFloat => (AudioCompressionFormat.PCM, 32),
            Fsb5CodecGcadpcm => (AudioCompressionFormat.GCADPCM, 16),
            Fsb5CodecImaAdpcm or Fsb5CodecFadpcm => (AudioCompressionFormat.ADPCM, 16),
            Fsb5CodecVag => (AudioCompressionFormat.PSMVAG, 16),
            Fsb5CodecHevag => (AudioCompressionFormat.HEVAG, 16),
            Fsb5CodecXma => (AudioCompressionFormat.XMA, 16),
            Fsb5CodecMpeg => (AudioCompressionFormat.MP3, 16),
            Fsb5CodecAt9 => (AudioCompressionFormat.ATRAC9, 16),
            Fsb5CodecVorbis => (AudioCompressionFormat.Vorbis, 16),
            _ => throw new NotSupportedException($"Unsupported FSB5 audio codec id {codec}.")
        };

        int cursor = checked((int)headerSize);
        int sampleHeadersEndInt = checked((int)sampleHeadersEnd);
        var entries = new (int Channels, int Frequency, uint SampleCount, uint DataOffset)[numSamples];

        for (int i = 0; i < numSamples; i++)
        {
            if (cursor + 8 > sampleHeadersEndInt)
            {
                throw new InvalidDataException("FSB5 sample header table is truncated.");
            }

            ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(fsb5Bytes.Slice(cursor, 8));
            cursor += 8;

            bool hasAnyChunks = (raw & 1UL) != 0;
            uint freqId = (uint)((raw >> 1) & 0xFu);
            int chBits = (int)((raw >> 5) & 0x3u);
            uint dataOffset = checked((uint)(((raw >> 7) & 0x7FFFFFFUL) * 32UL));
            uint sampleCount = (uint)((raw >> 34) & 0x3FFFFFFFUL);

            int channels = chBits switch
            {
                0 => 1,
                1 => 2,
                2 => 6,
                3 => 8,
                _ => 1
            };

            int frequency = freqId < (uint)Fsb5StandardFrequencies.Length
                ? Fsb5StandardFrequencies[freqId]
                : (int)freqId;

            if (hasAnyChunks)
            {
                bool moreChunks = true;
                while (moreChunks)
                {
                    if (cursor + 4 > sampleHeadersEndInt)
                    {
                        throw new InvalidDataException("FSB5 sample metadata chunk header is truncated.");
                    }

                    uint rawChunk = BinaryPrimitives.ReadUInt32LittleEndian(fsb5Bytes.Slice(cursor, 4));
                    cursor += 4;

                    moreChunks = (rawChunk & 1u) != 0;
                    uint chunkSize = (rawChunk >> 1) & 0xFFFFFFu;
                    uint chunkType = (rawChunk >> 25) & 0x7Fu;
                    if (chunkSize > (uint)(sampleHeadersEndInt - cursor))
                    {
                        throw new InvalidDataException("FSB5 sample metadata chunk exceeds sample header table.");
                    }

                    var chunkData = fsb5Bytes.Slice(cursor, checked((int)chunkSize));
                    cursor += checked((int)chunkSize);

                    if (chunkType == Fsb5ChunkChannels && chunkData.Length >= 1)
                    {
                        channels = chunkData[0];
                    }
                    else if (chunkType == Fsb5ChunkFrequency && chunkData.Length >= 4)
                    {
                        frequency = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(chunkData.Slice(0, 4)));
                    }
                }
            }

            entries[i] = (channels, frequency, sampleCount, dataOffset);
        }

        var selected = entries[subsoundIndex];
        if (selected.Channels < 1 || selected.Channels > 16 || selected.Frequency <= 0 || selected.SampleCount == 0)
        {
            throw new InvalidDataException("FSB5 subsound metadata contains invalid channel count, frequency, or sample count.");
        }

        long sampleOffset64 = audioDataStart + selected.DataOffset;
        long nextOffset = subsoundIndex + 1 < entries.Length
            ? entries[subsoundIndex + 1].DataOffset
            : sizeOfData;
        long sampleSize64 = nextOffset - selected.DataOffset;

        if (sampleSize64 <= 0 || sampleOffset64 > fsb5Bytes.Length - sampleSize64)
        {
            throw new InvalidDataException("FSB5 sample data range falls outside the container buffer.");
        }

        if (codec == Fsb5CodecPcm16)
        {
            long requiredPcmBytes = (long)selected.SampleCount * selected.Channels * 2L;
            if (sampleSize64 < requiredPcmBytes)
            {
                throw new InvalidDataException($"FSB5 PCM16 payload has {sampleSize64} bytes, fewer than required {requiredPcmBytes} bytes.");
            }
        }

        return new ParsedFsb5Info(
            Version: version,
            NumSamples: numSamples,
            Codec: codec,
            CompressionFormat: compressionFormat,
            BitsPerSample: bitsPerSample,
            Channels: selected.Channels,
            Frequency: selected.Frequency,
            SampleCount: selected.SampleCount,
            SampleDataOffset: checked((int)sampleOffset64),
            SampleDataSize: checked((int)sampleSize64));
    }

    private static byte[] BuildFsb5Pcm16Container(byte[] pcm16Bytes, int channels, int frequency, uint sampleFrames)
    {
        const int headerSize = 60; // FSB5 v1

        int freqIdx = Array.IndexOf(Fsb5StandardFrequencies, frequency);
        bool needFreqChunk = freqIdx < 0;
        uint freqId = needFreqChunk ? 0u : (uint)freqIdx;

        int chBits = channels switch
        {
            1 => 0,
            2 => 1,
            6 => 2,
            8 => 3,
            _ => -1
        };
        bool needChannelsChunk = chBits < 0;
        uint chBitsEncoded = needChannelsChunk ? 0u : (uint)chBits;

        var chunks = new List<(uint Type, byte[] Payload)>(2);
        if (needChannelsChunk)
        {
            chunks.Add((Fsb5ChunkChannels, new[] { checked((byte)channels) }));
        }
        if (needFreqChunk)
        {
            byte[] freqBuf = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(freqBuf, checked((uint)frequency));
            chunks.Add((Fsb5ChunkFrequency, freqBuf));
        }

        bool hasChunks = chunks.Count > 0;
        int rawSampleHeaderBytes = 8;
        for (int i = 0; i < chunks.Count; i++)
        {
            rawSampleHeaderBytes += 4 + chunks[i].Payload.Length;
        }

        // Align sample data start (headerSize + sizeOfSampleHeaders) to 32 bytes, matching Unity's FSB5 layout.
        int dataStart = Align32(headerSize + rawSampleHeaderBytes);
        int sizeOfSampleHeaders = dataStart - headerSize;
        int sizeOfData = Align32(pcm16Bytes.Length);

        byte[] container = new byte[checked(dataStart + sizeOfData)];

        // FSB5 v1 header (60 bytes)
        "FSB5"u8.CopyTo(container.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(4, 4), 1u); // version 1
        BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(8, 4), 1u); // numSamples = 1
        BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(12, 4), checked((uint)sizeOfSampleHeaders));
        BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(16, 4), 0u); // sizeOfNameTable
        BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(20, 4), checked((uint)sizeOfData));
        BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(24, 4), Fsb5CodecPcm16);
        // bytes 28..35 remain 0 (zero + flags)

        // Sample metadata (8 bytes)
        ulong sampleMeta = (hasChunks ? 1UL : 0UL)
            | ((ulong)(freqId & 0xFu) << 1)
            | ((ulong)(chBitsEncoded & 0x3u) << 5)
            | ((ulong)(sampleFrames & 0x3FFFFFFFu) << 34);
        BinaryPrimitives.WriteUInt64LittleEndian(container.AsSpan(headerSize, 8), sampleMeta);

        int chunkCursor = headerSize + 8;
        for (int i = 0; i < chunks.Count; i++)
        {
            bool moreChunks = i + 1 < chunks.Count;
            uint chunkHeader = (moreChunks ? 1u : 0u)
                | (((uint)chunks[i].Payload.Length & 0xFFFFFFu) << 1)
                | ((chunks[i].Type & 0x7Fu) << 25);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(chunkCursor, 4), chunkHeader);
            chunkCursor += 4;
            chunks[i].Payload.CopyTo(container.AsSpan(chunkCursor));
            chunkCursor += chunks[i].Payload.Length;
        }

        // PCM16 audio data (zero-padded to 32-byte boundary)
        pcm16Bytes.CopyTo(container.AsSpan(dataStart));

        // Deterministic 16-byte content hash + 8-byte compatibility hash in FSB5 v1 header [36..59]
        byte[] dataHash = MD5.HashData(pcm16Bytes);
        dataHash.CopyTo(container.AsSpan(36, 16));
        byte[] headerHash = SHA256.HashData(container.AsSpan(headerSize, sizeOfSampleHeaders));
        headerHash.AsSpan(0, 8).CopyTo(container.AsSpan(52, 8));

        return container;
    }

    private static int Align32(int value) => checked(value + 31) & ~31;
}

public sealed record AudioClipEditResult(
    string OutputFilePath,
    string? SidecarResourcePath,
    long PathId,
    int Channels,
    int Frequency,
    int BitsPerSample,
    float LengthSeconds,
    AudioCompressionFormat CompressionFormat,
    bool IsStreamed,
    UnityFsRepackResult? BundleRepackResult = null);

/// <summary>
/// Creates verified edited copies of Unity SerializedFiles (formats 22/23) and UnityFS bundles
/// with replaced <see cref="AudioClip"/> payloads, supporting both streamed <c>.resource</c> sidecars
/// (appending 16-byte-aligned payloads so sibling clips remain untouched) and inline audio payloads.
/// </summary>
public static class AudioClipEditor
{
    public static AudioClipEditResult WriteStandaloneEditedCopy(
        string sourcePath,
        long pathId,
        AudioClipReplacementSpec replacement,
        string outputPath)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);

        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }

        byte[] original = ReadBoundedFile(sourcePath);
        string sourceDir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        string outputDir = Path.GetDirectoryName(outputPath) ?? string.Empty;
        string defaultResName = DeriveDefaultStandaloneResourceName(outputPath);

        byte[] edited = PatchSerializedFileBytes(
            original,
            pathId,
            replacement,
            bundleEntryName: null,
            resolveExistingResourceBytes: resName =>
            {
                string fileOnly = Path.GetFileName(resName);
                string candidate = Path.Combine(sourceDir, fileOnly);
                return File.Exists(candidate) ? ReadBoundedFile(candidate) : null;
            },
            defaultResourceFileName: defaultResName,
            out bool isStreamed,
            out string? resourceFileName,
            out byte[]? updatedResourceBytes);

        string? sidecarOutputPath = null;
        if (isStreamed && !string.IsNullOrEmpty(resourceFileName) && updatedResourceBytes != null)
        {
            sidecarOutputPath = Path.Combine(outputDir, Path.GetFileName(resourceFileName));
            if (File.Exists(sidecarOutputPath))
            {
                throw new IOException($"Sidecar .resource output already exists: '{sidecarOutputPath}'.");
            }
            TextAssetEditor.WriteNewFile(sidecarOutputPath, updatedResourceBytes);
        }

        try
        {
            TextAssetEditor.WriteNewFile(outputPath, edited);
            VerifyAudioClipOnDisk(outputPath, pathId, replacement, expectStreamed: isStreamed);
        }
        catch
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            if (sidecarOutputPath != null)
            {
                try { if (File.Exists(sidecarOutputPath)) File.Delete(sidecarOutputPath); } catch { }
            }
            throw;
        }

        return new AudioClipEditResult(
            OutputFilePath: outputPath,
            SidecarResourcePath: sidecarOutputPath,
            PathId: pathId,
            Channels: replacement.Channels,
            Frequency: replacement.Frequency,
            BitsPerSample: replacement.BitsPerSample,
            LengthSeconds: replacement.LengthSeconds,
            CompressionFormat: replacement.CompressionFormat,
            IsStreamed: isStreamed);
    }

    public static AudioClipEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        AudioClipReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }

        bool isStreamed = false;
        string? resourceEntryName = null;

        var repack = UnityFsBundleRepacker.RepackBundle(
            sourceBundlePath,
            outputBundlePath,
            (bundle, payload) =>
            {
                var target = bundle.DirectoryNodes.SingleOrDefault(n => n.path == serializedEntryName)
                    ?? throw new InvalidDataException($"No UnityFS entry named '{serializedEntryName}'.");
                if ((target.flags & 4) == 0)
                {
                    throw new InvalidDataException("The selected entry is not marked as serialized.");
                }

                byte[] serializedBytes = payload.Slice(checked((int)target.offset), checked((int)target.size)).ToArray();
                var resourceEntries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var node in bundle.DirectoryNodes)
                {
                    if ((node.flags & 4) == 0)
                    {
                        byte[] entryBytes = payload.Slice(checked((int)node.offset), checked((int)node.size)).ToArray();
                        resourceEntries[node.path] = entryBytes;
                        resourceEntries[Path.GetFileName(node.path)] = entryBytes;
                    }
                }

                byte[] editedSerialized = PatchSerializedFileBytes(
                    serializedBytes,
                    pathId,
                    replacement,
                    bundleEntryName: serializedEntryName,
                    resolveExistingResourceBytes: resName =>
                        resourceEntries.TryGetValue(resName, out var exact)
                            ? exact
                            : (resourceEntries.TryGetValue(Path.GetFileName(resName), out var byFile) ? byFile : null),
                    defaultResourceFileName: serializedEntryName + ".resource",
                    out bool wroteStreamed,
                    out string? resolvedResourceName,
                    out byte[]? updatedResourceBytes);

                isStreamed = wroteStreamed;
                resourceEntryName = resolvedResourceName;

                var mutations = new List<UnityFsEntryMutation>(2)
                {
                    new(serializedEntryName, editedSerialized)
                };

                if (wroteStreamed && !string.IsNullOrEmpty(resolvedResourceName) && updatedResourceBytes != null)
                {
                    string fileOnly = Path.GetFileName(resolvedResourceName);
                    var existingRes = bundle.DirectoryNodes.FirstOrDefault(n =>
                        string.Equals(n.path, resolvedResourceName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Path.GetFileName(n.path), fileOnly, StringComparison.OrdinalIgnoreCase));
                    string entryPath = existingRes?.path ?? fileOnly;
                    mutations.Add(new UnityFsEntryMutation(entryPath, updatedResourceBytes, FlagsIfAdded: 0u));
                }

                return mutations;
            },
            compression);

        try
        {
            VerifyAudioClipOnDisk(outputBundlePath, pathId, replacement, expectStreamed: isStreamed);
        }
        catch
        {
            try { if (File.Exists(outputBundlePath)) File.Delete(outputBundlePath); } catch { }
            throw;
        }

        return new AudioClipEditResult(
            OutputFilePath: outputBundlePath,
            SidecarResourcePath: isStreamed ? resourceEntryName : null,
            PathId: pathId,
            Channels: replacement.Channels,
            Frequency: replacement.Frequency,
            BitsPerSample: replacement.BitsPerSample,
            LengthSeconds: replacement.LengthSeconds,
            CompressionFormat: replacement.CompressionFormat,
            IsStreamed: isStreamed,
            BundleRepackResult: repack);
    }

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        AudioClipReplacementSpec replacement,
        string? bundleEntryName,
        Func<string, byte[]?> resolveExistingResourceBytes,
        string defaultResourceFileName,
        out bool wroteStreamed,
        out string? resourceEntryFileName,
        out byte[]? updatedResourceBytes)
    {
        bool localStreamed = false;
        string? localResourceName = null;
        byte[]? localResourceBytes = null;

        byte[] edited = SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            ClassIDType.AudioClip,
            ctx =>
            {
                if (ctx.SerializedFile.version[0] < 5)
                {
                    throw new NotSupportedException("AudioClip editing requires Unity 5.0 or newer.");
                }

                byte[] objBytes = ctx.FileBytes.AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize)).ToArray();
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                AudioClip currentClip;
                using (var objMs = new MemoryStream(ctx.FileBytes, writable: false))
                using (var objFr = FileReader.OpenPlain("inspect.assets", objMs))
                {
                    objFr.Endian = EndianType.LittleEndian;
                    var objReader = new ObjectReader(objFr, ctx.SerializedFile, ctx.TargetInfo);
                    currentClip = new AudioClip(objReader);
                }

                bool existingStreamed = !string.IsNullOrEmpty(currentClip.m_Source);
                bool useStreamed = replacement.WriteToStreamedResource ?? existingStreamed;
                localStreamed = useStreamed;

                string streamSource;
                ulong streamOffset;
                ulong streamSize;

                if (useStreamed)
                {
                    string existingSourcePath = currentClip.m_Source ?? string.Empty;
                    string targetResFileName = !string.IsNullOrWhiteSpace(replacement.ResourceFileName)
                        ? Path.GetFileName(replacement.ResourceFileName!)
                        : (!string.IsNullOrWhiteSpace(existingSourcePath)
                            ? Path.GetFileName(existingSourcePath)
                            : Path.GetFileName(defaultResourceFileName));

                    localResourceName = targetResFileName;

                    byte[]? existingResBytes = resolveExistingResourceBytes(targetResFileName);
                    long appendOffset = existingResBytes != null
                        ? SerializedFileObjectPatcher.Align64(existingResBytes.LongLength, 16)
                        : 0L;

                    long newResLength = checked(appendOffset + replacement.PayloadBytes.LongLength);
                    if (newResLength > SerializedFileObjectPatcher.DefaultSizeLimit)
                    {
                        throw new NotSupportedException("Updated .resource sidecar exceeds 128 MiB limit.");
                    }

                    var newResBytes = new byte[checked((int)newResLength)];
                    if (existingResBytes != null)
                    {
                        existingResBytes.CopyTo(newResBytes, 0);
                    }
                    replacement.PayloadBytes.CopyTo(newResBytes, checked((int)appendOffset));

                    localResourceBytes = newResBytes;
                    streamOffset = checked((ulong)appendOffset);
                    streamSize = checked((ulong)replacement.PayloadBytes.LongLength);

                    if (!string.IsNullOrWhiteSpace(bundleEntryName))
                    {
                        streamSource = !string.IsNullOrWhiteSpace(existingSourcePath)
                            && existingSourcePath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(Path.GetFileName(existingSourcePath), targetResFileName, StringComparison.OrdinalIgnoreCase)
                                ? existingSourcePath
                                : $"archive:/{bundleEntryName}/{targetResFileName}";
                    }
                    else
                    {
                        streamSource = targetResFileName;
                    }
                }
                else
                {
                    streamSource = string.Empty;
                    streamOffset = 0UL;
                    streamSize = checked((ulong)replacement.PayloadBytes.LongLength);
                }

                return hasTypeTree
                    ? RewriteAudioClipByTypeTree(ctx, typeTree!, currentClip, objBytes, replacement, useStreamed, streamSource, streamOffset, streamSize)
                    : RewriteAudioClipBinary(currentClip, objBytes, replacement, useStreamed, streamSource, streamOffset, streamSize);
            });

        wroteStreamed = localStreamed;
        resourceEntryFileName = localResourceName;
        updatedResourceBytes = localResourceBytes;
        return edited;
    }

    private static byte[] RewriteAudioClipByTypeTree(
        SerializedObjectContext ctx,
        TypeTree typeTree,
        AudioClip currentClip,
        byte[] originalObjectBytes,
        AudioClipReplacementSpec replacement,
        bool useStreamed,
        string streamSource,
        ulong streamOffset,
        ulong streamSize)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);

        using var inMs = new MemoryStream(ctx.FileBytes, writable: false);
        using var inFr = FileReader.OpenPlain("audio.assets", inMs);
        inFr.Endian = EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, ctx.SerializedFile, ctx.TargetInfo);
        reader.Reset();

        int extraCapacity = useStreamed ? 128 : replacement.PayloadBytes.Length + 128;
        using var outMs = new MemoryStream(originalObjectBytes.Length + extraCapacity);
        long objStart = ctx.TargetInfo.byteStart;

        for (int i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            long fieldStart = reader.Position;

            switch (node.m_Name)
            {
                case "m_Channels":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, replacement.Channels);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_Frequency":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, replacement.Frequency);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_BitsPerSample":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, replacement.BitsPerSample);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_Length":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteSingleLE(outMs, replacement.LengthSeconds);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_Resource":
                    WriteStreamedResourceFromTypeTree(nodes, nextSibling, reader, ref i, outMs, streamSource, streamOffset, streamSize);
                    break;
                case "m_CompressionFormat":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, (int)replacement.CompressionFormat);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    long fieldEnd = reader.Position;
                    outMs.Write(ctx.FileBytes, checked((int)fieldStart), checked((int)(fieldEnd - fieldStart)));
                    break;
            }
        }

        long consumed = reader.Position - objStart;
        long remaining = ctx.TargetInfo.byteSize - consumed;
        ValidateAudioClipTailBytes(currentClip, remaining, consumed, ctx.TargetInfo.byteSize);

        if (!useStreamed)
        {
            outMs.Write(replacement.PayloadBytes);
        }

        return outMs.ToArray();
    }

    private static void WriteStreamedResourceFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        string source,
        ulong offset,
        ulong size)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];
        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "m_Source":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    WriteAlignedStringLE(outMs, source);
                    break;
                case "m_Offset":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    if (child.m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long")
                    {
                        WriteUInt64LE(outMs, offset);
                    }
                    else
                    {
                        WriteUInt32LE(outMs, checked((uint)offset));
                    }
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "m_Size":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    if (child.m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long")
                    {
                        WriteUInt64LE(outMs, size);
                    }
                    else
                    {
                        WriteUInt32LE(outMs, checked((uint)size));
                    }
                    AlignOutputIfNeeded(outMs, child);
                    break;
                default:
                    {
                        long startPos = reader.Position;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        int len = checked((int)(reader.Position - startPos));
                        reader.Position = startPos;
                        outMs.Write(reader.ReadBytes(len));
                        break;
                    }
            }
        }
        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            AlignStream4(outMs);
        }
        nodeIndex = end - 1;
    }

    private static byte[] RewriteAudioClipBinary(
        AudioClip currentClip,
        byte[] objBytes,
        AudioClipReplacementSpec replacement,
        bool useStreamed,
        string streamSource,
        ulong streamOffset,
        ulong streamSize)
    {
        using var inMs = new MemoryStream(objBytes, writable: false);
        using var br = new BinaryReader(inMs, Encoding.UTF8, leaveOpen: true);
        int extraCapacity = useStreamed ? 128 : replacement.PayloadBytes.Length + 128;
        using var outMs = new MemoryStream(objBytes.Length + extraCapacity);

        // 1) m_Name (aligned string) - preserve verbatim
        int nameLen = br.ReadInt32();
        if (nameLen < 0 || nameLen > objBytes.Length - inMs.Position)
        {
            throw new InvalidDataException("Invalid AudioClip m_Name length.");
        }
        byte[] nameBytes = br.ReadBytes(nameLen);
        AlignReader4(inMs);
        WriteInt32LE(outMs, nameLen);
        outMs.Write(nameBytes);
        AlignStream4(outMs);

        // 2) m_LoadType - preserve verbatim
        WriteInt32LE(outMs, br.ReadInt32());

        // 3) m_Channels, m_Frequency, m_BitsPerSample, m_Length - replace
        _ = br.ReadInt32();
        _ = br.ReadInt32();
        _ = br.ReadInt32();
        _ = br.ReadSingle();
        WriteInt32LE(outMs, replacement.Channels);
        WriteInt32LE(outMs, replacement.Frequency);
        WriteInt32LE(outMs, replacement.BitsPerSample);
        WriteSingleLE(outMs, replacement.LengthSeconds);

        // 4) m_IsTrackerFormat + optional m_Ambisonic (Unity 2017.1+) + pad to 4-byte boundary (always 4 bytes total)
        outMs.Write(br.ReadBytes(4));

        // 5) m_SubsoundIndex - preserve verbatim
        WriteInt32LE(outMs, br.ReadInt32());

        // 6) m_PreloadAudioData + m_LoadInBackground + m_Legacy3D + 1-byte pad (4 bytes total)
        outMs.Write(br.ReadBytes(4));

        // 7) StreamedResource m_Resource (m_Source, m_Offset, m_Size) - replace
        int oldSourceLen = br.ReadInt32();
        if (oldSourceLen < 0 || oldSourceLen > objBytes.Length - inMs.Position)
        {
            throw new InvalidDataException("Invalid AudioClip m_Resource.m_Source length.");
        }
        inMs.Position += oldSourceLen;
        AlignReader4(inMs);
        _ = br.ReadUInt64(); // old m_Offset
        _ = br.ReadUInt64(); // old m_Size

        WriteAlignedStringLE(outMs, streamSource);
        WriteUInt64LE(outMs, streamOffset);
        WriteUInt64LE(outMs, streamSize);

        // 8) m_CompressionFormat - replace
        _ = br.ReadInt32();
        WriteInt32LE(outMs, (int)replacement.CompressionFormat);

        long remaining = objBytes.Length - inMs.Position;
        ValidateAudioClipTailBytes(currentClip, remaining, inMs.Position, objBytes.Length);

        if (!useStreamed)
        {
            outMs.Write(replacement.PayloadBytes);
        }

        return outMs.ToArray();
    }

    private static void ValidateAudioClipTailBytes(AudioClip currentClip, long remaining, long consumed, long totalSize)
    {
        if (remaining == 0)
        {
            return;
        }

        bool wasInline = string.IsNullOrEmpty(currentClip.m_Source) && currentClip.m_Size > 0;
        if (wasInline)
        {
            long expectedExact = currentClip.m_Size;
            long expectedAligned = SerializedFileObjectPatcher.Align64(expectedExact, 4);
            if (remaining == expectedExact || remaining == expectedAligned)
            {
                return;
            }
        }

        throw new InvalidDataException($"AudioClip serializer consumed {consumed} of {totalSize} bytes (unexpected {remaining} trailing bytes).");
    }

    private static void VerifyAudioClipOnDisk(string path, long pathId, AudioClipReplacementSpec expected, bool expectStreamed)
    {
        using var am = new AssetsManager();
        am.LoadFiles(path);

        SerializedFile? ownerFile = null;
        AudioClip? clip = null;
        foreach (var sf in am.assetsFileList)
        {
            var found = sf.Objects.OfType<AudioClip>().SingleOrDefault(a => a.m_PathID == pathId);
            if (found != null)
            {
                ownerFile = sf;
                clip = found;
                break;
            }
        }

        if (clip == null || ownerFile == null)
        {
            throw new InvalidDataException($"Edited AudioClip PathID {pathId} not found during read-back verification.");
        }

        if (clip.m_Channels != expected.Channels
            || clip.m_Frequency != expected.Frequency
            || clip.m_BitsPerSample != expected.BitsPerSample
            || MathF.Abs(clip.m_Length - expected.LengthSeconds) > 1e-4f
            || clip.m_CompressionFormat != expected.CompressionFormat)
        {
            throw new InvalidDataException("Edited AudioClip metadata failed read-back verification.");
        }

        bool actualStreamed = !string.IsNullOrEmpty(clip.m_Source);
        if (actualStreamed != expectStreamed)
        {
            throw new InvalidDataException($"Edited AudioClip streaming state mismatch (expected streamed={expectStreamed}, actual={actualStreamed}).");
        }

        byte[] readBack = clip.m_AudioData.GetData();
        if (!readBack.AsSpan().SequenceEqual(expected.PayloadBytes))
        {
            throw new InvalidDataException("Edited AudioClip payload bytes failed read-back verification.");
        }

        if (readBack.AsSpan().StartsWith("FSB5"u8))
        {
            var parsed = AudioClipReplacementSpec.ParseFsb5Header(readBack, clip.m_SubsoundIndex);
            if (parsed.Channels != expected.Channels
                || parsed.Frequency != expected.Frequency
                || parsed.CompressionFormat != expected.CompressionFormat)
            {
                throw new InvalidDataException("Edited AudioClip FSB5 header failed read-back metadata verification.");
            }
        }

        // Verify TypeTree exact byte consumption when TypeTree is present and payload is streamed.
        if (expectStreamed
            && ownerFile.ObjectInfoDic.TryGetValue(pathId, out var info)
            && info.serializedType?.m_Type is { m_Nodes.Count: > 0 } typeTree)
        {
            var reader = new ObjectReader(ownerFile.reader, ownerFile, info);
            reader.Reset();
            TypeTreeHelper.ReadType(typeTree, reader);
            if (reader.Position - info.byteStart != info.byteSize)
            {
                throw new InvalidDataException(
                    $"Edited AudioClip TypeTree consumed {reader.Position - info.byteStart} of {info.byteSize} bytes.");
            }
        }
    }

    private static string DeriveDefaultStandaloneResourceName(string outputPath)
    {
        string fileName = Path.GetFileName(outputPath);
        if (fileName.EndsWith(".assets", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFileNameWithoutExtension(fileName) + ".resource";
        }
        return fileName + ".resource";
    }

    internal static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB editing limit.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static void AlignReader4(MemoryStream ms)
    {
        long mod = ms.Position & 3;
        if (mod != 0)
        {
            ms.Position += 4 - mod;
        }
    }

    private static void AlignStream4(MemoryStream ms)
    {
        while ((ms.Position & 3) != 0)
        {
            ms.WriteByte(0);
        }
    }

    private static void AlignOutputIfNeeded(MemoryStream outMs, TypeTreeNode node)
    {
        if ((node.m_MetaFlag & 0x4000) != 0)
        {
            AlignStream4(outMs);
        }
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt32LE(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt64LE(Stream s, ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteSingleLE(Stream s, float value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteAlignedStringLE(MemoryStream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        WriteInt32LE(s, bytes.Length);
        if (bytes.Length > 0)
        {
            s.Write(bytes);
        }
        AlignStream4(s);
    }
}
