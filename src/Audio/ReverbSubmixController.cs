#if !ACOUSTICS_NO_GAME
using System;
using System.Reflection;
using SharpDX.Mathematics.Interop;
using SharpDX.XAudio2;
using SharpDX.XAudio2.Fx;
using VRage.Audio;

namespace Revale.Acoustics
{
    /// <summary>
    /// Downstream stereo FXReverb submix attached to MyXAudio2.m_gameAudioVoice (never per-SourceVoice sends).
    /// </summary>
    public sealed class ReverbSubmixController : IDisposable
    {
        const BindingFlags PrivInst = BindingFlags.Instance | BindingFlags.NonPublic;
        const float ParamEpsilon = 0.002f;
        const float WetEpsilon = 0.001f;
        const int MinFxReverbSampleRate = 20000;
        const int MaxFxReverbSampleRate = 48000;

        static Func<object, XAudio2> _getEngine;
        static Func<object, MasteringVoice> _getMaster;
        static Func<object, bool> _getReverbSet;
        static Func<object, SubmixVoice> _getGameVoice;
        static bool _fieldsResolved;
        static bool _fieldsMissing;

        readonly Action<string> _log;
        readonly byte[] _paramBuf = new byte[NativeReverbParameters.ByteSize];

        XAudio2 _boundEngine;
        IntPtr _boundEnginePtr;
        IntPtr _boundGameSubmixPtr;
        IntPtr _failedEnginePtr;
        SubmixVoice _reverbSubmix;
        Reverb _reverbFx;
        VoiceSendDescriptor[] _sendDryMaster;
        bool _disabledVanillaReverb;
        bool _vanillaWasEnabled;
        bool _disposed;
        NativeReverbParams _lastParams;
        float _lastWet = -1f;
        bool _haveLastParams;

        public bool IsAttached { get; private set; }
        public string InitError { get; private set; }
        public float CurrentWetGain { get; private set; }

        public ReverbSubmixController(Action<string> log)
        {
            _log = log;
            EnsureFields();
        }

        static void EnsureFields()
        {
            if (_fieldsResolved) return;
            Type t = typeof(MyXAudio2);
            _getEngine = CompiledField.Getter<XAudio2>(t.GetField("m_audioEngine", PrivInst));
            _getMaster = CompiledField.Getter<MasteringVoice>(t.GetField("m_masterVoice", PrivInst));
            _getGameVoice = CompiledField.Getter<SubmixVoice>(t.GetField("m_gameAudioVoice", PrivInst));
            _getReverbSet = CompiledField.Getter<bool>(t.GetField("m_reverbSet", PrivInst));
            _fieldsMissing = _getEngine == null || _getMaster == null || _getGameVoice == null || _getReverbSet == null;
            _fieldsResolved = true;
        }

