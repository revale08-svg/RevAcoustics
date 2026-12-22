using System;
using System.Runtime.InteropServices;

namespace Revale.Acoustics
{
    public enum DistantTailTier : byte
    {
        Near = 0,
        Mid = 1,
        Far = 2
    }

    public enum DirectionalEmitterKind : byte
    {
        None = 0,
        Thruster = 1,
        Weapon = 2,
        Speaker = 3
    }

    public struct EchoSettings
    {
        public float WetDryMix; // 0..0.55 (XAPO valid 0..1)
        public float Feedback;  // 0..0.45 (XAPO valid 0..1, capped to prevent runaway)
        public float DelayMs;   // 1..2000 (XAPO valid 1..2000, NEVER 0)
        public bool Active;

        public static EchoSettings Bypass
        {
            get
            {
                return new EchoSettings
                {
                    WetDryMix = 0f,
                    Feedback = 0f,
                    DelayMs = 180f,
                    Active = false
                };
            }
        }
    }

    /// <summary>
    /// Exact 12-byte little-endian FXECHO_PARAMETERS serializer (WetDryMix @ 0, Feedback @ 4, Delay @ 8).
    /// Zero allocations; clamps every field into Microsoft xapofx.h legal bounds (Delay >= 1 ms).
    /// </summary>
    public static class NativeEchoParameters
    {
        public const int ByteSize = 12;

        // Official Microsoft xapofx.h CLSID_FXEcho (SharpDX 4.2.0's XAPOFx.CreateFX forgets XAudio2Version.Version29
        // and throws NotSupportedException, even though Windows 10/11 xaudio2_9.dll exports CreateFX natively).
        public static readonly Guid ClsidFxEcho = new Guid("5039D740-F736-449A-84D3-A56202557B87");

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct FxEchoInitData
        {
            public float MaxDelay;
        }

        [DllImport("xaudio2_9.dll", EntryPoint = "CreateFX", CallingConvention = CallingConvention.Cdecl)]
        static extern int NativeCreateFX(ref Guid clsid, out IntPtr pEffect, ref FxEchoInitData pInitData, uint initDataByteSize);

        /// <summary>
        /// Creates a native Windows xaudio2_9.dll FXEcho IUnknown* with the requested maximum delay buffer (1..2000 ms).
        /// Caller owns the returned COM reference (wrap in SharpDX.ComObject or Marshal.Release).
        /// </summary>
        public static IntPtr CreateNativeFXEcho(float maxDelayMs)
        {
            float clampedMax = Clamp(maxDelayMs, 1f, 2000f, 2000f);
            Guid clsid = ClsidFxEcho;
            FxEchoInitData init = new FxEchoInitData { MaxDelay = clampedMax };
            IntPtr pEffect;
            int hr = NativeCreateFX(ref clsid, out pEffect, ref init, 4u);
            if (hr != 0 || pEffect == IntPtr.Zero)
                throw new COMException("xaudio2_9.dll CreateFX(CLSID_FXEcho) failed", hr);
            return pEffect;
        }

        [StructLayout(LayoutKind.Explicit)]
        struct FloatBits
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public uint U;
        }

        public static void Write(ref EchoSettings s, byte[] dst)
        {
            if (dst == null || dst.Length < ByteSize)
                throw new ArgumentException("Buffer must be at least 12 bytes", "dst");

            float wet = Clamp(s.Active ? s.WetDryMix : 0f, 0f, 0.65f, 0f);
            float fb = Clamp(s.Active ? s.Feedback : 0f, 0f, 0.50f, 0f);
            float delay = Clamp(s.DelayMs, 1f, 2000f, 180f);

            WriteFloat(dst, 0, wet);
            WriteFloat(dst, 4, fb);
            WriteFloat(dst, 8, delay);
        }

        public static EchoSettings Read(byte[] src)
        {
            if (src == null || src.Length < ByteSize)
                throw new ArgumentException("Buffer must be at least 12 bytes", "src");

            float wet = ReadFloat(src, 0);
            float fb = ReadFloat(src, 4);
            float delay = ReadFloat(src, 8);
            return new EchoSettings
            {
                WetDryMix = wet,
                Feedback = fb,
                DelayMs = delay,
                Active = wet > 0.001f
            };
        }

