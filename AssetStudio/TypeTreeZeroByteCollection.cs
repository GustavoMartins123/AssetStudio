using System;
using System.Collections;
using System.Collections.Generic;

namespace AssetStudio
{
    /// <summary>
    /// Represents repeated zero-byte TypeTree values with a count and a shared read-only element.
    /// </summary>
    public sealed class TypeTreeZeroByteCollection : IReadOnlyList<object>, IList
    {
        internal TypeTreeZeroByteCollection(int count, object element)
        {
            Count = count;
            Element = element;
        }

        public int Count { get; }
        public object Element { get; }

        public object this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count)
                    throw new ArgumentOutOfRangeException(nameof(index));
                return Element;
            }
        }

        public IEnumerator<object> GetEnumerator()
        {
            for (int i = 0; i < Count; i++)
                yield return Element;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        bool IList.IsFixedSize => true;
        bool IList.IsReadOnly => true;
        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => this;

        object? IList.this[int index]
        {
            get => this[index];
            set => throw new NotSupportedException();
        }

        int IList.Add(object? value) => throw new NotSupportedException();
        void IList.Clear() => throw new NotSupportedException();
        bool IList.Contains(object? value) => Equals(Element, value);
        int IList.IndexOf(object? value) => Equals(Element, value) ? 0 : -1;
        void IList.Insert(int index, object? value) => throw new NotSupportedException();
        void IList.Remove(object? value) => throw new NotSupportedException();
        void IList.RemoveAt(int index) => throw new NotSupportedException();

        void ICollection.CopyTo(Array array, int index)
        {
            ArgumentNullException.ThrowIfNull(array);
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            if (array.Rank != 1 || array.GetLowerBound(0) != 0)
                throw new ArgumentException("The destination must be a zero-based, one-dimensional array.", nameof(array));
            if (Count > array.Length - index)
                throw new ArgumentException("The destination does not have enough space.", nameof(array));

            for (int i = 0; i < Count; i++)
                array.SetValue(Element, index + i);
        }
    }
}
