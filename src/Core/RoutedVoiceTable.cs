using System;

namespace Revale.Acoustics
{
    /// <summary>
    /// Fixed-capacity table of voices routed through the ambient submix, keyed by native pointer.
    /// SE recycles SourceVoices (pointer stays, output reset to master), so a pointer hit is reported
    /// to the caller, which must re-send the output route. Stale (dead or idle) entries are pruned
    /// during every scan so recycled voices never saturate the table. Not thread-safe: caller locks.
    /// </summary>
    public sealed class RoutedVoiceTable<T> where T : class
    {
        struct Entry
        {
            public T Voice;
            public IntPtr Ptr;
            public bool Occupied;
        }

        readonly Entry[] _entries;
        readonly Func<T, bool> _isStale;
        readonly Action<int> _onPruned;
        int _count;

        public RoutedVoiceTable(int capacity, Func<T, bool> isStale)
            : this(capacity, isStale, null)
        {
        }

        public RoutedVoiceTable(int capacity, Func<T, bool> isStale, Action<int> onPruned)
        {
            _entries = new Entry[capacity];
            _isStale = isStale;
            _onPruned = onPruned;
        }

        public int Count { get { return _count; } }
        public int Capacity { get { return _entries.Length; } }

        public int FindSlot(IntPtr ptr)
        {
            for (int i = 0; i < _entries.Length; i++)
            {
                if (_entries[i].Occupied && _entries[i].Ptr == ptr)
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// Finds or claims a slot for <paramref name="ptr"/>. Returns slot index, or -1 when the table is
        /// full of live entries. <paramref name="existing"/> is true on a pointer hit (recycled voice).
        /// The entry being acquired is never pruned as stale (a fresh voice has no buffers queued yet).
        /// </summary>
        public int Acquire(IntPtr ptr, T voice, out bool existing)
        {
            existing = false;
            int hit = -1;
            int firstEmpty = -1;
            for (int i = 0; i < _entries.Length; i++)
            {
                if (!_entries[i].Occupied)
                {
                    if (firstEmpty < 0) firstEmpty = i;
                    continue;
                }
                if (_entries[i].Ptr == ptr)
                {
                    hit = i;
                    continue;
                }
                if (_isStale(_entries[i].Voice))
                {
                    _entries[i] = default(Entry);
                    _count--;
                    if (_onPruned != null) _onPruned(i);
                    if (firstEmpty < 0) firstEmpty = i;
                }
            }

            if (hit >= 0)
            {
                existing = true;
                _entries[hit].Voice = voice;
                return hit;
            }
            if (firstEmpty < 0) return -1;

            _entries[firstEmpty].Voice = voice;
            _entries[firstEmpty].Ptr = ptr;
            _entries[firstEmpty].Occupied = true;
            _count++;
            return firstEmpty;
        }

        public void Remove(int slot)
        {
            if (slot < 0 || slot >= _entries.Length || !_entries[slot].Occupied) return;
            _entries[slot] = default(Entry);
            _count--;
        }

        public void Clear()
        {
            for (int i = 0; i < _entries.Length; i++)
                _entries[i] = default(Entry);
            _count = 0;
        }

        /// <summary>Visits and clears every occupied entry.</summary>
        public void Drain(Action<T> visit)
        {
            for (int i = 0; i < _entries.Length; i++)
            {
                if (!_entries[i].Occupied) continue;
                T v = _entries[i].Voice;
                _entries[i] = default(Entry);
                if (visit != null && v != null) visit(v);
            }
            _count = 0;
        }
    }
}
