# ReMass

A Spaceflight Simulator DLL mod that adds a small floating window for retuning the
selected part's mass in the build scene.

Select a part, type the mass you want, press Enter. The override is saved per part
and restored the next time you open the craft.

## Requirements

ReMass stores its per-part mass overrides through **PartId**, a shared base mod that
provides stable part ids and typed per-part records.

- PartId: https://github.com/ukiyoe01/PartId

Install PartId first. ReMass finds and talks to it at runtime by reflection, so the
two DLLs stay independent — you do not compile them together.

## Install

```text
Mods/
  PartId/
    PartId.dll
  ReMass/
    ReMass.dll
```

Both mods live in their own folder under `Mods/`. Download `ReMass.dll` from the
release, drop it in `Mods/ReMass/`, and make sure `PartId.dll` is present in
`Mods/PartId/`.

## Usage

In the build scene, a small card appears in the top-right corner.

- **Select a part.** Its name and current mass are read automatically — there is no
  Read button.
- **Type a mass** in the input box. Any finite number is accepted, including `0` and
  negative values.
- **Press Enter** to apply. Applying only happens on Enter, never on focus loss, so
  clicking a different part never rewrites it by accident.
- **Collapse / expand** with the `–` / `+` button in the header, or press `F9` (when
  your OS doesn't intercept it). Collapsing only shrinks the card to its header — the
  window never disappears.
- **Drag** the header to move the card.

The hint line under the input stays empty in normal use; it only shows an amber
message when the input can't be applied (e.g. non-numeric text).

## How the mass is stored

ReMass writes the override as a PartId record:

- `owner`: `AbsoluteMassMod`
- `key`: `mass`
- `type`: `double`

The `owner` is deliberately `AbsoluteMassMod` (this mod's former name). It is the
storage key for every mass override ever saved, so it stays fixed even though the mod
is now called ReMass — renaming it would orphan existing saved masses.

Records live in PartId's own file, `Mods/PartId/pid-records.tsv`. ReMass and PartId
never modify your blueprint or save files.

## Platform note

Input blocking is done with a small `SFS.Input.I_Touchable` shim rather than Harmony
patches, because Harmony patching fails on Apple Silicon (every patch logs an
"IL Compile Error"). The shim approach works the same on all platforms.

## Build

```bash
./build.sh
```

Requires the Spaceflight Simulator managed assemblies. Edit the `MANAGED` path in
`build.sh` if your install is elsewhere. The build does not need `PartId.dll` —
ReMass references PartId only by reflection.

## License

MIT. See [LICENSE](LICENSE).
