using System;
using System.Runtime.InteropServices;

namespace Revale.Acoustics
{
    /// <summary>
    /// Clamped native values for Microsoft's XAudio2 2.9 XAUDIO2FX_REVERB_PARAMETERS struct.
    /// </summary>
    public struct NativeReverbParams
    {
        public float WetDryMix;
        public uint ReflectionsDelay;
        public byte ReverbDelay;
        public byte RearDelay;
        public byte SideDelay;
        public byte PositionLeft;
        public byte PositionRight;
        public byte PositionMatrixLeft;
        public byte PositionMatrixRight;
        public byte EarlyDiffusion;
        public byte LateDiffusion;
        public byte LowEQGain;
        public byte LowEQCutoff;
        public byte HighEQGain;
        public byte HighEQCutoff;
        public float RoomFilterFreq;
        public float RoomFilterMain;
        public float RoomFilterHF;
        public float ReflectionsGain;
        public float ReverbGain;
        public float DecayTime;
        public float Density;
        public float RoomSize;
        public int DisableLateField;
    }

    /// <summary>
    /// Zero-allocation serializer for Microsoft Windows SDK xaudio2fx.h XAUDIO2FX_REVERB_PARAMETERS
    /// (#pragma pack(push, 1), 57 bytes on XAudio2 2.9; XAudio2 2.8 omits SideDelay and is 56 bytes).
    ///
    /// SharpDX.XAudio2 4.2.0 declares SharpDX.XAudio2.Fx.ReverbParameters with Pack=8 (60 bytes),
    /// inserting 3 padding bytes at offsets 21..23 before RoomFilterFreq. Passing SharpDX's struct to
    /// Voice.SetEffectParameters on XAudio2_9 shifts every float field by +3 bytes and corrupts the
    /// native FXReverb feedback delay network into NaN, poisoning MasteringVoice into total silence.
    /// </summary>
    public static class NativeReverbParameters
    {
        public const int ByteSize = 57;

        public const int OffsetWetDryMix = 0;
        public const int OffsetReflectionsDelay = 4;
        public const int OffsetReverbDelay = 8;
        public const int OffsetRearDelay = 9;
        public const int OffsetSideDelay = 10;
        public const int OffsetPositionLeft = 11;
        public const int OffsetPositionRight = 12;
        public const int OffsetPositionMatrixLeft = 13;
        public const int OffsetPositionMatrixRight = 14;
        public const int OffsetEarlyDiffusion = 15;
        public const int OffsetLateDiffusion = 16;
        public const int OffsetLowEQGain = 17;
        public const int OffsetLowEQCutoff = 18;
        public const int OffsetHighEQGain = 19;
        public const int OffsetHighEQCutoff = 20;
        public const int OffsetRoomFilterFreq = 21;
        public const int OffsetRoomFilterMain = 25;
        public const int OffsetRoomFilterHF = 29;
        public const int OffsetReflectionsGain = 33;
        public const int OffsetReverbGain = 37;
        public const int OffsetDecayTime = 41;
        public const int OffsetDensity = 45;
        public const int OffsetRoomSize = 49;
        public const int OffsetDisableLateField = 53;

        const float ParamEpsilon = 0.002f;

        [StructLayout(LayoutKind.Explicit)]
        struct FloatBits
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public uint U;
        }

        public static NativeReverbParams FromProfile(ReverbProfile profile)
        {
            NativeReverbParams p = new NativeReverbParams();
            p.WetDryMix = 100f;
            p.ReflectionsDelay = (uint)ClampInt(profile.ReflectionsDelayMs, 0, 300, 5);
            p.ReverbDelay = ClampByte(profile.ReverbDelayMs, 0, 85, 5);
            // Match XAUDIO2FX_REVERB_DEFAULT_REAR_DELAY (5), _7POINT1_SIDE_DELAY (5), _POSITION (6), _POSITION_MATRIX (27).
            p.RearDelay = 5;
            p.SideDelay = 5;
            p.PositionLeft = 6;
            p.PositionRight = 6;
            p.PositionMatrixLeft = 27;
            p.PositionMatrixRight = 27;
            p.EarlyDiffusion = ClampByte(profile.EarlyDiffusion, 0, 15, 8);
            p.LateDiffusion = ClampByte(profile.LateDiffusion, 0, 15, 8);
            p.LowEQGain = ClampByte(profile.LowEqGain, 0, 12, 8);
            p.LowEQCutoff = ClampByte(profile.LowEqCutoff, 0, 9, 4);
            p.HighEQGain = ClampByte(profile.HighEqGain, 0, 8, 8);
            p.HighEQCutoff = ClampByte(profile.HighEqCutoff, 0, 14, 4);
            p.RoomFilterFreq = ClampFloat(profile.RoomFilterFreqHz, 20f, 20000f, 5000f);
            p.RoomFilterMain = ClampFloat(profile.RoomFilterMainDb, -100f, 0f, 0f);
            p.RoomFilterHF = ClampFloat(profile.RoomFilterHfDb, -100f, 0f, 0f);
            p.ReflectionsGain = ClampFloat(profile.ReflectionsGainDb, -100f, 20f, -30f);
            p.ReverbGain = ClampFloat(profile.ReverbGainDb, -100f, 20f, -30f);
            p.DecayTime = ClampFloat(profile.DecayTimeSec, 0.1f, 4.5f, 0.1f);
            p.Density = ClampFloat(profile.Density, 0f, 100f, 50f);
            p.RoomSize = ClampFloat(profile.RoomSize, 1f, 100f, 1f);
            p.DisableLateField = 0;
            return p;
        }

