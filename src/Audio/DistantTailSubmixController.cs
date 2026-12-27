#if !ACOUSTICS_NO_GAME
using System;
using System.Reflection;
using SharpDX;
using SharpDX.XAPO;
using SharpDX.XAudio2;
using SharpDX.XAudio2.Fx;
using VRage.Audio;

namespace Revale.Acoustics
{
    /// <summary>
    /// PUL-109 / PUL-111 / PUL-113 / PUL-124 compliant outdoor distance-scaled wet aux tail & canyon slapback controller.
    /// Architecture:
    ///   - Individual SourceVoices ALWAYS keep exactly ONE output send (so Keen's MyXAudio2.Apply3D
    ///     voice.SetOutputMatrix(null, ...) never throws XAUDIO2_E_INVALID_CALL).
    ///   - Stage-0 router buses (_midBus for 48..155 m, _farBus for 155 m+) match m_gameAudioVoice's exact
    ///     channel count & sample rate and mirror m_gameAudioVoice.Volume * blastDuckingGain.
    ///   - Each stage-0 bus sends dry -> m_masterVoice and wet -> _tailSubmix (stage 1, stereo, [20..48] kHz),
    ///     which hosts FXReverb (slot 0, 57-byte Pack=1 ABI) + FXEcho (slot 1, 12-byte ABI, canyon slapback).
    ///   - Stopped voices queued from native BufferEnd thread are rerouted to default m_gameAudioVoice in
    ///     `DrainStoppedVoicesLocked` (main thread) BEFORE removal from tracking (never leave idle pooled voices targeting _midBus or _farBus).
    ///   - On `/ra off` with a live engine, the outdoor submixes are muted/bypassed while remaining attached.
    ///   - Zero locks shared with native BufferEnd (OnStopPlayingPrefix). Dead/replaced engines and Dispose()
    ///     clear attachment state; native rerouting and DestroyVoice() require a live bound engine.
    /// </summary>
    public sealed class DistantTailSubmixController : IDisposable
    {
        const BindingFlags PrivInst = BindingFlags.Instance | BindingFlags.NonPublic;
        const int MaxTrackedVoices = 128;
        const int StopRingSize = 128;
        const int MinFxRate = 20000;
        const int MaxFxRate = 48000;
        const float GainEpsilon = 0.002f;

        static Func<object, XAudio2> _getEngine;
        static Func<object, MasteringVoice> _getMaster;
        static Func<object, SubmixVoice> _getGameVoice;
        static bool _fieldsResolved;
        static bool _fieldsMissing;

        static bool IsDeadVoice(SourceVoice v) { return !VoiceAlive(v); }

        readonly Action<string> _log;
        readonly object _lock = new object();
        // Pure-memory leaf lock for OnStopPlayingPrefix (native BufferEnd thread). NEVER makes COM calls or acquires _lock (PUL-113).
        readonly object _stopRingLock = new object();
        readonly SourceVoice[] _stopRing = new SourceVoice[StopRingSize];
        readonly SourceVoice[] _stopDrainScratch = new SourceVoice[StopRingSize];
        int _stopRingCount;
        readonly RoutedVoiceTable<SourceVoice> _tracked;
        readonly DistantTailTier[] _slotTiers = new DistantTailTier[MaxTrackedVoices];
        readonly byte[] _reverbBuf = new byte[NativeReverbParameters.ByteSize];
        readonly byte[] _echoBuf = new byte[NativeEchoParameters.ByteSize];

        XAudio2 _boundEngine;
        IntPtr _boundEnginePtr;
        IntPtr _boundGamePtr;
        IntPtr _failedEnginePtr;

        SubmixVoice _midBus;
        SubmixVoice _farBus;
        SubmixVoice _tailSubmix;
        SharpDX.XAudio2.Fx.Reverb _reverbFx;
        AudioProcessorNative _echoFx;

        VoiceSendDescriptor[] _sendToGame;
        VoiceSendDescriptor[] _sendToMid;
        VoiceSendDescriptor[] _sendToFar;

