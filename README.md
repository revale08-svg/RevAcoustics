# Rev Acoustics

**Author:** Revale  
**Version:** 0.2.2  
**Target:** Space Engineers 1 (1.211+) — Pulsar Client Plugin

> [!WARNING]
> **First Draft / Early Public Release:** This is an initial public draft release. Expect rough edges, untested hardware or mod-list combinations, occasional bugs, and breaking config/API changes as the suite matures. Always back up your saves before testing, and please report issues with your `SpaceEngineers_*.log` and Pulsar `info.log`.

---

## Purpose

**Rev Acoustics** is a client-side Realistic Sound 2.0 + Tier-1 Shooter DSP overhaul for Space Engineers 1 built directly on the game's native **XAudio2 2.9** engine. Zero unsafe blocks, zero HTTP calls, zero obfuscation. Client-side audio only — never touches simulation physics, saves, or server state.

### Core Feature Set (v0.2.2)

| Feature | Description |
|---|---|
| **Distance Air-Absorption LPF** | ISO 9613-1 weather- and density-aware roll-off: `~10.5 / 5.1 / 2.1 / 1.3 kHz` at `50 / 100 / 250 / 500 m` in dry sea-level air. XAudio2 one-pole filter avoids biquad ceiling. Covers cockpit and Realistic spatial voices without indoor tail leakage. |
| **Cue-Range Carry Boost** | Post-rolloff gain up to `2.7x` within existing cue range past `45 m`. Toggle: `/ra toggle airlpf`. |
| **Tiered Outdoor Wet Tail Reverb** | PUL-109-compliant single-send `_midBus` (48–155 m, dry `0.80`/wet `0.62`) and `_farBus` (155 m+, dry `0.49`/wet `1.08`) routed to stage-1 `FXReverb` aux submix. Larger blasts briefly swell reverb gain and decay. Zero tail in sealed interiors. |
| **Canyon FXEcho Slapback** | P/Invoke `xaudio2_9.dll!CreateFX(CLSID_FXEcho)` (PUL-136, works around SharpDX 4.2.0 `NotSupportedException`). Activated by `≥ 2/4` horizontal `180 m` voxel/static-grid wall hits; `75..360 ms` slapback; off on open plains, indoors, caves, underwater, vacuum. |
| **Directional Emitter Cones** | Zero-alloc `dot(emitterAxis, toListener)` attenuation + LPF for thruster exhaust, turret muzzle, handheld weapons, and sound blocks (`3..8 m` proximity fade-in). |
| **Arrival-Aligned Blast Ducking** | Fast-attack `25 ms`, hold `120+ ms`, recovery `0.85..1.4 s`. Ducks ambient + near voices; zero double-ducking on tiered buses; HUD/Music untouched. Concussion LPF sweep on close blasts. |
| **Geometry-Driven Room Reverb** | Dynamic XAudio2 `FXReverb` scaled by sealed room volume: cockpits, tight corridors, large hangars, underground voxel caves. 57-byte `Pack=1` native serializer; strict `XAudio2Version.Version29` guard. |
| **Cross-Bulkhead Low-Pass Muffling** | Biquad LPF composing cleanly with vanilla helmet/cockpit filters and Tidewright's underwater filter. 384-cell airtight flood-fill covers bases without Air Vents. |
| **Speed-of-Sound Delay & Doppler** | Physical propagation delay (> 35 m, cap 8 s) and air-relative Doppler (`[0.55, 1.65]`). `18..35 m/s` smooth deadzone eliminates foot/orbit pitch wobble. |
| **Vacuum Boot Bone-Conduction** | 5,000 m/s steel wave, `420 → 210 Hz` distance LPF. |
| **Submarine Hull Stress Groaning** | CC0 44.1 kHz metallic groans. Strictly underwater (`≥ 5 m` depth); dry static bases and spawn rovers are immune. |

---

## Standalone or Paired?

**100% Standalone.** Works cleanly with zero required companion plugins.

### Optional Pairings (zero hard dependencies — AppDomain contracts)

