#if !ACOUSTICS_NO_GAME
using System;
using System.Collections.Generic;
using System.Threading;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Engine.Physics;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ModAPI.Interfaces;
using VRage.ModAPI;
using VRageMath;

namespace Revale.Acoustics
{
    public struct AcousticListenerFrame
    {
        public Vector3D CameraPos;
        /// <summary>Acoustic sample origin (character chest when 3P camera clips into a solid wall cube, else CameraPos).</summary>
        public Vector3D AcousticOriginPos;
        public bool UsedChestFallback;
        public Vector3 CameraVel;
        public Vector3 ListenerVel;
        public Vector3 WindVel;
        public long ListenerGridId;
        public long ListenerPhysicalGroupKey;
        public MyCubeGrid ListenerGrid;
        public bool OnGrid;
        public bool IsLargeGrid;
        public bool IsStaticGrid;
        public float GridMassKg;
        public Vector3 GridVelocity;
        public bool InClosedCockpit;
        public bool InRoom;
        public int ListenerRoomId;
        public float RoomVolumeM3;
        public float RoomOxygen01;
        public AcousticRoomSource RoomSource;
        public bool InCave;
        public bool IsUnderwater;
        public float UnderwaterDepthM;
        public float GravityG;
        public float AmbientAirDensity;
        public float LocalTempK;
        public float ScaledSpeedOfSoundMps;
        public bool HasPlanet;
        public string PlanetName;
        public AcousticEnvironment Environment;
        public float WeatherHumidity01;
        public int CanyonWallHits;
        public float CanyonMeanWallDistM;
    }

    /// <summary>
    /// 15 Hz full listener/enclosure/planet/cave refresh plus per-frame camera/velocity. Zero GetRooms().
    /// Finds listener grids via pruning-box fallback when StandingOnGrid is cleared while stationary,
    /// and falls back to bounded structural flood-fill when a base has no Air Vents (MyGridGasSystem inactive).
    /// </summary>
    public sealed class AcousticWorldReader
    {
        public const double FullRefreshHz = 15.0;
        const double FallbackFloodTtlSec = 0.35;
        const double CanyonProbeIntervalSec = 0.5;
        const double CanyonRayMaxDistM = 180.0;
        const double CanyonOriginLiftM = 6.0;
        const double GridProbeHalfExtentM = 3.0;
        const int MissCacheSlots = 4;

        struct FloodMissEntry
        {
            public long GridId;
            public Vector3I Cell;
            public double UntilSec;
        }

        readonly long[] _scratch12 = new long[12];
        readonly List<MyEntity> _entityScratch = new List<MyEntity>(32);
        readonly List<MyCubeGrid> _gridCandidates = new List<MyCubeGrid>(8);
        readonly object _fallbackLock = new object();
        readonly Vector3I[] _floodQueue = new Vector3I[GridAcousticOcclusion.DefaultMaxFallbackCells];
        HashSet<Vector3I> _floodVisited = new HashSet<Vector3I>();
        HashSet<Vector3I> _probeVisited = new HashSet<Vector3I>();
        readonly FloodMissEntry[] _missCache = new FloodMissEntry[MissCacheSlots];
        int _missCursor;
        readonly FaceBarrierQuery _faceQuery;

        MyCubeGrid _queryGrid;
        long _cachedFallbackGridId;
        Vector3I _cachedFallbackCell;
        bool _cachedFallbackEnclosed;
        int _cachedFallbackCellCount;
        int _cachedFallbackRoomId;
        double _cachedFallbackUntilSec;

        AcousticListenerFrame _frame;
        readonly LockedSnapshot<AcousticListenerFrame> _published = new LockedSnapshot<AcousticListenerFrame>();
        Vector3D _prevCam;
        bool _havePrevCam;
        Vector3 _prevGridVel;
        long _lastVelGridId;
        bool _havePrevGridVel;
        volatile bool _isUnderwater;
        volatile float _underwaterDepthM;
        double _nextFullRefreshSec;
        double _nextCanyonProbeSec;
        int _cachedCanyonHits;
        float _cachedCanyonMeanDistM;
        string _cachedPlanetName = string.Empty;

        public AcousticListenerFrame Current { get { return _published.Read(); } }
        public bool HasPrevGridVelocity { get { return _havePrevGridVel; } }
        public Vector3 PrevGridVelocity { get { return _prevGridVel; } }
        /// <summary>Atomic cross-thread flag safe to read from XAudio2 native BufferEnd or Havok physics threads.</summary>
        public bool IsUnderwaterVolatile { get { return _isUnderwater; } }
        /// <summary>Atomic cross-thread depth (m) safe to read from Havok physics threads for impulse gating.</summary>
        public float UnderwaterDepthVolatile { get { return _underwaterDepthM; } }

        public AcousticWorldReader(Action<string> log)
        {
            _faceQuery = QueryActiveGridFace;
            // Pre-size HashSet bucket tables once on net48 (no capacity ctor) so runtime flood-fills allocate 0 bytes.
            for (int i = 0; i < GridAcousticOcclusion.DefaultMaxFallbackCells; i++)
            {
                Vector3I p = new Vector3I(i, 0, 0);
                _floodVisited.Add(p);
                _probeVisited.Add(p);
            }
            _floodVisited.Clear();
            _probeVisited.Clear();
        }

        public void Reset()
        {
            _frame = new AcousticListenerFrame();
            _published.Write(ref _frame);
            _gridCandidates.Clear();
            _havePrevCam = false;
            _havePrevGridVel = false;
            _lastVelGridId = 0L;
            _isUnderwater = false;
            _underwaterDepthM = 0f;
            _nextFullRefreshSec = 0.0;
            _nextCanyonProbeSec = 0.0;
            _cachedCanyonHits = 0;
            _cachedCanyonMeanDistM = 0f;
            _cachedPlanetName = string.Empty;
            lock (_fallbackLock)
            {
                _queryGrid = null;
                _cachedFallbackGridId = 0L;
                _cachedFallbackEnclosed = false;
                _cachedFallbackCellCount = 0;
                _cachedFallbackRoomId = 0;
                _cachedFallbackUntilSec = 0.0;
                _floodVisited.Clear();
                _probeVisited.Clear();
                Array.Clear(_missCache, 0, _missCache.Length);
                _missCursor = 0;
            }
        }

