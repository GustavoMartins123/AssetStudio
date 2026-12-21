using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace AssetStudio;

/// <summary>Stream-level FBX encoding and patching, independent of the imported scene.</summary>
internal sealed class FbxStreamWriter : IDisposable
{
    internal const int StreamBufferSize = 65536;
    private const int ArrayChunkSize = 65536;
    private const int ZlibOutputChunkSize = 8192;
    private const int AsciiArrayMaxLineLength = 260;
    private const int BinaryCompressionThreshold = 1024;

    private static readonly byte[] BinaryHeadMagic = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0\u001a\0");
    private static readonly byte[] BinaryFootId = { 0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e };
    private static readonly byte[] BinaryExtMagic = { 0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b };
    private static readonly byte[] BinaryNullSentinel32 = new byte[13];
    private static readonly byte[] BinaryNullSentinel64 = new byte[25];
    private static readonly byte[] BinaryFooterZeros120 = new byte[120];
    private static readonly byte[] TabBytes = { (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t' };

    public readonly bool IsAscii;
    private readonly bool _use64Bit;
    private readonly int _versionNumber;
    private readonly int _baseIndent;
    private BufferedBinaryFbxStream? BinaryStream;
    private BufferedAsciiFbxStream? AsciiStream;
    private readonly OpenBinaryNode[] _binStack = new OpenBinaryNode[16];
    private int _depth;
    private ZLibEncoder? _zlibEncoder;
    private byte[]? _zlibOutputBuf;

    public int CurrentIndent => _baseIndent + _depth;
    public bool IsTopLevel => _depth == 0 && _baseIndent == 0;

    private FbxStreamWriter(bool isAscii, int versionNumber, bool use64Bit, int baseIndent, BufferedBinaryFbxStream? bin, BufferedAsciiFbxStream? ascii)
    {
        IsAscii = isAscii;
        _versionNumber = versionNumber;
        _use64Bit = use64Bit;
        _baseIndent = baseIndent;
        BinaryStream = bin;
        AsciiStream = ascii;
    }

    public static FbxStreamWriter CreateBinary(FileStream stream, int versionNumber, bool use64Bit, bool leaveOpen)
    {
        return new FbxStreamWriter(false, versionNumber, use64Bit, 0, new BufferedBinaryFbxStream(stream, leaveOpen), null);
    }

    public static FbxStreamWriter CreateAscii(Stream stream, int versionNumber, int baseIndent, bool leaveOpen)
    {
        return new FbxStreamWriter(true, versionNumber, false, baseIndent, null, new BufferedAsciiFbxStream(stream, leaveOpen));
    }

    public void WriteFileHeader()
    {
        if (IsAscii)
        {
            int major = _versionNumber / 1000;
            int minor = (_versionNumber / 100) % 10;
            AsciiStream!.WriteAscii("; FBX ");
            AsciiStream.WriteInt(major);
            AsciiStream.WriteByte((byte)'.');
            AsciiStream.WriteInt(minor);
            AsciiStream.WriteAscii(".0 project file\n\n");
        }
        else
        {
            BinaryStream!.Write(BinaryHeadMagic);
            WriteRawInt32(_versionNumber);
        }
    }

    public void WriteBinaryFooter()
    {
        var bin = BinaryStream!;
        bin.Write(_use64Bit ? BinaryNullSentinel64 : BinaryNullSentinel32);
        bin.Write(BinaryFootId);
        WriteRawInt32(0);

        long pos = bin.Position;
        int pad = (int)(((pos + 15) & ~15) - pos);
        if (pad == 0) pad = 16;
        Span<byte> padBytes = stackalloc byte[16];
        padBytes.Clear();
        bin.Write(padBytes.Slice(0, pad));

        WriteRawInt32(_versionNumber);
        bin.Write(BinaryFooterZeros120);
        bin.Write(BinaryExtMagic);
    }

    public void WriteAsciiRaw(ReadOnlySpan<char> raw)
    {
        AsciiStream!.WriteAscii(raw);
    }

    public void Flush()
    {
        BinaryStream?.Flush();
        AsciiStream?.Flush();
    }

    internal ZLibEncoder AcquireZLibEncoder()
    {
        if (_zlibEncoder == null)
        {
            _zlibEncoder = new ZLibEncoder(quality: 1);
        }
        else
        {
            _zlibEncoder.Reset();
        }

        return _zlibEncoder;
    }

    internal byte[] GetZLibOutputBuffer()
    {
        return _zlibOutputBuf ??= ArrayPool<byte>.Shared.Rent(ZlibOutputChunkSize);
    }

    public void Dispose()
    {
        _zlibEncoder?.Dispose();
        _zlibEncoder = null;
        if (_zlibOutputBuf != null)
        {
            ArrayPool<byte>.Shared.Return(_zlibOutputBuf);
            _zlibOutputBuf = null;
        }
        BinaryStream?.Dispose();
        BinaryStream = null;
        AsciiStream?.Dispose();
        AsciiStream = null;
    }

    private void MarkParentHasChild()
    {
        if (!IsAscii && _depth > 0)
            _binStack[_depth - 1].HasChildren = true;
    }

    public void BeginNode(string name)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": {\n");
            _depth++;
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 0, out long propStart);
            _binStack[_depth++] = new OpenBinaryNode
            {
                StartPos = startPos,
                PropStartPos = propStart,
                PropEndPos = propStart,
                HasChildren = false,
                AlwaysSentinel = false
            };
        }
    }

    public void BeginNode(string name, int p0)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            a.WriteInt(p0);
            a.WriteAscii(" {\n");
            _depth++;
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
            WriteBinaryIntProp(p0);
            _binStack[_depth++] = new OpenBinaryNode
            {
                StartPos = startPos,
                PropStartPos = propStart,
                PropEndPos = BinaryStream!.Position,
                HasChildren = false,
                AlwaysSentinel = false
            };
        }
    }

    public void BeginNode(string name, string p0)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            WriteAsciiString(p0);
            a.WriteAscii(" {\n");
            _depth++;
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
            WriteBinaryStringProp(p0);
            _binStack[_depth++] = new OpenBinaryNode
            {
                StartPos = startPos,
                PropStartPos = propStart,
                PropEndPos = BinaryStream!.Position,
                HasChildren = false,
                AlwaysSentinel = false
            };
        }
    }

    public void BeginNode(string name, string p0, string p1)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            WriteAsciiString(p0);
            a.WriteAscii(", ");
            WriteAsciiString(p1);
            a.WriteAscii(" {\n");
            _depth++;
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 2, out long propStart);
            WriteBinaryStringProp(p0);
            WriteBinaryStringProp(p1);
            _binStack[_depth++] = new OpenBinaryNode
            {
                StartPos = startPos,
                PropStartPos = propStart,
                PropEndPos = BinaryStream!.Position,
                HasChildren = false,
                AlwaysSentinel = false
            };
        }
    }

    public void BeginNode(string name, long p0, string p1, string p2, bool alwaysSentinel = false)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            a.WriteLong(p0);
            a.WriteAscii(", ");
            WriteAsciiString(p1);
            a.WriteAscii(", ");
            WriteAsciiString(p2);
            a.WriteAscii(" {\n");
            _depth++;
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 3, out long propStart);
            WriteBinaryLongProp(p0);
            WriteBinaryStringProp(p1);
            WriteBinaryStringProp(p2);
            _binStack[_depth++] = new OpenBinaryNode
            {
                StartPos = startPos,
                PropStartPos = propStart,
                PropEndPos = BinaryStream!.Position,
                HasChildren = false,
                AlwaysSentinel = alwaysSentinel
            };
        }
    }

    public void EndNode()
    {
        if (IsAscii)
        {
            _depth--;
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii("}\n");
            if (IsTopLevel)
                a.WriteByte((byte)'\n');
        }
        else
        {
            var frame = _binStack[--_depth];
            var bin = BinaryStream!;
            if (frame.HasChildren || frame.AlwaysSentinel)
            {
                bin.Write(_use64Bit ? BinaryNullSentinel64 : BinaryNullSentinel32);
            }
            long endPos = bin.Position;
            PatchBinaryNodeHeader(frame.StartPos, endPos, frame.PropEndPos - frame.PropStartPos);
        }
    }

    public void WriteEmptyNode(string name)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(":\n");
            if (IsTopLevel)
                a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 0, out _);
            PatchBinaryNodeHeader(startPos, BinaryStream!.Position, propLen: 0);
        }
    }

    public void WriteAnimationLayerNode(long id, string formattedName)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii("AnimationLayer: ");
            a.WriteLong(id);
            a.WriteAscii(", ");
            WriteAsciiString(formattedName);
            a.WriteAscii(", \"\"\n");
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("AnimationLayer", propCount: 3, out long propStart);
            WriteBinaryLongProp(id);
            WriteBinaryStringProp(formattedName);
            WriteBinaryStringProp("");
            long propEnd = BinaryStream!.Position;
            BinaryStream.Write(_use64Bit ? BinaryNullSentinel64 : BinaryNullSentinel32);
            PatchBinaryNodeHeader(startPos, BinaryStream.Position, propEnd - propStart);
        }
    }

    public void WriteLeafNode(string name, int value)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            a.WriteInt(value);
            a.WriteByte((byte)'\n');
            if (IsTopLevel) a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
            WriteBinaryIntProp(value);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WritePatchableIntLeafNode(string name, int placeholder, out long valuePatchPos)
    {
        MarkParentHasChild();
        long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
        BinaryStream!.WriteByte((byte)'I');
        valuePatchPos = BinaryStream.Position;
        WriteRawInt32(placeholder);
        long endPos = BinaryStream.Position;
        PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
    }

    public void WriteLeafNode(string name, long value)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            a.WriteLong(value);
            a.WriteByte((byte)'\n');
            if (IsTopLevel) a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
            WriteBinaryLongProp(value);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteLeafNode(string name, long v0, long v1)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            a.WriteLong(v0);
            a.WriteAscii(", ");
            a.WriteLong(v1);
            a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 2, out long propStart);
            WriteBinaryLongProp(v0);
            WriteBinaryLongProp(v1);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteLeafNode(string name, double value)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            a.WriteDouble(value);
            a.WriteByte((byte)'\n');
            if (IsTopLevel) a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
            WriteBinaryDoubleProp(value);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteLeafNode(string name, string value)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": ");
            WriteAsciiString(value);
            a.WriteByte((byte)'\n');
            if (IsTopLevel) a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
            WriteBinaryStringProp(value);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteByteArrayNode(string name, ReadOnlySpan<byte> bytes)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": *");
            a.WriteInt(bytes.Length);
            a.WriteAscii(" {\n");
            a.WriteTabs(CurrentIndent + 1);
            a.WriteAscii("a: ");
            int lineLen = CurrentIndent + 1 + 3;
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i > 0)
                {
                    a.WriteByte((byte)',');
                    lineLen++;
                    if (lineLen >= AsciiArrayMaxLineLength)
                    {
                        a.WriteByte((byte)'\n');
                        lineLen = 0;
                    }
                }
                lineLen += a.WriteByteNumber(bytes[i]);
            }
            a.WriteByte((byte)'\n');
            a.WriteTabs(CurrentIndent);
            a.WriteAscii("}\n");
            if (IsTopLevel) a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
            BinaryStream!.WriteByte((byte)'R');
            WriteRawInt32(bytes.Length);
            BinaryStream.Write(bytes);
            long endPos = BinaryStream.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteConnectionOO(long childId, long parentId)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii("C: \"OO\", ");
            a.WriteLong(childId);
            a.WriteAscii(", ");
            a.WriteLong(parentId);
            a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("C", propCount: 3, out long propStart);
            WriteBinaryStringProp("OO");
            WriteBinaryLongProp(childId);
            WriteBinaryLongProp(parentId);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteConnectionOP(long childId, long parentId, string propertyName)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii("C: \"OP\", ");
            a.WriteLong(childId);
            a.WriteAscii(", ");
            a.WriteLong(parentId);
            a.WriteAscii(", ");
            WriteAsciiString(propertyName);
            a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("C", propCount: 4, out long propStart);
            WriteBinaryStringProp("OP");
            WriteBinaryLongProp(childId);
            WriteBinaryLongProp(parentId);
            WriteBinaryStringProp(propertyName);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteP(string name, string type1, string type2, string flags)
    {
        if (IsAscii)
        {
            WriteAsciiPHeader(name, type1, type2, flags);
            AsciiStream!.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("P", propCount: 4, out long propStart);
            WriteBinaryStringProp(name);
            WriteBinaryStringProp(type1);
            WriteBinaryStringProp(type2);
            WriteBinaryStringProp(flags);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteP(string name, string type1, string type2, string flags, int value)
    {
        if (IsAscii)
        {
            WriteAsciiPHeader(name, type1, type2, flags);
            AsciiStream!.WriteAscii(", ");
            AsciiStream.WriteInt(value);
            AsciiStream.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
            WriteBinaryStringProp(name);
            WriteBinaryStringProp(type1);
            WriteBinaryStringProp(type2);
            WriteBinaryStringProp(flags);
            WriteBinaryIntProp(value);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WritePatchableIntP(string name, string type1, string type2, string flags, int placeholder, out long valuePatchPos)
    {
        MarkParentHasChild();
        long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
        WriteBinaryStringProp(name);
        WriteBinaryStringProp(type1);
        WriteBinaryStringProp(type2);
        WriteBinaryStringProp(flags);
        BinaryStream!.WriteByte((byte)'I');
        valuePatchPos = BinaryStream.Position;
        WriteRawInt32(placeholder);
        long endPos = BinaryStream.Position;
        PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
    }

    public void WriteP(string name, string type1, string type2, string flags, long value)
    {
        if (IsAscii)
        {
            WriteAsciiPHeader(name, type1, type2, flags);
            AsciiStream!.WriteAscii(", ");
            AsciiStream.WriteLong(value);
            AsciiStream.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
            WriteBinaryStringProp(name);
            WriteBinaryStringProp(type1);
            WriteBinaryStringProp(type2);
            WriteBinaryStringProp(flags);
            WriteBinaryLongProp(value);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WritePatchableLongP(string name, string type1, string type2, string flags, long placeholder, out long valuePatchPos)
    {
        MarkParentHasChild();
        long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
        WriteBinaryStringProp(name);
        WriteBinaryStringProp(type1);
        WriteBinaryStringProp(type2);
        WriteBinaryStringProp(flags);
        BinaryStream!.WriteByte((byte)'L');
        valuePatchPos = BinaryStream.Position;
        WriteRawInt64(placeholder);
        long endPos = BinaryStream.Position;
        PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
    }

    public void WriteP(string name, string type1, string type2, string flags, double value)
    {
        if (IsAscii)
        {
            WriteAsciiPHeader(name, type1, type2, flags);
            AsciiStream!.WriteAscii(", ");
            AsciiStream.WriteDouble(value);
            AsciiStream.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
            WriteBinaryStringProp(name);
            WriteBinaryStringProp(type1);
            WriteBinaryStringProp(type2);
            WriteBinaryStringProp(flags);
            WriteBinaryDoubleProp(value);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WritePatchableDoubleP(string name, string type1, string type2, string flags, double placeholder, out long valuePatchPos)
    {
        MarkParentHasChild();
        long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
        WriteBinaryStringProp(name);
        WriteBinaryStringProp(type1);
        WriteBinaryStringProp(type2);
        WriteBinaryStringProp(flags);
        BinaryStream!.WriteByte((byte)'D');
        valuePatchPos = BinaryStream.Position;
        WriteRawDouble(placeholder);
        long endPos = BinaryStream.Position;
        PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
    }

    public void WriteP(string name, string type1, string type2, string flags, string value)
    {
        if (IsAscii)
        {
            WriteAsciiPHeader(name, type1, type2, flags);
            AsciiStream!.WriteAscii(", ");
            WriteAsciiString(value);
            AsciiStream.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
            WriteBinaryStringProp(name);
            WriteBinaryStringProp(type1);
            WriteBinaryStringProp(type2);
            WriteBinaryStringProp(flags);
            WriteBinaryStringProp(value);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public void WriteP(string name, string type1, string type2, string flags, double x, double y, double z)
    {
        if (IsAscii)
        {
            WriteAsciiPHeader(name, type1, type2, flags);
            var a = AsciiStream!;
            a.WriteAscii(", ");
            a.WriteDouble(x);
            a.WriteAscii(", ");
            a.WriteDouble(y);
            a.WriteAscii(", ");
            a.WriteDouble(z);
            a.WriteByte((byte)'\n');
        }
        else
        {
            MarkParentHasChild();
            long startPos = BeginBinaryNodeHeader("P", propCount: 7, out long propStart);
            WriteBinaryStringProp(name);
            WriteBinaryStringProp(type1);
            WriteBinaryStringProp(type2);
            WriteBinaryStringProp(flags);
            WriteBinaryDoubleProp(x);
            WriteBinaryDoubleProp(y);
            WriteBinaryDoubleProp(z);
            long endPos = BinaryStream!.Position;
            PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
        }
    }

    public FbxArrayScope BeginArrayNode(string name, char typeChar, int elemSize, int totalCount)
    {
        if (IsAscii)
        {
            var a = AsciiStream!;
            a.WriteTabs(CurrentIndent);
            a.WriteAscii(name);
            a.WriteAscii(": *");
            a.WriteInt(totalCount);
            a.WriteAscii(" {\n");
            a.WriteTabs(CurrentIndent + 1);
            a.WriteAscii("a: ");
            return new FbxArrayScope(this, isAscii: true, 0, 0, 0, 0, false, null, null, CurrentIndent + 1 + 3);
        }
        else
        {
            MarkParentHasChild();
            long nodeStartPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStartPos);
            var bin = BinaryStream!;
            bin.WriteByte((byte)typeChar);
            WriteRawInt32(totalCount);

            long uncompressedBytes = (long)totalCount * elemSize;
            if (uncompressedBytes < BinaryCompressionThreshold)
            {
                WriteRawInt32(0); // encoding = 0 (uncompressed)
                WriteRawInt32((int)uncompressedBytes);
                byte[]? chunkBuf = totalCount > 0 ? ArrayPool<byte>.Shared.Rent(4096) : null;
                return new FbxArrayScope(this, isAscii: false, nodeStartPos, propStartPos, 0, 0, false, null, chunkBuf, 0);
            }
            else
            {
                WriteRawInt32(1); // encoding = 1 (zlib compressed)
                long compLenPatchPos = bin.Position;
                WriteRawInt32(0); // compressed length placeholder
                long payloadStartPos = bin.Position;

                var encoder = AcquireZLibEncoder();
                byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(ArrayChunkSize);
                return new FbxArrayScope(this, isAscii: false, nodeStartPos, propStartPos, compLenPatchPos, payloadStartPos, true, encoder, chunkBuf, 0);
            }
        }
    }

    public void WriteDoubleArrayNode(string name, ReadOnlySpan<double> values)
    {
        using var arr = BeginArrayNode(name, 'd', 8, values.Length);
        for (int i = 0; i < values.Length; i++)
            arr.WriteDouble(values[i]);
    }

    public void WriteFloatArrayNode(string name, ReadOnlySpan<float> values)
    {
        using var arr = BeginArrayNode(name, 'f', 4, values.Length);
        for (int i = 0; i < values.Length; i++)
            arr.WriteFloat(values[i]);
    }

    public void WriteIntArrayNode(string name, ReadOnlySpan<int> values)
    {
        using var arr = BeginArrayNode(name, 'i', 4, values.Length);
        for (int i = 0; i < values.Length; i++)
            arr.WriteInt(values[i]);
    }

    public void WriteLongArrayNode(string name, ReadOnlySpan<long> values)
    {
        using var arr = BeginArrayNode(name, 'l', 8, values.Length);
        for (int i = 0; i < values.Length; i++)
            arr.WriteLong(values[i]);
    }

    public void PatchInt32(long pos, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, value);
        BinaryStream!.PatchBytes(pos, b);
    }

    public void PatchInt64(long pos, long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        BinaryStream!.PatchBytes(pos, b);
    }

    public void PatchDouble(long pos, double value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, BitConverter.DoubleToInt64Bits(value));
        BinaryStream!.PatchBytes(pos, b);
    }

    internal void PatchBinaryNodeHeader(long startPos, long endOffset, long propLen)
    {
        var bin = BinaryStream!;
        if (_use64Bit)
        {
            Span<byte> endBytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(endBytes, (ulong)endOffset);
            bin.PatchBytes(startPos, endBytes);

            Span<byte> propBytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(propBytes, (ulong)propLen);
            bin.PatchBytes(startPos + 16, propBytes);
        }
        else
        {
            if ((ulong)endOffset > uint.MaxValue)
                throw new InvalidOperationException($"Binary FBX 7400 node offset ({endOffset}) exceeded 32-bit limit; use FBX 7500 (versionIndex >= 5).");

            Span<byte> endBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(endBytes, (uint)endOffset);
            bin.PatchBytes(startPos, endBytes);

            Span<byte> propBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(propBytes, (uint)propLen);
            bin.PatchBytes(startPos + 8, propBytes);
        }
    }

    private void WriteAsciiPHeader(string name, string type1, string type2, string flags)
    {
        var a = AsciiStream!;
        a.WriteTabs(CurrentIndent);
        a.WriteAscii("P: ");
        WriteAsciiString(name);
        a.WriteAscii(", ");
        WriteAsciiString(type1);
        a.WriteAscii(", ");
        WriteAsciiString(type2);
        a.WriteAscii(", ");
        WriteAsciiString(flags);
    }

    private void WriteAsciiString(string? value)
    {
        var a = AsciiStream!;
        a.WriteByte((byte)'"');
        if (!string.IsNullOrEmpty(value))
        {
            if (value.AsSpan().IndexOfAny('"', '\r', '\n') < 0)
            {
                a.WriteUtf8(value);
            }
            else
            {
                a.WriteUtf8(value
                    .Replace("\"", "&quot;", StringComparison.Ordinal)
                    .Replace('\r', ' ')
                    .Replace('\n', ' '));
            }
        }
        a.WriteByte((byte)'"');
    }

    private long BeginBinaryNodeHeader(string name, int propCount, out long propStartPos)
    {
        var bin = BinaryStream!;
        long startPos = bin.Position;

        if (_use64Bit)
        {
            Span<byte> hdr = stackalloc byte[24];
            hdr.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), (ulong)propCount);
            bin.Write(hdr);
        }
        else
        {
            Span<byte> hdr = stackalloc byte[12];
            hdr.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), (uint)propCount);
            bin.Write(hdr);
        }

        if (string.IsNullOrEmpty(name))
        {
            bin.WriteByte(0);
        }
        else
        {
            int maxBytes = Encoding.UTF8.GetMaxByteCount(name.Length);
            if (maxBytes <= 512)
            {
                Span<byte> nameBuf = stackalloc byte[512];
                int encoded = Encoding.UTF8.GetBytes(name.AsSpan(), nameBuf);
                int nameLen = encoded < 255 ? encoded : 255;
                bin.WriteByte((byte)nameLen);
                bin.Write(nameBuf.Slice(0, nameLen));
            }
            else
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
                try
                {
                    int encoded = Encoding.UTF8.GetBytes(name.AsSpan(), rented);
                    int nameLen = encoded < 255 ? encoded : 255;
                    bin.WriteByte((byte)nameLen);
                    bin.Write(rented.AsSpan(0, nameLen));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        propStartPos = bin.Position;
        return startPos;
    }

    private void WriteRawInt32(int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, value);
        BinaryStream!.Write(b);
    }

    private void WriteRawInt64(long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        BinaryStream!.Write(b);
    }

    private void WriteRawDouble(double value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, BitConverter.DoubleToInt64Bits(value));
        BinaryStream!.Write(b);
    }

    private void WriteBinaryIntProp(int value)
    {
        Span<byte> b = stackalloc byte[5];
        b[0] = (byte)'I';
        BinaryPrimitives.WriteInt32LittleEndian(b.Slice(1, 4), value);
        BinaryStream!.Write(b);
    }

    private void WriteBinaryLongProp(long value)
    {
        Span<byte> b = stackalloc byte[9];
        b[0] = (byte)'L';
        BinaryPrimitives.WriteInt64LittleEndian(b.Slice(1, 8), value);
        BinaryStream!.Write(b);
    }

    private void WriteBinaryDoubleProp(double value)
    {
        Span<byte> b = stackalloc byte[9];
        b[0] = (byte)'D';
        BinaryPrimitives.WriteInt64LittleEndian(b.Slice(1, 8), BitConverter.DoubleToInt64Bits(value));
        BinaryStream!.Write(b);
    }

    private void WriteBinaryStringProp(string? raw)
    {
        var strValue = NormalizeBinaryObjectName(raw ?? string.Empty);
        int byteLen = Encoding.UTF8.GetByteCount(strValue);
        var bin = BinaryStream!;
        Span<byte> hdr = stackalloc byte[5];
        hdr[0] = (byte)'S';
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(1, 4), byteLen);
        bin.Write(hdr);

        if (byteLen > 0)
        {
            if (byteLen <= 512)
            {
                Span<byte> strBuf = stackalloc byte[byteLen];
                Encoding.UTF8.GetBytes(strValue.AsSpan(), strBuf);
                bin.Write(strBuf);
            }
            else
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(byteLen);
                try
                {
                    Encoding.UTF8.GetBytes(strValue.AsSpan(), rented);
                    bin.Write(rented.AsSpan(0, byteLen));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
    }

    internal static double SanitizeFinite(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return 0;

        return value;
    }

    private static string NormalizeBinaryObjectName(string strValue)
    {
        if (string.IsNullOrEmpty(strValue) || strValue.IndexOf('\0') >= 0)
            return strValue;

        int sep = strValue.IndexOf("::", StringComparison.Ordinal);
        if (sep > 0)
        {
            var prefix = strValue.AsSpan(0, sep);
            if (IsFbxObjectClassPrefix(prefix))
            {
                return string.Concat(strValue.AsSpan(sep + 2), "\0\u0001", prefix);
            }
        }

        return strValue;
    }

    private static bool IsFbxObjectClassPrefix(ReadOnlySpan<char> prefix)
    {
        return prefix.SequenceEqual("Model")
            || prefix.SequenceEqual("Geometry")
            || prefix.SequenceEqual("Material")
            || prefix.SequenceEqual("Texture")
            || prefix.SequenceEqual("Video")
            || prefix.SequenceEqual("Deformer")
            || prefix.SequenceEqual("SubDeformer")
            || prefix.SequenceEqual("Pose")
            || prefix.SequenceEqual("AnimStack")
            || prefix.SequenceEqual("AnimationStack")
            || prefix.SequenceEqual("AnimLayer")
            || prefix.SequenceEqual("AnimationLayer")
            || prefix.SequenceEqual("AnimCurveNode")
            || prefix.SequenceEqual("AnimationCurveNode")
            || prefix.SequenceEqual("AnimCurve")
            || prefix.SequenceEqual("AnimationCurve")
            || prefix.SequenceEqual("NodeAttribute")
            || prefix.SequenceEqual("SceneInfo")
            || prefix.SequenceEqual("Document");
    }

    private sealed class BufferedBinaryFbxStream : Stream
    {
        private FileStream? _inner;
        private readonly bool _leaveOpen;
        private byte[]? _buf;
        private long _bufFileOffset;
        private int _bufCount;

        public BufferedBinaryFbxStream(FileStream inner, bool leaveOpen)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _leaveOpen = leaveOpen;
            _buf = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            _bufFileOffset = inner.Position;
            _bufCount = 0;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => _inner != null;
        public override long Length => _bufFileOffset + _bufCount;

        public override long Position
        {
            get => _bufFileOffset + _bufCount;
            set => throw new NotSupportedException();
        }

        public override void WriteByte(byte value)
        {
            if (_bufCount == StreamBufferSize)
                FlushBuffer();

            _buf![_bufCount++] = value;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Write(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int space = StreamBufferSize - _bufCount;
                if (space == 0)
                {
                    FlushBuffer();
                    space = StreamBufferSize;
                }

                int remaining = buffer.Length - offset;
                if (_bufCount == 0 && remaining >= StreamBufferSize)
                {
                    _inner!.Write(buffer.Slice(offset));
                    _bufFileOffset += remaining;
                    return;
                }

                int toCopy = remaining < space ? remaining : space;
                buffer.Slice(offset, toCopy).CopyTo(_buf.AsSpan(_bufCount));
                _bufCount += toCopy;
                offset += toCopy;
            }
        }

        public void PatchBytes(long fileOffset, ReadOnlySpan<byte> data)
        {
            if (fileOffset >= _bufFileOffset && fileOffset + data.Length <= _bufFileOffset + _bufCount)
            {
                data.CopyTo(_buf.AsSpan((int)(fileOffset - _bufFileOffset), data.Length));
                return;
            }

            FlushBuffer();
            long endPos = _bufFileOffset;
            _inner!.Position = fileOffset;
            _inner.Write(data);
            _inner.Position = endPos;
        }

        private void FlushBuffer()
        {
            if (_bufCount > 0)
            {
                _inner!.Write(_buf!, 0, _bufCount);
                _bufFileOffset += _bufCount;
                _bufCount = 0;
            }
        }

        public override void Flush()
        {
            FlushBuffer();
            _inner?.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                var inner = _inner;
                var buf = _buf;
                if (inner != null && buf != null)
                {
                    try
                    {
                        FlushBuffer();
                        inner.Flush();
                    }
                    catch
                    {
                    }
                }

                _buf = null;
                if (buf != null)
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                _inner = null;
                if (inner != null && !_leaveOpen)
                {
                    inner.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }

    private sealed class BufferedAsciiFbxStream : IDisposable
    {
        private Stream? _inner;
        private readonly bool _leaveOpen;
        private byte[]? _buf;
        private int _bufCount;

        public BufferedAsciiFbxStream(Stream inner, bool leaveOpen)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _leaveOpen = leaveOpen;
            _buf = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            _bufCount = 0;
        }

        public void WriteByte(byte value)
        {
            if (_bufCount == StreamBufferSize)
                FlushBuffer();

            _buf![_bufCount++] = value;
        }

        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int space = StreamBufferSize - _bufCount;
                if (space == 0)
                {
                    FlushBuffer();
                    space = StreamBufferSize;
                }

                int remaining = bytes.Length - offset;
                if (_bufCount == 0 && remaining >= StreamBufferSize)
                {
                    _inner!.Write(bytes.Slice(offset));
                    return;
                }

                int toCopy = remaining < space ? remaining : space;
                bytes.Slice(offset, toCopy).CopyTo(_buf.AsSpan(_bufCount));
                _bufCount += toCopy;
                offset += toCopy;
            }
        }

        public void WriteAscii(ReadOnlySpan<char> text)
        {
            int offset = 0;
            while (offset < text.Length)
            {
                int space = StreamBufferSize - _bufCount;
                if (space == 0)
                {
                    FlushBuffer();
                    space = StreamBufferSize;
                }

                int count = text.Length - offset;
                if (count > space) count = space;

                var dst = _buf!;
                int dstPos = _bufCount;
                for (int i = 0; i < count; i++)
                {
                    dst[dstPos + i] = (byte)text[offset + i];
                }
                _bufCount = dstPos + count;
                offset += count;
            }
        }

        public void WriteUtf8(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
            if (maxBytes <= 512)
            {
                Span<byte> tmp = stackalloc byte[512];
                int written = Encoding.UTF8.GetBytes(text.AsSpan(), tmp);
                WriteBytes(tmp.Slice(0, written));
            }
            else
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
                try
                {
                    int written = Encoding.UTF8.GetBytes(text.AsSpan(), rented);
                    WriteBytes(rented.AsSpan(0, written));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        public void WriteTabs(int count)
        {
            while (count > 0)
            {
                int chunk = count < TabBytes.Length ? count : TabBytes.Length;
                WriteBytes(TabBytes.AsSpan(0, chunk));
                count -= chunk;
            }
        }

        public int WriteInt(int value)
        {
            Span<char> chars = stackalloc char[16];
            value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
            WriteAscii(chars.Slice(0, written));
            return written;
        }

        public int WriteLong(long value)
        {
            Span<char> chars = stackalloc char[24];
            value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
            WriteAscii(chars.Slice(0, written));
            return written;
        }

        public int WriteDouble(double value)
        {
            Span<char> chars = stackalloc char[32];
            value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
            WriteAscii(chars.Slice(0, written));
            return written;
        }

        public int WriteFloat(float value)
        {
            Span<char> chars = stackalloc char[32];
            value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
            WriteAscii(chars.Slice(0, written));
            return written;
        }

        public int WriteByteNumber(byte value)
        {
            Span<char> chars = stackalloc char[4];
            value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
            WriteAscii(chars.Slice(0, written));
            return written;
        }

        public void Flush()
        {
            FlushBuffer();
            _inner?.Flush();
        }

        private void FlushBuffer()
        {
            if (_bufCount > 0)
            {
                _inner!.Write(_buf!, 0, _bufCount);
                _bufCount = 0;
            }
        }

        public void Dispose()
        {
            var inner = _inner;
            var buf = _buf;
            if (inner != null && buf != null)
            {
                try
                {
                    FlushBuffer();
                    inner.Flush();
                }
                catch
                {
                }
            }

            _buf = null;
            if (buf != null)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }

            _inner = null;
            if (inner != null && !_leaveOpen)
            {
                inner.Dispose();
            }
        }
    }

    private struct OpenBinaryNode
    {
        public long StartPos;
        public long PropStartPos;
        public long PropEndPos;
        public bool HasChildren;
        public bool AlwaysSentinel;
    }

    internal ref struct FbxArrayScope
    {
        private readonly FbxStreamWriter _owner;
        private readonly bool _isAscii;
        private readonly long _nodeStartPos;
        private readonly long _propStartPos;
        private readonly long _compLenPatchPos;
        private readonly long _payloadStartPos;
        private readonly bool _compressed;
        private ZLibEncoder? _zlibEncoder;
        private byte[]? _chunkBuf;
        private readonly int _chunkCapacity;
        private int _chunkPos;
        private int _lineLen;
        private bool _first;
        private bool _disposed;

        public FbxArrayScope(
            FbxStreamWriter owner,
            bool isAscii,
            long nodeStartPos,
            long propStartPos,
            long compLenPatchPos,
            long payloadStartPos,
            bool compressed,
            ZLibEncoder? zlibEncoder,
            byte[]? chunkBuf,
            int initialLineLen)
        {
            _owner = owner;
            _isAscii = isAscii;
            _nodeStartPos = nodeStartPos;
            _propStartPos = propStartPos;
            _compLenPatchPos = compLenPatchPos;
            _payloadStartPos = payloadStartPos;
            _compressed = compressed;
            _zlibEncoder = zlibEncoder;
            _chunkBuf = chunkBuf;
            _chunkCapacity = chunkBuf != null ? Math.Min(chunkBuf.Length, ArrayChunkSize) : 0;
            _chunkPos = 0;
            _lineLen = initialLineLen;
            _first = true;
            _disposed = false;
        }

        public void WriteDouble(double value)
        {
            if (_isAscii)
            {
                WriteAsciiSeparator();
                _lineLen += _owner.AsciiStream!.WriteDouble(value);
                return;
            }

            if (_chunkPos + 8 > _chunkCapacity)
                FlushBinaryChunk();

            BinaryPrimitives.WriteInt64LittleEndian(_chunkBuf.AsSpan(_chunkPos, 8), BitConverter.DoubleToInt64Bits(value));
            _chunkPos += 8;
        }

        public void WriteFloat(float value)
        {
            if (_isAscii)
            {
                WriteAsciiSeparator();
                _lineLen += _owner.AsciiStream!.WriteFloat(value);
                return;
            }

            if (_chunkPos + 4 > _chunkCapacity)
                FlushBinaryChunk();

            BinaryPrimitives.WriteInt32LittleEndian(_chunkBuf.AsSpan(_chunkPos, 4), BitConverter.SingleToInt32Bits(value));
            _chunkPos += 4;
        }

        public void WriteInt(int value)
        {
            if (_isAscii)
            {
                WriteAsciiSeparator();
                _lineLen += _owner.AsciiStream!.WriteInt(value);
                return;
            }

            if (_chunkPos + 4 > _chunkCapacity)
                FlushBinaryChunk();

            BinaryPrimitives.WriteInt32LittleEndian(_chunkBuf.AsSpan(_chunkPos, 4), value);
            _chunkPos += 4;
        }

        public void WriteLong(long value)
        {
            if (_isAscii)
            {
                WriteAsciiSeparator();
                _lineLen += _owner.AsciiStream!.WriteLong(value);
                return;
            }

            if (_chunkPos + 8 > _chunkCapacity)
                FlushBinaryChunk();

            BinaryPrimitives.WriteInt64LittleEndian(_chunkBuf.AsSpan(_chunkPos, 8), value);
            _chunkPos += 8;
        }

        public void WriteFlatVec3(float[]? data, int dataLen, int vertexIndex)
        {
            int off = vertexIndex * 3;
            if (data != null && off + 2 < dataLen)
            {
                WriteDouble(SanitizeFinite(data[off]));
                WriteDouble(SanitizeFinite(data[off + 1]));
                WriteDouble(SanitizeFinite(data[off + 2]));
            }
            else
            {
                WriteDouble(0.0);
                WriteDouble(0.0);
                WriteDouble(0.0);
            }
        }

        public void WriteLegacyVec3(Vector3 v)
        {
            WriteDouble(SanitizeFinite(v.X));
            WriteDouble(SanitizeFinite(v.Y));
            WriteDouble(SanitizeFinite(v.Z));
        }

        public void WriteFlatTangentXyz(float[]? tangents, int tanLen, int vertexIndex)
        {
            int off = vertexIndex * 4;
            if (tangents != null && off + 2 < tanLen)
            {
                WriteDouble(SanitizeFinite(tangents[off]));
                WriteDouble(SanitizeFinite(tangents[off + 1]));
                WriteDouble(SanitizeFinite(tangents[off + 2]));
            }
            else
            {
                WriteDouble(0.0);
                WriteDouble(0.0);
                WriteDouble(0.0);
            }
        }

        public void WriteLegacyTangentXyz(Vector4 t)
        {
            WriteDouble(SanitizeFinite(t.X));
            WriteDouble(SanitizeFinite(t.Y));
            WriteDouble(SanitizeFinite(t.Z));
        }

        public void WriteFlatBinormal(float[]? normals, int normLen, float[]? tangents, int tanLen, int vertexIndex)
        {
            int nOff = vertexIndex * 3;
            int tOff = vertexIndex * 4;
            float nx = 0f, ny = 0f, nz = 0f;
            if (normals != null && nOff + 2 < normLen)
            {
                nx = normals[nOff];
                ny = normals[nOff + 1];
                nz = normals[nOff + 2];
            }
            float tx = 0f, ty = 0f, tz = 0f, twf = 0f;
            if (tangents != null && tOff + 3 < tanLen)
            {
                tx = tangents[tOff];
                ty = tangents[tOff + 1];
                tz = tangents[tOff + 2];
                twf = tangents[tOff + 3];
            }
            WriteBinormalComponents(nx, ny, nz, tx, ty, tz, twf);
        }

        public void WriteLegacyBinormal(ImportedVertex v)
        {
            var n = v.Normal;
            var t = v.Tangent;
            WriteBinormalComponents(n.X, n.Y, n.Z, t.X, t.Y, t.Z, t.W);
        }

        private void WriteBinormalComponents(float nx, float ny, float nz, float tx, float ty, float tz, float twf)
        {
            double tw = SanitizeFinite(twf);
            if (Math.Abs(tw) < 1e-6) tw = 1.0;
            double bx = ((double)ny * tz - (double)nz * ty) * tw;
            double by = ((double)nz * tx - (double)nx * tz) * tw;
            double bz = ((double)nx * ty - (double)ny * tx) * tw;
            WriteDouble(SanitizeFinite(bx));
            WriteDouble(SanitizeFinite(by));
            WriteDouble(SanitizeFinite(bz));
        }

        public void WriteFlatColor(float[]? colors, int colLen, int vertexIndex)
        {
            int off = vertexIndex * 4;
            if (colors != null && off + 3 < colLen)
            {
                WriteDouble(SanitizeFinite(colors[off]));
                WriteDouble(SanitizeFinite(colors[off + 1]));
                WriteDouble(SanitizeFinite(colors[off + 2]));
                WriteDouble(SanitizeFinite(colors[off + 3]));
            }
            else
            {
                WriteDouble(0.0);
                WriteDouble(0.0);
                WriteDouble(0.0);
                WriteDouble(0.0);
            }
        }

        public void WriteLegacyColor(Color c)
        {
            WriteDouble(SanitizeFinite(c.R));
            WriteDouble(SanitizeFinite(c.G));
            WriteDouble(SanitizeFinite(c.B));
            WriteDouble(SanitizeFinite(c.A));
        }

        private void WriteAsciiSeparator()
        {
            if (!_first)
            {
                var a = _owner.AsciiStream!;
                a.WriteByte((byte)',');
                _lineLen++;
                if (_lineLen >= AsciiArrayMaxLineLength)
                {
                    a.WriteByte((byte)'\n');
                    _lineLen = 0;
                }
            }
            _first = false;
        }

        private void FlushBinaryChunk()
        {
            if (_chunkPos <= 0)
                return;

            var span = _chunkBuf.AsSpan(0, _chunkPos);
            if (_compressed)
            {
                CompressChunk(span);
            }
            else
            {
                _owner.BinaryStream!.Write(span);
            }
            _chunkPos = 0;
        }

        private void CompressChunk(ReadOnlySpan<byte> source)
        {
            var encoder = _zlibEncoder!;
            var bin = _owner.BinaryStream!;
            Span<byte> outSpan = _owner.GetZLibOutputBuffer().AsSpan(0, ZlibOutputChunkSize);

            ReadOnlySpan<byte> remaining = source;
            OperationStatus status;
            do
            {
                status = encoder.Compress(remaining, outSpan, out int consumed, out int written, isFinalBlock: false);
                if (written > 0)
                {
                    bin.Write(outSpan.Slice(0, written));
                }
                remaining = remaining.Slice(consumed);
                if (status == OperationStatus.InvalidData)
                {
                    throw new InvalidDataException("ZLibEncoder returned InvalidData while compressing FBX array.");
                }
            }
            while (!remaining.IsEmpty || status == OperationStatus.DestinationTooSmall);
        }

        private void FinishZLibStream()
        {
            var encoder = _zlibEncoder!;
            var bin = _owner.BinaryStream!;
            Span<byte> outSpan = _owner.GetZLibOutputBuffer().AsSpan(0, ZlibOutputChunkSize);

            while (true)
            {
                OperationStatus status = encoder.Compress(ReadOnlySpan<byte>.Empty, outSpan, out _, out int written, isFinalBlock: true);
                if (written > 0)
                {
                    bin.Write(outSpan.Slice(0, written));
                }
                if (status == OperationStatus.Done)
                {
                    break;
                }
                if (status != OperationStatus.DestinationTooSmall)
                {
                    throw new InvalidDataException($"Unexpected ZLibEncoder finalization status: {status}.");
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_isAscii)
            {
                var a = _owner.AsciiStream!;
                a.WriteByte((byte)'\n');
                a.WriteTabs(_owner.CurrentIndent);
                a.WriteAscii("}\n");
                if (_owner.IsTopLevel)
                    a.WriteByte((byte)'\n');
                return;
            }

            try
            {
                if (_chunkPos > 0)
                    FlushBinaryChunk();
                if (_compressed && _zlibEncoder != null)
                    FinishZLibStream();
            }
            finally
            {
                if (_chunkBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(_chunkBuf);
                    _chunkBuf = null;
                }
                _zlibEncoder = null;
            }

            if (_compressed)
            {
                long payloadEnd = _owner.BinaryStream!.Position;
                int compressedLen = checked((int)(payloadEnd - _payloadStartPos));
                _owner.PatchInt32(_compLenPatchPos, compressedLen);
            }

            long endPos = _owner.BinaryStream!.Position;
            _owner.PatchBinaryNodeHeader(_nodeStartPos, endPos, endPos - _propStartPos);
        }
    }
}
