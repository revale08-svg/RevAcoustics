# Changelog — Rev Acoustics

**Type:** Pulsar client plugin, dedicated-server no-op. **Target:** SE `1.211`, `net48`, `x64`, Harmony `2.4.2` / `3.0` (`CLR;CoreCLR`), `TreatWarningsAsErrors=true`. **Current version:** `v0.2.2`. **Config and log:** `<UserDataPath>\RevAcoustics\` (via `MyFileSystem.UserDataPath`, honoring `-appdata`). Yields underwater voice LPF to Tidewright and reads Rev Weather humidity, Rev EngineCore enclosure snapshots (`Rev.EngineCore.Enclosure.v1`), and HopelessCaverns cave state.

---

## Complete Feature Inventory (as of v0.2.2)

### Five Realistic Sound 2.0 Pillars + Tier-1 Shooter `XAudio2_9` Suite (`src/Core/`, `src/Audio/`, `src/Bridge/`)

| Pillar | Pure Core (`ACOUSTICS_NO_GAME`) | Live SE `1.211` Adapter |
|---|---|---|
| **1. Geometry-Driven XAudio2 Reverb** | `RoomReverbModel` (`AcousticEnvironment`: `Vacuum`, `Underwater`, `OpenOutdoors`, `Cockpit`, `Corridor`, `Hangar`, `MegaHangar`, `StoneCave`; log-volume interpolation across room buckets; metallic steel HF `-2.5 dB` vs warm stone cave `-9 dB`; air-density coupling; exponential smoothing `tau = 0.18 s`; session-only `ReverbPresetOverride`) + `NativeReverbParameters` (zero-alloc 57-byte `#pragma pack(push, 1)` XAudio2 `2.9` `XAUDIO2FX_REVERB_PARAMETERS` serializer/reader/differ bypassing SharpDX `4.2.0`'s broken `Pack=8` 60-byte struct) | `ReverbSubmixController`: downstream stereo stage-1 `SubmixVoice` (`SharpDX.XAudio2.Fx.Reverb`, `WetDryMix = 100f`, 57-byte `Pack=1` `_paramBuf`, strict `XAudio2Version.Version29` guard, `DeviceAlive` UAF guard, dry-before-route init, NaN/Infinity wet-gain clamp, `ReferenceEquals` ABA guard) |
| **2. Cross-Bulkhead Biquad Muffling** | `RoomReverbModel.ComputeBulkheadOcclusion` (same-room unoccluded, cross-bulkhead `450 Hz / 0.45x`, cockpit-vs-outside `340 Hz / 0.42x`, cross-grid `360 Hz / 0.45x`, open-air/unsealed wall crossings `950 -> 520 -> 320 Hz`, deep multi-wall sealed `<= 280 Hz`, underwater always yields unoccluded); `GridAcousticOcclusion` (zero-alloc bounded 384-cell 6-neighbor airtight flood-fill + 6-connected Amanatides-Woo wall/door DDA); `OutdoorAmbientModel` (exterior water emitter & cue classifier) | `AmbientMuffleSubmixController`: lazy stage-0 `SubmixVoice(UseFilter)` routing 2D water voices with LPF + gain (`380 Hz / 0.28x` sealed room, `320 Hz / 0.24x` closed cockpit); 2D/3D exterior water cue tracking (`JBeach`, `JOcean`, etc.) under `AmbientUpdateLock` + `MatrixLock` |
| **3. Scaled `c_eff` & Fast-Craft Doppler** | `AcousticPhysics` (`DefaultMach1Mps = 120 m/s` at `288 K` EarthLike; ideal-gas scaling across EarthLike, Mars, Pertam, Titan, Venus; lapse rate; unclamped air-relative Doppler `[0.55, 1.65]`; `ComputeCraftDopplerBlend` / `ComputeCraftDoppler` smooth `18..35 m/s` deadzone) | `AcousticsHarmonyPatches.Apply3DPostfix`: physical entity velocity (`ListenerVel` from cockpit/passenger-seat/character, excluding `MyRemoteControl`), unclamped Doppler write |
| **4. Universal Speed-of-Sound Queue + Vacuum Bone Conduction** | `DelayedSoundQueue` (thread-safe zero-alloc 64-slot ring buffer, `MaxPlaysPerTick = 6`, `8 m / 80 ms` coalescing, priority eviction); `AcousticPhysics.ComputeArrivalDelaySec` (`> 35 m`, cap `8 s`) & `ComputeBoneConduction` (`5,000 m/s` steel wave, `420 -> 210 Hz` LPF) | `AcousticsHarmonyPatches` prefixes on `MyExplosion.PlaySound`, `MyGunBase.StartShootSound`, `MyAudioComponent.PlayContactSound` + `[ThreadStatic] BypassDelay`, 8-slot emitter pool |
| **5. Underwater Submarine Hull Stress Groaning** | `HullStressModel` (gated on `IsUnderwater && UnderwaterDepthM >= 5.0 m`; hydrostatic crush + high-G/impact stress; dynamic `6.5 s -> 1.6 s` cooldown; mass-scaled pitch `[0.84, 1.08]`); `HullGroanAudioBank` (`PUL-105` 44.1 kHz 16-bit mono PCM validator + copy-and-swap `MyCueBank`/`MyWaveBank` registration) | 4 ffmpeg-mastered `44100 Hz 16-bit mono PCM` WAVs: `HullGroan_Light.wav`, `HullGroan_Heavy.wav`, `HullGroan_Crush.wav`, `BoneThump_Impact.wav` |
| **6. Tier-1 Shooter `XAudio2_9` Suite** | `ShooterAcousticsModel`: ISO 9613-1 distance air-absorption LPF + weather humidity; cue-range carry boost; hysteretic `Near`/`Mid`/`Far` tier classifier; `ExplosionTailEnvelope` blast-energy swell; directional radiation cones; canyon `FXEcho` slapback; `BlastDuckingModel` arrival-aligned ducking + concussion LPF | `DistantTailSubmixController`: `PUL-109`-compliant single-send stage-0 `_midBus`/`_farBus` → stage-1 `_tailSubmix` (`FXReverb @ 0` + `FXEcho @ 1`); directional cones; cockpit/Realistic LPF without indoor tail leak; `NativeEchoParameters.CreateNativeFXEcho` P/Invoke (`PUL-136`) |

