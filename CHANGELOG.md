# Changelog

## v1.0.0

- First public release of ReMass.
- Floating mass editor in the build scene: select a part, type a mass, press Enter.
- Auto-reads the selected part's current mass on selection (no Read button).
- Applies only on Enter, never on focus loss, so selecting a different part never
  overwrites it by accident.
- Collapsible header card (`–` / `+` button, or `F9`); the window never disappears.
- Draggable header; click-through to the game is blocked with an
  `SFS.Input.I_Touchable` shim (works on Apple Silicon, where Harmony patching fails).
- Overrides are persisted through PartId as owner `AbsoluteMassMod`, key `mass`,
  type `double`, and restored when the craft is reopened.

Requires PartId: https://github.com/ukiyoe01/PartId

Storage owner key: `AbsoluteMassMod` (kept fixed for backward compatibility with
previously saved mass overrides).