        public void Update(double nowSec, double dtSec, float mach1Mps)
        {
            Vector3D cam = TryCameraPos();
            Vector3 camVel = Vector3.Zero;
            if (_havePrevCam && dtSec > 1e-4 && dtSec <= 0.5)
            {
                Vector3D d = cam - _prevCam;
                camVel = new Vector3((float)(d.X / dtSec), (float)(d.Y / dtSec), (float)(d.Z / dtSec));
            }
            _prevCam = cam;
            _havePrevCam = true;

            _frame.ListenerVel = ComputeListenerVelocity();
            _frame.CameraPos = cam;
            _frame.CameraVel = camVel;
            if (!_frame.UsedChestFallback)
            {
                _frame.AcousticOriginPos = cam;
            }
            else
            {
                Vector3D chest;
                _frame.AcousticOriginPos = TryCharacterChestPos(out chest) ? chest : cam;
            }

            MyCubeGrid grid = _frame.ListenerGrid;
            if (AliveGrid(grid) && grid.Physics != null)
            {
                Vector3 gv = grid.Physics.LinearVelocity;
                _frame.GridVelocity = gv;
                if (_lastVelGridId == grid.EntityId)
                {
                    _prevGridVel = gv;
                    _havePrevGridVel = true;
                }
                else
                {
                    _lastVelGridId = grid.EntityId;
                    _prevGridVel = gv;
                    _havePrevGridVel = false;
                }
            }
            else
            {
                _frame.GridVelocity = Vector3.Zero;
                _havePrevGridVel = false;
                _lastVelGridId = 0L;
            }

            if (nowSec >= _nextFullRefreshSec)
            {
                _nextFullRefreshSec = nowSec + (1.0 / FullRefreshHz);
                RefreshFull(nowSec, cam, mach1Mps);
            }

            _published.Write(ref _frame);
        }

        void RefreshFull(double nowSec, Vector3D cam, float mach1Mps)
        {
            EnclosureBridge.RefreshCache();
            AcousticListenerFrame f = _frame;
            f.CameraPos = cam;
            f.WindVel = Vector3.Zero;

            long prevGridId = f.ListenerGridId;
            MyCubeGrid grid;
            bool closedCockpit;
            float cockpitOxy;
            bool inRoom;
            int roomId;
            float roomVol;
            float roomOxy;
            AcousticRoomSource roomSource;
            Vector3D acousticOrigin;
            bool usedChest;
            ResolveListenerGridAndRoom(
                nowSec, cam,
                out grid, out closedCockpit, out cockpitOxy,
                out inRoom, out roomId, out roomVol, out roomOxy, out roomSource,
                out acousticOrigin, out usedChest);

            f.AcousticOriginPos = acousticOrigin;
            f.UsedChestFallback = usedChest;
            f.InClosedCockpit = closedCockpit;
            f.ListenerGrid = grid;
            bool onGrid = AliveGrid(grid);
            f.OnGrid = onGrid;
            if (onGrid)
            {
                f.ListenerGridId = grid.EntityId;
                f.ListenerPhysicalGroupKey = grid.EntityId;
                f.IsLargeGrid = grid.GridSizeEnum == MyCubeSize.Large;
                f.GridMassKg = grid.Mass;
                f.GridVelocity = grid.Physics != null ? grid.Physics.LinearVelocity : Vector3.Zero;
                f.IsStaticGrid = grid.IsStatic;
            }
            else
            {
                f.ListenerGridId = 0L;
                f.ListenerPhysicalGroupKey = 0L;
                f.IsLargeGrid = false;
                f.GridMassKg = 0f;
                f.GridVelocity = Vector3.Zero;
                f.ListenerGrid = null;
                f.IsStaticGrid = false;
            }
            if (f.ListenerGridId != prevGridId)
            {
                _havePrevGridVel = false;
                _lastVelGridId = f.ListenerGridId;
            }

            if (closedCockpit && cockpitOxy > roomOxy)
                roomOxy = cockpitOxy;
            f.InRoom = inRoom;
            f.ListenerRoomId = roomId;
            f.RoomVolumeM3 = roomVol;
            f.RoomOxygen01 = roomOxy;
            f.RoomSource = roomSource;

            MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(cam);
            bool hasPlanet = planet != null && !planet.Closed && !planet.MarkedForClose;
            f.HasPlanet = hasPlanet;
            float air = 0f;
            float tempK = AcousticPhysics.RefTempK;
            string planetName = string.Empty;
            long planetId = 0L;
            if (hasPlanet)
            {
                planetId = planet.EntityId;
                air = planet.GetAirDensity(cam);
                if (float.IsNaN(air) || float.IsInfinity(air) || air < 0f) air = 0f;
                MyPlanetGeneratorDefinition gen = planet.Generator;
                if (gen != null)
                {
                    planetName = gen.Id.SubtypeName;
                    if (planetName == null) planetName = string.Empty;
                }
                if (!string.Equals(_cachedPlanetName, planetName, StringComparison.Ordinal))
                    _cachedPlanetName = planetName;
                else
                    planetName = _cachedPlanetName;

                double alt = (cam - planet.PositionComp.GetPosition()).Length() - planet.AverageRadius;
                float surfG = gen != null && gen.SurfaceGravity > 0f ? gen.SurfaceGravity : 1f;
                float surfAtmo = gen != null && gen.Atmosphere != null && gen.Atmosphere.Density > 0f
                    ? gen.Atmosphere.Density
                    : air;
                AtmosphereGasProfile gas = AtmosphereGasProfile.SelectFromPlanetHint(planetName, surfG, surfAtmo);
                tempK = AcousticPhysics.ComputeLocalTempK(gas, (float)alt);
                f.ScaledSpeedOfSoundMps = AcousticPhysics.ComputeScaledSpeedOfSound(mach1Mps, tempK, gas);
            }
            else
            {
                _cachedPlanetName = string.Empty;
                f.ScaledSpeedOfSoundMps = AcousticPhysics.ComputeScaledSpeedOfSound(mach1Mps, tempK, AtmosphereGasProfile.EarthLike);
            }
            f.PlanetName = planetName;
            f.AmbientAirDensity = air;
            f.LocalTempK = tempK;

            long charId = 0L;
            MyCharacter local = MySession.Static != null ? MySession.Static.LocalCharacter : null;
            if (local != null && !local.Closed) charId = local.EntityId;

            bool uw = false;
            float depth = 0f;
            float sea;
            if (UnderwaterBridge.TryRead(nowSec, planetId, charId, out uw, out depth, out sea))
            {
                f.IsUnderwater = uw;
                f.UnderwaterDepthM = (uw && depth > 0f) ? depth : 0f;
            }
            else
            {
                f.IsUnderwater = false;
                f.UnderwaterDepthM = 0f;
            }
            _isUnderwater = f.IsUnderwater;
            _underwaterDepthM = f.UnderwaterDepthM;

            Vector3 g = MyGravityProviderSystem.CalculateTotalGravityInPoint(cam);
            float gLen = g.Length();
            f.GravityG = gLen / 9.81f;
            if (float.IsNaN(f.GravityG) || float.IsInfinity(f.GravityG)) f.GravityG = 0f;

            f.InCave = false;
            if (hasPlanet && !string.IsNullOrEmpty(planetName))
            {
                Vector3D localCavePos = AcousticPhysics.ComputePlanetStorageLocal(cam, planet.PositionLeftBottomCorner);
                f.InCave = CaveBridge.TryIsCave(planetName, (float)localCavePos.X, (float)localCavePos.Y, (float)localCavePos.Z);
            }

            f.Environment = RoomReverbModel.ClassifyEnvironment(
                f.InClosedCockpit, f.InRoom, f.RoomVolumeM3, f.RoomOxygen01,
                f.InCave, f.AmbientAirDensity, f.IsUnderwater);

            float humid = 0f;
            if (!WeatherHumidityBridge.TryReadHumidity01(nowSec, out humid))
                humid = ReadVanillaWeatherIntensity(cam);
            f.WeatherHumidity01 = humid;

            bool outdoorAtmo = hasPlanet && !f.InRoom && !f.InClosedCockpit && !f.InCave && !f.IsUnderwater
                && f.AmbientAirDensity > AcousticPhysics.VacuumAirDensity;
            if (!outdoorAtmo)
            {
                _cachedCanyonHits = 0;
                _cachedCanyonMeanDistM = 0f;
            }
            else if (nowSec >= _nextCanyonProbeSec)
            {
                _nextCanyonProbeSec = nowSec + CanyonProbeIntervalSec;
                ProbeCanyonWalls(cam, planet.PositionComp.GetPosition(), f.ListenerGrid,
                    out _cachedCanyonHits, out _cachedCanyonMeanDistM);
            }
            f.CanyonWallHits = _cachedCanyonHits;
            f.CanyonMeanWallDistM = _cachedCanyonMeanDistM;

            _frame = f;
        }

