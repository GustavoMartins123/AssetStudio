using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace AssetStudio
{
    public enum TypeTreeValueKind : byte
    {
        Null = 0,
        Bool = 1,
        SByte = 2,
        Byte = 3,
        Char = 4,
        Int16 = 5,
        UInt16 = 6,
        Int32 = 7,
        UInt32 = 8,
        Int64 = 9,
        UInt64 = 10,
        Single = 11,
        Double = 12,
        String = 13,
        ByteArray = 14,
        Object = 15,
        List = 16,
        PairList = 17,
        TypedArray = 18,
        ZeroByteCollection = 19,
        RawObject = 20
    }

    [Union]
    public readonly struct TypeTreeValue : IUnion, IEquatable<TypeTreeValue>
    {
        private readonly TypeTreeValueKind _kind;
        private readonly ulong _bits;
        private readonly object? _ref;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private TypeTreeValue(TypeTreeValueKind kind, ulong bits, object? reference)
        {
            _kind = kind;
            _bits = bits;
            _ref = reference;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(bool value) : this(TypeTreeValueKind.Bool, value ? 1UL : 0UL, null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(sbyte value) : this(TypeTreeValueKind.SByte, unchecked((byte)value), null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(byte value) : this(TypeTreeValueKind.Byte, value, null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(char value) : this(TypeTreeValueKind.Char, value, null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(short value) : this(TypeTreeValueKind.Int16, unchecked((ushort)value), null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(ushort value) : this(TypeTreeValueKind.UInt16, value, null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(int value) : this(TypeTreeValueKind.Int32, unchecked((uint)value), null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(uint value) : this(TypeTreeValueKind.UInt32, value, null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(long value) : this(TypeTreeValueKind.Int64, unchecked((ulong)value), null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(ulong value) : this(TypeTreeValueKind.UInt64, value, null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(float value) : this(TypeTreeValueKind.Single, BitConverter.SingleToUInt32Bits(value), null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(double value) : this(TypeTreeValueKind.Double, BitConverter.DoubleToUInt64Bits(value), null) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(string value) : this(value is null ? TypeTreeValueKind.Null : TypeTreeValueKind.String, 0UL, value) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(byte[] value) : this(value is null ? TypeTreeValueKind.Null : TypeTreeValueKind.ByteArray, 0UL, value) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(TypeTreeObject value) : this(value is null ? TypeTreeValueKind.Null : TypeTreeValueKind.Object, 0UL, value) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(List<TypeTreeValue> value) : this(value is null ? TypeTreeValueKind.Null : TypeTreeValueKind.List, 0UL, value) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(List<KeyValuePair<TypeTreeValue, TypeTreeValue>> value) : this(value is null ? TypeTreeValueKind.Null : TypeTreeValueKind.PairList, 0UL, value) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(IList value) : this(value is null ? TypeTreeValueKind.Null : TypeTreeValueKind.TypedArray, 0UL, value) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TypeTreeValue(TypeTreeZeroByteCollection value) : this(value is null ? TypeTreeValueKind.Null : TypeTreeValueKind.ZeroByteCollection, 0UL, value) { }

        public static TypeTreeValue Null => default;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TypeTreeValue FromRawObject(object? value) =>
            value is null ? default : new TypeTreeValue(TypeTreeValueKind.RawObject, 0UL, value);

        public static TypeTreeValue FromObject(object? value) => value switch
        {
            null => default,
            TypeTreeValue tv => tv,
            bool b => new TypeTreeValue(b),
            sbyte sb => new TypeTreeValue(sb),
            byte u8 => new TypeTreeValue(u8),
            char c => new TypeTreeValue(c),
            short s16 => new TypeTreeValue(s16),
            ushort u16 => new TypeTreeValue(u16),
            int s32 => new TypeTreeValue(s32),
            uint u32 => new TypeTreeValue(u32),
            long s64 => new TypeTreeValue(s64),
            ulong u64 => new TypeTreeValue(u64),
            float f => new TypeTreeValue(f),
            double d => new TypeTreeValue(d),
            string s => new TypeTreeValue(s),
            byte[] bytes => new TypeTreeValue(bytes),
            TypeTreeObject obj => new TypeTreeValue(obj),
            List<TypeTreeValue> list => new TypeTreeValue(list),
            List<KeyValuePair<TypeTreeValue, TypeTreeValue>> pairs => new TypeTreeValue(pairs),
            TypeTreeZeroByteCollection zero => new TypeTreeValue(zero),
            IList typedArray => new TypeTreeValue(typedArray),
            _ => new TypeTreeValue(TypeTreeValueKind.RawObject, 0UL, value)
        };

        public TypeTreeValueKind Kind
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _kind;
        }

        public bool HasValue
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _kind != TypeTreeValueKind.Null;
        }

        public object? Value => _kind switch
        {
            TypeTreeValueKind.Null => null,
            TypeTreeValueKind.Bool => _bits != 0UL,
            TypeTreeValueKind.SByte => unchecked((sbyte)_bits),
            TypeTreeValueKind.Byte => unchecked((byte)_bits),
            TypeTreeValueKind.Char => unchecked((char)_bits),
            TypeTreeValueKind.Int16 => unchecked((short)_bits),
            TypeTreeValueKind.UInt16 => unchecked((ushort)_bits),
            TypeTreeValueKind.Int32 => unchecked((int)_bits),
            TypeTreeValueKind.UInt32 => unchecked((uint)_bits),
            TypeTreeValueKind.Int64 => unchecked((long)_bits),
            TypeTreeValueKind.UInt64 => _bits,
            TypeTreeValueKind.Single => BitConverter.UInt32BitsToSingle(unchecked((uint)_bits)),
            TypeTreeValueKind.Double => BitConverter.UInt64BitsToDouble(_bits),
            _ => _ref
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out bool value)
        {
            if (_kind == TypeTreeValueKind.Bool)
            {
                value = _bits != 0UL;
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out sbyte value)
        {
            if (_kind == TypeTreeValueKind.SByte)
            {
                value = unchecked((sbyte)_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out byte value)
        {
            if (_kind == TypeTreeValueKind.Byte)
            {
                value = unchecked((byte)_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out char value)
        {
            if (_kind == TypeTreeValueKind.Char)
            {
                value = unchecked((char)_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out short value)
        {
            if (_kind == TypeTreeValueKind.Int16)
            {
                value = unchecked((short)_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out ushort value)
        {
            if (_kind == TypeTreeValueKind.UInt16)
            {
                value = unchecked((ushort)_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out int value)
        {
            if (_kind == TypeTreeValueKind.Int32)
            {
                value = unchecked((int)_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out uint value)
        {
            if (_kind == TypeTreeValueKind.UInt32)
            {
                value = unchecked((uint)_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out long value)
        {
            if (_kind == TypeTreeValueKind.Int64)
            {
                value = unchecked((long)_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out ulong value)
        {
            if (_kind == TypeTreeValueKind.UInt64)
            {
                value = _bits;
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out float value)
        {
            if (_kind == TypeTreeValueKind.Single)
            {
                value = BitConverter.UInt32BitsToSingle(unchecked((uint)_bits));
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(out double value)
        {
            if (_kind == TypeTreeValueKind.Double)
            {
                value = BitConverter.UInt64BitsToDouble(_bits);
                return true;
            }
            value = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue([NotNullWhen(true)] out string? value)
        {
            if (_kind == TypeTreeValueKind.String)
            {
                value = (string)_ref!;
                return true;
            }
            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue([NotNullWhen(true)] out byte[]? value)
        {
            if (_kind == TypeTreeValueKind.ByteArray)
            {
                value = (byte[])_ref!;
                return true;
            }
            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue([NotNullWhen(true)] out TypeTreeObject? value)
        {
            if (_kind == TypeTreeValueKind.Object)
            {
                value = (TypeTreeObject)_ref!;
                return true;
            }
            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue([NotNullWhen(true)] out List<TypeTreeValue>? value)
        {
            if (_kind == TypeTreeValueKind.List)
            {
                value = (List<TypeTreeValue>)_ref!;
                return true;
            }
            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue([NotNullWhen(true)] out List<KeyValuePair<TypeTreeValue, TypeTreeValue>>? value)
        {
            if (_kind == TypeTreeValueKind.PairList)
            {
                value = (List<KeyValuePair<TypeTreeValue, TypeTreeValue>>)_ref!;
                return true;
            }
            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue([NotNullWhen(true)] out IList? value)
        {
            if (_kind == TypeTreeValueKind.TypedArray)
            {
                value = (IList)_ref!;
                return true;
            }
            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue([NotNullWhen(true)] out TypeTreeZeroByteCollection? value)
        {
            if (_kind == TypeTreeValueKind.ZeroByteCollection)
            {
                value = (TypeTreeZeroByteCollection)_ref!;
                return true;
            }
            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetRawObject([NotNullWhen(true)] out object? value)
        {
            if (_kind == TypeTreeValueKind.RawObject)
            {
                value = _ref!;
                return true;
            }
            value = null;
            return false;
        }

        public object? ToBoxedObject()
        {
            switch (_kind)
            {
                case TypeTreeValueKind.Null:
                    return null;
                case TypeTreeValueKind.Bool:
                    return _bits != 0UL;
                case TypeTreeValueKind.SByte:
                    return unchecked((sbyte)_bits);
                case TypeTreeValueKind.Byte:
                    return unchecked((byte)_bits);
                case TypeTreeValueKind.Char:
                    return unchecked((char)_bits);
                case TypeTreeValueKind.Int16:
                    return unchecked((short)_bits);
                case TypeTreeValueKind.UInt16:
                    return unchecked((ushort)_bits);
                case TypeTreeValueKind.Int32:
                    return unchecked((int)_bits);
                case TypeTreeValueKind.UInt32:
                    return unchecked((uint)_bits);
                case TypeTreeValueKind.Int64:
                    return unchecked((long)_bits);
                case TypeTreeValueKind.UInt64:
                    return _bits;
                case TypeTreeValueKind.Single:
                    return BitConverter.UInt32BitsToSingle(unchecked((uint)_bits));
                case TypeTreeValueKind.Double:
                    return BitConverter.UInt64BitsToDouble(_bits);
                case TypeTreeValueKind.String:
                case TypeTreeValueKind.ByteArray:
                case TypeTreeValueKind.TypedArray:
                case TypeTreeValueKind.ZeroByteCollection:
                case TypeTreeValueKind.RawObject:
                    return _ref;
                case TypeTreeValueKind.Object:
                    return ((TypeTreeObject)_ref!).ToOrderedDictionary();
                case TypeTreeValueKind.List:
                    {
                        var source = (List<TypeTreeValue>)_ref!;
                        List<object> result = [with(capacity: source.Count)];
                        for (int i = 0; i < source.Count; i++)
                        {
                            result.Add(source[i].ToBoxedObject()!);
                        }
                        return result;
                    }
                case TypeTreeValueKind.PairList:
                    {
                        var source = (List<KeyValuePair<TypeTreeValue, TypeTreeValue>>)_ref!;
                        List<KeyValuePair<object, object>> result = [with(capacity: source.Count)];
                        for (int i = 0; i < source.Count; i++)
                        {
                            var pair = source[i];
                            result.Add(new KeyValuePair<object, object>(
                                pair.Key.ToBoxedObject()!,
                                pair.Value.ToBoxedObject()!));
                        }
                        return result;
                    }
                default:
                    return _ref;
            }
        }

        public bool Equals(TypeTreeValue other)
        {
            if (_kind != other._kind)
            {
                return false;
            }

            return _kind switch
            {
                TypeTreeValueKind.Null => true,
                TypeTreeValueKind.Single => BitConverter.UInt32BitsToSingle(unchecked((uint)_bits))
                    .Equals(BitConverter.UInt32BitsToSingle(unchecked((uint)other._bits))),
                TypeTreeValueKind.Double => BitConverter.UInt64BitsToDouble(_bits)
                    .Equals(BitConverter.UInt64BitsToDouble(other._bits)),
                TypeTreeValueKind.Bool
                or TypeTreeValueKind.SByte
                or TypeTreeValueKind.Byte
                or TypeTreeValueKind.Char
                or TypeTreeValueKind.Int16
                or TypeTreeValueKind.UInt16
                or TypeTreeValueKind.Int32
                or TypeTreeValueKind.UInt32
                or TypeTreeValueKind.Int64
                or TypeTreeValueKind.UInt64 => _bits == other._bits,
                _ => Equals(_ref, other._ref)
            };
        }

        public override bool Equals(object? obj) => obj is TypeTreeValue other && Equals(other);

        public override int GetHashCode() => _kind switch
        {
            TypeTreeValueKind.Null => 0,
            TypeTreeValueKind.Single => HashCode.Combine(_kind, BitConverter.UInt32BitsToSingle(unchecked((uint)_bits))),
            TypeTreeValueKind.Double => HashCode.Combine(_kind, BitConverter.UInt64BitsToDouble(_bits)),
            TypeTreeValueKind.Bool
            or TypeTreeValueKind.SByte
            or TypeTreeValueKind.Byte
            or TypeTreeValueKind.Char
            or TypeTreeValueKind.Int16
            or TypeTreeValueKind.UInt16
            or TypeTreeValueKind.Int32
            or TypeTreeValueKind.UInt32
            or TypeTreeValueKind.Int64
            or TypeTreeValueKind.UInt64 => HashCode.Combine(_kind, _bits),
            _ => HashCode.Combine(_kind, _ref)
        };

        public static bool operator ==(TypeTreeValue left, TypeTreeValue right) => left.Equals(right);

        public static bool operator !=(TypeTreeValue left, TypeTreeValue right) => !left.Equals(right);

        public override string ToString() => _kind switch
        {
            TypeTreeValueKind.Null => "null",
            TypeTreeValueKind.Bool => _bits != 0UL ? "True" : "False",
            TypeTreeValueKind.SByte => unchecked((sbyte)_bits).ToString(CultureInfo.InvariantCulture),
            TypeTreeValueKind.Byte => unchecked((byte)_bits).ToString(CultureInfo.InvariantCulture),
            TypeTreeValueKind.Char => unchecked((char)_bits).ToString(),
            TypeTreeValueKind.Int16 => unchecked((short)_bits).ToString(CultureInfo.InvariantCulture),
            TypeTreeValueKind.UInt16 => unchecked((ushort)_bits).ToString(CultureInfo.InvariantCulture),
            TypeTreeValueKind.Int32 => unchecked((int)_bits).ToString(CultureInfo.InvariantCulture),
            TypeTreeValueKind.UInt32 => unchecked((uint)_bits).ToString(CultureInfo.InvariantCulture),
            TypeTreeValueKind.Int64 => unchecked((long)_bits).ToString(CultureInfo.InvariantCulture),
            TypeTreeValueKind.UInt64 => _bits.ToString(CultureInfo.InvariantCulture),
            TypeTreeValueKind.Single => BitConverter.UInt32BitsToSingle(unchecked((uint)_bits)).ToString("G9", CultureInfo.InvariantCulture),
            TypeTreeValueKind.Double => BitConverter.UInt64BitsToDouble(_bits).ToString("G17", CultureInfo.InvariantCulture),
            TypeTreeValueKind.String => (string)_ref!,
            _ => _ref?.ToString() ?? string.Empty
        };
    }

    public sealed class TypeTreeObject : IReadOnlyList<KeyValuePair<string, TypeTreeValue>>
    {
        private const int IndexThreshold = 12;

        private readonly List<KeyValuePair<string, TypeTreeValue>> _entries;
        private Dictionary<string, int>? _index;
        private bool _isReadOnly;

        public TypeTreeObject()
        {
            _entries = [];
        }

        public TypeTreeObject(int capacity)
        {
            _entries = capacity > 0 ? [with(capacity: capacity)] : [];
        }

        public bool IsReadOnly => _isReadOnly;

        public int Count => _entries.Count;

        public KeyValuePair<string, TypeTreeValue> this[int index] => _entries[index];

        public TypeTreeValue this[string key]
        {
            get => TryGetValue(key, out var value) ? value : default;
            set => Set(key, value);
        }

        public bool ContainsKey(string key) => TryFindIndex(key) >= 0;

        public bool TryGetValue(string key, out TypeTreeValue value)
        {
            int idx = TryFindIndex(key);
            if (idx >= 0)
            {
                value = _entries[idx].Value;
                return true;
            }

            value = default;
            return false;
        }

        public void Set(string key, TypeTreeValue value)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (_isReadOnly)
            {
                throw new NotSupportedException("Cannot modify a read-only TypeTreeObject.");
            }

            if (_index != null)
            {
                if (_index.TryGetValue(key, out int existingIndex))
                {
                    _entries[existingIndex] = new KeyValuePair<string, TypeTreeValue>(key, value);
                    return;
                }

                _index.Add(key, _entries.Count);
                _entries.Add(new KeyValuePair<string, TypeTreeValue>(key, value));
                return;
            }

            int count = _entries.Count;
            if (count < IndexThreshold)
            {
                for (int i = 0; i < count; i++)
                {
                    if (string.Equals(_entries[i].Key, key, StringComparison.Ordinal))
                    {
                        _entries[i] = new KeyValuePair<string, TypeTreeValue>(key, value);
                        return;
                    }
                }

                _entries.Add(new KeyValuePair<string, TypeTreeValue>(key, value));
                return;
            }

            EnsureIndex();
            if (_index!.TryGetValue(key, out int idx))
            {
                _entries[idx] = new KeyValuePair<string, TypeTreeValue>(key, value);
            }
            else
            {
                _index.Add(key, _entries.Count);
                _entries.Add(new KeyValuePair<string, TypeTreeValue>(key, value));
            }
        }

        public void Add(KeyValuePair<string, TypeTreeValue> entry) => Set(entry.Key, entry.Value);

        public void Add(string key, TypeTreeValue value) => Set(key, value);

        internal TypeTreeObject Freeze()
        {
            if (_isReadOnly)
            {
                return this;
            }
            _isReadOnly = true;
            for (int i = 0; i < _entries.Count; i++)
            {
                FreezeNestedValue(_entries[i].Value);
            }
            return this;
        }

        private static void FreezeNestedValue(TypeTreeValue value)
        {
            if (value.TryGetValue(out TypeTreeObject? nestedObj))
            {
                nestedObj.Freeze();
            }
            else if (value.TryGetValue(out List<TypeTreeValue>? list))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    FreezeNestedValue(list[i]);
                }
            }
            else if (value.TryGetValue(out List<KeyValuePair<TypeTreeValue, TypeTreeValue>>? pairs))
            {
                for (int i = 0; i < pairs.Count; i++)
                {
                    FreezeNestedValue(pairs[i].Key);
                    FreezeNestedValue(pairs[i].Value);
                }
            }
        }

        public List<KeyValuePair<string, TypeTreeValue>>.Enumerator GetEnumerator() => _entries.GetEnumerator();

        IEnumerator<KeyValuePair<string, TypeTreeValue>> IEnumerable<KeyValuePair<string, TypeTreeValue>>.GetEnumerator() => _entries.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => _entries.GetEnumerator();

        public OrderedDictionary ToOrderedDictionary()
        {
            var dict = new OrderedDictionary(_entries.Count);
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                dict[entry.Key] = entry.Value.ToBoxedObject();
            }

            return dict;
        }

        private int TryFindIndex(string key)
        {
            if (key == null)
            {
                return -1;
            }

            if (_index != null)
            {
                return _index.TryGetValue(key, out int idx) ? idx : -1;
            }

            int count = _entries.Count;
            if (count <= IndexThreshold)
            {
                for (int i = 0; i < count; i++)
                {
                    if (string.Equals(_entries[i].Key, key, StringComparison.Ordinal))
                    {
                        return i;
                    }
                }

                return -1;
            }

            EnsureIndex();
            return _index!.TryGetValue(key, out int found) ? found : -1;
        }

        private void EnsureIndex()
        {
            if (_index != null)
            {
                return;
            }

            var index = new Dictionary<string, int>(_entries.Count, StringComparer.Ordinal);
            for (int i = 0; i < _entries.Count; i++)
            {
                index[_entries[i].Key] = i;
            }

            _index = index;
        }
    }
}
