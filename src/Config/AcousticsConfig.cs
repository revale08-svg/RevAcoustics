using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Revale.Acoustics
{
    /// <summary>RevaleAcoustics key=value configuration. PresetOverride is session-only and never persisted.</summary>
    public sealed class AcousticsConfig
    {
        public const string PluginVersion = "0.2.2";
        public const int CurrentConfigVersion = 2;

        public bool Enabled = true;
        public bool EnableReverb = true;
        public bool EnableBulkheadMuffling = true;
        public bool EnableDoppler = true;
        public bool EnableSpeedOfSoundDelay = true;
        public bool EnableBoneConduction = true;
        public bool EnableHullGroaning = true;
        public bool EnableDistanceAirAbsorption = true;
        public bool EnableDistantTail = true;
        public bool EnableEmitterCones = true;
        public bool EnableCanyonEcho = true;
        public bool EnableBlastDucking = true;

        /// <summary>Reference Mach 1 (m/s), 60..400. Discoverse Lock #7 default 120.</summary>
        public float Mach1Mps = AcousticPhysics.DefaultMach1Mps;
        public float ReverbWetScale = 1.0f;
        public float MufflingStrength = 1.0f;
        public float GroanVolumeScale = 1.0f;
        public float AirAbsorptionStrength = 1.0f;
        public float ConeStrength = 1.0f;
        public float EchoStrength = 1.0f;
        public float BlastDuckingStrength = 1.0f;

        /// <summary>Session-only; NOT persisted by Save().</summary>
        public ReverbPresetOverride PresetOverride = ReverbPresetOverride.Auto;
        public volatile bool TraceEnabled; // Session diagnostics are never saved.

        public AcousticsConfig Clone()
        {
            return (AcousticsConfig)MemberwiseClone();
        }

        public static AcousticsConfig CreateDefault()
        {
            return new AcousticsConfig();
        }

        public static AcousticsConfig Load(string path)
        {
            AcousticsConfig cfg = CreateDefault();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return cfg;
            try
            {
                foreach (string rawLine in File.ReadAllLines(path))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string val = line.Substring(eq + 1).Trim();
                    bool b;
                    float f;
                    switch (key)
                    {
                        case "enabled": if (TryParseBool(val, out b)) cfg.Enabled = b; break;
                        case "enablereverb": if (TryParseBool(val, out b)) cfg.EnableReverb = b; break;
                        case "enablebulkheadmuffling": if (TryParseBool(val, out b)) cfg.EnableBulkheadMuffling = b; break;
                        case "enabledoppler": if (TryParseBool(val, out b)) cfg.EnableDoppler = b; break;
                        case "enablespeedofsounddelay": if (TryParseBool(val, out b)) cfg.EnableSpeedOfSoundDelay = b; break;
                        case "enableboneconduction": if (TryParseBool(val, out b)) cfg.EnableBoneConduction = b; break;
                        case "enablehullgroaning": if (TryParseBool(val, out b)) cfg.EnableHullGroaning = b; break;
                        case "enabledistanceairabsorption": if (TryParseBool(val, out b)) cfg.EnableDistanceAirAbsorption = b; break;
                        case "enabledistanttail": if (TryParseBool(val, out b)) cfg.EnableDistantTail = b; break;
                        case "enableemittercones": if (TryParseBool(val, out b)) cfg.EnableEmitterCones = b; break;
                        case "enablecanyonecho": if (TryParseBool(val, out b)) cfg.EnableCanyonEcho = b; break;
                        case "enableblastducking": if (TryParseBool(val, out b)) cfg.EnableBlastDucking = b; break;
                        case "mach1mps": if (TryParseFloat(val, out f)) cfg.Mach1Mps = f; break;
                        case "reverbwetscale": if (TryParseFloat(val, out f)) cfg.ReverbWetScale = f; break;
                        case "mufflingstrength": if (TryParseFloat(val, out f)) cfg.MufflingStrength = f; break;
                        case "groanvolumescale": if (TryParseFloat(val, out f)) cfg.GroanVolumeScale = f; break;
                        case "airabsorptionstrength": if (TryParseFloat(val, out f)) cfg.AirAbsorptionStrength = f; break;
                        case "conestrength": if (TryParseFloat(val, out f)) cfg.ConeStrength = f; break;
                        case "echostrength": if (TryParseFloat(val, out f)) cfg.EchoStrength = f; break;
                        case "blastduckingstrength": if (TryParseFloat(val, out f)) cfg.BlastDuckingStrength = f; break;
                    }
                }
            }
            catch
            {
                return CreateDefault();
            }

            cfg.Sanitize();
            return cfg;
        }

        public void Sanitize()
        {
            Mach1Mps = ClampFinite(Mach1Mps, AcousticPhysics.MinMach1Mps, AcousticPhysics.MaxMach1Mps, AcousticPhysics.DefaultMach1Mps);
            ReverbWetScale = ClampFinite(ReverbWetScale, 0f, 2f, 1f);
            MufflingStrength = ClampFinite(MufflingStrength, 0f, 2f, 1f);
            GroanVolumeScale = ClampFinite(GroanVolumeScale, 0f, 2f, 1f);
            AirAbsorptionStrength = ClampFinite(AirAbsorptionStrength, 0f, 2f, 1f);
            ConeStrength = ClampFinite(ConeStrength, 0f, 2f, 1f);
            EchoStrength = ClampFinite(EchoStrength, 0f, 2f, 1f);
            BlastDuckingStrength = ClampFinite(BlastDuckingStrength, 0f, 2f, 1f);
        }

        public void Save(string path)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("Config path must not be null or empty", "path");
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            Sanitize();
            CultureInfo ci = CultureInfo.InvariantCulture;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# RevaleAcoustics configuration");
            sb.Append("ConfigVersion=").AppendLine(CurrentConfigVersion.ToString(ci));
            sb.Append("Enabled=").AppendLine(Enabled ? "true" : "false");
            sb.Append("EnableReverb=").AppendLine(EnableReverb ? "true" : "false");
            sb.Append("EnableBulkheadMuffling=").AppendLine(EnableBulkheadMuffling ? "true" : "false");
            sb.Append("EnableDoppler=").AppendLine(EnableDoppler ? "true" : "false");
            sb.Append("EnableSpeedOfSoundDelay=").AppendLine(EnableSpeedOfSoundDelay ? "true" : "false");
            sb.Append("EnableBoneConduction=").AppendLine(EnableBoneConduction ? "true" : "false");
            sb.Append("EnableHullGroaning=").AppendLine(EnableHullGroaning ? "true" : "false");
            sb.Append("EnableDistanceAirAbsorption=").AppendLine(EnableDistanceAirAbsorption ? "true" : "false");
            sb.Append("EnableDistantTail=").AppendLine(EnableDistantTail ? "true" : "false");
            sb.Append("EnableEmitterCones=").AppendLine(EnableEmitterCones ? "true" : "false");
            sb.Append("EnableCanyonEcho=").AppendLine(EnableCanyonEcho ? "true" : "false");
            sb.Append("EnableBlastDucking=").AppendLine(EnableBlastDucking ? "true" : "false");
            sb.Append("Mach1Mps=").AppendLine(Mach1Mps.ToString("0.##", ci));
            sb.Append("ReverbWetScale=").AppendLine(ReverbWetScale.ToString("0.###", ci));
            sb.Append("MufflingStrength=").AppendLine(MufflingStrength.ToString("0.###", ci));
            sb.Append("GroanVolumeScale=").AppendLine(GroanVolumeScale.ToString("0.###", ci));
            sb.Append("AirAbsorptionStrength=").AppendLine(AirAbsorptionStrength.ToString("0.###", ci));
            sb.Append("ConeStrength=").AppendLine(ConeStrength.ToString("0.###", ci));
            sb.Append("EchoStrength=").AppendLine(EchoStrength.ToString("0.###", ci));
            sb.Append("BlastDuckingStrength=").AppendLine(BlastDuckingStrength.ToString("0.###", ci));
            File.WriteAllText(path, sb.ToString());
        }

        static bool TryParseBool(string s, out bool val)
        {
            if (bool.TryParse(s, out val)) return true;
            if (s == "1") { val = true; return true; }
            if (s == "0") { val = false; return true; }
            return false;
        }

        static bool TryParseFloat(string s, out float val)
        {
            if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
                return !float.IsNaN(val) && !float.IsInfinity(val);
            return false;
        }

        static float ClampFinite(float v, float lo, float hi, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = fallback;
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