| Companion Plugin | What Pairing Adds |
|---|---|
| **Rev EngineCore** *(highly recommended)* | Pre-computed sealed-room snapshots (`Rev.EngineCore.Enclosure.v1`) — room reverb and bulkhead occlusion track doors and airtightness with zero redundant flood-fill scans. |
| **Tidewright** *(highly recommended)* | Coordinates underwater audio filtering for smooth dry-room transitions in submerged grids. |
| **Rev Weather** | Feeds live humidity/precipitation for distance LPF weather scaling and arrival acoustics alongside thunder, rain, wind, and sonic booms. |
| **HopelessCaverns** | Supplies cave state for underground reverb gating. |

> **Compatibility note:** **Raytraced Audio** mutes native 3D game voices to replace them with its own mixer. Running both plugins together leaves Rev Acoustics' filters, tails, and reverb inaudible on those voices while arrival delay still applies — pick one or the other.

---

## In-Game Chat Commands (`/ra` or `/revaleacoustics`)

| Command | Action |
|---|---|
| `/ra status` | Detailed plugin status: environment, room volume, perf, telemetry counters. |
| `/ra on` / `/ra off` / `/ra toggle` | Enable/disable all effects. |
| `/ra preset <name>` | Force reverb preset override (`dry`, `cockpit`, `corridor`, `hangar`, `megahangar`, `cave`). |
| `/ra mach <speed>` | Override Mach 1 speed in m/s (default `120`). |
| `/ra reverb <scale>` | Adjust reverb wet scale (`0.0..1.0`). |
| `/ra trace` | Toggle shot/explosion trace logging (off by default). Detonation and arrival rows show estimates; spatial voice rows report cue and applied settings. |
| `/ra toggle airlpf` | Toggle distance air-absorption LPF + carry boost. |
| `/ra toggle tail` | Toggle outdoor distant-tail reverb buses. |
| `/ra toggle cones` | Toggle directional emitter radiation cones. |
| `/ra toggle echo` | Toggle canyon FXEcho slapback. |
| `/ra toggle ducking` | Toggle blast ducking + concussion LPF. |
| `/ra blastpreview` | Preview blast ducking + concussion LPF. |
| `/ra groanpreview` | Preview hull stress groaning. |
| `/ra bonepreview` | Preview vacuum bone-conduction thump. |
| `/ra delaypreview` | Preview speed-of-sound delay (80 m dummy blast). |
| `/ra help` | Full command list. |

---

## Architecture & Reviewer Guide (Pulsar PluginHub)

### Source Layout

```
src/
  Plugin.cs                          — IPlugin entry (LoadAssets + Init + Update + Dispose)
  Audio/
    AcousticsHarmonyPatches.cs       — All Harmony patches (3D/2D voice LPF, Doppler, delay, cones, ducking)
    AmbientMuffleSubmixController.cs — Stage-0 SubmixVoice for exterior water voices
    DistantTailSubmixController.cs   — Stage-0 _midBus/_farBus + stage-1 _tailSubmix (FXReverb + FXEcho)
    HullGroanAudioBank.cs            — WAV PUL-105 validator + MyCueBank/MyWaveBank registration
    ReverbSubmixController.cs        — Stage-1 FXReverb stereo submix (57-byte Pack=1 ABI)
  Core/
    AcousticPhysics.cs               — c_eff scaling, Doppler, bone-conduction, delay math
    DelayedSoundQueue.cs             — Thread-safe 64-slot ring buffer, 6 plays/tick, coalescing
    GridAcousticOcclusion.cs         — 384-cell airtight flood-fill + Amanatides-Woo wall DDA
    HullStressModel.cs               — Submarine-only hydrostatic + G/impact stress
    LockedSnapshot.cs                — Thread-safe snapshot helper
    NativeReverbParameters.cs        — 57-byte Pack=1 XAUDIO2FX_REVERB_PARAMETERS serializer
    OutdoorAmbientModel.cs           — Exterior water emitter/cue classifier + LPF targets
    PerfProbe.cs                     — 64-sample ring buffer (last/avg/p95/peak ms, 0 allocs)
    RoomReverbModel.cs               — Reverb profile computation + smoothing
    RoutedVoiceTable.cs              — Zero-alloc voice routing table for tail buses
    ShooterAcousticsModel.cs         — Distance LPF, carry, tier classifier, canyon echo, ducking, cones
    CompiledField.cs                 — Typed compiled private-field accessor (Harmony reflection helper)
  Bridge/
    AcousticWorldReader.cs           — 15 Hz listener/room/planet/cave/underwater snapshot
    DiscoverseContracts.cs           — Optional AppDomain reads (EngineCore enclosure, Weather, Tidewright, Caverns)
  Config/
    AcousticsChatCommands.cs         — /ra command parser and status formatter
    AcousticsConfig.cs               — INI-style persistent config with v1→v2 migration
assets/
  Audio/
    HullGroan_Light.wav              — CC0 44.1 kHz 16-bit mono PCM
    HullGroan_Heavy.wav              — CC0 44.1 kHz 16-bit mono PCM
    HullGroan_Crush.wav              — CC0 44.1 kHz 16-bit mono PCM
    BoneThump_Impact.wav             — CC0 44.1 kHz 16-bit mono PCM
    CREDITS-CC0.txt                  — Attribution
```