        bool _disposed;
        bool _haveReverbParams;
        NativeReverbParams _lastReverb;
        bool _haveEchoParams;
        EchoSettings _lastEcho;
        bool _echoEnabled;
        float _lastBusVol = -1f;
        float _lastTailWet = -1f;
        double _nextProfileUpdateSec;
        float[] _tailOutputMatrix;
        float[] _tailSilenceMatrix;
        int _tailChannels;
        int _masterChannels;
        bool _tailOutputMuted;

        volatile int _midRoutedCount;
        volatile int _farRoutedCount;

        public bool IsAttached { get { lock (_lock) return _tailSubmix != null && !_disposed; } }
        public int MidRoutedCount { get { return _midRoutedCount; } }
        public int FarRoutedCount { get { return _farRoutedCount; } }
        public bool IsEchoActive { get { lock (_lock) return _echoEnabled && _tailSubmix != null; } }
        public float CurrentEchoDelayMs { get { lock (_lock) return (_echoEnabled && _tailSubmix != null) ? _lastEcho.DelayMs : 0f; } }

        public DistantTailSubmixController(Action<string> log)
        {
            _log = log;
            _tracked = new RoutedVoiceTable<SourceVoice>(MaxTrackedVoices, IsDeadVoice, OnSlotPrunedLocked);
            EnsureFields();
        }

        /// <summary>
        /// Safe to call from XAudio2's native BufferEnd thread (OnStopPlayingPrefix): acquires only a pure-memory
        /// leaf lock with zero COM calls. Queues the voice for main-thread reroute in `DrainStoppedVoicesLocked`
        /// BEFORE removal from tracking.
        /// </summary>
        public void MarkVoiceStopped(SourceVoice voice)
        {
            if (voice == null) return;
            lock (_stopRingLock)
            {
                if (_stopRingCount < StopRingSize)
                    _stopRing[_stopRingCount++] = voice;
            }
        }

