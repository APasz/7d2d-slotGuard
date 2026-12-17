# SlotGuard

Keep empty locked slots free during automatic item placement in **7 Days to Die**, including **Undead Legacy**. Existing stacks can still receive top-ups, manual placement stays available, and the normal hotbar fallback is preserved.

See the [player guide](README_PLAYER.md) for installation and settings.

Downloads: [Nexus Mods](https://www.nexusmods.com/7daystodie/mods/14547) · [7daystodiemods.com](https://7daystodiemods.com/mods/slotguard) | Source: [GitHub](https://github.com/APasz/7d2d-slotGuard)

## Compatibility

Supports v1.4+ (prior versions may work but are untested), and Undead Legacy.

The same binary passed managed checks against these installations:

| Runtime API | Game | Runtime Harmony |
| --- | --- | --- |
| `Legacy14` | Vanilla 1.4 b8 | TFP |
| `Legacy26` | Vanilla 2.6 b14; 2.6 b14 + Undead Legacy 2.7.40 | TFP; BepInEx |
| `Modern` | Vanilla 3.5.0 b10 experimental | TFP |

Vanilla 1.4 has native backpack locks but no native container or vehicle slot locks. SlotGuard uses existing lock state; it does not add locking controls or persistence to versions lacking them.

The author has confirmed in-game operation on vanilla 1.4, 2.6 and 3.5, and Undead Legacy.

The managed test harness compiles rewritten methods from the installed assemblies and exercises insertion, stacking, rejection and capacity using native game classes. It does not start Unity or install native Harmony detours. A two-client multiplayer session remains a separate validation step.

## Implementation

The scope is an enum loaded once from `mod/Settings.xml`, embedded as the single source for the default. Settings select backpack protection, container/vehicle protection, or both. Invalid settings and unsupported method shapes fail initialisation and remove only SlotGuard's patches.

Small transpilers guard native empty-slot and stacking predicates, preserving item restrictions, return values, change notifications and overflow paths. The legacy backpack insertion helper retains native stack compatibility checks and reference/count semantics for valid input. It rejects incoming stacks already held in the bag, negative counts and null arguments or slots before mutation, and checks count addition for overflow before writing either stack. Invalid input throws without issuing a backpack change notification. Capacity checks also exclude reserved empty slots from crafting/consumption checks, quest reward snapshots and inventory-layout restoration. A slot with zero items is treated as empty even if another mod leaves its previous item type behind.

`InventoryAdapter` detects the installed API shape at startup. It binds lock arrays, packed locks, storage grids, moved fields and field/property changes to cached typed delegates. Game enum values are resolved by name; they are never baked into the DLL. Stacking guards preserve the discovered native signature, including `ref` and `out` parameters. Error logging also binds the runtime's overload once. Version-specific game types appear only in startup discovery, so the assembly can load on versions without those types. Capacity and inventory-layout guards identify the source inventory from the native instructions, so shared empty stack references cannot cause backpack locks to suppress hotbar space. Quest snapshot guards identify the backpack by its owner rather than call order.

Ownership and lock readers bind once to typed delegates. Gameplay guards perform no reflection, dictionary lookup, boxing, file access, polling or temporary collection allocation. Quest simulations may allocate a smaller snapshot when reserved empty slots exist; consumption simulations normalise stale empty entries without changing live stacks.

Backpack protection applies only to local player entities. Dedicated servers skip initialisation. Container and vehicle transfers retain the game's own authority and synchronisation; SlotGuard adds no network messages, persistent state or save format changes. Each client chooses its own scope. Unmodded clients and independent mods can still fill shared containers according to their own behaviour.

The mod does not patch direct slot setters or network update handlers. Mods that bypass automatic placement, or replace the same inventory methods, may need compatibility work. On legacy versions, backpack insertion replaces the call to `ItemStack.AddToItemStackArray`, so other mods' patches on that helper do not run for bag insertion; native `ItemStack.CanStackWith` is still called. The test harness validates the supplied method shapes; unsupported changes are rejected rather than guessed.

## Build and test

Repository layout:

- `src/`: mod code.
- `mod/`: settings and mod metadata templates; packaging stamps the version from `SlotGuard.csproj`.
- `tests/`: managed compatibility and behaviour checks.
- `README_PLAYER.md`: player guide included in the release archive.
- `bin/`, `obj/`, `artifacts/` and `dist/`: generated outputs excluded from Git.

Requires a **.NET 8+ SDK**, game assemblies and the game's runtime Harmony. Production targets the game's **.NET Framework 4.8** profile using its managed assemblies as references. No game assemblies are redistributed.

Production needs only `GameDir`; it has no API-specific compilation flags. Test builds additionally require `GameApi` (`Legacy14`, `Legacy26` or `Modern`) to select fixtures matching their reference assemblies. `SEVEN_DAYS_TO_DIE_DIR` can supply `GameDir`. Builds prefer `BepInEx/core/0Harmony.dll` when present, otherwise `Mods/0_TFP_Harmony/0Harmony.dll`; override with `HarmonyDir` when needed.

```sh
dotnet build SlotGuard.csproj -c Release -p:GameDir="/path/to/game"
dotnet build tests/SlotGuard.Tests.csproj -c Release -p:GameDir="/path/to/game" -p:GameApi=Legacy26
dotnet tests/bin/Release/net48/SlotGuard.Tests.exe "/path/to/game" "/path/to/game/BepInEx/core"
dotnet build SlotGuard.csproj -c Release -t:PackageModlet -p:GameDir="/path/to/game"
```

For vanilla, pass its `Mods/0_TFP_Harmony` directory to the test executable. Tests run under .NET 8 or a newer runtime without Mono, Unity or native detours. `ProductionAssembly` can select an already-built `SlotGuard.dll` for cross-runtime validation. Build production once, then rebuild only the test executable against each installation and run it in a fresh process. Confirm its copied `tests/bin/Release/net48/SlotGuard.dll` matches the original DLL byte-for-byte. The test project does not rebuild production.

The harness checks installed method shapes and emitted IL, every production type and non-generic method signature, runtime adapter selection, field/property bindings, null and short lock masks, native `ref`/`out` stacking, storage rejection, reordered quest snapshots, ambiguous-snapshot rejection, all configuration scopes, local/remote ownership, native insertion and top-ups, full-inventory rejection, stale empty slots, actual capacity and consumption simulations, shared-stack hotbar fallback, quest snapshots and per-call allocations. Builds and tests never install the mod.

## Distribution

Packaging stages five files under `artifacts/package/SlotGuard/`: `SlotGuard.dll`, `ModInfo.xml`, `Settings.xml`, `LICENSE` and `README_PLAYER.md` renamed to `README.md`. It writes `dist/SlotGuard-<version>.zip`, taking the version from `SlotGuard.csproj`. Staging is rebuilt on each packaging run. Game assemblies, Harmony, development documentation and test files are excluded.

### GitHub releases

`SlotGuard.csproj` is the only version source. Change its `Version` for each release; packaging replaces the `0.0.0` placeholder in the copied `ModInfo.xml`. The assembly, packaged metadata, archive name and Git tag all use that version.

The local release command requires Python 3.10+, [Pandoc 3.8.3+](https://pandoc.org/installing.html), the build prerequisites above, Git and the [GitHub CLI](https://cli.github.com/). Authenticate once with `gh auth login`. Copy `scripts/release.example.json` to `scripts/release.json` and set each game directory:

```json
{
  "games": [
    { "api": "Legacy14", "directory": "/path/to/vanilla-1.4" },
    { "api": "Legacy26", "directory": "/path/to/vanilla-2.6" },
    { "api": "Legacy26", "directory": "/path/to/undead-legacy" },
    { "api": "Modern", "directory": "/path/to/vanilla-3.5" }
  ]
}
```

`release.json` is ignored by Git so machine-specific paths stay local. Paths may be absolute, start with `~`, or be relative to the config file. The list must contain at least one installation. Use the matching API from the compatibility table; vanilla 2.6 and Undead Legacy both use `Legacy26`. The first installation supplies production build references; every listed installation runs managed checks against that same DLL. Each installation uses the Harmony path resolved by `Directory.Build.props`.

Commit the release changes, then run:

```sh
python3 scripts/release.py
```

This builds the production DLL, builds and runs the managed checks, packages and verifies the archive, creates an annotated `v<version>` tag on the current commit, pushes that tag to `origin`, and publishes a GitHub release with the ZIP and generated release notes. Publishing requires a clean working tree, including untracked files. Existing tags must point to the current commit; existing releases are not overwritten. A tag left behind by a failed upload can be reused by rerunning the command on the same commit.

Use `--config /path/to/release.json` to select another config file, or repeat `--game API DIRECTORY` to replace the config's game list for one run. These options are mutually exclusive.

Add `--prepare-only` to build, run checks and create the ZIP without requiring a clean working tree or contacting GitHub. It creates no tags or releases. Managed checks do not replace the in-game validation below.

Both release modes regenerate `desc.nexus.txt` (Nexus Mods BBCode) and `desc.7dtd.txt` (7daystodiemods.com Markdown) beside this README from `README_PLAYER.md`. Paste each file into the site's source editor. Tables become lists on Nexus; local documentation and image links point to the GitHub origin's default branch. These generated descriptions are ignored by Git and excluded from the mod ZIP. Preparation reads the local Git origin but does not contact either mod site.

Release command tests run with `python3 -m unittest discover -s tests -p 'test_*.py'`.

## Manual validation

Look for `[SlotGuard] Enabled` in the game log. In a disposable world:

1. Lock an empty backpack slot. Collect, harvest, craft and quick-transfer items; the slot must stay empty. Manually place an item there and confirm compatible items can top up its stack.
2. Fill all unlocked backpack slots. Check normal hotbar fallback, then rejection when both inventories have no usable space. Confirm item counts on both sides of a partial transfer.
3. Repeat quick transfers into locked container and vehicle slots. Verify top-ups and drag-and-drop still work, then close and reopen storage.
4. Select each scope, restart and confirm only the chosen inventory categories are protected.
5. Test crafting by-products, final consumable use, quest reward capacity and recovery of a dropped inventory.
6. Test a listen-server host, modded and unmodded clients, reconnects, shared storage and a dedicated server. Confirm counts agree on both clients and the server, remote backpacks retain their owner's behaviour, and the dedicated server logs that patches were skipped.

## License

Licensed under [GNU GPL v3.0 only](LICENSE) (`GPL-3.0-only`). Game and third-party assemblies/assets are not bundled.
