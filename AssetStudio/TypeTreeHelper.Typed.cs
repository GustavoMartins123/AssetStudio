using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public static partial class TypeTreeHelper
    {
        public static TypeTreeObject ReadTypeTyped(TypeTree m_Types, ObjectReader reader)
        {
            return ReadTypeTyped(m_Types, reader, limits: null);
        }

        public static TypeTreeObject ReadTypeTyped(TypeTree m_Types, ObjectReader reader, AssetReaderLimits? limits)
        {
            using var limitsScope = new ReaderLimitsScope(limits, reader);
            using var resolverScope = new ReferencedTypeResolverScope(m_Types);
            reader.Reset();
            var m_Nodes = m_Types.m_Nodes;
            var nextSibling = GetNextSiblingTable(m_Nodes);
            int initialCapacity = m_Nodes.Count > 1
                ? Math.Min(CountDirectChildren(nextSibling, 1, m_Nodes.Count), MaxInitialCollectionCapacity)
                : 0;
            TypeTreeObject obj = [with(capacity: initialCapacity)];
            for (int i = 1; i < m_Nodes.Count; i++)
            {
                var m_Node = m_Nodes[i];
                var varNameStr = m_Node.m_Name;
                if (HasRegistryFrame(reader, m_Node))
                {
                    obj["references"] = new TypeTreeValue(ReadRegistryFrameTyped(reader, 0));
                }
                obj[varNameStr] = ReadValueTyped(m_Nodes, nextSibling, reader, ref i, depth: 0);
            }
            var readed = reader.Position - reader.byteStart;
            if (readed != reader.byteSize)
            {
                Logger.Info($"Error while read type, read {readed} bytes but expected {reader.byteSize} bytes");
            }
            return obj;
        }

        public static bool TryReadTypeTyped(TypeTree? m_Types, ObjectReader reader, out TypeTreeObject? result, out string? error)
        {
            return TryReadTypeTyped(m_Types, reader, limits: null, out result, out error);
        }

        public static bool TryReadTypeTyped(TypeTree? m_Types, ObjectReader reader, AssetReaderLimits? limits, out TypeTreeObject? result, out string? error)
        {
            result = null;
            error = null;
            if (m_Types?.m_Nodes == null || m_Types.m_Nodes.Count == 0)
            {
                error = "TypeTree is missing or empty.";
                return false;
            }

            try
            {
                result = ReadTypeTyped(m_Types, reader, limits);
                return result != null;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        internal static TypeTreeValue ReadValueTyped(List<TypeTreeNode> m_Nodes, int[] nextSibling, ObjectReader reader, ref int i, int depth)
        {
            ValidateDepth(depth);
            var m_Node = m_Nodes[i];
            var varTypeStr = m_Node.m_Type;
            TypeTreeValue value;
            var align = (m_Node.m_MetaFlag & 0x4000) != 0;
            switch (varTypeStr)
            {
                case "SInt8":
                    CheckObjectBytesAvailable(reader, 1);
                    value = new TypeTreeValue(reader.ReadSByte());
                    break;
                case "UInt8":
                    CheckObjectBytesAvailable(reader, 1);
                    value = new TypeTreeValue(reader.ReadByte());
                    break;
                case "char":
                    value = new TypeTreeValue(ReadCharValue(reader, m_Node.m_ByteSize));
                    break;
                case "short":
                case "SInt16":
                    CheckObjectBytesAvailable(reader, 2);
                    value = new TypeTreeValue(reader.ReadInt16());
                    break;
                case "UInt16":
                case "unsigned short":
                    CheckObjectBytesAvailable(reader, 2);
                    value = new TypeTreeValue(reader.ReadUInt16());
                    break;
                case "int":
                case "SInt32":
                    CheckObjectBytesAvailable(reader, 4);
                    value = new TypeTreeValue(reader.ReadInt32());
                    break;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    CheckObjectBytesAvailable(reader, 4);
                    value = new TypeTreeValue(reader.ReadUInt32());
                    break;
                case "long long":
                case "SInt64":
                    CheckObjectBytesAvailable(reader, 8);
                    value = new TypeTreeValue(reader.ReadInt64());
                    break;
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    CheckObjectBytesAvailable(reader, 8);
                    value = new TypeTreeValue(reader.ReadUInt64());
                    break;
                case "float":
                    CheckObjectBytesAvailable(reader, 4);
                    value = new TypeTreeValue(reader.ReadSingle());
                    break;
                case "double":
                    CheckObjectBytesAvailable(reader, 8);
                    value = new TypeTreeValue(reader.ReadDouble());
                    break;
                case "bool":
                    CheckObjectBytesAvailable(reader, 1);
                    value = new TypeTreeValue(reader.ReadBoolean());
                    break;
                case "string":
                    CheckObjectBytesAvailable(reader, 4);
                    value = new TypeTreeValue(reader.ReadAlignedString());
                    i = nextSibling[i] - 1;
                    break;
                case "map":
                    {
                        int mapEnd = nextSibling[i];
                        if (i + 1 < mapEnd && (m_Nodes[i + 1].m_MetaFlag & 0x4000) != 0)
                            align = true;
                        bool pairAlign = i + 3 < mapEnd && (m_Nodes[i + 3].m_MetaFlag & 0x4000) != 0;
                        int firstIndex = i + 4;
                        int secondIndex = firstIndex < mapEnd ? nextSibling[firstIndex] : mapEnd;
                        i = mapEnd - 1;
                        CheckObjectBytesAvailable(reader, 4);
                        var size = reader.ReadInt32();
                        if (size < 0)
                        {
                            throw new InvalidDataException($"Invalid map size: {size}.");
                        }
                        if (size > 0 && (firstIndex >= mapEnd || secondIndex >= mapEnd))
                        {
                            throw new InvalidDataException("Invalid map TypeTree node layout.");
                        }
                        bool zeroByteElements = ValidateTypeTreeCollectionCount(m_Nodes, nextSibling, reader, size,
                            firstIndex, secondIndex, depth + 1, out bool alignElements);
                        if (zeroByteElements)
                        {
                            AlignZeroByteCollection(reader, alignElements || align);
                            if (size > AssetReaderLimits.DefaultMaxEmptyStructElements)
                            {
                                var key = ReadZeroByteStructShape(m_Nodes, nextSibling, firstIndex);
                                var item = ReadZeroByteStructShape(m_Nodes, nextSibling, secondIndex);
                                value = new TypeTreeValue(new TypeTreeZeroByteCollection(size, new KeyValuePair<object, object>(key, item)));
                                break;
                            }
                        }
                        int initialCapacity = Math.Min(size, MaxInitialCollectionCapacity);
                        List<KeyValuePair<TypeTreeValue, TypeTreeValue>> dic = [with(capacity: initialCapacity)];
                        for (int j = 0; j < size; j++)
                        {
                            long posBefore = reader.Position;
                            int tmp1 = firstIndex;
                            int tmp2 = secondIndex;
                            dic.Add(new KeyValuePair<TypeTreeValue, TypeTreeValue>(
                                ReadValueTyped(m_Nodes, nextSibling, reader, ref tmp1, depth + 1),
                                ReadValueTyped(m_Nodes, nextSibling, reader, ref tmp2, depth + 1)));
                            if (pairAlign)
                            {
                                reader.AlignStream();
                            }
                            if (!zeroByteElements && j == 0 && reader.Position == posBefore)
                                ValidateEmptyCollectionCount(size, "map");
                        }
                        value = new TypeTreeValue(dic);
                        break;
                    }
                case "TypelessData":
                    {
                        CheckObjectBytesAvailable(reader, 4);
                        var size = reader.ReadInt32();
                        ValidateCollectionCount(reader, size, 1, "TypelessData", packed: true);
                        value = new TypeTreeValue(reader.ReadUInt8Array(size));
                        i = nextSibling[i] - 1;
                        break;
                    }
                case "ManagedReferencesRegistry":
                    {
                        if (TryGetManagedReferencesRegistryV1Layout(m_Nodes, nextSibling, i, out int versionIdx, out int protoRefIdx))
                        {
                            int regEnd = nextSibling[i];
                            i = regEnd - 1;
                            TypeTreeObject regObj = [with(capacity: 4)];
                            CheckObjectBytesAvailable(reader, 4);
                            int regVersion = reader.ReadInt32();
                            if ((m_Nodes[versionIdx].m_MetaFlag & 0x4000) != 0)
                            {
                                reader.AlignStream();
                            }
                            regObj[m_Nodes[versionIdx].m_Name] = new TypeTreeValue(regVersion);
                            if (regVersion == 1)
                            {
                                ReadManagedReferencesRegistryV1TypedValue(regObj, m_Nodes, nextSibling, protoRefIdx, reader, depth);
                            }
                            else
                            {
                                for (int j = nextSibling[versionIdx]; j < regEnd; j++)
                                {
                                    regObj[m_Nodes[j].m_Name] = ReadValueTyped(m_Nodes, nextSibling, reader, ref j, depth + 1);
                                }
                            }
                            value = new TypeTreeValue(regObj);
                            break;
                        }
                        goto default;
                    }
                case "ReferencedObject":
                    {
                        int childStart = i + 1;
                        int childEnd = nextSibling[i];
                        i = childEnd - 1;
                        int childCount = Math.Min(CountDirectChildren(nextSibling, childStart, childEnd), MaxInitialCollectionCapacity);
                        TypeTreeObject obj = [with(capacity: childCount)];
                        long rid = 0;
                        string className = string.Empty;
                        string nsName = string.Empty;
                        string asmName = string.Empty;

                        for (int j = childStart; j < childEnd; j++)
                        {
                            var childNode = m_Nodes[j];
                            if (childNode.m_Type == "ReferencedManagedType")
                            {
                                CheckObjectBytesAvailable(reader, 12);
                                bool typeAlign = (childNode.m_MetaFlag & 0x4000) != 0;
                                className = reader.ReadAlignedString();
                                CheckObjectBytesAvailable(reader, 4);
                                nsName = reader.ReadAlignedString();
                                CheckObjectBytesAvailable(reader, 4);
                                asmName = reader.ReadAlignedString();
                                if (typeAlign)
                                {
                                    reader.AlignStream();
                                }
                                TypeTreeObject typeDict = [with(capacity: 3)];
                                typeDict["class"] = new TypeTreeValue(className);
                                typeDict["ns"] = new TypeTreeValue(nsName);
                                typeDict["asm"] = new TypeTreeValue(asmName);
                                obj[childNode.m_Name] = new TypeTreeValue(typeDict);
                                j = nextSibling[j] - 1;
                            }
                            else if (childNode.m_Type == "ReferencedObjectData")
                            {
                                bool dataAlign = (childNode.m_MetaFlag & 0x4000) != 0;
                                TypeTreeObject dataDict = [with(capacity: 0)];
                                if (!string.IsNullOrEmpty(className) && rid != -2)
                                {
                                    var refType = ResolveReferencedType(reader.assetsFile, className, nsName, asmName);
                                    if (refType?.m_Type?.m_Nodes is { Count: > 1 } refNodes)
                                    {
                                        var refNextSibling = GetNextSiblingTable(refNodes);
                                        int refChildCount = Math.Min(CountDirectChildren(refNextSibling, 1, refNodes.Count), MaxInitialCollectionCapacity);
                                        dataDict = [with(capacity: refChildCount)];
                                        for (int r = 1; r < refNodes.Count; r++)
                                        {
                                            var refMember = refNodes[r];
                                            if (refMember.m_Type == "ManagedReferencesRegistry")
                                            {
                                                r = refNextSibling[r] - 1;
                                                continue;
                                            }
                                            dataDict[refMember.m_Name] = ReadValueTyped(refNodes, refNextSibling, reader, ref r, depth + 2);
                                        }
                                        if ((refNodes[0].m_MetaFlag & 0x4000) != 0)
                                        {
                                            reader.AlignStream();
                                        }
                                    }
                                }
                                if (dataAlign)
                                {
                                    reader.AlignStream();
                                }
                                obj[childNode.m_Name] = new TypeTreeValue(dataDict);
                                j = nextSibling[j] - 1;
                            }
                            else if (childNode.m_Name == "rid" && (childNode.m_Type == "SInt64" || childNode.m_Type == "long long"))
                            {
                                CheckObjectBytesAvailable(reader, 8);
                                rid = reader.ReadInt64();
                                if ((childNode.m_MetaFlag & 0x4000) != 0)
                                {
                                    reader.AlignStream();
                                }
                                obj[childNode.m_Name] = new TypeTreeValue(rid);
                            }
                            else
                            {
                                obj[childNode.m_Name] = ReadValueTyped(m_Nodes, nextSibling, reader, ref j, depth + 1);
                            }
                        }
                        value = new TypeTreeValue(obj);
                        break;
                    }
                default:
                    {
                        if (i < m_Nodes.Count - 1 && m_Nodes[i + 1].m_Type == "Array")
                        {
                            int arrayEnd = nextSibling[i];
                            if ((m_Nodes[i + 1].m_MetaFlag & 0x4000) != 0)
                                align = true;
                            int elemIndex = i + 3;
                            i = arrayEnd - 1;
                            CheckObjectBytesAvailable(reader, 4);
                            var size = reader.ReadInt32();
                            if (size < 0)
                            {
                                throw new InvalidDataException($"Invalid Array size: {size}.");
                            }
                            if (size > 0 && elemIndex >= arrayEnd)
                            {
                                throw new InvalidDataException("Invalid Array TypeTree node layout.");
                            }
                            bool packed = size > GetActiveLimits().MaxCollectionElements
                                && (m_Nodes[elemIndex].m_MetaFlag & 0x4000) == 0
                                && TryGetFixedPrimitiveByteSize(m_Nodes[elemIndex], out _);
                            bool zeroByteElements = ValidateTypeTreeCollectionCount(m_Nodes, nextSibling, reader, size,
                                elemIndex, secondIndex: null, depth + 1, out bool alignElements, packed);
                            if (packed)
                            {
                                ValidateDepth(depth + 1);
                                value = new TypeTreeValue(ReadPackedPrimitiveArray(reader, m_Nodes[elemIndex], size));
                                break;
                            }
                            if (zeroByteElements)
                            {
                                AlignZeroByteCollection(reader, alignElements || align);
                                if (size > AssetReaderLimits.DefaultMaxEmptyStructElements)
                                {
                                    value = new TypeTreeValue(new TypeTreeZeroByteCollection(size, ReadZeroByteStructShape(m_Nodes, nextSibling, elemIndex)));
                                    break;
                                }
                            }
                            int initialCapacity = Math.Min(size, MaxInitialCollectionCapacity);
                            List<TypeTreeValue> list = [with(capacity: initialCapacity)];
                            for (int j = 0; j < size; j++)
                            {
                                long posBefore = reader.Position;
                                int tmp = elemIndex;
                                list.Add(ReadValueTyped(m_Nodes, nextSibling, reader, ref tmp, depth + 1));
                                if (!zeroByteElements && j == 0 && reader.Position == posBefore)
                                    ValidateEmptyCollectionCount(size, "Array");
                            }
                            value = new TypeTreeValue(list);
                            break;
                        }
                        else
                        {
                            int childStart = i + 1;
                            int childEnd = nextSibling[i];
                            i = childEnd - 1;
                            int childCount = Math.Min(CountDirectChildren(nextSibling, childStart, childEnd), MaxInitialCollectionCapacity);
                            TypeTreeObject obj = [with(capacity: childCount)];
                            for (int j = childStart; j < childEnd; j++)
                            {
                                var classmember = m_Nodes[j];
                                var name = classmember.m_Name;
                                if (HasRegistryFrame(reader, classmember))
                                {
                                    obj["references"] = new TypeTreeValue(ReadRegistryFrameTyped(reader, depth + 1));
                                }
                                obj[name] = ReadValueTyped(m_Nodes, nextSibling, reader, ref j, depth + 1);
                            }
                            value = new TypeTreeValue(obj);
                            break;
                        }
                    }
            }
            if (align)
                reader.AlignStream();
            return value;
        }

        private static void ReadManagedReferencesRegistryV1TypedValue(
            TypeTreeObject regObj,
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int protoRefIdx,
            ObjectReader reader,
            int depth)
        {
            ValidateDepth(depth + 1);
            GetManagedReferencesRegistryV1PrototypeInfo(
                nodes, nextSibling, protoRefIdx,
                out bool refObjAlign, out bool typeAlign, out bool dataAlign,
                out string typeFieldName, out string dataFieldName,
                out _, out _, out _);

            int entryIndex = 0;
            while (true)
            {
                CheckObjectBytesAvailable(reader, 12);
                string className = reader.ReadAlignedString();
                string nsName = reader.ReadAlignedString();
                string asmName = reader.ReadAlignedString();
                if (typeAlign)
                {
                    reader.AlignStream();
                }

                if (IsManagedReferenceTerminus(className, nsName, asmName))
                {
                    if (refObjAlign)
                    {
                        reader.AlignStream();
                    }
                    break;
                }

                TypeTreeObject dataDict = [with(capacity: 0)];
                if (!string.IsNullOrEmpty(className))
                {
                    var refType = ResolveReferencedType(reader.assetsFile, className, nsName, asmName);
                    if (refType?.m_Type?.m_Nodes is { Count: > 1 } refNodes)
                    {
                        var refNextSibling = GetNextSiblingTable(refNodes);
                        int refChildCount = Math.Min(CountDirectChildren(refNextSibling, 1, refNodes.Count), MaxInitialCollectionCapacity);
                        dataDict = [with(capacity: refChildCount)];
                        for (int r = 1; r < refNodes.Count; r++)
                        {
                            var refMember = refNodes[r];
                            if (refMember.m_Type == "ManagedReferencesRegistry")
                            {
                                r = refNextSibling[r] - 1;
                                continue;
                            }
                            dataDict[refMember.m_Name] = ReadValueTyped(refNodes, refNextSibling, reader, ref r, depth + 2);
                        }
                        if ((refNodes[0].m_MetaFlag & 0x4000) != 0)
                        {
                            reader.AlignStream();
                        }
                    }
                }
                if (dataAlign)
                {
                    reader.AlignStream();
                }
                if (refObjAlign)
                {
                    reader.AlignStream();
                }

                TypeTreeObject typeDict = [with(capacity: 3)];
                typeDict["class"] = new TypeTreeValue(className);
                typeDict["ns"] = new TypeTreeValue(nsName);
                typeDict["asm"] = new TypeTreeValue(asmName);

                TypeTreeObject entryDict = [with(capacity: 2)];
                entryDict[typeFieldName] = new TypeTreeValue(typeDict);
                entryDict[dataFieldName] = new TypeTreeValue(dataDict);

                regObj[entryIndex.ToString("D8", CultureInfo.InvariantCulture)] = new TypeTreeValue(entryDict);
                entryIndex++;
            }
        }

        private static TypeTreeObject ReadRegistryFrameTyped(ObjectReader reader, int depth)
        {
            ValidateDepth(depth);
            long end = ReadRegistryFrameEnd(reader);
            var frame = BoundedReader(reader, end);
            int typeCount = ReadCount(frame, 12);
            var types = new (string Class, string Namespace, string Assembly)[typeCount];
            for (int i = 0; i < types.Length; i++)
            {
                CheckObjectBytesAvailable(frame, 12);
                string cls = frame.ReadAlignedString();
                CheckObjectBytesAvailable(frame, 4);
                string ns = frame.ReadAlignedString();
                CheckObjectBytesAvailable(frame, 4);
                string asm = frame.ReadAlignedString();
                types[i] = (cls, ns, asm);
            }

            int count = ReadCount(frame, 16);
            var entries = new (long Rid, int Type, uint Size)[count];
            for (int i = 0; i < entries.Length; i++)
            {
                entries[i] = (frame.ReadInt64(), frame.ReadInt32(), frame.ReadUInt32());
            }

            int initialCapacity = Math.Min(count, MaxInitialCollectionCapacity);
            List<TypeTreeValue> objects = [with(capacity: initialCapacity)];
            foreach (var entry in entries)
            {
                CheckObjectBytesAvailable(frame, entry.Size);
                long objectEnd = frame.Position + entry.Size;
                TypeTreeObject data = [with(capacity: 0)];
                (string Class, string Namespace, string Assembly) type = ("", "", "");
                if (entry.Type != -1)
                {
                    if ((uint)entry.Type >= (uint)types.Length)
                        throw new InvalidDataException($"Invalid registry type index {entry.Type}.");
                    type = types[entry.Type];
                    var tree = ResolveReferencedType(reader.assetsFile, type.Class, type.Namespace, type.Assembly)?.m_Type;
                    if (tree == null || tree.m_Nodes == null || tree.m_Nodes.Count == 0)
                        throw new InvalidDataException($"Missing or empty registry TypeTree for {type.Class}.");
                    var payload = BoundedReader(frame, objectEnd);
                    var siblings = GetNextSiblingTable(tree.m_Nodes);
                    if (tree.m_Nodes.Count > 1)
                    {
                        int refChildCount = Math.Min(CountDirectChildren(siblings, 1, tree.m_Nodes.Count), MaxInitialCollectionCapacity);
                        data = [with(capacity: refChildCount)];
                    }
                    for (int j = 1; j < tree.m_Nodes.Count; j++)
                    {
                        data[tree.m_Nodes[j].m_Name] = ReadValueTyped(tree.m_Nodes, siblings, payload, ref j, depth + 1);
                    }
                    if ((tree.m_Nodes[0].m_MetaFlag & 0x4000) != 0) payload.AlignStream();
                }
                else if (entry.Rid != -2 || entry.Size != 0)
                {
                    throw new InvalidDataException($"Invalid untyped registry entry {entry.Rid}.");
                }

                if (frame.Position != objectEnd)
                {
                    throw new InvalidDataException($"Managed reference {entry.Rid} did not consume its declared size.");
                }

                TypeTreeObject typeObj = [with(capacity: 3)];
                typeObj["class"] = new TypeTreeValue(type.Class);
                typeObj["ns"] = new TypeTreeValue(type.Namespace);
                typeObj["asm"] = new TypeTreeValue(type.Assembly);

                TypeTreeObject entryObj = [with(capacity: 3)];
                entryObj["rid"] = new TypeTreeValue(entry.Rid);
                entryObj["type"] = new TypeTreeValue(typeObj);
                entryObj["data"] = new TypeTreeValue(data);
                objects.Add(new TypeTreeValue(entryObj));
            }
            if (frame.Position != end)
            {
                throw new InvalidDataException("Unexpected bytes in managed reference registry.");
            }

            TypeTreeObject result = [with(capacity: 2)];
            result["version"] = new TypeTreeValue(3);
            result["RefIds"] = new TypeTreeValue(objects);
            return result;

            static int ReadCount(ObjectReader input, int entrySize)
            {
                CheckObjectBytesAvailable(input, 4);
                int c = input.ReadInt32();
                ValidateCollectionCount(input, c, entrySize, "registry");
                return c;
            }

            static ObjectReader BoundedReader(ObjectReader input, long endPosition) =>
                new(input, input.assetsFile, new ObjectInfo
                {
                    byteStart = input.Position,
                    byteSize = checked((uint)(endPosition - input.Position)),
                    classID = (int)input.type,
                    m_PathID = input.m_PathID
                });
        }

        private static int CountDirectChildren(int[] nextSibling, int start, int end)
        {
            int count = 0;
            for (int j = start; j < end; j = nextSibling[j])
            {
                count++;
            }
            return count;
        }
    }
}