        static void EnsureFields()
        {
            if (_fieldsResolved) return;
            Type t = typeof(MyXAudio2);
            _getEngine = CompiledField.Getter<XAudio2>(t.GetField("m_audioEngine", PrivInst));
            _getMaster = CompiledField.Getter<MasteringVoice>(t.GetField("m_masterVoice", PrivInst));
            _getGameVoice = CompiledField.Getter<SubmixVoice>(t.GetField("m_gameAudioVoice", PrivInst));
            _fieldsMissing = _getEngine == null || _getMaster == null || _getGameVoice == null;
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

        public bool EnsureAttached()
        {
            lock (_lock)
            {
                return EnsureAttachedLocked(MyAudio.Static);
            }
        }

        bool EnsureAttachedLocked(object xaObj)
        {
            if (_disposed) return false;
            EnsureFields();
            if (_fieldsMissing) return false;

            MyXAudio2 xa = xaObj as MyXAudio2;
            if (xa == null) xa = MyAudio.Static as MyXAudio2;
            if (xa == null) return false;

            XAudio2 engine = _getEngine(xa);
            MasteringVoice master = _getMaster(xa);
            SubmixVoice game = _getGameVoice(xa);
            if (!DeviceAlive(engine) || !VoiceAlive(master) || !VoiceAlive(game))
            {
                DetachCleanLocked(restoreVoices: false);
                return false;
            }

            IntPtr engPtr = engine.NativePointer;
            IntPtr gamePtr = game.NativePointer;
            if (_tailSubmix != null)
            {
                if (DeviceAlive(_boundEngine) && ReferenceEquals(_boundEngine, engine)
                    && _boundEnginePtr == engPtr && _boundGamePtr == gamePtr
                    && VoiceAlive(_midBus) && VoiceAlive(_farBus) && VoiceAlive(_tailSubmix))
                {
                    return true;
                }
                DetachCleanLocked(restoreVoices: false);
            }

            if (_failedEnginePtr == engPtr) return false;
            if (engine.Version != XAudio2Version.Version29)
            {
                _failedEnginePtr = engPtr;
                return false;
            }

            SubmixVoice mid = null, far = null, tail = null;
            SharpDX.XAudio2.Fx.Reverb revFx = null;
            AudioProcessorNative echoFx = null;
            try
            {
                VoiceDetails md = master.VoiceDetails;
                int masterCh = md.InputChannelCount > 0 ? md.InputChannelCount : 2;
                int rawRate = md.InputSampleRate > 0 ? md.InputSampleRate : 44100;
                int tailCh = masterCh == 1 ? 1 : 2;
                int tailRate = rawRate < MinFxRate ? MinFxRate : (rawRate > MaxFxRate ? MaxFxRate : rawRate);

                revFx = new SharpDX.XAudio2.Fx.Reverb(engine);
                echoFx = new AudioProcessorNative(NativeEchoParameters.CreateNativeFXEcho(2000f));
                EffectDescriptor[] chain = new[]
                {
                    new EffectDescriptor(revFx, tailCh),
                    new EffectDescriptor(echoFx, tailCh)
                };

                // Stage-1 outdoor tail submix (FXReverb @ 0 + FXEcho @ 1) -> master
                tail = new SubmixVoice(engine, tailCh, tailRate, SubmixVoiceFlags.None, 1, chain);
                tail.SetVolume(0f);
                NativeReverbParams initRev = NativeReverbParameters.FromProfile(ReverbProfile.Dry);
                NativeReverbParameters.Write(ref initRev, _reverbBuf);
                tail.SetEffectParameters(0, _reverbBuf);

                EchoSettings initEcho = EchoSettings.Bypass;
                NativeEchoParameters.Write(ref initEcho, _echoBuf);
                tail.SetEffectParameters(1, _echoBuf);
                tail.DisableEffect(1);
                tail.SetOutputVoices(new[] { new VoiceSendDescriptor(master) });
                float[] tailOutput = new float[tailCh * masterCh];
                float[] tailSilence = new float[tailOutput.Length];
                tail.GetOutputMatrix(master, tailCh, masterCh, tailOutput);
                tail.SetOutputMatrix(master, tailCh, masterCh, tailSilence);

                // Stage-0 router buses matching m_gameAudioVoice channel count/sample rate exactly
                VoiceDetails gd = game.VoiceDetails;
                int busCh = gd.InputChannelCount > 0 ? gd.InputChannelCount : masterCh;
                int busRate = gd.InputSampleRate > 0 ? gd.InputSampleRate : rawRate;
                VoiceSendDescriptor[] busSends = new[]
                {
                    new VoiceSendDescriptor(master),
                    new VoiceSendDescriptor(tail)
                };

                mid = new SubmixVoice(engine, busCh, busRate, SubmixVoiceFlags.None, 0);
                mid.SetOutputVoices(busSends);
                ConfigureBusSendMatrices(mid, master, tail, busCh, masterCh, tailCh,
                    ShooterAcousticsModel.MidDrySendGain, ShooterAcousticsModel.MidWetSendGain);

                far = new SubmixVoice(engine, busCh, busRate, SubmixVoiceFlags.None, 0);
                far.SetOutputVoices(busSends);
                ConfigureBusSendMatrices(far, master, tail, busCh, masterCh, tailCh,
                    ShooterAcousticsModel.FarDrySendGain, ShooterAcousticsModel.FarWetSendGain);

                float initGameVol = ReadGameVoiceVolume(game);
                mid.SetVolume(initGameVol);
                far.SetVolume(initGameVol);

                _boundEngine = engine;
                _boundEnginePtr = engPtr;
                _boundGamePtr = gamePtr;
                _failedEnginePtr = IntPtr.Zero;
                _midBus = mid;
                _farBus = far;
                _tailSubmix = tail;
                _tailOutputMatrix = tailOutput;
                _tailSilenceMatrix = tailSilence;
                _tailChannels = tailCh;
                _masterChannels = masterCh;
                _tailOutputMuted = true;
                _reverbFx = revFx;
                _echoFx = echoFx;
                _sendToGame = new[] { new VoiceSendDescriptor(game) };
                _sendToMid = new[] { new VoiceSendDescriptor(mid) };
                _sendToFar = new[] { new VoiceSendDescriptor(far) };
                _lastReverb = initRev;
                _haveReverbParams = true;
                _lastEcho = initEcho;
                _haveEchoParams = true;
                _echoEnabled = false;
                _lastBusVol = initGameVol;
                _lastTailWet = 0f;

                Log("attached distant-tail submixes (stage 0 mid/far " + busCh + "ch@" + busRate + "Hz -> stage 1 tail " + tailCh + "ch@" + tailRate + "Hz [FXReverb+FXEcho])");
                return true;
            }
            catch (Exception ex)
            {
                SafeCleanupSubmix(engine, mid);
                SafeCleanupSubmix(engine, far);
                SafeCleanupSubmix(engine, tail);
                if (revFx != null) { try { revFx.Dispose(); } catch { } }
                if (echoFx != null) { try { echoFx.Dispose(); } catch { } }
                _failedEnginePtr = engPtr;
                Log("distant-tail attach failed (latched for current XAudio2 engine): " + ex.Message);
                return false;
            }
        }

        static void ConfigureBusSendMatrices(
            SubmixVoice bus, MasteringVoice master, SubmixVoice tail,
            int srcCh, int masterCh, int tailCh, float dryGain, float wetGain)
        {
            float[] dryMat = new float[srcCh * masterCh];
            int diag = srcCh < masterCh ? srcCh : masterCh;
            for (int i = 0; i < diag; i++)
                dryMat[i * srcCh + i] = dryGain;
            bus.SetOutputMatrix(master, srcCh, masterCh, dryMat);

            float[] wetMat = new float[srcCh * tailCh];
            if (tailCh == 1)
            {
                float norm = wetGain / (srcCh > 0 ? srcCh : 1);
                for (int s = 0; s < srcCh; s++) wetMat[s] = norm;
            }
            else
            {
                // Stereo downmix preserving L/R imaging onto the stage-1 stereo tail submix.
                for (int s = 0; s < srcCh; s++)
                {
                    if (s == 0) wetMat[0 * srcCh + s] = wetGain;
                    else if (s == 1) wetMat[1 * srcCh + s] = wetGain;
                    else if (s == 2) { wetMat[0 * srcCh + s] = wetGain * 0.707f; wetMat[1 * srcCh + s] = wetGain * 0.707f; }
                    else if (s == 3) { /* skip LFE into reverb/echo */ }
                    else if ((s & 1) == 0) wetMat[0 * srcCh + s] = wetGain * 0.7f;
                    else wetMat[1 * srcCh + s] = wetGain * 0.7f;
                }
            }
            bus.SetOutputMatrix(tail, srcCh, tailCh, wetMat);
        }

        static float ReadGameVoiceVolume(SubmixVoice game)
        {
            try
            {
                float v = game.Volume;
                if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return 1f;
                return v > 2f ? 2f : v;
            }
            catch { return 1f; }
        }

        /// <summary>
        /// Routes a pooled 3D SourceVoice to Near (Keen's m_gameAudioVoice), Mid (_midBus), or Far (_farBus)
        /// with hysteresis. Always keeps exactly 1 output send on the SourceVoice (PUL-109 safe).
        /// </summary>
        public DistantTailTier UpdateVoiceRoute(object xaInstance, SourceVoice voice, float distM,
            AcousticEnvironment environment, bool inRoom, bool inClosedCockpit, float airDensity, bool featureEnabled,
            out bool routeChanged)
        {
            routeChanged = false;
            if (voice == null) return DistantTailTier.Near;
            IntPtr ptr;
            try { ptr = voice.NativePointer; if (ptr == IntPtr.Zero) return DistantTailTier.Near; }
            catch { return DistantTailTier.Near; }

            lock (_lock)
            {
                if (_disposed) return DistantTailTier.Near;
                DrainStoppedVoicesLocked();
                int existingSlot = _tracked.FindSlot(ptr);
                DistantTailTier curTier = existingSlot >= 0 ? _slotTiers[existingSlot] : DistantTailTier.Near;

                DistantTailTier wantTier = featureEnabled
                    && ShooterAcousticsModel.AllowsOutdoorTail(environment, inRoom, inClosedCockpit, airDensity)
                    ? ShooterAcousticsModel.ClassifyDistanceTier(distM, curTier, false, false, false, airDensity)
                    : DistantTailTier.Near;

                if (wantTier == DistantTailTier.Near)
                {
                    if (existingSlot >= 0)
                    {
                        routeChanged = RerouteVoiceToGameLocked(voice);
                        if (routeChanged) RemoveTrackedSlotLocked(existingSlot);
                    }
                    return DistantTailTier.Near;
                }

                if (!EnsureAttachedLocked(xaInstance))
                    return DistantTailTier.Near;

                if (existingSlot >= 0 && curTier == wantTier)
                    return wantTier;

                VoiceSendDescriptor[] sends = wantTier == DistantTailTier.Far ? _sendToFar : _sendToMid;
                if (sends == null) return DistantTailTier.Near;

                int slot = existingSlot;
                if (slot < 0)
                {
                    bool existed;
                    slot = _tracked.Acquire(ptr, voice, out existed);
                    if (slot < 0) return DistantTailTier.Near;
                }

                try
                {
                    voice.SetOutputVoices(sends);
                    routeChanged = true;
                    SetSlotTierLocked(slot, curTier, wantTier, existingSlot < 0);
                    return wantTier;
                }
                catch
                {
                    if (existingSlot < 0)
                        _tracked.Remove(slot);
                    return DistantTailTier.Near;
                }
            }
        }

        /// <summary>Updates outdoor distant-tail FXReverb, canyon FXEcho slapback, and bus volume/ducking on game Update().</summary>
        public void Apply(ReverbProfile tailProfile, EchoSettings echo, float duckGain, bool active, double nowSec)
        {
            lock (_lock)
            {
                if (_disposed || _tailSubmix == null) return;
                if (!BoundEngineAliveLocked())
                {
                    DetachCleanLocked(restoreVoices: false);
                    return;
                }

                try
                {
                    MyXAudio2 xa = MyAudio.Static as MyXAudio2;
                    SubmixVoice game = (xa != null && _getGameVoice != null) ? _getGameVoice(xa) : null;
                    float gameVol = VoiceAlive(game) ? ReadGameVoiceVolume(game) : 1f;
                    float duck = (float.IsNaN(duckGain) || float.IsInfinity(duckGain)) ? 1f : (duckGain < 0.35f ? 0.35f : (duckGain > 1f ? 1f : duckGain));
                    float busVol = gameVol * duck;
                    if (Abs(busVol - _lastBusVol) > GainEpsilon)
                    {
                        _midBus.SetVolume(busVol);
                        _farBus.SetVolume(busVol);
                        _lastBusVol = busVol;
                    }

                    if (!active)
                    {
                        _nextProfileUpdateSec = 0;
                        SetTailOutputMutedLocked(true);
                        if (_lastTailWet != 0f)
                        {
                            _tailSubmix.SetVolume(0f);
                            _lastTailWet = 0f;
                        }
                        if (_echoEnabled)
                        {
                            _tailSubmix.DisableEffect(1);
                            _echoEnabled = false;
                        }
                        return;
                    }

                    // The blast envelope evolves each tick; limit native FX parameter traffic to 12.5 Hz.
                    if (nowSec >= _nextProfileUpdateSec)
                    {
                        _nextProfileUpdateSec = nowSec + 0.08;
                        NativeReverbParams rev = NativeReverbParameters.FromProfile(tailProfile);
                        if (!_haveReverbParams || NativeReverbParameters.Differs(ref _lastReverb, ref rev))
                        {
                            NativeReverbParameters.Write(ref rev, _reverbBuf);
                            _tailSubmix.SetEffectParameters(0, _reverbBuf);
                            _lastReverb = rev;
                            _haveReverbParams = true;
                        }

                        float wet = float.IsNaN(tailProfile.WetGain) || float.IsInfinity(tailProfile.WetGain)
                            ? 0f : Math.Max(0f, Math.Min(ShooterAcousticsModel.MaxOutdoorWetGain, tailProfile.WetGain));
                        if (Abs(wet - _lastTailWet) > GainEpsilon)
                        {
                            _tailSubmix.SetVolume(wet);
                            _lastTailWet = wet;
                        }
                    }
                    SetTailOutputMutedLocked(_lastTailWet <= 0f);

                    if (echo.Active)
                    {
                        if (!_haveEchoParams || NativeEchoParameters.Differs(ref _lastEcho, ref echo))
                        {
                            NativeEchoParameters.Write(ref echo, _echoBuf);
                            _tailSubmix.SetEffectParameters(1, _echoBuf);
                            _lastEcho = echo;
                            _haveEchoParams = true;
                        }
                        if (!_echoEnabled)
                        {
                            _tailSubmix.EnableEffect(1);
                            _echoEnabled = true;
                        }
                    }
                    else if (_echoEnabled)
                    {
                        _tailSubmix.DisableEffect(1);
                        _echoEnabled = false;
                    }
                }
                catch (Exception ex)
                {
                    Log("Apply failed: " + ex.Message);
                }
            }
        }

        void SetTailOutputMutedLocked(bool muted)
        {
            if (muted == _tailOutputMuted) return;
            // Submix SetVolume precedes the effects. Mute the send itself to cut already-ringing tails.
            _tailSubmix.SetOutputMatrix(null, _tailChannels, _masterChannels,
                muted ? _tailSilenceMatrix : _tailOutputMatrix);
            _tailOutputMuted = muted;
        }

        /// <summary>Reroutes all tracked voices back to Keen's m_gameAudioVoice and silences the tail submix.</summary>
        public void ClearTrackedVoices()
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (_tailSubmix != null && !BoundEngineAliveLocked())
                {
                    DetachCleanLocked(restoreVoices: false);
                    return;
                }
                RerouteAllTrackedToGameLocked();
                if (_tailSubmix != null && VoiceAlive(_tailSubmix))
                {
                    try
                    {
                        SetTailOutputMutedLocked(true);
                        _tailSubmix.SetVolume(0f);
                        _lastTailWet = 0f;
                        _nextProfileUpdateSec = 0;
                    }
                    catch { }
                    if (_echoEnabled)
                    {
                        try { _tailSubmix.DisableEffect(1); } catch { }
                        _echoEnabled = false;
                    }
                }
            }
        }