        public static void Write(ref NativeReverbParams p, byte[] dst)
        {
            if (dst == null || dst.Length < ByteSize)
                throw new ArgumentException("Destination buffer must be at least 57 bytes.", "dst");

            WriteFloat(dst, OffsetWetDryMix, ClampFloat(p.WetDryMix, 0f, 100f, 100f));
            WriteUInt32(dst, OffsetReflectionsDelay, p.ReflectionsDelay > 300u ? 300u : p.ReflectionsDelay);
            dst[OffsetReverbDelay] = p.ReverbDelay > 85 ? (byte)85 : p.ReverbDelay;
            dst[OffsetRearDelay] = p.RearDelay > 5 ? (byte)5 : p.RearDelay;
            dst[OffsetSideDelay] = p.SideDelay > 5 ? (byte)5 : p.SideDelay;
            dst[OffsetPositionLeft] = p.PositionLeft > 30 ? (byte)30 : p.PositionLeft;
            dst[OffsetPositionRight] = p.PositionRight > 30 ? (byte)30 : p.PositionRight;
            dst[OffsetPositionMatrixLeft] = p.PositionMatrixLeft > 30 ? (byte)30 : p.PositionMatrixLeft;
            dst[OffsetPositionMatrixRight] = p.PositionMatrixRight > 30 ? (byte)30 : p.PositionMatrixRight;
            dst[OffsetEarlyDiffusion] = p.EarlyDiffusion > 15 ? (byte)15 : p.EarlyDiffusion;
            dst[OffsetLateDiffusion] = p.LateDiffusion > 15 ? (byte)15 : p.LateDiffusion;
            dst[OffsetLowEQGain] = p.LowEQGain > 12 ? (byte)12 : p.LowEQGain;
            dst[OffsetLowEQCutoff] = p.LowEQCutoff > 9 ? (byte)9 : p.LowEQCutoff;
            dst[OffsetHighEQGain] = p.HighEQGain > 8 ? (byte)8 : p.HighEQGain;
            dst[OffsetHighEQCutoff] = p.HighEQCutoff > 14 ? (byte)14 : p.HighEQCutoff;
            WriteFloat(dst, OffsetRoomFilterFreq, ClampFloat(p.RoomFilterFreq, 20f, 20000f, 5000f));
            WriteFloat(dst, OffsetRoomFilterMain, ClampFloat(p.RoomFilterMain, -100f, 0f, 0f));
            WriteFloat(dst, OffsetRoomFilterHF, ClampFloat(p.RoomFilterHF, -100f, 0f, 0f));
            WriteFloat(dst, OffsetReflectionsGain, ClampFloat(p.ReflectionsGain, -100f, 20f, -30f));
            WriteFloat(dst, OffsetReverbGain, ClampFloat(p.ReverbGain, -100f, 20f, -30f));
            WriteFloat(dst, OffsetDecayTime, ClampFloat(p.DecayTime, 0.1f, 4.5f, 0.1f));
            WriteFloat(dst, OffsetDensity, ClampFloat(p.Density, 0f, 100f, 50f));
            WriteFloat(dst, OffsetRoomSize, ClampFloat(p.RoomSize, 1f, 100f, 1f));
            WriteUInt32(dst, OffsetDisableLateField, p.DisableLateField != 0 ? 1u : 0u);
        }

