using System;
using System.Globalization;
using System.Text;

namespace Revale.Acoustics
{
    public enum AcousticsPreviewKind
    {
        None = 0,
        Groan = 1,
        Bone = 2,
        Delay = 3,
        Blast = 4
    }

    public struct AcousticsPreviewRequest
    {
        public AcousticsPreviewKind Kind;
        public HullGroanTier GroanTier;
    }

    /// <summary>Live state shown by /ra status (filled by the plugin; all fields optional).</summary>
    public struct AcousticsStatusInfo
    {
        public bool PluginActive;
        public bool HarmonyPatched;
        public bool ReverbSubmixLive;
        public bool WavBankReady;
        public AcousticEnvironment Environment;
        public float CEffMps;
        public float RoomVolumeM3;
        public bool OnGrid;
        public AcousticRoomSource RoomSource;
        public int ActiveMuffledVoices;
        public long Apply3DCount;
        public long MuffledApplyCount;
        public long WallOccludedCount;
        public bool Underwater;
        public float HullStress01;
        public int DelayQueueActive;
        public long DelayEnqueued;
        public long DelayPlayed;
        public long DelayCoalesced;
        public long DelayDropped;
        public string PerfSummary;
        public int WaterVoicesTracked;
        public bool WaterMuffled;
        public int MidTailVoices;
        public int FarTailVoices;
        public bool TailSubmixLive;
        public bool EchoActive;
        public float EchoDelayMs;
        public float CanyonFactor01;
        public float WeatherHumidity01;
        public float BlastDuckGain;
        public long AirAbsorbedCount;
        public long ConeShapedCount;
        public long BlastDuckCount;
    }

    /// <summary>Handles /ra and /revaleacoustics.</summary>
    public static class AcousticsChatCommands
    {
        public static bool TryHandle(
            string messageText,
            AcousticsConfig cfg,
            AcousticsStatusInfo status,
            out string reply,
            out bool configChanged,
            out AcousticsPreviewRequest previewReq)
        {
            reply = null;
            configChanged = false;
            previewReq = new AcousticsPreviewRequest();
            if (string.IsNullOrWhiteSpace(messageText) || cfg == null) return false;

            string rest;
            if (!TryExtractBody(messageText.Trim(), out rest)) return false;

            string[] parts = rest.Length == 0 ? new string[0] : rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                reply = HelpText();
                return true;
            }

            string cmd = parts[0].ToLowerInvariant();
            string a1 = parts.Length > 1 ? parts[1].ToLowerInvariant() : null;
            string a2 = parts.Length > 2 ? parts[2].ToLowerInvariant() : null;
            CultureInfo ci = CultureInfo.InvariantCulture;

