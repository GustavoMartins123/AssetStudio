using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace AssetStudio.Models;

public class BulkObservableCollection<T> : ObservableCollection<T>
{
    private static readonly PropertyChangedEventArgs CountChangedArgs = new("Count");
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs = new(NotifyCollectionChangedAction.Reset);

    private int _updateDepth;

    public BulkObservableCollection()
    {
    }

    public BulkObservableCollection(IEnumerable<T> collection)
        : base(collection)
    {
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (_updateDepth == 0)
        {
            base.OnCollectionChanged(e);
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (_updateDepth == 0)
        {
            base.OnPropertyChanged(e);
        }
    }

    public void BeginUpdate()
    {
        _updateDepth++;
    }

    public void EndUpdate()
    {
        if (_updateDepth == 0)
        {
            return;
        }

        _updateDepth--;
        if (_updateDepth == 0)
        {
            OnPropertyChanged(CountChangedArgs);
            OnPropertyChanged(IndexerChangedArgs);
            OnCollectionChanged(ResetChangedArgs);
        }
    }

    public void AddRange(IEnumerable<T> list)
    {
        if (list == null)
        {
            throw new ArgumentNullException(nameof(list));
        }

        BeginUpdate();
        try
        {
            foreach (var item in list)
            {
                Add(item);
            }
        }
        finally
        {
            EndUpdate();
        }
    }

    /// <summary>
    /// Appends <paramref name="items"/> to the end of the collection using a single targeted
    /// <see cref="NotifyCollectionChangedAction.Add"/> notification so virtualizing panels
    /// preserve existing containers, focus, and scroll position.
    /// </summary>
    public void AppendRange(IReadOnlyList<T> items)
    {
        InsertRange(Count, items);
    }

    /// <summary>
    /// Inserts <paramref name="items"/> at <paramref name="index"/> using a single targeted
    /// <see cref="NotifyCollectionChangedAction.Add"/> notification so virtualizing panels
    /// shift unaffected containers instead of tearing down and re-realizing the viewport.
    /// </summary>
    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if ((uint)index > (uint)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        if (items.Count == 0)
        {
            return;
        }

        CheckReentrancy();

        T[]? snapshot = null;
        if (_updateDepth == 0)
        {
            snapshot = new T[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                snapshot[i] = items[i];
            }
        }

        if (Items is List<T> backingList)
        {
            backingList.EnsureCapacity(backingList.Count + items.Count);
            if (snapshot != null)
            {
                backingList.InsertRange(index, snapshot);
            }
            else if (items is ICollection<T> collection && !ReferenceEquals(backingList, items))
            {
                backingList.InsertRange(index, collection);
            }
            else
            {
                var copy = new T[items.Count];
                for (var i = 0; i < items.Count; i++)
                {
                    copy[i] = items[i];
                }

                backingList.InsertRange(index, copy);
            }
        }
        else
        {
            for (var i = 0; i < items.Count; i++)
            {
                Items.Insert(index + i, items[i]);
            }
        }

        if (_updateDepth == 0)
        {
            OnPropertyChanged(CountChangedArgs);
            OnPropertyChanged(IndexerChangedArgs);
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Add,
                (IList)snapshot!,
                index));
        }
    }

    /// <summary>
    /// Removes <paramref name="count"/> items starting at <paramref name="index"/> using a single targeted
    /// <see cref="NotifyCollectionChangedAction.Remove"/> notification so virtualizing panels
    /// preserve unaffected containers, focus, and scroll position.
    /// </summary>
    public void RemoveRange(int index, int count)
    {
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        if (count < 0 || index + count > Count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (count == 0)
        {
            return;
        }

        CheckReentrancy();

        T[]? removed = null;
        if (_updateDepth == 0)
        {
            removed = new T[count];
            for (var i = 0; i < count; i++)
            {
                removed[i] = Items[index + i];
            }
        }

        if (Items is List<T> backingList)
        {
            backingList.RemoveRange(index, count);
        }
        else
        {
            for (var i = count - 1; i >= 0; i--)
            {
                Items.RemoveAt(index + i);
            }
        }

        if (_updateDepth == 0)
        {
            OnPropertyChanged(CountChangedArgs);
            OnPropertyChanged(IndexerChangedArgs);
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove,
                (IList)removed!,
                index));
        }
    }

    /// <summary>
    /// Replaces the entire contents with <paramref name="items"/> using a single internal list update
    /// and a single <see cref="NotifyCollectionChangedAction.Reset"/> without intermediate list copies.
    /// </summary>
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (Count == 0 && items.Count == 0)
        {
            return;
        }

        CheckReentrancy();

        BeginUpdate();
        try
        {
            if (Items is List<T> backingList)
            {
                if (!ReferenceEquals(backingList, items))
                {
                    backingList.Clear();
                    if (items.Count > 0)
                    {
                        backingList.EnsureCapacity(items.Count);
                        if (items is IEnumerable<T> enumerable && items is ICollection<T>)
                        {
                            backingList.AddRange(enumerable);
                        }
                        else
                        {
                            for (var i = 0; i < items.Count; i++)
                            {
                                backingList.Add(items[i]);
                            }
                        }
                    }
                }
            }
            else if (!ReferenceEquals(Items, items))
            {
                Items.Clear();
                for (var i = 0; i < items.Count; i++)
                {
                    Items.Add(items[i]);
                }
            }
        }
        finally
        {
            EndUpdate();
        }
    }
}
