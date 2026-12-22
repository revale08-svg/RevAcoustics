using System;

namespace Revale.Acoustics
{
    /// <summary>
    /// Tear-free cross-thread publication of a large value struct. Writer and readers copy the
    /// struct under a lightweight lock; zero heap allocation in steady state.
    /// </summary>
    public sealed class LockedSnapshot<T> where T : struct
    {
        readonly object _lock = new object();
        T _value;

        public T Read()
        {
            lock (_lock) return _value;
        }

        public void Write(ref T value)
        {
            lock (_lock) _value = value;
        }
    }
}
