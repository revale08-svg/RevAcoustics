using System;

namespace Revale.Acoustics
{
    public enum AcousticEnvironment
    {
        Vacuum = 0,
        Underwater = 1,
        OpenOutdoors = 2,
        Cockpit = 3,
        Corridor = 4,
        Hangar = 5,
        MegaHangar = 6,
        StoneCave = 7
    }

    public enum ReverbPresetOverride
    {
        Auto = -1,
        Dry = 0,
        Cockpit = 1,
        Corridor = 2,
        Hangar = 3,
        MegaHangar = 4,
        Cave = 5
    }

    /// <summary>Pure floats; serialized by NativeReverbParameters (57-byte Pack=1 XAUDIO2FX_REVERB_PARAMETERS) in the live adapter.</summary>
    public struct ReverbProfile
    {
        public float WetGain;            // 0..1
        public float DecayTimeSec;       // 0.1..4.5
        public float ReflectionsDelayMs; // 0..120
        public float ReverbDelayMs;      // 0..85
        public float RoomSize;           // 1..100
        public float Density;            // 0..100
        public float EarlyDiffusion;     // 0..15
        public float LateDiffusion;      // 0..15
        public float RoomFilterFreqHz;   // 20..20000
        public float RoomFilterMainDb;   // -100..0
        public float RoomFilterHfDb;     // -100..0
        public float ReflectionsGainDb;  // -100..20
        public float ReverbGainDb;       // -100..20
        public float HighEqGain;         // 0..8
        public float HighEqCutoff;       // 0..14
        public float LowEqGain;          // 0..12
        public float LowEqCutoff;        // 0..9

        /// <summary>Silent profile (WetGain 0) with neutral parameters.</summary>
        public static ReverbProfile Dry
        {
            get
            {
                ReverbProfile p = new ReverbProfile();
                p.WetGain = 0f;
                p.DecayTimeSec = 0.1f;
                p.ReflectionsDelayMs = 0f;
                p.ReverbDelayMs = 0f;
                p.RoomSize = 1f;
                p.Density = 50f;
                p.EarlyDiffusion = 8f;
                p.LateDiffusion = 8f;
                p.RoomFilterFreqHz = 5000f;
                p.RoomFilterMainDb = 0f;
                p.RoomFilterHfDb = 0f;
                p.ReflectionsGainDb = -30f;
                p.ReverbGainDb = -30f;
                p.HighEqGain = 8f;
                p.HighEqCutoff = 8f;
                p.LowEqGain = 8f;
                p.LowEqCutoff = 4f;
                return p;
            }
        }
    }

    public struct BulkheadOcclusionResult
    {
        public float CutoffHz;
        public float GainScale;
        public bool IsOccluded;
    }

    /// <summary>Environment classification, room-volume-scaled reverb tuning, bulkhead occlusion and SE filter-frequency mapping.</summary>
    public static class RoomReverbModel
    {
        public const float CockpitMaxVolumeM3 = 20f;
        public const float CorridorMaxVolumeM3 = 350f;
        public const float HangarMaxVolumeM3 = 2000f;
        public const float MegaHangarMaxVolumeM3 = 15000f;
        public const float DefaultSampleRate = 44100f;

        static bool IsBad(float v)
        {
            return float.IsNaN(v) || float.IsInfinity(v);
        }

