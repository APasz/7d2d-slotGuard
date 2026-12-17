# SlotGuard

Reserve empty locked slots in **7 Days to Die**, including **Undead Legacy**.

## Compatibility

Supports v1.4+ (prior versions may work but are untested), and Undead Legacy.

## Behaviour

- Automatically collected or transferred items skip empty locked slots.
- Existing stacks in locked slots can still receive compatible top-ups.
- Manual drag-and-drop into locked slots stays available.
- Items use the normal hotbar fallback when the backpack has no usable space.

Use the game's existing slot-lock controls. SlotGuard adds no new controls.

## Settings

Edit `Settings.xml` beside `SlotGuard.dll`, then restart the game:

```xml
<SlotGuard scope="Both" />
```

| Value | Protects empty locked slots in |
| --- | --- |
| `Both` | Backpack, containers and vehicles; the default |
| `BackpackOnly` | Backpack |
| `ContainersAndVehiclesOnly` | Containers and vehicles |

Values are case-sensitive. Missing settings use the default; invalid settings stop the mod from initialising.

## Install or update

SlotGuard detects the game version automatically.

1. Exit the game.
2. Extract the archive's `SlotGuard` folder into your game's `Mods` folder. The DLL, `ModInfo.xml`, `Settings.xml` and this guide belong directly inside `Mods/SlotGuard/`.
3. Keep the game's Harmony support installed. Undead Legacy supplies its own runtime.
4. Launch with **Easy Anti-Cheat (EAC) disabled**.

Back up your `Settings.xml` before updating if you changed it. To uninstall, exit the game and remove `Mods/SlotGuard/`.

Each player wanting the behaviour installs SlotGuard locally and chooses their own scope. It is not required on a dedicated server. Shared storage still uses the game's normal synchronisation; other clients or mods may place items differently. Mods that bypass normal automatic placement may require a compatibility patch.

## License

Licensed under [GNU GPL v3.0 only](LICENSE) (`GPL-3.0-only`). Game and third-party assemblies/assets are not bundled.

## Links

- [GitHub](https://github.com/APasz/7d2d-slotGuard)
- [Nexus Mods](https://www.nexusmods.com/7daystodie/mods/14547)
- [7daystodiemods.com](https://7daystodiemods.com/mods/slotguard)

## Support

Support development on [Ko-fi](https://ko-fi.com/apasz).
