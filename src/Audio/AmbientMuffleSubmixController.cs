#if !ACOUSTICS_NO_GAME
using System;
using System.Reflection;
using SharpDX.XAudio2;
using VRage.Audio;

namespace Revale.Acoustics
{
    /// <summary>
    /// Lazy stage-0 filtered SubmixVoice for routing buffered water audio voices through
    /// a single LPF + volume muffle when the listener is inside a sealed room or cockpit.
    /// Entire lifecycle (attach, route, apply, bypass, session clear, device reset, dispose)
    /// is synchronized under _lock; zero per-Apply allocations.
    /// </summary>
    public sealed class AmbientMuffleSubmixController : IDisposable
    {
        const int MaxTrackedVoices = 64;
        const float FreqEpsilon = 0.001f;
        const float GainEpsilon = 0.002f;
        const int MinSubmixRate = 24000;
        const int MaxSubmixRate = 48000;

        static Func<object, XAudio2> _getEngine;
        static Func<object, MasteringVoice> _getMaster;
        static bool _fieldsMissing;
        static volatile bool _fieldsResolved;

        // Only prune genuinely dead/disposed voices; live idle voices (BuffersQueued == 0,
        // e.g. Tidewright WaterAudio channels before Play() or between splashes) still hold
        // active XAudio2 upstream sends into _ambientSubmix and must stay tracked for Drain.
        static bool IsStaleVoice(SourceVoice v)
        {
            return !VoiceAlive(v);
        }

        readonly Action<string> _log;
        readonly object _lock = new object();
        readonly RoutedVoiceTable<SourceVoice> _tracked = new RoutedVoiceTable<SourceVoice>(MaxTrackedVoices, IsStaleVoice);

        XAudio2 _boundEngine;
        IntPtr _boundEnginePtr;
        IntPtr _boundMasterPtr;
        IntPtr _failedEnginePtr;
        SubmixVoice _ambientSubmix;
        VoiceSendDescriptor[] _sendToAmbient;
        VoiceSendDescriptor[] _sendToMaster;
        int _submixSampleRate;
        bool _disposed;
        float _lastGain = 1f;
        float _lastFreq = 1f;
        volatile int _trackedCount;

        public bool IsAttached { get { lock (_lock) return _ambientSubmix != null && !_disposed; } }
        public bool IsMuffling { get { lock (_lock) return _lastGain < 0.99f || _lastFreq < 0.999f; } }
        public int ActiveRoutedCount { get { return _trackedCount; } }
        public int SubmixSampleRate { get { lock (_lock) return _submixSampleRate; } }

        public AmbientMuffleSubmixController(Action<string> log)
        {
            _log = log;
            EnsureFields();
        }

        static void EnsureFields()
        {
            if (_fieldsResolved) return;
            BindingFlags privInst = BindingFlags.Instance | BindingFlags.NonPublic;
            Type t = typeof(MyXAudio2);
            _getEngine = CompiledField.Getter<XAudio2>(t.GetField("m_audioEngine", privInst));
            _getMaster = CompiledField.Getter<MasteringVoice>(t.GetField("m_masterVoice", privInst));
            _fieldsMissing = _getEngine == null || _getMaster == null;
            _fieldsResolved = true;
        }

        static bool DeviceAlive(XAudio2 d)
        {
            try { return d != null && !d.IsDisposed && d.NativePointer != IntPtr.Zero; }
            catch { return false; }
        }

        static bool VoiceAlive(Voice v)
        {
            try { return v != null && !v.IsDisposed && v.NativePointer != IntPtr.Zero; }
            catch { return false; }
        }

        bool BoundEngineAliveLocked()
        {
            return DeviceAlive(_boundEngine) && _boundEngine.NativePointer == _boundEnginePtr;
        }

