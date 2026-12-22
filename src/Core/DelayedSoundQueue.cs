using System;
using VRageMath;

namespace Revale.Acoustics
{
    public enum DelayedSoundKind : byte
    {
        Explosion = 0,
        Gunshot = 1,
        Collision = 2,
        BoneConduction = 3
    }

    public struct PendingAcousticEvent
    {
        public double ReadyTimeSec;
        public Vector3D WorldPos;
        public long EntityId;
        public int CueHash;
        public string CueName;
        public float Volume;
        public float MaxDistance;
        public float CutoffHz;
        public float PitchScale;
        public float BlastRadiusM;
        public float DelaySec;
#if !ACOUSTICS_NO_GAME
        internal Sandbox.Game.Entities.MySoundPair ExplosionCue;
#endif
        public DelayedSoundKind Kind;
        public bool Force2D;
        public bool Active;
    }

    /// <summary>Fixed 64-slot speed-of-sound arrival queue. Zero heap allocation after construction.</summary>
    public sealed class DelayedSoundQueue
    {
        public const int Capacity = 64;
        public const int MaxPlaysPerTick = 6;
        public const float DedupRadiusM = 8.0f;
        public const double DedupWindowSec = 0.08;

        readonly object _lock = new object();
        readonly PendingAcousticEvent[] _slots = new PendingAcousticEvent[Capacity];
        // Protected by _lock, including concurrent drain callers.
        readonly int[] _readyIndices = new int[MaxPlaysPerTick];

        int _activeCount;
        long _enqueuedCount;
        long _playedCount;
        long _coalescedCount;
        long _droppedCount;

        public int ActiveCount { get { lock (_lock) { return _activeCount; } } }
        public long EnqueuedCount { get { lock (_lock) { return _enqueuedCount; } } }
        public long PlayedCount { get { lock (_lock) { return _playedCount; } } }
        public long CoalescedCount { get { lock (_lock) { return _coalescedCount; } } }
        public long DroppedCount { get { lock (_lock) { return _droppedCount; } } }

        static int Priority(DelayedSoundKind k)
        {
            switch (k)
            {
                case DelayedSoundKind.Explosion:
                case DelayedSoundKind.BoneConduction:
                    return 2;
                case DelayedSoundKind.Collision:
                    return 1;
                default:
                    return 0;
            }
        }

        public bool TryEnqueue(PendingAcousticEvent ev, double nowSec)
        {
            if (double.IsNaN(ev.ReadyTimeSec) || double.IsInfinity(ev.ReadyTimeSec)) return false;
            if (!(ev.Volume > 0f)) return false;
            if (!double.IsNaN(nowSec) && ev.ReadyTimeSec < nowSec) ev.ReadyTimeSec = nowSec;
            ev.Active = true;

            lock (_lock)
            {
                int free = -1;
                int victim = -1;
                int victimPri = int.MaxValue;
                float victimVol = float.MaxValue;
                double r2 = (double)DedupRadiusM * DedupRadiusM;

                for (int i = 0; i < Capacity; i++)
                {
                    if (!_slots[i].Active)
                    {
                        if (free < 0) free = i;
                        continue;
                    }

                    if (_slots[i].Kind == ev.Kind && _slots[i].CueHash == ev.CueHash
                        && Math.Abs(_slots[i].ReadyTimeSec - ev.ReadyTimeSec) <= DedupWindowSec)
                    {
                        double dx = _slots[i].WorldPos.X - ev.WorldPos.X;
                        double dy = _slots[i].WorldPos.Y - ev.WorldPos.Y;
                        double dz = _slots[i].WorldPos.Z - ev.WorldPos.Z;
                        if (dx * dx + dy * dy + dz * dz <= r2)
                        {
                            float radius = Math.Max(ev.BlastRadiusM, _slots[i].BlastRadiusM);
                            if (ev.Volume > _slots[i].Volume) _slots[i] = ev;
                            _slots[i].BlastRadiusM = radius;
                            _coalescedCount++;
                            return false;
                        }
                    }

                    int pri = Priority(_slots[i].Kind);
                    if (pri < victimPri || (pri == victimPri && (_slots[i].Volume < victimVol
                        || (_slots[i].Volume == victimVol && _slots[i].ReadyTimeSec < _slots[victim].ReadyTimeSec))))
                    {
                        victim = i;
                        victimPri = pri;
                        victimVol = _slots[i].Volume;
                    }
                }

                if (free >= 0)
                {
                    _slots[free] = ev;
                    _activeCount++;
                    _enqueuedCount++;
                    return true;
                }

                int evPri = Priority(ev.Kind);
                if (victim < 0 || victimPri > evPri || (victimPri == evPri && victimVol > ev.Volume))
                {
                    _droppedCount++;
                    return false;
                }

                _slots[victim] = ev;
                _droppedCount++;
                _enqueuedCount++;
                return true;
            }
        }

        public int DrainReady(double nowSec, PendingAcousticEvent[] outReady, int maxCount)
        {
            if (outReady == null || maxCount <= 0 || outReady.Length == 0) return 0;
            lock (_lock)
            {
                if (_activeCount == 0) return 0;
                int cap = Math.Min(Math.Min(maxCount, MaxPlaysPerTick), outReady.Length);
                int n = 0;
                // Select the earliest six in one slot scan. Equal times retain ascending slot order,
                // matching the old repeated-minimum scan without moving full event structs.
                for (int i = 0; i < Capacity; i++)
                {
                    double time = _slots[i].ReadyTimeSec;
                    if (!_slots[i].Active || !(time <= nowSec) || !(time < double.MaxValue)) continue;
                    int at = n;
                    while (at > 0 && time < _slots[_readyIndices[at - 1]].ReadyTimeSec)
                        at--;
                    if (at >= cap) continue;
                    int last = n < cap ? n : cap - 1;
                    for (int j = last; j > at; j--)
                        _readyIndices[j] = _readyIndices[j - 1];
                    _readyIndices[at] = i;
                    if (n < cap) n++;
                }

                for (int i = 0; i < n; i++)
                {
                    int slot = _readyIndices[i];
                    outReady[i] = _slots[slot];
                    _slots[slot] = default(PendingAcousticEvent);
                }
                _activeCount -= n;
                _playedCount += n;

                return n;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                for (int i = 0; i < Capacity; i++) _slots[i] = new PendingAcousticEvent();
                _activeCount = 0;
            }
        }
    }
}