### World Reader, Bridges & Commands (`src/Bridge/`, `src/Config/`, `src/Core/PerfProbe.cs`)

- **`AcousticWorldReader`:** 15 Hz full listener/room/planet/cave/underwater snapshot (`EnclosureBridge.RefreshCache()` cached AppDomain lookup, `MyGamePruningStructure.GetTopMostEntitiesInBox(±3 m)` stationary/jetpack grid fallback, zero-alloc `MyGridGasSystem.GetOxygenRoomForCubeGridPosition` + pre-sized 384-cell airtight structural flood-fill fallback, `AcousticOriginPos` / `UsedChestFallback` 3P camera wall-clip protection, 4 horizontal `180 m` canyon wall `CastRay` probes, `RevaleWeather` humidity read, `HopelessCaverns` cave state).
- **`PerfProbe`:** 64-sample ring buffer tracking `last` / `avg` / `p95` / `peak` ms (`0` allocs), reported in `/ra status` and 60 s log flush.
- **Client Commands (`/ra`, `/revaleacoustics`):** `status`, `on`, `off`, `toggle`, `preset`, `mach`, `reverb`, `groanpreview`, `bonepreview`, `delaypreview`, `blastpreview`, `trace`, and `help`. `/ra toggle airlpf|tail|cones|echo|ducking` for per-feature toggles.
- **Steady-state performance:** Typed compiled audio-field reads, reusable matrix and enclosure buffers, and a bounded six-arrival selection. Trace formatting and logging execute only when tracing is enabled.

---

## Version History

### [Unreleased] - 2026-12-28

#### Changed
- **Pulsar v2.5.0 Interim (`.NET 10` / `CoreCLR`) support (`PluginHub/RevAcoustics.xml`):** Updated `<Runtimes>` from `CLR` to `CLR;CoreCLR` so PluginHub lists Rev Acoustics on both Pulsar Legacy (`.NET Framework 4.8`) and Pulsar Interim (`.NET 10`). Verified live on both runtimes with Harmony `3.0.0-rc.11` and all 3 `XAudio2_9` submixes (`0` errors).

