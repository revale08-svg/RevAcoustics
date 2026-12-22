using System;
using System.IO;

#if !ACOUSTICS_NO_GAME
using System.Collections.Generic;
using System.Reflection;
using VRage;
using VRage.Audio;
using VRage.Data.Audio;
using VRage.Utils;
#endif

namespace Revale.Acoustics
{
    /// <summary>
    /// Clean-room CC0 hull groan / bone-thump WAV bank: pure cue selection + WAV header validation (offline-testable) and,
    /// under !ACOUSTICS_NO_GAME, copy-and-swap runtime registration of four MySoundData cues into the live
    /// MyCueBank/MyWaveBank (never MyAudio.ReloadData). PUL-105: every WAV must be 44100 Hz 16-bit mono PCM so
    /// MySourceVoicePool never merges with the 24-bit 48 kHz vanilla weapon pool (MyWaveFormat.Equals ignores bit depth).
    /// </summary>
    public static class HullGroanAudioBank
    {
        public const string LightCue = "Revale_HullGroan_Light";
        public const string HeavyCue = "Revale_HullGroan_Heavy";
        public const string CrushCue = "Revale_HullGroan_Crush";
        public const string BoneThumpCue = "Revale_BoneThump_Impact";

        public const int RequiredSampleRate = 44100;

        public static readonly string[] CueNames = { LightCue, HeavyCue, CrushCue, BoneThumpCue };
        public static readonly string[] WavFileNames =
        {
            "HullGroan_Light.wav", "HullGroan_Heavy.wav", "HullGroan_Crush.wav", "BoneThump_Impact.wav"
        };

#if !ACOUSTICS_NO_GAME
        static readonly float[] CueMaxDistances = { 80f, 100f, 120f, 150f };
#endif

        public static string SelectGroanCue(HullGroanTier tier)
        {
            switch (tier)
            {
                case HullGroanTier.LightCreak: return LightCue;
                case HullGroanTier.HeavyGroan: return HeavyCue;
                case HullGroanTier.DeepCrush: return CrushCue;
                default: return null;
            }
        }