            switch (cmd)
            {
                case "help":
                case "?":
                    reply = HelpText();
                    return true;

                case "status":
                    reply = FormatStatus(status, cfg);
                    return true;

                case "trace":
                    cfg.TraceEnabled = !cfg.TraceEnabled;
                    reply = "Acoustics trace " + (cfg.TraceEnabled ? "on (RevaleAcoustics.log)." : "off.");
                    return true;

                case "on":
                    cfg.Enabled = true;
                    configChanged = true;
                    reply = "RevaleAcoustics enabled.";
                    return true;

                case "off":
                    cfg.Enabled = false;
                    configChanged = true;
                    reply = "RevaleAcoustics disabled (vanilla audio).";
                    return true;

                case "toggle":
                    return HandleToggle(cfg, a1, a2, out reply, out configChanged);

                case "preset":
                {
                    ReverbPresetOverride p;
                    if (a1 == null || !TryParsePreset(a1, out p))
                    {
                        reply = "Usage: /ra preset <auto|dry|cockpit|corridor|hangar|megahangar|cave>";
                        return true;
                    }

                    cfg.PresetOverride = p;
                    reply = "Reverb preset: " + p + " (session only).";
                    return true;
                }

                case "mach":
                {
                    if (a1 == "reset" || a1 == "default")
                    {
                        cfg.Mach1Mps = AcousticPhysics.DefaultMach1Mps;
                        configChanged = true;
                        reply = "Mach 1 reference reset to " + cfg.Mach1Mps.ToString("0.##", ci) + " m/s.";
                        return true;
                    }

                    float v;
                    if (a1 == null || !TryFloat(a1, out v) || v < AcousticPhysics.MinMach1Mps || v > AcousticPhysics.MaxMach1Mps)
                    {
                        reply = "Usage: /ra mach <" + AcousticPhysics.MinMach1Mps.ToString("0", ci) + ".." + AcousticPhysics.MaxMach1Mps.ToString("0", ci) + "|reset>";
                        return true;
                    }

                    cfg.Mach1Mps = v;
                    configChanged = true;
                    reply = "Mach 1 reference set to " + v.ToString("0.##", ci) + " m/s.";
                    return true;
                }

                case "reverb":
                {
                    if (a1 == "default" || a1 == "reset")
                    {
                        cfg.ReverbWetScale = 1f;
                        configChanged = true;
                        reply = "Reverb wet scale reset to 1.";
                        return true;
                    }

                    float v;
                    if (a1 == null || !TryFloat(a1, out v) || v < 0f || v > 2f)
                    {
                        reply = "Usage: /ra reverb <0..2|default>";
                        return true;
                    }

                    cfg.ReverbWetScale = v;
                    configChanged = true;
                    reply = "Reverb wet scale set to " + v.ToString("0.##", ci) + ".";
                    return true;
                }

                case "groanpreview":
                {
                    HullGroanTier tier = HullGroanTier.HeavyGroan;
                    if (a1 == "light") tier = HullGroanTier.LightCreak;
                    else if (a1 == "heavy") tier = HullGroanTier.HeavyGroan;
                    else if (a1 == "crush") tier = HullGroanTier.DeepCrush;
                    else if (a1 != null)
                    {
                        reply = "Usage: /ra groanpreview [light|heavy|crush]";
                        return true;
                    }
                    previewReq.Kind = AcousticsPreviewKind.Groan;
                    previewReq.GroanTier = tier;
                    reply = "Playing hull groan preview (" + tier + ").";
                    return true;
                }

                case "bonepreview":
                    previewReq.Kind = AcousticsPreviewKind.Bone;
                    reply = "Playing bone-conduction thump preview.";
                    return true;

                case "delaypreview":
                    previewReq.Kind = AcousticsPreviewKind.Delay;
                    reply = "Queuing speed-of-sound delayed preview.";
                    return true;

                case "blastpreview":
                    previewReq.Kind = AcousticsPreviewKind.Blast;
                    reply = "Triggering combat blast ducking & concussion LPF preview.";
                    return true;

                default:
                    reply = "Unknown subcommand '" + parts[0] + "'. " + HelpText();
                    return true;
            }
        }

        static bool HandleToggle(AcousticsConfig cfg, string target, string state, out string reply, out bool changed)
        {
            reply = "Usage: /ra toggle <reverb|muffling|doppler|delay|bone|groan|airlpf|tail|cones|echo|ducking|all> [on|off]";
            changed = false;
            if (target == null) return true;
            if (state != null && state != "on" && state != "off") return true;

            bool? forced = state == null ? (bool?)null : state == "on";
            switch (target)
            {
                case "reverb": cfg.EnableReverb = Apply(cfg.EnableReverb, forced); break;
                case "muffling": cfg.EnableBulkheadMuffling = Apply(cfg.EnableBulkheadMuffling, forced); break;
                case "doppler": cfg.EnableDoppler = Apply(cfg.EnableDoppler, forced); break;
                case "delay": cfg.EnableSpeedOfSoundDelay = Apply(cfg.EnableSpeedOfSoundDelay, forced); break;
                case "bone": cfg.EnableBoneConduction = Apply(cfg.EnableBoneConduction, forced); break;
                case "groan": cfg.EnableHullGroaning = Apply(cfg.EnableHullGroaning, forced); break;
                case "airlpf": cfg.EnableDistanceAirAbsorption = Apply(cfg.EnableDistanceAirAbsorption, forced); break;
                case "tail": cfg.EnableDistantTail = Apply(cfg.EnableDistantTail, forced); break;
                case "cones": cfg.EnableEmitterCones = Apply(cfg.EnableEmitterCones, forced); break;
                case "echo": cfg.EnableCanyonEcho = Apply(cfg.EnableCanyonEcho, forced); break;
                case "ducking": cfg.EnableBlastDucking = Apply(cfg.EnableBlastDucking, forced); break;
                case "all":
                {
                    bool on = forced.HasValue ? forced.Value
                        : !(cfg.EnableReverb && cfg.EnableBulkheadMuffling && cfg.EnableDoppler
                            && cfg.EnableSpeedOfSoundDelay && cfg.EnableBoneConduction && cfg.EnableHullGroaning
                            && cfg.EnableDistanceAirAbsorption && cfg.EnableDistantTail && cfg.EnableEmitterCones
                            && cfg.EnableCanyonEcho && cfg.EnableBlastDucking);
                    cfg.EnableReverb = cfg.EnableBulkheadMuffling = cfg.EnableDoppler = on;
                    cfg.EnableSpeedOfSoundDelay = cfg.EnableBoneConduction = cfg.EnableHullGroaning = on;
                    cfg.EnableDistanceAirAbsorption = cfg.EnableDistantTail = cfg.EnableEmitterCones = on;
                    cfg.EnableCanyonEcho = cfg.EnableBlastDucking = on;
                    break;
                }
                default:
                    return true;
            }

            changed = true;
            reply = "Toggled " + target + (state != null ? " " + state : "") + ".";
            return true;
        }

