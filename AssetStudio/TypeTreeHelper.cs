using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace AssetStudio
{
    public static partial class TypeTreeHelper
    {
        private const int MaxRecursionDepth = 64;
        private const int MaxInitialCollectionCapacity = 4096;
        private const int MaxZeroByteCollectionDumpCharacters = 4 * 1024 * 1024;

        private static readonly ConditionalWeakTable<List<TypeTreeNode>, TypeTreeReadPlan> ReadPlanCache = new();

        /// <summary>
        /// Returns a precomputed read plan (next-sibling table and packed node layout descriptors)
        /// for <paramref name="nodes"/>, sharing the canonical plan when <paramref name="nodes"/>
        /// originated from <see cref="TypeTreeCanonicalPool"/>.
        /// </summary>
        public static TypeTreeReadPlan GetReadPlan(List<TypeTreeNode> nodes)
        {
            if (nodes == null)
            {
                throw new ArgumentNullException(nameof(nodes));
            }
            if (nodes.Count == 0)
            {
                return TypeTreeReadPlan.Empty;
            }

            if (TypeTreeCanonicalPool.TryGetCanonicalMetadata(nodes, out var canonical)
                && canonical.ReadPlan.NodeCount == nodes.Count)
            {
                return canonical.ReadPlan;
            }

            if (ReadPlanCache.TryGetValue(nodes, out var cached) && cached.NodeCount == nodes.Count)
            {
                return cached;
            }

            var built = TypeTreeReadPlan.Build(nodes);
            ReadPlanCache.AddOrUpdate(nodes, built);
            return built;
        }

        /// <summary>
        /// Returns a precomputed next-sibling index skip table for <paramref name="nodes"/>,
        /// caching the O(N) scan per node list so subtree traversal avoids <see cref="List{T}"/> allocations.
        /// </summary>
        public static int[] GetNextSiblingTable(List<TypeTreeNode> nodes) => GetReadPlan(nodes).NextSibling;

        [ThreadStatic]
        private static AssetReaderLimits? currentReaderLimits;
        [ThreadStatic]
        private static bool currentReaderLimitsExplicit;
        [ThreadStatic]
        private static int remainingZeroByteCollectionDumpCharacters;
        [ThreadStatic]
        private static int remainingZeroByteMaterializedElements;

        private readonly struct ReaderLimitsScope : IDisposable
        {
            private readonly AssetReaderLimits? previousLimits;
            private readonly bool previousExplicit;
            private readonly int previousMaterializedBudget;

            public ReaderLimitsScope(AssetReaderLimits? limits, ObjectReader? reader)
            {
                previousLimits = currentReaderLimits;
                previousExplicit = currentReaderLimitsExplicit;
                previousMaterializedBudget = remainingZeroByteMaterializedElements;
                if (previousLimits == null)
                {
                    remainingZeroByteMaterializedElements = AssetReaderLimits.DefaultMaxEmptyStructElements;
                }

                if (limits != null)
                {
                    currentReaderLimits = limits;
                    currentReaderLimitsExplicit = true;
                }
                else if (previousLimits != null)
                {
                    currentReaderLimits = previousLimits;
                    currentReaderLimitsExplicit = previousExplicit;
                }
                else
                {
                    var managerLimits = reader?.assetsFile?.assetsManager?.ReaderLimits;
                    if (managerLimits != null && !ReferenceEquals(managerLimits, AssetReaderLimits.Default))
                    {
                        currentReaderLimits = managerLimits;
                        currentReaderLimitsExplicit = true;
                    }
                    else
                    {
                        currentReaderLimits = AssetReaderLimits.Default;
                        currentReaderLimitsExplicit = false;
                    }
                }
            }

            public void Dispose()
            {
                currentReaderLimits = previousLimits;
                currentReaderLimitsExplicit = previousExplicit;
                remainingZeroByteMaterializedElements = previousMaterializedBudget;
            }
        }

        private static AssetReaderLimits GetActiveLimits() =>
            currentReaderLimits ?? AssetReaderLimits.Default;

        private static int GetActiveMaxDepth() =>
            currentReaderLimitsExplicit && currentReaderLimits != null
                ? currentReaderLimits.MaxTypeTreeDepth
                : MaxRecursionDepth;

        internal static void ValidateDepth(int depth)
        {
            int maxDepth = GetActiveMaxDepth();
            if (depth > maxDepth)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.TypeTreeDepthExceeded,
                    AssetOperationStage.Decoding,
                    $"TypeTree traversal recursion depth exceeded limit ({maxDepth}).");
            }
        }

        [ThreadStatic]
        private static Func<string, string, string, TypeTree?>? currentReferencedTypeResolver;

        private static SerializedType? ResolveReferencedType(SerializedFile? assetsFile, string className, string nsName, string asmName) =>
            ResolveReferencedType(assetsFile, className, nsName, asmName, currentReferencedTypeResolver);

        internal static SerializedType? ResolveReferencedType(SerializedFile? assetsFile, string className, string nsName,
            string asmName, Func<string, string, string, TypeTree?>? externalResolver)
        {
            if (string.IsNullOrEmpty(className)) return null;
            if (assetsFile?.m_RefTypes is { Count: > 0 } refTypes)
            {
                SerializedType? exact = null;
                bool hasScriptNames = false;
                foreach (var type in refTypes)
                {
                    hasScriptNames |= type.m_KlassName != null;
                    if (type.m_KlassName != className || type.m_NameSpace != nsName || type.m_AsmName != asmName) continue;
                    if (exact != null)
                        throw new InvalidDataException($"Ambiguous managed type ({nsName}.{className}, {asmName}).");
                    exact = type;
                }
                if (hasScriptNames)
                {
                    if (exact == null || exact.m_Type != null) return exact;
                    var external = externalResolver?.Invoke(className, nsName, asmName);
                    return external == null
                        ? exact
                        : new SerializedType
                        {
                            classID = exact.classID,
                            m_IsStrippedType = exact.m_IsStrippedType,
                            m_ScriptTypeIndex = exact.m_ScriptTypeIndex,
                            m_Type = external,
                            HasEmbeddedTypeTree = exact.HasEmbeddedTypeTree,
                            m_ScriptID = exact.m_ScriptID,
                            m_OldTypeHash = exact.m_OldTypeHash,
                            m_TypeTreeHash = exact.m_TypeTreeHash,
                            m_TypeDependencies = exact.m_TypeDependencies,
                            m_KlassName = exact.m_KlassName,
                            m_NameSpace = exact.m_NameSpace,
                            m_AsmName = exact.m_AsmName
                        };
                }
            }

            // Stripped builds can retain anonymous ref-type hashes. Only the
            // host's assembly registry can identify those scripts.
            var resolved = externalResolver?.Invoke(className, nsName, asmName);
            return resolved == null
                ? null
                : new SerializedType { classID = -1, m_Type = resolved, m_KlassName = className, m_NameSpace = nsName, m_AsmName = asmName };
        }

        private static bool IsManagedReferenceTerminus(string className, string nsName, string asmName) =>
            className == "Terminus" && nsName == "UnityEngine.DMAT" && asmName == "FAKE_ASM";

        // Unity 2019.3-2021.1 serialize ManagedReferencesRegistry v1 with a single ReferencedObject ("00000000")
        // prototype node in the TypeTree, while the binary stream repeats (ReferencedManagedType, ReferencedObjectData)
        // entries until the Terminus / UnityEngine.DMAT / FAKE_ASM sentinel.
        private static bool TryGetManagedReferencesRegistryV1Layout(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int registryIndex,
            out int versionChildIndex,
            out int prototypeRefObjIndex)
        {
            versionChildIndex = -1;
            prototypeRefObjIndex = -1;
            int firstChild = registryIndex + 1;
            int childEnd = nextSibling[registryIndex];
            if (firstChild >= childEnd
                || nodes[firstChild].m_Name != "version"
                || (nodes[firstChild].m_Type != "int" && nodes[firstChild].m_Type != "SInt32"))
            {
                return false;
            }

            int secondChild = nextSibling[firstChild];
            if (secondChild >= childEnd || nodes[secondChild].m_Type != "ReferencedObject")
            {
                return false;
            }

            versionChildIndex = firstChild;
            prototypeRefObjIndex = secondChild;
            return true;
        }

        private static void GetManagedReferencesRegistryV1PrototypeInfo(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int protoRefIdx,
            out bool refObjAlign,
            out bool typeAlign,
            out bool dataAlign,
            out string typeFieldName,
            out string dataFieldName,
            out int refLevel,
            out int typeLevel,
            out int dataLevel)
        {
            var protoNode = nodes[protoRefIdx];
            refObjAlign = (protoNode.m_MetaFlag & 0x4000) != 0;
            refLevel = protoNode.m_Level;
            typeAlign = false;
            dataAlign = false;
            typeFieldName = "type";
            dataFieldName = "data";
            typeLevel = refLevel + 1;
            dataLevel = refLevel + 1;

            int childStart = protoRefIdx + 1;
            int childEnd = nextSibling[protoRefIdx];
            for (int j = childStart; j < childEnd; j++)
            {
                var child = nodes[j];
                if (child.m_Type == "ReferencedManagedType")
                {
                    typeAlign = (child.m_MetaFlag & 0x4000) != 0;
                    typeFieldName = child.m_Name;
                    typeLevel = child.m_Level;
                    j = nextSibling[j] - 1;
                }
                else if (child.m_Type == "ReferencedObjectData")
                {
                    dataAlign = (child.m_MetaFlag & 0x4000) != 0;
                    dataFieldName = child.m_Name;
                    dataLevel = child.m_Level;
                    j = nextSibling[j] - 1;
                }
            }
        }

        private static void ReadManagedReferencesRegistryV1String(
            TextWriter writer,
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int protoRefIdx,
            ObjectReader reader,
            int depth,
            int levelOffset)
        {
            ValidateDepth(depth + 1);
            GetManagedReferencesRegistryV1PrototypeInfo(
                nodes, nextSibling, protoRefIdx,
                out bool refObjAlign, out bool typeAlign, out bool dataAlign,
                out string typeFieldName, out string dataFieldName,
                out int refLevel, out int typeLevel, out int dataLevel);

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

                WriteIndent(writer, refLevel + levelOffset);
                writer.Write("ReferencedObject ");
                WriteFormattedInt32(writer, entryIndex, "D8");
                writer.Write("\r\n");

                WriteIndent(writer, typeLevel + levelOffset);
                writer.Write("ReferencedManagedType ");
                writer.Write(typeFieldName);
                writer.Write("\r\n");

                WriteIndent(writer, typeLevel + levelOffset + 1);
                writer.Write("string class = \"");
                writer.Write(className);
                writer.Write("\"\r\n");

                WriteIndent(writer, typeLevel + levelOffset + 1);
                writer.Write("string ns = \"");
                writer.Write(nsName);
                writer.Write("\"\r\n");

                WriteIndent(writer, typeLevel + levelOffset + 1);
                writer.Write("string asm = \"");
                writer.Write(asmName);
                writer.Write("\"\r\n");

                int dumpDataLevel = dataLevel + levelOffset;
                WriteIndent(writer, dumpDataLevel);
                writer.Write("ReferencedObjectData ");
                writer.Write(dataFieldName);
                writer.Write("\r\n");
                if (!string.IsNullOrEmpty(className))
                {
                    var refType = ResolveReferencedType(reader.assetsFile, className, nsName, asmName);
                    if (refType?.m_Type?.m_Nodes is { Count: > 1 } refNodes)
                    {
                        var refNextSibling = GetNextSiblingTable(refNodes);
                        for (int r = 1; r < refNodes.Count; r++)
                        {
                            if (refNodes[r].m_Type == "ManagedReferencesRegistry")
                            {
                                r = refNextSibling[r] - 1;
                                continue;
                            }
                            ReadStringValueTo(writer, refNodes, refNextSibling, reader, ref r, depth + 2, dumpDataLevel);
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

                entryIndex++;
            }
        }

        private static void ReadManagedReferencesRegistryV1Value(
            OrderedDictionary regObj,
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

                var dataDict = new OrderedDictionary();
                if (!string.IsNullOrEmpty(className))
                {
                    var refType = ResolveReferencedType(reader.assetsFile, className, nsName, asmName);
                    if (refType?.m_Type?.m_Nodes is { Count: > 1 } refNodes)
                    {
                        var refNextSibling = GetNextSiblingTable(refNodes);
                        for (int r = 1; r < refNodes.Count; r++)
                        {
                            var refMember = refNodes[r];
                            if (refMember.m_Type == "ManagedReferencesRegistry")
                            {
                                r = refNextSibling[r] - 1;
                                continue;
                            }
                            dataDict[refMember.m_Name] = ReadValue(refNodes, refNextSibling, reader, ref r, depth + 2);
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

                var entryDict = new OrderedDictionary
                {
                    [typeFieldName] = new OrderedDictionary
                    {
                        ["class"] = className,
                        ["ns"] = nsName,
                        ["asm"] = asmName
                    },
                    [dataFieldName] = dataDict
                };
                regObj[entryIndex.ToString("D8", CultureInfo.InvariantCulture)] = entryDict;
                entryIndex++;
            }
        }

        private static void SkipManagedReferencesRegistryV1(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int protoRefIdx,
            ObjectReader reader,
            int depth,
            FieldVisitor? visitor)
        {
            ValidateDepth(depth + 1);
            GetManagedReferencesRegistryV1PrototypeInfo(
                nodes, nextSibling, protoRefIdx,
                out bool refObjAlign, out bool typeAlign, out bool dataAlign,
                out _, out _, out _, out _, out _);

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

                if (!string.IsNullOrEmpty(className))
                {
                    var refType = ResolveReferencedType(reader.assetsFile, className, nsName, asmName);
                    if (visitor != null && refType?.m_Type?.m_Nodes is not { Count: > 0 })
                        throw new InvalidDataException($"Unknown managed type {nsName}.{className} while locating serialized fields.");
                    if (refType?.m_Type?.m_Nodes is { Count: > 1 } refNodes)
                    {
                        var refNextSibling = GetNextSiblingTable(refNodes);
                        for (int r = 1; r < refNodes.Count; r++)
                        {
                            if (refNodes[r].m_Type == "ManagedReferencesRegistry")
                            {
                                r = refNextSibling[r] - 1;
                                continue;
                            }
                            SkipNodeCore(refNodes, refNextSibling, reader, ref r, depth + 2, visitor);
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
            }
        }

        private readonly struct ReferencedTypeResolverScope : IDisposable
        {
            private readonly Func<string, string, string, TypeTree?>? previous;

            public ReferencedTypeResolverScope(TypeTree m_Type)
            {
                previous = currentReferencedTypeResolver;
                currentReferencedTypeResolver = m_Type.ReferencedTypeResolver ?? previous;
            }

            public void Dispose() => currentReferencedTypeResolver = previous;
        }

        private const string Tabs64 = "\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t\t";

        private sealed class PooledCharTextWriter : TextWriter
        {
            private char[] _buffer;
            private int _length;
            private bool _disposed;

            public PooledCharTextWriter(int initialCapacity) : base(CultureInfo.InvariantCulture)
            {
                _buffer = BigArrayPool<char>.Shared.Rent(Math.Max(256, initialCapacity));
            }

            public override Encoding Encoding => Encoding.Unicode;

            private void EnsureCapacity(int additional)
            {
                long required = (long)_length + additional;
                if (required <= _buffer.Length)
                {
                    return;
                }

                long doubled = (long)_buffer.Length * 2L;
                long target = Math.Max(doubled, required);
                if (target > Array.MaxLength)
                {
                    if (required > Array.MaxLength)
                    {
                        throw new InvalidDataException($"TypeTree text dump size ({required}) exceeds maximum supported length.");
                    }
                    target = required;
                }

                char[] expanded = BigArrayPool<char>.Shared.Rent((int)target);
                _buffer.AsSpan(0, _length).CopyTo(expanded);
                BigArrayPool<char>.Shared.Return(_buffer);
                _buffer = expanded;
            }

            public override void Write(char value)
            {
                EnsureCapacity(1);
                _buffer[_length++] = value;
            }

            public override void Write(string? value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return;
                }

                EnsureCapacity(value.Length);
                value.AsSpan().CopyTo(_buffer.AsSpan(_length));
                _length += value.Length;
            }

            public override void Write(ReadOnlySpan<char> buffer)
            {
                if (buffer.IsEmpty)
                {
                    return;
                }

                EnsureCapacity(buffer.Length);
                buffer.CopyTo(_buffer.AsSpan(_length));
                _length += buffer.Length;
            }

            public override void Write(char[] buffer, int index, int count)
            {
                if (count <= 0)
                {
                    return;
                }

                EnsureCapacity(count);
                buffer.AsSpan(index, count).CopyTo(_buffer.AsSpan(_length));
                _length += count;
            }

            public override string ToString() => new string(_buffer, 0, _length);

            protected override void Dispose(bool disposing)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    var toReturn = _buffer;
                    _buffer = Array.Empty<char>();
                    _length = 0;
                    if (toReturn.Length > 0)
                    {
                        BigArrayPool<char>.Shared.Return(toReturn);
                    }
                }

                base.Dispose(disposing);
            }
        }

        private static void WriteIndent(TextWriter writer, int count)
        {
            while (count >= Tabs64.Length)
            {
                writer.Write(Tabs64.AsSpan());
                count -= Tabs64.Length;
            }

            if (count > 0)
            {
                writer.Write(Tabs64.AsSpan(0, count));
            }
        }

        private static void WriteNodePrefix(TextWriter writer, int level, string varTypeStr, string varNameStr)
        {
            WriteIndent(writer, level);
            writer.Write(varTypeStr);
            writer.Write(' ');
            writer.Write(varNameStr);
        }

        private static void WriteFormattedInt32(TextWriter writer, int value, ReadOnlySpan<char> format)
        {
            Span<char> buffer = stackalloc char[32];
            if (value.TryFormat(buffer, out int written, format, CultureInfo.InvariantCulture))
            {
                writer.Write(buffer.Slice(0, written));
            }
            else
            {
                writer.Write(value.ToString(format.ToString(), CultureInfo.InvariantCulture));
            }
        }

        private static void WriteFormattedValue<T>(TextWriter writer, T value, ReadOnlySpan<char> format) where T : ISpanFormattable
        {
            Span<char> buffer = stackalloc char[64];
            if (value.TryFormat(buffer, out int written, format, CultureInfo.InvariantCulture))
            {
                writer.Write(buffer.Slice(0, written));
            }
            else
            {
                writer.Write(value.ToString(format.IsEmpty ? null : format.ToString(), CultureInfo.InvariantCulture));
            }
        }

        public static string ReadTypeString(TypeTree m_Type, ObjectReader reader)
        {
            return ReadTypeString(m_Type, reader, limits: null);
        }

        public static string ReadTypeString(TypeTree m_Type, ObjectReader reader, AssetReaderLimits? limits)
        {
            ArgumentNullException.ThrowIfNull(m_Type);
            ArgumentNullException.ThrowIfNull(reader);

            int initialCapacity = (int)Math.Clamp((long)reader.byteSize * 4L, 256L, 64L * 1024L);
            using var writer = new PooledCharTextWriter(initialCapacity);
            ReadTypeStringTo(writer, m_Type, reader, limits);
            return writer.ToString();
        }

        public static void ReadTypeStringTo(TextWriter writer, TypeTree m_Type, ObjectReader reader, AssetReaderLimits? limits = null)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(m_Type);
            ArgumentNullException.ThrowIfNull(reader);

            using var limitsScope = new ReaderLimitsScope(limits, reader);
            using var resolverScope = new ReferencedTypeResolverScope(m_Type);
            reader.Reset();
            var m_Nodes = m_Type.m_Nodes;
            var nextSibling = GetNextSiblingTable(m_Nodes);
            int previousDumpBudget = remainingZeroByteCollectionDumpCharacters;
            remainingZeroByteCollectionDumpCharacters = MaxZeroByteCollectionDumpCharacters;
            try
            {
                for (int i = 0; i < m_Nodes.Count; i++)
                    ReadStringValueTo(writer, m_Nodes, nextSibling, reader, ref i, depth: 0, levelOffset: 0);
            }
            finally
            {
                remainingZeroByteCollectionDumpCharacters = previousDumpBudget;
            }
            var readed = reader.Position - reader.byteStart;
            if (readed != reader.byteSize)
            {
                if (reader.HasSharedTypeTrees)
                    throw new InvalidDataException($"TypeTree consumed {readed} of {reader.byteSize} bytes for PathID {reader.m_PathID}.");
                Logger.Info($"Error while read type, read {readed} bytes but expected {reader.byteSize} bytes");
            }
        }

        private static void ReadStringValue(StringBuilder sb, List<TypeTreeNode> m_Nodes, int[] nextSibling, ObjectReader reader, ref int i, int depth, int levelOffset = 0)
        {
            using var writer = new StringWriter(sb, CultureInfo.InvariantCulture);
            ReadStringValueTo(writer, m_Nodes, nextSibling, reader, ref i, depth, levelOffset);
        }

        private static void ReadStringValueTo(TextWriter writer, List<TypeTreeNode> m_Nodes, int[] nextSibling, ObjectReader reader, ref int i, int depth, int levelOffset = 0)
        {
            ValidateDepth(depth);
            var m_Node = m_Nodes[i];
            long levelLong = (long)m_Node.m_Level + levelOffset;
            if (levelLong < 0 || levelLong > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid TypeTree node level: {levelLong}.");
            }
            var level = (int)levelLong;
            if (HasRegistryFrame(reader, m_Node))
            {
                var frameSb = new StringBuilder();
                ReadRegistryFrame(reader, depth, frameSb, level);
                foreach (var chunk in frameSb.GetChunks())
                {
                    writer.Write(chunk.Span);
                }
            }
            var varTypeStr = m_Node.m_Type;
            var varNameStr = m_Node.m_Name;
            var align = (m_Node.m_MetaFlag & 0x4000) != 0;
            switch (varTypeStr)
            {
                case "SInt8":
                    CheckObjectBytesAvailable(reader, 1);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadSByte(), default);
                    writer.Write("\r\n");
                    break;
                case "UInt8":
                    CheckObjectBytesAvailable(reader, 1);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadByte(), default);
                    writer.Write("\r\n");
                    break;
                case "char":
                    {
                        char ch = ReadCharValue(reader, m_Node.m_ByteSize);
                        WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                        writer.Write(" = ");
                        writer.Write(ch);
                        writer.Write("\r\n");
                        break;
                    }
                case "short":
                case "SInt16":
                    CheckObjectBytesAvailable(reader, 2);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadInt16(), default);
                    writer.Write("\r\n");
                    break;
                case "UInt16":
                case "unsigned short":
                    CheckObjectBytesAvailable(reader, 2);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadUInt16(), default);
                    writer.Write("\r\n");
                    break;
                case "int":
                case "SInt32":
                    CheckObjectBytesAvailable(reader, 4);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadInt32(), default);
                    writer.Write("\r\n");
                    break;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    CheckObjectBytesAvailable(reader, 4);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadUInt32(), default);
                    writer.Write("\r\n");
                    break;
                case "long long":
                case "SInt64":
                    CheckObjectBytesAvailable(reader, 8);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadInt64(), default);
                    writer.Write("\r\n");
                    break;
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    CheckObjectBytesAvailable(reader, 8);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadUInt64(), default);
                    writer.Write("\r\n");
                    break;
                case "float":
                    CheckObjectBytesAvailable(reader, 4);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadSingle(), "G9");
                    writer.Write("\r\n");
                    break;
                case "double":
                    CheckObjectBytesAvailable(reader, 8);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = ");
                    WriteFormattedValue(writer, reader.ReadDouble(), "G17");
                    writer.Write("\r\n");
                    break;
                case "bool":
                    CheckObjectBytesAvailable(reader, 1);
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(reader.ReadBoolean() ? " = True\r\n" : " = False\r\n");
                    break;
                case "string":
                    CheckObjectBytesAvailable(reader, 4);
                    var str = reader.ReadAlignedString();
                    WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                    writer.Write(" = \"");
                    writer.Write(str);
                    writer.Write("\"\r\n");
                    i = nextSibling[i] - 1;
                    break;
                case "map":
                    {
                        int mapEnd = nextSibling[i];
                        if (i + 1 < mapEnd && (m_Nodes[i + 1].m_MetaFlag & 0x4000) != 0)
                            align = true;
                        bool pairAlign = i + 3 < mapEnd && (m_Nodes[i + 3].m_MetaFlag & 0x4000) != 0;
                        WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                        writer.Write("\r\n");
                        WriteIndent(writer, level + 1);
                        writer.Write("Array Array\r\n");
                        CheckObjectBytesAvailable(reader, 4);
                        var size = reader.ReadInt32();
                        int firstIndex = i + 4;
                        int secondIndex = firstIndex < mapEnd ? nextSibling[firstIndex] : mapEnd;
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
                        WriteIndent(writer, level + 1);
                        writer.Write("int size = ");
                        WriteFormattedValue(writer, size, default);
                        writer.Write("\r\n");
                        i = mapEnd - 1;
                        if (zeroByteElements)
                        {
                            if (size > 0)
                                ReserveZeroByteCollectionDumpCharacters(m_Nodes, firstIndex, mapEnd, level, levelOffset, size, isMap: true);
                            AlignZeroByteCollection(reader, alignElements || align);
                        }
                        for (int j = 0; j < size; j++)
                        {
                            long posBefore = reader.Position;
                            WriteIndent(writer, level + 2);
                            writer.Write('[');
                            WriteFormattedValue(writer, j, default);
                            writer.Write("]\r\n");
                            WriteIndent(writer, level + 2);
                            writer.Write("pair data\r\n");
                            int tmp1 = firstIndex;
                            int tmp2 = secondIndex;
                            ReadStringValueTo(writer, m_Nodes, nextSibling, reader, ref tmp1, depth + 1, levelOffset);
                            ReadStringValueTo(writer, m_Nodes, nextSibling, reader, ref tmp2, depth + 1, levelOffset);
                            if (pairAlign)
                            {
                                reader.AlignStream();
                            }
                            if (!zeroByteElements && j == 0 && reader.Position == posBefore)
                            {
                                ValidateEmptyCollectionCount(size, "map");
                                if (size > 1)
                                    ReserveZeroByteCollectionDumpCharacters(m_Nodes, firstIndex, mapEnd, level, levelOffset, size - 1, isMap: true);
                            }
                        }
                        break;
                    }
                case "TypelessData":
                    {
                        CheckObjectBytesAvailable(reader, 4);
                        var size = reader.ReadInt32();
                        ValidateCollectionCount(reader, size, 1, "TypelessData", packed: true);
                        AdvanceObjectBytes(reader, size);
                        i = nextSibling[i] - 1;
                        WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                        writer.Write("\r\n");
                        WriteIndent(writer, level);
                        writer.Write("int size = ");
                        WriteFormattedValue(writer, size, default);
                        writer.Write("\r\n");
                        break;
                    }
                case "ManagedReferencesRegistry":
                    {
                        if (TryGetManagedReferencesRegistryV1Layout(m_Nodes, nextSibling, i, out int versionIdx, out int protoRefIdx))
                        {
                            WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                            writer.Write("\r\n");
                            int regEnd = nextSibling[i];
                            i = regEnd - 1;
                            CheckObjectBytesAvailable(reader, 4);
                            int regVersion = reader.ReadInt32();
                            WriteNodePrefix(writer, m_Nodes[versionIdx].m_Level + levelOffset, m_Nodes[versionIdx].m_Type, m_Nodes[versionIdx].m_Name);
                            writer.Write(" = ");
                            WriteFormattedValue(writer, regVersion, default);
                            writer.Write("\r\n");
                            if ((m_Nodes[versionIdx].m_MetaFlag & 0x4000) != 0)
                            {
                                reader.AlignStream();
                            }
                            if (regVersion == 1)
                            {
                                ReadManagedReferencesRegistryV1String(writer, m_Nodes, nextSibling, protoRefIdx, reader, depth, levelOffset);
                            }
                            else
                            {
                                for (int j = nextSibling[versionIdx]; j < regEnd; j++)
                                {
                                    ReadStringValueTo(writer, m_Nodes, nextSibling, reader, ref j, depth + 1, levelOffset);
                                }
                            }
                            break;
                        }
                        goto default;
                    }
                case "ReferencedObject":
                    {
                        WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                        writer.Write("\r\n");
                        int childStart = i + 1;
                        int childEnd = nextSibling[i];
                        i = childEnd - 1;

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
                                int typeLevel = childNode.m_Level + levelOffset;
                                WriteNodePrefix(writer, typeLevel, childNode.m_Type, childNode.m_Name);
                                writer.Write("\r\n");
                                className = reader.ReadAlignedString();
                                WriteIndent(writer, typeLevel + 1);
                                writer.Write("string class = \"");
                                writer.Write(className);
                                writer.Write("\"\r\n");
                                CheckObjectBytesAvailable(reader, 4);
                                nsName = reader.ReadAlignedString();
                                WriteIndent(writer, typeLevel + 1);
                                writer.Write("string ns = \"");
                                writer.Write(nsName);
                                writer.Write("\"\r\n");
                                CheckObjectBytesAvailable(reader, 4);
                                asmName = reader.ReadAlignedString();
                                WriteIndent(writer, typeLevel + 1);
                                writer.Write("string asm = \"");
                                writer.Write(asmName);
                                writer.Write("\"\r\n");
                                if (typeAlign)
                                {
                                    reader.AlignStream();
                                }
                                j = nextSibling[j] - 1;
                            }
                            else if (childNode.m_Type == "ReferencedObjectData")
                            {
                                bool dataAlign = (childNode.m_MetaFlag & 0x4000) != 0;
                                int dataLevel = childNode.m_Level + levelOffset;
                                WriteNodePrefix(writer, dataLevel, childNode.m_Type, childNode.m_Name);
                                writer.Write("\r\n");
                                if (!string.IsNullOrEmpty(className) && rid != -2)
                                {
                                    var refType = ResolveReferencedType(reader.assetsFile, className, nsName, asmName);
                                    if (refType?.m_Type?.m_Nodes is { Count: > 1 } refNodes)
                                    {
                                        var refNextSibling = GetNextSiblingTable(refNodes);
                                        for (int r = 1; r < refNodes.Count; r++)
                                        {
                                            if (refNodes[r].m_Type == "ManagedReferencesRegistry")
                                            {
                                                r = refNextSibling[r] - 1;
                                                continue;
                                            }
                                            ReadStringValueTo(writer, refNodes, refNextSibling, reader, ref r, depth + 2, dataLevel);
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
                                j = nextSibling[j] - 1;
                            }
                            else if (childNode.m_Name == "rid" && (childNode.m_Type == "SInt64" || childNode.m_Type == "long long"))
                            {
                                CheckObjectBytesAvailable(reader, 8);
                                rid = reader.ReadInt64();
                                WriteNodePrefix(writer, childNode.m_Level + levelOffset, childNode.m_Type, "rid");
                                writer.Write(" = ");
                                WriteFormattedValue(writer, rid, default);
                                writer.Write("\r\n");
                                if ((childNode.m_MetaFlag & 0x4000) != 0)
                                {
                                    reader.AlignStream();
                                }
                            }
                            else
                            {
                                ReadStringValueTo(writer, m_Nodes, nextSibling, reader, ref j, depth + 1, levelOffset);
                            }
                        }
                        break;
                    }
                default:
                    {
                        if (i < m_Nodes.Count - 1 && m_Nodes[i + 1].m_Type == "Array") //Array
                        {
                            int arrayEnd = nextSibling[i];
                            if ((m_Nodes[i + 1].m_MetaFlag & 0x4000) != 0)
                                align = true;
                            WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                            writer.Write("\r\n");
                            WriteIndent(writer, level + 1);
                            writer.Write("Array Array\r\n");
                            CheckObjectBytesAvailable(reader, 4);
                            var size = reader.ReadInt32();
                            int elemIndex = i + 3;
                            if (size < 0)
                            {
                                throw new InvalidDataException($"Invalid Array size: {size}.");
                            }
                            if (size > 0 && elemIndex >= arrayEnd)
                            {
                                throw new InvalidDataException("Invalid Array TypeTree node layout.");
                            }
                            bool zeroByteElements = ValidateTypeTreeCollectionCount(m_Nodes, nextSibling, reader, size,
                                elemIndex, secondIndex: null, depth + 1, out bool alignElements);
                            WriteIndent(writer, level + 1);
                            writer.Write("int size = ");
                            WriteFormattedValue(writer, size, default);
                            writer.Write("\r\n");
                            i = arrayEnd - 1;
                            if (zeroByteElements)
                            {
                                if (size > 0)
                                    ReserveZeroByteCollectionDumpCharacters(m_Nodes, elemIndex, arrayEnd, level, levelOffset, size, isMap: false);
                                AlignZeroByteCollection(reader, alignElements || align);
                            }
                            for (int j = 0; j < size; j++)
                            {
                                long posBefore = reader.Position;
                                WriteIndent(writer, level + 2);
                                writer.Write('[');
                                WriteFormattedValue(writer, j, default);
                                writer.Write("]\r\n");
                                int tmp = elemIndex;
                                ReadStringValueTo(writer, m_Nodes, nextSibling, reader, ref tmp, depth + 1, levelOffset);
                                if (!zeroByteElements && j == 0 && reader.Position == posBefore)
                                {
                                    ValidateEmptyCollectionCount(size, "Array");
                                    if (size > 1)
                                        ReserveZeroByteCollectionDumpCharacters(m_Nodes, elemIndex, arrayEnd, level, levelOffset, size - 1, isMap: false);
                                }
                            }
                            break;
                        }
                        else //Class
                        {
                            WriteNodePrefix(writer, level, varTypeStr, varNameStr);
                            writer.Write("\r\n");
                            int childStart = i + 1;
                            int childEnd = nextSibling[i];
                            i = childEnd - 1;
                            for (int j = childStart; j < childEnd; j++)
                            {
                                ReadStringValueTo(writer, m_Nodes, nextSibling, reader, ref j, depth + 1, levelOffset);
                            }
                            break;
                        }
                    }
            }
            if (align)
                reader.AlignStream();
        }

        public static OrderedDictionary ReadType(TypeTree m_Types, ObjectReader reader)
        {
            return ReadType(m_Types, reader, limits: null);
        }

        public static OrderedDictionary ReadType(TypeTree m_Types, ObjectReader reader, AssetReaderLimits? limits)
        {
            using var limitsScope = new ReaderLimitsScope(limits, reader);
            using var resolverScope = new ReferencedTypeResolverScope(m_Types);
            reader.Reset();
            var obj = new OrderedDictionary();
            var m_Nodes = m_Types.m_Nodes;
            var nextSibling = GetNextSiblingTable(m_Nodes);
            for (int i = 1; i < m_Nodes.Count; i++)
            {
                var m_Node = m_Nodes[i];
                var varNameStr = m_Node.m_Name;
                if (HasRegistryFrame(reader, m_Node))
                    obj["references"] = ReadRegistryFrame(reader, 0);
                obj[varNameStr] = ReadValue(m_Nodes, nextSibling, reader, ref i, depth: 0);
            }
            var readed = reader.Position - reader.byteStart;
            if (readed != reader.byteSize)
            {
                Logger.Info($"Error while read type, read {readed} bytes but expected {reader.byteSize} bytes");
            }
            return obj;
        }

        public static bool TryReadType(TypeTree? m_Types, ObjectReader reader, out OrderedDictionary? result, out string? error)
        {
            return TryReadType(m_Types, reader, limits: null, out result, out error);
        }

        public static bool TryReadType(TypeTree? m_Types, ObjectReader reader, AssetReaderLimits? limits, out OrderedDictionary? result, out string? error)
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
                result = ReadType(m_Types, reader, limits);
                return result != null;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        private static object ReadValue(List<TypeTreeNode> m_Nodes, int[] nextSibling, ObjectReader reader, ref int i, int depth)
        {
            ValidateDepth(depth);
            var m_Node = m_Nodes[i];
            var varTypeStr = m_Node.m_Type;
            object value;
            var align = (m_Node.m_MetaFlag & 0x4000) != 0;
            switch (varTypeStr)
            {
                case "SInt8":
                    CheckObjectBytesAvailable(reader, 1);
                    value = reader.ReadSByte();
                    break;
                case "UInt8":
                    CheckObjectBytesAvailable(reader, 1);
                    value = reader.ReadByte();
                    break;
                case "char":
                    value = ReadCharValue(reader, m_Node.m_ByteSize);
                    break;
                case "short":
                case "SInt16":
                    CheckObjectBytesAvailable(reader, 2);
                    value = reader.ReadInt16();
                    break;
                case "UInt16":
                case "unsigned short":
                    CheckObjectBytesAvailable(reader, 2);
                    value = reader.ReadUInt16();
                    break;
                case "int":
                case "SInt32":
                    CheckObjectBytesAvailable(reader, 4);
                    value = reader.ReadInt32();
                    break;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    CheckObjectBytesAvailable(reader, 4);
                    value = reader.ReadUInt32();
                    break;
                case "long long":
                case "SInt64":
                    CheckObjectBytesAvailable(reader, 8);
                    value = reader.ReadInt64();
                    break;
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    CheckObjectBytesAvailable(reader, 8);
                    value = reader.ReadUInt64();
                    break;
                case "float":
                    CheckObjectBytesAvailable(reader, 4);
                    value = reader.ReadSingle();
                    break;
                case "double":
                    CheckObjectBytesAvailable(reader, 8);
                    value = reader.ReadDouble();
                    break;
                case "bool":
                    CheckObjectBytesAvailable(reader, 1);
                    value = reader.ReadBoolean();
                    break;
                case "string":
                    CheckObjectBytesAvailable(reader, 4);
                    value = reader.ReadAlignedString();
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
                            if (size > 0)
                            {
                                var key = ReadZeroByteStructShape(m_Nodes, nextSibling, firstIndex);
                                var item = ReadZeroByteStructShape(m_Nodes, nextSibling, secondIndex);
                                var pair = new KeyValuePair<object, object>(key, item);
                                if (!TryReserveZeroByteMaterializedElements(size))
                                {
                                    value = new TypeTreeZeroByteCollection(size, pair);
                                    break;
                                }
                                var sharedDic = new List<KeyValuePair<object, object>>(size);
                                for (int j = 0; j < size; j++)
                                    sharedDic.Add(pair);
                                value = sharedDic;
                                break;
                            }
                        }
                        var dic = new List<KeyValuePair<object, object>>(Math.Min(size, MaxInitialCollectionCapacity));
                        value = dic;
                        for (int j = 0; j < size; j++)
                        {
                            long posBefore = reader.Position;
                            int tmp1 = firstIndex;
                            int tmp2 = secondIndex;
                            var pair = new KeyValuePair<object, object>(
                                ReadValue(m_Nodes, nextSibling, reader, ref tmp1, depth + 1),
                                ReadValue(m_Nodes, nextSibling, reader, ref tmp2, depth + 1));
                            if (pairAlign)
                            {
                                reader.AlignStream();
                            }
                            if (!zeroByteElements && j == 0 && reader.Position == posBefore)
                            {
                                ValidateEmptyCollectionCount(size, "map");
                                var frozenPair = new KeyValuePair<object, object>(
                                    FreezeZeroByteValue(pair.Key),
                                    FreezeZeroByteValue(pair.Value));
                                if (!TryReserveZeroByteMaterializedElements(size))
                                {
                                    value = new TypeTreeZeroByteCollection(size, frozenPair);
                                    break;
                                }
                                for (int r = 0; r < size; r++)
                                    dic.Add(frozenPair);
                                break;
                            }
                            dic.Add(pair);
                        }
                        break;
                    }
                case "TypelessData":
                    {
                        CheckObjectBytesAvailable(reader, 4);
                        var size = reader.ReadInt32();
                        ValidateCollectionCount(reader, size, 1, "TypelessData", packed: true);
                        value = reader.ReadUInt8Array(size);
                        i = nextSibling[i] - 1;
                        break;
                    }
                case "ManagedReferencesRegistry":
                    {
                        if (TryGetManagedReferencesRegistryV1Layout(m_Nodes, nextSibling, i, out int versionIdx, out int protoRefIdx))
                        {
                            int regEnd = nextSibling[i];
                            i = regEnd - 1;
                            var regObj = new OrderedDictionary();
                            CheckObjectBytesAvailable(reader, 4);
                            int regVersion = reader.ReadInt32();
                            if ((m_Nodes[versionIdx].m_MetaFlag & 0x4000) != 0)
                            {
                                reader.AlignStream();
                            }
                            regObj[m_Nodes[versionIdx].m_Name] = regVersion;
                            if (regVersion == 1)
                            {
                                ReadManagedReferencesRegistryV1Value(regObj, m_Nodes, nextSibling, protoRefIdx, reader, depth);
                            }
                            else
                            {
                                for (int j = nextSibling[versionIdx]; j < regEnd; j++)
                                {
                                    regObj[m_Nodes[j].m_Name] = ReadValue(m_Nodes, nextSibling, reader, ref j, depth + 1);
                                }
                            }
                            value = regObj;
                            break;
                        }
                        goto default;
                    }
                case "ReferencedObject":
                    {
                        int childStart = i + 1;
                        int childEnd = nextSibling[i];
                        i = childEnd - 1;
                        var obj = new OrderedDictionary();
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
                                var typeDict = new OrderedDictionary
                                {
                                    ["class"] = className,
                                    ["ns"] = nsName,
                                    ["asm"] = asmName
                                };
                                obj[childNode.m_Name] = typeDict;
                                j = nextSibling[j] - 1;
                            }
                            else if (childNode.m_Type == "ReferencedObjectData")
                            {
                                bool dataAlign = (childNode.m_MetaFlag & 0x4000) != 0;
                                var dataDict = new OrderedDictionary();
                                if (!string.IsNullOrEmpty(className) && rid != -2)
                                {
                                    var refType = ResolveReferencedType(reader.assetsFile, className, nsName, asmName);
                                    if (refType?.m_Type?.m_Nodes is { Count: > 1 } refNodes)
                                    {
                                        var refNextSibling = GetNextSiblingTable(refNodes);
                                        for (int r = 1; r < refNodes.Count; r++)
                                        {
                                            var refMember = refNodes[r];
                                            if (refMember.m_Type == "ManagedReferencesRegistry")
                                            {
                                                r = refNextSibling[r] - 1;
                                                continue;
                                            }
                                            dataDict[refMember.m_Name] = ReadValue(refNodes, refNextSibling, reader, ref r, depth + 2);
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
                                obj[childNode.m_Name] = dataDict;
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
                                obj[childNode.m_Name] = rid;
                            }
                            else
                            {
                                obj[childNode.m_Name] = ReadValue(m_Nodes, nextSibling, reader, ref j, depth + 1);
                            }
                        }
                        value = obj;
                        break;
                    }
                default:
                    {
                        if (i < m_Nodes.Count - 1 && m_Nodes[i + 1].m_Type == "Array") //Array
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
                                value = ReadPackedPrimitiveArray(reader, m_Nodes[elemIndex], size);
                                break;
                            }
                            if (zeroByteElements)
                            {
                                AlignZeroByteCollection(reader, alignElements || align);
                                if (size > 0)
                                {
                                    var shape = ReadZeroByteStructShape(m_Nodes, nextSibling, elemIndex);
                                    if (!TryReserveZeroByteMaterializedElements(size))
                                    {
                                        value = new TypeTreeZeroByteCollection(size, shape);
                                        break;
                                    }
                                    var sharedList = new List<object>(size);
                                    for (int j = 0; j < size; j++)
                                        sharedList.Add(shape);
                                    value = sharedList;
                                    break;
                                }
                            }
                            var list = new List<object>(Math.Min(size, MaxInitialCollectionCapacity));
                            value = list;
                            for (int j = 0; j < size; j++)
                            {
                                long posBefore = reader.Position;
                                int tmp = elemIndex;
                                var item = ReadValue(m_Nodes, nextSibling, reader, ref tmp, depth + 1);
                                if (!zeroByteElements && j == 0 && reader.Position == posBefore)
                                {
                                    ValidateEmptyCollectionCount(size, "Array");
                                    var frozenItem = FreezeZeroByteValue(item);
                                    if (!TryReserveZeroByteMaterializedElements(size))
                                    {
                                        value = new TypeTreeZeroByteCollection(size, frozenItem);
                                        break;
                                    }
                                    for (int r = 0; r < size; r++)
                                        list.Add(frozenItem);
                                    break;
                                }
                                list.Add(item);
                            }
                            break;
                        }
                        else //Class
                        {
                            int childStart = i + 1;
                            int childEnd = nextSibling[i];
                            i = childEnd - 1;
                            var obj = new OrderedDictionary();
                            for (int j = childStart; j < childEnd; j++)
                            {
                                var classmember = m_Nodes[j];
                                var name = classmember.m_Name;
                                if (HasRegistryFrame(reader, classmember))
                                    obj["references"] = ReadRegistryFrame(reader, depth + 1);
                                obj[name] = ReadValue(m_Nodes, nextSibling, reader, ref j, depth + 1);
                            }
                            value = obj;
                            break;
                        }
                    }
            }
            if (align)
                reader.AlignStream();
            return value;
        }

        private static char ReadCharValue(ObjectReader reader, int byteSize = 2)
        {
            if (byteSize == 1)
            {
                CheckObjectBytesAvailable(reader, 1);
                return (char)reader.ReadByte();
            }

            CheckObjectBytesAvailable(reader, 2);
            return (char)reader.ReadUInt16();
        }

        private static void CheckObjectBytesAvailable(ObjectReader reader, long count)
        {
            if (count < 0)
            {
                throw new InvalidDataException($"Invalid byte length: {count}");
            }

            if (reader.byteStart < 0 || reader.Position < reader.byteStart)
            {
                throw new EndOfStreamException($"Object {reader.m_PathID} reader position {reader.Position} is invalid for byteStart {reader.byteStart}.");
            }

            long remainingStream = reader.BaseStream.Length - reader.BaseStream.Position;
            if (count > remainingStream)
            {
                throw new EndOfStreamException($"Trying to read/skip {count} bytes, but only {remainingStream} bytes remain in stream.");
            }

            long remainingObj = reader.byteSize - (reader.Position - reader.byteStart);
            if (count > remainingObj)
            {
                throw new EndOfStreamException($"Trying to read/skip {count} bytes, but only {remainingObj} bytes remain in object.");
            }
        }

        private static void ValidateCollectionCount(ObjectReader reader, int size, long minBytesPerElement, string kind,
            bool packed = false, bool zeroByteElements = false)
        {
            if (size < 0 || size > Array.MaxLength)
            {
                throw new InvalidDataException($"Invalid {kind} count: {size}.");
            }
            var limits = GetActiveLimits();
            int maxElements = packed ? limits.MaxPackedCollectionElements : limits.MaxCollectionElements;
            if (size > maxElements)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.LimitExceeded,
                    AssetOperationStage.Decoding,
                    $"{kind} element count {size} exceeds configured limit ({maxElements}).");
            }
            if (size == 0)
            {
                return;
            }
            if (minBytesPerElement > 0)
            {
                if (size > long.MaxValue / minBytesPerElement)
                {
                    throw new InvalidDataException($"Invalid {kind} count: {size}.");
                }
                CheckObjectBytesAvailable(reader, (long)size * minBytesPerElement);
            }
            else
            {
                ValidateEmptyCollectionCount(size, kind, zeroByteElements);
            }
        }

        private static void ValidateEmptyCollectionCount(int size, string kind, bool zeroByteElements = false)
        {
            int? maxEmpty = GetActiveLimits().ExplicitMaxEmptyStructElements;
            if (!zeroByteElements)
                maxEmpty ??= AssetReaderLimits.DefaultMaxEmptyStructElements;
            if (maxEmpty.HasValue && size > maxEmpty.Value)
            {
                string message = zeroByteElements
                    ? $"Zero-byte {kind} element count {size} exceeds safety limit ({maxEmpty.Value})."
                    : $"{kind} element count {size} exceeds safety limit ({maxEmpty.Value}) for elements without a known serialized size.";
                throw AssetLimitViolation.Create(AssetDiagnosticCode.LimitExceeded, AssetOperationStage.Decoding, message);
            }
        }

        private static bool ValidateTypeTreeCollectionCount(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader,
            int size, int firstIndex, int? secondIndex, int elementDepth, out bool alignElements, bool packed = false)
        {
            long minBytes = 0;
            bool zeroByteElements = false;
            alignElements = false;
            if (size > 0)
            {
                minBytes = GetMinimumSubtreeByteSize(nodes, nextSibling, firstIndex);
                if (secondIndex is int second)
                    minBytes += GetMinimumSubtreeByteSize(nodes, nextSibling, second);

                if (minBytes == 0)
                    zeroByteElements = TryGetZeroByteCollectionLayout(nodes, nextSibling, firstIndex, secondIndex,
                        elementDepth, out alignElements);
            }

            ValidateCollectionCount(reader, size, minBytes, secondIndex.HasValue ? "map" : "Array", packed, zeroByteElements);
            return zeroByteElements;
        }

        private static bool TryGetZeroByteCollectionLayout(List<TypeTreeNode> nodes, int[] nextSibling,
            int firstIndex, int? secondIndex, int elementDepth, out bool alignElements)
        {
            alignElements = false;
            int itemIndex = secondIndex.HasValue ? firstIndex - 1 : firstIndex;
            int sizeIndex = itemIndex - 1;
            int arrayIndex = sizeIndex - 1;
            int collectionIndex = arrayIndex - 1;
            if (collectionIndex < 0)
                return false;
            var array = nodes[arrayIndex];
            var size = nodes[sizeIndex];
            var item = nodes[itemIndex];
            if (array.m_Type != "Array" || (array.m_TypeFlags & ~1) != 0
                || (size.m_Type is not ("int" or "SInt32" or "UInt32" or "unsigned int")) || size.m_TypeFlags != 0
                || array.m_Level != nodes[collectionIndex].m_Level + 1 || size.m_Level != array.m_Level + 1
                || item.m_Level != size.m_Level || nextSibling[sizeIndex] != itemIndex
                || nextSibling[itemIndex] != nextSibling[arrayIndex] || nextSibling[arrayIndex] != nextSibling[collectionIndex]
                || !TryGetZeroByteStructLayout(nodes, nextSibling, firstIndex, elementDepth, out alignElements))
            {
                return false;
            }

            if (secondIndex is not int second)
                return true;

            if (item.m_Type != "pair" || item.m_TypeFlags != 0 || item.m_ByteSize is not (0 or -1)
                || nodes[firstIndex].m_Level != item.m_Level + 1 || nodes[second].m_Level != nodes[firstIndex].m_Level
                || nextSibling[second] != nextSibling[itemIndex]
                || !TryGetZeroByteStructLayout(nodes, nextSibling, second, elementDepth, out bool alignSecond))
            {
                return false;
            }

            alignElements |= alignSecond || (item.m_MetaFlag & 0x4000) != 0;
            return true;
        }

        private static bool TryGetZeroByteStructLayout(List<TypeTreeNode> nodes, int[] nextSibling, int index, int depth,
            out bool align)
        {
            align = false;
            int baseLevel = nodes[index].m_Level;
            int previousLevel = baseLevel;
            int deepestLevel = baseLevel;
            int end = nextSibling[index];
            for (int i = index; i < end; i++)
            {
                var node = nodes[i];
                // An unknown leaf width cannot prove that a generic struct occupies zero bytes.
                if ((node.m_ByteSize != 0 && (node.m_ByteSize != -1 || nextSibling[i] == i + 1))
                    || node.m_TypeFlags != 0 || string.IsNullOrEmpty(node.m_Type) || !IsClassNode(nodes, i)
                    || node.m_Type is "Array" or "ManagedReferencesRegistry" or "ReferencedObject"
                        or "ReferencedManagedType" or "ReferencedObjectData"
                    || node.m_Level < 0 || (i != index && node.m_Level <= baseLevel) || node.m_Level > (long)previousLevel + 1)
                {
                    return false;
                }
                previousLevel = node.m_Level;
                deepestLevel = Math.Max(deepestLevel, previousLevel);
                align |= (node.m_MetaFlag & 0x4000) != 0;
            }

            long totalDepth = (long)depth + (deepestLevel - baseLevel);
            if (totalDepth < 0 || totalDepth > MaxRecursionDepth)
                throw new InvalidDataException($"TypeTree depth {totalDepth} exceeds maximum supported depth ({MaxRecursionDepth}).");
            ValidateDepth((int)totalDepth);
            return true;
        }

        private static void AlignZeroByteCollection(ObjectReader reader, bool align)
        {
            // Once the first element reaches the next alignment boundary, every other element starts there.
            if (align)
                AdvanceObjectBytes(reader, (4 - reader.Position % 4) % 4);
        }

        private static bool TryReserveZeroByteMaterializedElements(int size)
        {
            if (size <= 0)
            {
                return true;
            }
            if (size > AssetReaderLimits.DefaultMaxEmptyStructElements
                || size > remainingZeroByteMaterializedElements)
            {
                return false;
            }
            remainingZeroByteMaterializedElements -= size;
            return true;
        }

        private static object FreezeZeroByteValue(object value)
        {
            if (value is OrderedDictionary od)
            {
                if (od.IsReadOnly)
                {
                    return od;
                }
                var frozen = new OrderedDictionary(od.Count);
                foreach (DictionaryEntry entry in od)
                {
                    frozen[entry.Key] = entry.Value != null ? FreezeZeroByteValue(entry.Value) : null;
                }
                return frozen.AsReadOnly();
            }
            if (value is KeyValuePair<object, object> kvp)
            {
                return new KeyValuePair<object, object>(
                    kvp.Key != null ? FreezeZeroByteValue(kvp.Key) : kvp.Key!,
                    kvp.Value != null ? FreezeZeroByteValue(kvp.Value) : kvp.Value!);
            }
            if (value is List<object> list)
            {
                var copy = new List<object>(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    copy.Add(list[i] != null ? FreezeZeroByteValue(list[i]) : list[i]!);
                }
                return copy.AsReadOnly();
            }
            if (value is List<KeyValuePair<object, object>> pairs)
            {
                var copy = new List<KeyValuePair<object, object>>(pairs.Count);
                for (int i = 0; i < pairs.Count; i++)
                {
                    copy.Add(new KeyValuePair<object, object>(
                        pairs[i].Key != null ? FreezeZeroByteValue(pairs[i].Key) : pairs[i].Key!,
                        pairs[i].Value != null ? FreezeZeroByteValue(pairs[i].Value) : pairs[i].Value!));
                }
                return copy.AsReadOnly();
            }
            return value;
        }

        private static OrderedDictionary ReadZeroByteStructShape(List<TypeTreeNode> nodes, int[] nextSibling, int index)
        {
            var fields = new OrderedDictionary();
            for (int child = index + 1; child < nextSibling[index]; child = nextSibling[child])
                fields[nodes[child].m_Name] = ReadZeroByteStructShape(nodes, nextSibling, child);
            return fields.AsReadOnly();
        }

        private static void ReserveZeroByteCollectionDumpCharacters(List<TypeTreeNode> nodes,
            int firstIndex, int end, int level, int levelOffset, int size, bool isMap)
        {
            if (size <= 0)
                return;
            // Count one digit for every index, then one more for each decimal threshold it reaches.
            long indexDigits = size;
            for (long threshold = 10; threshold < size; threshold *= 10)
                indexDigits += size - threshold;

            if (remainingZeroByteCollectionDumpCharacters < indexDigits)
            {
                string kind = isMap ? "map" : "Array";
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.LimitExceeded,
                    AssetOperationStage.Decoding,
                    $"Zero-byte {kind} element count {size} exceeds the TypeTree text dump limit ({MaxZeroByteCollectionDumpCharacters} characters).");
            }
            long maxCharsPerElement = (remainingZeroByteCollectionDumpCharacters - indexDigits) / size;
            long indexIndent = (long)level + 2;
            long charsPerElement = indexIndent + 4;
            if (isMap)
                charsPerElement += indexIndent + "pair data\r\n".Length;
            for (int i = firstIndex; i < end && charsPerElement <= maxCharsPerElement; i++)
            {
                var node = nodes[i];
                charsPerElement += (long)node.m_Level + levelOffset + node.m_Type.Length + (node.m_Name?.Length ?? 0) + 3;
            }
            if (charsPerElement > maxCharsPerElement)
            {
                string kind = isMap ? "map" : "Array";
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.LimitExceeded,
                    AssetOperationStage.Decoding,
                    $"Zero-byte {kind} element count {size} exceeds the TypeTree text dump limit ({MaxZeroByteCollectionDumpCharacters} characters).");
            }
            remainingZeroByteCollectionDumpCharacters -= (int)(charsPerElement * size + indexDigits);
        }

        private static IList ReadPackedPrimitiveArray(ObjectReader reader, TypeTreeNode element, int count)
        {
            return element.m_Type switch
            {
                // Keep vector<UInt8> a JSON array of numbers. TypelessData uses byte[].
                "UInt8" => new System.Collections.ObjectModel.Collection<byte>(reader.ReadUInt8Array(count)),
                "SInt8" => reader.ReadArray(reader.ReadSByte, count),
                "bool" => reader.ReadBooleanArray(count),
                "char" => reader.ReadArray(() => ReadCharValue(reader, element.m_ByteSize), count),
                "short" or "SInt16" => reader.ReadInt16Array(count),
                "UInt16" or "unsigned short" => reader.ReadUInt16Array(count),
                "int" or "SInt32" => reader.ReadInt32Array(count),
                "UInt32" or "unsigned int" or "Type*" => reader.ReadUInt32Array(count),
                "long long" or "SInt64" => reader.ReadInt64Array(count),
                "UInt64" or "unsigned long long" or "FileSize" => reader.ReadUInt64Array(count),
                "float" => reader.ReadSingleArray(count),
                "double" => reader.ReadDoubleArray(count),
                _ => throw new InvalidDataException($"Unsupported packed element type '{element.m_Type}'.")
            };
        }

        private static long GetMinimumSubtreeByteSize(List<TypeTreeNode> nodes, int[] nextSibling, int index)
        {
            if (index < 0 || index >= nodes.Count)
            {
                return 0;
            }

            int end = nextSibling[index];
            long total = 0;
            int cursor = index;
            while (cursor < end)
            {
                var node = nodes[cursor];
                if (TryGetFixedPrimitiveByteSize(node, out int primBytes))
                {
                    total += primBytes;
                    cursor = nextSibling[cursor];
                    continue;
                }
                switch (node.m_Type)
                {
                    case "string":
                    case "map":
                    case "TypelessData":
                        total += 4;
                        cursor = nextSibling[cursor];
                        continue;
                    case "ManagedReferencesRegistry":
                        total += 4;
                        cursor = nextSibling[cursor];
                        continue;
                    case "ReferencedManagedType":
                        total += 12;
                        cursor = nextSibling[cursor];
                        continue;
                    case "ReferencedObjectData":
                        cursor = nextSibling[cursor];
                        continue;
                    default:
                        if (cursor < nodes.Count - 1 && nodes[cursor + 1].m_Type == "Array")
                        {
                            total += 4;
                            cursor = nextSibling[cursor];
                            continue;
                        }
                        cursor++;
                        break;
                }
                if (total >= 1024)
                {
                    break;
                }
            }

            return total;
        }

        private static void AdvanceObjectBytes(ObjectReader reader, long count)
        {
            CheckObjectBytesAvailable(reader, count);
            if (count > 0)
            {
                reader.Position += count;
            }
        }

        internal static bool IsClassNode(List<TypeTreeNode> nodes, int index)
        {
            var typeName = nodes[index].m_Type;
            switch (typeName)
            {
                case "SInt8":
                case "UInt8":
                case "char":
                case "short":
                case "SInt16":
                case "UInt16":
                case "unsigned short":
                case "int":
                case "SInt32":
                case "UInt32":
                case "unsigned int":
                case "Type*":
                case "long long":
                case "SInt64":
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                case "float":
                case "double":
                case "bool":
                case "string":
                case "map":
                case "TypelessData":
                    return false;
                default:
                    return !(index < nodes.Count - 1 && nodes[index + 1].m_Type == "Array");
            }
        }

        private static bool TryGetFixedPrimitiveByteSize(TypeTreeNode node, out int byteSize)
        {
            var typeName = node.m_Type;
            switch (typeName)
            {
                case "SInt8":
                case "UInt8":
                case "bool":
                    byteSize = 1;
                    return true;
                case "char":
                    byteSize = node.m_ByteSize == 1 ? 1 : 2;
                    return true;
                case "short":
                case "SInt16":
                case "UInt16":
                case "unsigned short":
                    byteSize = 2;
                    return true;
                case "int":
                case "SInt32":
                case "UInt32":
                case "unsigned int":
                case "Type*":
                case "float":
                    byteSize = 4;
                    return true;
                case "long long":
                case "SInt64":
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                case "double":
                    byteSize = 8;
                    return true;
                default:
                    byteSize = 0;
                    return false;
            }
        }

        /// <summary>
        /// Streaming skip: advances <paramref name="reader"/> past the value at <paramref name="index"/>
        /// without materializing <see cref="OrderedDictionary"/> or allocating <c>TypelessData</c> byte arrays.
        /// Advances <paramref name="index"/> to the last node index belonging to the skipped subtree.
        /// </summary>
        public static void SkipNode(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            using var limitsScope = new ReaderLimitsScope(null, reader);
            SkipNodeCore(nodes, nextSibling, reader, ref index, depth);
        }

        public static void SkipNode(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, AssetReaderLimits? limits)
        {
            using var limitsScope = new ReaderLimitsScope(limits, reader);
            SkipNodeCore(nodes, nextSibling, reader, ref index, depth: 0);
        }

        public static void SkipNode(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth, AssetReaderLimits? limits)
        {
            using var limitsScope = new ReaderLimitsScope(limits, reader);
            SkipNodeCore(nodes, nextSibling, reader, ref index, depth);
        }

        // A visitor returning true consumed the entire subtree, including its alignment.
        internal delegate bool FieldVisitor(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int index);

        internal static void VisitFields(TypeTree tree, ObjectReader reader, FieldVisitor visitor)
        {
            using var limitsScope = new ReaderLimitsScope(null, reader);
            using var resolver = new ReferencedTypeResolverScope(tree);
            var nodes = tree.m_Nodes;
            var next = GetNextSiblingTable(nodes);
            for (int i = 1; i < nodes.Count; i++)
                SkipNodeCore(nodes, next, reader, ref i, 0, visitor);
            if ((nodes[0].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
        }

        private static void VisitRegistryFrame(ObjectReader reader, int depth, FieldVisitor visitor)
        {
            ValidateDepth(depth);
            long end = ReadRegistryFrameEnd(reader);
            var frame = BoundedObjectReader(reader, end);
            int typeCount = ReadRegistryCount(frame, 12);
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

            int count = ReadRegistryCount(frame, 16);
            var entries = new (long Rid, int Type, uint Size)[count];
            for (int i = 0; i < entries.Length; i++)
                entries[i] = (frame.ReadInt64(), frame.ReadInt32(), frame.ReadUInt32());

            foreach (var entry in entries)
            {
                CheckObjectBytesAvailable(frame, entry.Size);
                long objectEnd = frame.Position + entry.Size;
                if (entry.Type != -1)
                {
                    if ((uint)entry.Type >= (uint)types.Length)
                        throw new InvalidDataException($"Invalid registry type index {entry.Type}.");
                    var type = types[entry.Type];
                    var tree = ResolveReferencedType(reader.assetsFile, type.Class, type.Namespace, type.Assembly)?.m_Type;
                    if (tree?.m_Nodes is not { Count: > 0 } refNodes)
                        throw new InvalidDataException($"Unknown managed type {type.Namespace}.{type.Class} while locating serialized fields.");
                    var payload = BoundedObjectReader(frame, objectEnd);
                    var siblings = GetNextSiblingTable(refNodes);
                    for (int j = 1; j < refNodes.Count; j++)
                        SkipNodeCore(refNodes, siblings, payload, ref j, depth + 1, visitor);
                    if ((refNodes[0].m_MetaFlag & 0x4000) != 0) payload.AlignStream();
                }
                else if (entry.Rid != -2 || entry.Size != 0)
                {
                    throw new InvalidDataException($"Invalid untyped registry entry {entry.Rid}.");
                }

                if (frame.Position != objectEnd)
                    throw new InvalidDataException($"Managed reference {entry.Rid} did not consume its declared size.");
            }
            if (frame.Position != end)
                throw new InvalidDataException("Unexpected bytes in managed reference registry.");

            static int ReadRegistryCount(ObjectReader input, int entrySize)
            {
                CheckObjectBytesAvailable(input, 4);
                int count = input.ReadInt32();
                ValidateCollectionCount(input, count, entrySize, "registry");
                return count;
            }

            // Retain input.byteStart so visitors compute offsets relative to the owning object
            // while byteSize clamps reads to endPosition.
            static ObjectReader BoundedObjectReader(ObjectReader input, long endPosition)
            {
                if (endPosition < input.byteStart || endPosition > input.byteStart + input.byteSize)
                    throw new InvalidDataException("Managed reference registry range exceeds owning object bounds.");
                long span = endPosition - input.byteStart;
                if (span < 0 || span > uint.MaxValue)
                    throw new InvalidDataException($"Managed reference registry range ({input.byteStart}..{endPosition}) exceeds 32-bit object size.");
                return new(input, input.assetsFile, new ObjectInfo
                {
                    byteStart = input.byteStart,
                    byteSize = (uint)span,
                    classID = (int)input.type,
                    m_PathID = input.m_PathID
                });
            }
        }

        private static void SkipNodeCore(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth,
            FieldVisitor? visitor = null)
        {
            ValidateDepth(depth);
            var node = nodes[index];
            if (HasRegistryFrame(reader, node))
            {
                if (visitor != null)
                    VisitRegistryFrame(reader, depth + 1, visitor);
                else
                    reader.Position = ReadRegistryFrameEnd(reader);
            }
            var typeName = node.m_Type;
            bool align = (node.m_MetaFlag & 0x4000) != 0;

            if (visitor != null && visitor(nodes, nextSibling, reader, index))
            {
                index = nextSibling[index] - 1;
                return;
            }
            if (TryGetFixedPrimitiveByteSize(node, out int scalarBytes))
            {
                AdvanceObjectBytes(reader, scalarBytes);
            }
            else
            {
                switch (typeName)
                {
                    case "string":
                        SkipAlignedString(reader);
                        index = nextSibling[index] - 1;
                        break;
                    case "map":
                        {
                            int mapEnd = nextSibling[index];
                            if (index + 1 < mapEnd && (nodes[index + 1].m_MetaFlag & 0x4000) != 0)
                                align = true;
                            bool pairAlign = index + 3 < mapEnd && (nodes[index + 3].m_MetaFlag & 0x4000) != 0;
                            int firstIndex = index + 4;
                            int secondIndex = firstIndex < mapEnd ? nextSibling[firstIndex] : mapEnd;
                            index = mapEnd - 1;
                            CheckObjectBytesAvailable(reader, 4);
                            int size = reader.ReadInt32();
                            if (size < 0)
                            {
                                throw new InvalidDataException($"Invalid map size: {size}.");
                            }
                            if (size > 0 && (firstIndex >= mapEnd || secondIndex >= mapEnd))
                            {
                                throw new InvalidDataException("Invalid map TypeTree node layout.");
                            }
                            if (ValidateTypeTreeCollectionCount(nodes, nextSibling, reader, size, firstIndex, secondIndex,
                                depth + 1, out bool alignElements))
                            {
                                AlignZeroByteCollection(reader, alignElements || align);
                                break;
                            }
                            for (int j = 0; j < size; j++)
                            {
                                long posBefore = reader.Position;
                                int tmp1 = firstIndex;
                                int tmp2 = secondIndex;
                                SkipNodeCore(nodes, nextSibling, reader, ref tmp1, depth + 1, visitor);
                                SkipNodeCore(nodes, nextSibling, reader, ref tmp2, depth + 1, visitor);
                                if (pairAlign)
                                {
                                    reader.AlignStream();
                                }
                                if (j == 0 && reader.Position == posBefore)
                                {
                                    ValidateEmptyCollectionCount(size, "map");
                                    break;
                                }
                            }
                            break;
                        }
                    case "TypelessData":
                        {
                            CheckObjectBytesAvailable(reader, 4);
                            int size = reader.ReadInt32();
                            ValidateCollectionCount(reader, size, 1, "TypelessData", packed: true);
                            AdvanceObjectBytes(reader, size);
                            index = nextSibling[index] - 1;
                            break;
                        }
                    case "ManagedReferencesRegistry":
                        {
                            if (TryGetManagedReferencesRegistryV1Layout(nodes, nextSibling, index, out int versionIdx, out int protoRefIdx))
                            {
                                int regEnd = nextSibling[index];
                                index = regEnd - 1;
                                CheckObjectBytesAvailable(reader, 4);
                                int regVersion = reader.ReadInt32();
                                if ((nodes[versionIdx].m_MetaFlag & 0x4000) != 0)
                                {
                                    reader.AlignStream();
                                }
                                if (regVersion == 1)
                                {
                                    SkipManagedReferencesRegistryV1(nodes, nextSibling, protoRefIdx, reader, depth, visitor);
                                }
                                else
                                {
                                    for (int j = nextSibling[versionIdx]; j < regEnd; j++)
                                    {
                                        SkipNodeCore(nodes, nextSibling, reader, ref j, depth + 1, visitor);
                                    }
                                }
                                break;
                            }
                            goto default;
                        }
                    case "ReferencedObject":
                        {
                            int childStart = index + 1;
                            int childEnd = nextSibling[index];
                            index = childEnd - 1;
                            long rid = 0;
                            string className = string.Empty;
                            string nsName = string.Empty;
                            string asmName = string.Empty;

                            for (int j = childStart; j < childEnd; j++)
                            {
                                var childNode = nodes[j];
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
                                    j = nextSibling[j] - 1;
                                }
                                else if (childNode.m_Type == "ReferencedObjectData")
                                {
                                    bool dataAlign = (childNode.m_MetaFlag & 0x4000) != 0;
                                    if (!string.IsNullOrEmpty(className) && rid != -2)
                                    {
                                        var refType = ResolveReferencedType(reader.assetsFile, className, nsName, asmName);
                                        if (visitor != null && refType?.m_Type?.m_Nodes is not { Count: > 0 })
                                            throw new InvalidDataException($"Unknown managed type {nsName}.{className} while locating serialized fields.");
                                        if (refType?.m_Type?.m_Nodes is { Count: > 1 } refNodes)
                                        {
                                            var refNextSibling = GetNextSiblingTable(refNodes);
                                            for (int r = 1; r < refNodes.Count; r++)
                                            {
                                                if (refNodes[r].m_Type == "ManagedReferencesRegistry")
                                                {
                                                    r = refNextSibling[r] - 1;
                                                    continue;
                                                }
                                                SkipNodeCore(refNodes, refNextSibling, reader, ref r, depth + 2, visitor);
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
                                }
                                else
                                {
                                    SkipNodeCore(nodes, nextSibling, reader, ref j, depth + 1, visitor);
                                }
                            }
                            break;
                        }
                    default:
                        {
                            if (index < nodes.Count - 1 && nodes[index + 1].m_Type == "Array")
                            {
                                int arrayEnd = nextSibling[index];
                                if ((nodes[index + 1].m_MetaFlag & 0x4000) != 0)
                                    align = true;
                                int elemIndex = index + 3;
                                index = arrayEnd - 1;
                                CheckObjectBytesAvailable(reader, 4);
                                int size = reader.ReadInt32();
                                if (size < 0)
                                {
                                    throw new InvalidDataException($"Invalid Array size: {size}.");
                                }
                                if (size > 0 && elemIndex >= arrayEnd)
                                {
                                    throw new InvalidDataException("Invalid Array TypeTree node layout.");
                                }
                                if (size > 0
                                    && (nodes[elemIndex].m_MetaFlag & 0x4000) == 0
                                    && TryGetFixedPrimitiveByteSize(nodes[elemIndex], out int elemBytes))
                                {
                                    ValidateCollectionCount(reader, size, elemBytes, "Array", packed: true);
                                    AdvanceObjectBytes(reader, (long)size * elemBytes);
                                }
                                else
                                {
                                    if (ValidateTypeTreeCollectionCount(nodes, nextSibling, reader, size, elemIndex,
                                        secondIndex: null, depth + 1, out bool alignElements))
                                    {
                                        AlignZeroByteCollection(reader, alignElements || align);
                                        break;
                                    }
                                    for (int j = 0; j < size; j++)
                                    {
                                        long posBefore = reader.Position;
                                        int tmp = elemIndex;
                                        SkipNodeCore(nodes, nextSibling, reader, ref tmp, depth + 1, visitor);
                                        if (j == 0 && reader.Position == posBefore)
                                        {
                                            ValidateEmptyCollectionCount(size, "Array");
                                            break;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                int childStart = index + 1;
                                int childEnd = nextSibling[index];
                                index = childEnd - 1;
                                for (int j = childStart; j < childEnd; j++)
                                {
                                    SkipNodeCore(nodes, nextSibling, reader, ref j, depth + 1, visitor);
                                }
                            }
                            break;
                        }
                }
            }

            if (align)
                reader.AlignStream();
        }

        private static void SkipAlignedString(ObjectReader reader)
        {
            CheckObjectBytesAvailable(reader, 4);
            int length = reader.ReadInt32();
            if (length > 0 && length <= reader.BaseStream.Length - reader.BaseStream.Position)
            {
                AdvanceObjectBytes(reader, length);
                reader.AlignStream(4);
            }
        }

        /// <summary>
        /// Skips a <c>TypelessData</c> or byte-array node without allocating, returning its stream offset and byte size.
        /// </summary>
        public static bool TrySkipBlob(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            out long offset,
            out int size,
            int depth = 0)
        {
            ValidateDepth(depth);
            var node = nodes[index];
            var typeName = node.m_Type;
            bool align = (node.m_MetaFlag & 0x4000) != 0;

            if (typeName == "TypelessData")
            {
                CheckObjectBytesAvailable(reader, 4);
                int blobSize = reader.ReadInt32();
                if (blobSize < 0)
                {
                    throw new InvalidDataException($"Invalid TypelessData size: {blobSize}");
                }
                CheckObjectBytesAvailable(reader, blobSize);
                offset = reader.Position;
                size = blobSize;
                if (blobSize > 0)
                {
                    reader.Position += blobSize;
                }
                if (align)
                    reader.AlignStream();
                index = nextSibling[index] - 1;
                return true;
            }

            if (index < nodes.Count - 1 && nodes[index + 1].m_Type == "Array")
            {
                int arrayEnd = nextSibling[index];
                int elemIndex = index + 3;
                if (elemIndex < arrayEnd
                    && (nodes[elemIndex].m_Type == "UInt8" || nodes[elemIndex].m_Type == "SInt8")
                    && (nodes[elemIndex].m_MetaFlag & 0x4000) == 0)
                {
                    if ((nodes[index + 1].m_MetaFlag & 0x4000) != 0)
                        align = true;
                    CheckObjectBytesAvailable(reader, 4);
                    int blobSize = reader.ReadInt32();
                    if (blobSize < 0)
                    {
                        throw new InvalidDataException($"Invalid byte array size: {blobSize}");
                    }
                    CheckObjectBytesAvailable(reader, blobSize);
                    offset = reader.Position;
                    size = blobSize;
                    if (blobSize > 0)
                    {
                        reader.Position += blobSize;
                    }
                    if (align)
                        reader.AlignStream();
                    index = arrayEnd - 1;
                    return true;
                }
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            offset = 0;
            size = 0;
            return false;
        }

        internal static bool TryReadInt32(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, out int value, int depth = 0)
        {
            ValidateDepth(depth);
            var node = nodes[index];
            bool align = (node.m_MetaFlag & 0x4000) != 0;
            bool ok = true;
            switch (node.m_Type)
            {
                case "SInt8": value = reader.ReadSByte(); break;
                case "UInt8": value = reader.ReadByte(); break;
                case "char": value = ReadCharValue(reader); break;
                case "short":
                case "SInt16": value = reader.ReadInt16(); break;
                case "UInt16":
                case "unsigned short": value = reader.ReadUInt16(); break;
                case "int":
                case "SInt32": value = reader.ReadInt32(); break;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    {
                        uint raw = reader.ReadUInt32();
                        if (raw > int.MaxValue) throw new InvalidDataException($"Value {raw} overflows Int32.");
                        value = (int)raw;
                        break;
                    }
                case "long long":
                case "SInt64":
                    {
                        long raw = reader.ReadInt64();
                        if (raw < int.MinValue || raw > int.MaxValue) throw new InvalidDataException($"Value {raw} overflows Int32.");
                        value = (int)raw;
                        break;
                    }
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    {
                        ulong raw = reader.ReadUInt64();
                        if (raw > int.MaxValue) throw new InvalidDataException($"Value {raw} overflows Int32.");
                        value = (int)raw;
                        break;
                    }
                case "float":
                    {
                        try { value = Convert.ToInt32(reader.ReadSingle()); }
                        catch (OverflowException ex) { throw new InvalidDataException("Float value overflows Int32.", ex); }
                        break;
                    }
                case "double":
                    {
                        try { value = Convert.ToInt32(reader.ReadDouble()); }
                        catch (OverflowException ex) { throw new InvalidDataException("Double value overflows Int32.", ex); }
                        break;
                    }
                case "bool": value = reader.ReadBoolean() ? 1 : 0; break;
                default:
                    ok = false;
                    value = 0;
                    break;
            }

            if (ok)
            {
                if (align) reader.AlignStream();
                index = nextSibling[index] - 1;
                return true;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return false;
        }

        internal static bool TryReadUInt32(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, out uint value, int depth = 0)
        {
            ValidateDepth(depth);
            var node = nodes[index];
            bool align = (node.m_MetaFlag & 0x4000) != 0;
            bool ok = true;
            switch (node.m_Type)
            {
                case "SInt8":
                    {
                        sbyte raw = reader.ReadSByte();
                        if (raw < 0) throw new InvalidDataException($"Value {raw} overflows UInt32.");
                        value = (uint)raw;
                        break;
                    }
                case "UInt8": value = reader.ReadByte(); break;
                case "char": value = ReadCharValue(reader); break;
                case "short":
                case "SInt16":
                    {
                        short raw = reader.ReadInt16();
                        if (raw < 0) throw new InvalidDataException($"Value {raw} overflows UInt32.");
                        value = (uint)raw;
                        break;
                    }
                case "UInt16":
                case "unsigned short": value = reader.ReadUInt16(); break;
                case "int":
                case "SInt32":
                    {
                        int raw = reader.ReadInt32();
                        if (raw < 0) throw new InvalidDataException($"Value {raw} overflows UInt32.");
                        value = (uint)raw;
                        break;
                    }
                case "UInt32":
                case "unsigned int":
                case "Type*": value = reader.ReadUInt32(); break;
                case "long long":
                case "SInt64":
                    {
                        long raw = reader.ReadInt64();
                        if (raw < 0 || raw > uint.MaxValue) throw new InvalidDataException($"Value {raw} overflows UInt32.");
                        value = (uint)raw;
                        break;
                    }
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    {
                        ulong raw = reader.ReadUInt64();
                        if (raw > uint.MaxValue) throw new InvalidDataException($"Value {raw} overflows UInt32.");
                        value = (uint)raw;
                        break;
                    }
                case "float":
                    {
                        try { value = Convert.ToUInt32(reader.ReadSingle()); }
                        catch (OverflowException ex) { throw new InvalidDataException("Float value overflows UInt32.", ex); }
                        break;
                    }
                case "double":
                    {
                        try { value = Convert.ToUInt32(reader.ReadDouble()); }
                        catch (OverflowException ex) { throw new InvalidDataException("Double value overflows UInt32.", ex); }
                        break;
                    }
                case "bool": value = reader.ReadBoolean() ? 1u : 0u; break;
                default:
                    ok = false;
                    value = 0;
                    break;
            }

            if (ok)
            {
                if (align) reader.AlignStream();
                index = nextSibling[index] - 1;
                return true;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return false;
        }

        internal static bool TryReadInt64(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, out long value, int depth = 0)
        {
            ValidateDepth(depth);
            var node = nodes[index];
            bool align = (node.m_MetaFlag & 0x4000) != 0;
            bool ok = true;
            switch (node.m_Type)
            {
                case "SInt8": value = reader.ReadSByte(); break;
                case "UInt8": value = reader.ReadByte(); break;
                case "char": value = ReadCharValue(reader); break;
                case "short":
                case "SInt16": value = reader.ReadInt16(); break;
                case "UInt16":
                case "unsigned short": value = reader.ReadUInt16(); break;
                case "int":
                case "SInt32": value = reader.ReadInt32(); break;
                case "UInt32":
                case "unsigned int":
                case "Type*": value = reader.ReadUInt32(); break;
                case "long long":
                case "SInt64": value = reader.ReadInt64(); break;
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    {
                        ulong raw = reader.ReadUInt64();
                        if (raw > long.MaxValue) throw new InvalidDataException($"Value {raw} overflows Int64.");
                        value = (long)raw;
                        break;
                    }
                case "float":
                    {
                        try { value = Convert.ToInt64(reader.ReadSingle()); }
                        catch (OverflowException ex) { throw new InvalidDataException("Float value overflows Int64.", ex); }
                        break;
                    }
                case "double":
                    {
                        try { value = Convert.ToInt64(reader.ReadDouble()); }
                        catch (OverflowException ex) { throw new InvalidDataException("Double value overflows Int64.", ex); }
                        break;
                    }
                case "bool": value = reader.ReadBoolean() ? 1L : 0L; break;
                default:
                    ok = false;
                    value = 0;
                    break;
            }

            if (ok)
            {
                if (align) reader.AlignStream();
                index = nextSibling[index] - 1;
                return true;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return false;
        }

        internal static bool TryReadSingle(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, out float value, int depth = 0)
        {
            ValidateDepth(depth);
            var node = nodes[index];
            bool align = (node.m_MetaFlag & 0x4000) != 0;
            bool ok = true;
            switch (node.m_Type)
            {
                case "SInt8": value = reader.ReadSByte(); break;
                case "UInt8": value = reader.ReadByte(); break;
                case "char": value = ReadCharValue(reader); break;
                case "short":
                case "SInt16": value = reader.ReadInt16(); break;
                case "UInt16":
                case "unsigned short": value = reader.ReadUInt16(); break;
                case "int":
                case "SInt32": value = reader.ReadInt32(); break;
                case "UInt32":
                case "unsigned int":
                case "Type*": value = reader.ReadUInt32(); break;
                case "long long":
                case "SInt64": value = reader.ReadInt64(); break;
                case "UInt64":
                case "unsigned long long":
                case "FileSize": value = reader.ReadUInt64(); break;
                case "float": value = reader.ReadSingle(); break;
                case "double": value = (float)reader.ReadDouble(); break;
                case "bool": value = reader.ReadBoolean() ? 1f : 0f; break;
                default:
                    ok = false;
                    value = 0f;
                    break;
            }

            if (ok)
            {
                if (align) reader.AlignStream();
                index = nextSibling[index] - 1;
                return true;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return false;
        }

        internal static bool TryReadBoolean(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, out bool value, int depth = 0)
        {
            ValidateDepth(depth);
            var node = nodes[index];
            bool align = (node.m_MetaFlag & 0x4000) != 0;
            bool ok = true;
            switch (node.m_Type)
            {
                case "SInt8": value = reader.ReadSByte() != 0; break;
                case "UInt8": value = reader.ReadByte() != 0; break;
                case "char": value = ReadCharValue(reader) != 0; break;
                case "short":
                case "SInt16": value = reader.ReadInt16() != 0; break;
                case "UInt16":
                case "unsigned short": value = reader.ReadUInt16() != 0; break;
                case "int":
                case "SInt32": value = reader.ReadInt32() != 0; break;
                case "UInt32":
                case "unsigned int":
                case "Type*": value = reader.ReadUInt32() != 0; break;
                case "long long":
                case "SInt64": value = reader.ReadInt64() != 0; break;
                case "UInt64":
                case "unsigned long long":
                case "FileSize": value = reader.ReadUInt64() != 0; break;
                case "float": value = reader.ReadSingle() != 0f; break;
                case "double": value = reader.ReadDouble() != 0d; break;
                case "bool": value = reader.ReadBoolean(); break;
                default:
                    ok = false;
                    value = false;
                    break;
            }

            if (ok)
            {
                if (align) reader.AlignStream();
                index = nextSibling[index] - 1;
                return true;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return false;
        }

        internal static bool TryReadString(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            out string value,
            int depth = 0,
            SessionStringCategory? internCategory = null)
        {
            ValidateDepth(depth);
            var node = nodes[index];
            if (node.m_Type == "string")
            {
                bool align = (node.m_MetaFlag & 0x4000) != 0;
                value = internCategory.HasValue
                    ? reader.ReadAlignedStringInterned(internCategory.Value)
                    : reader.ReadAlignedString();
                if (align) reader.AlignStream();
                index = nextSibling[index] - 1;
                return true;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            value = string.Empty;
            return false;
        }

        private static readonly byte[] s_syntheticZeroBuffer = new byte[512];

        internal static ObjectReader CreateSyntheticZeroObjectReader(ObjectReader template, uint byteSize)
        {
            var length = (int)Math.Min(Math.Max(byteSize, 1u), (uint)s_syntheticZeroBuffer.Length);
            var stream = new MemoryStream(s_syntheticZeroBuffer, 0, length, writable: false, publiclyVisible: true);
            var endianReader = new EndianBinaryReader(stream, template.Endian);
            var info = new ObjectInfo
            {
                m_PathID = template.m_PathID,
                byteStart = 0,
                byteSize = (uint)length,
                classID = (int)template.type,
                serializedType = template.serializedType
            };
            return new ObjectReader(endianReader, template.assetsFile, info);
        }

        internal static RendererBinaryProbeResult ProbeRendererBinaryLayout(ObjectReader reader, bool isSkinnedMeshRenderer)
        {
            var savedPos = reader.Position;
            var typeName = isSkinnedMeshRenderer ? nameof(SkinnedMeshRenderer) : nameof(MeshRenderer);
            var version = reader.version;
            var hasTypeTree = reader.serializedType?.m_Type?.m_Nodes is { Count: > 0 };

            try
            {
                if (version == null || version.Length < 2)
                {
                    return RendererBinaryProbeResult.Fallback($"{typeName} has invalid Unity version metadata.");
                }

                if (hasTypeTree && (version[0] <= 0 || version[0] >= 7000))
                {
                    return RendererBinaryProbeResult.Fallback($"{typeName} uses version {reader.assetsFile?.unityVersion ?? "unknown"} with embedded TypeTree.");
                }

                long start = reader.byteStart;
                long streamLength = reader.BaseStream.CanSeek ? reader.BaseStream.Length : long.MaxValue;
                if (start < 0 || start > streamLength)
                {
                    return RendererBinaryProbeResult.Fallback($"{typeName} byteStart {start} is out of stream bounds ({streamLength}).");
                }

                long declaredEnd = start + reader.byteSize;
                long limit = Math.Min(declaredEnd, streamLength);
                long pos = start;
                int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;

                static bool Advance(ref long p, long count, long lim)
                {
                    if (count < 0 || count > lim - p)
                    {
                        return false;
                    }
                    p += count;
                    return true;
                }

                static bool Align4(ref long p, long lim)
                {
                    var mod = p & 3L;
                    if (mod != 0)
                    {
                        var pad = 4L - mod;
                        if (pad > lim - p)
                        {
                            return false;
                        }
                        p += pad;
                    }
                    return true;
                }

                bool ReadArrayCount(ref long p, int elemSize, out int count)
                {
                    count = 0;
                    if (4 > limit - p)
                    {
                        return false;
                    }

                    reader.Position = p;
                    count = reader.ReadInt32();
                    p += 4;
                    if (count < 0)
                    {
                        return false;
                    }

                    long bytesNeeded = (long)count * elemSize;
                    if (bytesNeeded < 0 || bytesNeeded > limit - p)
                    {
                        return false;
                    }

                    // Enforce the same 10M guard as BinaryReaderExtensions.CheckArrayLength when small elements could slip past.
                    if (count > 10_000_000 && bytesNeeded > reader.byteSize)
                    {
                        return false;
                    }

                    p += bytesNeeded;
                    return true;
                }

                // Object
                if (reader.platform == BuildTarget.NoTarget)
                {
                    if (!Advance(ref pos, 4, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Object.m_ObjectHideFlags.");
                    }
                    // EditorExtension
                    if (!Advance(ref pos, 2L * pptrSize, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated EditorExtension prefab PPtrs.");
                    }
                }

                // Component.m_GameObject
                if (!Advance(ref pos, pptrSize, limit))
                {
                    return RendererBinaryProbeResult.Fallback("Truncated Component.m_GameObject.");
                }

                // Renderer header
                if (version[0] < 5)
                {
                    if (!Advance(ref pos, 4, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated legacy Renderer header.");
                    }
                }
                else
                {
                    if (version[0] > 5 || (version[0] == 5 && version[1] >= 4))
                    {
                        int flagBytes = 3; // m_Enabled, m_CastShadows, m_ReceiveShadows
                        if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 2)) flagBytes += 1; // m_DynamicOccludee
                        if (version[0] >= 2021) flagBytes += 1; // m_StaticShadowCaster
                        flagBytes += 3; // m_MotionVectors, m_LightProbeUsage, m_ReflectionProbeUsage
                        if (version[0] > 2019 || (version[0] == 2019 && version[1] >= 3)) flagBytes += 1; // m_RayTracingMode
                        if (version[0] >= 2020) flagBytes += 1; // m_RayTraceProcedural
                        if (reader.IsTuanjie)
                        {
                            // m_virtualGeometry [ALIGN], then m_ShadingRate + m_ForceDisableGRD + m_ForceDisableSmallMeshCull [ALIGN]
                            if (!Advance(ref pos, flagBytes + 1, limit) || !Align4(ref pos, limit)
                                || !Advance(ref pos, 3, limit) || !Align4(ref pos, limit))
                            {
                                return RendererBinaryProbeResult.Fallback("Truncated Tuanjie Renderer flags header.");
                            }
                            flagBytes = 0;
                        }
                        if (version[0] > 2023 || (version[0] == 2023 && version[1] >= 2)) flagBytes += 2; // RayTracingAccelStructBuildFlags
                        if (version[0] >= 6000) flagBytes += 1; // m_SmallMeshCulling
                        if (flagBytes > 0 && (!Advance(ref pos, flagBytes, limit) || !Align4(ref pos, limit)))
                        {
                            return RendererBinaryProbeResult.Fallback("Truncated Renderer flags header.");
                        }
                    }
                    else
                    {
                        if (!Advance(ref pos, 1, limit) || !Align4(ref pos, limit)
                            || !Advance(ref pos, 2, limit) || !Align4(ref pos, limit))
                        {
                            return RendererBinaryProbeResult.Fallback("Truncated Unity 5.0-5.3 Renderer flags.");
                        }
                    }

                    if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 2))
                    {
                        if (!Advance(ref pos, 2, limit) || !Align4(ref pos, limit) || !Advance(ref pos, 4, limit))
                        {
                            return RendererBinaryProbeResult.Fallback("Truncated Unity 6000.2+ MeshLod fields.");
                        }
                    }

                    if (version[0] >= 2018 && !Advance(ref pos, 4, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_RenderingLayerMask.");
                    }

                    if ((version[0] > 2018 || (version[0] == 2018 && version[1] >= 3)) && !Advance(ref pos, 4, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_RendererPriority.");
                    }

                    if (!Advance(ref pos, 4, limit)) // m_LightmapIndex + m_LightmapIndexDynamic
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer lightmap indices.");
                    }
                }

                if (version[0] >= 3 && !Advance(ref pos, 16, limit))
                {
                    return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_LightmapTilingOffset.");
                }

                if (version[0] >= 5 && !Advance(ref pos, 16, limit))
                {
                    return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_LightmapTilingOffsetDynamic.");
                }

                // Renderer.m_Materials
                if (!ReadArrayCount(ref pos, pptrSize, out _))
                {
                    return RendererBinaryProbeResult.Fallback("Invalid or out-of-bounds Renderer.m_Materials array.");
                }

                if (version[0] < 3)
                {
                    if (!Advance(ref pos, 16, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated pre-Unity3 lightmap tiling offset.");
                    }
                }
                else
                {
                    if (version[0] > 5 || (version[0] == 5 && version[1] >= 5))
                    {
                        if (!Advance(ref pos, 4, limit)) // StaticBatchInfo
                        {
                            return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_StaticBatchInfo.");
                        }
                    }
                    else
                    {
                        if (!ReadArrayCount(ref pos, 4, out _)) // m_SubsetIndices
                        {
                            return RendererBinaryProbeResult.Fallback("Invalid or out-of-bounds Renderer.m_SubsetIndices array.");
                        }
                    }

                    if (!Advance(ref pos, pptrSize, limit)) // m_StaticBatchRoot
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_StaticBatchRoot.");
                    }
                }

                if (version[0] > 5 || (version[0] == 5 && version[1] >= 4))
                {
                    if (!Advance(ref pos, 2L * pptrSize, limit)) // m_ProbeAnchor + m_LightProbeVolumeOverride
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer probe anchor PPtrs.");
                    }
                    if (reader.m_Version >= SerializedFileFormatVersion.SharedTypeTrees
                        && (!Advance(ref pos, 2, limit) || !Align4(ref pos, limit)))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Unity 7000+ Renderer.m_GlobalIlluminationMeshLod.");
                    }
                }
                else if (version[0] > 3 || (version[0] == 3 && version[1] >= 5))
                {
                    if (!Advance(ref pos, 1, limit) || !Align4(ref pos, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_UseLightProbes.");
                    }
                    if (version[0] >= 5 && !Advance(ref pos, 4, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_ReflectionProbeUsage.");
                    }
                    if (!Advance(ref pos, pptrSize, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer.m_LightProbeAnchor.");
                    }
                }

                if (version[0] > 4 || (version[0] == 4 && version[1] >= 3))
                {
                    int sortBytes = (version[0] == 4 && version[1] == 3) ? 2 : 4;
                    if (version[0] > 5 || (version[0] == 5 && version[1] >= 6))
                    {
                        sortBytes += 2; // m_SortingLayer
                    }
                    sortBytes += 2; // m_SortingOrder
                    if (!Advance(ref pos, sortBytes, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer sorting fields.");
                    }

                    // AlignStream after m_SortingOrder: only require pad inside limit if more fields follow.
                    long postSortUnaligned = pos;
                    if (!Align4(ref pos, streamLength))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Renderer post-sorting alignment.");
                    }

                    if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 3))
                    {
                        if (pos > limit || !Advance(ref pos, 4, limit))
                        {
                            return RendererBinaryProbeResult.Fallback("Truncated Unity 6000.3+ Renderer.m_MaskInteraction.");
                        }
                    }
                    else if (!isSkinnedMeshRenderer && version[0] < 5 && pos > limit)
                    {
                        pos = postSortUnaligned;
                    }
                }

                long unalignedFinalEnd = pos;
                if (!isSkinnedMeshRenderer)
                {
                    if (version[0] >= 5 && !Advance(ref pos, pptrSize, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated MeshRenderer.m_AdditionalVertexStreams.");
                    }
                    if (version[0] >= 2020 && !Advance(ref pos, pptrSize, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated MeshRenderer.m_EnlightenVertexStream.");
                    }
                    if (reader.IsTuanjie && !Advance(ref pos, 4, limit)) // m_MaskInteraction
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated Tuanjie MeshRenderer.m_MaskInteraction.");
                    }
                    unalignedFinalEnd = pos;
                }
                else
                {
                    if (!Advance(ref pos, 6, limit) || !Align4(ref pos, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated SkinnedMeshRenderer header.");
                    }
                    if (version[0] == 2 && version[1] < 6 && !Advance(ref pos, pptrSize, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated SkinnedMeshRenderer.m_DisableAnimationWhenOffscreen.");
                    }
                    if (!Advance(ref pos, pptrSize, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated SkinnedMeshRenderer.m_Mesh.");
                    }
                    if (!ReadArrayCount(ref pos, pptrSize, out _))
                    {
                        return RendererBinaryProbeResult.Fallback("Invalid or out-of-bounds SkinnedMeshRenderer.m_Bones array.");
                    }
                    if ((version[0] > 4 || (version[0] == 4 && version[1] >= 3)) && !ReadArrayCount(ref pos, 4, out _))
                    {
                        return RendererBinaryProbeResult.Fallback("Invalid or out-of-bounds SkinnedMeshRenderer.m_BlendShapeWeights array.");
                    }
                    if ((version[0] > 3 || (version[0] == 3 && version[1] >= 5)) && !Advance(ref pos, pptrSize, limit))
                    {
                        return RendererBinaryProbeResult.Fallback("Truncated SkinnedMeshRenderer.m_RootBone.");
                    }
                    unalignedFinalEnd = pos;
                    if (version[0] > 3 || (version[0] == 3 && version[1] >= 4))
                    {
                        if (!Advance(ref pos, 25, limit)) // AABB (24) + m_DirtyAABB (1)
                        {
                            return RendererBinaryProbeResult.Fallback("Truncated SkinnedMeshRenderer.m_AABB/m_DirtyAABB.");
                        }
                        if (reader.IsTuanjie)
                        {
                            if (!Advance(ref pos, 1, limit) || !Align4(ref pos, limit) || !Advance(ref pos, 4, limit)) // m_ReleaseMeshData [ALIGN] + m_MaskInteraction
                            {
                                return RendererBinaryProbeResult.Fallback("Truncated Tuanjie SkinnedMeshRenderer tail fields.");
                            }
                        }
                        unalignedFinalEnd = pos;
                        if (!Align4(ref pos, streamLength))
                        {
                            return RendererBinaryProbeResult.Fallback("Truncated SkinnedMeshRenderer final alignment.");
                        }
                    }
                }

                // When an embedded TypeTree is present, detect drifted layouts where binary deserialization
                // did not consume the exact declared object byteSize (e.g., extra/missing fields).
                if (hasTypeTree)
                {
                    long consumedAligned = pos - start;
                    long consumedUnaligned = unalignedFinalEnd - start;
                    if (consumedAligned != reader.byteSize && consumedUnaligned != reader.byteSize)
                    {
                        return RendererBinaryProbeResult.Fallback(
                            $"{typeName} binary layout mismatch (consumed {consumedAligned} bytes, declared byteSize {reader.byteSize}).");
                    }
                }

                return RendererBinaryProbeResult.DirectBinary;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                return RendererBinaryProbeResult.Fallback($"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                reader.Position = savedPos;
            }
        }

        internal static void PopulateRendererFromTypeTree(Renderer target, OrderedDictionary dict, ObjectReader templateReader)
        {
            if (TryExtractPPtr<GameObject>(dict, "m_GameObject", target.assetsFile, out var gameObject) && gameObject != null)
            {
                target.m_GameObject = gameObject;
            }
            else
            {
                target.m_GameObject ??= new PPtr<GameObject>(0, 0, target.assetsFile);
            }

            if (TryExtractBoolean(dict, "m_Enabled", out var enabled))
            {
                target.m_Enabled = enabled;
            }

            if (TryExtractByte(dict, "m_CastShadows", out var castShadows))
            {
                target.m_CastShadows = castShadows;
            }
            else if (TryExtractBoolean(dict, "m_CastShadows", out var castShadowsBool))
            {
                target.m_CastShadows = castShadowsBool ? Renderer.ShadowCastingModeOn : Renderer.ShadowCastingModeOff;
            }

            if (TryExtractByte(dict, "m_ReceiveShadows", out var receiveShadows))
            {
                target.m_ReceiveShadows = receiveShadows;
            }
            else if (TryExtractBoolean(dict, "m_ReceiveShadows", out var receiveShadowsBool))
            {
                target.m_ReceiveShadows = receiveShadowsBool ? (byte)1 : (byte)0;
            }

            if (TryExtractByte(dict, "m_StaticShadowCaster", out var staticShadowCaster))
            {
                target.m_StaticShadowCaster = staticShadowCaster;
            }

            if (TryExtractByte(dict, "m_LightProbeUsage", out var lightProbeUsage))
            {
                target.m_LightProbeUsage = lightProbeUsage;
            }
            else if (TryExtractBoolean(dict, "m_UseLightProbes", out var useLightProbes))
            {
                target.m_LightProbeUsage = useLightProbes ? (byte)1 : (byte)0;
            }

            if (TryExtractByte(dict, "m_ReflectionProbeUsage", out var reflectionProbeUsage))
            {
                target.m_ReflectionProbeUsage = reflectionProbeUsage;
            }
            else if (TryExtractInt32(dict, "m_ReflectionProbeUsage", out var reflectionProbeUsageInt))
            {
                target.m_ReflectionProbeUsage = (byte)Math.Clamp(reflectionProbeUsageInt, 0, 255);
            }

            if (TryExtractUInt16(dict, "m_LightmapIndex", out var lightmapIndex))
            {
                target.m_LightmapIndex = (target.version != null && target.version.Length > 0 && target.version[0] < 5 && lightmapIndex == 0xFF)
                    ? (ushort)0xFFFF
                    : lightmapIndex;
            }

            if (TryExtractUInt16(dict, "m_LightmapIndexDynamic", out var lightmapIndexDynamic))
            {
                target.m_LightmapIndexDynamic = lightmapIndexDynamic;
            }

            if (TryExtractVector4(dict, "m_LightmapTilingOffset", out var lmTilingOffset)
                || TryExtractVector4(dict, "m_LightmapScaleOffset", out lmTilingOffset))
            {
                target.m_LightmapTilingOffset = lmTilingOffset;
            }

            if (TryExtractVector4(dict, "m_LightmapTilingOffsetDynamic", out var lmTilingOffsetDyn)
                || TryExtractVector4(dict, "m_LightmapScaleOffsetDynamic", out lmTilingOffsetDyn))
            {
                target.m_LightmapTilingOffsetDynamic = lmTilingOffsetDyn;
            }

            if (TryExtractPPtr<Transform>(dict, "m_ProbeAnchor", target.assetsFile, out var probeAnchor)
                || TryExtractPPtr<Transform>(dict, "m_LightProbeAnchor", target.assetsFile, out probeAnchor))
            {
                target.m_ProbeAnchor = probeAnchor;
            }

            target.m_Materials = TryExtractPPtrArray<Material>(dict, "m_Materials", target.assetsFile, out var materials)
                ? materials
                : Array.Empty<PPtr<Material>>();

            if (dict.Contains("m_StaticBatchInfo") && dict["m_StaticBatchInfo"] is IDictionary batchDict)
            {
                TryExtractUInt16(batchDict, "firstSubMesh", out var firstSubMesh);
                TryExtractUInt16(batchDict, "subMeshCount", out var subMeshCount);
                target.m_StaticBatchInfo = new StaticBatchInfo(CreateSyntheticZeroObjectReader(templateReader, 4))
                {
                    firstSubMesh = firstSubMesh,
                    subMeshCount = subMeshCount
                };
            }

            if (TryExtractUInt32Array(dict, "m_SubsetIndices", out var subsetIndices))
            {
                target.m_SubsetIndices = subsetIndices;
            }

            if (TryExtractByte(dict, "m_RayTracingAccelStructBuildFlagsOverride", out var rtOverride))
            {
                target.m_RayTracingAccelStructBuildFlagsOverride = rtOverride;
            }
            if (TryExtractByte(dict, "m_RayTracingAccelStructBuildFlags", out var rtFlags))
            {
                target.m_RayTracingAccelStructBuildFlags = rtFlags;
            }
            if (TryExtractByte(dict, "m_SmallMeshCulling", out var smallMeshCulling))
            {
                target.m_SmallMeshCulling = smallMeshCulling;
            }
            if (TryExtractByte(dict, "m_VirtualGeometry", out var virtualGeometry)
                || TryExtractByte(dict, "m_virtualGeometry", out virtualGeometry))
            {
                target.m_VirtualGeometry = virtualGeometry;
            }
            if (TryExtractByte(dict, "m_ShadingRate", out var shadingRate))
            {
                target.m_ShadingRate = shadingRate;
            }
            if (TryExtractByte(dict, "m_ForceDisableGRD", out var forceDisableGrd))
            {
                target.m_ForceDisableGRD = forceDisableGrd;
            }
            if (TryExtractByte(dict, "m_ForceDisableSmallMeshCull", out var forceDisableSmallMeshCull))
            {
                target.m_ForceDisableSmallMeshCull = forceDisableSmallMeshCull;
            }
            if (TryExtractInt16(dict, "m_ForceMeshLod", out var forceMeshLod))
            {
                target.m_ForceMeshLod = forceMeshLod;
            }
            if (TryExtractSingle(dict, "m_MeshLodSelectionBias", out var lodBias))
            {
                target.m_MeshLodSelectionBias = lodBias;
            }
            if (TryExtractUInt16(dict, "m_GlobalIlluminationMeshLod", out var globalIlluminationMeshLod))
            {
                target.m_GlobalIlluminationMeshLod = globalIlluminationMeshLod;
            }
            if (TryExtractUInt32(dict, "m_RenderingLayerMask", out var renderingLayerMask))
            {
                target.m_RenderingLayerMask = renderingLayerMask;
            }
            if (TryExtractInt32(dict, "m_RendererPriority", out var rendererPriority))
            {
                target.m_RendererPriority = rendererPriority;
            }
            if (TryExtractInt16(dict, "m_SortingLayer", out var sortingLayer))
            {
                target.m_SortingLayer = sortingLayer;
            }
            if (TryExtractInt16(dict, "m_SortingOrder", out var sortingOrder))
            {
                target.m_SortingOrder = sortingOrder;
            }
            if (TryExtractInt32(dict, "m_MaskInteraction", out var maskInteraction))
            {
                target.m_MaskInteraction = maskInteraction;
            }
        }

        internal static bool TryExtractPPtr<T>(IDictionary dict, string key, SerializedFile assetsFile, out PPtr<T>? value)
            where T : Object
        {
            value = null;
            if (!dict.Contains(key) || dict[key] is not IDictionary pptrDict)
            {
                return false;
            }

            return TryExtractPPtrFromDictionary(pptrDict, assetsFile, out value);
        }

        internal static bool TryExtractPPtrArray<T>(IDictionary dict, string key, SerializedFile assetsFile, out PPtr<T>[] value)
            where T : Object
        {
            value = Array.Empty<PPtr<T>>();
            if (!dict.Contains(key) || dict[key] is not IEnumerable items || dict[key] is string)
            {
                return false;
            }

            var list = new List<PPtr<T>>();
            foreach (var item in items)
            {
                if (item is IDictionary pptrDict && TryExtractPPtrFromDictionary<T>(pptrDict, assetsFile, out var pptr) && pptr != null)
                {
                    list.Add(pptr);
                }
            }

            value = list.Count == 0 ? Array.Empty<PPtr<T>>() : list.ToArray();
            return true;
        }

        private static bool TryExtractPPtrFromDictionary<T>(IDictionary pptrDict, SerializedFile assetsFile, out PPtr<T>? value)
            where T : Object
        {
            value = null;
            if (!pptrDict.Contains("m_FileID") || !pptrDict.Contains("m_PathID"))
            {
                return false;
            }

            if (!TryConvertInt32(pptrDict["m_FileID"], out int fileId)
                || !TryConvertInt64(pptrDict["m_PathID"], out long pathId))
            {
                return false;
            }

            value = new PPtr<T>(fileId, pathId, assetsFile);
            return true;
        }

        internal static bool TryExtractBoolean(IDictionary dict, string key, out bool value)
        {
            value = false;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToBoolean(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryExtractByte(IDictionary dict, string key, out byte value)
        {
            value = 0;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToByte(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryExtractInt16(IDictionary dict, string key, out short value)
        {
            value = 0;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToInt16(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryExtractUInt16(IDictionary dict, string key, out ushort value)
        {
            value = 0;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToUInt16(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryExtractInt32(IDictionary dict, string key, out int value)
        {
            value = 0;
            return dict.Contains(key) && TryConvertInt32(dict[key], out value);
        }

        internal static bool TryExtractUInt32(IDictionary dict, string key, out uint value)
        {
            value = 0;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = unchecked((uint)Convert.ToInt64(convertible, CultureInfo.InvariantCulture));
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryExtractSingle(IDictionary dict, string key, out float value)
        {
            value = 0f;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToSingle(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryExtractSingleArray(IDictionary dict, string key, out float[] value)
        {
            value = Array.Empty<float>();
            if (!dict.Contains(key) || dict[key] is not IEnumerable items || dict[key] is string)
            {
                return false;
            }

            var list = new List<float>();
            foreach (var item in items)
            {
                if (item is not IConvertible convertible) continue;
                try
                {
                    list.Add(Convert.ToSingle(convertible, CultureInfo.InvariantCulture));
                }
                catch
                {
                    // Skip non-numeric entries
                }
            }

            value = list.Count == 0 ? Array.Empty<float>() : list.ToArray();
            return true;
        }

        internal static bool TryExtractUInt32Array(IDictionary dict, string key, out uint[] value)
        {
            value = Array.Empty<uint>();
            if (!dict.Contains(key) || dict[key] is not IEnumerable items || dict[key] is string)
            {
                return false;
            }

            var list = new List<uint>();
            foreach (var item in items)
            {
                if (item is not IConvertible convertible) continue;
                try
                {
                    list.Add(unchecked((uint)Convert.ToInt64(convertible, CultureInfo.InvariantCulture)));
                }
                catch
                {
                    // Skip non-numeric entries
                }
            }

            value = list.Count == 0 ? Array.Empty<uint>() : list.ToArray();
            return true;
        }

        internal static bool TryExtractVector3(IDictionary dict, string key, out Vector3 value)
        {
            value = Vector3.Zero;
            if (!dict.Contains(key) || dict[key] is not IDictionary vecDict)
            {
                return false;
            }

            TryExtractSingle(vecDict, "x", out float x);
            TryExtractSingle(vecDict, "y", out float y);
            TryExtractSingle(vecDict, "z", out float z);
            value = new Vector3(x, y, z);
            return true;
        }

        internal static bool TryExtractVector4(IDictionary dict, string key, out Vector4 value)
        {
            value = Vector4.Zero;
            if (!dict.Contains(key) || dict[key] is not IDictionary vecDict)
            {
                return false;
            }

            TryExtractSingle(vecDict, "x", out float x);
            TryExtractSingle(vecDict, "y", out float y);
            TryExtractSingle(vecDict, "z", out float z);
            TryExtractSingle(vecDict, "w", out float w);
            value = new Vector4(x, y, z, w);
            return true;
        }

        private static bool TryConvertInt32(object? raw, out int value)
        {
            value = 0;
            if (raw is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToInt32(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryConvertInt64(object? raw, out long value)
        {
            value = 0;
            if (raw is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToInt64(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    internal readonly struct RendererBinaryProbeResult
    {
        public static readonly RendererBinaryProbeResult DirectBinary = new(useDirectBinary: true, reason: null);

        private RendererBinaryProbeResult(bool useDirectBinary, string? reason)
        {
            UseDirectBinary = useDirectBinary;
            Reason = reason;
        }

        public bool UseDirectBinary { get; }
        public string? Reason { get; }

        public static RendererBinaryProbeResult Fallback(string reason) => new(useDirectBinary: false, reason: reason);
    }
}
