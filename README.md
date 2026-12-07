# SlotGuard

Keep empty locked slots free during automatic item placement in **7 Days to Die**, including **Undead Legacy**. Existing stacks can still receive top-ups, manual placement stays available, and the normal hotbar fallback is preserved.

See the [player guide](README_PLAYER.md) for installation and settings.

## Compatibility

One DLL and one archive support the following versions. The same binary passed managed checks against these installations:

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

Small transpilers guard native empty-slot and stacking predicates, preserving item restrictions, return values, change notifications and overflow paths. The legacy backpack insertion helper retains native stack compatibility checks and reference/count semantics. Capacity checks also exclude reserved empty slots from crafting/consumption checks, quest reward snapshots and inventory-layout restoration. A slot with zero items is treated as empty even if another mod leaves its previous item type behind.

`InventoryAdapter` detects the installed API shape at startup. It binds lock arrays, packed locks, storage grids, moved fields and field/property changes to cached typed delegates. Game enum values are resolved by name; they are never baked into the DLL. Stacking guards preserve the discovered native signature, including `ref` and `out` parameters. Error logging also binds the runtime's overload once. Version-specific game types appear only in startup discovery, so the assembly can load on versions without those types. Capacity and inventory-layout guards identify the source inventory from the native instructions, so shared empty stack references cannot cause backpack locks to suppress hotbar space. Quest snapshot guards identify the backpack by its owner rather than call order.

Ownership and lock readers bind once to typed delegates. Gameplay guards perform no reflection, dictionary lookup, boxing, file access, polling or temporary collection allocation. Quest simulations may allocate a smaller snapshot when reserved empty slots exist; consumption simulations normalise stale empty entries without changing live stacks.

Backpack protection applies only to local player entities. Dedicated servers skip initialisation. Container and vehicle transfers retain the game's own authority and synchronisation; SlotGuard adds no network messages, persistent state or save format changes. Each client chooses its own scope. Unmodded clients and independent mods can still fill shared containers according to their own behaviour.

The mod does not patch direct slot setters or network update handlers. Mods that bypass automatic placement, or replace the same inventory methods, may need compatibility work. The test harness validates the supplied method shapes; unsupported changes are rejected rather than guessed.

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

Packaging stages four files under `artifacts/package/SlotGuard/`: `SlotGuard.dll`, `ModInfo.xml`, `Settings.xml` and `README_PLAYER.md` renamed to `README.md`. It writes `dist/SlotGuard-<version>.zip`, taking the version from `SlotGuard.csproj`. Staging is rebuilt on each packaging run. Game assemblies, Harmony, development documentation and test files are excluded.

## Manual validation

Look for `[SlotGuard] Enabled` in the game log. In a disposable world:

1. Lock an empty backpack slot. Collect, harvest, craft and quick-transfer items; the slot must stay empty. Manually place an item there and confirm compatible items can top up its stack.
2. Fill all unlocked backpack slots. Check normal hotbar fallback, then rejection when both inventories have no usable space. Confirm item counts on both sides of a partial transfer.
3. Repeat quick transfers into locked container and vehicle slots. Verify top-ups and drag-and-drop still work, then close and reopen storage.
4. Select each scope, restart and confirm only the chosen inventory categories are protected.
5. Test crafting by-products, final consumable use, quest reward capacity and recovery of a dropped inventory.
6. Test a listen-server host, modded and unmodded clients, reconnects, shared storage and a dedicated server. Confirm counts agree on both clients and the server, remote backpacks retain their owner's behaviour, and the dedicated server logs that patches were skipped.