        public static bool Differs(ref EchoSettings a, ref EchoSettings b)
        {
            if (a.Active != b.Active) return true;
            if (!a.Active && !b.Active) return false;
            return Abs(a.WetDryMix - b.WetDryMix) > 0.005f
                || Abs(a.Feedback - b.Feedback) > 0.005f
                || Abs(a.DelayMs - b.DelayMs) > 4.0f;
        }

        static void WriteFloat(byte[] dst, int off, float v)
        {
            FloatBits fb = new FloatBits { F = v };
            uint u = fb.U;
            dst[off + 0] = (byte)(u & 0xFFu);
            dst[off + 1] = (byte)((u >> 8) & 0xFFu);
            dst[off + 2] = (byte)((u >> 16) & 0xFFu);
            dst[off + 3] = (byte)((u >> 24) & 0xFFu);
        }

        static float ReadFloat(byte[] src, int off)
        {
            uint u = (uint)src[off + 0]
                | ((uint)src[off + 1] << 8)
                | ((uint)src[off + 2] << 16)
                | ((uint)src[off + 3] << 24);
            return new FloatBits { U = u }.F;
        }

        static float Clamp(float v, float lo, float hi, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static float Abs(float v) { return v < 0f ? -v : v; }
    }

    /// <summary>
    /// Pure, zero-alloc Tier-1 shooter acoustics DSP math (compiles under both live and ACOUSTICS_NO_GAME):
    ///   1. Continuous ISO 9613-1 inspired distance air absorption + weather humidity LPF.
    ///   2. Hysteretic Near/Mid/Far outdoor distance-tail routing & open-air battlefield reverb profile.
    ///   3. Directional radiation cones for thrusters, weapons/turrets, and speakers.
    ///   4. Outdoor terrain/canyon wall slapback echo estimator (FXEcho parameters).
    /// </summary>
    public static class ShooterAcousticsModel
    {
        public const float AirAbsorptionStartM = 25f;
        public const float AirAbsorptionFloorHz = 950f;
        public const float CarryStartM = 45f;
        public const float MaxCarryGain = 2.7f;
        public const float MaxOutdoorWetGain = 0.85f;

        public const float MidEnterDistM = 48f;
        public const float MidExitDistM = 40f;
        public const float FarEnterDistM = 155f;
        public const float FarExitDistM = 140f;

        public const float MidWetSendGain = 0.62f;
        public const float FarWetSendGain = 1.08f;
        public const float MidDrySendGain = 0.80f;
        public const float FarDrySendGain = 0.49f;
        static readonly string[] WeaponCueMarkers =
            { "Missile", "Rocket", "Cannon", "Gun", "Shot", "Rifle", "Gatling", "Artillery", "Turret" };

        public const float ConeFadeStartM = 3.0f;
        public const float ConeFadeEndM = 8.0f;

        public const float CanyonMinWallDistM = 14f;
        public const float CanyonMaxWallDistM = 180f;

        static bool IsBad(float v) { return float.IsNaN(v) || float.IsInfinity(v); }
        static float Clamp(float v, float lo, float hi)
        {
            if (IsBad(v)) return lo;
            return v < lo ? lo : (v > hi ? hi : v);
        }

        /// <summary>
        /// Continuous distance-based atmospheric high-frequency air absorption cutoff (Hz).
        /// Returns 20000 Hz (transparent) in vacuum, within 25 m, or when strength <= 0.
        /// Higher humidity/rain/fog increases HF absorption rate smoothly.
        /// </summary>
        public static float ComputeDistanceAirAbsorptionHz(
            float distM, float airDensity, float weatherHumidity01, float strength)
        {
            if (IsBad(distM) || IsBad(airDensity) || IsBad(strength)) return 20000f;
            if (strength <= 0f || airDensity <= AcousticPhysics.VacuumAirDensity || distM <= AirAbsorptionStartM)
                return 20000f;

            float density = Clamp((airDensity - AcousticPhysics.VacuumAirDensity)
                / (1f - AcousticPhysics.VacuumAirDensity), 0f, 2f);
            float x = (distM - AirAbsorptionStartM) / 28f * density
                * Clamp(strength, 0f, 2f) * (1f + 0.55f * Clamp(weatherHumidity01, 0f, 1f));
            return AirAbsorptionFloorHz + (20000f - AirAbsorptionFloorHz) / (1f + x * (1f + 0.12f * x));
        }

        public static float SpatialAirDensity(float ambient, float oxygen, bool sealedListener)
        {
            return sealedListener ? Math.Max(ambient, oxygen) : ambient;
        }

