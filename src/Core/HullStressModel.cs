using System;
using VRageMath;

namespace Revale.Acoustics
{
    public enum HullGroanTier : byte
    {
        None = 0,
        LightCreak = 1,
        HeavyGroan = 2,
        DeepCrush = 3
    }

    public struct HullStressInput
    {
        public bool OnGrid;
        public bool IsLargeGrid;
        public bool IsUnderwater;
        public bool IsStaticGrid;
        public float GridMassKg;
        public Vector3 GridVelocity;
        public bool HasPrevVelocity;
        public float UnderwaterDepthM;
        public float GravityG;
        public float ExternalCrushRatio01;
        public float AmbientAirDensity;
        public float RoomOxygen01;
    }

    public struct HullGroanTrigger
    {
        public HullGroanTier Tier;
        public float Volume;
        public float Pitch;
    }

    /// <summary>Hull stress accumulator (maneuver G-load + impact impulse + hydrostatic crush) -> rate-limited groan trigger. Zero-alloc.</summary>
    public sealed class HullStressModel
    {
        public const float MinSubmergedGroanDepthM = 5.0f;
        public const float ManeuverAccelThresholdMps2 = 22f;
        public const float TeleportAccelMps2 = 400f;
        public const float ImpulseTauSec = 2.5f;
        public const float MinTriggerStress = 0.18f;
        public const float CooldownLightSec = 6.5f;
        public const float CooldownCrushSec = 1.6f;

        readonly object _lock = new object();
        Vector3 _prevVel;
        bool _hasPrev;
        float _smoothAccel;
        float _impulse;
        double _lastGroanSec = -1e9;
        uint _rngState = 0x9E3779B9u;

        public float CurrentStress01 { get; private set; }
        public float LastGLoad { get; private set; }
        public float LastHydroRatio { get; private set; }

        static bool IsBad(float v)
        {
            return float.IsNaN(v) || float.IsInfinity(v);
        }