        static float ReadVanillaWeatherIntensity(Vector3D cam)
        {
            try
            {
                MySession s = MySession.Static;
                if (s == null) return 0f;
                MySectorWeatherComponent wc = s.GetComponent<MySectorWeatherComponent>();
                if (wc == null) return 0f;
                float v = wc.GetWeatherIntensity(cam);
                if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return 0f;
                return v > 1f ? 1f : v;
            }
            catch
            {
                return 0f;
            }
        }

        static void ProbeCanyonWalls(Vector3D cam, Vector3D planetCenter, MyCubeGrid listenerGrid,
            out int hitCount, out float meanWallDistM)
        {
            hitCount = 0;
            meanWallDistM = 0f;
            IMyPhysics phys = MyAPIGateway.Physics;
            if (phys == null) return;

            Vector3D up = cam - planetCenter;
            double upLen = up.Length();
            if (upLen < 1.0) return;
            up /= upLen;

            Vector3D refAxis = Math.Abs(up.Y) < 0.9 ? Vector3D.Up : Vector3D.Right;
            Vector3D e1 = Vector3D.Cross(up, refAxis);
            double e1Len = e1.Length();
            if (e1Len < 1e-6) return;
            e1 /= e1Len;
            Vector3D e2 = Vector3D.Cross(up, e1);

            Vector3D origin = cam + up * CanyonOriginLiftM;
            float distSum = 0f;
            for (int r = 0; r < 4; r++)
            {
                Vector3D dir;
                if (r == 0) dir = e1;
                else if (r == 1) dir = -e1;
                else if (r == 2) dir = e2;
                else dir = -e2;

                try
                {
                    IHitInfo hit;
                    if (!phys.CastRay(origin, origin + dir * CanyonRayMaxDistM, out hit, 0) || hit == null)
                        continue;
                    IMyEntity ent = hit.HitEntity;
                    bool isWall = ent is MyVoxelBase;
                    if (!isWall)
                    {
                        MyCubeGrid g = ent as MyCubeGrid;
                        if (g != null && g.IsStatic && !ReferenceEquals(g, listenerGrid))
                            isWall = true;
                    }
                    if (!isWall) continue;

                    float d = (float)Vector3D.Distance(origin, hit.Position);
                    if (d >= ShooterAcousticsModel.CanyonMinWallDistM && d <= ShooterAcousticsModel.CanyonMaxWallDistM)
                    {
                        hitCount++;
                        distSum += d;
                    }
                }
                catch
                {
                }
            }

            if (hitCount > 0)
                meanWallDistM = distSum / hitCount;
        }

        /// <summary>
        /// Physical listener velocity (never camera displacement, so 3P camera orbit never warps Doppler).
        /// Excludes MyRemoteControl just like Keen's GetListenerVelocity (useRemoteControlVelocity: false).
        /// </summary>
        Vector3 ComputeListenerVelocity()
        {
            Vector3 velocity = Vector3.Zero;
            MySession session = MySession.Static;
            if (session != null)
            {
                MyEntity controlled = session.ControlledEntity != null ? session.ControlledEntity.Entity as MyEntity : null;
                MyCockpit cockpit = controlled as MyCockpit;
                MyCubeBlock block = (controlled is MyRemoteControl) ? null : (controlled as MyCubeBlock);
                MyCubeGrid controlledGrid = cockpit != null ? cockpit.CubeGrid : (block != null ? block.CubeGrid : null);
                if (AliveGrid(controlledGrid) && controlledGrid.Physics != null)
                    velocity = controlledGrid.Physics.LinearVelocity;
                else
                {
                    MyCharacter character = session.LocalCharacter;
                    MyCockpit parentCockpit = character != null && !character.Closed && !character.MarkedForClose
                        ? character.Parent as MyCockpit
                        : null;
                    if (AliveBlock(parentCockpit) && AliveGrid(parentCockpit.CubeGrid) && parentCockpit.CubeGrid.Physics != null)
                        velocity = parentCockpit.CubeGrid.Physics.LinearVelocity;
                    else if (character != null && !character.Closed && !character.MarkedForClose && character.Physics != null)
                        velocity = character.Physics.LinearVelocity;
                    else if (AliveGrid(_frame.ListenerGrid) && _frame.ListenerGrid.Physics != null)
                        velocity = _frame.ListenerGrid.Physics.LinearVelocity;
                }
            }
            if (float.IsNaN(velocity.X) || float.IsInfinity(velocity.X)
                || float.IsNaN(velocity.Y) || float.IsInfinity(velocity.Y)
                || float.IsNaN(velocity.Z) || float.IsInfinity(velocity.Z))
                return Vector3.Zero;
            return velocity;
        }