        public static bool AllowsOutdoorTail(AcousticEnvironment environment, bool inRoom, bool inClosedCockpit, float density)
        {
            return environment == AcousticEnvironment.OpenOutdoors && !inRoom && !inClosedCockpit
                && !IsBad(density) && density > AcousticPhysics.VacuumAirDensity;
        }

        public static bool IsExplosionCue(string cue)
        {
            return !string.IsNullOrEmpty(cue)
                && (HasMarker(cue, "Expl") || HasMarker(cue, "Warhead")
                    || HasMarker(cue, "Detonat") || HasMarker(cue, "Blast") || HasMarker(cue, "ShellEpl"));
        }

        static bool HasMarker(string cue, string marker)
        {
            return cue.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsWeaponCue(string cue)
        {
            if (string.IsNullOrEmpty(cue)) return false;
            for (int i = 0; i < WeaponCueMarkers.Length; i++)
                if (HasMarker(cue, WeaponCueMarkers[i])) return true;
            return false;
        }

        public static float ComputeCarryGain(float distM, float maxDistM)
        {
            if (IsBad(distM) || IsBad(maxDistM) || distM <= CarryStartM || distM >= maxDistM)
                return 1f;

            float t = Clamp((distM - CarryStartM) / 135f, 0f, 1f);
            float tier = Clamp(maxDistM * 0.25f / 300f, 0f, 1f);
            // Keen owns audibility at the end of the cue's range; smoothly return to unity there.
            float end = Clamp((maxDistM - distM) / (0.1f * maxDistM), 0f, 1f);
            return 1f + (MaxCarryGain - 1f) * tier * t * t * (3f - 2f * t) * end * end * (3f - 2f * end);
        }

        // Reserve headroom against coherent full-scale input channels, using Keen's already attenuated pan.
        public static float LimitCarryGain(float carry, float gain, float volume, float[] matrix, int src, int dst)
        {
            if (!(carry > 1f) || IsBad(carry) || IsBad(volume) || matrix == null) return 1f;
            float peak = 0f;
            for (int d = 0; d < dst; d++)
            {
                float sum = 0f;
                for (int s = 0; s < src; s++) sum += Math.Abs(matrix[d * src + s]);
                if (sum > peak) peak = sum;
            }
            return Math.Max(1f, Math.Min(carry, 0.9f / (peak * gain * Math.Abs(volume))));
        }

        /// <summary>
        /// Hysteretic Near/Mid/Far distance-tier classifier for outdoor 3D voices.
        /// Always returns Near when indoors, in closed cockpit, underwater, or in vacuum so room reverb / underwater rules stay untouched.
        /// </summary>
        public static DistantTailTier ClassifyDistanceTier(
            float distM, DistantTailTier current,
            bool inRoom, bool inClosedCockpit, bool isUnderwater, float airDensity)
        {
            if (inRoom || inClosedCockpit || isUnderwater || IsBad(distM) || IsBad(airDensity)
                || airDensity <= AcousticPhysics.VacuumAirDensity)
                return DistantTailTier.Near;

            switch (current)
            {
                case DistantTailTier.Far:
                    if (distM >= FarExitDistM) return DistantTailTier.Far;
                    return distM >= MidExitDistM ? DistantTailTier.Mid : DistantTailTier.Near;

                case DistantTailTier.Mid:
                    if (distM >= FarEnterDistM) return DistantTailTier.Far;
                    return distM >= MidExitDistM ? DistantTailTier.Mid : DistantTailTier.Near;

                default:
                    if (distM >= FarEnterDistM) return DistantTailTier.Far;
                    return distM >= MidEnterDistM ? DistantTailTier.Mid : DistantTailTier.Near;
            }
        }

        /// <summary>
        /// Open-air / battlefield distant-tail FXReverb profile serialized through 57-byte Pack=1 NativeReverbParameters.
        /// Calibrated to PUL-114 operating ranges so distant shots/explosions bloom cleanly without clipping.
        /// </summary>
        public static ReverbProfile ComputeOutdoorTailReverbProfile(
            float canyonFactor01, float airDensity, float weatherHumidity01, float wetScale, float blastEnergy01 = 0f)
        {
            if (IsBad(airDensity) || airDensity <= AcousticPhysics.VacuumAirDensity || IsBad(wetScale) || wetScale <= 0f)
                return ReverbProfile.Dry;

            float canyon = Clamp(canyonFactor01, 0f, 1f);
            float hum = Clamp(weatherHumidity01, 0f, 1f);
            float scale = Clamp(wetScale, 0f, 2f);
            float airFactor = Clamp(airDensity / 0.25f, 0f, 1f);
            float energy = Clamp(blastEnergy01, 0f, 1f);

            ReverbProfile p = new ReverbProfile();
            p.WetGain = Clamp((0.50f + 0.20f * canyon + 0.12f * energy) * airFactor * scale, 0f, MaxOutdoorWetGain);
            p.DecayTimeSec = 1.65f + 1.15f * canyon + 0.9f * energy;
            p.ReflectionsDelayMs = 24f + 30f * canyon;
            p.ReverbDelayMs = 36f + 28f * canyon;
            p.RoomSize = 85f + 15f * canyon;
            p.Density = 62f + 28f * canyon;
            p.EarlyDiffusion = 7f + 4f * canyon;
            p.LateDiffusion = 9f + 4f * canyon;
            p.RoomFilterFreqHz = 4400f - 1400f * hum - 600f * canyon;
            p.RoomFilterMainDb = 0f;
            p.RoomFilterHfDb = -5.5f - 3.5f * hum;
            p.ReflectionsGainDb = 4.5f + 2.5f * canyon;
            p.ReverbGainDb = 6f + 3f * canyon + 1.5f * energy;
            p.HighEqGain = 5f;
            p.HighEqCutoff = 6f;
            p.LowEqGain = 7f;
            p.LowEqCutoff = 4f;
            return p;
        }

        /// <summary>
        /// Directional radiation cone attenuation (gain + LPF cutoff) for thrusters, weapons, and speakers.
        /// cosAngleToListener = dot(unitEmitterAxis, unitDirToListener): +1 = on-axis (exhaust/muzzle/front), -1 = rear.
        /// Smoothly ramps in across 3..8 m so close proximity never causes sudden angle pops.
        /// </summary>
        public static void ComputeEmitterCone(
            DirectionalEmitterKind kind, float cosAngleToListener, float distM, float strength,
            out float gainScale, out float cutoffHz)
        {
            gainScale = 1f;
            cutoffHz = 20000f;
            if (kind == DirectionalEmitterKind.None || IsBad(cosAngleToListener) || IsBad(distM) || IsBad(strength))
                return;
            if (strength <= 0f || distM <= ConeFadeStartM)
                return;

            float distW = distM >= ConeFadeEndM ? 1f : (distM - ConeFadeStartM) / (ConeFadeEndM - ConeFadeStartM);
            float str = Clamp(strength, 0f, 2f);
            float cosA = Clamp(cosAngleToListener, -1f, 1f);

            float innerCos;
            float outerGain;
            float outerCutoffHz;
            switch (kind)
            {
                case DirectionalEmitterKind.Thruster:
                    innerCos = 0.70f; // ~45 deg bright exhaust plume
                    outerGain = 0.58f;
                    outerCutoffHz = 4200f;
                    break;
                case DirectionalEmitterKind.Weapon:
                    innerCos = 0.55f; // ~56 deg muzzle blast cone
                    outerGain = 0.72f;
                    outerCutoffHz = 5600f;
                    break;
                case DirectionalEmitterKind.Speaker:
                    innerCos = 0.50f; // ~60 deg speaker horn
                    outerGain = 0.58f;
                    outerCutoffHz = 4800f;
                    break;
                default:
                    return;
            }

            if (cosA >= innerCos) return;
            float offAxis01 = (innerCos - cosA) / (innerCos + 1f); // 0 at inner edge -> 1 directly behind
            offAxis01 = Clamp(offAxis01, 0f, 1f);
            // Smoothstep curve for natural radiation pattern
            float s = offAxis01 * offAxis01 * (3f - 2f * offAxis01);
            float w = Clamp(s * distW * str, 0f, 1f);

            gainScale = 1f + (outerGain - 1f) * w;
            if (gainScale < 0.35f) gainScale = 0.35f;

            // Log-frequency interpolation for perceptually smooth off-axis brightness drop
            double logHi = Math.Log(20000.0);
            double logLo = Math.Log(outerCutoffHz);
            cutoffHz = (float)Math.Exp(logHi + (logLo - logHi) * w);
            cutoffHz = Clamp(cutoffHz, 2200f, 20000f);
        }

        /// <summary>
        /// Computes outdoor canyon / cliff slapback FXEcho settings from horizontal terrain wall probes.
        /// Open plains / ocean (0..1 wall hits out of 4) produce Active=false; canyons/valleys (2..4 hits) produce crisp slapback.
        /// </summary>
        public static void ComputeCanyonEcho(
            int hitCount, int totalRays, float meanHitDistM, float cEffMps,
            float echoStrength, bool outdoorAtmospheric,
            out float canyonFactor01, out EchoSettings echo)
        {
            canyonFactor01 = 0f;
            echo = EchoSettings.Bypass;
            if (!outdoorAtmospheric || totalRays <= 0 || hitCount <= 1 || IsBad(meanHitDistM) || IsBad(echoStrength) || echoStrength <= 0f)
                return;
            if (meanHitDistM < CanyonMinWallDistM || meanHitDistM > CanyonMaxWallDistM)
                return;

            float hitRatio = Clamp((float)hitCount / totalRays, 0f, 1f);
            // Require >= 2 walls (hitRatio >= 0.45 for 4-ray probe) so a single nearby hillside doesn't echo like a canyon.
            float wallFactor = Clamp((hitRatio - 0.25f) / 0.75f, 0f, 1f);
            // Distance sweet spot: walls 25..135 m away produce strongest distinct outdoor slapback; taper near/far.
            float distProx = 1f - Clamp((meanHitDistM - 60f) / (CanyonMaxWallDistM - 60f), 0f, 0.7f);
            canyonFactor01 = Clamp(wallFactor * distProx, 0f, 1f);
            if (canyonFactor01 < 0.04f)
            {
                canyonFactor01 = 0f;
                return;
            }

            float speed = (IsBad(cEffMps) || cEffMps < 60f) ? AcousticPhysics.DefaultMach1Mps : cEffMps;
            // Real outdoor slapback delay scales off scaled sound speed (clamped to crisp tactical slapback 75..360 ms).
            float rawDelayMs = (2f * meanHitDistM / speed) * 1000f;
            float delayMs = Clamp(rawDelayMs, 75f, 360f);

            float str = Clamp(echoStrength, 0f, 2f);
            float wet = Clamp(canyonFactor01 * 0.40f * str, 0f, 0.55f);
            float fb = Clamp(0.14f + 0.22f * canyonFactor01 * Math.Min(str, 1.25f), 0f, 0.45f);
            if (wet <= 0.005f)
            {
                canyonFactor01 = 0f;
                return;
            }

            echo = new EchoSettings
            {
                WetDryMix = wet,
                Feedback = fb,
                DelayMs = delayMs,
                Active = true
            };
        }
    }

