using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AssetStudio
{
    public sealed class Keyframe<T> where T : struct
    {
        public float time;
        public T value;
        public T inSlope;
        public T outSlope;
        public int weightedMode;
        public T inWeight;
        public T outWeight;


        internal Keyframe() { }

        public Keyframe(ObjectReader reader, Func<T> readerFunc)
        {
            time = reader.ReadSingle();
            value = readerFunc();
            inSlope = readerFunc();
            outSlope = readerFunc();
            if (reader.version[0] >= 2018) //2018 and up
            {
                weightedMode = reader.ReadInt32();
                inWeight = readerFunc();
                outWeight = readerFunc();
            }
        }
    }

    public sealed class AnimationCurve<T> where T : struct
    {
        public Keyframe<T>[] m_Curve = Array.Empty<Keyframe<T>>();
        public int m_PreInfinity;
        public int m_PostInfinity;
        public int m_RotationOrder;

        internal AnimationCurve() { }

        public AnimationCurve(ObjectReader reader, Func<T> readerFunc)
        {
            var version = reader.version;
            int numCurves = reader.ReadInt32();
            reader.CheckArrayLength(numCurves);
            m_Curve = new Keyframe<T>[numCurves];
            for (int i = 0; i < numCurves; i++)
            {
                m_Curve[i] = new Keyframe<T>(reader, readerFunc);
            }

            m_PreInfinity = reader.ReadInt32();
            m_PostInfinity = reader.ReadInt32();
            if (version[0] > 5 || (version[0] == 5 && version[1] >= 3))//5.3 and up
            {
                m_RotationOrder = reader.ReadInt32();
            }
        }
    }

    public sealed class QuaternionCurve
    {
        public AnimationCurve<Quaternion> curve = new();
        public string path = string.Empty;

        internal QuaternionCurve() { }

        public QuaternionCurve(ObjectReader reader)
        {
            curve = new AnimationCurve<Quaternion>(reader, reader.ReadQuaternion);
            path = reader.ReadAlignedStringInterned(SessionStringCategory.BoneName);
        }
    }

    internal static class PackedVectorHelper
    {
        public static uint ReadBits(byte[] data, int bitSize, ref int indexPos, ref int bitPos)
        {
            uint value = 0;
            int bits = 0;
            while (bits < bitSize)
            {
                if ((uint)indexPos >= (uint)data.Length)
                {
                    throw new InvalidDataException($"Packed bit stream exceeded data buffer length ({data.Length} bytes).");
                }
                value |= ((uint)(data[indexPos] >> bitPos)) << bits;
                int num = Math.Min(bitSize - bits, 8 - bitPos);
                bitPos += num;
                bits += num;
                if (bitPos == 8)
                {
                    indexPos++;
                    bitPos = 0;
                }
            }

            uint mask = bitSize == 32 ? uint.MaxValue : (1u << bitSize) - 1u;
            return value & mask;
        }
    }

    public sealed class PackedFloatVector
    {
        public uint m_NumItems;
        public float m_Range;
        public float m_Start;
        public byte[] m_Data = Array.Empty<byte>();
        public byte m_BitSize;

        public PackedFloatVector() { }

        public PackedFloatVector(ObjectReader reader)
        {
            m_NumItems = reader.ReadUInt32();
            m_Range = reader.ReadSingle();
            m_Start = reader.ReadSingle();

            int numData = reader.ReadInt32();
            reader.CheckArrayLength(numData);
            m_Data = reader.ReadBytes(numData);
            reader.AlignStream();

            m_BitSize = reader.ReadByte();
            reader.AlignStream();
        }

        public float[] UnpackFloats(int itemCountInChunk, int chunkStride, int start = 0, int numChunks = -1)
        {
            if (itemCountInChunk <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(itemCountInChunk), itemCountInChunk, "itemCountInChunk must be positive.");
            }
            if (chunkStride < 4 || (chunkStride % 4) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkStride), chunkStride, "chunkStride must be a positive multiple of 4 bytes.");
            }
            if (start < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(start), start, "start must be non-negative.");
            }
            if (numChunks < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(numChunks), numChunks, "numChunks must be -1 or non-negative.");
            }
            if (m_BitSize > 32)
            {
                throw new InvalidDataException($"Invalid PackedFloatVector bit size: {m_BitSize}. Maximum supported is 32.");
            }

            long resolvedNumChunks;
            if (numChunks == -1)
            {
                if (m_NumItems == 0)
                {
                    if (start > 0)
                    {
                        throw new InvalidDataException($"Start item index {start} exceeds PackedFloatVector item count {m_NumItems}.");
                    }
                    return Array.Empty<float>();
                }
                if ((long)start > m_NumItems)
                {
                    throw new InvalidDataException($"Start item index {start} exceeds PackedFloatVector item count {m_NumItems}.");
                }
                resolvedNumChunks = ((long)m_NumItems - start) / itemCountInChunk;
            }
            else
            {
                resolvedNumChunks = numChunks;
            }

            if (resolvedNumChunks > 0 && itemCountInChunk > Array.MaxLength / resolvedNumChunks)
            {
                throw new InvalidDataException($"PackedFloatVector unpack count ({resolvedNumChunks} * {itemCountInChunk}) exceeds maximum array length ({Array.MaxLength}).");
            }
            long totalItems = resolvedNumChunks * itemCountInChunk;
            if ((long)start + totalItems > m_NumItems)
            {
                throw new InvalidDataException($"Requested unpack range [{start}, {(long)start + totalItems}) exceeds PackedFloatVector item count {m_NumItems}.");
            }
            if (totalItems == 0)
            {
                return Array.Empty<float>();
            }
            if (m_Data == null)
            {
                throw new InvalidDataException("PackedFloatVector data buffer is null.");
            }

            int outputCount = (int)totalItems;
            if (m_BitSize == 0)
            {
                var constantData = new float[outputCount];
                Array.Fill(constantData, m_Start);
                return constantData;
            }

            long startBitPos = (long)m_BitSize * start;
            long totalBits = totalItems * m_BitSize;
            long requiredBytes = (startBitPos + totalBits + 7) / 8;
            if (requiredBytes > m_Data.Length)
            {
                throw new InvalidDataException($"PackedFloatVector data length ({m_Data.Length} bytes) is smaller than required ({requiredBytes} bytes for {outputCount} items at {m_BitSize} bits starting at item {start}).");
            }

            var data = new float[outputCount];
            if (m_Range == 0.0f)
            {
                Array.Fill(data, m_Start);
                return data;
            }

            int indexPos = (int)(startBitPos / 8);
            int bitPos = (int)(startBitPos % 8);
            int bitSize = m_BitSize;
            uint mask = bitSize == 32 ? uint.MaxValue : (1u << bitSize) - 1u;
            float scale = 1.0f / m_Range;
            float divisor = scale * mask;
            float startValue = m_Start;

            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(m_Data);
            ref float dstRef = ref MemoryMarshal.GetArrayDataReference(data);
            int fastLimit = m_Data.Length - 8;
            int outIndex = 0;

            if (BitConverter.IsLittleEndian)
            {
                for (; outIndex < outputCount && indexPos <= fastLimit; outIndex++)
                {
                    ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, indexPos));
                    uint x = (uint)(word >> bitPos) & mask;
                    bitPos += bitSize;
                    indexPos += bitPos >> 3;
                    bitPos &= 7;
                    Unsafe.Add(ref dstRef, outIndex) = x / divisor + startValue;
                }
            }
            else
            {
                for (; outIndex < outputCount && indexPos <= fastLimit; outIndex++)
                {
                    ulong word = BinaryPrimitives.ReadUInt64LittleEndian(m_Data.AsSpan(indexPos, 8));
                    uint x = (uint)(word >> bitPos) & mask;
                    bitPos += bitSize;
                    indexPos += bitPos >> 3;
                    bitPos &= 7;
                    Unsafe.Add(ref dstRef, outIndex) = x / divisor + startValue;
                }
            }

            for (; outIndex < outputCount; outIndex++)
            {
                uint x = PackedVectorHelper.ReadBits(m_Data, bitSize, ref indexPos, ref bitPos);
                Unsafe.Add(ref dstRef, outIndex) = x / divisor + startValue;
            }

            return data;
        }
    }

    public sealed class PackedIntVector
    {
        public uint m_NumItems;
        public byte[] m_Data = Array.Empty<byte>();
        public byte m_BitSize;

        public PackedIntVector() { }

        public PackedIntVector(ObjectReader reader)
        {
            m_NumItems = reader.ReadUInt32();

            int numData = reader.ReadInt32();
            reader.CheckArrayLength(numData);
            m_Data = reader.ReadBytes(numData);
            reader.AlignStream();

            m_BitSize = reader.ReadByte();
            reader.AlignStream();
        }

        public int[] UnpackInts()
        {
            if (!TryPrepareUnpack(out int count))
            {
                return Array.Empty<int>();
            }

            var data = new int[count];
            if (m_BitSize != 0)
            {
                UnpackCore(MemoryMarshal.Cast<int, uint>(data));
            }
            return data;
        }

        public uint[] UnpackUInts()
        {
            if (!TryPrepareUnpack(out int count))
            {
                return Array.Empty<uint>();
            }

            var data = new uint[count];
            if (m_BitSize != 0)
            {
                UnpackCore(data);
            }
            return data;
        }

        private bool TryPrepareUnpack(out int count)
        {
            if (m_BitSize > 32)
            {
                throw new InvalidDataException($"Invalid PackedIntVector bit size: {m_BitSize}. Maximum supported is 32.");
            }
            if (m_NumItems == 0)
            {
                count = 0;
                return false;
            }
            if (m_NumItems > (uint)Array.MaxLength)
            {
                throw new InvalidDataException($"PackedIntVector item count {m_NumItems} exceeds maximum array length ({Array.MaxLength}).");
            }
            if (m_Data == null)
            {
                throw new InvalidDataException("PackedIntVector data buffer is null.");
            }

            count = (int)m_NumItems;
            if (m_BitSize == 0)
            {
                return true;
            }

            long totalBits = (long)count * m_BitSize;
            long requiredBytes = (totalBits + 7) / 8;
            if (requiredBytes > m_Data.Length)
            {
                throw new InvalidDataException($"PackedIntVector data length ({m_Data.Length} bytes) is smaller than required ({requiredBytes} bytes for {count} items at {m_BitSize} bits).");
            }

            return true;
        }

        private void UnpackCore(Span<uint> dst)
        {
            int count = dst.Length;
            int bitSize = m_BitSize;

            if (BitConverter.IsLittleEndian)
            {
                if (bitSize == 32)
                {
                    MemoryMarshal.Cast<byte, uint>(m_Data.AsSpan(0, count * 4)).CopyTo(dst);
                    return;
                }
                if (bitSize == 16)
                {
                    GeometrySimdKernels.WidenUInt16ToUInt32(MemoryMarshal.Cast<byte, ushort>(m_Data.AsSpan(0, count * 2)), dst);
                    return;
                }
                if (bitSize == 8)
                {
                    GeometrySimdKernels.ReadStridedIntArrayCore(
                        m_Data,
                        count,
                        0,
                        1,
                        1,
                        MeshHelper.VertexFormat.UInt8,
                        bigEndian: false,
                        MemoryMarshal.Cast<uint, int>(dst));
                    return;
                }
            }

            uint mask = bitSize == 32 ? uint.MaxValue : (1u << bitSize) - 1u;
            int indexPos = 0;
            int bitPos = 0;
            int fastLimit = m_Data.Length - 8;
            int i = 0;
            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(m_Data);
            ref uint dstRef = ref MemoryMarshal.GetReference(dst);

            if (BitConverter.IsLittleEndian)
            {
                for (; i < count && indexPos <= fastLimit; i++)
                {
                    ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, indexPos));
                    Unsafe.Add(ref dstRef, i) = (uint)(word >> bitPos) & mask;
                    bitPos += bitSize;
                    indexPos += bitPos >> 3;
                    bitPos &= 7;
                }
            }
            else
            {
                for (; i < count && indexPos <= fastLimit; i++)
                {
                    ulong word = BinaryPrimitives.ReadUInt64LittleEndian(m_Data.AsSpan(indexPos, 8));
                    Unsafe.Add(ref dstRef, i) = (uint)(word >> bitPos) & mask;
                    bitPos += bitSize;
                    indexPos += bitPos >> 3;
                    bitPos &= 7;
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = PackedVectorHelper.ReadBits(m_Data, bitSize, ref indexPos, ref bitPos);
            }
        }
    }

    public sealed class PackedQuatVector
    {
        public uint m_NumItems;
        public byte[] m_Data = Array.Empty<byte>();

        public PackedQuatVector() { }

        public PackedQuatVector(ObjectReader reader)
        {
            m_NumItems = reader.ReadUInt32();

            int numData = reader.ReadInt32();
            reader.CheckArrayLength(numData);
            m_Data = reader.ReadBytes(numData);

            reader.AlignStream();
        }

        public Quaternion[] UnpackQuats()
        {
            if (m_NumItems == 0)
            {
                return Array.Empty<Quaternion>();
            }
            if (m_NumItems > (uint)Array.MaxLength)
            {
                throw new InvalidDataException($"PackedQuatVector item count {m_NumItems} exceeds maximum array length ({Array.MaxLength}).");
            }
            if (m_Data == null)
            {
                throw new InvalidDataException("PackedQuatVector data buffer is null.");
            }

            int count = (int)m_NumItems;
            // Each packed quaternion uses 3 flag bits + 9 bits + 10 bits + 10 bits = 32 bits (4 bytes).
            long requiredBytes = (long)count * 4;
            if (requiredBytes > m_Data.Length)
            {
                throw new InvalidDataException($"PackedQuatVector data length ({m_Data.Length} bytes) is smaller than required ({requiredBytes} bytes for {count} quaternions).");
            }

            const float Div9 = 0.5f * ((1 << 9) - 1);
            const float Div10 = 0.5f * ((1 << 10) - 1);
            var data = new Quaternion[count];
            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(m_Data);
            ref Quaternion dstRef = ref MemoryMarshal.GetArrayDataReference(data);

            for (int i = 0; i < count; i++)
            {
                uint packed = BitConverter.IsLittleEndian
                    ? Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, (nuint)i * 4))
                    : BinaryPrimitives.ReadUInt32LittleEndian(m_Data.AsSpan(i * 4, 4));

                uint flags = packed & 7u;
                uint bits = packed >> 3;
                float x, y, z, w, sum, remaining, missing;

                switch (flags & 3u)
                {
                    case 0u:
                        y = (bits & 0x1FFu) / Div9 - 1f;
                        z = ((bits >> 9) & 0x3FFu) / Div10 - 1f;
                        w = (bits >> 19) / Div10 - 1f;
                        sum = y * y + z * z + w * w;
                        remaining = 1.0f - sum;
                        missing = remaining > 0f ? MathF.Sqrt(remaining) : 0f;
                        x = (flags & 4u) != 0u ? -missing : missing;
                        break;
                    case 1u:
                        x = (bits & 0x3FFu) / Div10 - 1f;
                        z = ((bits >> 10) & 0x1FFu) / Div9 - 1f;
                        w = (bits >> 19) / Div10 - 1f;
                        sum = x * x + z * z + w * w;
                        remaining = 1.0f - sum;
                        missing = remaining > 0f ? MathF.Sqrt(remaining) : 0f;
                        y = (flags & 4u) != 0u ? -missing : missing;
                        break;
                    case 2u:
                        x = (bits & 0x3FFu) / Div10 - 1f;
                        y = ((bits >> 10) & 0x3FFu) / Div10 - 1f;
                        w = (bits >> 20) / Div9 - 1f;
                        sum = x * x + y * y + w * w;
                        remaining = 1.0f - sum;
                        missing = remaining > 0f ? MathF.Sqrt(remaining) : 0f;
                        z = (flags & 4u) != 0u ? -missing : missing;
                        break;
                    default:
                        x = (bits & 0x1FFu) / Div9 - 1f;
                        y = ((bits >> 9) & 0x3FFu) / Div10 - 1f;
                        z = (bits >> 19) / Div10 - 1f;
                        sum = x * x + y * y + z * z;
                        remaining = 1.0f - sum;
                        missing = remaining > 0f ? MathF.Sqrt(remaining) : 0f;
                        w = (flags & 4u) != 0u ? -missing : missing;
                        break;
                }

                Unsafe.Add(ref dstRef, i) = new Quaternion(x, y, z, w);
            }

            return data;
        }
    }

    public sealed class CompressedAnimationCurve
    {
        public string m_Path = string.Empty;
        public PackedIntVector m_Times = new();
        public PackedQuatVector m_Values = new();
        public PackedFloatVector m_Slopes = new();
        public int m_PreInfinity;
        public int m_PostInfinity;

        internal CompressedAnimationCurve() { }

        public CompressedAnimationCurve(ObjectReader reader)
        {
            m_Path = reader.ReadAlignedStringInterned(SessionStringCategory.BoneName);
            m_Times = new PackedIntVector(reader);
            m_Values = new PackedQuatVector(reader);
            m_Slopes = new PackedFloatVector(reader);
            m_PreInfinity = reader.ReadInt32();
            m_PostInfinity = reader.ReadInt32();
            ValidateZeroBitTimes();
        }

        internal void ValidateZeroBitTimes()
        {
            if (m_Times.m_BitSize == 0 && m_Times.m_NumItems > 1u)
            {
                ulong backedQuatCount = m_Values.m_Data != null ? (ulong)m_Values.m_Data.Length / 4UL : 0UL;
                ulong allowed = Math.Min((ulong)m_Values.m_NumItems, backedQuatCount);
                if (m_Times.m_NumItems > allowed)
                {
                    throw new InvalidDataException($"Zero-bit compressed animation time count ({m_Times.m_NumItems}) exceeds backed quaternion sample count ({allowed}).");
                }
            }
        }
    }

    public sealed class Vector3Curve
    {
        public AnimationCurve<Vector3> curve = new();
        public string path = string.Empty;

        internal Vector3Curve() { }

        public Vector3Curve(ObjectReader reader)
        {
            curve = new AnimationCurve<Vector3>(reader, reader.ReadVector3);
            path = reader.ReadAlignedStringInterned(SessionStringCategory.BoneName);
        }
    }

    public sealed class FloatCurve
    {
        public AnimationCurve<float> curve = new();
        public string attribute = string.Empty;
        public string path = string.Empty;
        public ClassIDType classID;
        public PPtr<MonoScript> script;
        public int flags;

        internal FloatCurve(SerializedFile assetsFile)
        {
            script = new PPtr<MonoScript>(0, 0, assetsFile);
        }

        public FloatCurve(ObjectReader reader)
        {
            var version = reader.version;
            curve = new AnimationCurve<float>(reader, reader.ReadSingle);
            attribute = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
            path = reader.ReadAlignedStringInterned(SessionStringCategory.BoneName);
            classID = (ClassIDType)reader.ReadInt32();
            script = new PPtr<MonoScript>(reader);
            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 2)) //2022.2 and up
            {
                flags = reader.ReadInt32();
            }
        }
    }

    public sealed class PPtrKeyframe
    {
        public float time;
        public PPtr<Object> value;

        public PPtrKeyframe(float time, PPtr<Object> value)
        {
            this.time = time;
            this.value = value;
        }

        public PPtrKeyframe(ObjectReader reader)
        {
            time = reader.ReadSingle();
            value = new PPtr<Object>(reader);
        }
    }

    public sealed class DiscreteCurve
    {
        public (float Time, int Value)[] Keys { get; }
        public string Attribute { get; }
        public string Path { get; }
        public ClassIDType ClassId { get; }
        public PPtr<MonoScript> Script { get; }
        public int Flags { get; }

        internal DiscreteCurve(ObjectReader reader)
        {
            int count = reader.ReadInt32();
            reader.CheckArrayLength(count, 8);
            Keys = new (float, int)[count];
            for (int i = 0; i < count; i++) Keys[i] = (reader.ReadSingle(), reader.ReadInt32());
            Attribute = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
            Path = reader.ReadAlignedStringInterned(SessionStringCategory.BoneName);
            ClassId = (ClassIDType)reader.ReadInt32();
            Script = new PPtr<MonoScript>(reader);
            Flags = reader.ReadInt32();
        }
    }

    public sealed class PPtrCurve
    {
        public PPtrKeyframe[] curve = Array.Empty<PPtrKeyframe>();
        public string attribute = string.Empty;
        public string path = string.Empty;
        public int classID;
        public PPtr<MonoScript>? script;
        public int flags;

        public PPtrCurve() { }

        public PPtrCurve(ObjectReader reader)
        {
            var version = reader.version;
            int numCurves = reader.ReadInt32();
            reader.CheckArrayLength(numCurves);
            curve = new PPtrKeyframe[numCurves];
            for (int i = 0; i < numCurves; i++)
            {
                curve[i] = new PPtrKeyframe(reader);
            }

            attribute = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
            path = reader.ReadAlignedStringInterned(SessionStringCategory.BoneName);
            classID = reader.ReadInt32();
            script = new PPtr<MonoScript>(reader);
            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 2)) //2022.2 and up
            {
                flags = reader.ReadInt32();
            }
        }
    }

    public sealed class AABB
    {
        public Vector3 m_Center;
        public Vector3 m_Extent;

        public AABB() { }

        public AABB(ObjectReader reader)
        {
            m_Center = reader.ReadVector3();
            m_Extent = reader.ReadVector3();
        }
    }

    public sealed class XForm
    {
        public Vector3 t;
        public Quaternion q;
        public Vector3 s;

        internal XForm() { }

        public XForm(ObjectReader reader)
        {
            var version = reader.version;
            t = version[0] > 5 || (version[0] == 5 && version[1] >= 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4();//5.4 and up
            q = reader.ReadQuaternion();
            s = version[0] > 5 || (version[0] == 5 && version[1] >= 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4();//5.4 and up
        }

        internal XForm(MuscleClipBlobReader reader)
        {
            t = (Vector3)reader.ReadVector4();
            q = reader.ReadQuaternion();
            s = (Vector3)reader.ReadVector4();
        }
    }

    public sealed class HandPose
    {
        public XForm m_GrabX = new();
        public float[] m_DoFArray = Array.Empty<float>();
        public float m_Override;
        public float m_CloseOpen;
        public float m_InOut;
        public float m_Grab;

        internal HandPose() { }

        public HandPose(ObjectReader reader)
        {
            m_GrabX = new XForm(reader);
            m_DoFArray = reader.ReadSingleArray();
            m_Override = reader.ReadSingle();
            m_CloseOpen = reader.ReadSingle();
            m_InOut = reader.ReadSingle();
            m_Grab = reader.ReadSingle();
        }

        internal HandPose(MuscleClipBlobReader reader)
        {
            m_GrabX = new XForm(reader);
            m_DoFArray = reader.ReadSingleArray(20);
            m_Override = reader.ReadSingle();
            m_CloseOpen = reader.ReadSingle();
            m_InOut = reader.ReadSingle();
            m_Grab = reader.ReadSingle();
        }
    }

    public sealed class HumanGoal
    {
        public XForm m_X = new();
        public float m_WeightT;
        public float m_WeightR;
        public Vector3 m_HintT;
        public float m_HintWeightT;

        internal HumanGoal() { }

        public HumanGoal(ObjectReader reader)
        {
            var version = reader.version;
            m_X = new XForm(reader);
            m_WeightT = reader.ReadSingle();
            m_WeightR = reader.ReadSingle();
            if (version[0] >= 5)//5.0 and up
            {
                m_HintT = version[0] > 5 || (version[0] == 5 && version[1] >= 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4();//5.4 and up
                m_HintWeightT = reader.ReadSingle();
            }
        }

        internal HumanGoal(MuscleClipBlobReader reader)
        {
            m_X = new XForm(reader);
            m_WeightT = reader.ReadSingle();
            m_WeightR = reader.ReadSingle();
            reader.AlignStream(16);
            m_HintT = (Vector3)reader.ReadVector4();
            m_HintWeightT = reader.ReadSingle();
            reader.AlignStream(16);
        }
    }

    public sealed class HumanPose
    {
        public XForm m_RootX = new();
        public Vector3 m_LookAtPosition;
        public Vector4 m_LookAtWeight;
        public HumanGoal[] m_GoalArray = Array.Empty<HumanGoal>();
        public HandPose m_LeftHandPose = new();
        public HandPose m_RightHandPose = new();
        public float[] m_DoFArray = Array.Empty<float>();
        public Vector3[] m_TDoFArray = Array.Empty<Vector3>();

        internal HumanPose() { }

        public HumanPose(ObjectReader reader)
        {
            var version = reader.version;
            m_RootX = new XForm(reader);
            m_LookAtPosition = version[0] > 5 || (version[0] == 5 && version[1] >= 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4();//5.4 and up
            m_LookAtWeight = reader.ReadVector4();

            int numGoals = reader.ReadInt32();
            reader.CheckArrayLength(numGoals);
            m_GoalArray = new HumanGoal[numGoals];
            for (int i = 0; i < numGoals; i++)
            {
                m_GoalArray[i] = new HumanGoal(reader);
            }

            m_LeftHandPose = new HandPose(reader);
            m_RightHandPose = new HandPose(reader);

            m_DoFArray = reader.ReadSingleArray();

            if (version[0] > 5 || (version[0] == 5 && version[1] >= 2))//5.2 and up
            {
                int numTDof = reader.ReadInt32();
                reader.CheckArrayLength(numTDof);
                m_TDoFArray = new Vector3[numTDof];
                for (int i = 0; i < numTDof; i++)
                {
                    m_TDoFArray[i] = version[0] > 5 || (version[0] == 5 && version[1] >= 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4();//5.4 and up
                }
            }
        }

        internal HumanPose(MuscleClipBlobReader reader)
        {
            m_RootX = new XForm(reader);
            m_LookAtPosition = (Vector3)reader.ReadVector4();
            m_LookAtWeight = reader.ReadVector4();
            m_GoalArray = new HumanGoal[4];
            for (int i = 0; i < m_GoalArray.Length; i++) m_GoalArray[i] = new HumanGoal(reader);
            m_LeftHandPose = new HandPose(reader);
            m_RightHandPose = new HandPose(reader);
            m_DoFArray = reader.ReadSingleArray(55);
            reader.AlignStream(16);
            m_TDoFArray = new Vector3[21];
            for (int i = 0; i < m_TDoFArray.Length; i++) m_TDoFArray[i] = (Vector3)reader.ReadVector4();
        }
    }

    public sealed class StreamedClip
    {
        public uint[] data = Array.Empty<uint>();
        public uint curveCount;
        public ushort discreteCurveCount;

        internal StreamedClip() { }

        internal StreamedClip(MuscleClipBlobReader reader)
        {
            data = reader.ReadRelativeArray(4, reader.ReadUInt32Array);
            curveCount = reader.ReadUInt16();
            discreteCurveCount = reader.ReadUInt16();
            reader.AlignStream(8);
        }

        public StreamedClip(ObjectReader reader)
        {
            data = reader.ReadUInt32Array();
            if (reader.IsTuanjie)
            {
                curveCount = reader.ReadUInt16();
                discreteCurveCount = reader.ReadUInt16();
            }
            else
            {
                curveCount = reader.ReadUInt32();
            }
        }

        public readonly struct StreamedFrameHeader
        {
            public readonly float Time;
            public readonly int KeyOffset;
            public readonly int KeyCount;

            public StreamedFrameHeader(float time, int keyOffset, int keyCount)
            {
                Time = time;
                KeyOffset = keyOffset;
                KeyCount = keyCount;
            }
        }

        /// <summary>
        /// Validates the raw uint[] frame layout in a single O(frameCount) header-jump pass with zero allocations.
        /// Returns false if data is null, empty, truncated, or contains negative key counts.
        /// </summary>
        public bool TryValidateFrameLayout(out int frameCount)
        {
            frameCount = 0;
            var raw = data;
            if (raw == null || raw.Length == 0)
            {
                return false;
            }

            int len = raw.Length;
            int pos = 0;
            int count = 0;
            while (pos < len)
            {
                if (len - pos < 2)
                {
                    frameCount = 0;
                    return false;
                }

                int numKeys = unchecked((int)raw[pos + 1]);
                if (numKeys < 0)
                {
                    frameCount = 0;
                    return false;
                }

                long nextPosLong = (long)pos + 2L + (long)numKeys * 5L;
                if (nextPosLong > len)
                {
                    frameCount = 0;
                    return false;
                }

                pos = (int)nextPosLong;
                count++;
            }

            frameCount = count;
            return count > 0;
        }

        /// <summary>
        /// Reads the next frame header directly from raw uint[] data with zero heap allocations.
        /// Each key k in [0, header.KeyCount) lives at raw[header.KeyOffset + k * 5 .. +4]:
        /// (int curveIndex, float c0, float c1, float c2/outSlope, float c3/value).
        /// </summary>
        public bool TryReadNextFrame(ref int pos, out StreamedFrameHeader header)
        {
            var raw = data;
            if (raw == null || (uint)pos >= (uint)raw.Length || raw.Length - pos < 2)
            {
                header = default;
                return false;
            }

            float time = BitConverter.UInt32BitsToSingle(raw[pos]);
            int numKeys = unchecked((int)raw[pos + 1]);
            if (numKeys < 0)
            {
                header = default;
                return false;
            }

            long nextPosLong = (long)pos + 2L + (long)numKeys * 5L;
            if (nextPosLong > raw.Length)
            {
                header = default;
                return false;
            }

            header = new StreamedFrameHeader(time, pos + 2, numKeys);
            pos = (int)nextPosLong;
            return true;
        }

        /// <summary>
        /// Computes the inSlope of the next keyframe directly from the previous key's cubic coefficients
        /// without allocating StreamedCurveKey or float[4]. Bit-exact parity with StreamedCurveKey.CalculateNextInSlope.
        /// </summary>
        public static float CalculateNextInSlope(
            float prevC0,
            float prevC1,
            float prevOutSlope,
            float prevValue,
            float dx,
            float nextValue)
        {
            // Stepped
            if (prevC0 == 0f && prevC1 == 0f && prevOutSlope == 0f)
            {
                return float.PositiveInfinity;
            }

            dx = Math.Max(dx, 0.0001f);
            var dy = nextValue - prevValue;
            var length = 1.0f / (dx * dx);
            var d1 = prevOutSlope * dx;
            var d2 = dy + dy + dy - d1 - d1 - prevC1 / length;
            return d2 / dx;
        }

        public sealed class StreamedCurveKey
        {
            public int index;
            public float[] coeff;

            public float value;
            public float outSlope;
            public float inSlope;

            public StreamedCurveKey(BinaryReader reader)
            {
                index = reader.ReadInt32();
                coeff = reader.ReadSingleArray(4);

                outSlope = coeff[2];
                value = coeff[3];
            }

            public float CalculateNextInSlope(float dx, StreamedCurveKey rhs)
            {
                return StreamedClip.CalculateNextInSlope(coeff[0], coeff[1], outSlope, value, dx, rhs.value);
            }
        }

        public sealed class StreamedFrame
        {
            public float time;
            public StreamedCurveKey[] keyList;

            public StreamedFrame(BinaryReader reader)
            {
                time = reader.ReadSingle();

                int numKeys = reader.ReadInt32();
                reader.CheckArrayLength(numKeys);
                keyList = new StreamedCurveKey[numKeys];
                for (int i = 0; i < numKeys; i++)
                {
                    keyList[i] = new StreamedCurveKey(reader);
                }
            }
        }

        public List<StreamedFrame> ReadData()
        {
            var frameList = new List<StreamedFrame>();
            var buffer = new byte[data.Length * 4];
            Buffer.BlockCopy(data, 0, buffer, 0, buffer.Length);
            using (var reader = new BinaryReader(new ReadOnlyMemoryStream(buffer)))
            {
                while (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    frameList.Add(new StreamedFrame(reader));
                }
            }

            // Track the most recent keyframe per curve index in O(totalKeys) instead of O(frames^2 * keys)
            if (frameList.Count > 3)
            {
                var lastKeyByIndex = new Dictionary<int, (float Time, StreamedCurveKey Key)>();
                int seedFrames = Math.Min(2, frameList.Count);
                for (int f = 0; f < seedFrames; f++)
                {
                    var seedFrame = frameList[f];
                    for (int k = seedFrame.keyList.Length - 1; k >= 0; k--)
                    {
                        var ck = seedFrame.keyList[k];
                        lastKeyByIndex[ck.index] = (seedFrame.time, ck);
                    }
                }

                for (int frameIndex = 2; frameIndex < frameList.Count - 1; frameIndex++)
                {
                    var frame = frameList[frameIndex];
                    var keys = frame.keyList;
                    for (int k = 0; k < keys.Length; k++)
                    {
                        var curveKey = keys[k];
                        if (lastKeyByIndex.TryGetValue(curveKey.index, out var prev))
                        {
                            curveKey.inSlope = prev.Key.CalculateNextInSlope(frame.time - prev.Time, curveKey);
                        }
                    }

                    // Walk backwards so the first key for a duplicate curve index in this frame wins (matching FirstOrDefault).
                    for (int k = keys.Length - 1; k >= 0; k--)
                    {
                        var ck = keys[k];
                        lastKeyByIndex[ck.index] = (frame.time, ck);
                    }
                }
            }
            return frameList;
        }
    }

    public sealed class DenseClip
    {
        public int m_FrameCount;
        public uint m_CurveCount;
        public float m_SampleRate;
        public float m_BeginTime;
        public float[] m_SampleArray;

        public DenseClip()
        {
            m_SampleArray = Array.Empty<float>();
        }

        public DenseClip(ObjectReader reader)
        {
            m_FrameCount = reader.ReadInt32();
            m_CurveCount = reader.ReadUInt32();
            m_SampleRate = reader.ReadSingle();
            m_BeginTime = reader.ReadSingle();
            m_SampleArray = reader.ReadSingleArray();
        }

        internal DenseClip(MuscleClipBlobReader reader)
        {
            m_FrameCount = reader.ReadInt32();
            m_CurveCount = reader.ReadUInt32();
            m_SampleRate = reader.ReadSingle();
            m_BeginTime = reader.ReadSingle();
            m_SampleArray = reader.ReadRelativeArray(4, reader.ReadSingleArray);
        }
    }

    public sealed class ConstantClip
    {
        public float[] data = Array.Empty<float>();

        internal ConstantClip() { }

        public ConstantClip(ObjectReader reader)
        {
            data = reader.ReadSingleArray();
        }

        internal ConstantClip(MuscleClipBlobReader reader)
        {
            data = reader.ReadRelativeArray(4, reader.ReadSingleArray);
        }
    }

    public sealed class ValueConstant
    {
        public uint m_ID;
        public uint m_TypeID;
        public uint m_Type;
        public uint m_Index;

        internal ValueConstant() { }

        public ValueConstant(ObjectReader reader)
        {
            var version = reader.version;
            m_ID = reader.ReadUInt32();
            if (version[0] < 5 || (version[0] == 5 && version[1] < 5))//5.5 down
            {
                m_TypeID = reader.ReadUInt32();
            }
            m_Type = reader.ReadUInt32();
            m_Index = reader.ReadUInt32();
        }
    }

    public sealed class ValueArrayConstant
    {
        public ValueConstant[] m_ValueArray = Array.Empty<ValueConstant>();

        internal ValueArrayConstant() { }

        public ValueArrayConstant(ObjectReader reader)
        {
            int numVals = reader.ReadInt32();
            reader.CheckArrayLength(numVals);
            m_ValueArray = new ValueConstant[numVals];
            for (int i = 0; i < numVals; i++)
            {
                m_ValueArray[i] = new ValueConstant(reader);
            }
        }
    }

    public sealed class Clip
    {
        public StreamedClip m_StreamedClip = new();
        public DenseClip m_DenseClip = new();
        public ConstantClip? m_ConstantClip;
        public ValueArrayConstant? m_Binding;
        public TuanjieAclClipData? m_ACLClip;
        public TuanjieAclDecodedClip? DecodedAclClip { get; private set; }
        public string? AclDecodeDiagnostic { get; private set; }

        internal Clip() { }

        public Clip(ObjectReader reader)
        {
            var version = reader.version;
            m_StreamedClip = new StreamedClip(reader);
            m_DenseClip = new DenseClip(reader);
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                m_ConstantClip = new ConstantClip(reader);
            }
            if (reader.IsTuanjie)
            {
                // Tuanjie ACLClip m_ACLClip
                uint aclFrameCount = reader.ReadUInt32();
                uint aclBoneCount = reader.ReadUInt32();
                float aclSampleRate = reader.ReadSingle();
                uint aclCurveCount = reader.ReadUInt32();
                float aclBeginTime = reader.ReadSingle();
                byte[] aclTracks = reader.ReadUInt8Array();
                reader.AlignStream();
                uint[] aclDecoderMap = reader.ReadUInt32Array();
                bool aclFastMode = reader.ReadBoolean();
                reader.AlignStream();

                if (aclTracks.Length > 0 || aclFrameCount > 0 || aclBoneCount > 0 || aclCurveCount > 0 || aclDecoderMap.Length > 0)
                {
                    m_ACLClip = new TuanjieAclClipData
                    {
                        FrameCount = aclFrameCount,
                        BoneCount = aclBoneCount,
                        SampleRate = aclSampleRate,
                        CurveCount = aclCurveCount,
                        BeginTime = aclBeginTime,
                        Tracks = aclTracks,
                        DecoderMap = aclDecoderMap,
                        UseFastSampleMode = aclFastMode
                    };
                }
            }
            if (version[0] < 2018 || (version[0] == 2018 && version[1] < 3)) //2018.3 down
            {
                m_Binding = new ValueArrayConstant(reader);
            }
        }

        public bool TryEnsureAclDecoded(SerializedFile? sourceFile = null)
        {
            if (DecodedAclClip != null)
            {
                return true;
            }
            if (m_ACLClip == null || !m_ACLClip.HasPayload)
            {
                return false;
            }

            if (TuanjieAclClipDecoder.TryDecodeToDenseClip(m_ACLClip, out var dense, out var decoded, out var diag, sourceFile)
                && dense != null
                && decoded != null)
            {
                DecodedAclClip = decoded;
                AclDecodeDiagnostic = null;
                if (m_DenseClip == null || m_DenseClip.m_FrameCount == 0 || m_DenseClip.m_SampleArray.Length == 0)
                {
                    m_DenseClip = dense;
                }
                return true;
            }

            AclDecodeDiagnostic = diag;
            return false;
        }

        internal Clip(MuscleClipBlobReader reader)
        {
            m_StreamedClip = new StreamedClip(reader);
            m_DenseClip = new DenseClip(reader);
            m_ConstantClip = new ConstantClip(reader);
        }

        public AnimationClipBindingConstant ConvertValueArrayToGenericBinding()
        {
            var bindings = new AnimationClipBindingConstant();
            var genericBindings = new List<GenericBinding>();
            var values = m_Binding;
            if (values != null)
            {
                for (int i = 0; i < values.m_ValueArray.Length;)
                {
                    var curveID = values.m_ValueArray[i].m_ID;
                    var curveTypeID = values.m_ValueArray[i].m_TypeID;
                    var binding = new GenericBinding();
                    genericBindings.Add(binding);
                    if (curveTypeID == 4174552735) //CRC(PositionX))
                    {
                        binding.path = curveID;
                        binding.attribute = 1; //kBindTransformPosition
                        binding.typeID = ClassIDType.Transform;
                        i += 3;
                    }
                    else if (curveTypeID == 2211994246) //CRC(QuaternionX))
                    {
                        binding.path = curveID;
                        binding.attribute = 2; //kBindTransformRotation
                        binding.typeID = ClassIDType.Transform;
                        i += 4;
                    }
                    else if (curveTypeID == 1512518241) //CRC(ScaleX))
                    {
                        binding.path = curveID;
                        binding.attribute = 3; //kBindTransformScale
                        binding.typeID = ClassIDType.Transform;
                        i += 3;
                    }
                    else
                    {
                        binding.typeID = ClassIDType.Animator;
                        binding.path = 0;
                        binding.attribute = curveID;
                        i++;
                    }
                }
            }
            bindings.genericBindings = genericBindings.ToArray();
            return bindings;
        }
    }

    public sealed class ValueDelta
    {
        public float m_Start;
        public float m_Stop;

        internal ValueDelta() { }

        public ValueDelta(ObjectReader reader)
        {
            m_Start = reader.ReadSingle();
            m_Stop = reader.ReadSingle();
        }

        internal ValueDelta(MuscleClipBlobReader reader)
        {
            m_Start = reader.ReadSingle();
            m_Stop = reader.ReadSingle();
        }
    }

    public sealed class ClipMuscleConstant
    {
        public HumanPose m_DeltaPose = new();
        public XForm m_StartX = new();
        public XForm? m_StopX;
        public XForm m_LeftFootStartX = new();
        public XForm m_RightFootStartX = new();
        public XForm? m_MotionStartX;
        public XForm? m_MotionStopX;
        public Vector3 m_AverageSpeed;
        public Clip m_Clip = new();
        public float m_StartTime;
        public float m_StopTime;
        public float m_OrientationOffsetY;
        public float m_Level;
        public float m_CycleOffset;
        public float m_AverageAngularSpeed;
        public int[] m_IndexArray = Array.Empty<int>();
        public ValueDelta[] m_ValueArrayDelta = Array.Empty<ValueDelta>();
        public float[] m_ValueArrayReferencePose = Array.Empty<float>();
        public bool m_Mirror;
        public bool m_LockToRoot;
        public bool m_LoopTime;
        public bool m_LoopBlend;
        public bool m_LoopBlendOrientation;
        public bool m_LoopBlendPositionY;
        public bool m_LoopBlendPositionXZ;
        public bool m_StartAtOrigin;
        public bool m_KeepOriginalOrientation;
        public bool m_KeepOriginalPositionY;
        public bool m_KeepOriginalPositionXZ;
        public bool m_HeightFromFeet;
        public int m_AdditiveType;
        public int m_BasePoseType;

        internal sealed class CurveSlotMapCache
        {
            public readonly int[] Source;
            public readonly Dictionary<int, int> Map;

            public CurveSlotMapCache(int[] source, Dictionary<int, int> map)
            {
                Source = source;
                Map = map;
            }
        }

        internal volatile CurveSlotMapCache? _curveSlotMapCache;

        internal ClipMuscleConstant() { }

        public ClipMuscleConstant(ObjectReader reader)
        {
            var version = reader.version;
            m_DeltaPose = new HumanPose(reader);
            m_StartX = new XForm(reader);
            if (version[0] > 5 || (version[0] == 5 && version[1] >= 5))//5.5 and up
            {
                m_StopX = new XForm(reader);
            }
            m_LeftFootStartX = new XForm(reader);
            m_RightFootStartX = new XForm(reader);
            if (version[0] < 5)//5.0 down
            {
                m_MotionStartX = new XForm(reader);
                m_MotionStopX = new XForm(reader);
            }
            m_AverageSpeed = version[0] > 5 || (version[0] == 5 && version[1] >= 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4();//5.4 and up
            m_Clip = new Clip(reader);
            m_StartTime = reader.ReadSingle();
            m_StopTime = reader.ReadSingle();
            m_OrientationOffsetY = reader.ReadSingle();
            m_Level = reader.ReadSingle();
            m_CycleOffset = reader.ReadSingle();
            m_AverageAngularSpeed = reader.ReadSingle();

            m_IndexArray = reader.ReadInt32Array();
            if (version[0] < 4 || (version[0] == 4 && version[1] < 3)) //4.3 down
            {
                var m_AdditionalCurveIndexArray = reader.ReadInt32Array();
            }
            int numDeltas = reader.ReadInt32();
            reader.CheckArrayLength(numDeltas);
            m_ValueArrayDelta = new ValueDelta[numDeltas];
            for (int i = 0; i < numDeltas; i++)
            {
                m_ValueArrayDelta[i] = new ValueDelta(reader);
            }
            if (version[0] > 5 || (version[0] == 5 && version[1] >= 3))//5.3 and up
            {
                m_ValueArrayReferencePose = reader.ReadSingleArray();
            }

            m_Mirror = reader.ReadBoolean();
            if (reader.IsTuanjie)
            {
                m_LockToRoot = reader.ReadBoolean();
            }
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                m_LoopTime = reader.ReadBoolean();
            }
            m_LoopBlend = reader.ReadBoolean();
            m_LoopBlendOrientation = reader.ReadBoolean();
            m_LoopBlendPositionY = reader.ReadBoolean();
            m_LoopBlendPositionXZ = reader.ReadBoolean();
            if (version[0] > 5 || (version[0] == 5 && version[1] >= 5))//5.5 and up
            {
                m_StartAtOrigin = reader.ReadBoolean();
            }
            m_KeepOriginalOrientation = reader.ReadBoolean();
            m_KeepOriginalPositionY = reader.ReadBoolean();
            m_KeepOriginalPositionXZ = reader.ReadBoolean();
            m_HeightFromFeet = reader.ReadBoolean();
            if (reader.IsTuanjie)
            {
                m_AdditiveType = reader.ReadInt32();
                m_BasePoseType = reader.ReadInt32();
            }
            reader.AlignStream();
        }

        internal ClipMuscleConstant(MuscleClipBlobReader reader)
        {
            m_DeltaPose = new HumanPose(reader);
            m_StartX = new XForm(reader);
            m_StopX = new XForm(reader);
            m_LeftFootStartX = new XForm(reader);
            m_RightFootStartX = new XForm(reader);
            m_AverageSpeed = (Vector3)reader.ReadVector4();
            m_Clip = reader.ReadRelative(() => new Clip(reader), 72);
            m_StartTime = reader.ReadSingle();
            m_StopTime = reader.ReadSingle();
            m_OrientationOffsetY = reader.ReadSingle();
            m_Level = reader.ReadSingle();
            m_CycleOffset = reader.ReadSingle();
            m_AverageAngularSpeed = reader.ReadSingle();
            m_IndexArray = reader.ReadInt32Array(200);
            m_ValueArrayDelta = reader.ReadRelativeArray(8, count =>
            {
                var values = new ValueDelta[count];
                for (int i = 0; i < count; i++) values[i] = new ValueDelta(reader);
                return values;
            });
            m_ValueArrayReferencePose = reader.ReadRelativeArray(4, reader.ReadSingleArray);
            m_Mirror = reader.ReadBoolean();
            m_LoopTime = reader.ReadBoolean();
            m_LoopBlend = reader.ReadBoolean();
            m_LoopBlendOrientation = reader.ReadBoolean();
            m_LoopBlendPositionY = reader.ReadBoolean();
            m_LoopBlendPositionXZ = reader.ReadBoolean();
            m_StartAtOrigin = reader.ReadBoolean();
            m_KeepOriginalOrientation = reader.ReadBoolean();
            m_KeepOriginalPositionY = reader.ReadBoolean();
            m_KeepOriginalPositionXZ = reader.ReadBoolean();
            m_HeightFromFeet = reader.ReadBoolean();
        }
    }

    public sealed class GenericBinding
    {
        public uint path;
        public uint attribute;
        public PPtr<Object>? script;
        public ClassIDType typeID;
        public byte customType;
        public byte isPPtrCurve;
        public byte isIntCurve;
        public byte isSerializeReferenceCurve;
        public ushort metaData;

        public GenericBinding() { }

        public GenericBinding(ObjectReader reader)
        {
            var version = reader.version;
            path = reader.ReadUInt32();
            attribute = reader.ReadUInt32();
            script = new PPtr<Object>(reader);
            if (version[0] > 5 || (version[0] == 5 && version[1] >= 6)) //5.6 and up
            {
                typeID = (ClassIDType)reader.ReadInt32();
            }
            else
            {
                typeID = (ClassIDType)reader.ReadUInt16();
            }
            customType = reader.ReadByte();
            isPPtrCurve = reader.ReadByte();
            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 1)) //2022.1 and up
            {
                isIntCurve = reader.ReadByte();
            }
            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 2)) //2022.2 and up
            {
                isSerializeReferenceCurve = reader.ReadByte();
            }
            if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 5)) //6000.5 and up
            {
                metaData = reader.ReadUInt16();
            }
            reader.AlignStream();
        }
    }

    public sealed class AnimationClipBindingConstant
    {
        public GenericBinding[] genericBindings = Array.Empty<GenericBinding>();
        public PPtr<Object>[] pptrCurveMapping = Array.Empty<PPtr<Object>>();
        private volatile BindingLookupTable? _lookupCache;

        public sealed class BindingLookupTable
        {
            private const int DirectTableMaxSlots = 262_144;
            internal readonly GenericBinding[] Source;
            private readonly int[] _startSlots;
            private readonly byte[] _widths;
            private readonly int[]? _slotToBindingIndex;

            public int BindingCount => Source.Length;
            public int TotalSlots { get; }

            internal BindingLookupTable(GenericBinding[] bindings)
            {
                Source = bindings;
                int count = bindings.Length;
                _startSlots = new int[count];
                _widths = new byte[count];
                int slotCursor = 0;
                for (int i = 0; i < count; i++)
                {
                    _startSlots[i] = slotCursor;
                    byte width = (byte)GetBindingCurveWidth(bindings[i]);
                    _widths[i] = width;
                    slotCursor += width;
                }

                TotalSlots = slotCursor;
                if (slotCursor > 0 && slotCursor <= DirectTableMaxSlots)
                {
                    var map = new int[slotCursor];
                    for (int i = 0; i < count; i++)
                    {
                        int start = _startSlots[i];
                        int width = _widths[i];
                        for (int c = 0; c < width; c++)
                        {
                            map[start + c] = i;
                        }
                    }

                    _slotToBindingIndex = map;
                }
            }

            public int GetStartSlot(int bindingIndex) => _startSlots[bindingIndex];

            public int GetWidth(int bindingIndex) => _widths[bindingIndex];

            public GenericBinding GetBinding(int bindingIndex) => Source[bindingIndex];

            public int FindBindingIndex(int curveSlot)
            {
                if ((uint)curveSlot >= (uint)TotalSlots)
                {
                    return -1;
                }

                var direct = _slotToBindingIndex;
                if (direct != null)
                {
                    return direct[curveSlot];
                }

                int lo = 0;
                int hi = Source.Length - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >>> 1;
                    int start = _startSlots[mid];
                    if (curveSlot < start)
                    {
                        hi = mid - 1;
                    }
                    else if (curveSlot >= start + _widths[mid])
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        return mid;
                    }
                }

                return -1;
            }

            public GenericBinding? FindBinding(int curveSlot)
            {
                int idx = FindBindingIndex(curveSlot);
                return idx >= 0 ? Source[idx] : null;
            }
        }

        public static int GetBindingCurveWidth(GenericBinding? binding)
        {
            if (binding == null || binding.typeID != ClassIDType.Transform)
            {
                return 1;
            }

            return binding.attribute switch
            {
                1 => 3, // kBindTransformPosition
                2 => 4, // kBindTransformRotation
                3 => 3, // kBindTransformScale
                4 => 3, // kBindTransformEuler
                _ => 1
            };
        }

        public AnimationClipBindingConstant() { }

        public AnimationClipBindingConstant(ObjectReader reader)
        {
            int numBindings = reader.ReadInt32();
            reader.CheckArrayLength(numBindings);
            genericBindings = new GenericBinding[numBindings];
            for (int i = 0; i < numBindings; i++)
            {
                genericBindings[i] = new GenericBinding(reader);
            }

            int numMappings = reader.ReadInt32();
            reader.CheckArrayLength(numMappings);
            pptrCurveMapping = new PPtr<Object>[numMappings];
            for (int i = 0; i < numMappings; i++)
            {
                pptrCurveMapping[i] = new PPtr<Object>(reader);
            }
        }

        public BindingLookupTable BuildBindingLookup()
        {
            var bindings = genericBindings ?? Array.Empty<GenericBinding>();
            var cache = _lookupCache;
            if (cache != null && ReferenceEquals(cache.Source, bindings))
            {
                return cache;
            }

            var table = new BindingLookupTable(bindings);
            _lookupCache = table;
            return table;
        }

        public GenericBinding? FindBinding(int index)
        {
            var bindings = genericBindings;
            if (bindings == null || bindings.Length == 0)
            {
                return null;
            }

            var cache = _lookupCache;
            if (cache == null || !ReferenceEquals(cache.Source, bindings))
            {
                cache = new BindingLookupTable(bindings);
                _lookupCache = cache;
            }

            return cache.FindBinding(index);
        }
    }

    public sealed class AnimationEvent
    {
        public float time;
        public string functionName = string.Empty;
        public string data = string.Empty;
        public PPtr<Object> objectReferenceParameter;
        public float floatParameter;
        public int intParameter;
        public int messageOptions;

        internal AnimationEvent(SerializedFile assetsFile)
        {
            objectReferenceParameter = new PPtr<Object>(0, 0, assetsFile);
        }

        public AnimationEvent(ObjectReader reader)
        {
            var version = reader.version;

            time = reader.ReadSingle();
            functionName = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
            data = reader.ReadAlignedStringInterned(SessionStringCategory.General);
            objectReferenceParameter = new PPtr<Object>(reader);
            floatParameter = reader.ReadSingle();
            if (version[0] >= 3) //3 and up
            {
                intParameter = reader.ReadInt32();
            }
            messageOptions = reader.ReadInt32();
        }
    }

    public sealed class TuanjieAnimationInterval
    {
        public string name;
        public float startTime;
        public float endTime;
        public int motionWarpModifierType;
        public Vector3 positionOffset;
        public Vector3 rotationOffset;
        public float scale;
        public float maxWarpPositionSpeedRatio;
        public float softStopRadius;
        public float maxWarpRotationSpeed;
        public int rotationType;
        public int rotationStepType;
        public bool warpPosition;
        public bool warpPositionXAxis;
        public bool warpPositionYAxis;
        public bool warpPositionZAxis;
        public bool warpRotation;
        public bool warpRotationXAxis;
        public bool warpRotationYAxis;
        public bool warpRotationZAxis;

        public TuanjieAnimationInterval(ObjectReader reader)
        {
            name = reader.ReadAlignedStringInterned(SessionStringCategory.AssetName);
            startTime = reader.ReadSingle();
            endTime = reader.ReadSingle();
            motionWarpModifierType = reader.ReadInt32();
            positionOffset = reader.ReadVector3();
            rotationOffset = reader.ReadVector3();
            scale = reader.ReadSingle();
            maxWarpPositionSpeedRatio = reader.ReadSingle();
            softStopRadius = reader.ReadSingle();
            maxWarpRotationSpeed = reader.ReadSingle();
            rotationType = reader.ReadInt32();
            rotationStepType = reader.ReadInt32();
            warpPosition = reader.ReadBoolean();
            warpPositionXAxis = reader.ReadBoolean();
            warpPositionYAxis = reader.ReadBoolean();
            warpPositionZAxis = reader.ReadBoolean();
            warpRotation = reader.ReadBoolean();
            warpRotationXAxis = reader.ReadBoolean();
            warpRotationYAxis = reader.ReadBoolean();
            warpRotationZAxis = reader.ReadBoolean();
        }
    }

    public enum AnimationType
    {
        Legacy = 1,
        Generic = 2,
        Humanoid = 3
    };

    /// <summary>
    /// Clean-room, zero-intermediate-allocation decoder for nibble-quantized dense animation clips.
    /// Extracts <c>bitWidth</c>-bit quantized samples (4..32 bits, multiple of 4) directly from a packed
    /// byte span and uniformly dequantizes them into <c>[-factor, +factor]</c> across position, rotation,
    /// euler, scale, and generic/float curve channels.
    /// </summary>
    public static class QuantizedDenseClipDecoder
    {
        public static bool TryDecode(
            ReadOnlySpan<byte> packedNibbles,
            int bitWidth,
            int frameCount,
            uint curveCount,
            uint positionCurveCount,
            uint rotationCurveCount,
            uint eulerCurveCount,
            uint scaleCurveCount,
            uint genericCurveCount,
            float positionFactor,
            float eulerFactor,
            float scaleFactor,
            float floatFactor,
            out float[] samples)
        {
            samples = Array.Empty<float>();
            if (frameCount <= 0 || curveCount == 0 || bitWidth <= 0 || (bitWidth & 3) != 0 || bitWidth > 32)
            {
                return false;
            }

            long totalSamplesLong = (long)frameCount * curveCount;
            if (totalSamplesLong <= 0 || totalSamplesLong > Array.MaxLength)
            {
                return false;
            }

            int nibblesPerSample = bitWidth >> 2;
            long totalNibbles = totalSamplesLong * nibblesPerSample;
            long requiredBytes = (totalNibbles + 1L) >> 1;
            if (packedNibbles.Length < requiredBytes)
            {
                return false;
            }

            samples = DecodeCore(
                packedNibbles,
                bitWidth,
                nibblesPerSample,
                frameCount,
                curveCount,
                positionCurveCount,
                rotationCurveCount,
                eulerCurveCount,
                scaleCurveCount,
                genericCurveCount,
                positionFactor,
                eulerFactor,
                scaleFactor,
                floatFactor);
            return true;
        }

        public static float[] Decode(
            ReadOnlySpan<byte> packedNibbles,
            int bitWidth,
            int frameCount,
            uint curveCount,
            uint positionCurveCount,
            uint rotationCurveCount,
            uint eulerCurveCount,
            uint scaleCurveCount,
            uint genericCurveCount,
            float positionFactor,
            float eulerFactor,
            float scaleFactor,
            float floatFactor)
        {
            if (frameCount <= 0 || curveCount == 0 || bitWidth == 0)
            {
                return Array.Empty<float>();
            }
            if (bitWidth < 4 || bitWidth > 32 || (bitWidth & 3) != 0)
            {
                throw new InvalidDataException($"Unsupported quantized dense clip bit width: {bitWidth} (expected 4..32 multiple of 4).");
            }

            long totalSamplesLong = (long)frameCount * curveCount;
            if (totalSamplesLong > Array.MaxLength)
            {
                throw new InvalidDataException($"Quantized dense clip sample count {totalSamplesLong} exceeds maximum array length ({Array.MaxLength}).");
            }

            int nibblesPerSample = bitWidth >> 2;
            long requiredBytes = ((totalSamplesLong * nibblesPerSample) + 1L) >> 1;
            if (packedNibbles.Length < requiredBytes)
            {
                throw new InvalidDataException($"Quantized dense clip buffer length ({packedNibbles.Length} bytes) is smaller than required ({requiredBytes} bytes).");
            }

            return DecodeCore(
                packedNibbles,
                bitWidth,
                nibblesPerSample,
                frameCount,
                curveCount,
                positionCurveCount,
                rotationCurveCount,
                eulerCurveCount,
                scaleCurveCount,
                genericCurveCount,
                positionFactor,
                eulerFactor,
                scaleFactor,
                floatFactor);
        }

        private static float[] DecodeCore(
            ReadOnlySpan<byte> packedNibbles,
            int bitWidth,
            int nibblesPerSample,
            int frameCount,
            uint curveCount,
            uint positionCurveCount,
            uint rotationCurveCount,
            uint eulerCurveCount,
            uint scaleCurveCount,
            uint genericCurveCount,
            float positionFactor,
            float eulerFactor,
            float scaleFactor,
            float floatFactor)
        {
            uint posCount = Math.Min(positionCurveCount, curveCount);
            uint rem = curveCount - posCount;
            uint rotCount = Math.Min(rotationCurveCount, rem);
            rem -= rotCount;
            uint eulerCount = Math.Min(eulerCurveCount, rem);
            rem -= eulerCount;
            uint scaleCount = Math.Min(scaleCurveCount, rem);
            rem -= scaleCount;
            // All remaining curves (explicit generic curves plus trailing float curves) decode with floatFactor.
            _ = genericCurveCount;
            uint floatCount = rem;

            double invMax = 1.0 / ((1UL << bitWidth) - 1UL);
            var samples = new float[checked(frameCount * (int)curveCount)];
            int outIdx = 0;

            for (int f = 0; f < frameCount; f++)
            {
                long nibbleCursor = (long)f * curveCount * nibblesPerSample;
                for (uint c = 0; c < posCount; c++)
                {
                    samples[outIdx++] = DecodeSample(packedNibbles, nibblesPerSample, invMax, positionFactor, ref nibbleCursor);
                }
                for (uint c = 0; c < rotCount; c++)
                {
                    samples[outIdx++] = DecodeSample(packedNibbles, nibblesPerSample, invMax, 1.0f, ref nibbleCursor);
                }
                for (uint c = 0; c < eulerCount; c++)
                {
                    samples[outIdx++] = DecodeSample(packedNibbles, nibblesPerSample, invMax, eulerFactor, ref nibbleCursor);
                }
                for (uint c = 0; c < scaleCount; c++)
                {
                    samples[outIdx++] = DecodeSample(packedNibbles, nibblesPerSample, invMax, scaleFactor, ref nibbleCursor);
                }
                for (uint c = 0; c < floatCount; c++)
                {
                    samples[outIdx++] = DecodeSample(packedNibbles, nibblesPerSample, invMax, floatFactor, ref nibbleCursor);
                }
            }

            return samples;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ReadNibble(ReadOnlySpan<byte> data, long nibbleIndex)
        {
            byte b = data[(int)(nibbleIndex >> 1)];
            return (nibbleIndex & 1L) == 0L ? (uint)(b >> 4) : (uint)(b & 0x0F);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float DecodeSample(
            ReadOnlySpan<byte> data,
            int nibblesPerSample,
            double invMax,
            float factor,
            ref long nibbleCursor)
        {
            ulong raw = 0UL;
            int byteIndex = 0;
            int remaining = nibblesPerSample;
            while (remaining >= 2)
            {
                uint hi = ReadNibble(data, nibbleCursor++);
                uint lo = ReadNibble(data, nibbleCursor++);
                raw |= ((ulong)((hi << 4) | lo)) << (byteIndex * 8);
                byteIndex++;
                remaining -= 2;
            }
            if (remaining == 1)
            {
                uint tail = ReadNibble(data, nibbleCursor++);
                raw |= ((ulong)tail) << (byteIndex * 8);
            }

            if (raw == 0UL)
            {
                return -factor;
            }

            return (float)(((raw * invMax) - 0.5) * 2.0) * factor;
        }
    }

    public sealed class AnimationClip : NamedObject
    {
        public AnimationType m_AnimationType;
        public bool m_Legacy;
        public bool m_Compressed;
        public bool m_UseHighQualityCurve;
        public QuaternionCurve[] m_RotationCurves;
        public CompressedAnimationCurve[] m_CompressedRotationCurves;
        public Vector3Curve[] m_EulerCurves = Array.Empty<Vector3Curve>();
        public Vector3Curve[] m_PositionCurves;
        public Vector3Curve[] m_ScaleCurves;
        public FloatCurve[] m_FloatCurves;
        public PPtrCurve[] m_PPtrCurves = Array.Empty<PPtrCurve>();
        public DiscreteCurve[] m_DiscreteCurves = [];
        public float m_SampleRate;
        public int m_WrapMode;
        public AABB? m_Bounds;
        public uint m_MuscleClipSize;
        public ClipMuscleConstant? m_MuscleClip;
        public AnimationClipBindingConstant? m_ClipBindingConstant;
        public bool m_HasGenericRootTransform;
        public bool m_HasMotionFloatCurves;
        public AnimationEvent[] m_Events;
        public StreamingInfo? m_StreamingInfo;
        public TuanjieAnimationInterval[] m_Intervals = Array.Empty<TuanjieAnimationInterval>();


        public AnimationClip(ObjectReader reader) : base(reader)
        {
            if (!reader.IsTuanjie && reader.m_Version != SerializedFileFormatVersion.SharedTypeTrees)
            {
                var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(reader);
                if (TypeTreeLayoutHelper.HasCustomAnimationClipLayout(resolvedTypeTree))
                {
                    m_RotationCurves = Array.Empty<QuaternionCurve>();
                    m_CompressedRotationCurves = Array.Empty<CompressedAnimationCurve>();
                    m_PositionCurves = Array.Empty<Vector3Curve>();
                    m_ScaleCurves = Array.Empty<Vector3Curve>();
                    m_FloatCurves = Array.Empty<FloatCurve>();
                    m_Events = Array.Empty<AnimationEvent>();
                    ReadFromTypeTree(reader, resolvedTypeTree!);
                    ReconstructPPtrCurves();
                    return;
                }
            }

            if (version[0] >= 5)//5.0 and up
            {
                m_Legacy = reader.ReadBoolean();
            }
            else if (version[0] >= 4)//4.0 and up
            {
                m_AnimationType = (AnimationType)reader.ReadInt32();
                if (m_AnimationType == AnimationType.Legacy)
                    m_Legacy = true;
            }
            else
            {
                m_Legacy = true;
            }
            m_Compressed = reader.ReadBoolean();
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3))//4.3 and up
            {
                m_UseHighQualityCurve = reader.ReadBoolean();
            }
            reader.AlignStream();
            int numRCurves = reader.ReadInt32();
            reader.CheckArrayLength(numRCurves);
            m_RotationCurves = new QuaternionCurve[numRCurves];
            for (int i = 0; i < numRCurves; i++)
            {
                m_RotationCurves[i] = new QuaternionCurve(reader);
            }

            int numCRCurves = reader.ReadInt32();
            reader.CheckArrayLength(numCRCurves);
            m_CompressedRotationCurves = new CompressedAnimationCurve[numCRCurves];
            for (int i = 0; i < numCRCurves; i++)
            {
                m_CompressedRotationCurves[i] = new CompressedAnimationCurve(reader);
            }

            if (reader.IsTuanjie)
            {
                int numFCurvesT = reader.ReadInt32();
                reader.CheckArrayLength(numFCurvesT);
                m_FloatCurves = new FloatCurve[numFCurvesT];
                for (int i = 0; i < numFCurvesT; i++)
                {
                    m_FloatCurves[i] = new FloatCurve(reader);
                }

                int numPtrCurvesT = reader.ReadInt32();
                reader.CheckArrayLength(numPtrCurvesT);
                m_PPtrCurves = new PPtrCurve[numPtrCurvesT];
                for (int i = 0; i < numPtrCurvesT; i++)
                {
                    m_PPtrCurves[i] = new PPtrCurve(reader);
                }

                m_SampleRate = reader.ReadSingle();
                m_WrapMode = reader.ReadInt32();
                m_Bounds = new AABB(reader);

                int numEulerCurvesT = reader.ReadInt32();
                reader.CheckArrayLength(numEulerCurvesT);
                m_EulerCurves = new Vector3Curve[numEulerCurvesT];
                for (int i = 0; i < numEulerCurvesT; i++)
                {
                    m_EulerCurves[i] = new Vector3Curve(reader);
                }

                int numPCurvesT = reader.ReadInt32();
                reader.CheckArrayLength(numPCurvesT);
                m_PositionCurves = new Vector3Curve[numPCurvesT];
                for (int i = 0; i < numPCurvesT; i++)
                {
                    m_PositionCurves[i] = new Vector3Curve(reader);
                }

                int numSCurvesT = reader.ReadInt32();
                reader.CheckArrayLength(numSCurvesT);
                m_ScaleCurves = new Vector3Curve[numSCurvesT];
                for (int i = 0; i < numSCurvesT; i++)
                {
                    m_ScaleCurves[i] = new Vector3Curve(reader);
                }
            }
            else
            {
                if (version[0] > 5 || (version[0] == 5 && version[1] >= 3))//5.3 and up
                {
                    int numEulerCurves = reader.ReadInt32();
                    reader.CheckArrayLength(numEulerCurves);
                    m_EulerCurves = new Vector3Curve[numEulerCurves];
                    for (int i = 0; i < numEulerCurves; i++)
                    {
                        m_EulerCurves[i] = new Vector3Curve(reader);
                    }
                }

                int numPCurves = reader.ReadInt32();
                reader.CheckArrayLength(numPCurves);
                m_PositionCurves = new Vector3Curve[numPCurves];
                for (int i = 0; i < numPCurves; i++)
                {
                    m_PositionCurves[i] = new Vector3Curve(reader);
                }

                int numSCurves = reader.ReadInt32();
                reader.CheckArrayLength(numSCurves);
                m_ScaleCurves = new Vector3Curve[numSCurves];
                for (int i = 0; i < numSCurves; i++)
                {
                    m_ScaleCurves[i] = new Vector3Curve(reader);
                }

                int numFCurves = reader.ReadInt32();
                reader.CheckArrayLength(numFCurves);
                m_FloatCurves = new FloatCurve[numFCurves];
                for (int i = 0; i < numFCurves; i++)
                {
                    m_FloatCurves[i] = new FloatCurve(reader);
                }

                if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
                {
                    int numPtrCurves = reader.ReadInt32();
                    reader.CheckArrayLength(numPtrCurves);
                    m_PPtrCurves = new PPtrCurve[numPtrCurves];
                    for (int i = 0; i < numPtrCurves; i++)
                    {
                        m_PPtrCurves[i] = new PPtrCurve(reader);
                    }
                }

                if (reader.m_Version == SerializedFileFormatVersion.SharedTypeTrees)
                {
                    int count = reader.ReadInt32();
                    reader.CheckArrayLength(count);
                    m_DiscreteCurves = new DiscreteCurve[count];
                    for (int i = 0; i < count; i++) m_DiscreteCurves[i] = new DiscreteCurve(reader);
                }
                m_SampleRate = reader.ReadSingle();
                m_WrapMode = reader.ReadInt32();
                if (version[0] > 3 || (version[0] == 3 && version[1] >= 4)) //3.4 and up
                {
                    m_Bounds = new AABB(reader);
                }
            }
            if (version[0] >= 4)//4.0 and up
            {
                m_MuscleClipSize = reader.ReadUInt32();
                m_MuscleClip = reader.m_Version == SerializedFileFormatVersion.SharedTypeTrees
                    ? MuscleClipBlobReader.Read(reader, m_MuscleClipSize)
                    : new ClipMuscleConstant(reader);
            }
            if (reader.IsTuanjie)
            {
                m_StreamingInfo = new StreamingInfo(reader);
                if (m_MuscleClip?.m_Clip != null)
                {
                    if (m_MuscleClip.m_Clip.m_ACLClip != null)
                    {
                        m_MuscleClip.m_Clip.m_ACLClip.StreamingInfo = m_StreamingInfo;
                    }
                    else if (!string.IsNullOrEmpty(m_StreamingInfo.path) && m_StreamingInfo.size > 0)
                    {
                        m_MuscleClip.m_Clip.m_ACLClip = new TuanjieAclClipData
                        {
                            SampleRate = m_SampleRate,
                            StreamingInfo = m_StreamingInfo
                        };
                    }
                    m_MuscleClip.m_Clip.TryEnsureAclDecoded(assetsFile);
                }
            }
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                m_ClipBindingConstant = new AnimationClipBindingConstant(reader);
            }
            if (version[0] > 2018 || (version[0] == 2018 && version[1] >= 3)) //2018.3 and up
            {
                m_HasGenericRootTransform = reader.ReadBoolean();
                m_HasMotionFloatCurves = reader.ReadBoolean();
                reader.AlignStream();
            }
            int numEvents = reader.ReadInt32();
            reader.CheckArrayLength(numEvents);
            m_Events = new AnimationEvent[numEvents];
            for (int i = 0; i < numEvents; i++)
            {
                m_Events[i] = new AnimationEvent(reader);
            }
            if (version[0] >= 2017) //2017 and up
            {
                reader.AlignStream();
            }
            if (reader.IsTuanjie && reader.RemainingBytes >= 4)
            {
                int numIntervals = reader.ReadInt32();
                reader.CheckArrayLength(numIntervals, 72);
                m_Intervals = new TuanjieAnimationInterval[numIntervals];
                for (int i = 0; i < numIntervals; i++)
                {
                    m_Intervals[i] = new TuanjieAnimationInterval(reader);
                }
                reader.AlignStream();
            }
            ReconstructPPtrCurves();
        }

        private void ReadFromTypeTree(ObjectReader reader, TypeTree typeTree)
        {
            reader.Reset();
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeLayoutHelper.GetNextSiblingTable(nodes);

            for (int i = 1; i < nodes.Count; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Name":
                        m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Legacy":
                        m_Legacy = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_AnimationType":
                        m_AnimationType = (AnimationType)TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i);
                        if (m_AnimationType == AnimationType.Legacy)
                        {
                            m_Legacy = true;
                        }
                        break;
                    case "m_Compressed":
                        m_Compressed = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_UseHighQualityCurve":
                        m_UseHighQualityCurve = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_RotationCurves":
                        m_RotationCurves = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx => ReadQuaternionCurveFromTypeTree(nodes, nextSibling, reader, elemIdx),
                            minElementBytes: 16);
                        break;
                    case "m_CompressedRotationCurves":
                        m_CompressedRotationCurves = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx => ReadCompressedAnimationCurveFromTypeTree(nodes, nextSibling, reader, elemIdx),
                            minElementBytes: 20);
                        break;
                    case "m_EulerCurves":
                        m_EulerCurves = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx => ReadVector3CurveFromTypeTree(nodes, nextSibling, reader, elemIdx),
                            minElementBytes: 16);
                        break;
                    case "m_PositionCurves":
                        m_PositionCurves = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx => ReadVector3CurveFromTypeTree(nodes, nextSibling, reader, elemIdx),
                            minElementBytes: 16);
                        break;
                    case "m_ScaleCurves":
                        m_ScaleCurves = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx => ReadVector3CurveFromTypeTree(nodes, nextSibling, reader, elemIdx),
                            minElementBytes: 16);
                        break;
                    case "m_FloatCurves":
                        m_FloatCurves = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx => ReadFloatCurveFromTypeTree(nodes, nextSibling, reader, elemIdx, assetsFile),
                            minElementBytes: 24);
                        break;
                    case "m_PPtrCurves":
                        m_PPtrCurves = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx => ReadPPtrCurveFromTypeTree(nodes, nextSibling, reader, elemIdx, assetsFile),
                            minElementBytes: 24);
                        break;
                    case "m_SampleRate":
                        m_SampleRate = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_WrapMode":
                        m_WrapMode = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Bounds":
                        m_Bounds = TypeTreeLayoutHelper.ReadAABB(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_MuscleClipSize":
                        m_MuscleClipSize = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_MuscleClip":
                        m_MuscleClip = ReadClipMuscleConstantFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_ClipBindingConstant":
                        m_ClipBindingConstant = ReadBindingConstantFromTypeTree(nodes, nextSibling, reader, ref i, assetsFile);
                        break;
                    case "m_HasGenericRootTransform":
                        m_HasGenericRootTransform = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_HasMotionFloatCurves":
                        m_HasMotionFloatCurves = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Events":
                        m_Events = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx => ReadAnimationEventFromTypeTree(nodes, nextSibling, reader, elemIdx, assetsFile),
                            minElementBytes: 20);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        break;
                }
            }
        }

        private static AnimationCurve<T> ReadAnimationCurveFromTypeTree<T>(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            Func<int, T> readValue,
            int depth) where T : struct
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var curve = new AnimationCurve<T>();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Curve":
                        curve.m_Curve = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            kfIdx =>
                            {
                                bool kfAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[kfIdx]);
                                int kStart = kfIdx + 1;
                                int kEnd = nextSibling[kfIdx];
                                var kf = new Keyframe<T>();
                                for (int k = kStart; k < kEnd; k++)
                                {
                                    switch (nodes[k].m_Name)
                                    {
                                        case "time": kf.time = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref k, depth + 3); break;
                                        case "value": kf.value = readValue(k); k = nextSibling[k] - 1; break;
                                        case "inSlope": kf.inSlope = readValue(k); k = nextSibling[k] - 1; break;
                                        case "outSlope": kf.outSlope = readValue(k); k = nextSibling[k] - 1; break;
                                        case "weightedMode": kf.weightedMode = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref k, depth + 3); break;
                                        case "inWeight": kf.inWeight = readValue(k); k = nextSibling[k] - 1; break;
                                        case "outWeight": kf.outWeight = readValue(k); k = nextSibling[k] - 1; break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref k, depth + 3); break;
                                    }
                                }
                                if (kfAlign) reader.AlignStream();
                                return kf;
                            },
                            minElementBytes: 16,
                            depth: depth + 1);
                        break;
                    case "m_PreInfinity": curve.m_PreInfinity = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "m_PostInfinity": curve.m_PostInfinity = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "m_RotationOrder": curve.m_RotationOrder = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return curve;
        }

        private static QuaternionCurve ReadQuaternionCurveFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
            int cStart = elemIdx + 1;
            int cEnd = nextSibling[elemIdx];
            var qc = new QuaternionCurve();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "curve":
                        qc.curve = ReadAnimationCurveFromTypeTree(
                            nodes, nextSibling, reader, ref c,
                            idx => { int tmp = idx; return TypeTreeLayoutHelper.ReadQuaternion(nodes, nextSibling, reader, ref tmp, depth: 5); },
                            depth: 3);
                        break;
                    case "path": qc.path = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3), SessionStringCategory.BoneName); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 3); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return qc;
        }

        private static Vector3Curve ReadVector3CurveFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
            int cStart = elemIdx + 1;
            int cEnd = nextSibling[elemIdx];
            var vc = new Vector3Curve();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "curve":
                        vc.curve = ReadAnimationCurveFromTypeTree(
                            nodes, nextSibling, reader, ref c,
                            idx => { int tmp = idx; return TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref tmp, depth: 5); },
                            depth: 3);
                        break;
                    case "path": vc.path = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3), SessionStringCategory.BoneName); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 3); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return vc;
        }

        private static FloatCurve ReadFloatCurveFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx, SerializedFile assetsFile)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
            int cStart = elemIdx + 1;
            int cEnd = nextSibling[elemIdx];
            var fc = new FloatCurve(assetsFile);
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "curve":
                        fc.curve = ReadAnimationCurveFromTypeTree(
                            nodes, nextSibling, reader, ref c,
                            idx => { int tmp = idx; return TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref tmp, depth: 5); },
                            depth: 3);
                        break;
                    case "attribute": fc.attribute = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3), SessionStringCategory.PropertyName); break;
                    case "path": fc.path = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3), SessionStringCategory.BoneName); break;
                    case "classID": fc.classID = (ClassIDType)TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "script": fc.script = TypeTreeLayoutHelper.ReadPPtr<MonoScript>(nodes, nextSibling, reader, ref c, assetsFile, depth: 3); break;
                    case "flags": fc.flags = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 3); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 3); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return fc;
        }

        private static PPtrCurve ReadPPtrCurveFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx, SerializedFile assetsFile)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
            int cStart = elemIdx + 1;
            int cEnd = nextSibling[elemIdx];
            var pc = new PPtrCurve();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "curve":
                        pc.curve = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref c,
                            kfIdx =>
                            {
                                bool kfAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[kfIdx]);
                                int kStart = kfIdx + 1;
                                int kEnd = nextSibling[kfIdx];
                                float time = 0f;
                                PPtr<Object>? val = null;
                                for (int k = kStart; k < kEnd; k++)
                                {
                                    switch (nodes[k].m_Name)
                                    {
                                        case "time": time = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref k, depth: 5); break;
                                        case "value": val = TypeTreeLayoutHelper.ReadPPtr<Object>(nodes, nextSibling, reader, ref k, assetsFile, depth: 5); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref k, depth: 5); break;
                                    }
                                }
                                if (kfAlign) reader.AlignStream();
                                return new PPtrKeyframe(time, val ?? new PPtr<Object>(0, 0, assetsFile));
                            },
                            minElementBytes: 12,
                            depth: 3);
                        break;
                    case "attribute": pc.attribute = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3), SessionStringCategory.PropertyName); break;
                    case "path": pc.path = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3), SessionStringCategory.BoneName); break;
                    case "classID": pc.classID = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "script": pc.script = TypeTreeLayoutHelper.ReadPPtr<MonoScript>(nodes, nextSibling, reader, ref c, assetsFile, depth: 3); break;
                    case "flags": pc.flags = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 3); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 3); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return pc;
        }

        private static CompressedAnimationCurve ReadCompressedAnimationCurveFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
            int cStart = elemIdx + 1;
            int cEnd = nextSibling[elemIdx];
            var cac = new CompressedAnimationCurve();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_Path": cac.m_Path = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3), SessionStringCategory.BoneName); break;
                    case "m_Times": cac.m_Times = ReadPackedIntVectorFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_Values": cac.m_Values = ReadPackedQuatVectorFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_Slopes": cac.m_Slopes = ReadPackedFloatVectorFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_PreInfinity": cac.m_PreInfinity = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "m_PostInfinity": cac.m_PostInfinity = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 3); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 3); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            cac.ValidateZeroBitTimes();
            return cac;
        }

        private static PackedIntVector ReadPackedIntVectorFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;
            var v = new PackedIntVector();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_NumItems": v.m_NumItems = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_Data": v.m_Data = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_BitSize": v.m_BitSize = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref c, depth: 4); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return v;
        }

        private static PackedQuatVector ReadPackedQuatVectorFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;
            var v = new PackedQuatVector();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_NumItems": v.m_NumItems = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_Data": v.m_Data = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref c, depth: 4); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return v;
        }

        private static PackedFloatVector ReadPackedFloatVectorFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;
            var v = new PackedFloatVector();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_NumItems": v.m_NumItems = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_Range": v.m_Range = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_Start": v.m_Start = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_Data": v.m_Data = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_BitSize": v.m_BitSize = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref c, depth: 4); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return v;
        }

        private static XForm ReadXFormFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;
            var x = new XForm();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "t":
                        x.t = nodes[c].m_Type == "float4"
                            ? (Vector3)TypeTreeLayoutHelper.ReadVector4(nodes, nextSibling, reader, ref c, depth + 1)
                            : TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref c, depth + 1);
                        break;
                    case "q":
                        x.q = TypeTreeLayoutHelper.ReadQuaternion(nodes, nextSibling, reader, ref c, depth + 1);
                        break;
                    case "s":
                        x.s = nodes[c].m_Type == "float4"
                            ? (Vector3)TypeTreeLayoutHelper.ReadVector4(nodes, nextSibling, reader, ref c, depth + 1)
                            : TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref c, depth + 1);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 1);
                        break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return x;
        }

        private static HandPose ReadHandPoseFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;
            var hp = new HandPose();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_GrabX": hp.m_GrabX = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_DoFArray": hp.m_DoFArray = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_Override": hp.m_Override = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_CloseOpen": hp.m_CloseOpen = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_InOut": hp.m_InOut = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_Grab": hp.m_Grab = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return hp;
        }

        private static HumanPose ReadHumanPoseFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;
            var hp = new HumanPose();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_RootX": hp.m_RootX = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_LookAtPosition":
                        hp.m_LookAtPosition = nodes[c].m_Type == "float4"
                            ? (Vector3)TypeTreeLayoutHelper.ReadVector4(nodes, nextSibling, reader, ref c, depth + 1)
                            : TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref c, depth + 1);
                        break;
                    case "m_LookAtWeight": hp.m_LookAtWeight = TypeTreeLayoutHelper.ReadVector4(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_GoalArray":
                        hp.m_GoalArray = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref c,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int gStart = elemIdx + 1;
                                int gEnd = nextSibling[elemIdx];
                                var g = new HumanGoal();
                                for (int gi = gStart; gi < gEnd; gi++)
                                {
                                    switch (nodes[gi].m_Name)
                                    {
                                        case "m_X": g.m_X = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref gi, depth + 3); break;
                                        case "m_WeightT": g.m_WeightT = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref gi, depth + 3); break;
                                        case "m_WeightR": g.m_WeightR = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref gi, depth + 3); break;
                                        case "m_HintT":
                                            g.m_HintT = nodes[gi].m_Type == "float4"
                                                ? (Vector3)TypeTreeLayoutHelper.ReadVector4(nodes, nextSibling, reader, ref gi, depth + 3)
                                                : TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref gi, depth + 3);
                                            break;
                                        case "m_HintWeightT": g.m_HintWeightT = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref gi, depth + 3); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref gi, depth + 3); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return g;
                            },
                            minElementBytes: 40,
                            depth: depth + 1);
                        break;
                    case "m_LeftHandPose": hp.m_LeftHandPose = ReadHandPoseFromTypeTree(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_RightHandPose": hp.m_RightHandPose = ReadHandPoseFromTypeTree(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_DoFArray": hp.m_DoFArray = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_TDoFArray":
                        hp.m_TDoFArray = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref c,
                            elemIdx =>
                            {
                                int idx = elemIdx;
                                return nodes[idx].m_Type == "float4"
                                    ? (Vector3)TypeTreeLayoutHelper.ReadVector4(nodes, nextSibling, reader, ref idx, depth + 2)
                                    : TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref idx, depth + 2);
                            },
                            minElementBytes: 12,
                            depth: depth + 1);
                        break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return hp;
        }

        private static ClipMuscleConstant ReadClipMuscleConstantFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;

            var mc = new ClipMuscleConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_DeltaPose": mc.m_DeltaPose = ReadHumanPoseFromTypeTree(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_StartX": mc.m_StartX = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_StopX": mc.m_StopX = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_LeftFootStartX": mc.m_LeftFootStartX = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_RightFootStartX": mc.m_RightFootStartX = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_MotionStartX": mc.m_MotionStartX = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_MotionStopX": mc.m_MotionStopX = ReadXFormFromTypeTree(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_AverageSpeed":
                        mc.m_AverageSpeed = nodes[c].m_Type == "float4"
                            ? (Vector3)TypeTreeLayoutHelper.ReadVector4(nodes, nextSibling, reader, ref c, depth: 2)
                            : TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref c, depth: 2);
                        break;
                    case "m_Clip": mc.m_Clip = ReadClipFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_StartTime": mc.m_StartTime = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_StopTime": mc.m_StopTime = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_OrientationOffsetY": mc.m_OrientationOffsetY = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_Level": mc.m_Level = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_CycleOffset": mc.m_CycleOffset = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_AverageAngularSpeed": mc.m_AverageAngularSpeed = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_IndexArray": mc.m_IndexArray = TypeTreeLayoutHelper.ReadInt32Array(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_ValueArrayDelta":
                        mc.m_ValueArrayDelta = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref c,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int dStart = elemIdx + 1;
                                int dEnd = nextSibling[elemIdx];
                                var vd = new ValueDelta();
                                for (int d = dStart; d < dEnd; d++)
                                {
                                    switch (nodes[d].m_Name)
                                    {
                                        case "m_Start": vd.m_Start = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref d, depth: 4); break;
                                        case "m_Stop": vd.m_Stop = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref d, depth: 4); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref d, depth: 4); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return vd;
                            },
                            minElementBytes: 8,
                            depth: 2);
                        break;
                    case "m_ValueArrayReferencePose": mc.m_ValueArrayReferencePose = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_Mirror": mc.m_Mirror = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_LoopTime": mc.m_LoopTime = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_LoopBlend": mc.m_LoopBlend = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_LoopBlendOrientation": mc.m_LoopBlendOrientation = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_LoopBlendPositionY": mc.m_LoopBlendPositionY = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_LoopBlendPositionXZ": mc.m_LoopBlendPositionXZ = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_StartAtOrigin": mc.m_StartAtOrigin = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_KeepOriginalOrientation": mc.m_KeepOriginalOrientation = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_KeepOriginalPositionY": mc.m_KeepOriginalPositionY = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_KeepOriginalPositionXZ": mc.m_KeepOriginalPositionXZ = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "m_HeightFromFeet": mc.m_HeightFromFeet = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 2); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 2); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return mc;
        }

        private static Clip ReadClipFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, index);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            index = nextSibling[index] - 1;

            var clip = new Clip();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_StreamedClip": clip.m_StreamedClip = ReadStreamedClipFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_DenseClip": clip.m_DenseClip = ReadDenseClipFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_ConstantClip": clip.m_ConstantClip = ReadConstantClipFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_Binding": clip.m_Binding = ReadValueArrayConstantFromTypeTree(nodes, nextSibling, reader, ref c, depth: 3); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 3); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return clip;
        }

        private static StreamedClip ReadStreamedClipFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;

            var sc = new StreamedClip();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "data": sc.data = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "curveCount": sc.curveCount = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "discreteCurveCount": sc.discreteCurveCount = TypeTreeLayoutHelper.ReadUInt16(nodes, nextSibling, reader, ref c, depth: 4); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return sc;
        }

        private static DenseClip ReadDenseClipFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;

            var dc = new DenseClip();
            int aclType = 0;
            byte[] aclArray = Array.Empty<byte>();
            float posFactor = 1f;
            float eulerFactor = 1f;
            float scaleFactor = 1f;
            float floatFactor = 1f;
            uint nPos = 0, nRot = 0, nEuler = 0, nScale = 0, nGeneric = 0;

            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_FrameCount": dc.m_FrameCount = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_CurveCount": dc.m_CurveCount = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_SampleRate": dc.m_SampleRate = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_BeginTime": dc.m_BeginTime = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_SampleArray": dc.m_SampleArray = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_ACLType": aclType = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_ACLArray": aclArray = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_PositionFactor": posFactor = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_EulerFactor": eulerFactor = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_ScaleFactor": scaleFactor = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_FloatFactor": floatFactor = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_nPositionCurves": nPos = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_nRotationCurves": nRot = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_nEulerCurves": nEuler = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_nScaleCurves": nScale = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_nGenericCurves": nGeneric = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                }
            }

            if (outerAlign) reader.AlignStream();

            if (aclType > 0 && aclArray.Length > 0 && dc.m_SampleArray.Length == 0)
            {
                if (QuantizedDenseClipDecoder.TryDecode(
                    aclArray,
                    aclType,
                    dc.m_FrameCount,
                    dc.m_CurveCount,
                    nPos,
                    nRot,
                    nEuler,
                    nScale,
                    nGeneric,
                    posFactor,
                    eulerFactor,
                    scaleFactor,
                    floatFactor,
                    out var decoded))
                {
                    dc.m_SampleArray = decoded;
                }
            }

            return dc;
        }

        private static ConstantClip ReadConstantClipFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;

            var cc = new ConstantClip();
            for (int c = cStart; c < cEnd; c++)
            {
                if (nodes[c].m_Name == "data")
                {
                    cc.data = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth: 4);
                }
                else
                {
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4);
                }
            }
            if (outerAlign) reader.AlignStream();
            return cc;
        }

        internal static ValueArrayConstant ReadValueArrayConstantFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, index);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            index = nextSibling[index] - 1;

            var vac = new ValueArrayConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                if (nodes[c].m_Name == "m_ValueArray")
                {
                    vac.m_ValueArray = TypeTreeLayoutHelper.ReadArray(
                        nodes,
                        nextSibling,
                        reader,
                        ref c,
                        elemIdx =>
                        {
                            bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                            int vStart = elemIdx + 1;
                            int vEnd = nextSibling[elemIdx];
                            var vc = new ValueConstant();
                            for (int v = vStart; v < vEnd; v++)
                            {
                                switch (nodes[v].m_Name)
                                {
                                    case "m_ID": vc.m_ID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref v, depth + 3); break;
                                    case "m_TypeID": vc.m_TypeID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref v, depth + 3); break;
                                    case "m_Type": vc.m_Type = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref v, depth + 3); break;
                                    case "m_Index": vc.m_Index = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref v, depth + 3); break;
                                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref v, depth + 3); break;
                                }
                            }
                            if (eAlign) reader.AlignStream();
                            return vc;
                        },
                        minElementBytes: 12,
                        depth: depth + 1);
                }
                else
                {
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 1);
                }
            }
            if (outerAlign) reader.AlignStream();
            return vac;
        }

        internal static AnimationClipBindingConstant ReadBindingConstantFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            SerializedFile assetsFile)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;

            var bc = new AnimationClipBindingConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "genericBindings":
                        bc.genericBindings = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref c,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int bStart = elemIdx + 1;
                                int bEnd = nextSibling[elemIdx];
                                var gb = new GenericBinding();
                                for (int b = bStart; b < bEnd; b++)
                                {
                                    switch (nodes[b].m_Name)
                                    {
                                        case "path": gb.path = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref b, depth: 4); break;
                                        case "attribute": gb.attribute = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref b, depth: 4); break;
                                        case "script": gb.script = TypeTreeLayoutHelper.ReadPPtr<Object>(nodes, nextSibling, reader, ref b, assetsFile, depth: 4); break;
                                        case "typeID":
                                        case "classID":
                                            gb.typeID = (ClassIDType)TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref b, depth: 4);
                                            break;
                                        case "customType": gb.customType = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref b, depth: 4); break;
                                        case "isPPtrCurve": gb.isPPtrCurve = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref b, depth: 4); break;
                                        case "isIntCurve": gb.isIntCurve = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref b, depth: 4); break;
                                        case "isSerializeReferenceCurve": gb.isSerializeReferenceCurve = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref b, depth: 4); break;
                                        case "metaData": gb.metaData = TypeTreeLayoutHelper.ReadUInt16(nodes, nextSibling, reader, ref b, depth: 4); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref b, depth: 4); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return gb;
                            },
                            minElementBytes: 16,
                            depth: 2);
                        break;
                    case "pptrCurveMapping":
                        bc.pptrCurveMapping = TypeTreeLayoutHelper.ReadPPtrArray<Object>(nodes, nextSibling, reader, ref c, assetsFile, depth: 2);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 2);
                        break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return bc;
        }

        private static AnimationEvent ReadAnimationEventFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            int elemIdx,
            SerializedFile assetsFile)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
            int cStart = elemIdx + 1;
            int cEnd = nextSibling[elemIdx];
            var ev = new AnimationEvent(assetsFile);
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "time": ev.time = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "functionName": ev.functionName = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "data": ev.data = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "objectReferenceParameter": ev.objectReferenceParameter = TypeTreeLayoutHelper.ReadPPtr<Object>(nodes, nextSibling, reader, ref c, assetsFile, depth: 3); break;
                    case "floatParameter": ev.floatParameter = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "intParameter": ev.intParameter = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "messageOptions": ev.messageOptions = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 3); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 3); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return ev;
        }

        public void ReconstructPPtrCurves()
        {
            if (m_ClipBindingConstant == null || m_MuscleClip == null || m_MuscleClip.m_Clip == null)
            {
                return;
            }

            // If m_PPtrCurves already has items, no need to reconstruct
            if (m_PPtrCurves != null && m_PPtrCurves.Length > 0)
            {
                return;
            }

            // Skip expensive StreamedClip/DenseClip decoding when the clip has no PPtr curves
            var mappings = m_ClipBindingConstant.pptrCurveMapping;
            var bindings = m_ClipBindingConstant.genericBindings;
            if (mappings == null || mappings.Length == 0 || bindings == null || bindings.Length == 0)
            {
                return;
            }

            var m_Clip = m_MuscleClip.m_Clip;
            var bindingLookup = m_ClipBindingConstant.BuildBindingLookup();
            long streamCount = m_Clip.m_StreamedClip?.curveCount ?? 0;
            long denseCount = m_Clip.m_DenseClip?.m_CurveCount ?? 0;
            long denseEnd = streamCount + denseCount;

            bool hasStreamedPPtr = false;
            bool hasDensePPtr = false;
            bool hasConstPPtr = false;
            for (int bIdx = 0; bIdx < bindings.Length; bIdx++)
            {
                if (bindings[bIdx].isPPtrCurve != 1)
                {
                    continue;
                }

                int startSlot = bindingLookup.GetStartSlot(bIdx);
                if (startSlot < streamCount)
                {
                    hasStreamedPPtr = true;
                }
                else if (startSlot < denseEnd)
                {
                    hasDensePPtr = true;
                }
                else
                {
                    hasConstPPtr = true;
                }
            }

            if (!hasStreamedPPtr && !hasDensePPtr && !hasConstPPtr)
            {
                return;
            }

            var curveDict = new Dictionary<GenericBinding, List<PPtrKeyframe>>();

            void RecordPPtrSample(GenericBinding binding, float time, float val)
            {
                if (!curveDict.TryGetValue(binding, out var list))
                {
                    list = new List<PPtrKeyframe>();
                    curveDict[binding] = list;
                }

                int pptrIndex = (int)Math.Round(val);
                if ((uint)pptrIndex < (uint)mappings.Length)
                {
                    list.Add(new PPtrKeyframe(time < 0f ? 0f : time, mappings[pptrIndex]));
                }
            }

            // Read StreamedClip directly from uint[] data with zero intermediate ReadData() allocations
            if (hasStreamedPPtr
                && m_Clip.m_StreamedClip != null
                && m_Clip.m_StreamedClip.TryValidateFrameLayout(out int frameCount)
                && frameCount >= 2)
            {
                var raw = m_Clip.m_StreamedClip.data;
                int pos = 0;
                for (int frameIndex = 0; frameIndex < frameCount - 1; frameIndex++)
                {
                    m_Clip.m_StreamedClip.TryReadNextFrame(ref pos, out var header);
                    float frameTime = header.Time;
                    int keyOffset = header.KeyOffset;
                    int numKeys = header.KeyCount;
                    for (int k = 0; k < numKeys;)
                    {
                        int slotIndex = unchecked((int)raw[keyOffset + k * 5]);
                        int bIdx = bindingLookup.FindBindingIndex(slotIndex);
                        if (bIdx < 0)
                        {
                            k++;
                            continue;
                        }

                        var binding = bindings[bIdx];
                        if (binding.isPPtrCurve == 1)
                        {
                            float val = BitConverter.UInt32BitsToSingle(raw[keyOffset + k * 5 + 4]);
                            RecordPPtrSample(binding, frameTime, val);
                            k++;
                        }
                        else
                        {
                            k += bindingLookup.GetWidth(bIdx);
                        }
                    }
                }
            }

            // Read DenseClip using precomputed PPtr slot offsets
            if (hasDensePPtr
                && m_Clip.m_DenseClip != null
                && m_Clip.m_DenseClip.m_FrameCount > 0
                && m_Clip.m_DenseClip.m_CurveCount > 0
                && m_Clip.m_DenseClip.m_SampleRate > 0f
                && float.IsFinite(m_Clip.m_DenseClip.m_SampleRate)
                && m_Clip.m_DenseClip.m_SampleArray != null)
            {
                var m_DenseClip = m_Clip.m_DenseClip;
                var densePPtrSlots = new List<(int CurveOffset, GenericBinding Binding)>();
                for (int curveIndex = 0; curveIndex < m_DenseClip.m_CurveCount;)
                {
                    int bIdx = bindingLookup.FindBindingIndex((int)(streamCount + curveIndex));
                    if (bIdx < 0)
                    {
                        curveIndex++;
                        continue;
                    }

                    var binding = bindings[bIdx];
                    if (binding.isPPtrCurve == 1)
                    {
                        densePPtrSlots.Add((curveIndex, binding));
                        curveIndex++;
                    }
                    else
                    {
                        curveIndex += bindingLookup.GetWidth(bIdx);
                    }
                }

                if (densePPtrSlots.Count > 0)
                {
                    var samples = m_DenseClip.m_SampleArray;
                    for (int frameIndex = 0; frameIndex < m_DenseClip.m_FrameCount; frameIndex++)
                    {
                        var time = m_DenseClip.m_BeginTime + frameIndex / m_DenseClip.m_SampleRate;
                        int frameOffset = (int)(frameIndex * m_DenseClip.m_CurveCount);
                        for (int s = 0; s < densePPtrSlots.Count; s++)
                        {
                            var (curveOffset, binding) = densePPtrSlots[s];
                            int sampleIdx = frameOffset + curveOffset;
                            if ((uint)sampleIdx < (uint)samples.Length)
                            {
                                RecordPPtrSample(binding, time, samples[sampleIdx]);
                            }
                        }
                    }
                }
            }

            // Read ConstantClip using precomputed PPtr slot offsets
            if (hasConstPPtr && m_Clip.m_ConstantClip?.data != null && m_Clip.m_ConstantClip.data.Length > 0)
            {
                var constData = m_Clip.m_ConstantClip.data;
                var constPPtrSlots = new List<(int CurveOffset, GenericBinding Binding)>();
                for (int curveIndex = 0; curveIndex < constData.Length;)
                {
                    int bIdx = bindingLookup.FindBindingIndex((int)(denseEnd + curveIndex));
                    if (bIdx < 0)
                    {
                        curveIndex++;
                        continue;
                    }

                    var binding = bindings[bIdx];
                    if (binding.isPPtrCurve == 1)
                    {
                        constPPtrSlots.Add((curveIndex, binding));
                        curveIndex++;
                    }
                    else
                    {
                        curveIndex += bindingLookup.GetWidth(bIdx);
                    }
                }

                if (constPPtrSlots.Count > 0)
                {
                    int passCount = m_MuscleClip != null && m_MuscleClip.m_StopTime > 0f ? 2 : 1;
                    float time2 = 0.0f;
                    for (int i = 0; i < passCount; i++)
                    {
                        for (int s = 0; s < constPPtrSlots.Count; s++)
                        {
                            var (curveOffset, binding) = constPPtrSlots[s];
                            RecordPPtrSample(binding, time2, constData[curveOffset]);
                        }
                        if (m_MuscleClip != null)
                            time2 = m_MuscleClip.m_StopTime;
                    }
                }
            }

            // Now construct m_PPtrCurves array
            var pptrCurves = new List<PPtrCurve>();
            foreach (var kvp in curveDict)
            {
                var binding = kvp.Key;
                var keyframes = kvp.Value;

                if (keyframes.Count > 0)
                {
                    var pptrCurve = new PPtrCurve
                    {
                        curve = keyframes.ToArray(),
                        attribute = binding.attribute == 2015549526 ? "m_Sprite" : $"unknown_{binding.attribute}",
                        path = binding.path == 0 ? "" : $"path_{binding.path}",
                        classID = (int)binding.typeID,
                        script = binding.script != null ? new PPtr<MonoScript>(binding.script.m_FileID, binding.script.m_PathID, assetsFile) : null
                    };
                    pptrCurves.Add(pptrCurve);
                }
            }

            m_PPtrCurves = pptrCurves.ToArray();
        }
    }
}