        static Vector3D TryCameraPos()
        {
            try
            {
                if (MySector.MainCamera != null)
                    return MySector.MainCamera.Position;
            }
            catch
            {
            }
            MySession session = MySession.Static;
            if (session != null && session.LocalCharacter != null && !session.LocalCharacter.Closed)
                return session.LocalCharacter.PositionComp.GetPosition();
            return Vector3D.Zero;
        }

        static bool TryCharacterChestPos(out Vector3D chestPos)
        {
            chestPos = Vector3D.Zero;
            MySession session = MySession.Static;
            MyCharacter ch = session != null ? session.LocalCharacter : null;
            if (ch == null || ch.Closed || ch.MarkedForClose || ch.PositionComp == null) return false;
            MatrixD wm = ch.PositionComp.WorldMatrixRef;
            chestPos = wm.Translation + wm.Up * 1.1;
            return true;
        }

        static float ReadCockpitOxygen01(MyCockpit cockpit, bool isPressurized)
        {
            if (!isPressurized || cockpit == null) return 0f;
            try
            {
                MySession s = MySession.Static;
                if (s != null && s.Settings != null && !s.Settings.EnableOxygen) return 1f;
                float oxy = cockpit.OxygenFillLevel;
                if (float.IsNaN(oxy) || oxy < 0f) return 0f;
                if (oxy > 1f) return 1f;
                return oxy;
            }
            catch
            {
                return 0f;
            }
        }

        /// <summary>
        /// Resolves the grid the listener occupies AND whether they are inside an enclosed room.
        /// Uses cockpit, StandingOnGrid, and a zero-alloc pruning-box search around cam because SE 1.211
        /// clears MyCharacterSoundComponent.StandingOnGrid to null whenever standing still or jetpacking.
        /// Prioritizes the previously cached enclosed grid so nearby dynamic ships/rovers never thrash the flood cache.
        /// </summary>
        void ResolveListenerGridAndRoom(
            double nowSec, Vector3D cam,
            out MyCubeGrid grid, out bool closedCockpit, out float cockpitOxy,
            out bool inRoom, out int roomId, out float roomVol, out float roomOxy, out AcousticRoomSource roomSource,
            out Vector3D acousticOrigin, out bool usedChest)
        {
            grid = null;
            closedCockpit = false;
            cockpitOxy = 0f;
            inRoom = false;
            roomId = 0;
            roomVol = 0f;
            roomOxy = 0f;
            roomSource = AcousticRoomSource.None;
            acousticOrigin = cam;
            usedChest = false;

            MySession session = MySession.Static;
            if (session == null) return;

            Sandbox.Game.Entities.IMyControllableEntity controlled = session.ControlledEntity;
            MyCockpit cockpit = controlled as MyCockpit;
            if (cockpit == null && controlled != null)
                cockpit = controlled.Entity as MyCockpit;
            if (AliveBlock(cockpit) && AliveGrid(cockpit.CubeGrid))
            {
                grid = cockpit.CubeGrid;
                MyCockpitDefinition def = cockpit.BlockDefinition;
                closedCockpit = def != null && def.IsPressurized;
                cockpitOxy = ReadCockpitOxygen01(cockpit, closedCockpit);
                TryResolveListenerRoomWithFallback(grid, nowSec, cam,
                    out inRoom, out roomId, out roomVol, out roomOxy, out roomSource, out acousticOrigin, out usedChest);
                return;
            }

            MyCharacter ch = session.LocalCharacter;
            MyCubeGrid primary = null;
            if (ch != null && !ch.Closed && !ch.MarkedForClose)
            {
                MyCockpit parentCockpit = ch.Parent as MyCockpit;
                if (AliveBlock(parentCockpit) && AliveGrid(parentCockpit.CubeGrid))
                {
                    grid = parentCockpit.CubeGrid;
                    MyCockpitDefinition def = parentCockpit.BlockDefinition;
                    closedCockpit = def != null && def.IsPressurized;
                    cockpitOxy = ReadCockpitOxygen01(parentCockpit, closedCockpit);
                    TryResolveListenerRoomWithFallback(grid, nowSec, cam,
                        out inRoom, out roomId, out roomVol, out roomOxy, out roomSource, out acousticOrigin, out usedChest);
                    return;
                }

                MyCharacterSoundComponent sc = ch.SoundComp;
                if (sc != null && AliveGrid(sc.StandingOnGrid))
                    primary = sc.StandingOnGrid;
                else if (ch.Parent is MyCubeGrid pg && AliveGrid(pg))
                    primary = pg;
            }

            // Collect nearby grids around camera (works standing still, crouching, jetpacking, or inside hangars).
            _gridCandidates.Clear();
            if (primary != null) _gridCandidates.Add(primary);
            CollectNearbyGrids(cam, primary);

            // Promote cached enclosed grid to index 0 so dynamic ships parked inside a ventless base never thrash the flood cache.
            long cachedId;
            lock (_fallbackLock)
            {
                cachedId = _cachedFallbackEnclosed ? _cachedFallbackGridId : 0L;
            }
            if (cachedId != 0L && _gridCandidates.Count > 1)
            {
                for (int i = 1; i < _gridCandidates.Count; i++)
                {
                    if (_gridCandidates[i].EntityId == cachedId)
                    {
                        MyCubeGrid hit = _gridCandidates[i];
                        _gridCandidates[i] = _gridCandidates[0];
                        _gridCandidates[0] = hit;
                        break;
                    }
                }
            }

            MyCubeGrid bestFallbackGrid = primary;
            for (int i = 0; i < _gridCandidates.Count; i++)
            {
                MyCubeGrid cand = _gridCandidates[i];
                if (!AliveGrid(cand)) continue;

                bool rIn;
                int rId;
                float rVol, rOxy;
                AcousticRoomSource rSrc;
                Vector3D rOrigin;
                bool rChest;
                TryResolveListenerRoomWithFallback(cand, nowSec, cam,
                    out rIn, out rId, out rVol, out rOxy, out rSrc, out rOrigin, out rChest);
                if (rIn)
                {
                    grid = cand;
                    inRoom = true;
                    roomId = rId;
                    roomVol = rVol;
                    roomOxy = rOxy;
                    roomSource = rSrc;
                    acousticOrigin = rOrigin;
                    usedChest = rChest;
                    _gridCandidates.Clear();
                    return;
                }

                if (bestFallbackGrid == null && IsPointInsideGridBlockBounds(cand, cam, 1))
                    bestFallbackGrid = cand;
            }

            // No candidate enclosed the listener: clear any stale fallback room so emitter lookups don't match an old room.
            if (cachedId != 0L)
            {
                lock (_fallbackLock)
                {
                    _cachedFallbackEnclosed = false;
                    _cachedFallbackCellCount = 0;
                    _cachedFallbackRoomId = 0;
                    _floodVisited.Clear();
                }
            }

            if (bestFallbackGrid == null && _gridCandidates.Count > 0)
                bestFallbackGrid = _gridCandidates[0];
            grid = bestFallbackGrid;
            // Never pin closed MyCubeGrid references across unload/Dispose.
            _gridCandidates.Clear();
        }

