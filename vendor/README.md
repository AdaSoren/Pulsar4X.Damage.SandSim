# Vendored code

Copies, not submodules, so that building this repository never writes into the source trees.

## vendor/pulsar/ (MIT, see vendor/pulsar/LICENSE)

From Pulsar4X (https://github.com/Pulsar4xDevs/Pulsar4x), branch `DamageBranch`, commit
`ad8b726b03920a68d0a8031658598bd8aedd46d1`. The files are unchanged.

| Here | In Pulsar4X | Used by |
|---|---|---|
| `Pulsar4X.Damage.Abstractions/` (*.cs, csproj; contract version 1.1.0) | `Pulsar4X/Pulsar4X.Damage.Abstractions/` | the plugin (compile-time reference only, not shipped) and both test projects (as the host's copy) |
| `GameEngine-Damage/DamageEnginePluginLoader.cs`, `DamagePluginLoadContext.cs`, `DamageEngineRegistry.cs` | `Pulsar4X/GameEngine/Damage/` | the integration tests, which load the built plugin exactly as Pulsar4X does |
| `Tests-Damage/DamageEngineConformanceTestsBase.cs` | `Pulsar4X/Pulsar4X.Tests/Damage/` | the unit tests (Pulsar's engine conformance suite) |

When the contract changes in Pulsar4X, re-copy these files and rebuild.

## vendor/sandsim/ (LGPL-3.0, see vendor/sandsim/LICENSE, COPYING, COPYING.LESSER)

`git archive` of SandSim (`claude-v2-c`) at commit `1c85ab4c9135304d44c17067e506a2e8a4c194db`, limited to
`src/SandSim.Core`, `src/SandSim.Harness`, `native/` (the C core, built with CMake into `native/build/`, which is
git-ignored), `global.json` and the licence files. The files are unchanged except for the Windows/portable-build changes of the
plugin's Pass 3 (13 Dec 2026): `native/CMakeLists.txt` (options `SS_MARCH`, `SS_STATIC_RUNTIME`; `sandsim_c.dll` name),
`native/src/common.h`, `contacts.c`, `solve.c` (Win32 clocks instead of `clock_gettime`) and
`src/SandSim.Core/Native/CNative.cs` (also looks in `runtimes/<rid>/native/`). None changes behaviour on Linux.

`vendor/sandsim/LICENSE` and `THIRD_PARTY.md` are the SandSim repository's own notices, kept verbatim. They mention
parts of that repository (the SDL3/ImGui front end and its native binaries) that are **not** copied here; none of those
binaries are in this repository or in the plugin.