        static float Saturate(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        public void Reset()
        {
            lock (_lock)
            {
                _prevVel = Vector3.Zero;
                _hasPrev = false;
                _smoothAccel = 0f;
                _impulse = 0f;
                _lastGroanSec = -1e9;
                _rngState = 0x9E3779B9u;
                CurrentStress01 = 0f;
                LastGLoad = 0f;
                LastHydroRatio = 0f;
            }
        }

        /// <summary>safe..crush bar maps to 0.25..1.0 (unbounded above, capped at 2); below safe scales 0..0.25.</summary>
        public static float ComputeHydrostaticStressRatio(float depthM, float gravityG, bool isLargeGrid)
        {
            if (IsBad(depthM) || IsBad(gravityG) || depthM <= 0f || gravityG <= 0f) return 0f;
            float pBar = 1025f * 9.81f * gravityG * depthM / 1e5f;
            float safe = isLargeGrid ? 12f : 8f;
            float crush = isLargeGrid ? 28f : 18f;
            float r = pBar <= safe
                ? 0.25f * pBar / safe
                : 0.25f + 0.75f * (pBar - safe) / (crush - safe);
            return r > 2f ? 2f : r;
        }

        public void NotifyImpulse(float separatingSpeedMps, float explosionDamageOrRadius, bool onPlayerGrid)
        {
            float s = IsBad(separatingSpeedMps) || separatingSpeedMps < 0f ? 0f : separatingSpeedMps;
            float e = IsBad(explosionDamageOrRadius) || explosionDamageOrRadius < 0f ? 0f : explosionDamageOrRadius;
            float add = Saturate((s - 4f) / 20f) * 0.8f + Saturate(e / 50f) * 0.6f;
            if (!onPlayerGrid) add *= 0.35f;
            lock (_lock)
            {
                _impulse = Math.Min(1f, _impulse + add);
            }
        }

        float NextJitter()
        {
            uint x = _rngState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _rngState = x;
            return ((x & 0xFFFFu) / 65535f) * 2f - 1f;
        }

        public void Step(double dtSec, double nowSec, HullStressInput input, out HullGroanTrigger trigger)
        {
            trigger = new HullGroanTrigger();

            lock (_lock)
            {
                bool submerged = input.IsUnderwater && !IsBad(input.UnderwaterDepthM)
                    && input.UnderwaterDepthM >= MinSubmergedGroanDepthM;
                bool externalCrush = !IsBad(input.ExternalCrushRatio01) && input.ExternalCrushRatio01 > 0f;
                bool inSubmarineRegime = submerged || externalCrush;
                if (!input.OnGrid || !inSubmarineRegime)
                {
                    _hasPrev = false;
                    _smoothAccel = 0f;
                    _impulse = 0f;
                    CurrentStress01 = 0f;
                    LastGLoad = 0f;
                    LastHydroRatio = 0f;
                    return;
                }

                bool dtOk = !double.IsNaN(dtSec) && dtSec > 0.0 && dtSec <= 0.5;
                Vector3 v = input.GridVelocity;
                if (IsBad(v.X) || IsBad(v.Y) || IsBad(v.Z)) v = Vector3.Zero;

                if (dtOk)
                {
                    if (_hasPrev && input.HasPrevVelocity)
                    {
                        float dx = v.X - _prevVel.X, dy = v.Y - _prevVel.Y, dz = v.Z - _prevVel.Z;
                        float accel = (float)(Math.Sqrt(dx * dx + dy * dy + dz * dz) / dtSec);
                        if (accel <= TeleportAccelMps2)
                        {
                            float k = 1f - (float)Math.Exp(-dtSec / 0.25);
                            _smoothAccel += (accel - _smoothAccel) * k;
                        }
                    }

                    _impulse *= (float)Math.Exp(-dtSec / ImpulseTauSec);
                }

                _prevVel = v;
                _hasPrev = true;
                LastGLoad = input.IsStaticGrid ? 0f : _smoothAccel / 9.81f;

                float maneuver = !input.IsStaticGrid && _smoothAccel > ManeuverAccelThresholdMps2
                    ? Saturate((_smoothAccel - ManeuverAccelThresholdMps2) / 38f) * 0.7f
                    : 0f;

                float hydro = ComputeHydrostaticStressRatio(input.UnderwaterDepthM, input.GravityG, input.IsLargeGrid);
                LastHydroRatio = hydro;
                float ext = IsBad(input.ExternalCrushRatio01) ? 0f : Math.Min(2f, Math.Max(0f, input.ExternalCrushRatio01));
                float ratio = Math.Max(hydro, ext);
                float hydroStress = Saturate((ratio - 0.25f) / 0.75f);

                float impulse = Saturate(_impulse);
                float stress = 1f - (1f - maneuver) * (1f - impulse) * (1f - hydroStress);
                CurrentStress01 = Saturate(stress);

                if (!dtOk || CurrentStress01 < MinTriggerStress) return;

                float t = Saturate((CurrentStress01 - MinTriggerStress) / (0.85f - MinTriggerStress));
                double cooldown = CooldownLightSec + (CooldownCrushSec - CooldownLightSec) * t;
                if (nowSec - _lastGroanSec < cooldown) return;

                // Hull conduction keeps this audible on-grid; air-borne path is full level, vacuum structure-borne is quieter.
                bool air = (!IsBad(input.AmbientAirDensity) && input.AmbientAirDensity > AcousticPhysics.VacuumAirDensity)
                    || (!IsBad(input.RoomOxygen01) && input.RoomOxygen01 > AcousticPhysics.VacuumAirDensity);
                float audibility = air ? 1f : 0.7f;

                float s = CurrentStress01;
                HullGroanTier tier = s >= 0.75f ? HullGroanTier.DeepCrush : (s >= 0.4f ? HullGroanTier.HeavyGroan : HullGroanTier.LightCreak);

                float mass = IsBad(input.GridMassKg) || input.GridMassKg < 1000f ? 1000f : input.GridMassKg;
                float massT = Saturate((float)(Math.Log10(mass / 1000.0) / Math.Log10(5000.0)));
                float pitch = 1.08f + (0.84f - 1.08f) * massT;
                if (input.IsLargeGrid) pitch -= 0.02f;
                pitch *= 1f + 0.04f * NextJitter();
                pitch = pitch < 0.84f ? 0.84f : (pitch > 1.08f ? 1.08f : pitch);

                trigger.Tier = tier;
                trigger.Volume = (0.35f + 0.65f * s) * audibility;
                trigger.Pitch = pitch;
                _lastGroanSec = nowSec;
                _impulse *= 0.6f;
            }
        }
    }
}