    /// <summary>Bounded blast-energy envelope on the shared outdoor tail; one peak per arriving wave.</summary>
    public sealed class ExplosionTailEnvelope
    {
        readonly object _lock = new object();
        float _energy;

        public void NotifyArrival(float distanceM, float radiusM)
        {
            if (!(distanceM >= 0f) || !(radiusM > 0f) || float.IsInfinity(distanceM) || float.IsInfinity(radiusM))
                return;
            float size = Math.Min(1f, radiusM / 40f);
            float reach = Math.Max(80f, radiusM * 24f);
            float energy = size / (1f + distanceM / reach);
            lock (_lock) _energy = Math.Max(_energy, energy);
        }

        public float Step(double dtSec, bool active)
        {
            lock (_lock)
            {
                if (!active) return _energy = 0f;
                if (_energy == 0f || !(dtSec > 0)) return _energy;
                float current = _energy;
                _energy *= (float)Math.Exp(-dtSec / 1.15);
                if (_energy < 0.005f) _energy = 0f;
                return current;
            }
        }
    }

    /// <summary>
    /// Thread-safe, zero-allocation combat blast ducking & temporary concussion LPF envelope.
    /// Triggered by nearby atmospheric or same-grid explosions; never touches HUD or Music buses.
    /// </summary>
    public sealed class BlastDuckingModel
    {
        public const float MaxDuckDrop = 0.62f;       // gain floor 0.38x on extreme close blast
        public const float ConcussionStartShock = 0.25f;
        public const float ConcussionMinHz = 1150f;
        public const float AttackTauSec = 0.025f;
        public const float HoldDurationSec = 0.12f;
        public const float BaseRecoveryTauSec = 0.85f;
        public const float ExtraRecoveryTauSec = 0.55f;

