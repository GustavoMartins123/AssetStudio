using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AssetStudio
{
    public class ObjectInfo : IEquatable<ObjectInfo>
    {
        public long byteStart;
        public uint byteSize;
        public int typeID;
        public int classID;
        public ushort isDestroyed;
        public byte stripped;

        public long m_PathID;
        public SerializedType? serializedType;

        public bool Equals(ObjectInfo? other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }
            if (other is null)
            {
                return false;
            }

            return m_PathID == other.m_PathID
                && byteStart == other.byteStart
                && byteSize == other.byteSize
                && typeID == other.typeID
                && classID == other.classID
                && isDestroyed == other.isDestroyed
                && stripped == other.stripped
                && ReferenceEquals(serializedType, other.serializedType);
        }

        public override bool Equals(object? obj) => obj is ObjectInfo other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(m_PathID, byteStart, byteSize, typeID, classID, isDestroyed, stripped, serializedType);

        public static bool operator ==(ObjectInfo? left, ObjectInfo? right) =>
            ReferenceEquals(left, right) || (left is not null && left.Equals(right));

        public static bool operator !=(ObjectInfo? left, ObjectInfo? right) =>
            !(left == right);
    }

    /// <summary>
    /// Compact 24-byte value-type representation of a serialized Unity object table entry.
    /// Contains no managed object references so the GC does not scan object-table arrays.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct CompactObjectInfo
    {
        internal const int MaxInlineTypeIndex = 0x007F_FFFF; // 23 bits (up to 8,388,607 types)
        private const int InlineTypeIndexMask = 0x007F_FFFF;
        private const int StrippedShift = 23;

        public readonly long PathId;
        public readonly long ByteStart;
        public readonly uint ByteSize;
        internal readonly int PackedTypeOrExt;

        internal CompactObjectInfo(long pathId, long byteStart, uint byteSize, int packedTypeOrExt)
        {
            PathId = pathId;
            ByteStart = byteStart;
            ByteSize = byteSize;
            PackedTypeOrExt = packedTypeOrExt;
        }

        internal bool IsInline => PackedTypeOrExt >= 0;
        internal int InlineTypeIndex => PackedTypeOrExt & InlineTypeIndexMask;
        internal byte InlineStripped => (byte)((uint)PackedTypeOrExt >> StrippedShift);
        internal int ExtraIndex => ~PackedTypeOrExt;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int PackInline(int typeIndex, byte stripped) =>
            typeIndex | ((int)stripped << StrippedShift);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int PackExtra(int extraIndex) => ~extraIndex;
    }

    internal readonly struct ExtraTypeDescriptor : IEquatable<ExtraTypeDescriptor>
    {
        public readonly int TypeId;
        public readonly int ClassId;
        public readonly ushort IsDestroyed;
        public readonly byte Stripped;
        public readonly SerializedType? SerializedType;

        public ExtraTypeDescriptor(int typeId, int classId, ushort isDestroyed, byte stripped, SerializedType? serializedType)
        {
            TypeId = typeId;
            ClassId = classId;
            IsDestroyed = isDestroyed;
            Stripped = stripped;
            SerializedType = serializedType;
        }

        public bool Equals(ExtraTypeDescriptor other) =>
            TypeId == other.TypeId
            && ClassId == other.ClassId
            && IsDestroyed == other.IsDestroyed
            && Stripped == other.Stripped
            && ReferenceEquals(SerializedType, other.SerializedType);

        public override bool Equals(object? obj) => obj is ExtraTypeDescriptor other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(TypeId, ClassId, IsDestroyed, Stripped, RuntimeHelpers.GetHashCode(SerializedType));
    }

    internal sealed class CompactObjectInfoStore
    {
        private const int Tombstone = -1;

        private CompactObjectInfo[] _items;
        private int _listCount;
        private bool _listDetached;

        private int[] _buckets; // 0 = empty, >0 = index + 1 into _items, -1 = tombstone
        private ulong _fastModMultiplier;
        private int _dictBaseCount;
        private int _dictItemLimit;
        private Dictionary<long, ObjectInfo>? _dictOverrides;

        private readonly List<SerializedType>? _types;
        private ExtraTypeDescriptor[]? _extraDescriptors;
        private int _extraCount;
        private Dictionary<ExtraTypeDescriptor, int>? _extraInternMap;

        internal CompactObjectInfoStore(int objectCount, List<SerializedType>? types)
        {
            _types = types;
            if (objectCount > 0)
            {
                _items = new CompactObjectInfo[objectCount];
                int bucketCapacity = GetBucketCapacity(objectCount);
                _buckets = new int[bucketCapacity];
                _fastModMultiplier = GetFastModMultiplier((uint)bucketCapacity);
            }
            else
            {
                _items = Array.Empty<CompactObjectInfo>();
                _buckets = Array.Empty<int>();
            }
        }

        internal CompactObjectInfoStore(int initialListCapacity, List<SerializedType>? types, bool standaloneList)
        {
            _types = types;
            _items = initialListCapacity > 0 ? new CompactObjectInfo[initialListCapacity] : Array.Empty<CompactObjectInfo>();
            _buckets = Array.Empty<int>();
            _ = standaloneList;
        }

        internal int ListCount => _listCount;
        internal int ListCapacity => _items.Length;
        internal int DictCount => _dictBaseCount + (_dictOverrides?.Count ?? 0);
        internal bool HasLiveBaseDictionary => _dictBaseCount > 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void AddDuringLoad(in CompactObjectInfo item)
        {
            int index = _listCount;
            _items[index] = item;
            _listCount = index + 1;
            _dictItemLimit = _listCount;

            int[] buckets = _buckets;
            int bucketCount = buckets.Length;
            int slot = (int)FastMod(HashPathId(item.PathId), (uint)bucketCount, _fastModMultiplier);
            while (true)
            {
                int entry = buckets[slot];
                if (entry == 0)
                {
                    buckets[slot] = index + 1;
                    _dictBaseCount++;
                    return;
                }
                if (_items[entry - 1].PathId == item.PathId)
                {
                    // Duplicate m_PathID: preserve Dictionary[pathId] = objectInfo last-wins semantics.
                    buckets[slot] = index + 1;
                    return;
                }
                if (++slot == bucketCount)
                {
                    slot = 0;
                }
            }
        }

        internal int InternExtraDuringLoad(
            int typeId,
            int classId,
            ushort isDestroyed,
            byte stripped,
            SerializedType? serializedType,
            ref Dictionary<ExtraTypeDescriptor, int>? transientMap)
        {
            var descriptor = new ExtraTypeDescriptor(typeId, classId, isDestroyed, stripped, serializedType);
            if (transientMap != null && transientMap.TryGetValue(descriptor, out int existing))
            {
                return existing;
            }

            if (transientMap == null)
            {
                for (int i = 0; i < _extraCount; i++)
                {
                    if (_extraDescriptors![i].Equals(descriptor))
                    {
                        return i;
                    }
                }
            }

            int index = AppendExtraDescriptor(descriptor);
            if (transientMap != null)
            {
                transientMap.Add(descriptor, index);
            }
            else if (_extraCount > 16)
            {
                transientMap = new Dictionary<ExtraTypeDescriptor, int>(_extraCount * 2);
                for (int i = 0; i < _extraCount; i++)
                {
                    transientMap[_extraDescriptors![i]] = i;
                }
            }

            return index;
        }

        private int InternExtra(int typeId, int classId, ushort isDestroyed, byte stripped, SerializedType? serializedType)
        {
            var descriptor = new ExtraTypeDescriptor(typeId, classId, isDestroyed, stripped, serializedType);
            if (_extraInternMap != null)
            {
                if (_extraInternMap.TryGetValue(descriptor, out int existing))
                {
                    return existing;
                }
                int idx = AppendExtraDescriptor(descriptor);
                _extraInternMap.Add(descriptor, idx);
                return idx;
            }

            for (int i = 0; i < _extraCount; i++)
            {
                if (_extraDescriptors![i].Equals(descriptor))
                {
                    return i;
                }
            }

            int index = AppendExtraDescriptor(descriptor);
            if (_extraCount > 16)
            {
                var map = new Dictionary<ExtraTypeDescriptor, int>(_extraCount * 2);
                for (int i = 0; i < _extraCount; i++)
                {
                    map[_extraDescriptors![i]] = i;
                }
                _extraInternMap = map;
            }

            return index;
        }

        private int AppendExtraDescriptor(in ExtraTypeDescriptor descriptor)
        {
            if (_extraDescriptors == null)
            {
                _extraDescriptors = new ExtraTypeDescriptor[4];
            }
            else if (_extraCount == _extraDescriptors.Length)
            {
                int newSize = Math.Min(Array.MaxLength, _extraDescriptors.Length * 2);
                Array.Resize(ref _extraDescriptors, newSize);
            }

            int index = _extraCount++;
            _extraDescriptors[index] = descriptor;
            return index;
        }

        internal CompactObjectInfo Pack(ObjectInfo item)
        {
            ArgumentNullException.ThrowIfNull(item);

            int typeId = item.typeID;
            if (item.isDestroyed == 0
                && (uint)typeId <= CompactObjectInfo.MaxInlineTypeIndex
                && _types != null
                && (uint)typeId < (uint)_types.Count)
            {
                var type = _types[typeId];
                if (ReferenceEquals(item.serializedType, type) && item.classID == type.classID)
                {
                    return new CompactObjectInfo(
                        item.m_PathID,
                        item.byteStart,
                        item.byteSize,
                        CompactObjectInfo.PackInline(typeId, item.stripped));
                }
            }

            int extraIndex = InternExtra(item.typeID, item.classID, item.isDestroyed, item.stripped, item.serializedType);
            return new CompactObjectInfo(
                item.m_PathID,
                item.byteStart,
                item.byteSize,
                CompactObjectInfo.PackExtra(extraIndex));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ObjectInfo Materialize(int index, ObjectInfo? destination = null)
        {
            ref readonly var compact = ref _items[index];
            var info = destination ?? new ObjectInfo();
            info.m_PathID = compact.PathId;
            info.byteStart = compact.ByteStart;
            info.byteSize = compact.ByteSize;
            if (compact.IsInline)
            {
                int typeIndex = compact.InlineTypeIndex;
                SerializedType? st = _types != null && (uint)typeIndex < (uint)_types.Count
                    ? _types[typeIndex]
                    : null;
                info.typeID = typeIndex;
                info.classID = st?.classID ?? 0;
                info.isDestroyed = 0;
                info.stripped = compact.InlineStripped;
                info.serializedType = st;
            }
            else
            {
                ref readonly var extra = ref _extraDescriptors![compact.ExtraIndex];
                info.typeID = extra.TypeId;
                info.classID = extra.ClassId;
                info.isDestroyed = extra.IsDestroyed;
                info.stripped = extra.Stripped;
                info.serializedType = extra.SerializedType;
            }
            return info;
        }

        internal bool Matches(int index, ObjectInfo item)
        {
            ref readonly var compact = ref _items[index];
            if (compact.PathId != item.m_PathID
                || compact.ByteStart != item.byteStart
                || compact.ByteSize != item.byteSize)
            {
                return false;
            }

            if (compact.IsInline)
            {
                int typeIndex = compact.InlineTypeIndex;
                SerializedType? st = _types != null && (uint)typeIndex < (uint)_types.Count
                    ? _types[typeIndex]
                    : null;
                return item.typeID == typeIndex
                    && item.classID == (st?.classID ?? 0)
                    && item.isDestroyed == 0
                    && item.stripped == compact.InlineStripped
                    && ReferenceEquals(item.serializedType, st);
            }

            ref readonly var extra = ref _extraDescriptors![compact.ExtraIndex];
            return item.typeID == extra.TypeId
                && item.classID == extra.ClassId
                && item.isDestroyed == extra.IsDestroyed
                && item.stripped == extra.Stripped
                && ReferenceEquals(item.serializedType, extra.SerializedType);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExtractMetadata(int index, out long byteStart, out uint byteSize, out int classId, out int typeId)
        {
            ref readonly var compact = ref _items[index];
            byteStart = compact.ByteStart;
            byteSize = compact.ByteSize;
            if (compact.IsInline)
            {
                int typeIndex = compact.InlineTypeIndex;
                typeId = typeIndex;
                classId = _types != null && (uint)typeIndex < (uint)_types.Count
                    ? _types[typeIndex].classID
                    : 0;
            }
            else
            {
                ref readonly var extra = ref _extraDescriptors![compact.ExtraIndex];
                typeId = extra.TypeId;
                classId = extra.ClassId;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ExtractClassId(int index)
        {
            ref readonly var compact = ref _items[index];
            if (compact.IsInline)
            {
                int typeIndex = compact.InlineTypeIndex;
                return _types != null && (uint)typeIndex < (uint)_types.Count
                    ? _types[typeIndex].classID
                    : 0;
            }

            return _extraDescriptors![compact.ExtraIndex].ClassId;
        }

        // ---- List operations ----

        internal ObjectInfo GetListItem(int index, ObjectInfo? destination = null)
        {
            if ((uint)index >= (uint)_listCount)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            return Materialize(index, destination);
        }

        internal void AddListItem(ObjectInfo item)
        {
            var packed = Pack(item);
            EnsureListCapacity(_listCount + 1);
            _items[_listCount++] = packed;
        }

        internal void SetListItem(int index, ObjectInfo item)
        {
            if ((uint)index >= (uint)_listCount)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            _items[index] = Pack(item);
        }

        internal void InsertListItem(int index, ObjectInfo item)
        {
            if ((uint)index > (uint)_listCount)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            var packed = Pack(item);
            EnsureListCapacity(_listCount + 1);
            if (index < _listCount)
            {
                Array.Copy(_items, index, _items, index + 1, _listCount - index);
            }
            _items[index] = packed;
            _listCount++;
        }

        internal void RemoveListItemAt(int index)
        {
            if ((uint)index >= (uint)_listCount)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            _listCount--;
            if (index < _listCount)
            {
                Array.Copy(_items, index + 1, _items, index, _listCount - index);
            }
            _items[_listCount] = default;
        }

        internal int IndexOfListItem(ObjectInfo? item)
        {
            if (item is null)
            {
                return -1;
            }
            for (int i = 0; i < _listCount; i++)
            {
                if (Matches(i, item))
                {
                    return i;
                }
            }
            return -1;
        }

        internal void SetListCapacity(int capacity)
        {
            int minCapacity = Math.Max(_listCount, _dictBaseCount > 0 ? _dictItemLimit : 0);
            if (capacity < _listCount)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity));
            }
            int target = Math.Max(capacity, minCapacity);
            if (target != _items.Length)
            {
                if (target == 0)
                {
                    _items = Array.Empty<CompactObjectInfo>();
                }
                else
                {
                    Array.Resize(ref _items, target);
                }
            }
        }

        internal void TrimListExcess()
        {
            if (_dictBaseCount == 0)
            {
                if (_listCount == 0)
                {
                    ReleaseItemsAndExtras();
                }
                else if (_items.Length > _listCount)
                {
                    Array.Resize(ref _items, _listCount);
                }
            }
            else
            {
                int keep = Math.Max(_listCount, _dictItemLimit);
                if (_items.Length > keep)
                {
                    Array.Resize(ref _items, keep);
                }
            }
        }

        internal CompactObjectInfoStore DetachListForMutation()
        {
            var detached = new CompactObjectInfoStore(_listCount, _types, standaloneList: true);
            if (_listCount > 0)
            {
                Array.Copy(_items, 0, detached._items, 0, _listCount);
                detached._listCount = _listCount;
            }
            if (_extraCount > 0 && _extraDescriptors != null)
            {
                detached._extraDescriptors = new ExtraTypeDescriptor[_extraCount];
                Array.Copy(_extraDescriptors, 0, detached._extraDescriptors, 0, _extraCount);
                detached._extraCount = _extraCount;
            }

            ReleaseListReference();
            return detached;
        }

        internal CompactObjectInfoStore ClearOrDetachList()
        {
            if (_dictBaseCount > 0)
            {
                ReleaseListReference();
                return new CompactObjectInfoStore(0, _types, standaloneList: true);
            }

            _listCount = 0;
            ReleaseItemsAndExtras();
            return this;
        }

        internal void ReleaseListReference()
        {
            _listDetached = true;
            _listCount = 0;
            if (_dictBaseCount == 0)
            {
                ReleaseItemsAndExtras();
            }
        }

        private void EnsureListCapacity(int min)
        {
            if (_items.Length >= min)
            {
                return;
            }
            int newCapacity = _items.Length == 0 ? 4 : _items.Length * 2;
            if ((uint)newCapacity > (uint)Array.MaxLength)
            {
                newCapacity = Array.MaxLength;
            }
            if (newCapacity < min)
            {
                newCapacity = min;
            }
            Array.Resize(ref _items, newCapacity);
        }

        private void ReleaseItemsAndExtras()
        {
            _items = Array.Empty<CompactObjectInfo>();
            _extraDescriptors = null;
            _extraCount = 0;
            _extraInternMap = null;
        }

        // ---- Dictionary operations ----

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int FindBucketSlot(long pathId)
        {
            int[] buckets = _buckets;
            int bucketCount = buckets.Length;
            if (bucketCount == 0)
            {
                return -1;
            }

            CompactObjectInfo[] items = _items;
            int slot = (int)FastMod(HashPathId(pathId), (uint)bucketCount, _fastModMultiplier);
            int remaining = bucketCount;
            while (remaining-- > 0)
            {
                int entry = buckets[slot];
                if (entry == 0)
                {
                    return -1;
                }
                if (entry > 0 && items[entry - 1].PathId == pathId)
                {
                    return slot;
                }
                if (++slot == bucketCount)
                {
                    slot = 0;
                }
            }

            return -1;
        }

        internal bool DictContainsKey(long key)
        {
            if (_dictOverrides != null && _dictOverrides.ContainsKey(key))
            {
                return true;
            }
            return FindBucketSlot(key) >= 0;
        }

        internal bool DictTryGetValue(long key, [MaybeNullWhen(false)] out ObjectInfo value)
        {
            if (_dictOverrides != null && _dictOverrides.TryGetValue(key, out value))
            {
                return true;
            }

            int slot = FindBucketSlot(key);
            if (slot >= 0)
            {
                value = Materialize(_buckets[slot] - 1);
                return true;
            }

            value = null;
            return false;
        }

        internal bool DictTryGetMetadata(long key, out long byteStart, out uint byteSize, out int classId, out int typeId)
        {
            if (_dictOverrides != null && _dictOverrides.TryGetValue(key, out var ov))
            {
                byteStart = ov.byteStart;
                byteSize = ov.byteSize;
                classId = ov.classID;
                typeId = ov.typeID;
                return true;
            }

            int slot = FindBucketSlot(key);
            if (slot >= 0)
            {
                ExtractMetadata(_buckets[slot] - 1, out byteStart, out byteSize, out classId, out typeId);
                return true;
            }

            byteStart = 0;
            byteSize = 0;
            classId = 0;
            typeId = 0;
            return false;
        }

        internal bool DictTryGetClassId(long key, out int classId)
        {
            if (_dictOverrides != null && _dictOverrides.TryGetValue(key, out var ov))
            {
                classId = ov.classID;
                return true;
            }

            int slot = FindBucketSlot(key);
            if (slot >= 0)
            {
                classId = ExtractClassId(_buckets[slot] - 1);
                return true;
            }

            classId = 0;
            return false;
        }

        internal void DictSet(long key, ObjectInfo value)
        {
            int slot = FindBucketSlot(key);
            if (slot >= 0)
            {
                _buckets[slot] = Tombstone;
                _dictBaseCount--;
            }

            (_dictOverrides ??= new Dictionary<long, ObjectInfo>())[key] = value;
        }

        internal void DictAdd(long key, ObjectInfo value)
        {
            if (DictContainsKey(key))
            {
                throw new ArgumentException($"An item with the same key has already been added. Key: {key}", nameof(key));
            }
            (_dictOverrides ??= new Dictionary<long, ObjectInfo>()).Add(key, value);
        }

        internal bool DictTryAdd(long key, ObjectInfo value)
        {
            if (DictContainsKey(key))
            {
                return false;
            }
            (_dictOverrides ??= new Dictionary<long, ObjectInfo>()).Add(key, value);
            return true;
        }

        internal bool DictRemove(long key)
        {
            if (_dictOverrides != null && _dictOverrides.Remove(key))
            {
                return true;
            }

            int slot = FindBucketSlot(key);
            if (slot >= 0)
            {
                _buckets[slot] = Tombstone;
                _dictBaseCount--;
                if (_dictBaseCount == 0 && _listDetached)
                {
                    _buckets = Array.Empty<int>();
                    _fastModMultiplier = 0;
                    _dictItemLimit = 0;
                    ReleaseItemsAndExtras();
                }
                return true;
            }

            return false;
        }

        internal bool DictRemove(long key, [MaybeNullWhen(false)] out ObjectInfo value)
        {
            if (_dictOverrides != null && _dictOverrides.Remove(key, out value))
            {
                return true;
            }

            int slot = FindBucketSlot(key);
            if (slot >= 0)
            {
                value = Materialize(_buckets[slot] - 1);
                _buckets[slot] = Tombstone;
                _dictBaseCount--;
                if (_dictBaseCount == 0 && _listDetached)
                {
                    _buckets = Array.Empty<int>();
                    _fastModMultiplier = 0;
                    _dictItemLimit = 0;
                    ReleaseItemsAndExtras();
                }
                return true;
            }

            value = null;
            return false;
        }

        internal void DictClear()
        {
            _dictOverrides?.Clear();
            _dictOverrides = null;
            _dictBaseCount = 0;
            _dictItemLimit = 0;
            _buckets = Array.Empty<int>();
            _fastModMultiplier = 0;
            if (_listDetached || _listCount == 0)
            {
                ReleaseItemsAndExtras();
            }
        }

        internal void DictTrimExcess()
        {
            if (_dictOverrides != null)
            {
                if (_dictOverrides.Count == 0)
                {
                    _dictOverrides = null;
                }
                else
                {
                    _dictOverrides.TrimExcess();
                }
            }

            if (_dictBaseCount == 0)
            {
                _buckets = Array.Empty<int>();
                _fastModMultiplier = 0;
                _dictItemLimit = 0;
                if (_listDetached || _listCount == 0)
                {
                    ReleaseItemsAndExtras();
                }
                return;
            }

            int targetCapacity = GetBucketCapacity(_dictBaseCount);
            if (_buckets.Length > targetCapacity * 2L)
            {
                RehashBuckets(targetCapacity);
            }
        }

        private void RehashBuckets(int newCapacity)
        {
            var newBuckets = new int[newCapacity];
            ulong newMultiplier = GetFastModMultiplier((uint)newCapacity);
            int[] oldBuckets = _buckets;
            CompactObjectInfo[] items = _items;

            for (int i = 0; i < oldBuckets.Length; i++)
            {
                int entry = oldBuckets[i];
                if (entry <= 0)
                {
                    continue;
                }

                long pathId = items[entry - 1].PathId;
                int slot = (int)FastMod(HashPathId(pathId), (uint)newCapacity, newMultiplier);
                while (newBuckets[slot] != 0)
                {
                    if (++slot == newCapacity)
                    {
                        slot = 0;
                    }
                }
                newBuckets[slot] = entry;
            }

            _buckets = newBuckets;
            _fastModMultiplier = newMultiplier;
        }

        internal IEnumerator<KeyValuePair<long, ObjectInfo>> DictGetEnumerator()
        {
            int[] buckets = _buckets;
            for (int i = 0; i < buckets.Length; i++)
            {
                int entry = buckets[i];
                if (entry > 0)
                {
                    int idx = entry - 1;
                    yield return new KeyValuePair<long, ObjectInfo>(_items[idx].PathId, Materialize(idx));
                }
            }

            if (_dictOverrides != null)
            {
                foreach (var kvp in _dictOverrides)
                {
                    yield return kvp;
                }
            }
        }

        internal IEnumerator<long> DictGetKeysEnumerator()
        {
            int[] buckets = _buckets;
            for (int i = 0; i < buckets.Length; i++)
            {
                int entry = buckets[i];
                if (entry > 0)
                {
                    yield return _items[entry - 1].PathId;
                }
            }

            if (_dictOverrides != null)
            {
                foreach (var key in _dictOverrides.Keys)
                {
                    yield return key;
                }
            }
        }

        internal IEnumerator<ObjectInfo> DictGetValuesEnumerator()
        {
            int[] buckets = _buckets;
            for (int i = 0; i < buckets.Length; i++)
            {
                int entry = buckets[i];
                if (entry > 0)
                {
                    yield return Materialize(entry - 1);
                }
            }

            if (_dictOverrides != null)
            {
                foreach (var val in _dictOverrides.Values)
                {
                    yield return val;
                }
            }
        }

        internal Dictionary<long, ObjectInfo> DictToDictionary()
        {
            var result = new Dictionary<long, ObjectInfo>(DictCount);
            int[] buckets = _buckets;
            for (int i = 0; i < buckets.Length; i++)
            {
                int entry = buckets[i];
                if (entry > 0)
                {
                    int idx = entry - 1;
                    result[_items[idx].PathId] = Materialize(idx);
                }
            }

            if (_dictOverrides != null)
            {
                foreach (var kvp in _dictOverrides)
                {
                    result[kvp.Key] = kvp.Value;
                }
            }

            return result;
        }

        // ---- Hashing & Prime Helpers ----

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint HashPathId(long pathId)
        {
            ulong z = (ulong)pathId;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (uint)z;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong GetFastModMultiplier(uint divisor) =>
            ulong.MaxValue / divisor + 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint FastMod(uint value, uint divisor, ulong multiplier) =>
            (uint)(((((multiplier * value) >> 32) + 1) * divisor) >> 32);

        internal static int GetBucketCapacity(int itemCount)
        {
            if (itemCount <= 0)
            {
                return 0;
            }
            // Target ~66.7% load factor (1.5x slots) for low probe count and compact ~12 MB table at 2M items.
            long min = (long)itemCount + (itemCount >> 1) + 1;
            if (min < 3)
            {
                min = 3;
            }
            if (min > Array.MaxLength)
            {
                min = Array.MaxLength;
            }
            return GetNextPrime((int)min);
        }

        internal static int GetNextPrime(int min)
        {
            if (min <= 3)
            {
                return 3;
            }
            int candidate = (min & 1) == 0 ? min + 1 : min;
            while (candidate > 0 && candidate <= Array.MaxLength)
            {
                if (IsPrime(candidate))
                {
                    return candidate;
                }
                candidate += 2;
            }
            return min;
        }

        private static bool IsPrime(int candidate)
        {
            if (candidate < 2)
            {
                return false;
            }
            if ((candidate & 1) == 0)
            {
                return candidate == 2;
            }
            if (candidate % 3 == 0)
            {
                return candidate == 3;
            }
            int limit = (int)Math.Sqrt(candidate);
            for (int i = 5; i <= limit; i += 6)
            {
                if (candidate % i == 0 || candidate % (i + 2) == 0)
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// List facade over a compact value-type <see cref="CompactObjectInfo"/> backing store,
    /// maintaining full source compatibility with <see cref="List{ObjectInfo}"/> callers.
    /// </summary>
    [CollectionBuilder(typeof(CompactObjectInfoList), nameof(Create))]
    public sealed class CompactObjectInfoList : IList<ObjectInfo>, IReadOnlyList<ObjectInfo>
    {
        private CompactObjectInfoStore? _store;
        private readonly List<ObjectInfo>? _externalList;

        public CompactObjectInfoList()
        {
            _store = new CompactObjectInfoStore(0, types: null, standaloneList: true);
        }

        public CompactObjectInfoList(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(capacity);
            _store = new CompactObjectInfoStore(capacity, types: null, standaloneList: true);
        }

        internal CompactObjectInfoList(CompactObjectInfoStore store)
        {
            _store = store;
        }

        private CompactObjectInfoList(List<ObjectInfo> externalList)
        {
            _externalList = externalList;
        }

        public static CompactObjectInfoList Create(ReadOnlySpan<ObjectInfo> items)
        {
            var list = new CompactObjectInfoList(items.Length);
            for (int i = 0; i < items.Length; i++)
            {
                list.Add(items[i]);
            }
            return list;
        }

        [return: NotNullIfNotNull(nameof(list))]
        public static implicit operator CompactObjectInfoList?(List<ObjectInfo>? list) =>
            list is null ? null : new CompactObjectInfoList(list);

        [return: NotNullIfNotNull(nameof(list))]
        public static implicit operator List<ObjectInfo>?(CompactObjectInfoList? list) =>
            list is null ? null : (list._externalList ?? list.ToList());

        public int Count => _externalList != null ? _externalList.Count : _store!.ListCount;

        // The indexer remains a snapshot. The lazy scanner consumes each row immediately
        // and can reuse one buffer per scan without retaining a second table of objects.
        internal ObjectInfo ReadForIndex(int index, ObjectInfo scratch) =>
            _externalList != null ? _externalList[index] : _store!.GetListItem(index, scratch);

        public int Capacity
        {
            get => _externalList != null ? _externalList.Capacity : _store!.ListCapacity;
            set
            {
                if (_externalList != null)
                {
                    _externalList.Capacity = value;
                }
                else
                {
                    _store!.SetListCapacity(value);
                }
            }
        }

        public bool IsReadOnly => false;

        public ObjectInfo this[int index]
        {
            get => _externalList != null ? _externalList[index] : _store!.GetListItem(index);
            set
            {
                if (_externalList != null)
                {
                    _externalList[index] = value;
                    return;
                }

                if (_store!.HasLiveBaseDictionary)
                {
                    _store = _store.DetachListForMutation();
                }
                _store.SetListItem(index, value);
            }
        }

        public void Add(ObjectInfo item)
        {
            if (_externalList != null)
            {
                _externalList.Add(item);
                return;
            }
            _store!.AddListItem(item);
        }

        public void AddRange(IEnumerable<ObjectInfo> collection)
        {
            ArgumentNullException.ThrowIfNull(collection);
            if (_externalList != null)
            {
                _externalList.AddRange(collection);
                return;
            }
            foreach (var item in collection)
            {
                _store!.AddListItem(item);
            }
        }

        public void Insert(int index, ObjectInfo item)
        {
            if (_externalList != null)
            {
                _externalList.Insert(index, item);
                return;
            }
            if (_store!.HasLiveBaseDictionary)
            {
                _store = _store.DetachListForMutation();
            }
            _store.InsertListItem(index, item);
        }

        public bool Remove(ObjectInfo item)
        {
            if (_externalList != null)
            {
                return _externalList.Remove(item);
            }
            int idx = _store!.IndexOfListItem(item);
            if (idx < 0)
            {
                return false;
            }
            RemoveAt(idx);
            return true;
        }

        public void RemoveAt(int index)
        {
            if (_externalList != null)
            {
                _externalList.RemoveAt(index);
                return;
            }
            if (_store!.HasLiveBaseDictionary)
            {
                _store = _store.DetachListForMutation();
            }
            _store.RemoveListItemAt(index);
        }

        public void Clear()
        {
            if (_externalList != null)
            {
                _externalList.Clear();
                return;
            }
            _store = _store!.ClearOrDetachList();
        }

        public void TrimExcess()
        {
            if (_externalList != null)
            {
                _externalList.TrimExcess();
                return;
            }
            _store!.TrimListExcess();
        }

        public bool Contains(ObjectInfo item) =>
            _externalList != null ? _externalList.Contains(item) : _store!.IndexOfListItem(item) >= 0;

        public int IndexOf(ObjectInfo item) =>
            _externalList != null ? _externalList.IndexOf(item) : _store!.IndexOfListItem(item);

        public void CopyTo(ObjectInfo[] array, int arrayIndex)
        {
            if (_externalList != null)
            {
                _externalList.CopyTo(array, arrayIndex);
                return;
            }

            ArgumentNullException.ThrowIfNull(array);
            ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
            int count = _store!.ListCount;
            if (array.Length - arrayIndex < count)
            {
                throw new ArgumentException("Destination array is not long enough to copy all the items in the collection.");
            }
            for (int i = 0; i < count; i++)
            {
                array[arrayIndex + i] = _store.GetListItem(i);
            }
        }

        public ObjectInfo[] ToArray()
        {
            if (_externalList != null)
            {
                return _externalList.ToArray();
            }
            int count = _store!.ListCount;
            if (count == 0)
            {
                return Array.Empty<ObjectInfo>();
            }
            var result = new ObjectInfo[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = _store.GetListItem(i);
            }
            return result;
        }

        public List<ObjectInfo> ToList()
        {
            if (_externalList != null)
            {
                return new List<ObjectInfo>(_externalList);
            }
            int count = _store!.ListCount;
            var result = new List<ObjectInfo>(count);
            for (int i = 0; i < count; i++)
            {
                result.Add(_store.GetListItem(i));
            }
            return result;
        }

        public Enumerator GetEnumerator() => new Enumerator(this);

        IEnumerator<ObjectInfo> IEnumerable<ObjectInfo>.GetEnumerator() => new Enumerator(this);

        IEnumerator IEnumerable.GetEnumerator() => new Enumerator(this);

        public struct Enumerator : IEnumerator<ObjectInfo>
        {
            private readonly CompactObjectInfoList _list;
            private int _index;
            private ObjectInfo? _current;

            internal Enumerator(CompactObjectInfoList list)
            {
                _list = list;
                _index = 0;
                _current = null;
            }

            public ObjectInfo Current => _current!;

            object? IEnumerator.Current => _current;

            public bool MoveNext()
            {
                if (_index < _list.Count)
                {
                    _current = _list[_index++];
                    return true;
                }
                _current = null;
                return false;
            }

            public void Reset()
            {
                _index = 0;
                _current = null;
            }

            public void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// Dictionary facade mapping <c>m_PathID</c> to <see cref="ObjectInfo"/> backed by a compact
    /// open-addressed <c>int[]</c> hash table sharing <see cref="CompactObjectInfo"/> storage with
    /// <see cref="CompactObjectInfoList"/>, maintaining full source compatibility with
    /// <see cref="Dictionary{TKey, TValue}"/> callers.
    /// </summary>
    public sealed class CompactObjectInfoDictionary : IDictionary<long, ObjectInfo>, IReadOnlyDictionary<long, ObjectInfo>
    {
        private readonly CompactObjectInfoStore? _store;
        private readonly Dictionary<long, ObjectInfo>? _externalDictionary;

        public CompactObjectInfoDictionary()
        {
            _externalDictionary = new Dictionary<long, ObjectInfo>();
        }

        public CompactObjectInfoDictionary(int capacity)
        {
            _externalDictionary = new Dictionary<long, ObjectInfo>(capacity);
        }

        internal CompactObjectInfoDictionary(CompactObjectInfoStore store)
        {
            _store = store;
        }

        private CompactObjectInfoDictionary(Dictionary<long, ObjectInfo> externalDictionary)
        {
            _externalDictionary = externalDictionary;
        }

        [return: NotNullIfNotNull(nameof(dictionary))]
        public static implicit operator CompactObjectInfoDictionary?(Dictionary<long, ObjectInfo>? dictionary) =>
            dictionary is null ? null : new CompactObjectInfoDictionary(dictionary);

        [return: NotNullIfNotNull(nameof(dictionary))]
        public static implicit operator Dictionary<long, ObjectInfo>?(CompactObjectInfoDictionary? dictionary) =>
            dictionary is null ? null : (dictionary._externalDictionary ?? dictionary._store!.DictToDictionary());

        public int Count => _externalDictionary != null ? _externalDictionary.Count : _store!.DictCount;

        public bool IsReadOnly => false;

        public ObjectInfo this[long key]
        {
            get
            {
                if (TryGetValue(key, out var value))
                {
                    return value;
                }
                throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");
            }
            set
            {
                if (_externalDictionary != null)
                {
                    _externalDictionary[key] = value;
                    return;
                }
                _store!.DictSet(key, value);
            }
        }

        public ICollection<long> Keys => _externalDictionary != null ? _externalDictionary.Keys : new KeyCollection(this);

        public ICollection<ObjectInfo> Values => _externalDictionary != null ? _externalDictionary.Values : new ValueCollection(this);

        IEnumerable<long> IReadOnlyDictionary<long, ObjectInfo>.Keys => Keys;

        IEnumerable<ObjectInfo> IReadOnlyDictionary<long, ObjectInfo>.Values => Values;

        public bool ContainsKey(long key) =>
            _externalDictionary != null ? _externalDictionary.ContainsKey(key) : _store!.DictContainsKey(key);

        public bool TryGetValue(long key, [MaybeNullWhen(false)] out ObjectInfo value) =>
            _externalDictionary != null ? _externalDictionary.TryGetValue(key, out value) : _store!.DictTryGetValue(key, out value);

        public ObjectInfo? GetValueOrDefault(long key) =>
            TryGetValue(key, out var value) ? value : null;

        public ObjectInfo GetValueOrDefault(long key, ObjectInfo defaultValue) =>
            TryGetValue(key, out var value) ? value : defaultValue;

        internal bool TryGetMetadata(long key, out long byteStart, out uint byteSize, out int classId, out int typeId)
        {
            if (_externalDictionary != null)
            {
                if (_externalDictionary.TryGetValue(key, out var info) && info != null)
                {
                    byteStart = info.byteStart;
                    byteSize = info.byteSize;
                    classId = info.classID;
                    typeId = info.typeID;
                    return true;
                }

                byteStart = 0;
                byteSize = 0;
                classId = 0;
                typeId = 0;
                return false;
            }

            return _store!.DictTryGetMetadata(key, out byteStart, out byteSize, out classId, out typeId);
        }

        internal bool TryGetClassId(long key, out int classId)
        {
            if (_externalDictionary != null)
            {
                if (_externalDictionary.TryGetValue(key, out var info) && info != null)
                {
                    classId = info.classID;
                    return true;
                }

                classId = 0;
                return false;
            }

            return _store!.DictTryGetClassId(key, out classId);
        }

        public void Add(long key, ObjectInfo value)
        {
            if (_externalDictionary != null)
            {
                _externalDictionary.Add(key, value);
                return;
            }
            _store!.DictAdd(key, value);
        }

        public bool TryAdd(long key, ObjectInfo value)
        {
            if (_externalDictionary != null)
            {
                return _externalDictionary.TryAdd(key, value);
            }
            return _store!.DictTryAdd(key, value);
        }

        public bool Remove(long key) =>
            _externalDictionary != null ? _externalDictionary.Remove(key) : _store!.DictRemove(key);

        public bool Remove(long key, [MaybeNullWhen(false)] out ObjectInfo value) =>
            _externalDictionary != null ? _externalDictionary.Remove(key, out value) : _store!.DictRemove(key, out value);

        public void Clear()
        {
            if (_externalDictionary != null)
            {
                _externalDictionary.Clear();
                return;
            }
            _store!.DictClear();
        }

        public void TrimExcess()
        {
            if (_externalDictionary != null)
            {
                _externalDictionary.TrimExcess();
                return;
            }
            _store!.DictTrimExcess();
        }

        public void Add(KeyValuePair<long, ObjectInfo> item) => Add(item.Key, item.Value);

        public bool Contains(KeyValuePair<long, ObjectInfo> item) =>
            TryGetValue(item.Key, out var existing) && EqualityComparer<ObjectInfo>.Default.Equals(existing, item.Value);

        public bool Remove(KeyValuePair<long, ObjectInfo> item) =>
            Contains(item) && Remove(item.Key);

        public void CopyTo(KeyValuePair<long, ObjectInfo>[] array, int arrayIndex)
        {
            ArgumentNullException.ThrowIfNull(array);
            ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
            if (array.Length - arrayIndex < Count)
            {
                throw new ArgumentException("Destination array is not long enough to copy all the items in the collection.");
            }
            if (_externalDictionary != null)
            {
                ((ICollection<KeyValuePair<long, ObjectInfo>>)_externalDictionary).CopyTo(array, arrayIndex);
                return;
            }
            int i = arrayIndex;
            foreach (var kvp in this)
            {
                array[i++] = kvp;
            }
        }

        public IEnumerator<KeyValuePair<long, ObjectInfo>> GetEnumerator() =>
            _externalDictionary != null ? _externalDictionary.GetEnumerator() : _store!.DictGetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class KeyCollection : ICollection<long>, IReadOnlyCollection<long>
        {
            private readonly CompactObjectInfoDictionary _dictionary;

            public KeyCollection(CompactObjectInfoDictionary dictionary) => _dictionary = dictionary;

            public int Count => _dictionary.Count;
            public bool IsReadOnly => true;

            public bool Contains(long item) => _dictionary.ContainsKey(item);

            public void CopyTo(long[] array, int arrayIndex)
            {
                ArgumentNullException.ThrowIfNull(array);
                ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
                if (array.Length - arrayIndex < Count)
                {
                    throw new ArgumentException("Destination array is not long enough to copy all the items in the collection.");
                }
                int i = arrayIndex;
                foreach (var key in this)
                {
                    array[i++] = key;
                }
            }

            public IEnumerator<long> GetEnumerator() => _dictionary._store!.DictGetKeysEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            public void Add(long item) => throw new NotSupportedException();
            public void Clear() => throw new NotSupportedException();
            public bool Remove(long item) => throw new NotSupportedException();
        }

        private sealed class ValueCollection : ICollection<ObjectInfo>, IReadOnlyCollection<ObjectInfo>
        {
            private readonly CompactObjectInfoDictionary _dictionary;

            public ValueCollection(CompactObjectInfoDictionary dictionary) => _dictionary = dictionary;

            public int Count => _dictionary.Count;
            public bool IsReadOnly => true;

            public bool Contains(ObjectInfo item)
            {
                foreach (var val in this)
                {
                    if (EqualityComparer<ObjectInfo>.Default.Equals(val, item))
                    {
                        return true;
                    }
                }
                return false;
            }

            public void CopyTo(ObjectInfo[] array, int arrayIndex)
            {
                ArgumentNullException.ThrowIfNull(array);
                ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
                if (array.Length - arrayIndex < Count)
                {
                    throw new ArgumentException("Destination array is not long enough to copy all the items in the collection.");
                }
                int i = arrayIndex;
                foreach (var val in this)
                {
                    array[i++] = val;
                }
            }

            public IEnumerator<ObjectInfo> GetEnumerator() => _dictionary._store!.DictGetValuesEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            public void Add(ObjectInfo item) => throw new NotSupportedException();
            public void Clear() => throw new NotSupportedException();
            public bool Remove(ObjectInfo item) => throw new NotSupportedException();
        }
    }
}
