using System;
using VRageMath;

namespace Revale.Acoustics
{
    /// <summary>Gas/thermal description of a planet atmosphere used to derive the real speed of sound.</summary>
    public struct AtmosphereGasProfile
    {
        public float Gamma;
        public float MolarMassKgPerMol;
        public float SurfaceTempK;
        public float LapseRateKPerKm;
        public float MinTempK;

        public AtmosphereGasProfile(float gamma, float molarMassKgPerMol, float surfaceTempK, float lapseRateKPerKm, float minTempK)
        {
            Gamma = gamma;
            MolarMassKgPerMol = molarMassKgPerMol;
            SurfaceTempK = surfaceTempK;
            LapseRateKPerKm = lapseRateKPerKm;
            MinTempK = minTempK;
        }

        public static AtmosphereGasProfile EarthLike
        {
            get { return new AtmosphereGasProfile(1.4f, 0.028965f, 288.15f, 6.5f, 216.65f); }
        }

        public static AtmosphereGasProfile ColdCo2Mars
        {
            get { return new AtmosphereGasProfile(1.29f, 0.04401f, 210f, 2.5f, 150f); }
        }

        public static AtmosphereGasProfile HotDesertPertam
        {
            get { return new AtmosphereGasProfile(1.4f, 0.028965f, 320f, 8.0f, 250f); }
        }

        public static AtmosphereGasProfile DenseAlienTitan
        {
            get { return new AtmosphereGasProfile(1.4f, 0.028f, 94f, 1.0f, 70f); }
        }

        /// <summary>Name/density heuristic; never allocates (ordinal-ignore-case IndexOf only).</summary>
        public static AtmosphereGasProfile SelectFromPlanetHint(string generatorOrName, float surfaceGravity, float baseAirDensity)
        {
            if (!string.IsNullOrEmpty(generatorOrName))
            {
                if (Has(generatorOrName, "mars")) return ColdCo2Mars;
                if (Has(generatorOrName, "pertam") || Has(generatorOrName, "desert")) return HotDesertPertam;
                if (Has(generatorOrName, "titan") || Has(generatorOrName, "alien")) return DenseAlienTitan;
                if (Has(generatorOrName, "earth")) return EarthLike;
            }
            float dens = (float.IsNaN(baseAirDensity) || baseAirDensity < 0f) ? 1f : baseAirDensity;
            float g = (float.IsNaN(surfaceGravity) || surfaceGravity < 0f) ? 1f : surfaceGravity;
            if (dens >= 1.6f) return DenseAlienTitan;
            if (dens < 0.5f && g < 0.7f) return ColdCo2Mars;
            return EarthLike;
        }