        void CollectNearbyGrids(Vector3D cam, MyCubeGrid alreadyAdded)
        {
            _entityScratch.Clear();
            try
            {
                Vector3D ext = new Vector3D(GridProbeHalfExtentM);
                BoundingBoxD box = new BoundingBoxD(cam - ext, cam + ext);
                MyGamePruningStructure.GetTopMostEntitiesInBox(ref box, _entityScratch, MyEntityQueryType.Both);
                for (int i = 0; i < _entityScratch.Count && _gridCandidates.Count < 8; i++)
                {
                    MyCubeGrid g = _entityScratch[i] as MyCubeGrid;
                    if (!AliveGrid(g) || ReferenceEquals(g, alreadyAdded)) continue;
                    if (g.Physics == null) continue;
                    if (!IsPointInsideGridBlockBounds(g, cam, 2)) continue;
                    bool dup = false;
                    for (int j = 0; j < _gridCandidates.Count; j++)
                    {
                        if (ReferenceEquals(_gridCandidates[j], g)) { dup = true; break; }
                    }
                    if (!dup) _gridCandidates.Add(g);
                }
            }
            catch
            {
            }
            finally
            {
                _entityScratch.Clear();
            }
        }

        static bool IsPointInsideGridBlockBounds(MyCubeGrid grid, Vector3D worldPos, int marginCells)
        {
            Vector3I cell = grid.WorldToGridInteger(worldPos);
            Vector3I min = grid.Min;
            Vector3I max = grid.Max;
            return cell.X >= min.X - marginCells && cell.X <= max.X + marginCells
                && cell.Y >= min.Y - marginCells && cell.Y <= max.Y + marginCells
                && cell.Z >= min.Z - marginCells && cell.Z <= max.Z + marginCells;
        }

        void TryResolveListenerRoomWithFallback(
            MyCubeGrid grid, double nowSec, Vector3D cam,
            out bool inRoom, out int roomId, out float volumeM3, out float oxygen01, out AcousticRoomSource source,
            out Vector3D acousticOrigin, out bool usedChest)
        {
            acousticOrigin = cam;
            usedChest = false;
            TryResolveRoom(grid, cam, allowFallbackFlood: true, nowSec: nowSec,
                out inRoom, out roomId, out volumeM3, out oxygen01, out source);
            if (inRoom) return;

            // If 3P camera clipped into a solid wall cube, fall back to the character's chest cell and record that origin.
            Vector3I camCell = grid.WorldToGridInteger(cam);
            if (IsCellSolidCube(grid, camCell))
            {
                Vector3D chest;
                if (TryCharacterChestPos(out chest))
                {
                    TryResolveRoom(grid, chest, allowFallbackFlood: true, nowSec: nowSec,
                        out inRoom, out roomId, out volumeM3, out oxygen01, out source);
                    if (inRoom)
                    {
                        acousticOrigin = chest;
                        usedChest = true;
                    }
                }
            }
        }

        void TryResolveRoom(
            MyCubeGrid grid, Vector3D worldPos, bool allowFallbackFlood, double nowSec,
            out bool inRoom, out int roomId, out float volumeM3, out float oxygen01, out AcousticRoomSource source)
        {
            inRoom = false;
            roomId = 0;
            volumeM3 = 0f;
            oxygen01 = 0f;
            source = AcousticRoomSource.None;
            if (!AliveGrid(grid)) return;

            Vector3I cell = grid.WorldToGridInteger(worldPos);
            int cellCount;
            bool airtight;

            if (EnclosureBridge.IsServiceActive()
                && EnclosureBridge.TrySampleCell(grid.EntityId, cell.X, cell.Y, cell.Z, _scratch12,
                    out roomId, out cellCount, out oxygen01, out airtight))
            {
                if (airtight && cellCount > 0)
                {
                    inRoom = true;
                    float gs = grid.GridSize;
                    volumeM3 = cellCount * gs * gs * gs;
                    source = AcousticRoomSource.EnclosureBus;
                    return;
                }
            }

            TryGasRoom(grid, ref cell, out inRoom, out roomId, out volumeM3, out oxygen01);
            if (inRoom)
            {
                source = AcousticRoomSource.GasSystem;
                return;
            }

            if (allowFallbackFlood)
            {
                TryStructuralFloodRoom(grid, cell, nowSec, out inRoom, out roomId, out volumeM3);
                if (inRoom)
                    source = AcousticRoomSource.StructuralFlood;
            }
        }

