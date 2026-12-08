using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace AssetStudio.Interchange
{
    /// <summary>
    /// Structural and semantic validator for binary FBX (7400 32-bit / 7500 64-bit) and ASCII FBX files.
    /// Validates binary header/version/footer, node tree framing, geometry/UV/normal/tangent/color layers,
    /// deformers (skinning clusters and blend shapes), materials, bind poses, connections, and animation stacks/curves.
    /// </summary>
    public static class FbxFormatValidator
    {
        private static readonly byte[] BinaryHeaderMagic = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0\u001a\0");
        private static readonly byte[] StandardFooterId = { 0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e };
        private static readonly byte[] StandardFooterExtMagic = { 0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b };

        private sealed class ParsedFbxNode
        {
            public string Name { get; }
            public List<object?> Properties { get; } = new();
            public List<ParsedFbxNode> Children { get; } = new();

            public ParsedFbxNode(string name)
            {
                Name = name;
            }

            public ParsedFbxNode? FindChild(string name)
            {
                for (int i = 0; i < Children.Count; i++)
                {
                    if (string.Equals(Children[i].Name, name, StringComparison.Ordinal))
                    {
                        return Children[i];
                    }
                }
                return null;
            }
        }

        public static FbxValidationResult ValidateFile(string path)
        {
            var result = new FbxValidationResult();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                result.Errors.Add($"FBX file does not exist: '{path}'.");
                return result;
            }

            byte[] bytes = File.ReadAllBytes(path);
            return ValidateBytes(bytes);
        }

        public static FbxValidationResult ValidateBytes(ReadOnlySpan<byte> bytes)
        {
            var result = new FbxValidationResult();
            if (bytes.Length < 27)
            {
                result.Errors.Add($"FBX payload is too small ({bytes.Length} bytes).");
                return result;
            }

            if (IsBinaryHeader(bytes))
            {
                result.IsBinary = true;
                ValidateBinary(bytes, result);
            }
            else
            {
                result.IsBinary = false;
                ValidateAscii(bytes, result);
            }

            return result;
        }

        private static bool IsBinaryHeader(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < BinaryHeaderMagic.Length + 4)
            {
                return false;
            }
            return bytes.Slice(0, BinaryHeaderMagic.Length).SequenceEqual(BinaryHeaderMagic);
        }

        private static void ValidateBinary(ReadOnlySpan<byte> bytes, FbxValidationResult result)
        {
            int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(BinaryHeaderMagic.Length, 4));
            result.Version = version;
            if (version < 7100 || version > 7700)
            {
                result.Errors.Add($"Unsupported binary FBX version {version} (expected 7100..7700).");
                return;
            }

            bool is64Bit = version >= 7500;
            int sentinelSize = is64Bit ? 25 : 13;
            int pos = BinaryHeaderMagic.Length + 4;
            var topNodes = new List<ParsedFbxNode>();
            bool foundTopSentinel = false;
            int totalNodes = 0;

            while (pos < bytes.Length)
            {
                if (pos + sentinelSize > bytes.Length)
                {
                    result.Errors.Add($"Truncated top-level FBX node header at offset {pos}.");
                    return;
                }

                if (IsNullSentinel(bytes, pos, is64Bit))
                {
                    pos += sentinelSize;
                    foundTopSentinel = true;
                    break;
                }

                var node = ReadBinaryNode(bytes, ref pos, is64Bit, result, ref totalNodes, depth: 0);
                if (node == null)
                {
                    return;
                }
                topNodes.Add(node);
            }

            result.NodeCount = totalNodes;
            if (!foundTopSentinel)
            {
                result.Errors.Add("Binary FBX stream is missing the top-level null sentinel record.");
            }

            ValidateBinaryFooter(bytes, pos, version, result);
            ValidateSemanticTree(topNodes, result);
        }

        private static void ValidateBinaryFooter(ReadOnlySpan<byte> bytes, int footerOffset, int expectedVersion, FbxValidationResult result)
        {
            int remaining = bytes.Length - footerOffset;
            if (remaining < 16 + 4 + 1 + 4 + 120 + 16)
            {
                result.Warnings.Add($"Binary FBX footer is shorter than standard Autodesk footer ({remaining} bytes remaining).");
                return;
            }

            bool hasFootId = bytes.Slice(footerOffset, 16).SequenceEqual(StandardFooterId);
            bool hasExtMagic = bytes.Slice(bytes.Length - 16, 16).SequenceEqual(StandardFooterExtMagic);
            int versionPos = bytes.Length - 16 - 120 - 4;
            int footerVersion = versionPos >= footerOffset
                ? BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(versionPos, 4))
                : -1;

            result.HasFooter = hasFootId && hasExtMagic && footerVersion == expectedVersion;
            if (!hasFootId)
            {
                result.Warnings.Add("Binary FBX footer FootId does not match the canonical Autodesk footer ID.");
            }
            if (!hasExtMagic)
            {
                result.Errors.Add("Binary FBX footer extension magic does not match the canonical Autodesk trailer.");
            }
            if (footerVersion != expectedVersion)
            {
                result.Errors.Add($"Binary FBX footer version ({footerVersion}) does not match header version ({expectedVersion}).");
            }
        }

        private static bool IsNullSentinel(ReadOnlySpan<byte> bytes, int pos, bool is64Bit)
        {
            if (is64Bit)
            {
                return BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos, 8)) == 0
                    && BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + 8, 8)) == 0
                    && BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + 16, 8)) == 0
                    && bytes[pos + 24] == 0;
            }

            return BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos, 4)) == 0
                && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4)) == 0
                && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 8, 4)) == 0
                && bytes[pos + 12] == 0;
        }

        private static ParsedFbxNode? ReadBinaryNode(
            ReadOnlySpan<byte> bytes,
            ref int pos,
            bool is64Bit,
            FbxValidationResult result,
            ref int totalNodes,
            int depth)
        {
            if (depth > 128)
            {
                result.Errors.Add("FBX node nesting depth exceeded safety limit (128).");
                return null;
            }

            long endOffset;
            long numProperties;
            long propListLen;
            int nameLen;
            int headerStart = pos;

            if (is64Bit)
            {
                if (pos + 25 > bytes.Length)
                {
                    result.Errors.Add($"Truncated 64-bit FBX node header at offset {pos}.");
                    return null;
                }
                endOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos, 8)));
                numProperties = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + 8, 8)));
                propListLen = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + 16, 8)));
                nameLen = bytes[pos + 24];
                pos += 25;
            }
            else
            {
                if (pos + 13 > bytes.Length)
                {
                    result.Errors.Add($"Truncated 32-bit FBX node header at offset {pos}.");
                    return null;
                }
                endOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos, 4));
                numProperties = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4));
                propListLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 8, 4));
                nameLen = bytes[pos + 12];
                pos += 13;
            }

            if (pos + nameLen > bytes.Length)
            {
                result.Errors.Add($"FBX node name exceeds file bounds at offset {headerStart}.");
                return null;
            }

            string nodeName = Encoding.UTF8.GetString(bytes.Slice(pos, nameLen));
            pos += nameLen;

            if (endOffset <= headerStart || endOffset > bytes.Length)
            {
                result.Errors.Add($"FBX node '{nodeName}' has invalid endOffset {endOffset} (start {headerStart}, fileLength {bytes.Length}).");
                return null;
            }

            long propsEnd = pos + propListLen;
            if (propsEnd > endOffset)
            {
                result.Errors.Add($"FBX node '{nodeName}' property list ({propListLen} bytes) exceeds node endOffset {endOffset}.");
                return null;
            }

            var node = new ParsedFbxNode(nodeName);
            totalNodes++;

            for (long i = 0; i < numProperties; i++)
            {
                if (pos >= propsEnd)
                {
                    result.Errors.Add($"FBX node '{nodeName}' truncated before property {i}/{numProperties}.");
                    return null;
                }

                if (!TryReadProperty(bytes, ref pos, (int)propsEnd, nodeName, result, out var propVal))
                {
                    return null;
                }
                node.Properties.Add(propVal);
            }

            if (pos != propsEnd)
            {
                result.Errors.Add($"FBX node '{nodeName}' property list length mismatch (parsed {pos - (propsEnd - propListLen)}, declared {propListLen}).");
                pos = (int)propsEnd;
            }

            int sentinelSize = is64Bit ? 25 : 13;
            if (pos < endOffset)
            {
                bool foundChildSentinel = false;
                while (pos < endOffset)
                {
                    if (pos + sentinelSize > endOffset)
                    {
                        result.Errors.Add($"FBX node '{nodeName}' has truncated child block at offset {pos}.");
                        return null;
                    }

                    if (IsNullSentinel(bytes, pos, is64Bit))
                    {
                        pos += sentinelSize;
                        foundChildSentinel = true;
                        break;
                    }

                    var child = ReadBinaryNode(bytes, ref pos, is64Bit, result, ref totalNodes, depth + 1);
                    if (child == null)
                    {
                        return null;
                    }
                    node.Children.Add(child);
                }

                if (!foundChildSentinel)
                {
                    result.Errors.Add($"FBX node '{nodeName}' child list is missing its null sentinel.");
                }
            }

            if (pos != endOffset)
            {
                result.Errors.Add($"FBX node '{nodeName}' ended at offset {pos} instead of declared endOffset {endOffset}.");
                pos = (int)endOffset;
            }

            return node;
        }

        private static bool TryReadProperty(
            ReadOnlySpan<byte> bytes,
            ref int pos,
            int propsEnd,
            string nodeName,
            FbxValidationResult result,
            out object? value)
        {
            value = null;
            byte typeCode = bytes[pos++];
            switch ((char)typeCode)
            {
                case 'Y':
                    if (pos + 2 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int16 property."); return false; }
                    value = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(pos, 2));
                    pos += 2;
                    return true;
                case 'C':
                    if (pos + 1 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Bool property."); return false; }
                    value = (bytes[pos++] & 1) != 0;
                    return true;
                case 'I':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int32 property."); return false; }
                    value = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
                    pos += 4;
                    return true;
                case 'F':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Float32 property."); return false; }
                    value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4)));
                    pos += 4;
                    return true;
                case 'D':
                    if (pos + 8 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Float64 property."); return false; }
                    value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(pos, 8)));
                    pos += 8;
                    return true;
                case 'L':
                    if (pos + 8 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int64 property."); return false; }
                    value = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(pos, 8));
                    pos += 8;
                    return true;
                case 'S':
                case 'R':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated string/raw length."); return false; }
                    int strLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
                    pos += 4;
                    if (strLen < 0 || pos + strLen > propsEnd)
                    {
                        result.Errors.Add($"Node '{nodeName}' string/raw length {strLen} exceeds property bounds.");
                        return false;
                    }
                    value = typeCode == (byte)'S'
                        ? Encoding.UTF8.GetString(bytes.Slice(pos, strLen))
                        : bytes.Slice(pos, strLen).ToArray();
                    pos += strLen;
                    return true;
                case 'f':
                case 'd':
                case 'l':
                case 'i':
                case 'b':
                    return TryReadArrayProperty(bytes, ref pos, propsEnd, (char)typeCode, nodeName, result, out value);
                default:
                    result.Errors.Add($"Node '{nodeName}' contains unknown FBX property type code 0x{typeCode:X2}.");
                    return false;
            }
        }

        private static bool TryReadArrayProperty(
            ReadOnlySpan<byte> bytes,
            ref int pos,
            int propsEnd,
            char typeCode,
            string nodeName,
            FbxValidationResult result,
            out object? value)
        {
            value = null;
            if (pos + 12 > propsEnd)
            {
                result.Errors.Add($"Node '{nodeName}' truncated array header.");
                return false;
            }

            int arrayLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
            int encoding = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos + 4, 4));
            int compressedLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos + 8, 4));
            pos += 12;

            if (arrayLength < 0 || compressedLength < 0 || pos + compressedLength > propsEnd)
            {
                result.Errors.Add($"Node '{nodeName}' array bounds invalid (arrayLength={arrayLength}, compressedLength={compressedLength}).");
                return false;
            }

            int elemSize = typeCode switch
            {
                'd' => 8,
                'l' => 8,
                'f' => 4,
                'i' => 4,
                'b' => 1,
                _ => 0
            };

            long expectedRawBytes = (long)arrayLength * elemSize;
            ReadOnlySpan<byte> payloadSlice = bytes.Slice(pos, compressedLength);
            pos += compressedLength;

            byte[] rawBytes;
            if (encoding == 0)
            {
                if (compressedLength != expectedRawBytes)
                {
                    result.Errors.Add($"Node '{nodeName}' raw array byte length {compressedLength} != expected {expectedRawBytes}.");
                    return false;
                }
                rawBytes = payloadSlice.ToArray();
            }
            else if (encoding == 1)
            {
                try
                {
                    using var ms = new MemoryStream(payloadSlice.ToArray());
                    using var z = new ZLibStream(ms, CompressionMode.Decompress);
                    rawBytes = new byte[expectedRawBytes];
                    int totalRead = 0;
                    while (totalRead < rawBytes.Length)
                    {
                        int read = z.Read(rawBytes, totalRead, rawBytes.Length - totalRead);
                        if (read == 0) break;
                        totalRead += read;
                    }
                    if (totalRead != expectedRawBytes)
                    {
                        result.Errors.Add($"Node '{nodeName}' zlib-decompressed array byte length {totalRead} != expected {expectedRawBytes}.");
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Node '{nodeName}' failed to decompress zlib array: {ex.Message}");
                    return false;
                }
            }
            else
            {
                result.Errors.Add($"Node '{nodeName}' has unsupported array encoding {encoding}.");
                return false;
            }

            value = DecodeTypedArray(rawBytes, typeCode, arrayLength);
            return true;
        }

        private static object DecodeTypedArray(byte[] rawBytes, char typeCode, int length)
        {
            ReadOnlySpan<byte> span = rawBytes;
            switch (typeCode)
            {
                case 'd':
                    var d = new double[length];
                    for (int i = 0; i < length; i++)
                        d[i] = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(span.Slice(i * 8, 8)));
                    return d;
                case 'f':
                    var f = new float[length];
                    for (int i = 0; i < length; i++)
                        f[i] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(span.Slice(i * 4, 4)));
                    return f;
                case 'i':
                    var ia = new int[length];
                    for (int i = 0; i < length; i++)
                        ia[i] = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(i * 4, 4));
                    return ia;
                case 'l':
                    var la = new long[length];
                    for (int i = 0; i < length; i++)
                        la[i] = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(i * 8, 8));
                    return la;
                default:
                    return rawBytes;
            }
        }

        private static void ValidateSemanticTree(List<ParsedFbxNode> topNodes, FbxValidationResult result)
        {
            ParsedFbxNode? headerNode = null;
            ParsedFbxNode? globalSettingsNode = null;
            ParsedFbxNode? definitionsNode = null;
            ParsedFbxNode? objectsNode = null;
            ParsedFbxNode? connectionsNode = null;
            ParsedFbxNode? takesNode = null;

            for (int i = 0; i < topNodes.Count; i++)
            {
                var n = topNodes[i];
                switch (n.Name)
                {
                    case "FBXHeaderExtension": headerNode = n; break;
                    case "GlobalSettings": globalSettingsNode = n; break;
                    case "Definitions": definitionsNode = n; break;
                    case "Objects": objectsNode = n; break;
                    case "Connections": connectionsNode = n; break;
                    case "Takes": takesNode = n; break;
                }
            }

            if (headerNode == null) result.Errors.Add("Missing required top-level FBXHeaderExtension node.");
            if (globalSettingsNode == null) result.Errors.Add("Missing required top-level GlobalSettings node.");
            if (definitionsNode == null) result.Warnings.Add("Missing Definitions node.");
            if (objectsNode == null) result.Errors.Add("Missing required top-level Objects node.");
            if (connectionsNode == null) result.Errors.Add("Missing required top-level Connections node.");
            result.HasTakes = takesNode != null;

            if (globalSettingsNode != null)
            {
                ValidateGlobalSettings(globalSettingsNode, result);
            }

            var objectIds = new HashSet<long> { 0L };
            if (objectsNode != null)
            {
                ValidateObjects(objectsNode, objectIds, result);
            }

            if (connectionsNode != null)
            {
                ValidateConnections(connectionsNode, objectIds, result);
            }
        }

        private static void ValidateGlobalSettings(ParsedFbxNode globalSettings, FbxValidationResult result)
        {
            var props70 = globalSettings.FindChild("Properties70");
            if (props70 == null)
            {
                result.Errors.Add("GlobalSettings is missing Properties70.");
                return;
            }

            for (int i = 0; i < props70.Children.Count; i++)
            {
                var p = props70.Children[i];
                if (!string.Equals(p.Name, "P", StringComparison.Ordinal) || p.Properties.Count < 5)
                {
                    continue;
                }

                string? propName = p.Properties[0] as string;
                if (propName == "UpAxis" && p.Properties[4] is int upAxis)
                {
                    result.UpAxis = upAxis;
                }
                else if (propName == "UpAxisSign" && p.Properties[4] is int upAxisSign)
                {
                    result.UpAxisSign = upAxisSign;
                }
                else if (propName == "UnitScaleFactor")
                {
                    if (p.Properties[4] is double d) result.UnitScaleFactor = d;
                    else if (p.Properties[4] is float f) result.UnitScaleFactor = f;
                }
            }

            if (result.UpAxis < 0 || result.UpAxis > 2)
            {
                result.Errors.Add($"GlobalSettings.UpAxis is invalid ({result.UpAxis}; expected 0, 1, or 2).");
            }
            if (!double.IsFinite(result.UnitScaleFactor) || result.UnitScaleFactor <= 0.0)
            {
                result.Errors.Add($"GlobalSettings.UnitScaleFactor must be finite and > 0 (got {result.UnitScaleFactor}).");
            }
        }

        private static void ValidateObjects(ParsedFbxNode objectsNode, HashSet<long> objectIds, FbxValidationResult result)
        {
            for (int i = 0; i < objectsNode.Children.Count; i++)
            {
                var obj = objectsNode.Children[i];
                if (obj.Properties.Count >= 1 && obj.Properties[0] is long id)
                {
                    if (!objectIds.Add(id))
                    {
                        result.Errors.Add($"Duplicate FBX object ID {id} on '{obj.Name}'.");
                    }
                }

                if (obj.Properties.Count >= 2 && obj.Properties[1] is string objName)
                {
                    if (result.IsBinary && objName.Contains("::", StringComparison.Ordinal))
                    {
                        result.Errors.Add($"Binary FBX object '{obj.Name}' uses ASCII '::' separator instead of binary NUL+SOH in '{objName}'.");
                    }
                }

                string subType = obj.Properties.Count >= 3 && obj.Properties[2] is string st ? st : string.Empty;

                switch (obj.Name)
                {
                    case "Model":
                        result.ModelCount++;
                        break;
                    case "Geometry":
                        if (string.Equals(subType, "Mesh", StringComparison.Ordinal))
                        {
                            result.GeometryCount++;
                            ValidateGeometryMesh(obj, result);
                        }
                        break;
                    case "Material":
                        result.MaterialCount++;
                        break;
                    case "Texture":
                        result.TextureCount++;
                        break;
                    case "Pose":
                        if (string.Equals(subType, "BindPose", StringComparison.Ordinal))
                        {
                            result.HasBindPose = true;
                        }
                        break;
                    case "Deformer":
                        ValidateDeformer(obj, subType, result);
                        break;
                    case "AnimationStack":
                        result.AnimStackCount++;
                        break;
                    case "AnimationLayer":
                        result.AnimLayerCount++;
                        break;
                    case "AnimationCurveNode":
                        result.AnimCurveNodeCount++;
                        break;
                    case "AnimationCurve":
                        result.AnimCurveCount++;
                        ValidateAnimationCurve(obj, result);
                        break;
                }
            }
        }

        private static void ValidateGeometryMesh(ParsedFbxNode geo, FbxValidationResult result)
        {
            var verticesNode = geo.FindChild("Vertices");
            var polyIdxNode = geo.FindChild("PolygonVertexIndex");

            int vertexCount = 0;
            if (verticesNode == null || verticesNode.Properties.Count == 0 || verticesNode.Properties[0] is not double[] verts)
            {
                result.Errors.Add("FBX Geometry mesh is missing a double[] Vertices array.");
            }
            else
            {
                if (verts.Length % 3 != 0)
                {
                    result.Errors.Add($"FBX Geometry Vertices array length ({verts.Length}) is not divisible by 3.");
                }
                vertexCount = verts.Length / 3;
                for (int i = 0; i < verts.Length; i++)
                {
                    if (!double.IsFinite(verts[i]))
                    {
                        result.Errors.Add($"FBX Geometry Vertices contains non-finite value at index {i}.");
                        break;
                    }
                }
            }

            if (polyIdxNode == null || polyIdxNode.Properties.Count == 0 || polyIdxNode.Properties[0] is not int[] indices)
            {
                result.Errors.Add("FBX Geometry mesh is missing an int[] PolygonVertexIndex array.");
            }
            else if (vertexCount > 0)
            {
                for (int i = 0; i < indices.Length; i++)
                {
                    int raw = indices[i];
                    int vIdx = raw < 0 ? ~raw : raw;
                    if (vIdx < 0 || vIdx >= vertexCount)
                    {
                        result.Errors.Add($"FBX Geometry PolygonVertexIndex[{i}] resolves to out-of-range vertex {vIdx} (vertexCount={vertexCount}).");
                        break;
                    }
                }
            }

            for (int i = 0; i < geo.Children.Count; i++)
            {
                var child = geo.Children[i];
                switch (child.Name)
                {
                    case "LayerElementNormal":
                        result.NormalLayerCount++;
                        break;
                    case "LayerElementUV":
                        result.UvLayerCount++;
                        var uvArrNode = child.FindChild("UV");
                        if (uvArrNode == null || uvArrNode.Properties.Count == 0 || uvArrNode.Properties[0] is not double[] uvs || uvs.Length % 2 != 0)
                        {
                            result.Errors.Add("FBX LayerElementUV is missing a valid double[] UV array (length divisible by 2).");
                        }
                        break;
                    case "LayerElementTangent":
                        result.TangentLayerCount++;
                        break;
                    case "LayerElementBinormal":
                        result.BinormalLayerCount++;
                        break;
                    case "LayerElementColor":
                        result.ColorLayerCount++;
                        var colorArrNode = child.FindChild("Colors");
                        if (colorArrNode == null || colorArrNode.Properties.Count == 0 || colorArrNode.Properties[0] is not double[] colors || colors.Length % 4 != 0)
                        {
                            result.Errors.Add("FBX LayerElementColor is missing a valid double[] Colors array (length divisible by 4).");
                        }
                        break;
                }
            }
        }

        private static void ValidateDeformer(ParsedFbxNode deformer, string subType, FbxValidationResult result)
        {
            switch (subType)
            {
                case "Skin":
                    result.SkinCount++;
                    break;
                case "Cluster":
                    result.ClusterCount++;
                    var idxNode = deformer.FindChild("Indexes");
                    var weightNode = deformer.FindChild("Weights");
                    if (idxNode != null && weightNode != null
                        && idxNode.Properties.Count > 0 && weightNode.Properties.Count > 0
                        && idxNode.Properties[0] is int[] idxs && weightNode.Properties[0] is double[] weights)
                    {
                        if (idxs.Length != weights.Length)
                        {
                            result.Errors.Add($"FBX Cluster Indexes length ({idxs.Length}) != Weights length ({weights.Length}).");
                        }
                        for (int i = 0; i < weights.Length; i++)
                        {
                            if (!double.IsFinite(weights[i]))
                            {
                                result.Errors.Add($"FBX Cluster Weights contains non-finite value at index {i}.");
                                break;
                            }
                        }
                    }
                    break;
                case "BlendShape":
                    result.BlendShapeCount++;
                    break;
                case "BlendShapeChannel":
                    result.BlendShapeChannelCount++;
                    break;
            }
        }

        private static void ValidateAnimationCurve(ParsedFbxNode curve, FbxValidationResult result)
        {
            var timesNode = curve.FindChild("KeyTime");
            var valuesNode = curve.FindChild("KeyValueFloat");
            if (timesNode == null || valuesNode == null)
            {
                result.Errors.Add("FBX AnimationCurve is missing KeyTime or KeyValueFloat.");
                return;
            }

            if (timesNode.Properties.Count == 0 || timesNode.Properties[0] is not long[] times)
            {
                result.Errors.Add("FBX AnimationCurve KeyTime is not a valid Int64 array.");
                return;
            }

            if (valuesNode.Properties.Count == 0 || valuesNode.Properties[0] is not float[] values)
            {
                result.Errors.Add("FBX AnimationCurve KeyValueFloat is not a valid Float32 array.");
                return;
            }

            if (times.Length != values.Length)
            {
                result.Errors.Add($"FBX AnimationCurve KeyTime length ({times.Length}) != KeyValueFloat length ({values.Length}).");
            }

            for (int i = 1; i < times.Length; i++)
            {
                if (times[i] < times[i - 1])
                {
                    result.Errors.Add($"FBX AnimationCurve KeyTime is not monotonically non-decreasing at index {i} ({times[i]} < {times[i - 1]}).");
                    break;
                }
            }

            for (int i = 0; i < values.Length; i++)
            {
                if (!float.IsFinite(values[i]))
                {
                    result.Errors.Add($"FBX AnimationCurve KeyValueFloat contains non-finite value at index {i}.");
                    break;
                }
            }
        }

        private static void ValidateConnections(ParsedFbxNode connectionsNode, HashSet<long> objectIds, FbxValidationResult result)
        {
            for (int i = 0; i < connectionsNode.Children.Count; i++)
            {
                var c = connectionsNode.Children[i];
                if (!string.Equals(c.Name, "C", StringComparison.Ordinal))
                {
                    continue;
                }

                result.ConnectionCount++;
                if (c.Properties.Count < 3)
                {
                    result.Errors.Add($"FBX Connection[{i}] has fewer than 3 properties.");
                    continue;
                }

                if (c.Properties[1] is long childId && childId != 0 && !objectIds.Contains(childId))
                {
                    result.Errors.Add($"FBX Connection[{i}] references unknown child object ID {childId}.");
                }
                if (c.Properties[2] is long parentId && parentId != 0 && !objectIds.Contains(parentId))
                {
                    result.Errors.Add($"FBX Connection[{i}] references unknown parent object ID {parentId}.");
                }
            }
        }

        private static void ValidateAscii(ReadOnlySpan<byte> bytes, FbxValidationResult result)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == 0)
                {
                    result.Errors.Add($"ASCII FBX contains unexpected NUL byte at offset {i}.");
                    break;
                }
            }

            string text = Encoding.UTF8.GetString(bytes);
            if (!text.Contains("FBXHeaderExtension:", StringComparison.Ordinal))
            {
                result.Errors.Add("ASCII FBX is missing FBXHeaderExtension section.");
            }
            if (!text.Contains("GlobalSettings:", StringComparison.Ordinal))
            {
                result.Errors.Add("ASCII FBX is missing GlobalSettings section.");
            }
            if (!text.Contains("Objects:", StringComparison.Ordinal))
            {
                result.Errors.Add("ASCII FBX is missing Objects section.");
            }
            if (!text.Contains("Connections:", StringComparison.Ordinal))
            {
                result.Errors.Add("ASCII FBX is missing Connections section.");
            }

            result.HasTakes = text.Contains("Takes:", StringComparison.Ordinal);
            result.HasBindPose = text.Contains("\"BindPose\"", StringComparison.Ordinal);

            int braceBalance = 0;
            bool inString = false;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '"')
                {
                    inString = !inString;
                }
                else if (!inString)
                {
                    if (ch == '{') braceBalance++;
                    else if (ch == '}')
                    {
                        braceBalance--;
                        if (braceBalance < 0)
                        {
                            result.Errors.Add("ASCII FBX has unmatched closing brace '}'.");
                            break;
                        }
                    }
                }
            }

            if (braceBalance != 0)
            {
                result.Errors.Add($"ASCII FBX has unbalanced braces (net balance {braceBalance}).");
            }

            int modelCount = 0;
            int geometryCount = 0;
            int materialCount = 0;
            int skinCount = 0;
            int clusterCount = 0;
            int blendShapeCount = 0;
            int blendShapeChannelCount = 0;
            int animStackCount = 0;
            int animLayerCount = 0;
            int animCurveNodeCount = 0;
            int animCurveCount = 0;
            int uvLayerCount = 0;
            int normalLayerCount = 0;
            int tangentLayerCount = 0;
            int binormalLayerCount = 0;
            int colorLayerCount = 0;
            int connectionCount = 0;

            using (var reader = new StringReader(text))
            {
                string? rawLine;
                while ((rawLine = reader.ReadLine()) != null)
                {
                    var line = rawLine.AsSpan().TrimStart();
                    if (line.IsEmpty || line[0] == ';')
                    {
                        continue;
                    }

                    if (line.StartsWith("Model:", StringComparison.Ordinal))
                    {
                        modelCount++;
                    }
                    else if (line.StartsWith("Geometry:", StringComparison.Ordinal)
                        && line.Contains("\"Mesh\" {", StringComparison.Ordinal))
                    {
                        geometryCount++;
                    }
                    else if (line.StartsWith("Material:", StringComparison.Ordinal))
                    {
                        materialCount++;
                    }
                    else if (line.StartsWith("Deformer:", StringComparison.Ordinal))
                    {
                        if (line.Contains("\"Skin\" {", StringComparison.Ordinal)) skinCount++;
                        else if (line.Contains("\"Cluster\" {", StringComparison.Ordinal)) clusterCount++;
                        else if (line.Contains("\"BlendShape\" {", StringComparison.Ordinal)) blendShapeCount++;
                        else if (line.Contains("\"BlendShapeChannel\" {", StringComparison.Ordinal)) blendShapeChannelCount++;
                    }
                    else if (line.StartsWith("AnimationStack:", StringComparison.Ordinal))
                    {
                        animStackCount++;
                    }
                    else if (line.StartsWith("AnimationLayer:", StringComparison.Ordinal))
                    {
                        animLayerCount++;
                    }
                    else if (line.StartsWith("AnimationCurveNode:", StringComparison.Ordinal))
                    {
                        animCurveNodeCount++;
                    }
                    else if (line.StartsWith("AnimationCurve:", StringComparison.Ordinal))
                    {
                        animCurveCount++;
                    }
                    else if (line.StartsWith("LayerElementUV:", StringComparison.Ordinal))
                    {
                        uvLayerCount++;
                    }
                    else if (line.StartsWith("LayerElementNormal:", StringComparison.Ordinal))
                    {
                        normalLayerCount++;
                    }
                    else if (line.StartsWith("LayerElementTangent:", StringComparison.Ordinal))
                    {
                        tangentLayerCount++;
                    }
                    else if (line.StartsWith("LayerElementBinormal:", StringComparison.Ordinal))
                    {
                        binormalLayerCount++;
                    }
                    else if (line.StartsWith("LayerElementColor:", StringComparison.Ordinal))
                    {
                        colorLayerCount++;
                    }
                    else if (line.StartsWith("C: \"", StringComparison.Ordinal))
                    {
                        connectionCount++;
                    }
                }
            }

            result.ModelCount = modelCount;
            result.GeometryCount = geometryCount;
            result.MaterialCount = materialCount;
            result.SkinCount = skinCount;
            result.ClusterCount = clusterCount;
            result.BlendShapeCount = blendShapeCount;
            result.BlendShapeChannelCount = blendShapeChannelCount;
            result.AnimStackCount = animStackCount;
            result.AnimLayerCount = animLayerCount;
            result.AnimCurveNodeCount = animCurveNodeCount;
            result.AnimCurveCount = animCurveCount;
            result.UvLayerCount = uvLayerCount;
            result.NormalLayerCount = normalLayerCount;
            result.TangentLayerCount = tangentLayerCount;
            result.BinormalLayerCount = binormalLayerCount;
            result.ColorLayerCount = colorLayerCount;
            result.ConnectionCount = connectionCount;

            if (text.Contains("FBXVersion: 7500", StringComparison.Ordinal))
            {
                result.Version = 7500;
            }
            else if (text.Contains("FBXVersion: 7400", StringComparison.Ordinal))
            {
                result.Version = 7400;
            }
        }
    }
}
