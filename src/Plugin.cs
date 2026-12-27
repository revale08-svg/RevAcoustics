#if !ACOUSTICS_NO_GAME
using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Audio;
using VRage.FileSystem;
using VRage.Game.Entity;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;

namespace Revale.Acoustics
{
    /// <summary>Pulsar client plugin for Rev Acoustics (Realistic Sound 2.0). Dedicated server is a hard no-op.</summary>
    public sealed class Plugin : IPlugin
    {
        public const string PluginVersion = AcousticsConfig.PluginVersion;
        const string HarmonyId = "rev.acoustics";
        const int EmitterPoolSize = 24;
        const double PerfLogIntervalSec = 60.0;

        public static Plugin Instance;

        readonly PerfProbe _probe = new PerfProbe("acoustics");
        readonly DelayedSoundQueue _delay = new DelayedSoundQueue();
        readonly HullStressModel _hull = new HullStressModel();
        readonly BlastDuckingModel _blastDucking = new BlastDuckingModel();
        readonly ExplosionTailEnvelope _explosionTail = new ExplosionTailEnvelope();
        readonly PendingAcousticEvent[] _drainScratch = new PendingAcousticEvent[DelayedSoundQueue.MaxPlaysPerTick];
        readonly Action<string> _log;

        AcousticsConfig _config = AcousticsConfig.CreateDefault();
        Harmony _harmony;
        AcousticWorldReader _world;
        ReverbSubmixController _reverb;
        ReverbProfile _smoothedReverb = ReverbProfile.Dry;
        AmbientMuffleSubmixController _ambientSubmix;
        DistantTailSubmixController _distantTail;
        float _ambientCutoffHz = 20000f;
        float _ambientGain = 1f;
        float _canyonFactor01;
        EchoSettings _canyonEcho = EchoSettings.Bypass;

        string _storageDir;
        string _configPath;
        string _logPath;
        string _assetRoot;
        string _pulsarAssetRoot;
        object _hookedSession;
        bool _chatHooked;
        bool _sessionUnloadingHooked;
        bool _isDedicated;
        bool _clientInit;
        bool _disposed;
        bool _vanillaRestored = true;
        double _lastTickSec;
        double _nextPerfLogSec;
        // Main update thread only (written in OnChatMessage, consumed in HandlePreview during Update).
        AcousticsPreviewRequest _pendingPreview;

#if !ACOUSTICS_NO_GAME
        MyEntity3DSoundEmitter[] _emitterPool;
        MySoundPair[] _soundPairPool;
        int[] _emitterPriorities;
        double[] _emitterStartTimes;
        int _emitterCursor;
#endif

        public AcousticsConfig Config { get { return _config; } }
        public AcousticWorldReader World { get { return _world; } }
        public DelayedSoundQueue DelayQueue { get { return _delay; } }
        public HullStressModel Hull { get { return _hull; } }
        public AmbientMuffleSubmixController AmbientSubmix { get { return _ambientSubmix; } }
        public DistantTailSubmixController DistantTail { get { return _distantTail; } }
        public BlastDuckingModel BlastDucking { get { return _blastDucking; } }
        public float CurrentAmbientCutoffHz { get { return _ambientCutoffHz; } }
        public float CurrentAmbientGain { get { return _ambientGain; } }
        public bool IsActive { get { return !_disposed && !_isDedicated && _clientInit && _config != null && _config.Enabled; } }

        public Plugin()
        {
            _log = Log;
        }

        public void LoadAssets(string folder)
        {
            if (!string.IsNullOrEmpty(folder))
                _pulsarAssetRoot = folder;
        }

