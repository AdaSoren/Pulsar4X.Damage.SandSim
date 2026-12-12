# Pulsar4X.Damage.SandSim

A damage engine for [Pulsar4X](https://github.com/Pulsar4xDevs/Pulsar4x) that runs each hit through **SandSim**, a 2D
material simulation (cells, bonds, fracture, melting, vapour). Engine id: **`sandsim`**.

Pass 1: kinetic hits only, on the ship's plan slice. Pass 2: finer default cells, slot health judged only by blocks on the
grid and without contents, armour plates reported, and replays (`DamageCaps.Replay`).

## Build

Requirements: .NET 10 SDK, CMake ≥ 3.16 and a C compiler with OpenMP (for SandSim's C core; `-p:SandSimNative=false`
skips it and SandSim falls back to its C# kernels).

```sh
dotnet build Pulsar4X.Damage.SandSim.sln -c Release
dotnet test  Pulsar4X.Damage.SandSim.sln -c Release
```

A normal build compiles the C core with `-march=native` (build it on the machine that runs it). For a portable Linux and Windows package see *Cross-platform package* below.

## Cross-platform package (Linux and Windows)

`tools/package.sh` assembles the folder Pulsar4X loads, `dist/Pulsar4X.Damage.SandSim/` (add `--zip` for a zip beside it):

```
Pulsar4X.Damage.SandSim.dll (+ .pdb, .deps.json, .runtimeconfig.json)   the plugin
SandSim.Core.dll, SandSim.Harness.dll (+ .pdb)                          SandSim
Data/*.json                                                              SandSim's material data
runtimes/linux-x64/native/libsandsim_c.so  and  libgomp.so.1             the C core, Linux
runtimes/win-x64/native/sandsim_c.dll                                    the C core, Windows
LICENSE, COPYING, COPYING.LESSER, THIRD_PARTY.md, licenses/, PLUGIN_COMMIT, NATIVE_BUILD_INFO
```

The folder is the same on both systems. There is no `Pulsar4X.Damage.Abstractions.dll` (the host's copy is used) and no
machine-tuned `libsandsim_c.so` beside the plugin. SandSim finds its native library next to `SandSim.Core.dll` first (a normal
`dotnet build`, which puts the `-march=native` build there), then in `runtimes/<rid>/native/`; Pulsar's
`DamagePluginLoadContext` looks in the same folders. `SANDSIM_C_LIB` (a full path) overrides both. A test
(`DistLayout_FindsThePrebuiltNativeLibrary_InTheRuntimesFolder`) loads the plugin through Pulsar's loader with only
`runtimes/<rid>/native/` and checks that the portable library is the one used.

The libraries in the package are **prebuilt**, committed under `prebuilt/<rid>/`, because the Windows one is cross-compiled and
most machines do not have the compiler. They are portable builds: `-march=x86-64-v2` (SSE4.2; set `SS_DIST_MARCH=x86-64-v3` for
AVX2), never `-march=native`. There are no `-ffast-math` and no FMA contraction, so the march does not change results.

- `sandsim_c.dll` (PE32+, x86-64, MinGW-w64 gcc, posix threads) has libgcc, libgomp and winpthreads linked in. It imports only
  `KERNEL32.dll` and `msvcrt.dll` (both on every Windows), and exports exactly the `ss_*` functions of `sandsim_c.h`.
- `libsandsim_c.so` needs only libc and libm, plus `libgomp.so.1`, which ships beside it (run path `$ORIGIN`; the distributions'
  `libgomp.a` cannot be linked into a shared library). It is built on Ubuntu 22.04 (glibc 2.35).

Rebuild them (after any change under `vendor/sandsim/native`) with `tools/build-native.sh`: `--linux` needs cmake and gcc;
`--win` needs the posix-thread MinGW-w64 gcc (Debian/Ubuntu: `gcc-mingw-w64-x86-64-posix`, i.e. `x86_64-w64-mingw32-gcc-posix`;
`wine64`, if installed, runs the C kernel tests on the dll). The script checks imports, exports and the kernel test, and writes
`prebuilt/<rid>/SOURCE_SHA256` (the hash of `vendor/sandsim/native` it was built from) and `BUILD_INFO`. `tools/package.sh`
refuses libraries that do not match the current sources. The Windows dll was built on Debian 13 (gcc 14-posix) and run under
wine (all C kernel checks passed); it has not been run under .NET on Windows yet.

Windows source changes in `vendor/sandsim/native`: `common.h` has `ss_clock_ns` (Win32 clocks instead of `clock_gettime`, used by the
diagnostic counters in `contacts.c` and `solve.c`), and `CMakeLists.txt` has `SS_MARCH`, `SS_STATIC_RUNTIME` and the `sandsim_c.dll`
name. `sandsim_c.h` already exported with `__declspec(dllexport)` on Windows. A normal `dotnet build` on Windows is not set up
(SandSim.Core's CMake step copies `libsandsim_c.so`); use `-p:SandSimNative=false` and the prebuilt `sandsim_c.dll`.

## Using it in Pulsar4X

The Release plugin folder is

```
src/Pulsar4X.Damage.SandSim/bin/Release/net10.0
```

(that is, `src/Pulsar4X.Damage.SandSim/bin/Release/net10.0` in this repository). Point Pulsar at it:

```sh
export PULSAR4X_DAMAGE_PLUGINS=src/Pulsar4X.Damage.SandSim/bin/Release/net10.0
```

or copy the folder's contents to `damage-engines/sandsim/` beside the Pulsar4X executable. Then choose the engine
`sandsim` in the game settings (`DamageEngineId`).

The folder holds `Pulsar4X.Damage.SandSim.dll` (the plugin), `SandSim.Core.dll`, `SandSim.Harness.dll`,
`libsandsim_c.so` and `Data/*.json`. It deliberately does **not** hold `Pulsar4X.Damage.Abstractions.dll`: Pulsar4X
provides the contract, and its `DamagePluginLoadContext` shares the host's copy with the plugin.

## Options

Set in Pulsar's `GameSettings.DamageEngineOptions` (handed to the engine as `DamageEngineContext.Options`). Keys start with `sand.`, except the general key `threads`, and are case-insensitive. Unknown or
unparsable keys are ignored and logged.

| Key | Default | Meaning |
|---|---|---|
| `threads` | auto | SandSim worker threads. `"auto"` (any case) or `"0"` = auto: the machine's logical processors (`Environment.ProcessorCount`). `"1"`..`"N"` = exactly that many (up to 1024). A negative or unparsable value is ignored and logged. |
| `sand.threads` | auto | Alias of `threads`, used only when `threads` is absent or unusable. If neither is set, the context's ThreadCount is used: 0 or less = auto, 1 or more = that count (Pulsar4X from DamageBranch 6baa224c8 passes 0 for Auto and mirrors explicit counts into `threads`). |
| `sand.cellM` | 0 (= min(scene `CellHintM`, 0.15 m)) | Cell size, metres. Set it to use exactly that size (then still coarsened to `sand.maxCells`). See *Cell size* below. |
| `sand.maxCells` | 250000 | The grid is coarsened until it has at most this many cells. |
| `sand.marginM` | 0 (= max(4 cells, 1 m)) | Empty space round the ship. |
| `sand.maxEventSimS` | 0.02 | Most simulated time spent on one hit, seconds. |
| `sand.settleS` | 0.004 | Simulated time after the projectile has crossed the ship, seconds. |
| `sand.stepS` | 0.00025 | Outer step; budget and cancellation are checked between steps. |
| `sand.maxWallS` | 20 | The engine's own wall-time cap per resolve (0 = none). Below Pulsar's 30 s watchdog. |
| `sand.destroyedBelow` | 0.01 | A slot whose health falls below this is reported destroyed (0). |
| `sand.projectileMaterial` | steel | SandSim material for a projectile without a usable material key. |
| `sand.strengthFromProfile` | true | Scale each block's bond strength by profile tensile strength ÷ SandSim material tensile strength (clamped 0.05–20). |
| `sand.priorWeakens` | true | A damaged slot's bonds are weakened in proportion to its prior health. |
| `sand.reportArmor` | auto | Which armour plates a result reports: `auto` = when no prior state is given or the prior state names the plate (so **none in game today**, see *Armour*), `true` = every plate whose health changed, `false` = none. |
| `sand.highFidelity` | false | SandSim's `SimConfig.HighFidelity()` (slower, finer). |
| `sand.native` | true | Use the C core when it loads; false runs the C# kernels. |
| `sand.dataDir` | (beside SandSim.Core.dll) | Folder of SandSim's `Data/*.json`. |
| `sand.<SimConfig property>` | | Any writable SandSim `SimConfig` property, e.g. `sand.VapourMaxSpeedMs=0`. |

## How a hit is resolved

1. **PrepareScene** turns the scene's first slice (Pulsar's `plan` slice) into a SandSim scene: whole cells centred on the
   ship, each block painted as SandSim rectangles, discs and shells in its mapped material (solids first, contents
   into their tank's hollow, armour last; slanted armour pieces follow the outline edge). Prior health weakens bonds
   (or removes a slot at health 0). Blocks are welded/bolted into one structure; loose blocks are free bodies.
2. **Materials**: `MaterialKeys.Parse`; resources and armour by name (stainless-steel → steel, LOX → lox, …), composites
   by their dominant part (`MaterialKeyInfo.Dominant`), components and unknown names by nearest density.
3. **Resolve** fires each `KineticHit` as a projectile along the hit's in-plane direction from just outside the ship,
   steps the simulation until it has crossed and settled, and reports each slot's health (see *Slot health*).
4. **ResolveAsync** runs on a pool thread (the engine advertises `Deferred` and `Slow`). The wall-time budget gives
   `Partial`; cancellation gives `Cancelled`; any error gives `Failed` (Pulsar then falls back to the simple engine).

### Cell size

Without `sand.cellM` the cell size is the scene's `CellHintM` capped at **0.15 m**. Pulsar's hint is the ship's depth ÷ 8,
about 1 m on a destroyer. At that size most small components get no cell at all: on the Xerxes, the nose sensor and the
bridge's copper block; on the Tynan (OPAS Medina), the bridge's crew, copper and steel blocks. 0.15 m is the coarsest size
that still puts both ships' nose sensors (0.18–0.22 m shells) on the grid. Measured with one thread, a 10 kg, 20 km/s slug
(nose or broadside), and timings that vary by ±30 % between runs:

| Cell | Xerxes 48.9 m (cells) | per hit | Tynan 86.2 m (cells) | per hit | Blocks with no cell (Xerxes / Tynan) |
|---|---|---|---|---|---|
| hint (0.98 / 1.42 m) | 61×26 | 0.25 s | 71×22 | 0.2–0.3 s | 73 / 171 |
| 0.20 m | 269×96 | 0.9–2.2 s | 453×105 | 0.6–1.5 s | 18 / 26 (Tynan sensor missing) |
| **0.15 m (default)** | 358×128 | 1.4–2.5 s | 604×139 | 1.9–2.8 s | 10 / 15 |
| 0.10 m | 537×192 | 2.1–7.7 s | 905×209 | 5.3–11.8 s | 6 / 7 |

So one resolve fits about 8 such hits in the 20 s `sand.maxWallS` cap. Past the cap the result is `Partial`.
`sand.threads` above 1 speeds up the larger grids.

### Slot health

A slot's health is prior × the mass-weighted mean health of the blocks it is **judged by** (equal weights when none of
them has a mass):

- Only blocks that are **on the grid** count, meaning blocks that got cells in the SandSim world. A block too small for a
  cell, or painted over by a later block, is left out. It is no longer counted as an unharmed 1.0. A slot with no block
  on the grid gets no verdict and keeps its prior health.
- **Contents** blocks (`Cargo`, `Fuel`, `Crew`) are still simulated: they fill holds and tanks, and stop and absorb
  projectiles. They are left out of the slot's health while a structural block of the slot is on the grid, so 2 t of
  cargo no longer dilutes an 8 kg hold frame's damage. A slot made only of contents is judged by its contents.
  `Coolant` stays structural: Pulsar's coolant zones are a coolant loop's pipework (steel, copper, nickel) carrying the
  component's own mass. `Explosive` and the other kinds are structural too.

### Armour

Armour plates (`BlockContents.Armor`, slot ids `armor.<edge>` or `armor.<edge>.<piece>`) are simulated and reported as
ordinary `ComponentDamage` under their own slot ids. Their health is computed the same way as other slots: prior × the
plate's health, the `sand.destroyedBelow` rule applies, and only plates whose health changed are reported. Pulsar's
`DamageResultApplier` ignores slot ids that are not components, so armour damage shows in the replay viewer and logs
but changes nothing on the ship.

Pulsar's prior state (`DamageService.PriorState`) names only component slots. Pulsar's conformance test
`PriorHealth_IsTheStartingPoint_WhenSupported` looks up every reported slot in the given prior state. So by default
(`sand.reportArmor=auto`) armour is reported only when there is no prior state, or the prior state names the plate; in
game that is never. Set `sand.reportArmor=true` to report armour in game. Plates then start at health 1 in every batch,
because Pulsar does not keep their health.

### Replay

The engine advertises `DamageCaps.Replay`. When `DamageBudget.Replay` asks for one (`Detail` not `None`),
`DamageResult.Replay` is filled; otherwise it stays null. The replay is built from the frames SandSim already records
while it steps a hit: health, bodies, and crop overlays over a full-grid background taken at launch. Recording never
steps, paints or reads health, so the damage result is the same with or without it (tested). Times are seconds from the
start of the resolve.

| Detail | Moments | Tracks | Keyframes | Frames |
|---|---|---|---|---|
| `Moments` | each impact, each slot destroyed | – | – | – |
| `Keyframes` | yes | one `projectile` track per hit (`hit<k>`) | at most 8 | – |
| `Full` | yes | yes | as many as the bytes allow | a frame at 0 (no change), one per SandSim frame (the slots changed since the last frame, the projectile's step as a ray), and a last frame with the reported health |

- **Keyframes** are the slice's grid. Each cell holds an index into `ShipScene.Materials` (by the cell's block, else by
  SandSim material; 255 = empty) and an integrity of 1 − SandSim's damage. Row 0 is the bottom (`BoundsM.Y`) row.
  Grids over 16 384 cells are downsampled by taking the most common material and the mean integrity of each block of
  cells (about 2 × 2 on a destroyer at 0.15 m).
- **Budgets**: `MaxFrames` defaults to 240 and `MaxBytes` to 2 MiB (Pulsar's replay store keeps 50 hits). Frames and
  keyframes are thinned evenly over the whole resolve. The first and last are always kept, and so is the frame at or
  just after each impact, even past `MaxFrames`. Keyframes take up to ¾ of the bytes (`Full`) and are downsampled further
  until at least two fit. Frames are in time order and never show damage before it happens.
- Cost: under 0.1 s and about 1.5 MB per hit on the Xerxes and Tynan.

## Pass 1 limitations (and what Pass 2 changed)

- **Kinetic only.** `BeamHit` and `BlastHit` are skipped with a note (the caps do not advertise them).
- **2D.** One slice (the first; other slices and `Scene3D` are ignored), 2D physics with depth = the slice's `DepthM`. The projectile is a slab of the slice's depth;
  its mass is scaled to that slab, so a hit's effect depends on depth and cell size. A hit along Z (top-down) is
  redirected in-plane toward the ship's centre.
- **Small slugs and thin armour.** At ~20 km/s SandSim breaks up light projectiles on thin plates (a 1 cm steel plate
  stops most of a < 0.5 kg slug from reaching a component 1 m behind it). That is the simulation, not a bug, but it
  makes light weapons weaker than in the simple engine.
- ~~**Armour slots are not reported**~~ **Pass 2:** armour plates are reported under their own slot ids, by default only
  when no prior state is given or it names the plate (see *Armour*; `sand.reportArmor=true` in game). Pulsar applies only
  component slots.
- ~~**Coarse cells**~~ **Pass 2:** cells default to min(`CellHintM`, 0.15 m) instead of `CellHintM` (~1 m), so small components get
  cells. Some blocks under ~0.1 m, or painted over by a neighbour, still get none (10 of 168 on the Xerxes, 15 of 284 on the Tynan).
- ~~**A block with no cells counts as unharmed** and **contents dilute structural health**~~ **Pass 2:** see *Slot health*.
- **Density is per material**, not per block: only strength follows the block's `MaterialProfile` (via bond scale).
  Components (`component:` keys) use the SandSim solid nearest in density.
- **Bonds**: `Bolted` is treated like `Welded` (one structure). CO₂ is placed as nitrogen (SandSim cannot paint CO₂).
- **No saved state.** `CaptureState` returns null; health alone carries between battles. The batch seed is unused
  (SandSim is deterministic).
- ~~**No replay**~~ **Pass 2:** replays (see *Replay*). Still **no overlays, breaches, debris, impulse or energy audit**.
- A `Cancelled` resolve leaves the prepared scene part-way through (Pulsar discards cancelled results and re-prepares).
- Speed (Pass 2 default cells): about 0.15–0.2 s to prepare a destroyer, and 1.4–2.8 s wall per 10 kg hit on one thread
  (Pass 1: 0.1–0.3 s per hit at ~1 m cells). See *Cell size*.

## Tests

- `tests/Pulsar4X.Damage.SandSim.Tests`: unit tests (mapping, options, scene building, prior health, kinetic damage,
  determinism, budget and cancellation; Pass 2: cell size, on-grid and contents rules, armour, replay) plus Pulsar's
  own engine conformance suite.
- `tests/Pulsar4X.Damage.SandSim.IntegrationTests`: loads the **built** plugin from its output folder with Pulsar's
  `DamageEnginePluginLoader` and `DamagePluginLoadContext` (vendored copies, unchanged) and runs a hit end to end.
  It is a separate project so the plugin and SandSim are never in that process's default load context.

## Licence

LGPL-3.0 for this repository's own code, Copyright (c) 2026 AdaSoren. See `LICENSE`, `COPYING`, `COPYING.LESSER`,
and `vendor/README.md` for the vendored Pulsar4X (MIT) and SandSim (LGPL-3.0) code.