        static void TryGasRoom(MyCubeGrid grid, ref Vector3I cell, out bool inRoom, out int roomId, out float volumeM3, out float oxygen01)
        {
            inRoom = false;
            roomId = 0;
            volumeM3 = 0f;
            oxygen01 = 0f;
            try
            {
                MyCubeGridSystems systems = grid.GridSystems;
                MyGridGasSystem gas = systems != null ? systems.GasSystem : null;
                if (gas == null) return;
                IMyGridGasSystem igas = gas;
                if (igas.IsProcessingData) return;

                // Zero-alloc wall-respecting cell lookup (never call GetSafeOxygenBlock, which allocates MyOxygenBlock
                // on Room #0 and steps into adjacent rooms without checking IsAirtightBlock).
                MyOxygenRoom room = gas.GetOxygenRoomForCubeGridPosition(ref cell);
                if (room == null || !room.IsAirtight || room.BlockCount <= 0) return;
                inRoom = true;
                roomId = room.Index;
                float gs = grid.GridSize;
                volumeM3 = room.BlockCount * gs * gs * gs;
                oxygen01 = room.OxygenLevel(gs);
                if (float.IsNaN(oxygen01) || oxygen01 < 0f) oxygen01 = 0f;
                if (oxygen01 > 1f) oxygen01 = 1f;
            }
            catch
            {
            }
        }

        void TryStructuralFloodRoom(MyCubeGrid grid, Vector3I cell, double nowSec, out bool inRoom, out int roomId, out float volumeM3)
        {
            inRoom = false;
            roomId = 0;
            volumeM3 = 0f;
            long gid = grid.EntityId;

            lock (_fallbackLock)
            {
                if (_cachedFallbackEnclosed && _cachedFallbackGridId == gid && _cachedFallbackCell == cell && nowSec < _cachedFallbackUntilSec)
                {
                    if (_cachedFallbackCellCount > 0)
                    {
                        inRoom = true;
                        roomId = _cachedFallbackRoomId;
                        float gsC = grid.GridSize;
                        volumeM3 = _cachedFallbackCellCount * gsC * gsC * gsC;
                    }
                    return;
                }

                // Fast check in fixed 4-slot miss cache (prevents nearby unsealed dynamic ships from thrashing).
                for (int i = 0; i < MissCacheSlots; i++)
                {
                    if (_missCache[i].GridId == gid && _missCache[i].Cell == cell && nowSec < _missCache[i].UntilSec)
                        return;
                }

                // Do not flood-fill from inside a solid airtight cube.
                if (IsCellSolidCube(grid, cell))
                {
                    RecordMissLocked(gid, cell, nowSec + FallbackFloodTtlSec);
                    return;
                }

                // Flood into _probeVisited so a failed probe on a nearby dynamic ship never destroys a valid cached base room.
                _queryGrid = grid;
                int count = 0;
                int rid = 0;
                bool enclosed = false;
                try
                {
                    enclosed = GridAcousticOcclusion.TryFloodEnclosedRoom(
                        cell, grid.Min, grid.Max, GridAcousticOcclusion.DefaultMaxFallbackCells,
                        _faceQuery, _floodQueue, _probeVisited, out count, out rid);
                }
                catch
                {
                    enclosed = false;
                    count = 0;
                    rid = 0;
                    _probeVisited.Clear();
                }
                finally
                {
                    _queryGrid = null;
                }

                if (enclosed && count > 0)
                {
                    // Publish the completed scratch set without copying/re-hashing up to 384 cells.
                    HashSet<Vector3I> oldRoom = _floodVisited;
                    _floodVisited = _probeVisited;
                    _probeVisited = oldRoom;
                    _probeVisited.Clear();

                    _cachedFallbackGridId = gid;
                    _cachedFallbackCell = cell;
                    _cachedFallbackEnclosed = true;
                    _cachedFallbackCellCount = count;
                    _cachedFallbackRoomId = rid;
                    _cachedFallbackUntilSec = nowSec + FallbackFloodTtlSec;

                    inRoom = true;
                    roomId = rid;
                    float gs = grid.GridSize;
                    volumeM3 = count * gs * gs * gs;
                }
                else
                {
                    _probeVisited.Clear();
                    RecordMissLocked(gid, cell, nowSec + FallbackFloodTtlSec);
                    if (_cachedFallbackGridId == gid)
                    {
                        _cachedFallbackEnclosed = false;
                        _cachedFallbackCellCount = 0;
                        _cachedFallbackRoomId = 0;
                        _floodVisited.Clear();
                    }
                }
            }
        }

        void RecordMissLocked(long gridId, Vector3I cell, double untilSec)
        {
            for (int i = 0; i < MissCacheSlots; i++)
            {
                if (_missCache[i].GridId == gridId && _missCache[i].Cell == cell)
                {
                    _missCache[i].UntilSec = untilSec;
                    return;
                }
            }
            _missCache[_missCursor] = new FloodMissEntry { GridId = gridId, Cell = cell, UntilSec = untilSec };
            _missCursor = (_missCursor + 1) % MissCacheSlots;
        }

        bool QueryActiveGridFace(Vector3I a, Vector3I b, out bool blockedByA, out bool blockedByB)
        {
            blockedByA = false;
            blockedByB = false;
            MyCubeGrid grid = _queryGrid;
            if (grid == null) return false;
            return IsAirtightBetweenGridCells(grid, a, b, out blockedByA, out blockedByB);
        }

        static bool? IsAirtightFromDef(MyCubeBlockDefinition def, float buildLevelRatio)
        {
            if (def == null) return null;
            if (def.BuildProgressModels != null && def.BuildProgressModels.Length != 0)
            {
                MyCubeBlockDefinition.BuildProgressModel last = def.BuildProgressModels[def.BuildProgressModels.Length - 1];
                if (buildLevelRatio < last.BuildRatioUpperBound) return false;
            }
            return def.IsAirTight;
        }

