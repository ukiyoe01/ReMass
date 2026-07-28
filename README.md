# ReMass v1.1.4

A Spaceflight Simulator(SFS) DLL mod that adds a small floating window for retuning the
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

In the build scene, a native SFS-style window appears in the top-right corner.

- **Select a part.** Its name and current mass are read automatically — there is no
  Read button.
- **Type a mass** in the input box. Any finite number is accepted, including `0` and
  negative values.
- **Press Enter** to apply. Applying only happens on Enter, never on focus loss, so
  clicking a different part never rewrites it by accident.
- **Collapse / expand** with the `–` / `+` button in the header.
- **Drag** the header to move the card.

The hint line under the input stays empty in normal use; it only shows an amber
message when the input can't be applied (e.g. non-numeric text).

## How the mass is stored

ReMass writes the override as a PartId record:

- `owner`: `ReMass`
- `key`: `mass`
- `type`: `double`

Records live in PartId's own file, `Mods/PartId/pid-records.tsv`. ReMass and PartId
never modify your blueprint or save files.

ReMass restores a recorded value once when SFS creates or rebuilds a runtime part.
It does not call `BuildState.UpdatePersistent` or serialize the launch blueprint.
Only parts placed in the build grids or owned by a spawned rocket are considered;
part-pack catalog and thumbnail prefabs are excluded.

## Interface

ReMass uses SFS's built-in `SFS.UI.ModGUI` window, label and text-input prefabs. The
game stores this styling in Unity prefabs rather than CSS or USS files.

## Build

```bash
./build.sh
```

Requires the Spaceflight Simulator managed assemblies. Edit the `MANAGED` path in
`build.sh` if your install is elsewhere. The build does not need `PartId.dll` —
ReMass references PartId only by reflection.

## License

MIT
See [LICENSE](LICENSE).