        public void RestoreVanilla()
        {
            lock (_lock)
            {
                if (_disposed) return;
                DetachCleanLocked(restoreVoices: true);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                DetachCleanLocked(restoreVoices: true);
            }
        }

        void OnSlotPrunedLocked(int slot)
        {
            if (slot < 0 || slot >= _slotTiers.Length) return;
            DistantTailTier prev = _slotTiers[slot];
            if (prev == DistantTailTier.Mid && _midRoutedCount > 0) _midRoutedCount--;
            else if (prev == DistantTailTier.Far && _farRoutedCount > 0) _farRoutedCount--;
            _slotTiers[slot] = DistantTailTier.Near;
        }

        void DrainStoppedVoicesLocked()
        {
            if (!BoundEngineAliveLocked())
            {
                DetachCleanLocked(restoreVoices: false);
                return;
            }

            int count;
            lock (_stopRingLock)
            {
                count = _stopRingCount;
                if (count == 0) return;
                for (int i = 0; i < count; i++)
                {
                    _stopDrainScratch[i] = _stopRing[i];
                    _stopRing[i] = null;
                }
                _stopRingCount = 0;
            }
            for (int i = 0; i < count; i++)
            {
                SourceVoice v = _stopDrainScratch[i];
                _stopDrainScratch[i] = null;
                if (v == null || !VoiceAlive(v)) continue;
                int slot = _tracked.FindSlot(v.NativePointer);
                if (slot >= 0)
                {
                    RerouteVoiceToGameLocked(v);
                    RemoveTrackedSlotLocked(slot);
                }
            }
        }