        bool EnsureAttachedOnLocked(object myXAudio2Instance)
        {
            if (_disposed) return false;

            EnsureFields();
            if (_fieldsMissing) return false;

            MyXAudio2 xa = myXAudio2Instance as MyXAudio2;
            if (xa == null) xa = MyAudio.Static as MyXAudio2;
            if (xa == null) return false;

            XAudio2 engine = _getEngine(xa);
            MasteringVoice master = _getMaster(xa);
            if (!DeviceAlive(engine) || !VoiceAlive(master)) return false;

            IntPtr engPtr = engine.NativePointer;
            IntPtr masterPtr = master.NativePointer;
            if (_ambientSubmix != null)
            {
                if (DeviceAlive(_boundEngine) && ReferenceEquals(_boundEngine, engine)
                    && _boundEnginePtr == engPtr && _boundMasterPtr == masterPtr)
                {
                    return true;
                }
                DetachCleanLocked();
            }

            if (_failedEnginePtr == engPtr) return false;

            SubmixVoice submix = null;
            try
            {
                VoiceDetails masterDetails = master.VoiceDetails;
                int masterCh = masterDetails.InputChannelCount;
                int rawRate = masterDetails.InputSampleRate;
                int submixCh = masterCh == 1 ? 1 : 2;
                int submixRate = rawRate < MinSubmixRate ? MinSubmixRate : (rawRate > MaxSubmixRate ? MaxSubmixRate : rawRate);

                VoiceSendDescriptor[] toMaster = new[] { new VoiceSendDescriptor(master) };
                submix = new SubmixVoice(engine, submixCh, submixRate, SubmixVoiceFlags.UseFilter, 0);
                submix.SetOutputVoices(toMaster);
                submix.SetVolume(1f);
                submix.SetFilterParameters(new FilterParameters
                {
                    Type = FilterType.LowPassFilter,
                    Frequency = 1f,
                    OneOverQ = 1f
                });

                _boundEngine = engine;
                _boundEnginePtr = engPtr;
                _boundMasterPtr = masterPtr;
                _failedEnginePtr = IntPtr.Zero;
                _ambientSubmix = submix;
                _sendToAmbient = new[] { new VoiceSendDescriptor(submix) };
                _sendToMaster = toMaster;
                _submixSampleRate = submixRate;
                _lastGain = 1f;
                _lastFreq = 1f;

                Log("attached ambient muffle submix (" + submixCh + "ch @ " + submixRate + " Hz, stage 0, UseFilter)");
                return true;
            }
            catch (Exception ex)
            {
                if (submix != null)
                {
                    if (DeviceAlive(engine))
                    {
                        try { submix.DestroyVoice(); } catch { }
                    }
                    try { submix.Dispose(); } catch { }
                }
                _failedEnginePtr = engPtr;
                Log("ambient muffle attach failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Routes a buffered water SourceVoice through the ambient muffle submix.
        /// Returns true if successfully routed. Zero allocations on steady state.
        /// </summary>
        public bool RouteVoice(object myXAudio2Instance, SourceVoice voice)
        {
            if (voice == null) return false;
            IntPtr ptr;
            try { ptr = voice.NativePointer; if (ptr == IntPtr.Zero) return false; }
            catch { return false; }

            lock (_lock)
            {
                if (_disposed) return false;
                if (!EnsureAttachedOnLocked(myXAudio2Instance)) return false;

                VoiceSendDescriptor[] sends = _sendToAmbient;
                if (sends == null) return false;

                bool existing;
                int slot = _tracked.Acquire(ptr, voice, out existing);
                _trackedCount = _tracked.Count;
                if (slot < 0) return false; // table full of live voices

                // SE's MySourceVoicePool.NextAvailable resets recycled voices to master, so a pointer
                // hit must ALWAYS re-send the ambient route.
                try
                {
                    voice.SetOutputVoices(sends);
                }
                catch
                {
                    _tracked.Remove(slot);
                    _trackedCount = _tracked.Count;
                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// Applies low-pass filter + volume to the ambient muffle submix.
        /// Skips redundant COM calls for efficiency.
        /// </summary>
        public void Apply(float cutoffHz, float gain)
        {
            lock (_lock)
            {
                if (_disposed || _ambientSubmix == null) return;
                if (!BoundEngineAliveLocked())
                {
                    DetachCleanLocked();
                    return;
                }

                try
                {
                    float xFreq = RoomReverbModel.HzToXAudio2FilterFreq(cutoffHz, _submixSampleRate);
                    float g = gain < 0.05f ? 0.05f : (gain > 1f ? 1f : gain);

                    float gDiff = g - _lastGain;
                    if (gDiff < 0f) gDiff = -gDiff;
                    float fDiff = xFreq - _lastFreq;
                    if (fDiff < 0f) fDiff = -fDiff;
                    if (gDiff < GainEpsilon && fDiff < FreqEpsilon) return;

                    _ambientSubmix.SetVolume(g);
                    _ambientSubmix.SetFilterParameters(new FilterParameters
                    {
                        Type = FilterType.LowPassFilter,
                        Frequency = xFreq,
                        OneOverQ = xFreq >= 0.999f ? 1f : 0.85f
                    });
                    _lastGain = g;
                    _lastFreq = xFreq;
                }
                catch (Exception ex)
                {
                    Log("Apply failed: " + ex.Message);
                }
            }
        }

        /// <summary>Sets volume = 1 and filter frequency = 1 (passthrough). Zero COM calls when already bypassed.</summary>
        public void RestoreBypass()
        {
            lock (_lock)
            {
                if (_disposed || _ambientSubmix == null) return;
                if (!BoundEngineAliveLocked())
                {
                    DetachCleanLocked();
                    return;
                }
                RestoreBypassLocked();
            }
        }

        void RestoreBypassLocked()
        {
            if (_ambientSubmix == null) return;
            if (_lastGain == 1f && _lastFreq == 1f) return;
            try
            {
                _ambientSubmix.SetVolume(1f);
                _ambientSubmix.SetFilterParameters(new FilterParameters
                {
                    Type = FilterType.LowPassFilter,
                    Frequency = 1f,
                    OneOverQ = 1f
                });
                _lastGain = 1f;
                _lastFreq = 1f;
            }
            catch { }
        }

        /// <summary>
        /// Safely reroutes any still-alive tracked voices back to master before clearing tracked state
        /// on session unload so Dispose() can never destroy _ambientSubmix with active upstream sends.
        /// </summary>
        public void ClearTrackedVoices()
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (_ambientSubmix != null && !BoundEngineAliveLocked())
                {
                    DetachCleanLocked();
                    return;
                }
                RerouteAndClearTrackedLocked(BoundEngineAliveLocked());
                RestoreBypassLocked();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                DetachCleanLocked();
            }
        }

        void RerouteAndClearTrackedLocked(bool engineAlive)
        {
            VoiceSendDescriptor[] toMaster = engineAlive ? _sendToMaster : null;
            _tracked.Drain(v =>
            {
                if (toMaster == null) return;
                try
                {
                    if (!v.IsDisposed && v.NativePointer != IntPtr.Zero)
                        v.SetOutputVoices(toMaster);
                }
                catch { }
            });
            _trackedCount = 0;
        }

        void DetachCleanLocked()
        {
            bool engineAlive = BoundEngineAliveLocked();
            RerouteAndClearTrackedLocked(engineAlive);

            SubmixVoice submix = _ambientSubmix;
            _ambientSubmix = null;
            if (submix != null)
            {
                if (engineAlive)
                {
                    try { submix.DestroyVoice(); } catch { }
                }
                try { submix.Dispose(); } catch { }
            }

            _sendToAmbient = null;
            _sendToMaster = null;
            _boundEngine = null;
            _boundEnginePtr = IntPtr.Zero;
            _boundMasterPtr = IntPtr.Zero;
            _submixSampleRate = 0;
            _lastGain = 1f;
            _lastFreq = 1f;
        }

        void Log(string msg)
        {
            if (_log != null) _log("[AmbientMuffle] " + msg);
        }
    }
}
#endif