### [Unreleased] - 2026-12-27

#### Fixed
- Prevented stale outdoor-tail voice routing after world/audio-engine reload; dead or replaced engines now clear attachment state, while `/ra off` retains muted submixes only with a live engine.
- Limited stopped-voice rerouting to tracked outdoor-tail voices, leaving HUD, music, and untracked pooled voices untouched.
- Prevented lower-priority arrivals from interrupting higher-priority sounds when all 24 emitters are busy.
- Corrected PluginHub help/status commands, removed the nonexistent `/ra reload`, normalized manifest dashes to ASCII, and packaged the manifest from `PluginHub\RevAcoustics.xml`.

### [0.2.2] — 2026-12-24

#### Changed
- **Verified CC0 1.0 hull groan audio:** Replaced `HullGroan_Light.wav`, `HullGroan_Heavy.wav`, and `HullGroan_Crush.wav` with mastered 44.1 kHz 16-bit mono PCM cues from the Internet Archive's verified CC0 1.0 USC Sound Effect Archive (`SSE_Library_METAL`), with full URLs, filenames, timestamps, and license terms in `assets/Audio/CREDITS-CC0.txt`.
- **Expanded delayed emitter pool (`8 → 24`) with priority eviction** (`src/Plugin.cs`): Tracks sound priority (`Explosion > Collision > WeaponShot`) and start timestamps so bursts of distant gunfire evict older shots instead of cutting off active explosions.
- **Manifest & docs:** Removed redundant `Lib.Harmony` NuGet reference (Harmony 3 forward-compatible), cleaned `<Runtimes>CLR</Runtimes>` and `<Platforms>Windows;Proton</Platforms>`, removed duplicate root `RevAcoustics.xml`, and documented Raytraced Audio coexistence.

#### Fixed
- **Respect `-appdata` (`MyFileSystem.UserDataPath`):** `Plugin.Init` now stores `RevAcoustics.cfg` and `RevAcoustics.log` under `Path.Combine(MyFileSystem.UserDataPath, "RevAcoustics")` instead of hardcoded `%AppData%`.
- **EngineCore enclosure pairing (`src/Bridge/DiscoverseContracts.cs`):** Reads `"Rev.EngineCore.Enclosure.v1"` first with `"Revale.DiscoverseBus.Enclosure.v1"` fallback so pairing with `Rev EngineCore` connects automatically.
- **`/ra off` XAudio2 outdoor submix leak (`src/Audio/DistantTailSubmixController.cs`):** `DrainStoppedVoicesLocked` reroutes stopped voices back to `m_gameAudioVoice` before untracking, and `/ra off` mutes/bypasses submixes without destroying them mid-session; submixes are destroyed cleanly only on `Dispose()`.
- **Chat command hot-path (`src/Plugin.cs`):** Checks exact `/ra` / `/revaleacoustics` prefix before invoking `BuildStatus()`, avoiding per-message string formatting and WAV file checks.

---

### [0.2.1] — 2026-12-20

#### Changed
- **Sharpened XAudio2 one-pole distance LPF contrast** (`src/Audio/AcousticsHarmonyPatches.cs`, `src/Core/ShooterAcousticsModel.cs`): In dry sea-level air, cutoff is approximately `10.5 / 5.1 / 2.1 / 1.3 kHz` at `50 / 100 / 250 / 500 m`. Avoids biquad cutoff ceiling. Distance filtering now also covers cockpit and Realistic spatial playback without indoor tail leakage.
- **Cue-range carry boost** (`src/Core/ShooterAcousticsModel.cs`): Bounded post-rolloff gain up to `2.7x` within existing cue range and available source headroom, beyond `45 m`. Controlled by `/ra toggle airlpf`.
- **Stronger outdoor Mid/Far wet tails** (`src/Audio/DistantTailSubmixController.cs`, `src/Core/ShooterAcousticsModel.cs`): Mid `0.80` dry / `0.62` wet, Far `0.49` dry / `1.08` wet. Larger blasts briefly raise outdoor reverb gain and decay. No outdoor wet tails play in sealed interiors.
- **Arrival-aligned blast ducking** (`src/Core/ShooterAcousticsModel.cs`, `src/Plugin.cs`): Ducking and concussion sweep aligned with shockwave arrival while preserving vanilla distant-variant selection.
- **`/ra trace`** (`src/Config/AcousticsChatCommands.cs`, `src/Plugin.cs`): Off by default; detonation and arrival rows show estimates; spatial voice rows report the selected cue and applied settings.