        static bool Apply(bool current, bool? forced)
        {
            return forced.HasValue ? forced.Value : !current;
        }

        static bool TryParsePreset(string s, out ReverbPresetOverride p)
        {
            switch (s)
            {
                case "auto": p = ReverbPresetOverride.Auto; return true;
                case "dry": p = ReverbPresetOverride.Dry; return true;
                case "cockpit": p = ReverbPresetOverride.Cockpit; return true;
                case "corridor": p = ReverbPresetOverride.Corridor; return true;
                case "hangar": p = ReverbPresetOverride.Hangar; return true;
                case "megahangar": p = ReverbPresetOverride.MegaHangar; return true;
                case "cave": p = ReverbPresetOverride.Cave; return true;
                default: p = ReverbPresetOverride.Auto; return false;
            }
        }

        static bool TryFloat(string s, out float v)
        {
            if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                return !float.IsNaN(v) && !float.IsInfinity(v);
            return false;
        }

        static bool TryExtractBody(string text, out string rest)
        {
            rest = null;
            if (text.Length == 0 || text[0] != '/') return false;
            string[] prefixes = { "/revaleacoustics", "/ra" };
            for (int i = 0; i < prefixes.Length; i++)
            {
                string p = prefixes[i];
                if (text.StartsWith(p, StringComparison.OrdinalIgnoreCase)
                    && (text.Length == p.Length || char.IsWhiteSpace(text[p.Length])))
                {
                    rest = text.Substring(p.Length).Trim();
                    return true;
                }
            }

            return false;
        }

        public static string HelpText()
        {
            return "RevaleAcoustics: /ra status | on | off | toggle <reverb|muffling|doppler|delay|bone|groan|airlpf|tail|cones|echo|ducking|all> [on|off]"
                + " | preset <auto|dry|cockpit|corridor|hangar|megahangar|cave> | mach <60..400|reset> | reverb <0..2|default>"
                + " | groanpreview [light|heavy|crush] | bonepreview | delaypreview | blastpreview | trace | help";
        }