        static float Clamp(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        public static AcousticEnvironment ClassifyEnvironment(
            bool inClosedCockpit, bool inRoom, float roomVolumeM3, float roomOxygen01,
            bool inCave, float ambientAirDensity, bool isUnderwater)
        {
            if (isUnderwater) return AcousticEnvironment.Underwater;

            float ambient = IsBad(ambientAirDensity) || ambientAirDensity < 0f ? 0f : ambientAirDensity;
            float oxy = IsBad(roomOxygen01) || roomOxygen01 < 0f ? 0f : roomOxygen01;
            float effectiveAir = inRoom ? Math.Max(ambient, oxy) : ambient;

            if (inClosedCockpit)
                return (oxy > 0.05f || ambient > 0.05f) ? AcousticEnvironment.Cockpit : AcousticEnvironment.Vacuum;

            if (effectiveAir <= AcousticPhysics.VacuumAirDensity) return AcousticEnvironment.Vacuum;

            if (inRoom)
            {
                float v = IsBad(roomVolumeM3) || roomVolumeM3 < 0f ? 0f : roomVolumeM3;
                if (v < CockpitMaxVolumeM3) return AcousticEnvironment.Cockpit;
                if (v < CorridorMaxVolumeM3) return AcousticEnvironment.Corridor;
                if (v < HangarMaxVolumeM3) return AcousticEnvironment.Hangar;
                return AcousticEnvironment.MegaHangar;
            }

            return inCave ? AcousticEnvironment.StoneCave : AcousticEnvironment.OpenOutdoors;
        }

        // ---- key profiles (metallic steel rooms: crisp early reflections, HF -2.5 dB; stone: warm, HF -9 dB) ----

        static ReverbProfile Make(
            float wet, float decay, float reflMs, float revMs, float size, float density, float early, float late,
            float filtFreq, float filtMain, float filtHf, float reflDb, float revDb,
            float hiGain, float hiCut, float loGain, float loCut)
        {
            ReverbProfile p = new ReverbProfile();
            p.WetGain = wet;
            p.DecayTimeSec = decay;
            p.ReflectionsDelayMs = reflMs;
            p.ReverbDelayMs = revMs;
            p.RoomSize = size;
            p.Density = density;
            p.EarlyDiffusion = early;
            p.LateDiffusion = late;
            p.RoomFilterFreqHz = filtFreq;
            p.RoomFilterMainDb = filtMain;
            p.RoomFilterHfDb = filtHf;
            p.ReflectionsGainDb = reflDb;
            p.ReverbGainDb = revDb;
            p.HighEqGain = hiGain;
            p.HighEqCutoff = hiCut;
            p.LowEqGain = loGain;
            p.LowEqCutoff = loCut;
            return p;
        }

        static ReverbProfile Lerp(ReverbProfile a, ReverbProfile b, float t)
        {
            ReverbProfile p = new ReverbProfile();
            p.WetGain = a.WetGain + (b.WetGain - a.WetGain) * t;
            p.DecayTimeSec = a.DecayTimeSec + (b.DecayTimeSec - a.DecayTimeSec) * t;
            p.ReflectionsDelayMs = a.ReflectionsDelayMs + (b.ReflectionsDelayMs - a.ReflectionsDelayMs) * t;
            p.ReverbDelayMs = a.ReverbDelayMs + (b.ReverbDelayMs - a.ReverbDelayMs) * t;
            p.RoomSize = a.RoomSize + (b.RoomSize - a.RoomSize) * t;
            p.Density = a.Density + (b.Density - a.Density) * t;
            p.EarlyDiffusion = a.EarlyDiffusion + (b.EarlyDiffusion - a.EarlyDiffusion) * t;
            p.LateDiffusion = a.LateDiffusion + (b.LateDiffusion - a.LateDiffusion) * t;
            p.RoomFilterFreqHz = a.RoomFilterFreqHz + (b.RoomFilterFreqHz - a.RoomFilterFreqHz) * t;
            p.RoomFilterMainDb = a.RoomFilterMainDb + (b.RoomFilterMainDb - a.RoomFilterMainDb) * t;
            p.RoomFilterHfDb = a.RoomFilterHfDb + (b.RoomFilterHfDb - a.RoomFilterHfDb) * t;
            p.ReflectionsGainDb = a.ReflectionsGainDb + (b.ReflectionsGainDb - a.ReflectionsGainDb) * t;
            p.ReverbGainDb = a.ReverbGainDb + (b.ReverbGainDb - a.ReverbGainDb) * t;
            p.HighEqGain = a.HighEqGain + (b.HighEqGain - a.HighEqGain) * t;
            p.HighEqCutoff = a.HighEqCutoff + (b.HighEqCutoff - a.HighEqCutoff) * t;
            p.LowEqGain = a.LowEqGain + (b.LowEqGain - a.LowEqGain) * t;
            p.LowEqCutoff = a.LowEqCutoff + (b.LowEqCutoff - a.LowEqCutoff) * t;
            return p;
        }

        // Log-volume interpolation inside a bucket.
        static float BucketT(float volumeM3, float lo, float hi)
        {
            if (IsBad(volumeM3) || volumeM3 <= lo) return 0f;
            if (volumeM3 >= hi) return 1f;
            return (float)(Math.Log(volumeM3 / lo) / Math.Log(hi / lo));
        }

        // Calibrated against live XAudio2_9.dll FXReverb (whose diffuse FDN inherently spreads an impulse by ~-12 dB;
        // positive ReflectionsGainDb/ReverbGainDb match Microsoft I3DL2 steel-room/hangar/cave operating ranges so
        // gunshots & tools produce unmistakable room slap/tail without clipping dry+wet headroom).
        static ReverbProfile CockpitKey()
        {
            return Make(0.38f, 0.30f, 2f, 4f, 4f, 65f, 8f, 8f, 8000f, 0f, -3f, 5.0f, 1.0f, 7f, 8f, 6f, 4f);
        }

        static ReverbProfile CorridorSmall()
        {
            return Make(0.48f, 0.75f, 5f, 9f, 12f, 75f, 9f, 10f, 7500f, 0f, -2.5f, 6.0f, 6.0f, 8f, 8f, 6f, 4f);
        }

        static ReverbProfile CorridorLarge()
        {
            return Make(0.56f, 1.35f, 12f, 18f, 28f, 80f, 11f, 11f, 7000f, 0f, -2.5f, 6.5f, 7.5f, 8f, 8f, 6f, 4f);
        }

        static ReverbProfile HangarSmall()
        {
            return Make(0.58f, 1.40f, 15f, 20f, 32f, 82f, 12f, 11f, 6500f, 0f, -2.5f, 6.5f, 7.5f, 8f, 8f, 5f, 4f);
        }

        static ReverbProfile HangarLarge()
        {
            return Make(0.64f, 2.50f, 26f, 28f, 52f, 86f, 13f, 12f, 6000f, 0f, -2.5f, 6.5f, 8.0f, 8f, 8f, 5f, 4f);
        }

        static ReverbProfile MegaSmall()
        {
            return Make(0.65f, 2.65f, 36f, 34f, 62f, 88f, 13f, 12f, 5500f, 0f, -2.5f, 6.5f, 8.2f, 8f, 8f, 5f, 4f);
        }

        static ReverbProfile MegaLarge()
        {
            return Make(0.70f, 4.50f, 70f, 60f, 100f, 92f, 14f, 13f, 5000f, 0f, -2.5f, 7.0f, 8.5f, 8f, 8f, 5f, 4f);
        }

        static ReverbProfile CaveKey()
        {
            return Make(0.66f, 3.20f, 45f, 42f, 72f, 100f, 11f, 15f, 3800f, 0f, -9f, 6.5f, 9.0f, 5f, 6f, 8f, 5f);
        }

        static ReverbProfile OpenKey()
        {
            return Make(0.06f, 1.2f, 60f, 45f, 100f, 30f, 6f, 8f, 6000f, 0f, -6f, -10f, -12f, 6f, 8f, 4f, 3f);
        }

        static ReverbProfile ProfileForEnvironment(AcousticEnvironment env, float volumeM3)
        {
            switch (env)
            {
                case AcousticEnvironment.Cockpit:
                    return CockpitKey();
                case AcousticEnvironment.Corridor:
                    return Lerp(CorridorSmall(), CorridorLarge(), BucketT(volumeM3, CockpitMaxVolumeM3, CorridorMaxVolumeM3));
                case AcousticEnvironment.Hangar:
                    return Lerp(HangarSmall(), HangarLarge(), BucketT(volumeM3, CorridorMaxVolumeM3, HangarMaxVolumeM3));
                case AcousticEnvironment.MegaHangar:
                    return Lerp(MegaSmall(), MegaLarge(), BucketT(volumeM3, HangarMaxVolumeM3, MegaHangarMaxVolumeM3));
                case AcousticEnvironment.StoneCave:
                    return CaveKey();
                case AcousticEnvironment.OpenOutdoors:
                    return OpenKey();
                default:
                    return ReverbProfile.Dry;
            }
        }

        /// <summary>
        /// Target reverb for the current environment. Vacuum/Underwater (Auto) are silent (Tidewright owns underwater).
        /// An override preset replaces the classification but is still scaled by air coupling (no reverb in vacuum).
        /// </summary>
        public static ReverbProfile ComputeTargetReverb(
            AcousticEnvironment env, float roomVolumeM3, float effectiveAirDensity, float masterWetScale, ReverbPresetOverride overridePreset)
        {
            AcousticEnvironment e = env;
            switch (overridePreset)
            {
                case ReverbPresetOverride.Dry: e = AcousticEnvironment.Vacuum; break;
                case ReverbPresetOverride.Cockpit: e = AcousticEnvironment.Cockpit; break;
                case ReverbPresetOverride.Corridor: e = AcousticEnvironment.Corridor; break;
                case ReverbPresetOverride.Hangar: e = AcousticEnvironment.Hangar; break;
                case ReverbPresetOverride.MegaHangar: e = AcousticEnvironment.MegaHangar; break;
                case ReverbPresetOverride.Cave: e = AcousticEnvironment.StoneCave; break;
            }

            float vol = roomVolumeM3;
            if (overridePreset != ReverbPresetOverride.Auto && overridePreset != ReverbPresetOverride.Dry)
            {
                // Forced presets sit mid-bucket when the real room does not belong to that bucket.
                switch (e)
                {
                    case AcousticEnvironment.Corridor:
                        if (IsBad(vol) || vol < CockpitMaxVolumeM3 || vol >= CorridorMaxVolumeM3) vol = 120f;
                        break;
                    case AcousticEnvironment.Hangar:
                        if (IsBad(vol) || vol < CorridorMaxVolumeM3 || vol >= HangarMaxVolumeM3) vol = 900f;
                        break;
                    case AcousticEnvironment.MegaHangar:
                        if (IsBad(vol) || vol < HangarMaxVolumeM3 || vol >= MegaHangarMaxVolumeM3) vol = 6000f;
                        break;
                }
            }

            ReverbProfile p = ProfileForEnvironment(e, vol);
            float master = IsBad(masterWetScale) ? 1f : Clamp(masterWetScale, 0f, 2f);
            float wet = p.WetGain * AcousticPhysics.ComputeAcousticCoupling(effectiveAirDensity) * master;
            p.WetGain = IsBad(wet) ? 0f : Clamp(wet, 0f, 0.85f);
            return p;
        }

        /// <summary>Exponential smoothing of every field toward the target; NaN-safe.</summary>
        public static ReverbProfile SmoothReverb(ReverbProfile current, ReverbProfile target, float dtSec, float tauSec = 0.18f)
        {
            if (IsBad(dtSec) || dtSec <= 0f) return current;
            if (IsBad(target.WetGain) || IsBad(target.DecayTimeSec)) return current;
            float t;
            if (IsBad(tauSec) || tauSec <= 0.001f) t = 1f;
            else t = 1f - (float)Math.Exp(-dtSec / tauSec);
            if (t > 1f) t = 1f;
            return Lerp(current, target, t);
        }

        public static BulkheadOcclusionResult ComputeBulkheadOcclusion(
            bool listenerInRoom, bool listenerInCockpit, long listenerGridId, int listenerRoomId,
            bool emitterInRoom, long emitterGridId, int emitterRoomId,
            float distM, float ambientAirDensity, bool isUnderwater)
        {
            return ComputeBulkheadOcclusion(
                listenerInRoom, listenerInCockpit, listenerGridId, listenerRoomId,
                emitterInRoom, emitterGridId, emitterRoomId,
                distM, ambientAirDensity, isUnderwater, 0);
        }

        public static BulkheadOcclusionResult ComputeBulkheadOcclusion(
            bool listenerInRoom, bool listenerInCockpit, long listenerGridId, int listenerRoomId,
            bool emitterInRoom, long emitterGridId, int emitterRoomId,
            float distM, float ambientAirDensity, bool isUnderwater,
            int wallCrossings)
        {
            BulkheadOcclusionResult r = new BulkheadOcclusionResult();
            r.CutoffHz = 20000f;
            r.GainScale = 1f;
            r.IsOccluded = false;
            if (isUnderwater) return r;

            float d = IsBad(distM) || distM < 0f ? 0f : distM;
            int walls = wallCrossings > 0 ? wallCrossings : 0;

            if (listenerInRoom && emitterInRoom && listenerRoomId != 0 && listenerRoomId == emitterRoomId
                && listenerGridId == emitterGridId)
            {
                if (walls >= 1)
                {
                    r.CutoffHz = walls >= 2 ? 550f : 950f;
                    r.GainScale = walls >= 2 ? 0.56f : 0.72f;
                    r.IsOccluded = true;
                }
                return r;
            }

            bool listenerSealed = listenerInRoom || listenerInCockpit;
            bool emitterSealed = emitterInRoom;

            if (!listenerSealed && !emitterSealed)
            {
                if (walls >= 1)
                {
                    r.CutoffHz = walls >= 2 ? 380f : 650f;
                    r.GainScale = walls >= 2 ? 0.40f : 0.58f;
                    if (d > 180f)
                    {
                        float airHz = AcousticPhysics.ComputeDistanceAirAbsorptionHz(d, ambientAirDensity);
                        if (airHz < r.CutoffHz) r.CutoffHz = airHz;
                    }
                    r.IsOccluded = true;
                    return r;
                }

                if (d > 180f)
                    r.CutoffHz = AcousticPhysics.ComputeDistanceAirAbsorptionHz(d, ambientAirDensity);
                r.IsOccluded = d > 220f;
                return r;
            }

            if (listenerInCockpit && !emitterSealed)
            {
                r.CutoffHz = walls >= 2 ? 280f : 340f;
                r.GainScale = walls >= 2 ? 0.34f : 0.42f;
                r.IsOccluded = true;
                return r;
            }

            if (walls >= 2)
            {
                r.CutoffHz = 320f;
                r.GainScale = 0.36f;
            }
            else
            {
                r.CutoffHz = listenerGridId != emitterGridId ? 360f : 450f;
                r.GainScale = 0.45f;
            }
            r.IsOccluded = true;
            return r;
        }

        /// <summary>SE 1.211 MyAudioEffectDefinition.Init mapping: clamp(2 sin(pi fc / fs), 0.002, 1). NaN or >= fs/6 -> 1 (pass-through).</summary>
        public static float HzToXAudio2FilterFreq(float cutoffHz, float sampleRate = DefaultSampleRate)
        {
            if (IsBad(cutoffHz) || IsBad(sampleRate) || sampleRate <= 1f) return 1f;
            if (cutoffHz >= sampleRate / 6f) return 1f;
            if (cutoffHz <= 0f) return 0.002f;
            float f = 2f * (float)Math.Sin(Math.PI * cutoffHz / sampleRate);
            if (IsBad(f)) return 1f;
            return Clamp(f, 0.002f, 1.0f);
        }

        /// <summary>Windows SDK xaudio2.h one-pole coefficient, with a minimum safe coefficient of 0.002.</summary>
        public static float HzToXAudio2OnePoleCoefficient(float cutoffHz, float sampleRate)
        {
            if (IsBad(cutoffHz) || IsBad(sampleRate) || sampleRate <= 1f || cutoffHz >= sampleRate) return 1f;
            if (cutoffHz <= 0f) return 0.002f;
            float term = 1f - 2f * cutoffHz / sampleRate;
            return Clamp(1f - term * term, 0.002f, 1f);
        }

        public static float OnePoleToBiquadCutoff(float coefficient)
        {
            if (coefficient >= 1f) return 1f;
            return Math.Min(1f, coefficient / (float)Math.Sqrt(1f - coefficient));
        }

        public static float ComposeFilterCutoff(float vanillaNormalizedFreq, float bt5NormalizedFreq)
        {
            float a = IsBad(vanillaNormalizedFreq) ? 1f : Clamp(vanillaNormalizedFreq, 0.002f, 1f);
            float b = IsBad(bt5NormalizedFreq) ? 1f : Clamp(bt5NormalizedFreq, 0.002f, 1f);
            return Math.Min(a, b);
        }
    }
}