        readonly object _lock = new object();
        float _targetShock;
        float _envelopeShock;
        float _holdRemainingSec;
        float _lastRecoveryTau = BaseRecoveryTauSec;
        long _triggerCount;

        volatile float _pubShock01;
        volatile float _pubDuckGain = 1f;
        volatile float _pubConcussionHz = 20000f;

        public float CurrentShock01 { get { return _pubShock01; } }
        public float CurrentDuckGain { get { return _pubDuckGain; } }
        public float CurrentConcussionCutoffHz { get { return _pubConcussionHz; } }
        public long TriggerCount { get { lock (_lock) { return _triggerCount; } } }

        public static float ComputeBlastShock01(float distM, float radiusM, float strength)
        {
            if (float.IsNaN(distM) || float.IsInfinity(distM) || float.IsNaN(radiusM) || float.IsInfinity(radiusM)
                || float.IsNaN(strength) || float.IsInfinity(strength) || strength <= 0f)
                return 0f;

            float effRadius = radiusM < 2.0f ? 2.0f : radiusM;
            float maxRange = Math.Max(65f, effRadius * 14f);
            if (distM >= maxRange) return 0f;

            float d = distM < 4.0f ? 4.0f : distM;
            float raw = (effRadius / d) * 1.45f;
            float rangeFade = 1f - (distM / maxRange);
            float str = strength > 2f ? 2f : strength;
            float shock = raw * rangeFade * str;
            return shock < 0.04f ? 0f : (shock > 1f ? 1f : shock);
        }