#### Verification
- Release build `--no-incremental` `TreatWarningsAsErrors=true`: **`0` warnings / `0` errors**.
- Dev suite `RevaleAcousticsTests.exe`: **`230/230` tests passed** (exit `0`). Not compiled separately in publish (source sync only).

---

### [0.2.0] — 2026-12-18 (Tier-1 Shooter `XAudio2_9` Upgrade)

#### Added
- **ISO 9613-1 Distance Air-Absorption + Weather Humidity LPF** (`src/Core/ShooterAcousticsModel.cs`, `src/Bridge/AcousticWorldReader.cs`, `src/Audio/AcousticsHarmonyPatches.cs`): Rolls off high frequencies outdoors past `20 m` (`20 kHz -> 950 Hz` floor) scaled by air density and live weather humidity read zero-alloc from `RevaleWeather`'s AppDomain key (vanilla `MySectorWeatherComponent.GetWeatherIntensity` fallback). Composed via `min(bulkhead, airAbsorption, cone, concussion)` onto each voice's biquad filter.
- **Tiered Outdoor Distant-Tail Wet Aux Submixes** (`src/Audio/DistantTailSubmixController.cs`, `src/Core/RoutedVoiceTable.cs`): `PUL-109`-compliant single-send stage-0 router buses (`_midBus` `48..155 m`, `_farBus` `155 m+`) mirroring gain into `[m_gameAudioVoice, stage-1 _tailSubmix]` hosting `FXReverb @ 0` + `FXEcho @ 1`. Pure-memory `_stopRingLock` leaf ring buffer synced with `OnStopPlayingPrefix`.
- **Outdoor Canyon / Cliff `FXEcho` Slapback** (`src/Core/ShooterAcousticsModel.cs`): P/Invoke `xaudio2_9.dll!CreateFX(CLSID_FXEcho)` with `FXECHO_INITDATA { MaxDelay = 2000f }` wrapped in `AudioProcessorNative` + exact 12-byte `FXECHO_PARAMETERS` (PUL-136). Driven at `<= 2 Hz` by 4 horizontal `180 m` outdoor `CastRay` probes against `MyVoxelBase` / static mega-grids.
- **Directional Emitter Radiation Cones** (`src/Audio/AcousticsHarmonyPatches.cs`): Zero-alloc `dot(emitterAxis, toListener)` attenuation + LPF for `MyThrust` (exhaust forward), `MyLargeTurretBase` (aimed forward), `MyUserControllableGun` (muzzle forward), and `MySoundBlock`.
- **Combat Blast Ducking & Concussion LPF** (`src/Core/ShooterAcousticsModel.cs`, `src/Plugin.cs`): Fast-attack `25 ms`, hold `120+ ms`, smooth-recovery `0.85..1.4 s` ducking of ambient + near voices. Zero double-ducking on tiered voices; HUD/Music untouched.
- **Config v2 & Commands** (`src/Config/AcousticsConfig.cs`, `src/Config/AcousticsChatCommands.cs`): Persisted toggles (`EnableDistanceAirAbsorption`, `EnableDistantTail`, `EnableEmitterCones`, `EnableCanyonEcho`, `EnableBlastDucking`, `*Strength`), backward-compatible with v1 configs, `/ra toggle airlpf|tail|cones|echo|ducking`, `/ra blastpreview`.

---

### [0.1.6] — 2026-12-14 (Standalone Release — Steady-State Allocation & Burst-Work Audit)

#### Changed
- Removed repeated reflection from reverb attachment checks, buffered-water routing, hull cue-bank checks, and explosion field reads.
- Reduced enclosure refresh work by reusing completed room buffers; over-capacity probes reject before growing scratch storage.
- Arrival queues select up to six ready sounds in one bounded slot scan, preserving earliest-arrival order, coalescing, priority eviction, and synchronization with producers.
- Reused own-cue logging delegate; released consumed event references from playback scratch storage.

