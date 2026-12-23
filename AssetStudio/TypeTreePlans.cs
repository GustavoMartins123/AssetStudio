#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AssetStudio
{
    /// <summary>
    /// Identifies the full version, platform, endianness, and wire-layout context for a TypeTree schema.
    /// Prevents sharing schemas or read/write plans across incompatible formats, platforms, or Unity lines.
    /// </summary>
    public readonly record struct TypeTreeSchemaContext(
        SerializedFileFormatVersion FormatVersion,
        BuildTarget Platform,
        EngineVariant EngineVariant,
        EndianType Endian,
        bool HasRefTypeHash,
        int UnityMajorVersion,
        int UnityMinorVersion)
    {
        public static TypeTreeSchemaContext FromSerializedFile(SerializedFile? file)
        {
            if (file == null)
            {
                return default;
            }

            int[] ver = file.EffectiveVersion;
            int major = ver is { Length: > 0 } ? ver[0] : 0;
            int minor = ver is { Length: > 1 } ? ver[1] : 0;
            SerializedFileFormatVersion format = file.header?.m_Version ?? 0;
            bool hasRefTypeHash = format >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags;
            EndianType endian = file.reader?.Endian ?? EndianType.LittleEndian;
            return new TypeTreeSchemaContext(
                FormatVersion: format,
                Platform: file.m_TargetPlatform,
                EngineVariant: file.EngineVariant,
                Endian: endian,
                HasRefTypeHash: hasRefTypeHash,
                UnityMajorVersion: major,
                UnityMinorVersion: minor);
        }

        public static TypeTreeSchemaContext ForBlob(bool hasRefTypeHash, EndianType endian)
        {
            return new TypeTreeSchemaContext(
                FormatVersion: hasRefTypeHash
                    ? SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags
                    : SerializedFileFormatVersion.Unknown_12,
                Platform: BuildTarget.UnknownPlatform,
                EngineVariant: EngineVariant.Unity,
                Endian: endian,
                HasRefTypeHash: hasRefTypeHash,
                UnityMajorVersion: 0,
                UnityMinorVersion: 0);
        }
    }

    public enum TypeTreeFieldKind : byte
    {
        Complex = 0,
        SInt8 = 1,
        UInt8 = 2,
        Char = 3,
        SInt16 = 4,
        UInt16 = 5,
        SInt32 = 6,
        UInt32 = 7,
        SInt64 = 8,
        UInt64 = 9,
        Float = 10,
        Double = 11,
        Bool = 12,
        String = 13,
        Map = 14,
        TypelessData = 15,
        Array = 16,
        Pair = 17,
        ManagedReferencesRegistry = 18,
        ReferencedObject = 19
    }

    [Flags]
    public enum TypeTreeNodeLayoutFlags : byte
    {
        None = 0,
        AlignBytes = 1 << 0,
        IsArray = 1 << 1,
        HasChildren = 1 << 2,
        IsPrimitive = 1 << 3,
        HasRegistryFrame = 1 << 4
    }

    /// <summary>
    /// Compact 16-byte contiguous layout descriptor per <see cref="TypeTreeNode"/> for cache-friendly
    /// traversal, alignment checks, array detection, and type-tag dispatch without repeated string switches.
    /// </summary>
    public readonly struct TypeTreePackedNode
    {
        public readonly int NextSibling;
        public readonly int ByteSize;
        public readonly int FixedSubtreeBytes;
        public readonly ushort Level;
        public readonly TypeTreeFieldKind Kind;
        public readonly TypeTreeNodeLayoutFlags Flags;

        public TypeTreePackedNode(
            int nextSibling,
            int byteSize,
            int fixedSubtreeBytes,
            ushort level,
            TypeTreeFieldKind kind,
            TypeTreeNodeLayoutFlags flags)
        {
            NextSibling = nextSibling;
            ByteSize = byteSize;
            FixedSubtreeBytes = fixedSubtreeBytes;
            Level = level;
            Kind = kind;
            Flags = flags;
        }

        public bool AlignBytes => (Flags & TypeTreeNodeLayoutFlags.AlignBytes) != 0;
        public bool IsArray => (Flags & TypeTreeNodeLayoutFlags.IsArray) != 0;
        public bool HasChildren => (Flags & TypeTreeNodeLayoutFlags.HasChildren) != 0;
        public bool IsPrimitive => (Flags & TypeTreeNodeLayoutFlags.IsPrimitive) != 0;
        public bool HasRegistryFrame => (Flags & TypeTreeNodeLayoutFlags.HasRegistryFrame) != 0;
    }

    /// <summary>
    /// Precomputed, immutable read plan shared across all objects referencing the same canonical TypeTree node list.
    /// </summary>
    public sealed class TypeTreeReadPlan
    {
        private const int AlignFlagMask = 0x4000;
        private const int ArrayTypeFlagMask = 0x1;

        public static readonly TypeTreeReadPlan Empty = new(
            nodeCount: 0,
            nextSibling: Array.Empty<int>(),
            packedNodes: Array.Empty<TypeTreePackedNode>(),
            topLevelFieldCount: 0,
            schemaContext: default);

        public int NodeCount { get; }
        public int[] NextSibling { get; }
        public TypeTreePackedNode[] PackedNodes { get; }
        public int TopLevelFieldCount { get; }
        public TypeTreeSchemaContext SchemaContext { get; }

        private TypeTreeReadPlan(
            int nodeCount,
            int[] nextSibling,
            TypeTreePackedNode[] packedNodes,
            int topLevelFieldCount,
            TypeTreeSchemaContext schemaContext)
        {
            NodeCount = nodeCount;
            NextSibling = nextSibling;
            PackedNodes = packedNodes;
            TopLevelFieldCount = topLevelFieldCount;
            SchemaContext = schemaContext;
        }

        public long EstimateMemoryBytes()
        {
            return 64L
                + (long)NextSibling.Length * sizeof(int)
                + (long)PackedNodes.Length * Unsafe.SizeOf<TypeTreePackedNode>();
        }

        public static TypeTreeReadPlan Build(List<TypeTreeNode> nodes, TypeTreeSchemaContext schemaContext = default)
        {
            ArgumentNullException.ThrowIfNull(nodes);
            int count = nodes.Count;
            if (count == 0)
            {
                return Empty;
            }

            int[] nextSibling = ComputeNextSiblingTable(nodes);
            var packed = new TypeTreePackedNode[count];

            int topLevelFields = 0;
            for (int i = 1; i < count; i = nextSibling[i])
            {
                topLevelFields++;
            }

            for (int i = 0; i < count; i++)
            {
                TypeTreeNode node = nodes[i];
                TypeTreeFieldKind kind = ClassifyFieldKind(node.m_Type);
                TypeTreeNodeLayoutFlags flags = TypeTreeNodeLayoutFlags.None;
                if ((node.m_MetaFlag & AlignFlagMask) != 0)
                {
                    flags |= TypeTreeNodeLayoutFlags.AlignBytes;
                }
                if ((node.m_TypeFlags & ArrayTypeFlagMask) != 0)
                {
                    flags |= TypeTreeNodeLayoutFlags.IsArray;
                }
                if (nextSibling[i] > i + 1)
                {
                    flags |= TypeTreeNodeLayoutFlags.HasChildren;
                }
                if (IsPrimitiveKind(kind))
                {
                    flags |= TypeTreeNodeLayoutFlags.IsPrimitive;
                }
                if ((node.m_TypeFlags & TypeTreeHelper.RegistryFrameFlag) != 0)
                {
                    flags |= TypeTreeNodeLayoutFlags.HasRegistryFrame;
                }

                ushort clampedLevel = node.m_Level <= 0
                    ? (ushort)0
                    : (node.m_Level >= ushort.MaxValue ? ushort.MaxValue : (ushort)node.m_Level);

                packed[i] = new TypeTreePackedNode(
                    nextSibling: nextSibling[i],
                    byteSize: node.m_ByteSize,
                    fixedSubtreeBytes: ComputeFixedPrimitiveSize(kind, node.m_ByteSize),
                    level: clampedLevel,
                    kind: kind,
                    flags: flags);
            }

            return new TypeTreeReadPlan(count, nextSibling, packed, topLevelFields, schemaContext);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TypeTreeFieldKind ClassifyFieldKind(string? typeName)
        {
            return typeName switch
            {
                "SInt8" => TypeTreeFieldKind.SInt8,
                "UInt8" => TypeTreeFieldKind.UInt8,
                "char" => TypeTreeFieldKind.Char,
                "short" or "SInt16" => TypeTreeFieldKind.SInt16,
                "UInt16" or "unsigned short" => TypeTreeFieldKind.UInt16,
                "int" or "SInt32" => TypeTreeFieldKind.SInt32,
                "UInt32" or "unsigned int" or "Type*" => TypeTreeFieldKind.UInt32,
                "long long" or "SInt64" => TypeTreeFieldKind.SInt64,
                "UInt64" or "unsigned long long" or "FileSize" => TypeTreeFieldKind.UInt64,
                "float" => TypeTreeFieldKind.Float,
                "double" => TypeTreeFieldKind.Double,
                "bool" => TypeTreeFieldKind.Bool,
                "string" => TypeTreeFieldKind.String,
                "map" => TypeTreeFieldKind.Map,
                "TypelessData" => TypeTreeFieldKind.TypelessData,
                "Array" => TypeTreeFieldKind.Array,
                "pair" => TypeTreeFieldKind.Pair,
                "ManagedReferencesRegistry" => TypeTreeFieldKind.ManagedReferencesRegistry,
                "ReferencedObject" => TypeTreeFieldKind.ReferencedObject,
                _ => TypeTreeFieldKind.Complex
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsPrimitiveKind(TypeTreeFieldKind kind) =>
            kind is >= TypeTreeFieldKind.SInt8 and <= TypeTreeFieldKind.Bool;

        private static int ComputeFixedPrimitiveSize(TypeTreeFieldKind kind, int declaredByteSize)
        {
            return kind switch
            {
                TypeTreeFieldKind.SInt8 or TypeTreeFieldKind.UInt8 or TypeTreeFieldKind.Bool => 1,
                TypeTreeFieldKind.Char => declaredByteSize == 1 ? 1 : 2,
                TypeTreeFieldKind.SInt16 or TypeTreeFieldKind.UInt16 => 2,
                TypeTreeFieldKind.SInt32 or TypeTreeFieldKind.UInt32 or TypeTreeFieldKind.Float => 4,
                TypeTreeFieldKind.SInt64 or TypeTreeFieldKind.UInt64 or TypeTreeFieldKind.Double => 8,
                _ => -1
            };
        }

        internal static int[] ComputeNextSiblingTable(List<TypeTreeNode> nodes)
        {
            int count = nodes.Count;
            var nextSibling = new int[count];

            const int StackThreshold = 256;
            int[]? rentedStack = count > StackThreshold ? ArrayPool<int>.Shared.Rent(count) : null;
            Span<int> stack = rentedStack != null ? rentedStack.AsSpan(0, count) : stackalloc int[StackThreshold];

            try
            {
                int sp = 0;
                for (int i = 0; i < count; i++)
                {
                    int level = nodes[i].m_Level;
                    while (sp > 0 && nodes[stack[sp - 1]].m_Level >= level)
                    {
                        nextSibling[stack[--sp]] = i;
                    }
                    stack[sp++] = i;
                }

                while (sp > 0)
                {
                    nextSibling[stack[--sp]] = count;
                }

                return nextSibling;
            }
            finally
            {
                if (rentedStack != null)
                {
                    ArrayPool<int>.Shared.Return(rentedStack);
                }
            }
        }
    }

    public readonly record struct TypeTreeWritePlanKey(
        SerializedFileFormatVersion FormatVersion,
        bool BigEndian);

    /// <summary>
    /// Cached write plan for an immutable canonical TypeTree node list, keyed strictly by
    /// <c>(FormatVersion, BigEndian)</c> so incompatible serialization layouts are never mixed.
    /// </summary>
    public sealed class TypeTreeWritePlan
    {
        public SerializedFileFormatVersion FormatVersion { get; }
        public bool BigEndian { get; }
        public byte[]? EncodedBlobBytes { get; }
        public int[]? RecursiveChildCounts { get; }

        public TypeTreeWritePlan(
            SerializedFileFormatVersion formatVersion,
            bool bigEndian,
            byte[]? encodedBlobBytes,
            int[]? recursiveChildCounts)
        {
            FormatVersion = formatVersion;
            BigEndian = bigEndian;
            EncodedBlobBytes = encodedBlobBytes;
            RecursiveChildCounts = recursiveChildCounts;
        }

        public long EstimateMemoryBytes()
        {
            return 48L
                + (EncodedBlobBytes?.Length ?? 0)
                + (long)(RecursiveChildCounts?.Length ?? 0) * sizeof(int);
        }
    }

    internal sealed class CanonicalTypeTreeMetadata
    {
        public TypeTreeSchemaContext SchemaContext { get; }
        public TypeTreeReadPlan ReadPlan { get; }
        private readonly ConcurrentDictionary<TypeTreeWritePlanKey, TypeTreeWritePlan> _writePlans = new();
        private readonly Action<long>? _onWritePlanBytesDelta;

        public int CachedWritePlanCount => _writePlans.Count;

        public CanonicalTypeTreeMetadata(
            TypeTreeSchemaContext schemaContext,
            TypeTreeReadPlan readPlan,
            Action<long>? onWritePlanBytesDelta = null)
        {
            SchemaContext = schemaContext;
            ReadPlan = readPlan;
            _onWritePlanBytesDelta = onWritePlanBytesDelta;
        }

        public TypeTreeWritePlan GetOrAddWritePlan(
            TypeTreeWritePlanKey key,
            Func<TypeTreeWritePlanKey, TypeTreeWritePlan> factory)
        {
            if (_writePlans.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var created = factory(key);
            if (_writePlans.TryAdd(key, created))
            {
                _onWritePlanBytesDelta?.Invoke(created.EstimateMemoryBytes());
                return created;
            }

            return _writePlans.TryGetValue(key, out existing) ? existing : created;
        }

        public long ClearWritePlans()
        {
            long freed = 0;
            foreach (var key in _writePlans.Keys)
            {
                if (_writePlans.TryRemove(key, out var removed))
                {
                    freed += removed.EstimateMemoryBytes();
                }
            }

            if (freed > 0)
            {
                _onWritePlanBytesDelta?.Invoke(-freed);
            }

            return freed;
        }
    }
}