        public static bool IsAcousticsOwnCue(string cue)
        {
            if (string.IsNullOrEmpty(cue)) return false;
            for (int i = 0; i < CueNames.Length; i++)
                if (string.Equals(CueNames[i], cue, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>Checks both <c>assetRoot/assets/Audio</c> (dev tree) and <c>assetRoot/Audio</c> (staged Pulsar Local); null when missing.</summary>
        public static string ResolveWavPath(string assetRoot, string fileName)
        {
            if (string.IsNullOrEmpty(assetRoot) || string.IsNullOrEmpty(fileName)) return null;
            try
            {
                string a = Path.Combine(Path.Combine(assetRoot, "assets"), Path.Combine("Audio", fileName));
                if (File.Exists(a)) return Path.GetFullPath(a);
                string b = Path.Combine(Path.Combine(assetRoot, "Audio"), fileName);
                if (File.Exists(b)) return Path.GetFullPath(b);
            }
            catch
            {
            }

            return null;
        }

        /// <summary>Parses a RIFF/WAVE header; true only for a well-formed file with a fmt and a non-empty data chunk.</summary>
        public static bool TryReadWavFormat(string path, out int formatTag, out int channels, out int sampleRate, out int bitsPerSample, out int dataBytes)
        {
            formatTag = channels = sampleRate = bitsPerSample = dataBytes = 0;
            try
            {
                using (FileStream fs = File.OpenRead(path))
                using (BinaryReader br = new BinaryReader(fs))
                {
                    if (fs.Length < 44) return false;
                    if (br.ReadUInt32() != 0x46464952u) return false; // "RIFF"
                    br.ReadUInt32();
                    if (br.ReadUInt32() != 0x45564157u) return false; // "WAVE"
                    bool haveFmt = false, haveData = false;
                    while (fs.Position + 8 <= fs.Length)
                    {
                        uint id = br.ReadUInt32();
                        uint size = br.ReadUInt32();
                        long next = fs.Position + size + (size & 1u);
                        if (id == 0x20746D66u) // "fmt "
                        {
                            if (size < 16) return false;
                            formatTag = br.ReadUInt16();
                            channels = br.ReadUInt16();
                            sampleRate = br.ReadInt32();
                            br.ReadInt32();
                            br.ReadUInt16();
                            bitsPerSample = br.ReadUInt16();
                            haveFmt = true;
                        }
                        else if (id == 0x61746164u) // "data"
                        {
                            dataBytes = (int)Math.Min(size, (uint)int.MaxValue);
                            haveData = true;
                        }

                        if (haveFmt && haveData) return dataBytes > 0;
                        if (next > fs.Length) break;
                        fs.Position = next;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        /// <summary>True only for PCM mono 16-bit 44100 Hz. Rejects 48 kHz explicitly (PUL-105 voice-pool collision).</summary>
        public static bool IsValidAcousticsWav(string path, out int sampleRate)
        {
            int tag, ch, bits, bytes;
            bool ok = TryReadWavFormat(path, out tag, out ch, out sampleRate, out bits, out bytes);
            return ok && tag == 1 && ch == 1 && bits == 16 && sampleRate == RequiredSampleRate;
        }

        public static string DescribeAssets(string assetRoot)
        {
            int valid = 0;
            for (int i = 0; i < WavFileNames.Length; i++)
            {
                string path = ResolveWavPath(assetRoot, WavFileNames[i]);
                int rate;
                if (path != null && IsValidAcousticsWav(path, out rate)) valid++;
            }

            return "[HullGroanAudioBank] clean-room WAV hull cues found: " + valid + "/" + WavFileNames.Length
                + (valid == WavFileNames.Length ? " (will register on first use)" : " (missing -> hull groan/bone thump disabled)");
        }

#if !ACOUSTICS_NO_GAME
        static readonly object Gate = new object();
        static readonly Func<object, MyCueBank> GetCueBank = CompiledField.Getter<MyCueBank>(
            typeof(MyXAudio2).GetField("m_cueBank", BindingFlags.Instance | BindingFlags.NonPublic));
        static readonly Func<object, MyWaveBank> GetWaveBank = CompiledField.Getter<MyWaveBank>(
            typeof(MyCueBank).GetField("m_waveBank", BindingFlags.Instance | BindingFlags.NonPublic));
        static MyCueBank _registeredBank;
        static bool _registeredOk;
        static bool _fatal;
        static string _lastLog;

        /// <summary>
        /// Registers the four cues once per audio-engine cue bank. Game update thread only; fails closed (false).
        /// </summary>
        public static bool EnsureRegistered(string assetRoot, Action<string> log)
        {
            lock (Gate)
            {
                if (_fatal) return false;
                try
                {
                    MyXAudio2 engine = MyAudio.Static as MyXAudio2;
                    if (engine == null) return Fail(log, "MyAudio.Static is not MyXAudio2; hull cues unavailable", false);
                    if (GetCueBank == null || GetWaveBank == null)
                        return Fail(log, "MyXAudio2.m_cueBank / MyCueBank.m_waveBank not found; hull cues unavailable", true);

                    MyCueBank bank = GetCueBank(engine);
                    if (bank == null || bank.m_cues == null) return false; // audio engine not ready yet; retry later
                    if (ReferenceEquals(bank, _registeredBank)) return _registeredOk;

                    _registeredBank = bank;
                    _registeredOk = Register(bank, assetRoot, log);
                    return _registeredOk;
                }
                catch (Exception ex)
                {
                    return Fail(log, "hull cue registration failed: " + ex.Message, true);
                }
            }
        }

        /// <summary>Clears registration state so a plugin unload/reload re-registers against a fresh cue bank.</summary>
        public static void ResetRegistrationState()
        {
            lock (Gate)
            {
                _registeredBank = null;
                _registeredOk = false;
                _fatal = false;
                _lastLog = null;
            }
        }

        static bool Fail(Action<string> log, string message, bool fatal)
        {
            if (fatal) _fatal = true;
            Log(log, message);
            return false;
        }

        static void Log(Action<string> log, string message)
        {
            if (log == null || string.Equals(_lastLog, message, StringComparison.Ordinal)) return;
            _lastLog = message;
            log("[HullGroanAudioBank] " + message);
        }

        static bool Register(MyCueBank bank, string assetRoot, Action<string> log)
        {
            MyWaveBank waveBank = GetWaveBank(bank);
            if (waveBank == null)
            {
                Log(log, "MyCueBank.m_waveBank is null; hull cues unavailable");
                return false;
            }

            MyStringId category = MyStringId.GetOrCompute("R_IMP");
            List<MySoundData> cues = new List<MySoundData>(CueNames.Length);
            for (int i = 0; i < CueNames.Length; i++)
            {
                string path = ResolveWavPath(assetRoot, WavFileNames[i]);
                int rate;
                if (path == null || !IsValidAcousticsWav(path, out rate))
                {
                    Log(log, "missing or invalid 44.1 kHz 16-bit mono PCM WAV '" + WavFileNames[i] + "' under assetRoot '" + assetRoot
                        + "'; hull cues unavailable");
                    return false;
                }

                MySoundData data = new MySoundData
                {
                    SubtypeId = MyStringHash.GetOrCompute(CueNames[i]),
                    Category = category,
                    StreamSound = false,
                    Volume = 1.0f,
                    MaxDistance = CueMaxDistances[i],
                    ModifiableByHelmetFilters = false,
                    Waves = new List<MyAudioWave>(1)
                };
                data.Waves.Add(new MyAudioWave { Type = MySoundDimensions.D3, Start = path });
                waveBank.Add(data, data.Waves[0], bank.CacheLoaded);
                if (waveBank.GetWave(path) == null)
                {
                    Log(log, "MyWaveBank rejected '" + path + "'; hull cues unavailable");
                    return false;
                }

                cues.Add(data);
            }

            // Copy-and-swap so concurrent audio-thread readers never observe a mutating dictionary.
            Dictionary<MyCueId, MySoundData> copy = new Dictionary<MyCueId, MySoundData>(bank.m_cues, MyCueId.Comparer);
            for (int i = 0; i < cues.Count; i++)
                copy[new MyCueId(cues[i].SubtypeId)] = cues[i];
            bank.m_cues = copy;
            Log(log, "registered 4 clean-room WAV hull cues (Light/Heavy/Crush/BoneThump) from '" + Path.GetDirectoryName(ResolveWavPath(assetRoot, WavFileNames[0])) + "'");
            return true;
        }
#endif
    }
}
