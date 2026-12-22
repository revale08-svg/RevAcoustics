using System;

namespace Revale.Acoustics
{
    /// <summary>
    /// Pure computation for exterior water audio bulkhead muffling.
    /// Compiles under both normal and ACOUSTICS_NO_GAME; zero allocations.
    /// </summary>
    public static class OutdoorAmbientModel
    {
        public const float RoomWaterCutoffHz = 380f;
        public const float RoomWaterGain = 0.28f;
        public const float CockpitWaterCutoffHz = 320f;
        public const float CockpitWaterGain = 0.24f;
        public const float SmoothTauSec = 0.16f;

        /// <summary>
        /// Returns true for buffered 2D water audio emitter types from HopelessWater / HopelessHydro / Tidewright.
        /// Case-insensitive ordinal prefix/contains matching.
        /// </summary>
        public static bool IsBufferedWaterEmitterType(string emitterTypeFullName)
        {
            if (string.IsNullOrEmpty(emitterTypeFullName)) return false;
            if (emitterTypeFullName.IndexOf("Revale.WaterAudio.", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (emitterTypeFullName.IndexOf("HopelessHydro.WaterAudio", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (emitterTypeFullName.IndexOf("HopelessWater.WaterAudio", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (emitterTypeFullName.IndexOf("Revale.Tidewright.", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>
        /// Returns true ONLY for Jakaria Water Mod exterior water cue names.
        /// Exact ordinal match; returns false for underwater, ambient, underground, weather, and vanilla cues.
        /// </summary>
        public static bool IsExteriorWaterCue(string cueName)
        {
            if (string.IsNullOrEmpty(cueName)) return false;
            return cueName == "JBeach"
                || cueName == "JOcean"
                || cueName == "JSeagull"
                || cueName == "JSplash"
                || cueName == "JExplosionSurface"
                || cueName == "JSizzle";
        }

        /// <summary>
        /// Computes target muffle parameters for exterior water audio when behind bulkheads.
        /// </summary>
        public static void ComputeTargetMuffle(
            bool inRoom, bool inClosedCockpit, bool isUnderwater, bool enabled,
            float mufflingStrength,
            out float cutoffHz, out float gain)
        {
            if (!enabled || isUnderwater || (!inRoom && !inClosedCockpit))
            {
                cutoffHz = 20000f;
                gain = 1f;
                return;
            }

            float strength = mufflingStrength;
            if (float.IsNaN(strength)) strength = 1f;
            if (strength < 0f) strength = 0f;
            if (strength > 2f) strength = 2f;

            if (strength <= 0f)
            {
                cutoffHz = 20000f;
                gain = 1f;
                return;
            }

            float baseCutoff = inClosedCockpit ? CockpitWaterCutoffHz : RoomWaterCutoffHz;
            float baseGain = inClosedCockpit ? CockpitWaterGain : RoomWaterGain;

            gain = 1f + (baseGain - 1f) * strength;
            if (gain < 0.05f) gain = 0.05f;
            if (gain > 1f) gain = 1f;

            if (strength < 1f)
            {
                cutoffHz = baseCutoff + (20000f - baseCutoff) * (1f - strength);
            }
            else
            {
                cutoffHz = baseCutoff / (1f + 0.35f * (strength - 1f));
                if (cutoffHz < 160f) cutoffHz = 160f;
                if (cutoffHz > baseCutoff) cutoffHz = baseCutoff;
            }
        }

        /// <summary>
        /// Exponential smoothing in log-frequency space for cutoff, linear for gain.
        /// Snaps to target when within epsilon.
        /// </summary>
        public static void SmoothMuffle(
            float curCutoffHz, float curGain,
            float targetCutoffHz, float targetGain,
            float dtSec,
            out float nextCutoffHz, out float nextGain)
        {
            // Guard NaN/Inf/invalid dt
            if (float.IsNaN(dtSec) || float.IsInfinity(dtSec) || dtSec <= 0f || dtSec > 0.5f)
            {
                nextCutoffHz = ClampCutoff(targetCutoffHz);
                nextGain = ClampGain(targetGain);
                return;
            }

            float cc = ClampCutoff(curCutoffHz);
            float cg = ClampGain(curGain);
            float tc = ClampCutoff(targetCutoffHz);
            float tg = ClampGain(targetGain);

            float alpha = 1f - (float)Math.Exp(-dtSec / SmoothTauSec);

            // Smooth cutoff in log-frequency space
            float logCur = (float)Math.Log(cc);
            float logTarget = (float)Math.Log(tc);
            float logNext = logCur + alpha * (logTarget - logCur);
            nextCutoffHz = (float)Math.Exp(logNext);

            // Smooth gain linearly
            nextGain = cg + alpha * (tg - cg);

            // Snap to target when close enough
            float relCutoffDiff = Math.Abs(nextCutoffHz - tc) / tc;
            if (relCutoffDiff < 0.002f && Math.Abs(nextGain - tg) < 0.0005f)
            {
                nextCutoffHz = tc;
                nextGain = tg;
            }

            nextCutoffHz = ClampCutoff(nextCutoffHz);
            nextGain = ClampGain(nextGain);
        }

        static float ClampCutoff(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return 20000f;
            if (v < 100f) return 100f;
            if (v > 20000f) return 20000f;
            return v;
        }

        static float ClampGain(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return 1f;
            if (v < 0.05f) return 0.05f;
            if (v > 1f) return 1f;
            return v;
        }
    }
}