        static bool Has(string s, string token)
        {
            return s.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    /// <summary>Pure, allocation-free acoustic math (speed of sound, coupling, Doppler, delay, absorption, bone conduction).</summary>
    public static class AcousticPhysics
    {
        public const float DefaultMach1Mps = 120.0f;
        public const float MinMach1Mps = 60.0f;
        public const float MaxMach1Mps = 400.0f;

        public const float RealAirSpeedAt288K = 340.2f;
        public const float RefTempK = 288.15f;
        public const float RefGamma = 1.4f;
        public const float RefMolarMassKgPerMol = 0.028965f;
        public const float UniversalGasR = 8.3144626f;

        public const float SteelBoneWaveSpeedMps = 5000.0f;
        public const float MinDelayDistanceM = 35.0f;
        public const float MaxDelaySec = 8.0f;
        public const float MaxSourceVoiceFreqRatio = 2.0f;

        public const float MinDopplerFactor = 0.55f;
        public const float MaxDopplerFactor = 1.65f;
        public const float MinCraftDopplerRelSpeedMps = 18.0f;
        public const float FullCraftDopplerRelSpeedMps = 35.0f;

        public const float MinCEffMps = 35f;
        public const float MaxCEffMps = 500f;
        public const float VacuumAirDensity = 0.015f;

        static bool IsBad(float v)
        {
            return float.IsNaN(v) || float.IsInfinity(v);
        }

        static float Clamp(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static float Saturate(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        static float Smooth(float t)
        {
            t = Saturate(t);
            return t * t * (3f - 2f * t);
        }

        /// <summary>c_eff = (refMach1 / 340.2) * sqrt(gamma R T / M), clamped to [35, 500].</summary>
        public static float ComputeScaledSpeedOfSound(float refMach1Mps, float tempK, AtmosphereGasProfile gas)
        {
            float mach = IsBad(refMach1Mps) ? DefaultMach1Mps : Clamp(refMach1Mps, MinMach1Mps, MaxMach1Mps);
            float t = IsBad(tempK) || tempK < 1f ? RefTempK : tempK;
            float gamma = IsBad(gas.Gamma) || gas.Gamma <= 1f ? RefGamma : gas.Gamma;
            float mol = IsBad(gas.MolarMassKgPerMol) || gas.MolarMassKgPerMol <= 1e-4f ? RefMolarMassKgPerMol : gas.MolarMassKgPerMol;
            float cReal = (float)Math.Sqrt((double)gamma * UniversalGasR * t / mol);
            float lambda = mach / RealAirSpeedAt288K;
            float c = lambda * cReal;
            if (IsBad(c)) return mach;
            return Clamp(c, MinCEffMps, MaxCEffMps);
        }

        /// <summary>Tropospheric lapse from surface temperature down to MinTempK.</summary>
        public static float ComputeLocalTempK(AtmosphereGasProfile gas, float altitudeMeters)
        {
            float surf = IsBad(gas.SurfaceTempK) || gas.SurfaceTempK < 1f ? RefTempK : gas.SurfaceTempK;
            float alt = IsBad(altitudeMeters) || altitudeMeters < 0f ? 0f : altitudeMeters;
            float lapse = IsBad(gas.LapseRateKPerKm) || gas.LapseRateKPerKm < 0f ? 0f : gas.LapseRateKPerKm;
            float min = IsBad(gas.MinTempK) || gas.MinTempK < 1f ? 1f : gas.MinTempK;
            float t = surf - lapse * alt * 0.001f;
            if (t < min) t = min;
            return t > surf ? surf : t;
        }

        /// <summary>Air-density-driven coupling: 0 in vacuum, 0.65 at 0.35, 1.0 at 1 atm, 1.15 at >= 2 atm.</summary>
        public static float ComputeAcousticCoupling(float airDensity)
        {
            if (IsBad(airDensity) || airDensity <= VacuumAirDensity) return 0f;
            if (airDensity < 0.35f)
                return 0.65f * Smooth((airDensity - VacuumAirDensity) / (0.35f - VacuumAirDensity));
            if (airDensity < 1f)
                return 0.65f + 0.35f * Smooth((airDensity - 0.35f) / 0.65f);
            if (airDensity < 2f)
                return 1f + 0.15f * Smooth(airDensity - 1f);
            return 1.15f;
        }

        /// <summary>
        /// Air-relative Doppler frequency factor (listener receiving from emitter). approachingMach = emitter speed
        /// toward the listener / cEff (positive when approaching).
        /// </summary>
        public static float ComputeAirRelativeDoppler(
            Vector3D listenerPos, Vector3 listenerVel, Vector3D emitterPos, Vector3 emitterVel, Vector3 windVel,
            float cEffMps, float dopplerScaler, out float approachingMach)
        {
            approachingMach = 0f;
            if (IsBad(cEffMps) || cEffMps < 1f) return 1f;
            double dx = listenerPos.X - emitterPos.X;
            double dy = listenerPos.Y - emitterPos.Y;
            double dz = listenerPos.Z - emitterPos.Z;
            double distSq = dx * dx + dy * dy + dz * dz;
            if (double.IsNaN(distSq) || distSq < 1e-4) return 1f;
            double inv = 1.0 / Math.Sqrt(distSq);
            float nx = (float)(dx * inv), ny = (float)(dy * inv), nz = (float)(dz * inv);

            float uL = (listenerVel.X - windVel.X) * nx + (listenerVel.Y - windVel.Y) * ny + (listenerVel.Z - windVel.Z) * nz;
            float uS = (emitterVel.X - windVel.X) * nx + (emitterVel.Y - windVel.Y) * ny + (emitterVel.Z - windVel.Z) * nz;
            if (IsBad(uL) || IsBad(uS)) return 1f;

            approachingMach = uS / cEffMps;
            float floorV = 0.05f * cEffMps;
            float denom = Math.Max(floorV, cEffMps - uS);
            float num = Math.Max(floorV, cEffMps - uL);
            float rawD = num / denom;
            float scaler = IsBad(dopplerScaler) ? 1f : Clamp(dopplerScaler, 0f, 2f);
            float d = 1f + (rawD - 1f) * scaler;
            if (IsBad(d)) return 1f;
            return Clamp(d, MinDopplerFactor, MaxDopplerFactor);
        }
        public static float ComputeCraftDopplerBlend(Vector3 listenerVel, Vector3 emitterVel)
        {
            float dx = emitterVel.X - listenerVel.X;
            float dy = emitterVel.Y - listenerVel.Y;
            float dz = emitterVel.Z - listenerVel.Z;
            if (IsBad(dx) || IsBad(dy) || IsBad(dz)) return 0f;
            float speed = (float)Math.Sqrt((double)dx * dx + (double)dy * dy + (double)dz * dz);
            if (IsBad(speed) || speed <= MinCraftDopplerRelSpeedMps) return 0f;
            if (speed >= FullCraftDopplerRelSpeedMps) return 1f;
            return Smooth((speed - MinCraftDopplerRelSpeedMps) / (FullCraftDopplerRelSpeedMps - MinCraftDopplerRelSpeedMps));
        }

        public static float ComputeCraftDoppler(Vector3D listenerPos, Vector3 listenerVel, Vector3D emitterPos, Vector3 emitterVel,
            Vector3 windVel, float cEffMps, float dopplerScaler, out float approachingMach)
        {
            float blend = ComputeCraftDopplerBlend(listenerVel, emitterVel);
            if (blend <= 0f)
            {
                approachingMach = 0f;
                return 1f;
            }
            float raw = ComputeAirRelativeDoppler(listenerPos, listenerVel, emitterPos, emitterVel, windVel, cEffMps, dopplerScaler, out approachingMach);
            float result = Clamp(1f + (raw - 1f) * blend, MinDopplerFactor, MaxDopplerFactor);
            return Math.Abs(result - 1f) < 0.001f ? 1f : result;
        }

        public static float ComputeFinalFrequencyRatio(float baseCuePitch, float dopplerFactor)
        {
            float p = IsBad(baseCuePitch) ? 1f : baseCuePitch;
            float d = IsBad(dopplerFactor) ? 1f : dopplerFactor;
            return Clamp(p * d, 0.01f, MaxSourceVoiceFreqRatio);
        }

        /// <summary>1 below Mach 0.98, smooth fade to 0.08 at Mach 1.05 and beyond.</summary>
        public static float ComputeSupersonicApproachGain(float approachingMach)
        {
            if (IsBad(approachingMach) || approachingMach <= 0.98f) return 1f;
            float t = Smooth((approachingMach - 0.98f) / (1.05f - 0.98f));
            return 1f + (0.08f - 1f) * t;
        }

        public static float ComputeArrivalDelaySec(float distM, float cEffMps, float minDistM = MinDelayDistanceM)
        {
            if (IsBad(distM) || IsBad(cEffMps) || IsBad(minDistM) || distM <= minDistM) return 0f;
            return Math.Min(MaxDelaySec, distM / Math.Max(35f, cEffMps));
        }

        /// <summary>Low-pass corner (Hz) for air absorption: 20 kHz near, ~1.4 kHz at 1200 m (sea-level density), brighter in thin air.</summary>
        public static float ComputeDistanceAirAbsorptionHz(float distM, float airDensity)
        {
            float d = IsBad(distM) || distM < 0f ? 0f : distM;
            float dens = IsBad(airDensity) ? 1f : Clamp(airDensity, 0f, 1f);
            // ln(20000/1400) / 1200
            const float k = 0.0022159f;
            float thinBoost = 1f + 0.35f * (1f - dens);
            float hz = 20000f * (float)Math.Exp(-k * d / thinBoost);
            return Clamp(hz, 200f, 20000f);
        }

        public static void ComputeBoneConduction(float distM, float impulseStrength, out float delaySec, out float gain, out float cutoffHz)
        {
            float d = IsBad(distM) || distM < 0f ? 0f : distM;
            float s = IsBad(impulseStrength) ? 0f : impulseStrength;
            delaySec = Clamp(d / SteelBoneWaveSpeedMps, 0f, 0.25f);
            gain = Clamp(s / (1f + d * 0.018f), 0f, 1f);
            float t = Saturate(d / 150f);
            cutoffHz = 420f + (210f - 420f) * t;
        }

        /// <summary>
        /// Converts SE 1.211 camera-relative MyEntity3DSoundEmitter.SourcePosition (worldPos - MainCamera.Position)
        /// back into world-space coordinates for grid room lookup and world-aligned Doppler.
        /// </summary>
        public static Vector3D ResolveEmitterWorldPosition(Vector3D cameraWorldPos, Vector3D cameraRelativeSourcePos)
        {
            return cameraWorldPos + cameraRelativeSourcePos;
        }

        /// <summary>
        /// Converts a world-space listener position into HopelessCaverns planet storage-local metres
        /// (cam - planet.PositionLeftBottomCorner) required by voxelbridge.1.iscave.
        /// </summary>
        public static Vector3D ComputePlanetStorageLocal(Vector3D cameraWorldPos, Vector3D planetLeftBottomCorner)
        {
            return cameraWorldPos - planetLeftBottomCorner;
        }
    }
}