### XAudio2 / Harmony Hook Summary

| Hook / Submix | Purpose |
|---|---|
| `Apply3DPostfix` (Harmony) | Physical entity Doppler + per-voice biquad LPF (air absorption, occlusion, cones, concussion) |
| `OnStopPlayingPrefix` (Harmony) | Reclaim tail bus slots on voice stop |
| `ExplosionPlaySoundPrefix` (Harmony) | Intercept explosion sounds for speed-of-sound delay + blast notify |
| `PlayContactSoundPrefix` (Harmony) | Intercept impact sounds for speed-of-sound delay |
| `StartShootSoundPrefix` (Harmony) | Intercept shot sounds for speed-of-sound delay |
| `PlaySound2DPrefix` (Harmony) | Track 2D water ambient voices for `AmbientMuffleSubmixController` |
| `ReverbSubmixController` | Stage-1 stereo `FXReverb` downstream of `m_gameAudioVoice` |
| `AmbientMuffleSubmixController` | Stage-0 `SubmixVoice(UseFilter)` for exterior water 2D voices |
| `DistantTailSubmixController` | Stage-0 `_midBus`/`_farBus` + stage-1 `_tailSubmix` (`FXReverb` + `FXEcho`) |

### Config & Log Paths (respects `-appdata` via `MyFileSystem.UserDataPath`)

- **Config:** `<UserDataPath>\RevAcoustics\RevAcoustics.cfg`
- **Log:** `<UserDataPath>\RevAcoustics\RevAcoustics.log`

### Safety & Privacy Guarantees

- **Zero `unsafe` blocks.**
- **Zero network / HTTP calls and zero `Process.Start`.**
- **Zero obfuscation.**
- **Client-side audio only:** Never alters simulation physics, saves, or server state.
- **Dedicated server:** Hard no-op. Zero Harmony patches, zero XAudio2 calls.
- **Clean teardown:** `Dispose()` calls `UnpatchAll()` via `AcousticsHarmonyPatches.Uninstall(_harmony)`, restores all XAudio2 voice filters and submix sends to vanilla state, and disposes all audio buffers. `OnSessionUnloaded()` additionally resets filter table, hull model, blast state, canyon echo, and tail tracking.

### `LoadAssets(string folder)` Integration

Pulsar calls `LoadAssets(folder)` before `Init(gameInstance)` with the plugin's assets folder path. If the folder exists, it is used as `_assetRoot` for WAV lookup. Falls back to DLL-relative `RevAcoustics/` subdirectory then DLL directory itself, so local builds work without Pulsar.

---

## Installation

- **Pulsar PluginHub:** Install from PluginHub (when listed) or place `RevAcoustics.dll` + `RevAcoustics.xml` + `assets/Audio/*.wav` in your Pulsar local plugin folder and enable **Rev Acoustics** in Pulsar.

## Building From Source

```powershell
dotnet build RevAcoustics.csproj -c Release --no-incremental
```

Requires `Bin64` path set via `Directory.Build.props.user` or environment variable.
