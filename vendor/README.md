# Vendored code

Copies, not submodules, so that building this repository never writes into the source trees.

## vendor/pulsar/ (MIT, see vendor/pulsar/LICENSE)

From Pulsar4X (https://github.com/Pulsar4xDevs/Pulsar4x), branch `DamageBranch`. The files are unchanged copies:

- `Pulsar4X.Damage.Abstractions/` (all files) and `Tests-Damage/DamageEngineConformanceTestsBase.cs`: commit
  `664c45947` (APHE and HESH warheads; synced for the plugin's 0.4.0, 13 Dec 2026). Since `109e5e3f3` (Pass 3) only
  `Batch.cs` changed, and it is a verbatim copy of `664c45947`'s: `KineticHit`'s init-only `InternalBurst`
  (`InternalBurstSpec(YieldJ, FuzeDelayS, FragmentCount, FragmentMassKg, FragmentSpeedMs)`, with `EnergyJ`; `RequiredCap` is
  `Kinetic | Blast` when it is set) and `BlastHit`'s init-only `IsContact` and `PadRadiusM`, all binary compatible with the
  old constructors. `109e5e3f3` had added `ReplayKeyframe`'s `CellPhase`, `CellGas`, `CellColour` and `ReplayCellPhase`, a doc
  comment on `DamageEngineContext.ThreadCount` and two armour-plate prior-health conformance tests.
- `GameEngine-Damage/`: commit `ad8b726b03920a68d0a8031658598bd8aedd46d1`. Up to `664c45947` the vendored files change
  only in `DamageEngineRegistry.cs` (a `DefaultEngineId` that needs Pulsar's `SimpleDamageEngine` and the shared loader),
  which the tests here do not use, so the loader files were not re-copied.

| Here | In Pulsar4X | Used by |
|---|---|---|
| `Pulsar4X.Damage.Abstractions/` (*.cs, csproj; contract version 1.1.0) | `Pulsar4X/Pulsar4X.Damage.Abstractions/` | the plugin (compile-time reference only, not shipped) and both test projects (as the host's copy) |
| `GameEngine-Damage/DamageEnginePluginLoader.cs`, `DamagePluginLoadContext.cs`, `DamageEngineRegistry.cs` | `Pulsar4X/GameEngine/Damage/` | the integration tests, which load the built plugin exactly as Pulsar4X does |
| `Tests-Damage/DamageEngineConformanceTestsBase.cs` | `Pulsar4X/Pulsar4X.Tests/Damage/` | the unit tests (Pulsar's engine conformance suite) |

When the contract changes in Pulsar4X, re-copy these files and rebuild.

## vendor/sandsim/ (LGPL-3.0, see vendor/sandsim/LICENSE, COPYING, COPYING.LESSER)

SandSim (`claude-v2-c`) at commit `0e351feb11308feda4b86bbd3593e00877110817` ("Blast upgrades: thick and free-standing
walls, liquid tanks, contact spall"), limited to `src/SandSim.Core`, `src/SandSim.Harness`, `native/` (the C core, built
with CMake into `native/build/`, which is git-ignored), `global.json` and the licence files. It began as a `git archive` of
`1c85ab4c9135304d44c17067e506a2e8a4c194db`; for the plugin's 0.4.0 (13 Dec 2026) the upstream diff `1c85ab4..0e351fe` of
those paths was applied on top (`git diff 1c85ab4 0e351fe -- src/SandSim.Core src/SandSim.Harness native`, applied cleanly):
it touches only managed code (`SandSimHarness.cs`, `Sim/SimConfig.cs`, `Sim/SimEvent.cs`, `Sim/Simulation.Blast.cs`,
`Sim/Simulation.Metrics.cs`, `SandSim.Harness/EventSpecs.cs`, `HarnessTypes.cs`), nothing in `native/`, so the prebuilt
libraries' `SOURCE_SHA256` still matches. The files are those of `0e351fe` except for the Windows/portable-build changes of the
plugin's Pass 3 (13 Dec 2026), which are kept: `native/CMakeLists.txt` (options `SS_MARCH`, `SS_STATIC_RUNTIME`;
`sandsim_c.dll` name), `native/src/common.h`, `contacts.c`, `solve.c` (Win32 clocks instead of `clock_gettime`) and
`src/SandSim.Core/Native/CNative.cs` (also looks in `runtimes/<rid>/native/`). None changes behaviour on Linux.

`vendor/sandsim/LICENSE` and `THIRD_PARTY.md` are the SandSim repository's own notices, kept verbatim. They mention
parts of that repository (the SDL3/ImGui front end and its native binaries) that are **not** copied here; none of those
binaries are in this repository or in the plugin.
