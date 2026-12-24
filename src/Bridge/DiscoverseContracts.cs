using System;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Revale.Acoustics
{
    /// <summary>
    /// Pure-BCL reader for the RevaleCorePulsar Route 7A enclosure store.
    /// Primary key "Rev.EngineCore.Enclosure.v1" (for RevEngineCore #527), fallback "Revale.DiscoverseBus.Enclosure.v1" (legacy DiscoverseBus).
    /// (layout: tools/DiscoverseBus/src/GridEnclosureWire.cs). No DiscoverseBus.dll reference.
    /// </summary>
    public static class EnclosureBridge
    {
        public const string PrimaryAppDomainKey = "Rev.EngineCore.Enclosure.v1";
        public const string FallbackAppDomainKey = "Revale.DiscoverseBus.Enclosure.v1";
        public const string AppDomainKey = FallbackAppDomainKey; // legacy alias
        const string ServiceActiveKey = "ServiceActive";
        const string SnapshotsKey = "Snapshots";
        const string CellSamplerKey = "CellSampler";

        // long[12] query/response slots (GridEnclosureCodec)
        const int SlotGridId = 0, SlotMinX = 1, SlotMaxX = 4, SlotFlags = 8, SlotRoomId = 9, SlotCellCount = 10, SlotOxygen = 11;
        const long FlagHandled = 1L << 0, FlagAirtight = 1L << 1, FlagProcessing = 1L << 2;
        const float OxygenScale = 10000f;

        // packet slots
        const int PacketLength = 4, IntsPerRoom = 5, FloatsPerRoom = 2;

        static volatile ConcurrentDictionary<string, object> _cachedStore;
        static volatile bool _cachedServiceActive;
        static volatile Func<long, int, int, int, int, int, int, long[], bool> _cachedSampler;
        static volatile bool _cachePrimed;

        static ConcurrentDictionary<string, object> GetStore()
        {
            var store = AppDomain.CurrentDomain.GetData(PrimaryAppDomainKey) as ConcurrentDictionary<string, object>;
            if (store != null) return store;
            return AppDomain.CurrentDomain.GetData(FallbackAppDomainKey) as ConcurrentDictionary<string, object>;
        }

        /// <summary>Refreshes cached AppDomain references at 15 Hz so 60 Hz hot paths do zero AppDomain.GetData lookups.</summary>
        public static void RefreshCache()
        {
            ConcurrentDictionary<string, object> store = GetStore();
            _cachedStore = store;
            if (store == null)
            {
                _cachedServiceActive = false;
                _cachedSampler = null;
                _cachePrimed = true;
                return;
            }

            object raw;
            _cachedServiceActive = store.TryGetValue(ServiceActiveKey, out raw) && raw is bool && (bool)raw;
            _cachedSampler = store.TryGetValue(CellSamplerKey, out raw)
                ? raw as Func<long, int, int, int, int, int, int, long[], bool>
                : null;
            _cachePrimed = true;
        }

        public static void ResetCache()
        {
            _cachedStore = null;
            _cachedServiceActive = false;
            _cachedSampler = null;
            _cachePrimed = false;
        }

        public static bool IsServiceActive()
        {
            if (_cachePrimed) return _cachedServiceActive;
            ConcurrentDictionary<string, object> store = GetStore();
            object raw;
            if (store == null || !store.TryGetValue(ServiceActiveKey, out raw)) return false;
            return raw is bool && (bool)raw;
        }

        /// <summary>
        /// Point query of one cell via the Layer-2 sampler (SIM THREAD ONLY). scratch12 must be a caller-owned long[12].
        /// Returns false when unavailable, unhandled, or the gas system is mid-rebuild.
        /// </summary>
        public static bool TrySampleCell(long gridId, int cx, int cy, int cz, long[] scratch12,
            out int roomId, out int cellCount, out float oxygen01, out bool isAirtight)
        {
            roomId = 0;
            cellCount = 0;
            oxygen01 = 0f;
            isAirtight = false;
            if (scratch12 == null || scratch12.Length != 12) return false;

            Func<long, int, int, int, int, int, int, long[], bool> sampler;
            if (_cachePrimed)
            {
                sampler = _cachedSampler;
            }
            else
            {
                ConcurrentDictionary<string, object> store = GetStore();
                object raw;
                if (store == null || !store.TryGetValue(CellSamplerKey, out raw)) return false;
                sampler = raw as Func<long, int, int, int, int, int, int, long[], bool>;
            }
            if (sampler == null) return false;

            Array.Clear(scratch12, 0, 12);
            scratch12[SlotGridId] = gridId;
            scratch12[SlotMinX] = cx;
            scratch12[SlotMinX + 1] = cy;
            scratch12[SlotMinX + 2] = cz;
            scratch12[SlotMaxX] = cx;
            scratch12[SlotMaxX + 1] = cy;
            scratch12[SlotMaxX + 2] = cz;

            try
            {
                if (!sampler(gridId, cx, cy, cz, cx, cy, cz, scratch12)) return false;
            }
            catch
            {
                return false;
            }

            long flags = scratch12[SlotFlags];
            if ((flags & FlagHandled) == 0L || (flags & FlagProcessing) != 0L) return false;
            roomId = (int)scratch12[SlotRoomId];
            cellCount = (int)scratch12[SlotCellCount];
            long milli = scratch12[SlotOxygen];
            oxygen01 = milli <= 0L ? 0f : (milli >= (long)OxygenScale ? 1f : milli / OxygenScale);
            isAirtight = (flags & FlagAirtight) != 0L;
            return true;
        }

        /// <summary>Looks up a room by RawRoomIndex in the immutable published snapshot (safe off the sim thread).</summary>
        public static bool TryLookupRoomFromSnapshot(long gridId, int rawRoomIndex, out int cellCount, out float oxygen01, out bool isAirtight)
        {
            cellCount = 0;
            oxygen01 = 0f;
            isAirtight = false;
            ConcurrentDictionary<string, object> store = GetStore();
            object raw;
            if (store == null || !store.TryGetValue(SnapshotsKey, out raw)) return false;
            ConcurrentDictionary<long, object[]> snaps = raw as ConcurrentDictionary<long, object[]>;
            if (snaps == null) return false;
            object[] packet;
            if (!snaps.TryGetValue(gridId, out packet) || packet == null || packet.Length != PacketLength) return false;

            int[] ints = packet[1] as int[];
            float[] floats = packet[2] as float[];
            byte[] airtight = packet[3] as byte[];
            if (ints == null || floats == null || airtight == null) return false;
            int rooms = airtight.Length;
            if (ints.Length != rooms * IntsPerRoom || floats.Length != rooms * FloatsPerRoom) return false;

            for (int i = 0; i < rooms; i++)
            {
                int ii = i * IntsPerRoom;
                if (ints[ii] != rawRoomIndex) continue;
                cellCount = ints[ii + 1];
                float o = floats[i * FloatsPerRoom];
                oxygen01 = float.IsNaN(o) || o <= 0f ? 0f : (o >= 1f ? 1f : o);
                isAirtight = airtight[i] != 0;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Reads HopelessWater's wave-aware "HopelessWorlds.Underwater/1" row (double[&gt;=12]: [0] Stopwatch seconds,
    /// [1] signed eye depth, [2] wave amp, [3] immersion, [4] surface radius, [5] planet entity id) with the
    /// "HopelessWorlds.Swim/1/Water" ConcurrentDictionary&lt;long,double[]&gt; fallback (row[0] ms timestamp, row[4] eye depth).
    /// </summary>
    public static class UnderwaterBridge
    {
        public const string ContractKey = "HopelessWorlds.Underwater/1";
        public const string SwimWaterKey = "HopelessWorlds.Swim/1/Water";
        public const string SwimHydroKey = "HopelessWorlds.Swim/1/Hydro";
        public const int MinLength = 12;
        public const double MaxAgeSec = 1.0;
        public const float SubmergedDepthM = 0.05f;

        public static double MonoSeconds()
        {
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        static bool Bad(double v)
        {
            return double.IsNaN(v) || double.IsInfinity(v);
        }

        /// <summary>planetEntityId may be 0 for "unknown" (contract row accepted for any planet); characterEntityId 0 skips the Swim fallback.</summary>
        public static bool TryRead(double nowSec, long planetEntityId, long characterEntityId,
            out bool isUnderwater, out float eyeDepthM, out float seaRadiusM)
        {
            isUnderwater = false;
            eyeDepthM = 0f;
            seaRadiusM = 0f;

            bool havePrimarySample = false;
            float primaryDepth = 0f;
            float primarySea = 0f;

            double[] row = AppDomain.CurrentDomain.GetData(ContractKey) as double[];
            if (row != null && row.Length >= MinLength && !Bad(nowSec))
            {
                double ts, depth, surf, planet;
                // HopelessWorlds.UnderwaterState mutates its shared double[12] Slot in-place under string.Intern(ContractKey).
                lock (string.Intern(ContractKey))
                {
                    ts = row[0];
                    depth = row[1];
                    surf = row[4];
                    planet = row[5];
                }

                if (!Bad(ts) && !Bad(depth) && !Bad(surf) && !Bad(planet))
                {
                    double age = nowSec - ts;
                    if (age >= 0.0 && age <= MaxAgeSec && surf > 1.0
                        && (planetEntityId == 0L || planet == (double)planetEntityId))
                    {
                        havePrimarySample = true;
                        primaryDepth = (float)depth;
                        primarySea = (float)surf;
                        if (primaryDepth > SubmergedDepthM)
                        {
                            eyeDepthM = primaryDepth;
                            seaRadiusM = primarySea;
                            isUnderwater = true;
                            return true;
                        }
                    }
                }
            }

            if (characterEntityId != 0L && !Bad(nowSec))
            {
                bool haveWaterSample = false;
                float waterDepth = 0f;
                ConcurrentDictionary<long, double[]> dict = AppDomain.CurrentDomain.GetData(SwimWaterKey) as ConcurrentDictionary<long, double[]>;
                double[] r;
                if (!havePrimarySample && dict != null && dict.TryGetValue(characterEntityId, out r) && r != null && r.Length >= 5)
                {
                    double ts = r[0], depth = r[4];
                    if (!Bad(ts) && !Bad(depth))
                    {
                        double ageMs = nowSec * 1000.0 - ts;
                        if (ageMs >= -1000.0 && ageMs <= 1000.0)
                        {
                            haveWaterSample = true;
                            waterDepth = (float)depth;
                            if (waterDepth > SubmergedDepthM)
                            {
                                eyeDepthM = waterDepth;
                                isUnderwater = true;
                                return true;
                            }
                        }
                    }
                }
                ConcurrentDictionary<long, double[]> hydroDict = AppDomain.CurrentDomain.GetData(SwimHydroKey) as ConcurrentDictionary<long, double[]>;
                if (hydroDict != null && hydroDict.TryGetValue(characterEntityId, out r) && r != null && r.Length >= 5)
                {
                    double hydroTs = r[0], hydroDepth = r[4];
                    if (!Bad(hydroTs) && !Bad(hydroDepth))
                    {
                        double hydroAgeMs = nowSec * 1000.0 - hydroTs;
                        if (hydroAgeMs >= -1000.0 && hydroAgeMs <= 1000.0 && hydroDepth > SubmergedDepthM)
                        {
                            eyeDepthM = (float)hydroDepth;
                            isUnderwater = true;
                            return true;
                        }
                    }
                }
                if (havePrimarySample)
                {
                    eyeDepthM = primaryDepth;
                    seaRadiusM = primarySea;
                    isUnderwater = false;
                    return true;
                }
                if (haveWaterSample)
                {
                    eyeDepthM = waterDepth;
                    isUnderwater = false;
                    return true;
                }
            }
            else if (havePrimarySample)
            {
                eyeDepthM = primaryDepth;
                seaRadiusM = primarySea;
                isUnderwater = false;
                return true;
            }

            return false;
        }
    }

    /// <summary>HopelessCaverns' "voxelbridge.1.iscave" Func&lt;string,float,float,float,bool&gt;; fail-closed.</summary>
    public static class CaveBridge
    {
        public const string AppDomainKey = "voxelbridge.1.iscave";

        public static bool IsAvailable()
        {
            return AppDomain.CurrentDomain.GetData(AppDomainKey) is Func<string, float, float, float, bool>;
        }

        public static bool TryIsCave(string planetId, float x, float y, float z)
        {
            Func<string, float, float, float, bool> f = AppDomain.CurrentDomain.GetData(AppDomainKey) as Func<string, float, float, float, bool>;
            if (f == null) return false;
            try
            {
                return f(planetId, x, y, z);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Zero-alloc reader for RevaleWeather's AppDomain contracts:
    ///   - "RevaleWeather.SkyState/1" double[4]: [0] monoSec, [1] cloudCoverage, [2] fogDensity01, [3] sunVisible
    ///   - "RevaleWeather.SurfacePrecip/1" double[4]: [0] monoSec, [1] rainIntensity01, [2] windGust01, [3] active
    /// Drives outdoor ISO 9613-1 high-frequency air absorption acceleration in fog/rain/storms.
    /// </summary>
    public static class WeatherHumidityBridge
    {
        public const string SkyStateKey = "RevaleWeather.SkyState/1";
        public const string SurfacePrecipKey = "RevaleWeather.SurfacePrecip/1";
        public const double MaxAgeSec = 1.5;

        static bool Bad(double v)
        {
            return double.IsNaN(v) || double.IsInfinity(v);
        }

        public static bool TryReadHumidity01(double nowSec, out float humidity01)
        {
            humidity01 = 0f;
            if (Bad(nowSec)) return false;

            bool anyFresh = false;
            float fog01 = 0f;
            float rain01 = 0f;

            double[] sky = AppDomain.CurrentDomain.GetData(SkyStateKey) as double[];
            if (sky != null && sky.Length >= 3)
            {
                double ts, fog;
                lock (string.Intern(SkyStateKey))
                {
                    ts = sky[0];
                    fog = sky[2];
                }
                if (!Bad(ts) && !Bad(fog) && ts > 0.0)
                {
                    double age = nowSec - ts;
                    if (age >= -0.25 && age <= MaxAgeSec)
                    {
                        anyFresh = true;
                        fog01 = fog <= 0.0 ? 0f : (fog >= 1.0 ? 1f : (float)fog);
                    }
                }
            }

            double[] precip = AppDomain.CurrentDomain.GetData(SurfacePrecipKey) as double[];
            if (precip != null && precip.Length >= 2)
            {
                double ts, rain;
                lock (string.Intern(SurfacePrecipKey))
                {
                    ts = precip[0];
                    rain = precip[1];
                }
                if (!Bad(ts) && !Bad(rain) && ts > 0.0)
                {
                    double age = nowSec - ts;
                    if (age >= -0.25 && age <= MaxAgeSec)
                    {
                        anyFresh = true;
                        rain01 = rain <= 0.0 ? 0f : (rain >= 1.0 ? 1f : (float)rain);
                    }
                }
            }

            if (!anyFresh) return false;
            float combined = fog01 * 0.85f;
            if (rain01 > combined) combined = rain01;
            humidity01 = combined > 1f ? 1f : (combined < 0f ? 0f : combined);
            return true;
        }
    }

    /// <summary>Cues owned by other Revale plugins that BT-5 must never delay, Doppler-shift or muffle again.</summary>
    public static class WeatherSkipHelper
    {
        public static bool ShouldSkipExternalCue(string cueSubtype)
        {
            if (string.IsNullOrEmpty(cueSubtype)) return false;
            return cueSubtype.StartsWith("Revale_SonicBoom_", StringComparison.Ordinal)
                || cueSubtype.StartsWith("Revale_HullGroan_", StringComparison.Ordinal)
                || cueSubtype.StartsWith("Revale_BoneThump_", StringComparison.Ordinal)
                || cueSubtype.StartsWith("WM_", StringComparison.Ordinal);
        }
    }
}