        void SetSlotTierLocked(int slot, DistantTailTier prev, DistantTailTier next, bool isNew)
        {
            if (!isNew)
            {
                if (prev == DistantTailTier.Mid && _midRoutedCount > 0) _midRoutedCount--;
                else if (prev == DistantTailTier.Far && _farRoutedCount > 0) _farRoutedCount--;
            }
            _slotTiers[slot] = next;
            if (next == DistantTailTier.Mid) _midRoutedCount++;
            else if (next == DistantTailTier.Far) _farRoutedCount++;
        }

        void RemoveTrackedSlotLocked(int slot)
        {
            DistantTailTier prev = _slotTiers[slot];
            if (prev == DistantTailTier.Mid && _midRoutedCount > 0) _midRoutedCount--;
            else if (prev == DistantTailTier.Far && _farRoutedCount > 0) _farRoutedCount--;
            _slotTiers[slot] = DistantTailTier.Near;
            _tracked.Remove(slot);
        }

        bool RerouteVoiceToGameLocked(SourceVoice v)
        {
            VoiceSendDescriptor[] toGame = _sendToGame;
            if (toGame == null || !VoiceAlive(v)) return false;
            try { v.SetOutputVoices(toGame); return true; }
            catch { return false; }
        }

        void RerouteAllTrackedToGameLocked()
        {
            DrainStoppedVoicesLocked();
            VoiceSendDescriptor[] toGame = _sendToGame;
            if (toGame != null && BoundEngineAliveLocked())
            {
                _tracked.Drain(v =>
                {
                    if (VoiceAlive(v))
                    {
                        try { v.SetOutputVoices(toGame); } catch { }
                    }
                });
            }
            else
            {
                _tracked.Clear();
            }
            Array.Clear(_slotTiers, 0, _slotTiers.Length);
            _midRoutedCount = 0;
            _farRoutedCount = 0;
        }

