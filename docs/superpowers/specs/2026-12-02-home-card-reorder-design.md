# Home card reordering

## Intent

The user wants to arrange the fan cards and the curve cards on Home in their own order by dragging them, and to find that order again the next time Fantec opens. Today fans appear in detection order (`Fan.Order`, which nothing in the UI can change) and curves in creation order (the order of `Document.Curves`).

## Goals

- Drag a card to a new place inside its own section: the main fans, the Hidden fans group, or the curves.
- The order is saved in the document, survives restarts and profile slots, and one drag is one undo step (Ctrl+Z puts it back).
- The fan order applies wherever fans are listed by `Order`: Home, Sensors, calibration, pairing and the CLI.

## Non-goals

- Dragging a fan into or out of Hidden fans. Hiding stays where it is today.
- Reordering with the keyboard, and a CLI or MCP command for reordering.

## Anti-goals

- A drag must not take clicks from the toggle, the drop-downs, the buttons, the slider or the More menu on a card. A plain click on a curve card still opens its editor.
- No jumping cards and no shadows: the lifted card stays flat, in line with the rest of the UI.

## Approaches

- **A. Own drag on the existing card grid (chosen).** Keeps `CardGrid`: adaptive columns and cards of different heights (a fan card grows when its details unfold). About 200 lines of drag and animation code in the app.
- **B. WinUI GridView with built-in reordering (rejected).** Its wrapping layout needs equal cell sizes, it brings selection, hover and focus visuals that would all have to be removed, and it has its own scroll area inside the Home ScrollView, which would fight the new wheel scrolling.

## Design

**Service and contract.** Two new IPC methods, `reorderFans(ids)` and `reorderCurves(ids)`, with `ReorderFansAsync` and `ReorderCurvesAsync` on `IFantecClient`. Each is one `store.Edit`, so one undo step. `ids` is the new sequence of one section. The service puts those items into the places they held before, in the new sequence, and leaves everything else where it was; for fans it then renumbers `Order` 0, 1, 2 … across all fans. Unknown ids are ignored and items missing from `ids` keep their place.

**Drag.** Pressing on a part of a card that no control takes, then moving more than a few pixels, lifts the card: it follows the pointer above the others and is slightly transparent. While it moves, the other cards of that section slide to where they would end up with the card dropped at the slot nearest the pointer. Release sends the reorder; Escape or a lost pointer capture puts the card back. Near the top or bottom edge of Home the page scrolls on its own. The slide follows the Animations setting and its speed, and is instant with Animations off.

**Left to the builder.** Thresholds, edge-scroll speed, the exact transparency of the lifted card, and how the grid code is split between `CardGrid` and `HomeView`.