#### Added
- Standalone **Rev Acoustics** `RevAcoustics.dll` / `RevAcoustics.xml` with Pulsar `LoadAssets(string folder)` integration for PluginHub from-source builds (falls back to DLL-relative `RevAcoustics/` or DLL dir).

---

### [0.1.5] — 2026-12-11 (Underwater-Only Submarine Hull Groan & Stationary-Block Doppler Fix)

#### Fixed
- Submarine hull groans firing on dry static bases and spawn rovers: gated `HullStressModel.Step` strictly to `IsUnderwater && UnderwaterDepthM >= 5.0 m`. Added `IsStaticGrid` tracking; dry/shallow stale impulse cleared atomically before next dive.
- Audio pitch warping near parked blocks: replaced raw camera displacement `CameraVel` with physical entity `ListenerVel` (cockpit/seat/character, excluding `MyRemoteControl`). Added `ComputeCraftDopplerBlend` smooth cubic deadzone `18..35 m/s`.

---

### [0.1.4] — 2026-12-10 (Live `XAudio2_9` Interior `FXReverb` Gain Calibration — `PUL-114`)

#### Changed
- Calibrated interior `FXReverb` presets (`+17 dB` on small steel rooms): recalibrated `WetGain` (`0.38..0.70`), `ReflectionsGainDb` (`+5.0..+7.0 dB`), `ReverbGainDb` (`+1.0..+9.0 dB`) matching Microsoft I3DL2 operating ranges.

#### Fixed
- Concurrency & teardown: added `AmbientUpdateLock`, removed dead `Remove2DAmbientByKey`, gated `StoreFilterLocked` on live slot match, passed `isUnderwater: false` during `Uninstall()`/`OnSessionUnloaded()`.

---

### [0.1.3] — 2026-12-10 (Exterior Water Audio Bulkhead Muffling — `PUL-113`)

#### Added
- `AmbientMuffleSubmixController`: lazy stage-0 `SubmixVoice(UseFilter)` routing buffered 24 kHz mono 2D water voices with smooth LPF + gain over `0.16 s`.
- 2D & 3D exterior water cue muffling (`OutdoorAmbientModel`, `AcousticsHarmonyPatches`): zero-alloc 16-slot snapshot table under `AmbientUpdateLock` + `MatrixLock`.

---

### [0.1.2] — 2026-12-10 (Stationary Grid Fallback, Ventless Airtight Room Flood-Fill & Wall-Crossing Occlusion — `PUL-112`)

#### Fixed
- Zero muffling/reverb while standing still in sealed rooms (`PUL-112`): `MyGamePruningStructure.GetTopMostEntitiesInBox(±3 m)` fallback with 4-slot miss cache.
- Zero muffling/reverb in sealed bases without Air Vent: `GridAcousticOcclusion` zero-alloc bounded 384-cell 6-neighbor airtight structural flood-fill.
- Removed `MyGridGasSystem.GetSafeOxygenBlock` hot-path heap allocation; gated `SetFilterParameters` behind `VoiceHasFilter`.

#### Added
- 6-connected Amanatides-Woo wall/door crossing occlusion (`GridAcousticOcclusion.CountWallCrossings`) with multi-cell emitter footprint and `inSolidWall` state machine.

---

### [0.1.1] — 2026-12-10 (Critical XAudio2 `2.9` 57-Byte `Pack=1` Reverb ABI Fix — `PUL-111`)

#### Fixed
- Total game/music/HUD audio silence (`PUL-111`): replaced broken `SharpDX.XAudio2.Fx.ReverbParameters` (`Pack=8`, 60 bytes) with zero-allocation 57-byte `#pragma pack(push, 1)` serializer (`NativeReverbParameters.cs`) matching `xaudio2fx.h` ABI on `XAudio2_9.dll`.
- Audio device reset UAF guard in `ReverbSubmixController.Apply`; strict `XAudio2Version.Version29` guard.

---

### [0.1.0] — 2026-12-09 (Initial Release)

#### Added
- Full standalone Pulsar client plugin implementing all 5 pillars of Realistic Sound 2.0 (`RevaleAcoustics.dll`, `RevaleAcoustics.xml`, 4× `44100 Hz 16-bit mono PCM` WAVs + `CREDITS-CC0.txt`).
