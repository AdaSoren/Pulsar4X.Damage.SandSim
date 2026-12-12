# Pulsar4X.Damage.SandSim

A damage engine for [Pulsar4X](https://github.com/Pulsar4xDevs/Pulsar4x) that runs each hit through **SandSim**, a 2D
material simulation (cells, bonds, fracture, melting, vapour). Engine id: **`sandsim`**.

Pass 1: kinetic hits only, on the ship's plan slice.

## Build

Requirements: .NET 10 SDK, CMake ≥ 3.16 and a C compiler with OpenMP (for SandSim's C core; `-p:SandSimNative=false`
skips it and SandSim falls back to its C# kernels).

```sh
dotnet build Pulsar4X.Damage.SandSim.sln -c Release
dotnet test  Pulsar4X.Damage.SandSim.sln -c Release
```

The C core is compiled with `-march=native`: build it on (or for) the machine that runs the game.

## Using it in Pulsar4X

The Release plugin folder is

```
/mnt/66ce56a7-ded9-4732-8e62-e7fddd14c939/Programing/SandSim/Pulsar4X.Damage.SandSim/src/Pulsar4X.Damage.SandSim/bin/Release/net10.0
```

(that is, `src/Pulsar4X.Damage.SandSim/bin/Release/net10.0` in this repository). Point Pulsar at it:

```sh
export PULSAR4X_DAMAGE_PLUGINS=/mnt/66ce56a7-ded9-4732-8e62-e7fddd14c939/Programing/SandSim/Pulsar4X.Damage.SandSim/src/Pulsar4X.Damage.SandSim/bin/Release/net10.0
```

or copy the folder's contents to `damage-engines/sandsim/` beside the Pulsar4X executable. Then choose the engine
`sandsim` in the game settings (`DamageEngineId`).

The folder holds `Pulsar4X.Damage.SandSim.dll` (the plugin), `SandSim.Core.dll`, `SandSim.Harness.dll`,
`libsandsim_c.so` and `Data/*.json`. It deliberately does **not** hold `Pulsar4X.Damage.Abstractions.dll`: Pulsar4X
provides the contract, and its `DamagePluginLoadContext` shares the host's copy with the plugin.

## Options

Set in Pulsar's `GameSettings.DamageEngineOptions`. Keys start with `sand.` and are case-insensitive. Unknown or
unparsable keys are ignored and logged.

| Key | Default | Meaning |
|---|---|---|
| `sand.threads` | context ThreadCount | SandSim worker threads. **Pulsar currently always passes ThreadCount 1**, so set this to use more cores. |
| `sand.cellM` | 0 (= scene `CellHintM`) | Cell size, metres. |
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
   steps the simulation until it has crossed and settled, and reports each slot's health as prior × the mass-weighted
   mean of its blocks' remaining health.
4. **ResolveAsync** runs on a pool thread (the engine advertises `Deferred` and `Slow`). The wall-time budget gives
   `Partial`; cancellation gives `Cancelled`; any error gives `Failed` (Pulsar then falls back to the simple engine).

## Pass 1 limitations

- **Kinetic only.** `BeamHit` and `BlastHit` are skipped with a note (the caps do not advertise them).
- **2D.** One slice (the first; other slices and `Scene3D` are ignored), 2D physics with depth = the slice's `DepthM`. The projectile is a slab of the slice's depth;
  its mass is scaled to that slab, so a hit's effect depends on depth and cell size. A hit along Z (top-down) is
  redirected in-plane toward the ship's centre.
- **Small slugs and thin armour.** At ~20 km/s SandSim breaks up light projectiles on thin plates (a 1 cm steel plate
  stops most of a < 0.5 kg slug from reaching a component 1 m behind it). That is the simulation, not a bug, but it
  makes light weapons weaker than in the simple engine.
- **Armour slots are not reported**, as with the simple engine; armour does stop projectiles.
- **Density is per material**, not per block: only strength follows the block's `MaterialProfile` (via bond scale).
  Components (`component:` keys) use the SandSim solid nearest in density.
- **Bonds**: `Bolted` is treated like `Welded` (one structure). CO₂ is placed as nitrogen (SandSim cannot paint CO₂).
- **No saved state.** `CaptureState` returns null; health alone carries between battles. The batch seed is unused
  (SandSim is deterministic).
- **No replay, overlays, breaches, debris, impulse or energy audit** yet.
- A `Cancelled` resolve leaves the prepared scene part-way through (Pulsar discards cancelled results and re-prepares).
- Speed: about 2 ms to prepare a 10 m ship at 0.25 m cells; 0.1–0.3 s wall per hit.

## Tests

- `tests/Pulsar4X.Damage.SandSim.Tests`: unit tests (mapping, options, scene building, prior health, kinetic damage,
  determinism, budget and cancellation) plus Pulsar's own engine conformance suite.
- `tests/Pulsar4X.Damage.SandSim.IntegrationTests`: loads the **built** plugin from its output folder with Pulsar's
  `DamageEnginePluginLoader` and `DamagePluginLoadContext` (vendored copies, unchanged) and runs a hit end to end.
  It is a separate project so the plugin and SandSim are never in that process's default load context.

## Licence

LGPL-3.0 for this repository's own code, Copyright (c) 2026 AdaSoren. See `LICENSE`, `COPYING`, `COPYING.LESSER`,
and `vendor/README.md` for the vendored Pulsar4X (MIT) and SandSim (LGPL-3.0) code.