        void DetachCleanLocked(bool restoreVoices)
        {
            bool engineAlive = BoundEngineAliveLocked();
            if (restoreVoices)
                RerouteAllTrackedToGameLocked();
            else
            {
                lock (_stopRingLock)
                {
                    Array.Clear(_stopRing, 0, _stopRing.Length);
                    _stopRingCount = 0;
                }
                Array.Clear(_stopDrainScratch, 0, _stopDrainScratch.Length);
                _tracked.Clear();
                Array.Clear(_slotTiers, 0, _slotTiers.Length);
                _midRoutedCount = 0;
                _farRoutedCount = 0;
            }

            if (!(restoreVoices && engineAlive && !_disposed))
            {
                SubmixVoice mid = _midBus;
                SubmixVoice far = _farBus;
                SubmixVoice tail = _tailSubmix;
                SharpDX.XAudio2.Fx.Reverb revFx = _reverbFx;
                AudioProcessorNative echoFx = _echoFx;
                XAudio2 eng = _boundEngine;

                _midBus = null;
                _farBus = null;
                _tailSubmix = null;
                _tailOutputMatrix = null;
                _tailSilenceMatrix = null;
                _reverbFx = null;
                _echoFx = null;
                _sendToGame = null;
                _sendToMid = null;
                _sendToFar = null;
                _boundEngine = null;
                _boundEnginePtr = IntPtr.Zero;
                _boundGamePtr = IntPtr.Zero;
                _haveReverbParams = false;
                _haveEchoParams = false;
                _echoEnabled = false;
                _lastBusVol = -1f;
                _lastTailWet = -1f;
                _nextProfileUpdateSec = 0;

                // Destroy upstream stage-0 buses BEFORE downstream stage-1 tail submix!
                if (engineAlive)
                {
                    SafeCleanupSubmix(eng, mid);
                    SafeCleanupSubmix(eng, far);
                    SafeCleanupSubmix(eng, tail);
                }
                else
                {
                    if (mid != null) { try { mid.Dispose(); } catch { } }
                    if (far != null) { try { far.Dispose(); } catch { } }
                    if (tail != null) { try { tail.Dispose(); } catch { } }
                }
                if (revFx != null) { try { revFx.Dispose(); } catch { } }
                if (echoFx != null) { try { echoFx.Dispose(); } catch { } }
            }
            else if (_tailSubmix != null && VoiceAlive(_tailSubmix))
            {
                // mute/bypass the outdoor submixes while keeping them safely attached rather than calling DestroyVoice mid-session
                try
                {
                    SetTailOutputMutedLocked(true);
                    _tailSubmix.SetVolume(0f);
                    _lastTailWet = 0f;
                    _nextProfileUpdateSec = 0;
                }
                catch { }
                if (_echoEnabled)
                {
                    try { _tailSubmix.DisableEffect(1); } catch { }
                    _echoEnabled = false;
                }
            }
        }

        static void SafeCleanupSubmix(XAudio2 engine, SubmixVoice sub)
        {
            if (sub == null) return;
            if (DeviceAlive(engine))
            {
                try { if (!sub.IsDisposed) sub.DestroyVoice(); } catch { }
            }
            try { sub.Dispose(); } catch { }
        }

        static float Abs(float v) { return v < 0f ? -v : v; }

        void Log(string msg)
        {
            if (_log != null) _log("[DistantTail] " + msg);
        }
    }
}
#endif