        public bool NotifyBlast(float distM, float radiusM, float strength)
        {
            float shock = ComputeBlastShock01(distM, radiusM, strength);
            if (shock <= 0f) return false;

            lock (_lock)
            {
                if (shock > _targetShock) _targetShock = shock;
                if (shock > _envelopeShock * 0.5f)
                    _holdRemainingSec = HoldDurationSec + 0.14f * shock;
                _lastRecoveryTau = BaseRecoveryTauSec + ExtraRecoveryTauSec * shock;
                _triggerCount++;
            }
            return true;
        }

        public void Step(double dtSec, bool enabled, float strength)
        {
            if (!enabled || float.IsNaN(strength) || float.IsInfinity(strength) || strength <= 0f)
            {
                Reset();
                return;
            }
            if (double.IsNaN(dtSec) || double.IsInfinity(dtSec) || dtSec <= 0.0)
                return;
            float dt = dtSec > 0.25 ? 0.25f : (float)dtSec;

            float env;
            lock (_lock)
            {
                if (_targetShock > _envelopeShock)
                {
                    float a = 1f - (float)Math.Exp(-dt / AttackTauSec);
                    _envelopeShock += (_targetShock - _envelopeShock) * a;
                    if (_targetShock - _envelopeShock < 0.01f)
                        _envelopeShock = _targetShock;
                }
                else if (_holdRemainingSec > 0f)
                {
                    _holdRemainingSec -= dt;
                    if (_holdRemainingSec < 0f) _holdRemainingSec = 0f;
                }
                else if (_envelopeShock > 0f)
                {
                    _targetShock = 0f;
                    float tau = _lastRecoveryTau > 0.1f ? _lastRecoveryTau : BaseRecoveryTauSec;
                    float r = 1f - (float)Math.Exp(-dt / tau);
                    _envelopeShock += (0f - _envelopeShock) * r;
                    if (_envelopeShock < 0.004f)
                        _envelopeShock = 0f;
                }
                env = _envelopeShock;
            }

            float duckGain = 1f - MaxDuckDrop * env;
            if (duckGain < 0.35f) duckGain = 0.35f;
            if (duckGain > 1f) duckGain = 1f;

            float concHz = 20000f;
            if (env > ConcussionStartShock)
            {
                float ct = (env - ConcussionStartShock) / (1f - ConcussionStartShock);
                if (ct > 1f) ct = 1f;
                double logHi = Math.Log(20000.0);
                double logLo = Math.Log(ConcussionMinHz);
                concHz = (float)Math.Exp(logHi + (logLo - logHi) * ct);
            }

            _pubShock01 = env;
            _pubDuckGain = duckGain;
            _pubConcussionHz = concHz;
        }

        public void Reset()
        {
            lock (_lock)
            {
                _targetShock = 0f;
                _envelopeShock = 0f;
                _holdRemainingSec = 0f;
                _lastRecoveryTau = BaseRecoveryTauSec;
            }
            _pubShock01 = 0f;
            _pubDuckGain = 1f;
            _pubConcussionHz = 20000f;
        }
    }
}