        static bool IsCellSolidCube(MyCubeGrid grid, Vector3I pos)
        {
            try
            {
                IMySlimBlock blk = grid.GetCubeBlock(pos);
                if (blk == null) return false;
                MyCubeBlockDefinition def = blk.BlockDefinition as MyCubeBlockDefinition;
                if (def == null) return false;
                bool? full = IsAirtightFromDef(def, blk.BuildLevelRatio);
                return full.HasValue && full.Value;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Mirrors Keen's MyCubeGridGasContext.IsAirtightBetweenPositions using MyGridGasSystem.IsAirtightBlock
        /// (honors armor blocks, slopes, windows, build progress, and closed vs open doors). Fail-closed on modded blocks.
        /// </summary>
        static bool IsAirtightBetweenGridCells(MyCubeGrid grid, Vector3I startPos, Vector3I endPos, out bool blockedByA, out bool blockedByB)
        {
            blockedByA = false;
            blockedByB = false;
            try
            {
                IMySlimBlock blockA = grid.GetCubeBlock(startPos);
                IMySlimBlock blockB = grid.GetCubeBlock(endPos);
                if (ReferenceEquals(blockA, blockB))
                {
                    if (blockA == null) return false;
                    MyCubeBlockDefinition def = blockA.BlockDefinition as MyCubeBlockDefinition;
                    if (def == null) return false;
                    bool? full = IsAirtightFromDef(def, blockA.BuildLevelRatio);
                    if (full.HasValue && full.Value)
                    {
                        blockedByA = true;
                        blockedByB = true;
                        return true;
                    }
                    return false;
                }

                if (blockA != null && MyGridGasSystem.IsAirtightBlock(blockA, startPos, (Vector3)(endPos - startPos)))
                    blockedByA = true;
                if (blockB != null && MyGridGasSystem.IsAirtightBlock(blockB, endPos, (Vector3)(startPos - endPos)))
                    blockedByB = true;
                return blockedByA || blockedByB;
            }
            catch
            {
                blockedByA = false;
                blockedByB = false;
                return false;
            }
        }

        public bool TryResolveEmitterRoom(IMyEntity emitterEntity, Vector3D worldPos, out bool inRoom, out long gridId, out int roomId)
        {
            inRoom = false;
            gridId = 0L;
            roomId = 0;
            // Guard unsynchronized MyCubeGrid/MyGridGasSystem/EnclosureBridge reads strictly to UpdateThread.
            if (MySandboxGame.Static == null || Thread.CurrentThread != MySandboxGame.Static.UpdateThread)
                return false;

            MyCubeGrid grid = ResolveEntityGrid(emitterEntity);
            if (!AliveGrid(grid)) return false;
            gridId = grid.EntityId;
            if (TryLookupEmitterCellRoom(grid, worldPos, out inRoom, out roomId))
                return true;

            // Airtight machinery (Refinery/Assembler/H2 Generator/Reactor) occupies its own solid cell(s) so its center
            // has no oxygen room. Only when the emitter cell itself is solid, step 1 cell outside the block's Min..Max
            // footprint along the listener-facing grid axes (descending magnitude so diagonals work cleanly), and refuse
            // to cross if the probe cell's face back toward the emitter is sealed (e.g. closed door/window).
            Vector3I emitCell = grid.WorldToGridInteger(worldPos);
            if (!IsCellSolidCube(grid, emitCell))
                return true;

            Vector3I bMin = emitCell;
            Vector3I bMax = emitCell;
            MyCubeBlock cubeBlk = emitterEntity as MyCubeBlock;
            if (AliveBlock(cubeBlk) && ReferenceEquals(cubeBlk.CubeGrid, grid))
            {
                bMin = cubeBlk.Min;
                bMax = cubeBlk.Max;
            }

            Vector3D listenerPos = _frame.AcousticOriginPos != Vector3D.Zero ? _frame.AcousticOriginPos : _frame.CameraPos;
            Vector3D toListenerWorld = listenerPos - worldPos;
            if (toListenerWorld.LengthSquared() <= 0.04)
                return true;

            Vector3D localDir = Vector3D.TransformNormal(toListenerWorld, grid.PositionComp.WorldMatrixNormalizedInv);
            double ax = Math.Abs(localDir.X);
            double ay = Math.Abs(localDir.Y);
            double az = Math.Abs(localDir.Z);

            // Order the 3 grid axes by descending magnitude (zero-alloc fixed 3-element sort).
            int a0 = 0, a1 = 1, a2 = 2;
            double m0 = ax, m1 = ay, m2 = az;
            if (m1 > m0) { int ti = a0; a0 = a1; a1 = ti; double tm = m0; m0 = m1; m1 = tm; }
            if (m2 > m1) { int ti = a1; a1 = a2; a2 = ti; double tm = m1; m1 = m2; m2 = tm; }
            if (m1 > m0) { int ti = a0; a0 = a1; a1 = ti; double tm = m0; m0 = m1; m1 = tm; }

            if (TryProbeAdjacentAxis(grid, emitCell, bMin, bMax, a0, localDir, out inRoom, out roomId)) return true;
            if (m1 > 1e-4 && TryProbeAdjacentAxis(grid, emitCell, bMin, bMax, a1, localDir, out inRoom, out roomId)) return true;
            if (m2 > 1e-4 && TryProbeAdjacentAxis(grid, emitCell, bMin, bMax, a2, localDir, out inRoom, out roomId)) return true;
            return true;
        }

        bool TryProbeAdjacentAxis(
            MyCubeGrid grid, Vector3I emitCell, Vector3I bMin, Vector3I bMax, int axis, Vector3D localDir,
            out bool inRoom, out int roomId)
        {
            inRoom = false;
            roomId = 0;
            Vector3I probeCell = emitCell;
            Vector3I faceBackNormal;
            if (axis == 0)
            {
                if (localDir.X > 0.0) { probeCell.X = bMax.X + 1; faceBackNormal = new Vector3I(-1, 0, 0); }
                else if (localDir.X < 0.0) { probeCell.X = bMin.X - 1; faceBackNormal = new Vector3I(1, 0, 0); }
                else return false;
            }
            else if (axis == 1)
            {
                if (localDir.Y > 0.0) { probeCell.Y = bMax.Y + 1; faceBackNormal = new Vector3I(0, -1, 0); }
                else if (localDir.Y < 0.0) { probeCell.Y = bMin.Y - 1; faceBackNormal = new Vector3I(0, 1, 0); }
                else return false;
            }
            else
            {
                if (localDir.Z > 0.0) { probeCell.Z = bMax.Z + 1; faceBackNormal = new Vector3I(0, 0, -1); }
                else if (localDir.Z < 0.0) { probeCell.Z = bMin.Z - 1; faceBackNormal = new Vector3I(0, 0, 1); }
                else return false;
            }

            try
            {
                IMySlimBlock probeBlk = grid.GetCubeBlock(probeCell);
                if (probeBlk != null && MyGridGasSystem.IsAirtightBlock(probeBlk, probeCell, (Vector3)faceBackNormal))
                    return false;
            }
            catch
            {
                return false;
            }

            Vector3D probeWorld = grid.GridIntegerToWorld(probeCell);
            return TryLookupEmitterCellRoom(grid, probeWorld, out inRoom, out roomId);
        }

        bool TryLookupEmitterCellRoom(MyCubeGrid grid, Vector3D worldPos, out bool inRoom, out int roomId)
        {
            inRoom = false;
            roomId = 0;
            float vol, oxy;
            AcousticRoomSource src;
            TryResolveRoom(grid, worldPos, allowFallbackFlood: false, nowSec: 0.0,
                out inRoom, out roomId, out vol, out oxy, out src);
            if (inRoom) return true;

            // Check listener's cached structural flood room in O(1) when the base has no Air Vents.
            lock (_fallbackLock)
            {
                if (_cachedFallbackEnclosed && _cachedFallbackGridId == grid.EntityId && _floodVisited.Count > 0)
                {
                    Vector3I emitCell = grid.WorldToGridInteger(worldPos);
                    if (_floodVisited.Contains(emitCell))
                    {
                        inRoom = true;
                        roomId = _cachedFallbackRoomId;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Zero-alloc 6-connected grid DDA counting solid wall / closed door barriers between listener and emitter.
        /// Update-thread guarded so grid block tables are never touched from native audio callbacks.
        /// </summary>
        public int CountWallCrossingsToEmitter(Vector3D camWorld, Vector3D emitWorld, IMyEntity emitterEntity)
        {
            if (MySandboxGame.Static == null || Thread.CurrentThread != MySandboxGame.Static.UpdateThread)
                return 0;

            Vector3D origin = _frame.UsedChestFallback && _frame.AcousticOriginPos != Vector3D.Zero
                ? _frame.AcousticOriginPos
                : camWorld;

            int walls = 0;
            MyCubeGrid listenerGrid = _frame.ListenerGrid;
            MyCubeGrid emitGrid = ResolveEntityGrid(emitterEntity);
            MyCubeBlock emitBlock = emitterEntity as MyCubeBlock;

            if (AliveGrid(listenerGrid))
                walls += CountWallsOnGrid(listenerGrid, origin, emitWorld, emitBlock);

            if (AliveGrid(emitGrid) && !ReferenceEquals(emitGrid, listenerGrid))
                walls += CountWallsOnGrid(emitGrid, origin, emitWorld, emitBlock);

            return walls;
        }

        int CountWallsOnGrid(MyCubeGrid grid, Vector3D originWorld, Vector3D emitWorld, MyCubeBlock emitBlock)
        {
            try
            {
                Vector3I start = grid.WorldToGridInteger(originWorld);
                // If live 3P camera clipped into a wall mid-tick before next 15 Hz refresh, substitute chest position.
                if (ReferenceEquals(grid, _frame.ListenerGrid) && IsCellSolidCube(grid, start))
                {
                    Vector3D chest;
                    if (TryCharacterChestPos(out chest))
                        start = grid.WorldToGridInteger(chest);
                }

                Vector3I end = grid.WorldToGridInteger(emitWorld);
                if (start == end) return 0;

                Vector3I emitMin = end;
                Vector3I emitMax = end;
                if (AliveBlock(emitBlock) && ReferenceEquals(emitBlock.CubeGrid, grid))
                {
                    emitMin = emitBlock.Min;
                    emitMax = emitBlock.Max;
                }

                // Skip tracing if neither endpoint is near the grid's block bounds.
                Vector3I min = grid.Min - new Vector3I(2);
                Vector3I max = grid.Max + new Vector3I(2);
                bool startNear = start.X >= min.X && start.X <= max.X && start.Y >= min.Y && start.Y <= max.Y && start.Z >= min.Z && start.Z <= max.Z;
                bool endNear = end.X >= min.X && end.X <= max.X && end.Y >= min.Y && end.Y <= max.Y && end.Z >= min.Z && end.Z <= max.Z;
                if (!startNear && !endNear) return 0;

                lock (_fallbackLock)
                {
                    _queryGrid = grid;
                    try
                    {
                        return GridAcousticOcclusion.CountWallCrossings(
                            start, end, emitMin, emitMax, GridAcousticOcclusion.DefaultMaxRaySteps, _faceQuery);
                    }
                    finally
                    {
                        _queryGrid = null;
                    }
                }
            }
            catch
            {
                return 0;
            }
        }

        public static MyCubeGrid ResolveEntityGrid(IMyEntity entity)
        {
            if (entity == null) return null;
            MyCubeGrid grid = entity as MyCubeGrid;
            if (AliveGrid(grid)) return grid;
            MyCubeBlock block = entity as MyCubeBlock;
            if (AliveBlock(block) && AliveGrid(block.CubeGrid)) return block.CubeGrid;
            MyEntity me = entity as MyEntity;
            if (me != null)
            {
                MyEntity top = me.GetTopMostParent();
                grid = top as MyCubeGrid;
                if (AliveGrid(grid)) return grid;
                block = top as MyCubeBlock;
                if (AliveBlock(block) && AliveGrid(block.CubeGrid)) return block.CubeGrid;
            }
            return null;
        }

        public static bool IsSamePhysicalGroup(MyCubeGrid a, MyCubeGrid b)
        {
            if (!AliveGrid(a) || !AliveGrid(b)) return false;
            if (ReferenceEquals(a, b)) return true;
            try
            {
                MyCubeGridGroups groups = MyCubeGridGroups.Static;
                if (groups == null || groups.Physical == null) return false;
                return groups.Physical.HasSameGroup(a, b);
            }
            catch
            {
                return false;
            }
        }

        public static bool AliveGrid(MyCubeGrid g)
        {
            return g != null && g.InScene && !g.Closed && !g.MarkedForClose;
        }

        static bool AliveBlock(MyCubeBlock b)
        {
            return b != null && !b.Closed && !b.MarkedForClose;
        }
    }
}
#endif