        public static NativeReverbParams Read(byte[] src)
        {
            if (src == null || src.Length < ByteSize)
                throw new ArgumentException("Source buffer must be at least 57 bytes.", "src");

            NativeReverbParams p = new NativeReverbParams();
            p.WetDryMix = ReadFloat(src, OffsetWetDryMix);
            p.ReflectionsDelay = ReadUInt32(src, OffsetReflectionsDelay);
            p.ReverbDelay = src[OffsetReverbDelay];
            p.RearDelay = src[OffsetRearDelay];
            p.SideDelay = src[OffsetSideDelay];
            p.PositionLeft = src[OffsetPositionLeft];
            p.PositionRight = src[OffsetPositionRight];
            p.PositionMatrixLeft = src[OffsetPositionMatrixLeft];
            p.PositionMatrixRight = src[OffsetPositionMatrixRight];
            p.EarlyDiffusion = src[OffsetEarlyDiffusion];
            p.LateDiffusion = src[OffsetLateDiffusion];
            p.LowEQGain = src[OffsetLowEQGain];
            p.LowEQCutoff = src[OffsetLowEQCutoff];
            p.HighEQGain = src[OffsetHighEQGain];
            p.HighEQCutoff = src[OffsetHighEQCutoff];
            p.RoomFilterFreq = ReadFloat(src, OffsetRoomFilterFreq);
            p.RoomFilterMain = ReadFloat(src, OffsetRoomFilterMain);
            p.RoomFilterHF = ReadFloat(src, OffsetRoomFilterHF);
            p.ReflectionsGain = ReadFloat(src, OffsetReflectionsGain);
            p.ReverbGain = ReadFloat(src, OffsetReverbGain);
            p.DecayTime = ReadFloat(src, OffsetDecayTime);
            p.Density = ReadFloat(src, OffsetDensity);
            p.RoomSize = ReadFloat(src, OffsetRoomSize);
            p.DisableLateField = (int)ReadUInt32(src, OffsetDisableLateField);
            return p;
        }

        public static bool Differs(ref NativeReverbParams a, ref NativeReverbParams b)
        {
            return !(Abs(a.WetDryMix - b.WetDryMix) <= ParamEpsilon)
                || a.ReflectionsDelay != b.ReflectionsDelay
                || a.ReverbDelay != b.ReverbDelay
                || a.RearDelay != b.RearDelay
                || a.SideDelay != b.SideDelay
                || a.PositionLeft != b.PositionLeft
                || a.PositionRight != b.PositionRight
                || a.PositionMatrixLeft != b.PositionMatrixLeft
                || a.PositionMatrixRight != b.PositionMatrixRight
                || a.EarlyDiffusion != b.EarlyDiffusion
                || a.LateDiffusion != b.LateDiffusion
                || a.LowEQGain != b.LowEQGain
                || a.LowEQCutoff != b.LowEQCutoff
                || a.HighEQGain != b.HighEQGain
                || a.HighEQCutoff != b.HighEQCutoff
                || !(Abs(a.RoomFilterFreq - b.RoomFilterFreq) <= 1f)
                || !(Abs(a.RoomFilterMain - b.RoomFilterMain) <= 0.05f)
                || !(Abs(a.RoomFilterHF - b.RoomFilterHF) <= 0.05f)
                || !(Abs(a.ReflectionsGain - b.ReflectionsGain) <= 0.05f)
                || !(Abs(a.ReverbGain - b.ReverbGain) <= 0.05f)
                || !(Abs(a.DecayTime - b.DecayTime) <= ParamEpsilon)
                || !(Abs(a.Density - b.Density) <= 0.25f)
                || !(Abs(a.RoomSize - b.RoomSize) <= 0.25f)
                || a.DisableLateField != b.DisableLateField;
        }

        static void WriteUInt32(byte[] dst, int offset, uint value)
        {
            dst[offset] = (byte)(value & 0xFFu);
            dst[offset + 1] = (byte)((value >> 8) & 0xFFu);
            dst[offset + 2] = (byte)((value >> 16) & 0xFFu);
            dst[offset + 3] = (byte)((value >> 24) & 0xFFu);
        }

        static uint ReadUInt32(byte[] src, int offset)
        {
            return (uint)src[offset]
                | ((uint)src[offset + 1] << 8)
                | ((uint)src[offset + 2] << 16)
                | ((uint)src[offset + 3] << 24);
        }

        static void WriteFloat(byte[] dst, int offset, float value)
        {
            FloatBits fb = new FloatBits { F = value };
            WriteUInt32(dst, offset, fb.U);
        }

        static float ReadFloat(byte[] src, int offset)
        {
            FloatBits fb = new FloatBits { U = ReadUInt32(src, offset) };
            return fb.F;
        }

        static float ClampFloat(float v, float lo, float hi, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static int ClampInt(float v, int lo, int hi, int fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            if (v <= lo) return lo;
            if (v >= hi) return hi;
            int i = (int)(v + 0.5f);
            return i < lo ? lo : (i > hi ? hi : i);
        }

        static byte ClampByte(float v, int lo, int hi, byte fallback)
        {
            return (byte)ClampInt(v, lo, hi, fallback);
        }

        static float Abs(float v)
        {
            return v < 0f ? -v : v;
        }
    }
}