        public static string FormatStatus(AcousticsStatusInfo s, AcousticsConfig cfg)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            StringBuilder sb = new StringBuilder(384);
            sb.Append("RevaleAcoustics v").Append(AcousticsConfig.PluginVersion).Append(" | ").Append(cfg.Enabled ? "ENABLED" : "DISABLED")
              .Append(s.PluginActive ? " (active)" : " (inactive)").Append('\n');
            sb.Append("Env=").Append(s.Environment).Append(" room=").Append(s.RoomVolumeM3.ToString("0", ci))
              .Append("m3 grid=").Append(s.OnGrid ? "yes" : "no").Append(" src=").Append(s.RoomSource)
              .Append(" underwater=").Append(s.Underwater ? "yes" : "no")
              .Append(" c_eff=").Append(s.CEffMps.ToString("0.#", ci)).Append("m/s (Mach1=").Append(cfg.Mach1Mps.ToString("0.#", ci)).Append(")\n");
            sb.Append("reverb=").Append(cfg.EnableReverb ? "on" : "off")
              .Append(" muffling=").Append(cfg.EnableBulkheadMuffling ? "on" : "off")
              .Append(" doppler=").Append(cfg.EnableDoppler ? "on" : "off")
              .Append(" delay=").Append(cfg.EnableSpeedOfSoundDelay ? "on" : "off")
              .Append(" bone=").Append(cfg.EnableBoneConduction ? "on" : "off")
              .Append(" groan=").Append(cfg.EnableHullGroaning ? "on" : "off").Append('\n');
            sb.Append("airlpf=").Append(cfg.EnableDistanceAirAbsorption ? "on" : "off")
              .Append(" tail=").Append(cfg.EnableDistantTail ? "on" : "off")
              .Append(" cones=").Append(cfg.EnableEmitterCones ? "on" : "off")
              .Append(" echo=").Append(cfg.EnableCanyonEcho ? "on" : "off")
              .Append(" ducking=").Append(cfg.EnableBlastDucking ? "on" : "off")
              .Append(" trace=").Append(cfg.TraceEnabled ? "on" : "off").Append('\n');
            sb.Append("preset=").Append(cfg.PresetOverride).Append(" wet=").Append(cfg.ReverbWetScale.ToString("0.##", ci))
              .Append(" muffle=").Append(cfg.MufflingStrength.ToString("0.##", ci))
              .Append(" groanVol=").Append(cfg.GroanVolumeScale.ToString("0.##", ci)).Append('\n');
            sb.Append("harmony=").Append(s.HarmonyPatched ? "ok" : "no")
              .Append(" submix=").Append(s.ReverbSubmixLive ? "live" : "off")
              .Append(" tailBus=").Append(s.TailSubmixLive ? "live" : "off")
              .Append('(').Append(s.MidTailVoices.ToString(ci)).Append('/').Append(s.FarTailVoices.ToString(ci)).Append(')')
              .Append(" echo=").Append(s.EchoActive ? (s.EchoDelayMs.ToString("0", ci) + "ms") : "off")
              .Append(" wavBank=").Append(s.WavBankReady ? "ok" : "missing")
              .Append(" stress=").Append(s.HullStress01.ToString("0.00", ci)).Append('\n');
            sb.Append("shooter humid=").Append(s.WeatherHumidity01.ToString("0.00", ci))
              .Append(" canyon=").Append(s.CanyonFactor01.ToString("0.00", ci))
              .Append(" duck=").Append((s.BlastDuckGain > 0f ? s.BlastDuckGain : 1f).ToString("0.00", ci))
              .Append(" airHits=").Append(s.AirAbsorbedCount.ToString(ci))
              .Append(" coneHits=").Append(s.ConeShapedCount.ToString(ci))
              .Append(" duckHits=").Append(s.BlastDuckCount.ToString(ci)).Append('\n');
            sb.Append("occl active=").Append(s.ActiveMuffledVoices.ToString(ci))
              .Append(" hits=").Append(s.MuffledApplyCount.ToString(ci))
              .Append(" walls=").Append(s.WallOccludedCount.ToString(ci))
              .Append(" apply3d=").Append(s.Apply3DCount.ToString(ci))
              .Append(" water=").Append(s.WaterVoicesTracked.ToString(ci))
              .Append('(').Append(s.WaterMuffled ? "muffled" : "clear").Append(')').Append('\n');
            sb.Append("queue active=").Append(s.DelayQueueActive.ToString(ci))
              .Append(" enq=").Append(s.DelayEnqueued.ToString(ci))
              .Append(" played=").Append(s.DelayPlayed.ToString(ci))
              .Append(" coalesced=").Append(s.DelayCoalesced.ToString(ci))
              .Append(" dropped=").Append(s.DelayDropped.ToString(ci));
            if (!string.IsNullOrEmpty(s.PerfSummary)) sb.Append('\n').Append(s.PerfSummary);
            return sb.ToString();
        }
    }
}
