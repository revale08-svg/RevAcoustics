#if !ACOUSTICS_NO_GAME
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Utils;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using SharpDX.XAudio2;
using VRage.Audio;
using VRage.Data.Audio;
using VRage.Game.Entity;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace Revale.Acoustics
{
    /// <summary>
    /// Fail-closed Harmony hooks for Doppler, bulkhead muffling, speed-of-sound delay, and bone conduction.
    /// Never patches MySourceVoice.SetVolume. Yields LPF to Tidewright while underwater.
    /// Zero per-call reflection/boxing on 60 Hz hot paths (IMySourceVoice + compiled getter delegates).
    /// </summary>
    public static class AcousticsHarmonyPatches
    {
        public const int FilterTableSize = 128;
        const BindingFlags InstAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags StatAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const float GunDelayMinDistM = 45f;
        const float ContactImpulseSpeed = 4.0f;
        const float ContactBoneSpeed = 2.5f;
        const float BlastGridMul = 2.5f;
        const int Active2DAmbientTableSize = 16;

        struct Active2DAmbientEntry
        {
            public SourceVoice Voice;
            public long Key;
            public int SrcChannels;
            public int DstChannels;
            public int VoiceRate;
            public float LastGain;
            public float LastFreq;
            public bool Occupied;
        }

        struct VoiceFilterEntry
        {
            public long Key;
            public float Bt5FilterFreq;
            public FilterType Type;
            public bool ModifiedByBt5;
            public bool Occupied;
        }

        [ThreadStatic]
        static bool _bypassDelay;
        [ThreadStatic]
        internal static float ReplayDelaySec;

        static readonly object FilterLock = new object();
        // Dedicated lock for main-thread output matrix writes; NEVER acquired by OnStopPlayingPrefix (native BufferEnd thread).
        static readonly object MatrixLock = new object();
        // Serializes UpdateTracked2DAmbientVoices scratch arrays across Update vs OnSessionUnloaded/Uninstall; NEVER acquired by OnStopPlayingPrefix.
        static readonly object AmbientUpdateLock = new object();
        static readonly VoiceFilterEntry[] FilterTable = new VoiceFilterEntry[FilterTableSize];
        // Protected exclusively by MatrixLock; never touch from native BufferEnd callbacks.
        static readonly float[] MatrixScratch = new float[16];
        static readonly List<KeyValuePair<MethodBase, MethodInfo>> Installed = new List<KeyValuePair<MethodBase, MethodInfo>>(12);
        static readonly Active2DAmbientEntry[] Active2DAmbientTable = new Active2DAmbientEntry[Active2DAmbientTableSize];
        static readonly Active2DAmbientEntry[] AmbientSnapshotScratch = new Active2DAmbientEntry[Active2DAmbientTableSize];
        static readonly byte[] AmbientPruneScratch = new byte[Active2DAmbientTableSize];
        static readonly sbyte[] AmbientFilterActionScratch = new sbyte[Active2DAmbientTableSize];
        static readonly float[] AmbientFreqScratch = new float[Active2DAmbientTableSize];
        static volatile int _active2DAmbientCount;

        static Action<string> _log;
        static Func<object, MyExplosionInfo> _getExplosionInfo;
        static Func<object, BoundingSphereD> _getExplosionSphere;
        static Func<object, SourceVoice> _getVoice;
        static Func<object, IMy3DSoundEmitter> _getEmitter;
        static Func<object, object> _getDspSettings;
        static Func<object, float[]> _getMatrixCoeffs;
        static bool _reflectReady;
        static readonly object ReflectLock = new object();
        static Func<object, int> _getInputChannelCount;

        public static bool Apply3DPatched;
        public static bool UpdateFilterPatched;
        public static bool OnStopPlayingPatched;
        public static bool ExplosionPlaySoundPatched;
        public static bool StartShootSoundPatched;
        public static bool GetSoundBufferedPatched;
        public static bool PlaySound2DPatched;
        public static bool PlayContactSoundPatched;
        public static bool IsInstalled;
        public static long DopplerActiveCount;
        public static long Apply3DCount;
        public static long MuffledApplyCount;
        public static long WallOccludedCount;
        public static long AirAbsorbedCount;
        public static long ConeShapedCount;
        public static long BlastDuckCount;
        static int _loggedApply3DError;

        public static bool BypassDelay
        {
            get { return _bypassDelay; }
            set { _bypassDelay = value; }
        }

        public static void Install(Harmony harmony, Action<string> log)
        {
            _log = log;
            if (harmony == null) return;
            if (IsInstalled) return;

            Apply3DPatched = false;
            UpdateFilterPatched = false;
            OnStopPlayingPatched = false;
            ExplosionPlaySoundPatched = false;
            StartShootSoundPatched = false;
            PlayContactSoundPatched = false;
            GetSoundBufferedPatched = false;
            PlaySound2DPatched = false;
            EnsureReflection();

            Type self = typeof(AcousticsHarmonyPatches);
            Assembly audioAsm = typeof(MyXAudio2).Assembly;
            Assembly gameAsm = typeof(MyAudioComponent).Assembly;

            MethodInfo apply3d = typeof(MyXAudio2).GetMethod("Apply3D", InstAll);
            Apply3DPatched = TryPatch(harmony, apply3d, null, self.GetMethod("Apply3DPostfix", StatAll), "MyXAudio2.Apply3D");

            Type effectType = audioAsm.GetType("VRage.Audio.MyEffectInstance");
            MethodInfo composeEffect = self.GetMethod(nameof(ComposeEffectFilterTranspiler), StatAll);
            UpdateFilterPatched = effectType != null
                && TryPatch(harmony, effectType.GetMethod("UpdateFilter", StatAll), null, null, "MyEffectInstance.UpdateFilter", composeEffect)
                & TryPatch(harmony, effectType.GetMethod("Update", InstAll), null, null, "MyEffectInstance.Update", composeEffect)
                & TryPatch(harmony, effectType.GetMethod("EffectFinished", InstAll), null, null, "MyEffectInstance.EffectFinished", composeEffect);

            Type poolType = audioAsm.GetType("VRage.Audio.MySourceVoicePool");
            MethodInfo onStop = poolType != null ? poolType.GetMethod("OnStopPlaying", InstAll) : null;
            OnStopPlayingPatched = TryPatch(harmony, onStop, self.GetMethod("OnStopPlayingPrefix", StatAll), null, "MySourceVoicePool.OnStopPlaying");

            Type explosionType = gameAsm.GetType("Sandbox.Game.MyExplosion");
            if (explosionType != null)
            {
                _getExplosionInfo = CompiledField.Getter<MyExplosionInfo>(explosionType.GetField("m_explosionInfo", InstAll));
                _getExplosionSphere = CompiledField.Getter<BoundingSphereD>(explosionType.GetField("m_explosionSphere", InstAll));
            }
            MethodInfo playSound = explosionType != null ? explosionType.GetMethod("PlaySound", InstAll, null, Type.EmptyTypes, null) : null;
            ExplosionPlaySoundPatched = TryPatch(harmony, playSound, self.GetMethod("ExplosionPlaySoundPrefix", StatAll), null, "MyExplosion.PlaySound");

            MethodInfo startShoot = typeof(MyGunBase).GetMethod("StartShootSound", InstAll, null, new[] { typeof(MyEntity3DSoundEmitter), typeof(bool) }, null);
            StartShootSoundPatched = TryPatch(harmony, startShoot, self.GetMethod("StartShootSoundPrefix", StatAll), null, "MyGunBase.StartShootSound");

            MethodInfo playContact = typeof(MyAudioComponent).GetMethod(
                "PlayContactSound",
                StatAll,
                null,
                new[]
                {
                    typeof(long), typeof(MyStringId), typeof(Vector3D), typeof(MyStringHash), typeof(MyStringHash),
                    typeof(float), typeof(Func<bool>), typeof(MyEntity), typeof(float)
                },
                null);
            PlayContactSoundPatched = TryPatch(harmony, playContact, self.GetMethod("PlayContactSoundPrefix", StatAll), null, "MyAudioComponent.PlayContactSound");

            // Water audio: buffered 2D emitters (HopelessWater / HopelessHydro / RevaleTidewright)
            Type iMyAudio = typeof(IMyAudio);
            MethodInfo getSound = null;
            if (iMyAudio != null)
            {
                InterfaceMapping map = default(InterfaceMapping);
                try { map = typeof(MyXAudio2).GetInterfaceMap(iMyAudio); } catch { }
                if (map.InterfaceMethods != null)
                {
                    for (int i = 0; i < map.InterfaceMethods.Length; i++)
                    {
                        MethodInfo im = map.InterfaceMethods[i];
                        if (im.Name == "GetSound")
                        {
                            ParameterInfo[] ps = im.GetParameters();
                            if (ps.Length == 2 && ps[0].ParameterType == typeof(IMy3DSoundEmitter)
                                && ps[1].ParameterType == typeof(MySoundDimensions))
                            {
                                getSound = map.TargetMethods[i];
                                break;
                            }
                        }
                    }
                }
            }
            GetSoundBufferedPatched = TryPatch(harmony, getSound, null, self.GetMethod("GetSoundBufferedPostfix", StatAll), "IMyAudio.GetSound");

            // Water audio: Jakaria 2D cues (JBeach, etc.)
            MethodInfo playSoundPriv = typeof(MyXAudio2).GetMethod("PlaySound", InstAll, null,
                new[] { typeof(MyCueId), typeof(IMy3DSoundEmitter), typeof(MySoundDimensions),
                        typeof(bool), typeof(bool), typeof(bool) }, null);
            PlaySound2DPatched = TryPatch(harmony, playSoundPriv, null, self.GetMethod("PlaySound2DPostfix", StatAll), "MyXAudio2.PlaySound");

            IsInstalled = Installed.Count > 0;
            Log("installed Apply3D=" + Apply3DPatched
                + " UpdateFilter=" + UpdateFilterPatched
                + " OnStopPlaying=" + OnStopPlayingPatched
                + " ExplosionPlaySound=" + ExplosionPlaySoundPatched
                + " StartShootSound=" + StartShootSoundPatched
                + " PlayContactSound=" + PlayContactSoundPatched
                + " GetSoundBuffered=" + GetSoundBufferedPatched
                + " PlaySound2D=" + PlaySound2DPatched);
        }

        public static void Uninstall(Harmony harmony)
        {
            try { UpdateTracked2DAmbientVoices(20000f, 1f, false); } catch { }

            if (harmony != null)
            {
                for (int i = Installed.Count - 1; i >= 0; i--)
                {
                    try { harmony.Unpatch(Installed[i].Key, Installed[i].Value); }
                    catch { }
                }
            }
            Installed.Clear();
            _log = null;
            ClearFilterTable();
            IsInstalled = false;
            Apply3DPatched = false;
            UpdateFilterPatched = false;
            OnStopPlayingPatched = false;
            ExplosionPlaySoundPatched = false;
            StartShootSoundPatched = false;
            PlayContactSoundPatched = false;
            GetSoundBufferedPatched = false;
            PlaySound2DPatched = false;
        }

        public static void ClearFilterTable()
        {
            lock (FilterLock)
            {
                for (int i = 0; i < FilterTableSize; i++)
                    FilterTable[i] = new VoiceFilterEntry();
            }
            Clear2DAmbientTable();
        }

        public static int GetActiveMuffledCount()
        {
            int count = 0;
            lock (FilterLock)
            {
                for (int i = 0; i < FilterTableSize; i++)
                {
                    if (FilterTable[i].Occupied && FilterTable[i].ModifiedByBt5)
                        count++;
                }
            }
            return count;
        }

        static bool VoiceHasFilter(SourceVoice voice)
        {
            try
            {
                return (voice.VoiceDetails.CreationFlags & VoiceFlags.UseFilter) != 0;
            }
            catch
            {
                return false;
            }
        }

        static float ReadVoiceSampleRate(SourceVoice voice)
        {
            try
            {
                int sr = voice.VoiceDetails.InputSampleRate;
                if (sr >= 8000 && sr <= 192000) return sr;
            }
            catch
            {
            }
            return RoomReverbModel.DefaultSampleRate;
        }

        /// <summary>
        /// Applies a low-pass cutoff (e.g. bone-conduction distance rolloff 420..210 Hz) to a freshly started
        /// one-shot voice and tracks it in FilterTable so OnStopPlaying resets it cleanly when pooled.
        /// </summary>
        public static void TryApplyOneShotLowPass(IMySourceVoice managedVoice, float cutoffHz)
        {
            try
            {
                if (managedVoice == null || cutoffHz <= 0f || cutoffHz >= 18000f) return;
                EnsureReflection();
                SourceVoice voice = VoiceOf(managedVoice);
                if (!VoiceOk(voice) || !VoiceHasFilter(voice)) return;
                float xFreq = RoomReverbModel.HzToXAudio2FilterFreq(cutoffHz, ReadVoiceSampleRate(voice));
                if (xFreq >= 0.999f) return;
                voice.SetFilterParameters(new FilterParameters
                {
                    Type = FilterType.LowPassFilter,
                    Frequency = xFreq,
                    OneOverQ = 0.85f
                });
                StoreFilter(VoiceKey(voice), xFreq, true);
            }
            catch
            {
            }
        }

        static void EnsureReflection()
        {
            if (Volatile.Read(ref _reflectReady)) return;
            lock (ReflectLock)
            {
                if (_reflectReady) return;
                try { BuildReflection(); }
                finally { Volatile.Write(ref _reflectReady, true); } // published only after all getters are assigned
            }
        }

        static void BuildReflection()
        {
            Assembly audioAsm = typeof(MyXAudio2).Assembly;
            FieldInfo fiDsp = typeof(MyXAudio2).GetField("m_dspSettings", InstAll);
            _getDspSettings = CompiledField.Getter<object>(fiDsp);
            if (fiDsp != null)
            {
                FieldInfo fiMat = fiDsp.FieldType.GetField("MatrixCoefficients", BindingFlags.Instance | BindingFlags.Public);
                _getMatrixCoeffs = CompiledField.Getter<float[]>(fiMat);
            }

            Type svType = audioAsm.GetType("VRage.Audio.MySourceVoice");
            if (svType != null)
            {
                PropertyInfo piVoice = svType.GetProperty("Voice", InstAll);
                FieldInfo fiEmitter = svType.GetField("Emitter", InstAll);
                _getVoice = CompilePropertyGetter<SourceVoice>(svType, piVoice);
                _getEmitter = CompiledField.Getter<IMy3DSoundEmitter>(fiEmitter);
            }

            FieldInfo fiInputCh = typeof(MyXAudio2).GetField("m_inputChannelCount", InstAll);
            if (fiInputCh != null)
                _getInputChannelCount = CompiledField.Getter<int>(fiInputCh);
        }

        static Func<object, T> CompilePropertyGetter<T>(Type ownerType, PropertyInfo pi)
        {
            if (ownerType == null || pi == null) return null;
            try
            {
                ParameterExpression obj = Expression.Parameter(typeof(object), "o");
                UnaryExpression cast = Expression.Convert(obj, ownerType);
                MemberExpression prop = Expression.Property(cast, pi);
                Expression body = prop.Type == typeof(T) ? (Expression)prop : Expression.Convert(prop, typeof(T));
                return Expression.Lambda<Func<object, T>>(body, obj).Compile();
            }
            catch
            {
                return null;
            }
        }

        static bool TryPatch(Harmony h, MethodBase target, MethodInfo prefix, MethodInfo postfix, string label, MethodInfo transpiler = null)
        {
            if (target == null)
            {
                Log("missing target: " + label);
                return false;
            }
            try
            {
                h.Patch(target,
                    prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix != null ? new HarmonyMethod(postfix) : null,
                    transpiler != null ? new HarmonyMethod(transpiler) : null);
                if (prefix != null) Installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, prefix));
                if (postfix != null) Installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, postfix));
                if (transpiler != null) Installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, transpiler));
                return true;
            }
            catch (Exception ex)
            {
                Log("patch failed " + label + ": " + ex.Message);
                return false;
            }
        }

        static Plugin Host()
        {
            return Plugin.Instance;
        }

        static bool PluginLive(out Plugin plugin, out AcousticsConfig cfg, out AcousticListenerFrame listener)
        {
            plugin = Host();
            cfg = null;
            listener = default(AcousticListenerFrame);
            if (plugin == null || !plugin.IsActive) return false;
            cfg = plugin.Config;
            if (cfg == null || !cfg.Enabled) return false;
            AcousticWorldReader reader = plugin.World;
            if (reader == null) return false;
            listener = reader.Current;
            return true;
        }

        static string CueNameFromManaged(object managedVoice)
        {
            IMySourceVoice sv = managedVoice as IMySourceVoice;
            if (sv == null) return null;
            MyCueId id = sv.CueEnum;
            return id.IsNull ? null : id.Hash.String;
        }

        static SourceVoice VoiceOf(object managedVoice)
        {
            if (managedVoice == null || _getVoice == null) return null;
            try { return _getVoice(managedVoice); }
            catch { return null; }
        }

        static IMy3DSoundEmitter EmitterOf(object managedVoice)
        {
            if (managedVoice == null || _getEmitter == null) return null;
            try { return _getEmitter(managedVoice); }
            catch { return null; }
        }

        static bool VoiceOk(SourceVoice v)
        {
            try { return v != null && !v.IsDisposed && v.NativePointer != IntPtr.Zero; }
            catch { return false; }
        }

        static long VoiceKey(SourceVoice v)
        {
            return v.NativePointer.ToInt64();
        }

        static int ProbeIndex(long key)
        {
            int h = (int)(key ^ (key >> 32));
            return (h & (FilterTableSize - 1));
        }

        static void StoreFilter(long key, float freq, bool modified, FilterType type = FilterType.LowPassFilter)
        {
            lock (FilterLock)
                StoreFilterLocked(key, freq, modified, type);
        }

        static bool TryGetFilter(long key, out float freq, out FilterType type)
        {
            freq = 1f;
            type = FilterType.LowPassFilter;
            lock (FilterLock)
            {
                int start = ProbeIndex(key);
                for (int n = 0; n < FilterTableSize; n++)
                {
                    int i = (start + n) & (FilterTableSize - 1);
                    if (!FilterTable[i].Occupied) return false;
                    if (FilterTable[i].Key != key) continue;
                    freq = FilterTable[i].Bt5FilterFreq;
                    type = FilterTable[i].Type;
                    return FilterTable[i].ModifiedByBt5;
                }
            }
            return false;
        }

        static bool RemoveFilter(long key, out bool modified)
        {
            modified = false;
            lock (FilterLock)
            {
                const int mask = FilterTableSize - 1;
                int start = ProbeIndex(key);
                int hole = -1;
                for (int n = 0; n < FilterTableSize; n++)
                {
                    int i = (start + n) & mask;
                    if (!FilterTable[i].Occupied) return false;
                    if (FilterTable[i].Key == key)
                    {
                        modified = FilterTable[i].ModifiedByBt5;
                        hole = i;
                        break;
                    }
                }
                if (hole < 0) return false;

                // Open-addressing back-shift deletion so probe chains stay intact without tombstones.
                int cur = (hole + 1) & mask;
                while (FilterTable[cur].Occupied)
                {
                    int ideal = ProbeIndex(FilterTable[cur].Key);
                    int distFromIdeal = (cur - ideal) & mask;
                    int holeFromIdeal = (hole - ideal) & mask;
                    if (holeFromIdeal < distFromIdeal)
                    {
                        FilterTable[hole] = FilterTable[cur];
                        hole = cur;
                    }
                    cur = (cur + 1) & mask;
                    if (cur == start) break;
                }
                FilterTable[hole] = new VoiceFilterEntry();
                return true;
            }
        }

        static void ResetVoiceFilterIfModified(SourceVoice voice, bool isUnderwater)
        {
            if (isUnderwater || !VoiceOk(voice)) return;
            bool wasMod;
            if (RemoveFilter(VoiceKey(voice), out wasMod) && wasMod)
            {
                voice.SetFilterParameters(new FilterParameters
                {
                    Type = FilterType.LowPassFilter,
                    Frequency = 1f,
                    OneOverQ = 1f
                });
            }
        }

        // ------------------------------------------------------------------ 2D ambient table helpers

        static void Clear2DAmbientTable()
        {
            lock (FilterLock)
            {
                for (int i = 0; i < Active2DAmbientTableSize; i++)
                    Active2DAmbientTable[i] = default(Active2DAmbientEntry);
                _active2DAmbientCount = 0;
            }
        }

        public static int GetActive2DAmbientCount()
        {
            return _active2DAmbientCount;
        }

        static void StoreFilterLocked(long key, float freq, bool modified, FilterType type = FilterType.LowPassFilter)
        {
            int start = ProbeIndex(key);
            for (int n = 0; n < FilterTableSize; n++)
            {
                int i = (start + n) & (FilterTableSize - 1);
                if (!FilterTable[i].Occupied)
                {
                    FilterTable[i].Occupied = true;
                    FilterTable[i].Key = key;
                    FilterTable[i].Bt5FilterFreq = freq;
                    FilterTable[i].Type = type;
                    FilterTable[i].ModifiedByBt5 = modified;
                    return;
                }
                if (FilterTable[i].Key == key)
                {
                    FilterTable[i].Bt5FilterFreq = freq;
                    FilterTable[i].Type = type;
                    FilterTable[i].ModifiedByBt5 = modified;
                    return;
                }
            }
        }

        static bool RemoveFilterLocked(long key, out bool modified)
        {
            modified = false;
            const int mask = FilterTableSize - 1;
            int start = ProbeIndex(key);
            int hole = -1;
            for (int n = 0; n < FilterTableSize; n++)
            {
                int i = (start + n) & mask;
                if (!FilterTable[i].Occupied) return false;
                if (FilterTable[i].Key == key)
                {
                    modified = FilterTable[i].ModifiedByBt5;
                    hole = i;
                    break;
                }
            }
            if (hole < 0) return false;

            // Open-addressing back-shift deletion so probe chains stay intact without tombstones.
            int cur = (hole + 1) & mask;
            while (FilterTable[cur].Occupied)
            {
                int ideal = ProbeIndex(FilterTable[cur].Key);
                int distFromIdeal = (cur - ideal) & mask;
                int holeFromIdeal = (hole - ideal) & mask;
                if (holeFromIdeal < distFromIdeal)
                {
                    FilterTable[hole] = FilterTable[cur];
                    hole = cur;
                }
                cur = (cur + 1) & mask;
                if (cur == start) break;
            }
            FilterTable[hole] = new VoiceFilterEntry();
            return true;
        }

        static void Remove2DAmbientByKeyLocked(long key)
        {
            if (_active2DAmbientCount == 0) return;
            for (int i = 0; i < Active2DAmbientTableSize; i++)
            {
                if (Active2DAmbientTable[i].Occupied && Active2DAmbientTable[i].Key == key)
                {
                    Active2DAmbientTable[i] = default(Active2DAmbientEntry);
                    _active2DAmbientCount--;
                    return;
                }
            }
        }

        /// <summary>
        /// Updates all tracked 2D ambient voices with the current muffle parameters.
        /// Zero-alloc snapshot pattern: never invokes XAudio2 COM calls while holding FilterLock
        /// (prevents AB-BA lock inversion against OnStopPlayingPrefix on native BufferEnd thread).
        /// </summary>
        public static void UpdateTracked2DAmbientVoices(float cutoffHz, float gain, bool isUnderwater)
        {
            if (_active2DAmbientCount == 0) return;

            lock (AmbientUpdateLock)
            {
                int snapCount = 0;
                lock (FilterLock)
                {
                    for (int i = 0; i < Active2DAmbientTableSize; i++)
                    {
                        if (!Active2DAmbientTable[i].Occupied) continue;
                        AmbientSnapshotScratch[snapCount] = Active2DAmbientTable[i];
                        AmbientPruneScratch[snapCount] = 0;
                        AmbientFilterActionScratch[snapCount] = 0;
                        AmbientFreqScratch[snapCount] = 1f;
                        snapCount++;
                    }
                }
                for (int c = snapCount; c < Active2DAmbientTableSize; c++)
                    AmbientSnapshotScratch[c] = default(Active2DAmbientEntry);
                if (snapCount == 0) return;

                float g = gain < 0.05f ? 0.05f : (gain > 1f ? 1f : gain);
                for (int s = 0; s < snapCount; s++)
                {
                    Active2DAmbientEntry e = AmbientSnapshotScratch[s];
                    SourceVoice v = e.Voice;
                    if (!VoiceOk(v))
                    {
                        AmbientPruneScratch[s] = 1;
                        continue;
                    }
                    try
                    {
                        if (v.State.BuffersQueued == 0)
                        {
                            AmbientPruneScratch[s] = 1;
                            continue;
                        }
                    }
                    catch
                    {
                        AmbientPruneScratch[s] = 1;
                        continue;
                    }

                    float gDiff = g - e.LastGain;
                    if (gDiff < 0f) gDiff = -gDiff;
                    if (gDiff >= 0.002f)
                    {
                        int n = e.SrcChannels * e.DstChannels;
                        if (n > 0 && n <= MatrixScratch.Length)
                        {
                            lock (MatrixLock)
                            {
                                for (int j = 0; j < n; j++)
                                    MatrixScratch[j] = g;
                                try
                                {
                                    v.SetOutputMatrix(null, e.SrcChannels, e.DstChannels, MatrixScratch);
                                    e.LastGain = g;
                                }
                                catch { }
                            }
                        }
                    }

                    // Only touch LPF when NOT underwater (yield underwater LPF to Tidewright/HopelessWater),
                    // and only advance LastFreq when SetFilterParameters actually executes so surfacing resets stale LPF.
                    if (!isUnderwater && VoiceHasFilter(v))
                    {
                        float xFreq = RoomReverbModel.HzToXAudio2FilterFreq(cutoffHz, e.VoiceRate > 0 ? e.VoiceRate : RoomReverbModel.DefaultSampleRate);
                        float fDiff = xFreq - e.LastFreq;
                        if (fDiff < 0f) fDiff = -fDiff;
                        if (fDiff >= 0.001f)
                        {
                            if (xFreq >= 0.999f)
                            {
                                try
                                {
                                    v.SetFilterParameters(new FilterParameters
                                    {
                                        Type = FilterType.LowPassFilter,
                                        Frequency = 1f,
                                        OneOverQ = 1f
                                    });
                                    e.LastFreq = 1f;
                                    AmbientFilterActionScratch[s] = -1; // remove filter entry
                                }
                                catch { }
                            }
                            else
                            {
                                try
                                {
                                    v.SetFilterParameters(new FilterParameters
                                    {
                                        Type = FilterType.LowPassFilter,
                                        Frequency = xFreq,
                                        OneOverQ = 0.85f
                                    });
                                    e.LastFreq = xFreq;
                                    AmbientFreqScratch[s] = xFreq;
                                    AmbientFilterActionScratch[s] = 1; // store filter entry
                                }
                                catch { }
                            }
                        }
                    }

                    AmbientSnapshotScratch[s] = e;
                }

                // Brief memory-only commit under FilterLock (zero COM calls).
                lock (FilterLock)
                {
                    for (int s = 0; s < snapCount; s++)
                    {
                        long key = AmbientSnapshotScratch[s].Key;
                        if (AmbientPruneScratch[s] != 0)
                        {
                            Remove2DAmbientByKeyLocked(key);
                            continue;
                        }
                        bool stillPresent = false;
                        for (int i = 0; i < Active2DAmbientTableSize; i++)
                        {
                            if (Active2DAmbientTable[i].Occupied && Active2DAmbientTable[i].Key == key)
                            {
                                Active2DAmbientTable[i].LastGain = AmbientSnapshotScratch[s].LastGain;
                                Active2DAmbientTable[i].LastFreq = AmbientSnapshotScratch[s].LastFreq;
                                stillPresent = true;
                                break;
                            }
                        }
                        if (stillPresent && AmbientFilterActionScratch[s] > 0)
                        {
                            StoreFilterLocked(key, AmbientFreqScratch[s], true);
                        }
                        else if (AmbientFilterActionScratch[s] < 0)
                        {
                            bool ignored;
                            RemoveFilterLocked(key, out ignored);
                        }
                    }
                }

                // Clear active snapshot slice so unloaded/stopped SourceVoice references are never retained.
                for (int s = 0; s < snapCount; s++)
                    AmbientSnapshotScratch[s] = default(Active2DAmbientEntry);
            }
        }

        // ------------------------------------------------------------------ Water audio postfixes

        static void GetSoundBufferedPostfix(object __instance, IMy3DSoundEmitter source, MySoundDimensions dimension, IMySourceVoice __result)
        {
            try
            {
                if (__result == null || source == null || dimension != MySoundDimensions.D2) return;

                string typeName = source.GetType().FullName;
                if (!OutdoorAmbientModel.IsBufferedWaterEmitterType(typeName)) return;

                EnsureReflection();
                SourceVoice voice = VoiceOf(__result);
                if (!VoiceOk(voice)) return;

                Plugin plugin = Host();
                AmbientMuffleSubmixController ambient = plugin != null ? plugin.AmbientSubmix : null;
                if (ambient == null) return;
                ambient.RouteVoice(__instance, voice);
            }
            catch { }
        }

        static void PlaySound2DPostfix(object __instance, MyCueId cueId, MySoundDimensions type, bool isMusic, object __result)
        {
            try
            {
                if (__result == null || isMusic || type != MySoundDimensions.D2 || cueId.IsNull) return;

                string cueName = cueId.Hash.String;
                if (!OutdoorAmbientModel.IsExteriorWaterCue(cueName)) return;

                EnsureReflection();
                SourceVoice voice = VoiceOf(__result);
                if (!VoiceOk(voice) || !VoiceHasFilter(voice)) return;

                long key = VoiceKey(voice);
                int srcChannels;
                try { srcChannels = voice.VoiceDetails.InputChannelCount; }
                catch { srcChannels = 1; }
                int dstChannels = 2;
                if (_getInputChannelCount != null && __instance != null)
                {
                    try { dstChannels = _getInputChannelCount(__instance); }
                    catch { dstChannels = 2; }
                }
                if (dstChannels <= 0) dstChannels = 2;
                int voiceRate = (int)ReadVoiceSampleRate(voice);

                int slot = -1;
                lock (FilterLock)
                {
                    int firstEmpty = -1;
                    for (int i = 0; i < Active2DAmbientTableSize; i++)
                    {
                        if (!Active2DAmbientTable[i].Occupied)
                        {
                            if (firstEmpty < 0) firstEmpty = i;
                            continue;
                        }
                        if (Active2DAmbientTable[i].Key == key)
                        {
                            slot = i;
                            break;
                        }
                    }
                    if (slot < 0)
                    {
                        if (firstEmpty < 0) return; // table full
                        slot = firstEmpty;
                        _active2DAmbientCount++;
                    }
                    Active2DAmbientTable[slot].Voice = voice;
                    Active2DAmbientTable[slot].Key = key;
                    Active2DAmbientTable[slot].SrcChannels = srcChannels;
                    Active2DAmbientTable[slot].DstChannels = dstChannels;
                    Active2DAmbientTable[slot].VoiceRate = voiceRate;
                    Active2DAmbientTable[slot].LastGain = 1f;
                    Active2DAmbientTable[slot].LastFreq = 1f;
                    Active2DAmbientTable[slot].Occupied = true;
                }

                // Immediately apply current smoothed ambient muffle outside FilterLock (no 1-frame burst, zero lock inversion)
                Plugin plugin = Host();
                if (plugin != null && plugin.IsActive && plugin.Config != null && plugin.Config.EnableBulkheadMuffling)
                {
                    AcousticListenerFrame f = plugin.World != null ? plugin.World.Current : default(AcousticListenerFrame);
                    if (f.IsUnderwater) return;
                    float targetCut = plugin.CurrentAmbientCutoffHz;
                    float targetGain = plugin.CurrentAmbientGain;
                    if (targetGain < 0.99f || targetCut < 18000f)
                    {
                        float xFreq = RoomReverbModel.HzToXAudio2FilterFreq(targetCut, voiceRate);
                        bool appliedMatrix = false;
                        int n = srcChannels * dstChannels;
                        if (n > 0 && n <= MatrixScratch.Length)
                        {
                            lock (MatrixLock)
                            {
                                for (int j = 0; j < n; j++)
                                    MatrixScratch[j] = targetGain;
                                try
                                {
                                    voice.SetOutputMatrix(null, srcChannels, dstChannels, MatrixScratch);
                                    appliedMatrix = true;
                                }
                                catch { }
                            }
                        }

                        bool appliedFilter = false;
                        try
                        {
                            voice.SetFilterParameters(new FilterParameters
                            {
                                Type = FilterType.LowPassFilter,
                                Frequency = xFreq,
                                OneOverQ = 0.85f
                            });
                            appliedFilter = true;
                        }
                        catch { }

                        if (appliedMatrix || appliedFilter)
                        {
                            lock (FilterLock)
                            {
                                if (Active2DAmbientTable[slot].Occupied && Active2DAmbientTable[slot].Key == key)
                                {
                                    if (appliedFilter) StoreFilterLocked(key, xFreq, true);
                                    if (appliedMatrix) Active2DAmbientTable[slot].LastGain = targetGain;
                                    if (appliedFilter) Active2DAmbientTable[slot].LastFreq = xFreq;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        static void Apply3DPostfix(object __instance, object managedVoice, int srcChannels, int dstChannels,
            float maxDistance, float frequencyRatio, bool silent, bool use3DCalculation)
        {
            try
            {
                if (silent || managedVoice == null) return;
                SourceVoice voice = VoiceOf(managedVoice);
                if (!VoiceOk(voice)) return;

                Plugin plugin;
                AcousticsConfig cfg;
                AcousticListenerFrame listener;
                if (!PluginLive(out plugin, out cfg, out listener))
                {
                    bool uwOff = plugin != null && plugin.World != null && plugin.World.IsUnderwaterVolatile;
                    ResetVoiceFilterIfModified(voice, uwOff);
                    return;
                }

                IMy3DSoundEmitter rawEmitter = EmitterOf(managedVoice);
                MyEntity3DSoundEmitter emitter = rawEmitter as MyEntity3DSoundEmitter;
                if (emitter == null) return;
                MyEntity entity = emitter.Entity;

                string cue = CueNameFromManaged(managedVoice);
                if (WeatherSkipHelper.ShouldSkipExternalCue(cue)) return;
                if (HullGroanAudioBank.IsAcousticsOwnCue(cue)) return;

                // Apply3D is used for spatial voices even when Keen skips X3DAudio in Realistic mode.
                Vector3D relPos = rawEmitter.SourcePosition;
                float dist = (float)relPos.Length();
                Vector3D camWorld = MySector.MainCamera != null ? MySector.MainCamera.Position : listener.CameraPos;
                Vector3D worldEmitPos = AcousticPhysics.ResolveEmitterWorldPosition(camWorld, relPos);

                bool realistic = rawEmitter.Realistic;
                bool plays2D = emitter.Plays2D;

                if (cfg.EnableDoppler && use3DCalculation && !realistic && !plays2D
                    && listener.AmbientAirDensity > AcousticPhysics.VacuumAirDensity)
                {
                    MyCubeGrid emitGrid = AcousticWorldReader.ResolveEntityGrid(entity);
                    bool sameGroup = emitGrid != null && listener.ListenerGrid != null
                        && AcousticWorldReader.IsSamePhysicalGroup(emitGrid, listener.ListenerGrid);
                    if (!sameGroup && emitGrid != null && AcousticWorldReader.AliveGrid(emitGrid) && emitGrid.Physics != null)
                    {
                        float approaching;
                        float doppler = AcousticPhysics.ComputeCraftDoppler(
                            camWorld, listener.ListenerVel,
                            worldEmitPos, rawEmitter.Velocity, listener.WindVel,
                            listener.ScaledSpeedOfSoundMps, rawEmitter.DopplerScaler, out approaching);
                        // Always override Keen's [0.9, 1.0] receding Doppler so [0, 18] m/s stays at exact 1.0x
                        // with zero pitch warp or step-jump across the 18..35 m/s craft blend ramp.
                        voice.SetFrequencyRatio(AcousticPhysics.ComputeFinalFrequencyRatio(frequencyRatio, doppler));
                        if (doppler != 1f)
                            Interlocked.Increment(ref DopplerActiveCount);
                    }
                }

                bool isExteriorWaterCue = OutdoorAmbientModel.IsExteriorWaterCue(cue);

                // Route outdoor 3D pooled voices across Near (Keen's m_gameAudioVoice), Mid (_midBus), and Far (_farBus)
                // keeping exactly 1 output send per SourceVoice (PUL-109 safe). Runs before the underwater yield so
                // submerging returns voices cleanly back to m_gameAudioVoice without touching LPF.
                DistantTailTier tailTier = DistantTailTier.Near;
                bool routeChanged = false;
                if (plugin.DistantTail != null)
                {
                    tailTier = plugin.DistantTail.UpdateVoiceRoute(
                        __instance, voice, dist,
                        listener.Environment, listener.InRoom, listener.InClosedCockpit, listener.AmbientAirDensity,
                        cfg.EnableDistantTail && !plays2D && !realistic && !isExteriorWaterCue && !listener.IsUnderwater,
                        out routeChanged);
                }

                if (listener.IsUnderwater)
                {
                    if (routeChanged) ScaleOutputMatrix(__instance, voice, srcChannels, dstChannels, 1f);
                    return;
                }

                bool isExplosion = ShooterAcousticsModel.IsExplosionCue(cue);
                float airDensity = ShooterAcousticsModel.SpatialAirDensity(listener.AmbientAirDensity,
                    listener.RoomOxygen01, listener.InRoom || listener.InClosedCockpit);
                float carryGain = cfg.EnableDistanceAirAbsorption && dist > ShooterAcousticsModel.CarryStartM
                    && airDensity > AcousticPhysics.VacuumAirDensity && !isExteriorWaterCue
                    && (isExplosion || ShooterAcousticsModel.IsWeaponCue(cue))
                    ? ShooterAcousticsModel.ComputeCarryGain(dist, maxDistance) : 1f;
                float rawDuckGain = (cfg.EnableBlastDucking && !isExplosion && plugin.BlastDucking != null)
                    ? plugin.BlastDucking.CurrentDuckGain
                    : 1f;
                float concussionCutoffHz = (cfg.EnableBlastDucking && !isExplosion && plugin.BlastDucking != null)
                    ? plugin.BlastDucking.CurrentConcussionCutoffHz
                    : 20000f;

                // Exterior water cues: handle above wall-crossing DDA (no redundant raymarch) and follow the
                // smoothed ambient curve during room exit so 3D JOcean fades in lockstep with 2D JBeach & WaterAudio.
                if (isExteriorWaterCue && (listener.InRoom || listener.InClosedCockpit
                    || (entity == null && dist < 1.0f
                        && (plugin.CurrentAmbientGain < 0.999f || plugin.CurrentAmbientCutoffHz < 18000f))))
                {
                    Interlocked.Increment(ref Apply3DCount);
                    long wkey = VoiceKey(voice);
                    float wCutoffHz = cfg.EnableBulkheadMuffling ? plugin.CurrentAmbientCutoffHz : 20000f;
                    if (concussionCutoffHz < wCutoffHz) wCutoffHz = concussionCutoffHz;
                    float wGain = (cfg.EnableBulkheadMuffling ? plugin.CurrentAmbientGain : 1f) * rawDuckGain;
                    if (wGain < 0.05f) wGain = 0.05f;
                    if (wGain > 1f) wGain = 1f;
                    if (wGain >= 0.999f && wCutoffHz >= 18000f)
                    {
                        ResetVoiceFilterIfModified(voice, false);
                        return;
                    }
                    if (wGain < 0.999f)
                        ScaleOutputMatrix(__instance, voice, srcChannels, dstChannels, wGain);
                    float wVoiceRate = ReadVoiceSampleRate(voice);
                    float wXFreq = RoomReverbModel.HzToXAudio2FilterFreq(wCutoffHz, wVoiceRate);
                    if (wXFreq < 0.999f && VoiceOk(voice) && VoiceHasFilter(voice))
                    {
                        voice.SetFilterParameters(new FilterParameters
                        {
                            Type = FilterType.LowPassFilter,
                            Frequency = wXFreq,
                            OneOverQ = 0.85f
                        });
                        StoreFilter(wkey, wXFreq, true);
                        Interlocked.Increment(ref MuffledApplyCount);
                    }
                    else
                    {
                        ResetVoiceFilterIfModified(voice, false);
                    }
                    return;
                }

                float occGain = 1f;
                float occCutoffHz = 20000f;
                int wallCrossings = 0;
                bool bulkheadOccluded = false;
                if (cfg.EnableBulkheadMuffling)
                {
                    bool emitterInRoom;
                    long emitterGridId;
                    int emitterRoomId;
                    if (isExteriorWaterCue)
                    {
                        // NEVER let JOcean's SourcePosition == Vector3D.Zero match the player's room
                        emitterInRoom = false;
                        emitterGridId = 0L;
                        emitterRoomId = 0;
                    }
                    else
                    {
                        plugin.World.TryResolveEmitterRoom(entity, worldEmitPos, out emitterInRoom, out emitterGridId, out emitterRoomId);
                    }
                    wallCrossings = (isExteriorWaterCue && entity == null && dist < 1.0f)
                        ? 0
                        : plugin.World.CountWallCrossingsToEmitter(camWorld, worldEmitPos, entity);

                    BulkheadOcclusionResult occ = RoomReverbModel.ComputeBulkheadOcclusion(
                        listener.InRoom, listener.InClosedCockpit, listener.ListenerGridId, listener.ListenerRoomId,
                        emitterInRoom, emitterGridId, emitterRoomId,
                        dist, listener.AmbientAirDensity, listener.IsUnderwater,
                        wallCrossings);

                    if (occ.IsOccluded)
                    {
                        bulkheadOccluded = true;
                        float strength = cfg.MufflingStrength;
                        if (float.IsNaN(strength) || strength < 0f) strength = 1f;
                        if (strength > 2f) strength = 2f;
                        occGain = 1f + (occ.GainScale - 1f) * strength;
                        if (occGain < 0.05f) occGain = 0.05f;
                        if (occGain > 1f) occGain = 1f;
                        occCutoffHz = occ.CutoffHz;
                        if (strength < 1f)
                            occCutoffHz = occCutoffHz + (20000f - occCutoffHz) * (1f - strength);
                    }
                }

                float airCutoffHz = cfg.EnableDistanceAirAbsorption && !isExteriorWaterCue
                    ? ShooterAcousticsModel.ComputeDistanceAirAbsorptionHz(dist, airDensity, listener.WeatherHumidity01,
                        cfg.AirAbsorptionStrength)
                    : 20000f;

                // Tier-1 Shooter: Directional thruster / weapon / sound-block radiation cones
                float coneGain = 1f;
                float coneCutoffHz = 20000f;
                if (cfg.EnableEmitterCones && use3DCalculation && !plays2D && !isExteriorWaterCue && entity != null)
                {
                    bool skipOwnCockpitGun = listener.InClosedCockpit && dist < 10f && entity is MyUserControllableGun;
                    ResolveEmitterCone(entity, worldEmitPos, camWorld, dist, skipOwnCockpitGun, cfg.ConeStrength,
                        out coneGain, out coneCutoffHz);
                }

                // Tier-1 Shooter: Blast ducking (avoid double-ducking voices already attenuated on _midBus/_farBus)
                float nearDuckGain = tailTier == DistantTailTier.Near ? rawDuckGain : 1f;

                Interlocked.Increment(ref Apply3DCount);
                float appliedCarry = 1f;

                float totalGain = occGain * coneGain * nearDuckGain;
                if (totalGain < 0.05f) totalGain = 0.05f;
                if (totalGain > 1f) totalGain = 1f;
                if (routeChanged || carryGain > 1f || totalGain < 0.995f)
                    appliedCarry = ScaleOutputMatrix(__instance, voice, srcChannels, dstChannels, totalGain, carryGain);

                float totalCutoffHz = occCutoffHz;
                bool airDominates = airCutoffHz < totalCutoffHz && airCutoffHz <= coneCutoffHz && airCutoffHz <= concussionCutoffHz;
                if (airDominates) totalCutoffHz = airCutoffHz;
                if (coneCutoffHz < totalCutoffHz) totalCutoffHz = coneCutoffHz;
                if (concussionCutoffHz < totalCutoffHz) totalCutoffHz = concussionCutoffHz;

                float appliedCutoffHz = 20000f;
                if (totalCutoffHz < 20000f && VoiceHasFilter(voice))
                {
                    float voiceRate = ReadVoiceSampleRate(voice);
                    // A distance cutoff above fs/6 would silently bypass the standard biquad.
                    bool onePole = airDominates || totalCutoffHz >= voiceRate / 6f;
                    // Above Nyquist the SDK's polynomial folds down; this voice needs no low-pass there.
                    float xFreq = totalCutoffHz >= voiceRate * 0.5f ? 1f
                        : onePole ? RoomReverbModel.HzToXAudio2OnePoleCoefficient(totalCutoffHz, voiceRate)
                            : RoomReverbModel.HzToXAudio2FilterFreq(totalCutoffHz, voiceRate);
                    if (xFreq < 1f)
                    {
                        FilterType type = onePole ? FilterType.LowPassOnePoleFilter : FilterType.LowPassFilter;
                        voice.SetFilterParameters(new FilterParameters { Type = type, Frequency = xFreq, OneOverQ = 0.85f });
                        StoreFilter(VoiceKey(voice), xFreq, true, type);
                        appliedCutoffHz = totalCutoffHz;
                        if (bulkheadOccluded)
                        {
                            Interlocked.Increment(ref MuffledApplyCount);
                            if (wallCrossings > 0) Interlocked.Increment(ref WallOccludedCount);
                        }
                        if (airCutoffHz < 19500f) Interlocked.Increment(ref AirAbsorbedCount);
                        if (coneCutoffHz < 19500f || coneGain < 0.99f) Interlocked.Increment(ref ConeShapedCount);
                        if (rawDuckGain < 0.99f || concussionCutoffHz < 19500f) Interlocked.Increment(ref BlastDuckCount);
                    }
                    else
                    {
                        ResetVoiceFilterIfModified(voice, false);
                    }
                }
                else
                {
                    ResetVoiceFilterIfModified(voice, false);
                    if (coneGain < 0.99f) Interlocked.Increment(ref ConeShapedCount);
                    if (rawDuckGain < 0.99f) Interlocked.Increment(ref BlastDuckCount);
                }
                if (cfg.TraceEnabled && managedVoice is IMySourceVoice sourceVoice && !sourceVoice.IsPlaying)
                    plugin.Trace("voice", cue, dist, listener.Environment, realistic, appliedCutoffHz, tailTier,
                        ReplayDelaySec, maxDistance, appliedCarry, false);
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _loggedApply3DError, 1) == 0)
                    Log("Apply3DPostfix error (logged once): " + ex.Message);
            }
        }

        static void ResolveEmitterCone(IMyEntity entity, Vector3D emitPos, Vector3D camWorld, float distM,
            bool skipOwnCockpitGun, float coneStrength, out float gain, out float cutoffHz)
        {
            gain = 1f;
            cutoffHz = 20000f;
            if (entity == null || skipOwnCockpitGun || distM < 3f || coneStrength <= 0f) return;

            DirectionalEmitterKind kind = DirectionalEmitterKind.None;
            Vector3D axis = Vector3D.Zero;

            // SE 1.211 verified: MyThrust.ThrustForce == -ThrustForwardVector (MyThrust.cs:188,222),
            // so +WorldMatrix.Forward IS the exhaust flame direction.
            MyThrust thrust = entity as MyThrust;
            if (thrust != null)
            {
                if (thrust.PositionComp == null) return;
                kind = DirectionalEmitterKind.Thruster;
                axis = thrust.PositionComp.WorldMatrixRef.Forward;
            }
            else
            {
                // SE 1.211 verified: MyLargeTurretBase.ShootDirection == GunBase.WorldMatrix.Forward.
                MyLargeTurretBase turret = entity as MyLargeTurretBase;
                if (turret != null)
                {
                    kind = DirectionalEmitterKind.Weapon;
                    axis = turret.GunBase != null
                        ? turret.GunBase.WorldMatrix.Forward
                        : (turret.PositionComp != null ? turret.PositionComp.WorldMatrixRef.Forward : Vector3D.Zero);
                }
                else
                {
                    MyUserControllableGun gun = entity as MyUserControllableGun;
                    if (gun != null)
                    {
                        if (gun.PositionComp == null) return;
                        kind = DirectionalEmitterKind.Weapon;
                        axis = gun.PositionComp.WorldMatrixRef.Forward;
                    }
                    else if (entity.PositionComp != null
                        && string.Equals(entity.GetType().Name, "MySoundBlock", StringComparison.Ordinal))
                    {
                        kind = DirectionalEmitterKind.Speaker;
                        axis = entity.PositionComp.WorldMatrixRef.Forward;
                    }
                }
            }

            if (kind == DirectionalEmitterKind.None) return;
            double axisLenSq = axis.LengthSquared();
            if (axisLenSq < 1e-6) return;
            Vector3D toListener = camWorld - emitPos;
            double toLenSq = toListener.LengthSquared();
            if (toLenSq < 1e-6) return;

            float dot = (float)(Vector3D.Dot(axis, toListener) / Math.Sqrt(axisLenSq * toLenSq));
            ShooterAcousticsModel.ComputeEmitterCone(kind, dot, distM, coneStrength, out gain, out cutoffHz);
        }

        static float ScaleOutputMatrix(object xaInstance, SourceVoice voice, int srcChannels, int dstChannels,
            float gain, float carry = 1f)
        {
            if (!VoiceOk(voice) || srcChannels <= 0 || dstChannels <= 0) return 1f;
            int n = srcChannels * dstChannels;
            if (n <= 0 || n > MatrixScratch.Length) return 1f;
            float[] src = null;
            try
            {
                if (_getDspSettings != null && _getMatrixCoeffs != null && xaInstance != null)
                {
                    object dsp = _getDspSettings(xaInstance);
                    if (dsp != null)
                        src = _getMatrixCoeffs(dsp);
                }
            }
            catch
            {
                src = null;
            }

            lock (MatrixLock)
            {
                try
                {
                    if (src == null || src.Length < n)
                    {
                        voice.GetOutputMatrix(null, srcChannels, dstChannels, MatrixScratch);
                        src = MatrixScratch;
                    }
                    if (carry > 1f)
                        carry = ShooterAcousticsModel.LimitCarryGain(carry, gain, voice.Volume, src, srcChannels, dstChannels);
                    float scale = gain * carry;
                    for (int i = 0; i < n; i++) MatrixScratch[i] = src[i] * scale;
                    voice.SetOutputMatrix(null, srcChannels, dstChannels, MatrixScratch);
                    return carry;
                }
                catch { return 1f; }
            }
        }

        // Compose at each Keen write site, including both reset paths and the deferred operation set.
        static IEnumerable<CodeInstruction> ComposeEffectFilterTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo deferred = typeof(AcousticsHarmonyPatches).GetMethod(nameof(SetComposedEffectFilter), StatAll);
            MethodInfo immediate = typeof(AcousticsHarmonyPatches).GetMethod(nameof(SetComposedEffectFilterImmediate), StatAll);
            bool found = false;
            foreach (CodeInstruction instruction in instructions)
            {
                if ((instruction.opcode == OpCodes.Callvirt || instruction.opcode == OpCodes.Call)
                    && instruction.operand is MethodInfo target && target.Name == nameof(Voice.SetFilterParameters)
                    && !target.IsStatic && target.ReturnType == typeof(void)
                    && typeof(Voice).IsAssignableFrom(target.DeclaringType))
                {
                    ParameterInfo[] parameters = target.GetParameters();
                    if ((parameters.Length == 1 || (parameters.Length == 2 && parameters[1].ParameterType == typeof(int)))
                        && parameters[0].ParameterType == typeof(FilterParameters))
                    {
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = parameters.Length == 1 ? immediate : deferred;
                        found = true;
                    }
                }
                yield return instruction;
            }
            if (!found) throw new InvalidOperationException("Keen effect no longer writes Voice.SetFilterParameters.");
        }

        static void SetComposedEffectFilterImmediate(Voice voice, FilterParameters current)
        {
            SetComposedEffectFilter(voice, current, 0);
        }

        static void SetComposedEffectFilter(Voice voice, FilterParameters current, int operationSet)
        {
            try
            {
                Plugin plugin = Host();
                if (plugin != null && plugin.IsActive && plugin.World != null && !plugin.World.IsUnderwaterVolatile
                    && voice is SourceVoice source && VoiceOk(source))
                {
                    float freq;
                    FilterType type;
                    if (TryGetFilter(VoiceKey(source), out freq, out type))
                    {
                        bool narrower = type == current.Type ? freq < current.Frequency
                            : type == FilterType.LowPassOnePoleFilter
                                ? RoomReverbModel.OnePoleToBiquadCutoff(freq) < current.Frequency
                                : freq < RoomReverbModel.OnePoleToBiquadCutoff(current.Frequency);
                        if (narrower || current.Frequency >= 1f)
                        {
                            current.Type = type;
                            current.Frequency = freq;
                            current.OneOverQ = Math.Max(current.OneOverQ, 0.85f);
                        }
                    }
                }
            }
            catch { }
            voice.SetFilterParameters(current, operationSet);
        }

        static void OnStopPlayingPrefix(object voice)
        {
            try
            {
                SourceVoice sv = VoiceOf(voice);
                if (!VoiceOk(sv)) return;
                Plugin hostPlugin = Host();
                if (hostPlugin != null && hostPlugin.DistantTail != null)
                    hostPlugin.DistantTail.MarkVoiceStopped(sv.NativePointer);

                long svKey = VoiceKey(sv);
                bool modified;
                bool removed;
                lock (FilterLock)
                {
                    Remove2DAmbientByKeyLocked(svKey);
                    removed = RemoveFilterLocked(svKey, out modified);
                }
                if (!removed || !modified) return;

                // OnStopPlaying can fire on XAudio2's native BufferEnd thread; read single volatile bool only.
                bool uw = hostPlugin != null && hostPlugin.World != null && hostPlugin.World.IsUnderwaterVolatile;
                if (!uw && VoiceOk(sv))
                {
                    sv.SetFilterParameters(new FilterParameters
                    {
                        Type = FilterType.LowPassFilter,
                        Frequency = 1f,
                        OneOverQ = 1f
                    });
                }
            }
            catch
            {
            }
        }

        static bool ExplosionPlaySoundPrefix(object __instance)
        {
            if (_bypassDelay) return true;
            try
            {
                Plugin plugin;
                AcousticsConfig cfg;
                AcousticListenerFrame listener;
                if (!PluginLive(out plugin, out cfg, out listener)) return true;
                if (!cfg.EnableSpeedOfSoundDelay && !cfg.EnableBoneConduction && !cfg.EnableDistantTail
                    && !cfg.EnableHullGroaning && !cfg.EnableBlastDucking && !cfg.TraceEnabled)
                    return true;
                if (__instance == null) return true;

                if (_getExplosionInfo == null) return true;
                MyExplosionInfo info = _getExplosionInfo(__instance);
                BoundingSphereD sphere = _getExplosionSphere != null
                    ? _getExplosionSphere(__instance) : info.ExplosionSphere;

                Vector3D center = sphere.Center;
                float radius = (float)sphere.Radius;
                MyEntity hit = info.HitEntity;
                MyCubeGrid hitGrid = AcousticWorldReader.ResolveEntityGrid(hit);
                MyCubeGrid playerGrid = listener.ListenerGrid;
                bool onPlayerGrid = hitGrid != null && playerGrid != null
                    && AcousticWorldReader.IsSamePhysicalGroup(hitGrid, playerGrid);
                double distToGrid = double.MaxValue;
                if (AcousticWorldReader.AliveGrid(playerGrid) && playerGrid.PositionComp != null)
                    distToGrid = playerGrid.PositionComp.WorldAABB.Distance(center);
                bool nearGrid = onPlayerGrid || distToGrid <= radius * BlastGridMul;

                bool submergeReady = plugin.World != null && plugin.World.IsUnderwaterVolatile
                    && plugin.World.UnderwaterDepthVolatile >= HullStressModel.MinSubmergedGroanDepthM;
                if (nearGrid && cfg.EnableHullGroaning && submergeReady)
                    plugin.Hull.NotifyImpulse(0f, radius > 0f ? radius : info.Damage, onPlayerGrid);

                float dist = (float)Vector3D.Distance(listener.CameraPos, center);
                float blastRadius = radius > 0f ? radius : 4f;

                if (listener.AmbientAirDensity <= AcousticPhysics.VacuumAirDensity
                    && cfg.EnableBoneConduction && onPlayerGrid)
                {
                    float delay, gain, cutoff;
                    AcousticPhysics.ComputeBoneConduction((float)dist, radius, out delay, out gain, out cutoff);
                    Enqueue(plugin, new PendingAcousticEvent
                    {
                        ReadyTimeSec = UnderwaterBridge.MonoSeconds() + delay,
                        WorldPos = center,
                        EntityId = hit != null ? hit.EntityId : 0L,
                        CueHash = HullGroanAudioBank.BoneThumpCue.GetHashCode(),
                        CueName = HullGroanAudioBank.BoneThumpCue,
                        Volume = gain > 0.05f ? gain : 0.35f,
                        MaxDistance = 150f,
                        CutoffHz = cutoff,
                        PitchScale = 1f,
                        DelaySec = delay,
                        Kind = DelayedSoundKind.BoneConduction,
                        Force2D = true,
                        Active = true
                    });
                }

                MySession session = MySession.Static;
                bool hitPlayer = hit != null && session != null && session.ControlledEntity != null
                    && (ReferenceEquals(hit, session.ControlledEntity) || ReferenceEquals(hit, session.ControlledEntity.Entity));
                bool inAir = listener.AmbientAirDensity > AcousticPhysics.VacuumAirDensity;
                float arrivalDelay = !hitPlayer && cfg.EnableSpeedOfSoundDelay && inAir
                    ? AcousticPhysics.ComputeArrivalDelaySec(dist, listener.ScaledSpeedOfSoundMps) : 0f;
                MySoundPair pair = arrivalDelay > 0f || cfg.TraceEnabled ? info.GetCueByExplosionType() : null;
                string cue = pair != null ? pair.GetCueName() : null;
                if (arrivalDelay > 0f && !string.IsNullOrEmpty(cue) && !WeatherSkipHelper.ShouldSkipExternalCue(cue))
                {
                    if (cfg.TraceEnabled) plugin.TraceBlast("detonation", pair, listener, dist, arrivalDelay);
                    Enqueue(plugin, new PendingAcousticEvent
                    {
                        ReadyTimeSec = UnderwaterBridge.MonoSeconds() + arrivalDelay,
                        WorldPos = center,
                        EntityId = hit != null ? hit.EntityId : 0L,
                        CueHash = cue.GetHashCode(),
                        CueName = cue,
                        Volume = 1f,
                        MaxDistance = 0f,
                        CutoffHz = 20000f,
                        PitchScale = 1f,
                        BlastRadiusM = blastRadius,
                        DelaySec = arrivalDelay,
                        ExplosionCue = pair,
                        Kind = DelayedSoundKind.Explosion,
                        Force2D = false,
                        Active = true
                    });
                    return false;
                }

                plugin.NotifyExplosionArrival(listener, dist, blastRadius, onPlayerGrid);
                if (cfg.TraceEnabled) plugin.TraceBlast("detonation", pair, listener, dist, 0f);
            }
            catch
            {
            }
            return true;
        }

        static bool StartShootSoundPrefix(MyGunBase __instance, MyEntity3DSoundEmitter soundEmitter, bool force2D)
        {
            if (_bypassDelay) return true;
            try
            {
                Plugin plugin;
                AcousticsConfig cfg;
                AcousticListenerFrame listener;
                if (!PluginLive(out plugin, out cfg, out listener)) return true;
                if (!cfg.EnableSpeedOfSoundDelay || force2D || soundEmitter == null || __instance == null) return true;
                if (listener.AmbientAirDensity <= AcousticPhysics.VacuumAirDensity) return true;

                Vector3D pos = __instance.WorldMatrix.Translation;
                double dist = Vector3D.Distance(listener.CameraPos, pos);
                if (dist <= GunDelayMinDistM) return true;

                MyEntity weapon = null;
                if (__instance.User != null)
                    weapon = __instance.User.Weapon ?? __instance.User.Owner;
                MyCubeGrid gunGrid = AcousticWorldReader.ResolveEntityGrid(weapon);
                if (gunGrid != null && listener.ListenerGrid != null
                    && AcousticWorldReader.IsSamePhysicalGroup(gunGrid, listener.ListenerGrid))
                    return true;

                MySession session = MySession.Static;
                if (session != null && session.ControlledEntity != null && weapon != null
                    && session.ControlledEntity.Entity == weapon)
                    return true;

                MySoundPair shoot = __instance.ShootSound;
                if (shoot == null || shoot.SoundId.IsNull) return true;
                if (MyAudio.Static != null && MyAudio.Static.IsLoopable(shoot.SoundId)) return true;

                string cue = shoot.GetCueName();
                if (WeatherSkipHelper.ShouldSkipExternalCue(cue)) return true;
                if (string.IsNullOrEmpty(cue)) return true;

                float delay = AcousticPhysics.ComputeArrivalDelaySec((float)dist, listener.ScaledSpeedOfSoundMps);
                if (delay <= 0f) return true;
                Enqueue(plugin, new PendingAcousticEvent
                {
                    ReadyTimeSec = UnderwaterBridge.MonoSeconds() + delay,
                    WorldPos = pos,
                    EntityId = weapon != null ? weapon.EntityId : 0L,
                    CueHash = cue.GetHashCode(),
                    CueName = cue,
                    Volume = 1f,
                    MaxDistance = 0f,
                    CutoffHz = 20000f,
                    PitchScale = 1f,
                    DelaySec = delay,
                    Kind = DelayedSoundKind.Gunshot,
                    Force2D = false,
                    Active = true
                });
                return false;
            }
            catch
            {
                return true;
            }
        }

        static bool PlayContactSoundPrefix(long entityId, MyStringId strID, Vector3D position, MyStringHash materialA, MyStringHash materialB, float volume, Func<bool> canHear, MyEntity surfaceEntity, float separatingVelocity, ref bool __result)
        {
            if (_bypassDelay) return true;
            try
            {
                Plugin plugin;
                AcousticsConfig cfg;
                AcousticListenerFrame listener;
                if (!PluginLive(out plugin, out cfg, out listener)) return true;

                bool onUpdateThread = MySandboxGame.Static != null && Thread.CurrentThread == MySandboxGame.Static.UpdateThread;
                MyEntity collidingEntity = null;
                if (onUpdateThread)
                    MyEntities.TryGetEntityById(entityId, out collidingEntity);

                MyCubeGrid surfaceGrid = AcousticWorldReader.ResolveEntityGrid(surfaceEntity);
                bool onPlayerGrid = surfaceGrid != null && listener.ListenerGrid != null
                    && AcousticWorldReader.IsSamePhysicalGroup(surfaceGrid, listener.ListenerGrid);
                if (!onPlayerGrid && listener.ListenerGrid != null)
                {
                    if (entityId == listener.ListenerGridId)
                    {
                        onPlayerGrid = true;
                    }
                    else if (collidingEntity != null)
                    {
                        MyCubeGrid collidingGrid = AcousticWorldReader.ResolveEntityGrid(collidingEntity);
                        if (collidingGrid != null && AcousticWorldReader.IsSamePhysicalGroup(collidingGrid, listener.ListenerGrid))
                            onPlayerGrid = true;
                    }
                }

                bool contactSubmergeReady = plugin.World != null && plugin.World.IsUnderwaterVolatile
                    && plugin.World.UnderwaterDepthVolatile >= HullStressModel.MinSubmergedGroanDepthM;
                if (onPlayerGrid && !listener.IsStaticGrid && separatingVelocity >= ContactImpulseSpeed
                    && cfg.EnableHullGroaning && contactSubmergeReady)
                    plugin.Hull.NotifyImpulse(separatingVelocity, 0f, true);

                double dist = Vector3D.Distance(listener.CameraPos, position);
                if (listener.AmbientAirDensity <= AcousticPhysics.VacuumAirDensity
                    && cfg.EnableBoneConduction && onPlayerGrid && separatingVelocity >= ContactBoneSpeed)
                {
                    float delay, gain, cutoff;
                    AcousticPhysics.ComputeBoneConduction((float)dist, separatingVelocity, out delay, out gain, out cutoff);
                    Enqueue(plugin, new PendingAcousticEvent
                    {
                        ReadyTimeSec = UnderwaterBridge.MonoSeconds() + delay,
                        WorldPos = position,
                        EntityId = entityId,
                        CueHash = HullGroanAudioBank.BoneThumpCue.GetHashCode(),
                        CueName = HullGroanAudioBank.BoneThumpCue,
                        Volume = gain > 0.05f ? gain : 0.4f,
                        MaxDistance = 150f,
                        CutoffHz = cutoff,
                        PitchScale = 1f,
                        Kind = DelayedSoundKind.BoneConduction,
                        Force2D = true,
                        Active = true
                    });
                    return true;
                }

                // Pillar 4: Delay distant atmospheric heavy collisions cleanly on the game update thread.
                if (onUpdateThread && !onPlayerGrid && cfg.EnableSpeedOfSoundDelay
                    && separatingVelocity >= ContactImpulseSpeed
                    && listener.AmbientAirDensity > AcousticPhysics.VacuumAirDensity
                    && dist > AcousticPhysics.MinDelayDistanceM
                    && collidingEntity != null && MyMaterialPropertiesHelper.Static != null)
                {
                    float vol = volume;
                    MySoundPair pair;
                    if (collidingEntity.Physics != null && (!collidingEntity.Physics.IsStatic || collidingEntity.Physics.Mass != 0f))
                        pair = MyMaterialPropertiesHelper.Static.GetCollisionCueWithMass(strID, materialA, materialB, ref vol, collidingEntity.Physics.Mass, separatingVelocity);
                    else
                        pair = MyMaterialPropertiesHelper.Static.GetCollisionCue(strID, materialA, materialB);

                    if (pair != null && !pair.SoundId.IsNull
                        && (MyAudio.Static == null
                            || (!MyAudio.Static.IsLoopable(pair.SoundId)
                                && MyAudio.Static.SourceIsCloseEnoughToPlaySound(position - listener.CameraPos, pair.SoundId, 0f))))
                    {
                        string cue = pair.GetCueName();
                        if (!string.IsNullOrEmpty(cue) && !WeatherSkipHelper.ShouldSkipExternalCue(cue))
                        {
                            float delay = AcousticPhysics.ComputeArrivalDelaySec((float)dist, listener.ScaledSpeedOfSoundMps);
                            if (delay > 0f)
                            {
                                Enqueue(plugin, new PendingAcousticEvent
                                {
                                    ReadyTimeSec = UnderwaterBridge.MonoSeconds() + delay,
                                    WorldPos = position,
                                    EntityId = entityId,
                                    CueHash = cue.GetHashCode(),
                                    CueName = cue,
                                    Volume = vol > 0f ? vol : 1f,
                                    MaxDistance = 0f,
                                    CutoffHz = 20000f,
                                    PitchScale = 1f,
                                    DelaySec = delay,
                                    Kind = DelayedSoundKind.Collision,
                                    Force2D = false,
                                    Active = true
                                });
                                __result = true;
                                return false;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return true;
        }

        static void Enqueue(Plugin plugin, PendingAcousticEvent ev)
        {
            if (plugin == null || plugin.DelayQueue == null) return;
            plugin.DelayQueue.TryEnqueue(ev, UnderwaterBridge.MonoSeconds());
        }

        static void Log(string msg)
        {
            if (_log != null) _log("[Harmony] " + msg);
        }
    }
}
#endif
