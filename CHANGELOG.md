# Changelog

## v1.1.2

- Widened the collapsed card so the `ReMass` title stays clear of the expand button.
- Increased the expand/collapse symbol size to match the other editor cards.

## v1.1.1

- Reworked the mass editor into a compact form: part name on the first line and
  `Mass [input] t` on the second.
- Removed the duplicated current-mass value from the part-name line.
- Reduced excess window height and narrowed the input field to restore visual balance.

## v1.1.0

- Replaced the custom Canvas skin with SFS's built-in ModGUI window, label and input
  prefabs, including the game's native font and interaction styling.
- Increased the window spacing and retained the animated compact collapse behavior.
- The native UI is retried automatically if SFS's prefab loader is not ready when the
  mod first loads.

## v1.0.2

- The window now animates open/closed with a quick slide instead of snapping.
- Collapsed, it shrinks to a compact pill (title + button) instead of a full-width
  bar, so it takes up less space when tucked away.
- Reworded the missing-PartId notice ("save data" instead of "save mass").

## v1.0.1

- The window now shows a clear "PartId required" notice (and hides the mass controls)
  when PartId is not installed, instead of silently doing nothing. ReMass stores every
  mass through PartId, so it can't work without it.
- The "PartId not found" log is now printed once instead of every few seconds.
- Removed dead internal code left over from an earlier file-based design (an unused
  empty `mass-records.tsv` was being created; a build-grid index lookup path was never
  called). No behavior change for the mass editor itself.

## v1.0.0

- First public release of ReMass.
- Floating mass editor in the build scene: select a part, type a mass, press Enter.
- Auto-reads the selected part's current mass on selection (no Read button).
- Applies only on Enter, never on focus loss, so selecting a different part never
  overwrites it by accident.
- Collapsible header card (`–` / `+` button, or `F9`); the window never disappears.
- Draggable header; click-through to the game is blocked with an
  `SFS.Input.I_Touchable` shim (works on Apple Silicon, where Harmony patching fails).
- Overrides are persisted through PartId as owner `ReMass`, key `mass`, type
  `double`, and restored when the craft is reopened.

Requires PartId: https://github.com/ukiyoe01/PartId