        public void Init(object gameInstance)
        {
            Instance = this;
            string userData = MyFileSystem.UserDataPath;
            if (string.IsNullOrEmpty(userData))
                userData = AppDomain.CurrentDomain.BaseDirectory;
            _storageDir = Path.Combine(userData, "RevAcoustics");
            try
            {
                Directory.CreateDirectory(_storageDir);
                _configPath = Path.Combine(_storageDir, "RevAcoustics.cfg");
                _logPath = Path.Combine(_storageDir, "RevAcoustics.log");
                File.WriteAllText(_logPath, string.Empty);
            }
            catch
            {
            }

            _config = AcousticsConfig.Load(_configPath);

            double initNow = UnderwaterBridge.MonoSeconds();
            _lastTickSec = initNow;
            _nextPerfLogSec = initNow + PerfLogIntervalSec;

            if (Sync.IsDedicated || MySandboxGame.IsDedicated)
            {
                _isDedicated = true;
                Log("Init v" + PluginVersion + ": dedicated server no-op (zero Harmony, zero XAudio2).");
                return;
            }

            InitClient();
            _lastTickSec = UnderwaterBridge.MonoSeconds();
            _nextPerfLogSec = _lastTickSec + PerfLogIntervalSec;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void InitClient()
        {
            _clientInit = true;
            string dllDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty;
            if (!string.IsNullOrEmpty(_pulsarAssetRoot) && Directory.Exists(_pulsarAssetRoot))
                _assetRoot = _pulsarAssetRoot;
            else
            {
                _assetRoot = Path.Combine(dllDir, "RevAcoustics");
                if (!Directory.Exists(_assetRoot))
                    _assetRoot = dllDir;
            }

            Log("Init v" + PluginVersion + " (assetRoot=" + _assetRoot + ")");
            Log(HullGroanAudioBank.DescribeAssets(_assetRoot));

            _world = new AcousticWorldReader(Log);
            _reverb = new ReverbSubmixController(Log);
            _ambientSubmix = new AmbientMuffleSubmixController(Log);
            _distantTail = new DistantTailSubmixController(Log);

            try
            {
                MySession.OnUnloading += OnSessionUnloaded;
                _sessionUnloadingHooked = true;
            }
            catch (Exception ex)
            {
                Log("MySession.OnUnloading subscribe failed: " + ex.Message);
            }

            try
            {
                _harmony = new Harmony(HarmonyId);
                AcousticsHarmonyPatches.Install(_harmony, Log);
            }
            catch (Exception ex)
            {
                Log("Harmony install failed: " + ex.Message);
            }
        }

        public void Update()
        {
            if (_disposed) return;
            double nowSec = UnderwaterBridge.MonoSeconds();
            double dt = nowSec - _lastTickSec;
            _lastTickSec = nowSec;
            if (dt < 0.0) dt = 0.0;
            if (dt > 0.5) dt = 0.5;

            if (_isDedicated || Sync.IsDedicated || MySandboxGame.IsDedicated)
            {
                _isDedicated = true;
                return;
            }

            UpdateClient(nowSec, dt);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void UpdateClient(double nowSec, double dt)
        {
            MySession session = MySession.Static;
            if (session == null || MyAPIGateway.Session == null)
            {
                if (_hookedSession != null || _chatHooked)
                    OnSessionUnloaded();
                return;
            }

            if (!ReferenceEquals(session, _hookedSession))
            {
                if (_hookedSession != null || _chatHooked)
                    OnSessionUnloaded();
                _hookedSession = session;
                AttachChat();
                _hull.Reset();
                _blastDucking.Reset();
                _smoothedReverb = ReverbProfile.Dry;
                if (_world != null) _world.Reset();
                _ambientCutoffHz = 20000f;
                _ambientGain = 1f;
                _canyonFactor01 = 0f;
                _canyonEcho = EchoSettings.Bypass;
            }

            _probe.Begin();
            try
            {
                TickAcoustics(nowSec, dt);
            }
            catch (Exception ex)
            {
                Log("Update failed: " + ex.Message);
            }
            _probe.End();

            if (nowSec >= _nextPerfLogSec)
            {
                _nextPerfLogSec = nowSec + PerfLogIntervalSec;
                Log(_probe.FormatSummary());
            }
        }

        void TickAcoustics(double nowSec, double dt)
        {
            if (_world == null || _config == null) return;
            _world.Update(nowSec, dt, _config.Mach1Mps);
            AcousticListenerFrame f = _world.Current;

            // Publish the blast envelope before routing the voices scheduled for this same audio tick.
            int n = _delay.DrainReady(nowSec, _drainScratch, DelayedSoundQueue.MaxPlaysPerTick);
            for (int i = 0; i < n; i++)
            {
                PendingAcousticEvent ev = _drainScratch[i];
                if (ev.Kind != DelayedSoundKind.Explosion || !(ev.BlastRadiusM > 0f)) continue;
                float dist = (float)Vector3D.Distance(ev.WorldPos, f.CameraPos);
                NotifyExplosionArrival(f, dist, ev.BlastRadiusM, false);
                if (_config.TraceEnabled) TraceBlast("arrival", ev.ExplosionCue, f, dist, ev.DelaySec);
            }

            _blastDucking.Step((float)dt, _config.Enabled && _config.EnableBlastDucking, _config.BlastDuckingStrength);
            float duckGain = _blastDucking.CurrentDuckGain;

            float effectiveAir = (f.InRoom || f.InClosedCockpit) ? Math.Max(f.AmbientAirDensity, f.RoomOxygen01) : f.AmbientAirDensity;
            ReverbProfile target = RoomReverbModel.ComputeTargetReverb(
                f.Environment, f.RoomVolumeM3, effectiveAir, _config.ReverbWetScale, _config.PresetOverride);
            _smoothedReverb = RoomReverbModel.SmoothReverb(_smoothedReverb, target, (float)dt);

            bool wantReverb = _config.Enabled && _config.EnableReverb && !f.IsUnderwater
                && (_smoothedReverb.WetGain > 0.001f || target.WetGain > 0.001f);
            if (_reverb != null)
            {
                if (wantReverb)
                {
                    _vanillaRestored = false;
                    _reverb.EnsureAttached();
                    _reverb.Apply(_smoothedReverb, true);
                }
                else
                {
                    if (_reverb.IsAttached)
                        _reverb.Apply(ReverbProfile.Dry, false);
                    if (!_config.Enabled && !_vanillaRestored)
                    {
                        _reverb.RestoreVanilla();
                        _vanillaRestored = true;
                    }
                }
                if (f.IsUnderwater && _reverb.IsAttached)
                    _reverb.Apply(ReverbProfile.Dry, false);
            }

            // Exterior water audio muffle + combat blast ducking
            if (_ambientSubmix != null)
            {
                bool wantMuffle = _config.Enabled && _config.EnableBulkheadMuffling && !f.IsUnderwater;
                if (wantMuffle)
                {
                    float targetCut, targetGain;
                    OutdoorAmbientModel.ComputeTargetMuffle(
                        f.InRoom, f.InClosedCockpit, f.IsUnderwater,
                        true, _config.MufflingStrength,
                        out targetCut, out targetGain);
                    OutdoorAmbientModel.SmoothMuffle(
                        _ambientCutoffHz, _ambientGain,
                        targetCut, targetGain, (float)dt,
                        out _ambientCutoffHz, out _ambientGain);
                    _ambientSubmix.Apply(_ambientCutoffHz, _ambientGain * duckGain);
                }
                else
                {
                    _ambientCutoffHz = 20000f;
                    _ambientGain = 1f;
                    if (duckGain < 0.995f)
                        _ambientSubmix.Apply(20000f, duckGain);
                    else
                        _ambientSubmix.RestoreBypass();
                }
                AcousticsHarmonyPatches.UpdateTracked2DAmbientVoices(_ambientCutoffHz, _ambientGain * duckGain, f.IsUnderwater);
            }

            // Tier-1 Shooter: outdoor distant-tail FXReverb + terrain/canyon FXEcho slapback submixes
            bool outdoorAtmo = ShooterAcousticsModel.AllowsOutdoorTail(
                f.Environment, f.InRoom, f.InClosedCockpit, f.AmbientAirDensity);
            if (_config.Enabled && _config.EnableCanyonEcho)
            {
                ShooterAcousticsModel.ComputeCanyonEcho(
                    f.CanyonWallHits, 4, f.CanyonMeanWallDistM,
                    f.ScaledSpeedOfSoundMps, _config.EchoStrength, outdoorAtmo,
                    out _canyonFactor01, out _canyonEcho);
            }
            else
            {
                _canyonFactor01 = 0f;
                _canyonEcho = EchoSettings.Bypass;
            }

            bool wantTail = _config.Enabled && _config.EnableDistantTail && outdoorAtmo;
            float tailEnergy = _explosionTail.Step(dt, wantTail);
            if (_distantTail != null)
            {
                if (wantTail && !_distantTail.IsAttached) _distantTail.EnsureAttached();
                if (!_config.Enabled)
                {
                    if (_distantTail.IsAttached)
                        _distantTail.RestoreVanilla();
                }
                else if (wantTail)
                {
                    ReverbProfile tailProfile = ShooterAcousticsModel.ComputeOutdoorTailReverbProfile(
                        _canyonFactor01, f.AmbientAirDensity, f.WeatherHumidity01, _config.ReverbWetScale, tailEnergy);
                    _distantTail.Apply(tailProfile, _canyonEcho, duckGain, true, nowSec);
                }
                else if (_distantTail.IsAttached)
                {
                    _distantTail.Apply(ReverbProfile.Dry, EchoSettings.Bypass, duckGain, false, nowSec);
                }
            }

            for (int i = 0; i < n; i++)
            {
                PendingAcousticEvent ev = _drainScratch[i];
                _drainScratch[i] = default(PendingAcousticEvent);
                PlayEvent(ev);
            }

            if (_config.Enabled && _config.EnableHullGroaning)
            {
                HullStressInput input = new HullStressInput();
                input.OnGrid = f.OnGrid;
                input.IsLargeGrid = f.IsLargeGrid;
                input.GridMassKg = f.GridMassKg;
                input.GridVelocity = f.GridVelocity;
                input.HasPrevVelocity = _world.HasPrevGridVelocity;
                input.IsUnderwater = f.IsUnderwater;
                input.IsStaticGrid = f.IsStaticGrid;
                input.UnderwaterDepthM = f.UnderwaterDepthM;
                input.GravityG = f.GravityG;
                input.ExternalCrushRatio01 = 0f;
                input.AmbientAirDensity = f.AmbientAirDensity;
                input.RoomOxygen01 = f.RoomOxygen01;
                HullGroanTrigger trigger;
                _hull.Step(dt, nowSec, input, out trigger);
                if (trigger.Tier != HullGroanTier.None)
                    PlayOwnCue(HullGroanAudioBank.SelectGroanCue(trigger.Tier), f.CameraPos, trigger.Volume * _config.GroanVolumeScale, trigger.Pitch, true, 20000f);
            }

            HandlePreview(f);
        }

        internal void NotifyExplosionArrival(AcousticListenerFrame listener, float dist, float radius, bool onPlayerGrid)
        {
            if (!_config.Enabled) return;
            if (_config.EnableBlastDucking && (onPlayerGrid || listener.AmbientAirDensity > AcousticPhysics.VacuumAirDensity))
                _blastDucking.NotifyBlast(dist, radius, _config.BlastDuckingStrength);
            if (_config.EnableDistantTail && ShooterAcousticsModel.AllowsOutdoorTail(
                listener.Environment, listener.InRoom, listener.InClosedCockpit, listener.AmbientAirDensity))
                _explosionTail.NotifyArrival(dist, radius);
        }

        internal void TraceBlast(string phase, MySoundPair pair, AcousticListenerFrame listener, float dist, float delaySec)
        {
            if (!_config.TraceEnabled) return;
            try
            {
                var session = MySession.Static;
                bool realistic = session != null && session.Settings.RealisticSound;
                var data = pair != null && MyAudio.Static != null ? MyAudio.Static.GetCue(pair.SoundId) : null;
                float maxDist = data != null ? data.MaxDistance : 0f;
                float density = ShooterAcousticsModel.SpatialAirDensity(listener.AmbientAirDensity,
                    listener.RoomOxygen01, listener.InRoom || listener.InClosedCockpit);
                float cutoff = _config.EnableDistanceAirAbsorption && !listener.IsUnderwater
                    ? ShooterAcousticsModel.ComputeDistanceAirAbsorptionHz(dist, density, listener.WeatherHumidity01, _config.AirAbsorptionStrength)
                    : 20000f;
                float carry = _config.EnableDistanceAirAbsorption && !listener.IsUnderwater
                    && density > AcousticPhysics.VacuumAirDensity ? ShooterAcousticsModel.ComputeCarryGain(dist, maxDist) : 1f;
                DistantTailTier tier = !realistic && _config.EnableDistantTail && ShooterAcousticsModel.AllowsOutdoorTail(
                    listener.Environment, listener.InRoom, listener.InClosedCockpit, listener.AmbientAirDensity)
                    ? ShooterAcousticsModel.ClassifyDistanceTier(dist, DistantTailTier.Near, false, false, false, density)
                    : DistantTailTier.Near;
                Trace(phase, pair != null ? pair.GetCueName() : null, dist, listener.Environment, realistic,
                    cutoff, tier, delaySec, maxDist, carry, true);
            }
            catch { }
        }

        internal void Trace(string phase, string cue, float dist, AcousticEnvironment environment, bool realistic,
            float cutoff, DistantTailTier tier, float delaySec, float maxDist, float carry, bool chat)
        {
            Log(string.Format(CultureInfo.InvariantCulture,
                "trace {0} cue={1} distM={2:0.0} env={3} realistic={4} lpfHz={5:0} tier={6} delayMs={7:0} maxDist={8:0} carryGain={9:0.00}",
                phase, cue ?? "-", dist, environment, realistic, cutoff, tier, delaySec * 1000f, maxDist, carry));
            if (chat && MyAPIGateway.Utilities != null)
                MyAPIGateway.Utilities.ShowMessage("RevaleAcoustics", string.Format(CultureInfo.InvariantCulture,
                    "{0}: {1} at {2:0} m ({3:0} ms)", phase, cue ?? "blast", dist, delaySec * 1000f));
        }


        void HandlePreview(AcousticListenerFrame f)
        {
            AcousticsPreviewKind kind = _pendingPreview.Kind;
            if (kind == AcousticsPreviewKind.None) return;
            _pendingPreview.Kind = AcousticsPreviewKind.None;
            Vector3D pos = f.CameraPos;
            switch (kind)
            {
                case AcousticsPreviewKind.Groan:
                {
                    HullGroanTier tier = _pendingPreview.GroanTier != HullGroanTier.None
                        ? _pendingPreview.GroanTier
                        : HullGroanTier.HeavyGroan;
                    PlayOwnCue(HullGroanAudioBank.SelectGroanCue(tier), pos, 0.85f, 1f, true, 20000f);
                    break;
                }
                case AcousticsPreviewKind.Bone:
                    PlayOwnCue(HullGroanAudioBank.BoneThumpCue, pos, 0.9f, 1f, true, 360f);
                    break;
                case AcousticsPreviewKind.Delay:
                {
                    Vector3D emit = pos + new Vector3D(0.0, 0.0, 80.0);
                    float delay = AcousticPhysics.ComputeArrivalDelaySec(80f, f.ScaledSpeedOfSoundMps > 1f ? f.ScaledSpeedOfSoundMps : AcousticPhysics.DefaultMach1Mps);
                    PendingAcousticEvent ev = new PendingAcousticEvent();
                    ev.ReadyTimeSec = UnderwaterBridge.MonoSeconds() + Math.Max(0.35f, delay);
                    ev.WorldPos = emit;
                    ev.CueHash = HullGroanAudioBank.BoneThumpCue.GetHashCode();
                    ev.CueName = HullGroanAudioBank.BoneThumpCue;
                    ev.Volume = 0.8f;
                    ev.PitchScale = 1f;
                    ev.Kind = DelayedSoundKind.Explosion;
                    ev.Force2D = false;
                    ev.Active = true;
                    _delay.TryEnqueue(ev, UnderwaterBridge.MonoSeconds());
                    break;
                }
                case AcousticsPreviewKind.Blast:
                    _blastDucking.NotifyBlast(14f, 12f, _config.BlastDuckingStrength);
                    PlayOwnCue(HullGroanAudioBank.BoneThumpCue, pos, 0.95f, 0.72f, true, 520f);
                    break;
            }
        }

        void PlayEvent(PendingAcousticEvent ev)
        {
            if (string.IsNullOrEmpty(ev.CueName) || ev.Volume <= 0f) return;
            float pitch = ev.PitchScale > 0f ? ev.PitchScale : 1f;
            float cutoff = ev.CutoffHz > 0f ? ev.CutoffHz : 20000f;
            if (HullGroanAudioBank.IsAcousticsOwnCue(ev.CueName))
            {
                PlayOwnCue(ev.CueName, ev.WorldPos, ev.Volume, pitch, ev.Force2D, cutoff);
                return;
            }
            PlayPooled(ev.CueName, ev.WorldPos, ev.Volume, pitch, ev.Force2D, cutoff,
                ev.DelaySec, ev.ExplosionCue, ev.EntityId);
        }

        void PlayOwnCue(string cue, Vector3D pos, float volume, float pitch, bool force2D, float cutoffHz)
        {
            if (string.IsNullOrEmpty(cue)) return;
            if (!HullGroanAudioBank.EnsureRegistered(_assetRoot, _log)) return;
            PlayPooled(cue, pos, volume, pitch, force2D, cutoffHz);
        }

        void PlayPooled(string cue, Vector3D pos, float volume, float pitch, bool force2D, float cutoffHz,
            float delaySec = 0f, MySoundPair explosionCue = null, long hitEntityId = 0L)
        {
#if !ACOUSTICS_NO_GAME
            if (MyAudio.Static == null || MySandboxGame.Static == null) return;
            try
            {
                EnsureEmitterPool();
                int chosen = -1;
                int worstPriority = int.MaxValue;
                double oldestStart = double.MaxValue;
                double now = UnderwaterBridge.MonoSeconds();
                int newPriority = GetSoundPriority(cue, explosionCue);
                for (int i = 0; i < EmitterPoolSize; i++)
                {
                    int idx = (_emitterCursor + i) % EmitterPoolSize;
                    MyEntity3DSoundEmitter e = _emitterPool[idx];
                    if (e == null || !e.IsPlaying)
                    {
                        chosen = idx;
                        break;
                    }
                    int p = _emitterPriorities[idx];
                    double t = _emitterStartTimes[idx];
                    if (p < worstPriority || (p == worstPriority && t < oldestStart))
                    {
                        worstPriority = p;
                        oldestStart = t;
                        chosen = idx;
                    }
                }
                if (chosen < 0)
                {
                    chosen = _emitterCursor;
                }
                if (_emitterPool[chosen] != null && _emitterPool[chosen].IsPlaying)
                {
                    if (worstPriority > newPriority) return;
                    _emitterPool[chosen].StopSound(forced: true, cleanUp: true, cleanupSound: false);
                }
                _emitterPriorities[chosen] = newPriority;
                _emitterStartTimes[chosen] = now;
                _emitterCursor = (chosen + 1) % EmitterPoolSize;

                MyEntity3DSoundEmitter emitter = _emitterPool[chosen];
                MySoundPair pair = explosionCue ?? _soundPairPool[chosen];
                if (explosionCue == null) pair.Init(cue, useLog: false);
                MyEntity hit = null;
                if (explosionCue != null && hitEntityId != 0L
                    && (!MyEntities.TryGetEntityById(hitEntityId, out hit) || hit == null || !hit.InScene || hit.Closed || hit.MarkedForClose))
                    hit = null;
                emitter.Entity = hit;
                emitter.SetPosition(pos);
                float gain = volume < 0f ? 0f : (volume > 2f ? 2f : volume);
                emitter.VolumeMultiplier = gain;
                bool prev = AcousticsHarmonyPatches.BypassDelay;
                float prevDelay = AcousticsHarmonyPatches.ReplayDelaySec;
                AcousticsHarmonyPatches.BypassDelay = true;
                AcousticsHarmonyPatches.ReplayDelaySec = delaySec;
                try
                {
                    emitter.PlaySound(pair, stopPrevious: true, skipIntro: false, force2D: force2D,
                        alwaysHearOnRealistic: explosionCue == null, forcePlaySound: explosionCue != null);
                }
                finally
                {
                    AcousticsHarmonyPatches.BypassDelay = prev;
                    AcousticsHarmonyPatches.ReplayDelaySec = prevDelay;
                }
                emitter.VolumeMultiplier = gain;
                if (emitter.Sound != null)
                {
                    if (explosionCue == null) emitter.Sound.FrequencyRatio = pitch;
                    if (cutoffHz > 0f && cutoffHz < 18000f && (_world == null || !_world.IsUnderwaterVolatile))
                        AcousticsHarmonyPatches.TryApplyOneShotLowPass(emitter.Sound, cutoffHz);
                }
            }
            catch (Exception ex)
            {
                Log("PlayPooled failed: " + ex.Message);
            }
#endif
        }

#if !ACOUSTICS_NO_GAME
        static int GetSoundPriority(string cue, MySoundPair explosionCue)
        {
            if (explosionCue != null) return 2; // Explosion highest priority
            if (string.IsNullOrEmpty(cue)) return 0;
            if (cue.IndexOf("Explosion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Blast", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Detonat", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Boom", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Grenade", StringComparison.OrdinalIgnoreCase) >= 0)
                return 2;
            if (cue.IndexOf("Collision", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Impact", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Hit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Thump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Groan", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cue.IndexOf("Crush", StringComparison.OrdinalIgnoreCase) >= 0)
                return 1; // Collision
            return 0; // WeaponShot lowest, can be evicted by higher priority sounds
        }

        void EnsureEmitterPool()
        {
            if (_emitterPool != null) return;
            _emitterPool = new MyEntity3DSoundEmitter[EmitterPoolSize];
            _soundPairPool = new MySoundPair[EmitterPoolSize];
            _emitterPriorities = new int[EmitterPoolSize];
            _emitterStartTimes = new double[EmitterPoolSize];
            for (int i = 0; i < EmitterPoolSize; i++)
            {
                MyEntity3DSoundEmitter e = new MyEntity3DSoundEmitter(null);
                e.CanPlayLoopSounds = false;
                _emitterPool[i] = e;
                _soundPairPool[i] = new MySoundPair();
                _emitterPriorities[i] = -1;
                _emitterStartTimes[i] = 0.0;
            }
        }

        void StopEmitters()
        {
            if (_emitterPool == null) return;
            for (int i = 0; i < _emitterPool.Length; i++)
            {
                MyEntity3DSoundEmitter e = _emitterPool[i];
                if (e == null) continue;
                try
                {
                    if (e.IsPlaying || e.Sound != null)
                        e.StopSound(forced: true, cleanUp: true, cleanupSound: true);
                }
                catch { }
                _emitterPriorities[i] = -1;
                _emitterStartTimes[i] = 0.0;
            }
        }
#endif

        void AttachChat()
        {
            if (_chatHooked || _isDedicated || MyAPIGateway.Utilities == null) return;
            MyAPIGateway.Utilities.MessageEntered += OnChatMessage;
            _chatHooked = true;
        }

        void DetachChat()
        {
            if (!_chatHooked) return;
            try
            {
                if (MyAPIGateway.Utilities != null)
                    MyAPIGateway.Utilities.MessageEntered -= OnChatMessage;
            }
            catch { }
            _chatHooked = false;
        }

        void OnChatMessage(string messageText, ref bool sendToOthers)
        {
            string trimmed = messageText == null ? string.Empty : messageText.Trim();
            bool isRaCmd = trimmed.Equals("/ra", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("/ra ", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("/revaleacoustics", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("/revaleacoustics ", StringComparison.OrdinalIgnoreCase);
            if (!isRaCmd)
                return;
            AcousticsStatusInfo status = BuildStatus();
            string reply;
            bool changed;
            AcousticsPreviewRequest preview;
            if (!AcousticsChatCommands.TryHandle(messageText, _config, status, out reply, out changed, out preview))
                return;
            sendToOthers = false;
            if (preview.Kind != AcousticsPreviewKind.None)
                _pendingPreview = preview;
            if (changed)
                SaveConfigSafe();
            Log("CMD '" + messageText + "' -> " + reply);
            try
            {
                if (MyAPIGateway.Utilities != null && !string.IsNullOrEmpty(reply))
                    MyAPIGateway.Utilities.ShowMessage("RevaleAcoustics", reply);
            }
            catch { }
        }

        AcousticsStatusInfo BuildStatus()
        {
            AcousticsStatusInfo s = new AcousticsStatusInfo();
            s.PluginActive = IsActive;
            s.HarmonyPatched = AcousticsHarmonyPatches.IsInstalled;
            s.ReverbSubmixLive = _reverb != null && _reverb.IsAttached && _reverb.CurrentWetGain > 0f;
            s.WavBankReady = false;
            try
            {
                int dummy;
                string p = HullGroanAudioBank.ResolveWavPath(_assetRoot, HullGroanAudioBank.WavFileNames[0]);
                s.WavBankReady = p != null && HullGroanAudioBank.IsValidAcousticsWav(p, out dummy);
            }
            catch { }
            AcousticListenerFrame f = _world != null ? _world.Current : default(AcousticListenerFrame);
            s.Environment = f.Environment;
            s.CEffMps = f.ScaledSpeedOfSoundMps;
            s.RoomVolumeM3 = f.RoomVolumeM3;
            s.OnGrid = f.OnGrid;
            s.RoomSource = f.RoomSource;
            s.ActiveMuffledVoices = AcousticsHarmonyPatches.GetActiveMuffledCount();
            s.Apply3DCount = System.Threading.Interlocked.Read(ref AcousticsHarmonyPatches.Apply3DCount);
            s.MuffledApplyCount = System.Threading.Interlocked.Read(ref AcousticsHarmonyPatches.MuffledApplyCount);
            s.WallOccludedCount = System.Threading.Interlocked.Read(ref AcousticsHarmonyPatches.WallOccludedCount);
            s.Underwater = f.IsUnderwater;
            s.HullStress01 = _hull.CurrentStress01;
            s.DelayQueueActive = _delay.ActiveCount;
            s.DelayEnqueued = _delay.EnqueuedCount;
            s.DelayPlayed = _delay.PlayedCount;
            s.DelayCoalesced = _delay.CoalescedCount;
            s.DelayDropped = _delay.DroppedCount;
            s.PerfSummary = _probe.FormatSummary();
            s.WaterVoicesTracked = (_ambientSubmix != null ? _ambientSubmix.ActiveRoutedCount : 0) + AcousticsHarmonyPatches.GetActive2DAmbientCount();
            s.WaterMuffled = _ambientGain < 0.99f || _ambientCutoffHz < 18000f;
            s.MidTailVoices = _distantTail != null ? _distantTail.MidRoutedCount : 0;
            s.FarTailVoices = _distantTail != null ? _distantTail.FarRoutedCount : 0;
            s.TailSubmixLive = _distantTail != null && _distantTail.IsAttached;
            s.EchoActive = _distantTail != null && _distantTail.IsEchoActive;
            s.EchoDelayMs = _distantTail != null ? _distantTail.CurrentEchoDelayMs : 0f;
            s.CanyonFactor01 = _canyonFactor01;
            s.WeatherHumidity01 = f.WeatherHumidity01;
            s.BlastDuckGain = _blastDucking.CurrentDuckGain;
            s.AirAbsorbedCount = System.Threading.Interlocked.Read(ref AcousticsHarmonyPatches.AirAbsorbedCount);
            s.ConeShapedCount = System.Threading.Interlocked.Read(ref AcousticsHarmonyPatches.ConeShapedCount);
            s.BlastDuckCount = System.Threading.Interlocked.Read(ref AcousticsHarmonyPatches.BlastDuckCount);
            return s;
        }

        void SaveConfigSafe()
        {
            try
            {
                if (!string.IsNullOrEmpty(_configPath) && _config != null)
                    _config.Save(_configPath);
            }
            catch (Exception ex)
            {
                Log("config save failed: " + ex.Message);
            }
        }

        void OnSessionUnloaded()
        {
            DetachChat();
            _hookedSession = null;
            _delay.Clear();
            Array.Clear(_drainScratch, 0, _drainScratch.Length);
            _hull.Reset();
            _blastDucking.Reset();
            _explosionTail.Step(0, false);
            _config.TraceEnabled = false;
            _smoothedReverb = ReverbProfile.Dry;
            _canyonFactor01 = 0f;
            _canyonEcho = EchoSettings.Bypass;
            // Always restore Revale-owned filters on session teardown before clearing FilterTable.
            try { AcousticsHarmonyPatches.UpdateTracked2DAmbientVoices(20000f, 1f, false); } catch { }
            AcousticsHarmonyPatches.ClearFilterTable();
            HullGroanAudioBank.ResetRegistrationState();
            EnclosureBridge.ResetCache();
            if (_world != null) _world.Reset();
            StopEmitters();
            _emitterPool = null;
            _soundPairPool = null;
            _emitterPriorities = null;
            _emitterStartTimes = null;
            if (_reverb != null && !_isDedicated)
            {
                try { _reverb.RestoreVanilla(); } catch { }
                _vanillaRestored = true;
            }
            if (_ambientSubmix != null)
            {
                try { _ambientSubmix.ClearTrackedVoices(); } catch { }
            }
            if (_distantTail != null)
            {
                try { _distantTail.ClearTrackedVoices(); } catch { }
            }
            _ambientCutoffHz = 20000f;
            _ambientGain = 1f;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_isDedicated)
            {
                if (ReferenceEquals(Instance, this)) Instance = null;
                return;
            }

            try { OnSessionUnloaded(); } catch { }
            if (_sessionUnloadingHooked)
            {
                try { MySession.OnUnloading -= OnSessionUnloaded; } catch { }
                _sessionUnloadingHooked = false;
            }
            try
            {
                if (_harmony != null)
                    AcousticsHarmonyPatches.Uninstall(_harmony);
            }
            catch { }
            _harmony = null;
            if (_reverb != null)
            {
                try { _reverb.Dispose(); } catch { }
                _reverb = null;
            }
            if (_ambientSubmix != null)
            {
                try { _ambientSubmix.Dispose(); } catch { }
                _ambientSubmix = null;
            }
            if (_distantTail != null)
            {
                try { _distantTail.Dispose(); } catch { }
                _distantTail = null;
            }
            StopEmitters();
            _emitterPool = null;
            _soundPairPool = null;
            _emitterPriorities = null;
            _emitterStartTimes = null;
            if (ReferenceEquals(Instance, this)) Instance = null;
        }

        void Log(string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message;
            try
            {
                if (!string.IsNullOrEmpty(_logPath))
                    File.AppendAllText(_logPath, line + Environment.NewLine);
            }
            catch { }
            try
            {
                if (MyLog.Default != null)
                    MyLog.Default.WriteLine("[RevaleAcoustics] " + message);
            }
            catch { }
        }
    }
}
#endif