        static bool DeviceAlive(XAudio2 d)
        {
            try
            {
                return d != null && !d.IsDisposed && d.NativePointer != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        static bool VoiceAlive(Voice v)
        {
            try
            {
                return v != null && !v.IsDisposed && v.NativePointer != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        public bool EnsureAttached()
        {
            if (_disposed) return false;
            try
            {
                EnsureFields();
                if (_fieldsMissing)
                {
                    InitError = "MyXAudio2 private voice fields missing";
                    return false;
                }

                MyXAudio2 xa = MyAudio.Static as MyXAudio2;
                if (xa == null)
                {
                    InitError = "MyAudio.Static is not MyXAudio2";
                    return false;
                }

                XAudio2 engine = _getEngine(xa);
                MasteringVoice master = _getMaster(xa);
                SubmixVoice game = _getGameVoice(xa);
                if (!DeviceAlive(engine) || !VoiceAlive(master) || !VoiceAlive(game))
                {
                    DetachInternal(restore: false);
                    InitError = "XAudio2 engine/voices not ready";
                    IsAttached = false;
                    return false;
                }

                IntPtr engPtr = engine.NativePointer;
                IntPtr gamePtr = game.NativePointer;
                if (IsAttached && ReferenceEquals(_boundEngine, engine) && _boundEnginePtr == engPtr && _boundGameSubmixPtr == gamePtr && VoiceAlive(_reverbSubmix) && _reverbFx != null)
                    return true;
                if (_failedEnginePtr == engPtr)
                    return false;

                DetachInternal(restore: false);

                if (engine.Version != XAudio2Version.Version29)
                {
                    _failedEnginePtr = engPtr;
                    InitError = "Unsupported XAudio2 engine version " + engine.Version + " (57-byte XAudio2_9 reverb ABI required)";
                    IsAttached = false;
                    Log("attach skipped: " + InitError);
                    return false;
                }

                VoiceDetails masterDetails = master.VoiceDetails;
                int masterCh = masterDetails.InputChannelCount;
                int rawRate = masterDetails.InputSampleRate;
                int reverbRate = rawRate < MinFxReverbSampleRate ? MinFxReverbSampleRate : (rawRate > MaxFxReverbSampleRate ? MaxFxReverbSampleRate : rawRate);
                int reverbChannels = masterCh == 1 ? 1 : 2;

                Reverb fx = null;
                SubmixVoice wet = null;
                VoiceSendDescriptor[] dry = null;
                bool routed = false;
                try
                {
                    fx = new Reverb(engine);
                    wet = new SubmixVoice(
                        engine,
                        reverbChannels,
                        reverbRate,
                        SubmixVoiceFlags.None,
                        1,
                        new[] { new EffectDescriptor(fx, reverbChannels) });

                    // Silence and seed with packed 57-byte native parameters BEFORE routing game audio into wet.
                    wet.SetVolume(0f);
                    NativeReverbParams initParams = NativeReverbParameters.FromProfile(ReverbProfile.Dry);
                    NativeReverbParameters.Write(ref initParams, _paramBuf);
                    wet.SetEffectParameters(0, _paramBuf);

                    dry = new[] { new VoiceSendDescriptor(master) };
                    VoiceSendDescriptor[] both = new[] { new VoiceSendDescriptor(master), new VoiceSendDescriptor(wet) };
                    game.SetOutputVoices(both);
                    routed = true;

                    bool reverbSet = _getReverbSet(xa);
                    bool disabledVanilla = false;
                    bool vanillaWasEnabled = false;
                    if (reverbSet)
                    {
                        try
                        {
                            RawBool enabled;
                            game.IsEffectEnabled(0, out enabled);
                            vanillaWasEnabled = enabled;
                            if (enabled)
                            {
                                game.DisableEffect(0);
                                disabledVanilla = true;
                            }
                        }
                        catch
                        {
                        }
                    }

                    _boundEngine = engine;
                    _boundEnginePtr = engPtr;
                    _boundGameSubmixPtr = gamePtr;
                    _failedEnginePtr = IntPtr.Zero;
                    _reverbFx = fx;
                    _reverbSubmix = wet;
                    _sendDryMaster = dry;
                    _disabledVanillaReverb = disabledVanilla;
                    _vanillaWasEnabled = vanillaWasEnabled;
                    _lastParams = initParams;
                    _haveLastParams = true;
                    _lastWet = 0f;
                    CurrentWetGain = 0f;
                    IsAttached = true;
                    InitError = null;
                    Log("attached wet submix (" + reverbChannels + "ch @ " + reverbRate + " Hz [master " + rawRate + " Hz], stage 1, 57B Pack=1 ABI)");
                    return true;
                }
                catch (Exception ex)
                {
                    _failedEnginePtr = engPtr;
                    if (routed && dry != null && VoiceAlive(game))
                    {
                        try { game.SetOutputVoices(dry); } catch { }
                    }
                    if (wet != null)
                    {
                        try { if (DeviceAlive(engine) && !wet.IsDisposed) wet.DestroyVoice(); } catch { }
                        try { wet.Dispose(); } catch { }
                    }
                    if (fx != null)
                    {
                        try { fx.Dispose(); } catch { }
                    }
                    InitError = ex.Message;
                    IsAttached = false;
                    Log("attach failed (latched for current XAudio2 engine): " + ex.Message);
                    return false;
                }
            }
            catch (Exception ex)
            {
                InitError = ex.Message;
                IsAttached = false;
                Log("attach failed: " + ex.Message);
                try { DetachInternal(restore: false); } catch { }
                return false;
            }
        }

        public void Apply(ReverbProfile profile, bool active)
        {
            if (_disposed || !IsAttached)
            {
                CurrentWetGain = 0f;
                return;
            }
            if (!DeviceAlive(_boundEngine) || _boundEngine.NativePointer != _boundEnginePtr || !VoiceAlive(_reverbSubmix))
            {
                try { DetachInternal(restore: false); } catch { }
                CurrentWetGain = 0f;
                return;
            }

            try
            {
                if (!active || float.IsNaN(profile.WetGain) || float.IsInfinity(profile.WetGain) || profile.WetGain <= WetEpsilon)
                {
                    if (_lastWet != 0f)
                    {
                        _reverbSubmix.SetVolume(0f);
                        _lastWet = 0f;
                    }
                    CurrentWetGain = 0f;
                    return;
                }

                // Prevent double-reverb when vanilla MyEntityReverbDetectorComponent re-enables slot 0 in caves.
                SuppressVanillaSlot0IfReenabled();

                NativeReverbParams p = NativeReverbParameters.FromProfile(profile);
                if (!_haveLastParams || NativeReverbParameters.Differs(ref _lastParams, ref p))
                {
                    NativeReverbParameters.Write(ref p, _paramBuf);
                    _reverbSubmix.SetEffectParameters(0, _paramBuf);
                    _lastParams = p;
                    _haveLastParams = true;
                }

                float wet = Clamp(profile.WetGain, 0f, 1f);
                if (Abs(wet - _lastWet) > ParamEpsilon)
                {
                    _reverbSubmix.SetVolume(wet);
                    _lastWet = wet;
                }
                CurrentWetGain = _lastWet >= 0f ? _lastWet : 0f;
            }
            catch (Exception ex)
            {
                Log("Apply failed: " + ex.Message);
                CurrentWetGain = 0f;
            }
        }

        public void RestoreVanilla()
        {
            if (_disposed) return;
            DetachInternal(restore: true);
            IsAttached = false;
            CurrentWetGain = 0f;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { DetachInternal(restore: true); } catch { }
            IsAttached = false;
            CurrentWetGain = 0f;
        }

        void SuppressVanillaSlot0IfReenabled()
        {
            if (_getReverbSet == null || _getGameVoice == null) return;
            MyXAudio2 xa = MyAudio.Static as MyXAudio2;
            if (xa == null) return;
            try
            {
                if (!_getReverbSet(xa)) return;
                SubmixVoice game = _getGameVoice(xa);
                if (!VoiceAlive(game) || game.NativePointer != _boundGameSubmixPtr) return;
                RawBool enabled;
                game.IsEffectEnabled(0, out enabled);
                if (enabled)
                {
                    game.DisableEffect(0);
                    _disabledVanillaReverb = true;
                    _vanillaWasEnabled = true;
                }
            }
            catch
            {
            }
        }

        void DetachInternal(bool restore)
        {
            MyXAudio2 xa = MyAudio.Static as MyXAudio2;
            SubmixVoice game = null;
            MasteringVoice master = null;
            if (xa != null && _getGameVoice != null && _getMaster != null)
            {
                game = _getGameVoice(xa);
                master = _getMaster(xa);
            }

            if (restore && VoiceAlive(game) && game.NativePointer == _boundGameSubmixPtr)
            {
                try
                {
                    if (VoiceAlive(master))
                        game.SetOutputVoices(new[] { new VoiceSendDescriptor(master) });
                    else if (_sendDryMaster != null)
                        game.SetOutputVoices(_sendDryMaster);
                }
                catch
                {
                }

                if (_disabledVanillaReverb && _vanillaWasEnabled)
                {
                    try { game.EnableEffect(0); } catch { }
                }
            }

            bool engineAlive = DeviceAlive(_boundEngine) && _boundEngine.NativePointer == _boundEnginePtr;
            _disabledVanillaReverb = false;
            _vanillaWasEnabled = false;
            _haveLastParams = false;
            _lastWet = -1f;
            _sendDryMaster = null;
            _boundEngine = null;
            _boundEnginePtr = IntPtr.Zero;
            _boundGameSubmixPtr = IntPtr.Zero;

            SubmixVoice wet = _reverbSubmix;
            Reverb fx = _reverbFx;
            _reverbSubmix = null;
            _reverbFx = null;
            IsAttached = false;

            if (wet != null)
            {
                if (engineAlive)
                {
                    try
                    {
                        if (!wet.IsDisposed) wet.DestroyVoice();
                    }
                    catch
                    {
                    }
                }
                try { wet.Dispose(); } catch { }
            }
            if (fx != null)
            {
                try { fx.Dispose(); } catch { }
            }
        }

        static float Clamp(float v, float lo, float hi)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return lo;
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static float Abs(float v)
        {
            return v < 0f ? -v : v;
        }

        void Log(string msg)
        {
            if (_log != null) _log("[ReverbSubmix] " + msg);
        }
    }
}
#endif
