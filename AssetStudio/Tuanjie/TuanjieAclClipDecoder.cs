#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace AssetStudio
{
    public sealed class TuanjieAclClipData
    {
        public uint FrameCount { get; init; }
        public uint BoneCount { get; init; }
        public float SampleRate { get; init; }
        public uint CurveCount { get; init; }
        public float BeginTime { get; init; }
        public byte[] Tracks { get; init; } = Array.Empty<byte>();
        public uint[] DecoderMap { get; init; } = Array.Empty<uint>();
        public bool UseFastSampleMode { get; init; }
        public StreamingInfo? StreamingInfo { get; set; }

        public bool HasPayload => Tracks.Length > 0 || (StreamingInfo != null && StreamingInfo.size > 0 && !string.IsNullOrEmpty(StreamingInfo.path));
    }

    public readonly record struct AclTransformSample(
        Quaternion Rotation,
        Vector3 Translation,
        Vector3 Scale);

    public sealed class TuanjieAclDecodedClip
    {
        public string FormatLabel { get; init; } = string.Empty;
        public ushort AlgorithmVersion { get; init; }
        public byte TrackType { get; init; }
        public int FrameCount { get; init; }
        public float SampleRate { get; init; }
        public float BeginTime { get; init; }
        public int TrackCount { get; init; }
        public int CurveCount { get; init; }
        public bool HasScale { get; init; }

        /// <summary>
        /// Frame-major dense float samples (<c>FrameCount * CurveCount</c>) matching Unity's <see cref="DenseClip.m_SampleArray"/>.
        /// </summary>
        public float[] SampledFloatValues { get; init; } = Array.Empty<float>();

        /// <summary>
        /// Per-frame, per-track decoded QVV transform samples when <see cref="TrackType"/> is QVVF (12).
        /// Indexed as <c>[frame][track]</c>.
        /// </summary>
        public AclTransformSample[][]? TransformFrames { get; init; }

        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Pure-managed decoder for Tuanjie / ACL (Animation Compression Library v2.x) <c>compressed_tracks</c>
    /// payloads embedded in <c>AnimationClip.m_MuscleClip.m_Clip.m_ACLClip</c> (or streamed via <c>m_StreamingInfo</c>).
    /// Supports QVVF transform clips (QuatFull128, QuatDropWFull96, QuatDropWVariable, Vector3Full96, Vector3Variable,
    /// constant/default bitsets) and scalar float1f..vector4f clips, remapping decoded channels into a standard
    /// Unity <see cref="DenseClip"/> via <c>m_ACLDecoderMap</c>.
    /// </summary>
    public static class TuanjieAclClipDecoder
    {
        public const uint AclCompressedTracksTag = 0x3AC02301u;
        public const uint TuanjieAclTracksTagV1 = 0xAC100001u;
        public const uint TuanjieAclTracksTagV2 = 0xAC100002u;

        public const byte TrackTypeFloat1f = 0;
        public const byte TrackTypeFloat2f = 1;
        public const byte TrackTypeFloat3f = 2;
        public const byte TrackTypeFloat4f = 3;
        public const byte TrackTypeVector4f = 4;
        public const byte TrackTypeQvvf = 12;

        public const byte RotationFormatQuatFull128 = 0;
        public const byte RotationFormatQuatDropWFull96 = 1;
        public const byte RotationFormatQuatDropWVariable = 2;

        public const byte VectorFormatFull96 = 0;
        public const byte VectorFormatVariable = 1;

        public const int MaxCurveCount = 262_144;
        public const long MaxDecodedFloatSamples = 64L * 1024L * 1024L;

        public static bool IsSupportedAclHeader(ReadOnlySpan<byte> data)
        {
            if (data.Length < 32)
            {
                return false;
            }

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
            return size >= 32 && size <= (uint)data.Length
                && (tag == AclCompressedTracksTag || tag == TuanjieAclTracksTagV1 || tag == TuanjieAclTracksTagV2);
        }

        public static bool TryDecode(
            TuanjieAclClipData? acl,
            out TuanjieAclDecodedClip? decoded,
            out string? diagnostic,
            SerializedFile? sourceFile = null)
        {
            decoded = null;
            diagnostic = null;

            if (acl == null)
            {
                diagnostic = "ACL clip data is null.";
                return false;
            }

            byte[] payload = acl.Tracks;
            if (payload.Length == 0 && acl.StreamingInfo != null && acl.StreamingInfo.size > 0 && !string.IsNullOrEmpty(acl.StreamingInfo.path))
            {
                if (sourceFile == null)
                {
                    diagnostic = $"Tuanjie ACL tracks are streamed from '{acl.StreamingInfo.path}' ({acl.StreamingInfo.size} bytes) and require a source SerializedFile to resolve.";
                    return false;
                }
                try
                {
                    var rr = new ResourceReader(acl.StreamingInfo.path, sourceFile, acl.StreamingInfo.offset, acl.StreamingInfo.size);
                    payload = rr.GetData();
                }
                catch (Exception ex)
                {
                    diagnostic = $"Failed to load streamed Tuanjie ACL tracks from '{acl.StreamingInfo.path}': {ex.Message}";
                    return false;
                }
            }

            if (payload.Length == 0)
            {
                diagnostic = "Tuanjie ACL clip contains no compressed track payload.";
                return false;
            }

            if (payload.Length < 32)
            {
                diagnostic = $"Tuanjie ACL payload is truncated ({payload.Length} bytes; minimum 32-byte header required).";
                return false;
            }

            ReadOnlySpan<byte> span = payload;
            uint bufferSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0, 4));
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8, 4));
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(12, 2));
            byte algorithmType = span[14];
            byte trackType = span[15];
            uint numTracks = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(16, 4));
            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(20, 4));
            float sampleRate = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(24, 4));
            uint miscPacked = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(28, 4));

            if (tag != AclCompressedTracksTag && tag != TuanjieAclTracksTagV1 && tag != TuanjieAclTracksTagV2)
            {
                diagnostic = $"Unrecognized ACL buffer tag 0x{tag:X8} (version {version}, algorithm {algorithmType}).";
                return false;
            }

            if (bufferSize < 32 || bufferSize > (uint)payload.Length)
            {
                diagnostic = $"ACL buffer_size ({bufferSize}) is out of bounds for payload length ({payload.Length}).";
                return false;
            }

            if (algorithmType != 0)
            {
                diagnostic = $"Unsupported ACL algorithm_type {algorithmType} (only UniformlySampled=0 is supported).";
                return false;
            }

            if (numTracks == 0 || numSamples == 0 || numTracks > 16_384 || numSamples > 1_048_576)
            {
                diagnostic = $"ACL track/sample counts out of supported range (tracks={numTracks}, samples={numSamples}).";
                return false;
            }

            float effectiveRate = float.IsFinite(sampleRate) && sampleRate > 0f
                ? sampleRate
                : (float.IsFinite(acl.SampleRate) && acl.SampleRate > 0f ? acl.SampleRate : 30f);
            var warnings = new List<string>();

            try
            {
                if (trackType == TrackTypeQvvf)
                {
                    bool hasScale = (miscPacked & 1u) != 0;
                    return TryDecodeQvvfTracks(
                        span.Slice(0, (int)bufferSize),
                        acl,
                        version,
                        (int)numTracks,
                        (int)numSamples,
                        effectiveRate,
                        hasScale,
                        warnings,
                        out decoded,
                        out diagnostic);
                }

                if (trackType <= TrackTypeVector4f)
                {
                    int components = trackType switch
                    {
                        TrackTypeFloat1f => 1,
                        TrackTypeFloat2f => 2,
                        TrackTypeFloat3f => 3,
                        _ => 4
                    };
                    return TryDecodeScalarTracks(
                        span.Slice(0, (int)bufferSize),
                        acl,
                        version,
                        trackType,
                        components,
                        (int)numTracks,
                        (int)numSamples,
                        effectiveRate,
                        warnings,
                        out decoded,
                        out diagnostic);
                }

                diagnostic = $"Unsupported ACL track_type {trackType}.";
                return false;
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
            {
                diagnostic = $"ACL decode failed: {ex.Message}";
                return false;
            }
        }

        public static bool TryDecodeToDenseClip(
            TuanjieAclClipData? acl,
            out DenseClip? denseClip,
            out TuanjieAclDecodedClip? decoded,
            out string? diagnostic,
            SerializedFile? sourceFile = null)
        {
            denseClip = null;
            if (!TryDecode(acl, out decoded, out diagnostic, sourceFile) || decoded == null)
            {
                return false;
            }

            denseClip = new DenseClip
            {
                m_FrameCount = decoded.FrameCount,
                m_CurveCount = (uint)decoded.CurveCount,
                m_SampleRate = decoded.SampleRate,
                m_BeginTime = decoded.BeginTime,
                m_SampleArray = decoded.SampledFloatValues
            };
            return true;
        }

        private static readonly Quaternion IdentityQuat = new(0f, 0f, 0f, 1f);

        private static bool TryDecodeQvvfTracks(
            ReadOnlySpan<byte> buf,
            TuanjieAclClipData acl,
            ushort version,
            int numTracks,
            int numSamples,
            float sampleRate,
            bool hasScale,
            List<string> warnings,
            out TuanjieAclDecodedClip? decoded,
            out string? diagnostic)
        {
            decoded = null;
            diagnostic = null;

            // Transform sub-header starts at offset 32 (28 bytes):
            //  +0: uint32 num_segments
            //  +4: byte rotation_format (0=Full128, 1=DropWFull96, 2=DropWVariable)
            //  +5: byte translation_format (0=Full96, 1=Variable)
            //  +6: byte scale_format (0=Full96, 1=Variable)
            //  +7: byte bit_width (for variable quantized channels; 0 -> per-channel default 16)
            //  +8: uint32 default_bitset_offset
            // +12: uint32 constant_bitset_offset
            // +16: uint32 constant_data_offset
            // +20: uint32 range_data_offset
            // +24: uint32 animated_data_offset
            if (buf.Length < 60)
            {
                diagnostic = "ACL QVVF sub-header is truncated (requires at least 60 bytes).";
                return false;
            }

            uint numSegments = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(32, 4));
            if (numSegments > 1)
            {
                diagnostic = $"Multi-segment ACL QVVF clips (num_segments={numSegments}) are not yet supported; only single-segment ACL tracks can be decoded.";
                return false;
            }
            byte rotFormat = buf[36];
            byte transFormat = buf[37];
            byte scaleFormat = buf[38];
            byte bitWidth = buf[39];
            int defaultBitsetOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(40, 4)));
            int constantBitsetOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(44, 4)));
            int constantDataOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(48, 4)));
            int rangeDataOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(52, 4)));
            int animatedDataOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(56, 4)));

            if (rotFormat > RotationFormatQuatDropWVariable || transFormat > VectorFormatVariable || scaleFormat > VectorFormatVariable)
            {
                diagnostic = $"Unsupported ACL QVVF channel formats (rot={rotFormat}, trans={transFormat}, scale={scaleFormat}).";
                return false;
            }

            int floatsPerTrack = hasScale ? 10 : 7;
            int rawCurveCount = checked(numTracks * floatsPerTrack);
            int targetCurveCount = acl.CurveCount > 0 ? checked((int)acl.CurveCount) : rawCurveCount;
            if (targetCurveCount <= 0 || targetCurveCount > MaxCurveCount
                || (long)numSamples * targetCurveCount > MaxDecodedFloatSamples
                || (long)numSamples * numTracks > MaxDecodedFloatSamples)
            {
                diagnostic = $"ACL decoded sample footprint exceeds supported safety cap (samples={numSamples}, tracks={numTracks}, curves={targetCurveCount}).";
                return false;
            }

            int subTracksPerTrack = hasScale ? 3 : 2;
            int totalSubTracks = checked(numTracks * subTracksPerTrack);
            int bitsetByteLen = (totalSubTracks + 7) / 8;

            ReadOnlySpan<byte> defaultBits = defaultBitsetOffset > 0
                ? SliceChecked(buf, defaultBitsetOffset, bitsetByteLen, "default_tracks_bitset")
                : ReadOnlySpan<byte>.Empty;
            ReadOnlySpan<byte> constantBits = constantBitsetOffset > 0
                ? SliceChecked(buf, constantBitsetOffset, bitsetByteLen, "constant_tracks_bitset")
                : ReadOnlySpan<byte>.Empty;

            var constantRots = new Quaternion[numTracks];
            var constantTrans = new Vector3[numTracks];
            var constantScales = new Vector3[numTracks];
            var isSubTrackAnimated = new bool[totalSubTracks];
            bool anyAnimatedSubTrack = false;

            int constCursor = constantDataOffset;
            for (int t = 0; t < numTracks; t++)
            {
                constantRots[t] = IdentityQuat;
                constantTrans[t] = Vector3.Zero;
                constantScales[t] = Vector3.One;

                // Rotation sub-track
                int rIdx = t * subTracksPerTrack + 0;
                if (!GetBit(defaultBits, rIdx))
                {
                    if (GetBit(constantBits, rIdx))
                    {
                        EnsureSectionOffset(constCursor, 60, "constant_data");
                        constantRots[t] = ReadFullQuaternion(buf, ref constCursor, dropW: rotFormat != RotationFormatQuatFull128);
                    }
                    else
                    {
                        isSubTrackAnimated[rIdx] = true;
                        anyAnimatedSubTrack = true;
                    }
                }

                // Translation sub-track
                int pIdx = t * subTracksPerTrack + 1;
                if (!GetBit(defaultBits, pIdx))
                {
                    if (GetBit(constantBits, pIdx))
                    {
                        EnsureSectionOffset(constCursor, 60, "constant_data");
                        constantTrans[t] = ReadVector3Float(buf, ref constCursor);
                    }
                    else
                    {
                        isSubTrackAnimated[pIdx] = true;
                        anyAnimatedSubTrack = true;
                    }
                }

                // Scale sub-track
                if (hasScale)
                {
                    int sIdx = t * subTracksPerTrack + 2;
                    if (!GetBit(defaultBits, sIdx))
                    {
                        if (GetBit(constantBits, sIdx))
                        {
                            EnsureSectionOffset(constCursor, 60, "constant_data");
                            constantScales[t] = ReadVector3Float(buf, ref constCursor);
                        }
                        else
                        {
                            isSubTrackAnimated[sIdx] = true;
                            anyAnimatedSubTrack = true;
                        }
                    }
                }
            }

            // Read range min/extent for animated variable sub-tracks
            var rangeMin = new Vector3[totalSubTracks];
            var rangeExtent = new Vector3[totalSubTracks];
            int rangeCursor = rangeDataOffset;
            for (int st = 0; st < totalSubTracks; st++)
            {
                if (!isSubTrackAnimated[st]) continue;
                int kind = st % subTracksPerTrack;
                bool needsRange = (kind == 0 && rotFormat == RotationFormatQuatDropWVariable)
                    || (kind == 1 && transFormat == VectorFormatVariable)
                    || (kind == 2 && scaleFormat == VectorFormatVariable);
                if (needsRange)
                {
                    EnsureSectionOffset(rangeCursor, 60, "range_data");
                    rangeMin[st] = ReadVector3Float(buf, ref rangeCursor);
                    rangeExtent[st] = ReadVector3Float(buf, ref rangeCursor);
                }
            }

            if (anyAnimatedSubTrack)
            {
                EnsureSectionOffset(animatedDataOffset, 60, "animated_data");
            }

            int effectiveBits = bitWidth is >= 1 and <= 24 ? bitWidth : 16;
            float maxQuant = (1u << effectiveBits) - 1u;

            var frames = new AclTransformSample[numSamples][];
            var bitReader = new BitCursor(buf, anyAnimatedSubTrack ? animatedDataOffset : buf.Length);

            for (int f = 0; f < numSamples; f++)
            {
                var frameTracks = new AclTransformSample[numTracks];
                for (int t = 0; t < numTracks; t++)
                {
                    Quaternion rot = constantRots[t];
                    Vector3 trans = constantTrans[t];
                    Vector3 scale = constantScales[t];

                    int rIdx = t * subTracksPerTrack + 0;
                    if (isSubTrackAnimated[rIdx])
                    {
                        rot = rotFormat switch
                        {
                            RotationFormatQuatFull128 => ReadQuaternionFromBitCursor(ref bitReader, dropW: false),
                            RotationFormatQuatDropWFull96 => ReadQuaternionFromBitCursor(ref bitReader, dropW: true),
                            RotationFormatQuatDropWVariable => ReconstructDropWQuaternion(
                                ReadQuantizedVector3(ref bitReader, effectiveBits, maxQuant, rangeMin[rIdx], rangeExtent[rIdx])),
                            _ => IdentityQuat
                        };
                    }

                    int pIdx = t * subTracksPerTrack + 1;
                    if (isSubTrackAnimated[pIdx])
                    {
                        trans = transFormat == VectorFormatFull96
                            ? ReadVector3FromBitCursor(ref bitReader)
                            : ReadQuantizedVector3(ref bitReader, effectiveBits, maxQuant, rangeMin[pIdx], rangeExtent[pIdx]);
                    }

                    if (hasScale)
                    {
                        int sIdx = t * subTracksPerTrack + 2;
                        if (isSubTrackAnimated[sIdx])
                        {
                            scale = scaleFormat == VectorFormatFull96
                                ? ReadVector3FromBitCursor(ref bitReader)
                                : ReadQuantizedVector3(ref bitReader, effectiveBits, maxQuant, rangeMin[sIdx], rangeExtent[sIdx]);
                        }
                    }

                    frameTracks[t] = new AclTransformSample(rot, trans, scale);
                }
                frames[f] = frameTracks;
            }

            // Flatten into Unity DenseClip curve array: per track = 10 floats (tx,ty,tz, rx,ry,rz,rw, sx,sy,sz) or 7 without scale,
            // then remap via m_ACLDecoderMap when supplied.
            var denseSamples = new float[checked(numSamples * targetCurveCount)];

            for (int f = 0; f < numSamples; f++)
            {
                var rawFrame = new float[rawCurveCount];
                for (int t = 0; t < numTracks; t++)
                {
                    var sample = frames[f][t];
                    int b = t * floatsPerTrack;
                    rawFrame[b + 0] = sample.Translation.X;
                    rawFrame[b + 1] = sample.Translation.Y;
                    rawFrame[b + 2] = sample.Translation.Z;
                    rawFrame[b + 3] = sample.Rotation.X;
                    rawFrame[b + 4] = sample.Rotation.Y;
                    rawFrame[b + 5] = sample.Rotation.Z;
                    rawFrame[b + 6] = sample.Rotation.W;
                    if (hasScale)
                    {
                        rawFrame[b + 7] = sample.Scale.X;
                        rawFrame[b + 8] = sample.Scale.Y;
                        rawFrame[b + 9] = sample.Scale.Z;
                    }
                }

                int dstFrameBase = f * targetCurveCount;
                if (acl.DecoderMap.Length > 0)
                {
                    int mappedLen = Math.Min(acl.DecoderMap.Length, targetCurveCount);
                    for (int c = 0; c < mappedLen; c++)
                    {
                        uint srcIdx = acl.DecoderMap[c];
                        if (srcIdx < (uint)rawCurveCount)
                        {
                            denseSamples[dstFrameBase + c] = rawFrame[srcIdx];
                        }
                    }
                }
                else
                {
                    int copyLen = Math.Min(rawCurveCount, targetCurveCount);
                    Array.Copy(rawFrame, 0, denseSamples, dstFrameBase, copyLen);
                }
            }

            decoded = new TuanjieAclDecodedClip
            {
                FormatLabel = $"ACL v{version} QVVF (rot={rotFormat}, trans={transFormat}, scale={(hasScale ? scaleFormat.ToString() : "none")})",
                AlgorithmVersion = version,
                TrackType = TrackTypeQvvf,
                FrameCount = numSamples,
                SampleRate = sampleRate,
                BeginTime = acl.BeginTime,
                TrackCount = numTracks,
                CurveCount = targetCurveCount,
                HasScale = hasScale,
                SampledFloatValues = denseSamples,
                TransformFrames = frames,
                Warnings = warnings
            };
            return true;
        }

        private static bool TryDecodeScalarTracks(
            ReadOnlySpan<byte> buf,
            TuanjieAclClipData acl,
            ushort version,
            byte trackType,
            int components,
            int numTracks,
            int numSamples,
            float sampleRate,
            List<string> warnings,
            out TuanjieAclDecodedClip? decoded,
            out string? diagnostic)
        {
            decoded = null;
            diagnostic = null;

            // Scalar sub-header starts at offset 32 (24 bytes):
            //  +0: uint32 num_segments
            //  +4: byte scalar_format (0=Full32, 1=VariableQuantized)
            //  +5: byte bit_width
            //  +6: uint16 reserved
            //  +8: uint32 constant_bitset_offset
            // +12: uint32 constant_data_offset
            // +16: uint32 range_data_offset
            // +20: uint32 animated_data_offset
            if (buf.Length < 56)
            {
                diagnostic = "ACL scalar sub-header is truncated (requires at least 56 bytes).";
                return false;
            }

            uint numSegments = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(32, 4));
            if (numSegments > 1)
            {
                diagnostic = $"Multi-segment ACL scalar clips (num_segments={numSegments}) are not yet supported; only single-segment ACL tracks can be decoded.";
                return false;
            }
            byte scalarFormat = buf[36];
            byte bitWidth = buf[37];
            int constantBitsetOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(40, 4)));
            int constantDataOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(44, 4)));
            int rangeDataOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(48, 4)));
            int animatedDataOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(52, 4)));

            if (scalarFormat > 1)
            {
                diagnostic = $"Unsupported ACL scalar format {scalarFormat}.";
                return false;
            }

            int rawCurveCount = checked(numTracks * components);
            int targetCurveCount = acl.CurveCount > 0 ? checked((int)acl.CurveCount) : rawCurveCount;
            if (targetCurveCount <= 0 || targetCurveCount > MaxCurveCount
                || (long)numSamples * targetCurveCount > MaxDecodedFloatSamples)
            {
                diagnostic = $"ACL scalar decoded sample footprint exceeds supported safety cap (samples={numSamples}, tracks={numTracks}, curves={targetCurveCount}).";
                return false;
            }

            int bitsetByteLen = (numTracks + 7) / 8;
            ReadOnlySpan<byte> constantBits = constantBitsetOffset > 0
                ? SliceChecked(buf, constantBitsetOffset, bitsetByteLen, "constant_bitset")
                : ReadOnlySpan<byte>.Empty;

            var constantVals = new float[checked(numTracks * components)];
            var isAnimated = new bool[numTracks];
            bool anyAnimated = false;
            int constCursor = constantDataOffset;
            for (int t = 0; t < numTracks; t++)
            {
                if (GetBit(constantBits, t))
                {
                    EnsureSectionOffset(constCursor, 56, "constant_data");
                    for (int c = 0; c < components; c++)
                    {
                        constantVals[t * components + c] = ReadFloatLE(buf, ref constCursor);
                    }
                }
                else
                {
                    isAnimated[t] = true;
                    anyAnimated = true;
                }
            }

            var rangeMin = new float[checked(numTracks * components)];
            var rangeExtent = new float[checked(numTracks * components)];
            int rangeCursor = rangeDataOffset;
            if (scalarFormat == 1)
            {
                for (int t = 0; t < numTracks; t++)
                {
                    if (!isAnimated[t]) continue;
                    EnsureSectionOffset(rangeCursor, 56, "range_data");
                    for (int c = 0; c < components; c++)
                    {
                        rangeMin[t * components + c] = ReadFloatLE(buf, ref rangeCursor);
                    }
                    for (int c = 0; c < components; c++)
                    {
                        rangeExtent[t * components + c] = ReadFloatLE(buf, ref rangeCursor);
                    }
                }
            }

            if (anyAnimated)
            {
                EnsureSectionOffset(animatedDataOffset, 56, "animated_data");
            }

            int effectiveBits = bitWidth is >= 1 and <= 24 ? bitWidth : 16;
            float maxQuant = (1u << effectiveBits) - 1u;

            var denseSamples = new float[checked(numSamples * targetCurveCount)];
            var bitReader = new BitCursor(buf, anyAnimated ? animatedDataOffset : buf.Length);

            for (int f = 0; f < numSamples; f++)
            {
                var rawFrame = new float[rawCurveCount];
                for (int t = 0; t < numTracks; t++)
                {
                    int baseIdx = t * components;
                    if (!isAnimated[t])
                    {
                        for (int c = 0; c < components; c++)
                        {
                            rawFrame[baseIdx + c] = constantVals[baseIdx + c];
                        }
                    }
                    else if (scalarFormat == 0)
                    {
                        for (int c = 0; c < components; c++)
                        {
                            rawFrame[baseIdx + c] = bitReader.ReadFloat32();
                        }
                    }
                    else
                    {
                        for (int c = 0; c < components; c++)
                        {
                            uint q = bitReader.ReadBits(effectiveBits);
                            rawFrame[baseIdx + c] = rangeMin[baseIdx + c] + (q / maxQuant) * rangeExtent[baseIdx + c];
                        }
                    }
                }

                int dstBase = f * targetCurveCount;
                if (acl.DecoderMap.Length > 0)
                {
                    int mappedLen = Math.Min(acl.DecoderMap.Length, targetCurveCount);
                    for (int c = 0; c < mappedLen; c++)
                    {
                        uint srcIdx = acl.DecoderMap[c];
                        if (srcIdx < (uint)rawCurveCount)
                        {
                            denseSamples[dstBase + c] = rawFrame[srcIdx];
                        }
                    }
                }
                else
                {
                    Array.Copy(rawFrame, 0, denseSamples, dstBase, Math.Min(rawCurveCount, targetCurveCount));
                }
            }

            decoded = new TuanjieAclDecodedClip
            {
                FormatLabel = $"ACL v{version} Scalar float{components}f (format={scalarFormat})",
                AlgorithmVersion = version,
                TrackType = trackType,
                FrameCount = numSamples,
                SampleRate = sampleRate,
                BeginTime = acl.BeginTime,
                TrackCount = numTracks,
                CurveCount = targetCurveCount,
                HasScale = false,
                SampledFloatValues = denseSamples,
                Warnings = warnings
            };
            return true;
        }

        private static void EnsureSectionOffset(int offset, int minOffset, string name)
        {
            if (offset < minOffset)
            {
                throw new InvalidDataException($"ACL section '{name}' offset {offset} overlaps header (minimum {minOffset}).");
            }
        }

        private static ReadOnlySpan<byte> SliceChecked(ReadOnlySpan<byte> buf, int offset, int length, string name)
        {
            if (offset < 0 || length < 0 || offset > buf.Length - length)
            {
                throw new InvalidDataException($"ACL section '{name}' [{offset}..{offset + length}] exceeds buffer length {buf.Length}.");
            }
            return buf.Slice(offset, length);
        }

        private static bool GetBit(ReadOnlySpan<byte> bits, int index)
        {
            if (bits.IsEmpty) return false;
            int byteIdx = index >> 3;
            int bitIdx = index & 7;
            return (uint)byteIdx < (uint)bits.Length && ((bits[byteIdx] >> bitIdx) & 1) != 0;
        }

        private static float ReadFloatLE(ReadOnlySpan<byte> buf, ref int cursor)
        {
            if (cursor < 0 || cursor > buf.Length - 4)
            {
                throw new InvalidDataException($"ACL float read at {cursor} exceeds buffer length {buf.Length}.");
            }
            float v = BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(cursor, 4));
            cursor += 4;
            return v;
        }

        private static Vector3 ReadVector3Float(ReadOnlySpan<byte> buf, ref int cursor)
        {
            float x = ReadFloatLE(buf, ref cursor);
            float y = ReadFloatLE(buf, ref cursor);
            float z = ReadFloatLE(buf, ref cursor);
            return new Vector3(x, y, z);
        }

        private static Quaternion ReadFullQuaternion(ReadOnlySpan<byte> buf, ref int cursor, bool dropW)
        {
            float x = ReadFloatLE(buf, ref cursor);
            float y = ReadFloatLE(buf, ref cursor);
            float z = ReadFloatLE(buf, ref cursor);
            if (dropW)
            {
                return ReconstructDropWQuaternion(new Vector3(x, y, z));
            }
            float w = ReadFloatLE(buf, ref cursor);
            return NormalizeSafe(new Quaternion(x, y, z, w));
        }

        private static Quaternion ReadQuaternionFromBitCursor(ref BitCursor reader, bool dropW)
        {
            float x = reader.ReadFloat32();
            float y = reader.ReadFloat32();
            float z = reader.ReadFloat32();
            if (dropW)
            {
                return ReconstructDropWQuaternion(new Vector3(x, y, z));
            }
            float w = reader.ReadFloat32();
            return NormalizeSafe(new Quaternion(x, y, z, w));
        }

        private static Vector3 ReadVector3FromBitCursor(ref BitCursor reader)
            => new(reader.ReadFloat32(), reader.ReadFloat32(), reader.ReadFloat32());

        private static Vector3 ReadQuantizedVector3(ref BitCursor reader, int bitWidth, float maxQuant, Vector3 min, Vector3 extent)
        {
            uint qx = reader.ReadBits(bitWidth);
            uint qy = reader.ReadBits(bitWidth);
            uint qz = reader.ReadBits(bitWidth);
            return new Vector3(
                min.X + (qx / maxQuant) * extent.X,
                min.Y + (qy / maxQuant) * extent.Y,
                min.Z + (qz / maxQuant) * extent.Z);
        }

        private static Quaternion ReconstructDropWQuaternion(Vector3 xyz)
        {
            float lenSq = xyz.X * xyz.X + xyz.Y * xyz.Y + xyz.Z * xyz.Z;
            float w = MathF.Sqrt(MathF.Max(0f, 1f - lenSq));
            return NormalizeSafe(new Quaternion(xyz.X, xyz.Y, xyz.Z, w));
        }

        private static Quaternion NormalizeSafe(Quaternion q)
        {
            float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
            if (lenSq <= 1e-12f)
            {
                return IdentityQuat;
            }
            float inv = 1f / MathF.Sqrt(lenSq);
            return new Quaternion(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
        }

        private ref struct BitCursor
        {
            private readonly ReadOnlySpan<byte> _data;
            private int _byteOffset;
            private int _bitOffset;

            public BitCursor(ReadOnlySpan<byte> data, int startByteOffset)
            {
                if (startByteOffset < 0 || startByteOffset > data.Length)
                {
                    throw new InvalidDataException($"ACL animated_data_offset {startByteOffset} exceeds buffer length {data.Length}.");
                }
                _data = data;
                _byteOffset = startByteOffset;
                _bitOffset = 0;
            }

            public uint ReadBits(int bitCount)
            {
                uint value = 0;
                int read = 0;
                while (read < bitCount)
                {
                    if ((uint)_byteOffset >= (uint)_data.Length)
                    {
                        throw new InvalidDataException("ACL bit stream ended unexpectedly.");
                    }
                    int take = Math.Min(bitCount - read, 8 - _bitOffset);
                    uint mask = (1u << take) - 1u;
                    uint chunk = ((uint)_data[_byteOffset] >> _bitOffset) & mask;
                    value |= chunk << read;
                    _bitOffset += take;
                    read += take;
                    if (_bitOffset == 8)
                    {
                        _bitOffset = 0;
                        _byteOffset++;
                    }
                }
                return value;
            }

            public float ReadFloat32()
            {
                if (_bitOffset == 0 && _byteOffset <= _data.Length - 4)
                {
                    float f = BinaryPrimitives.ReadSingleLittleEndian(_data.Slice(_byteOffset, 4));
                    _byteOffset += 4;
                    return f;
                }
                uint bits = ReadBits(32);
                return BitConverter.UInt32BitsToSingle(bits);
            }
        }
    }
}
