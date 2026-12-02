# Fantec GUI redesign

Owner decisions from a mockup session on 2026-12-01/02. Reference mockup: [2026-12-02-gui-redesign-mockup.html](2026-12-02-gui-redesign-mockup.html)
(open it in a browser; its default preset "灰→紫灰标题栏 + 天蓝" is the approved palette, and the palette panel above the
window is a mockup tool, not part of the app). Where the mockup and this document differ (the mockup shows six fields in
the expanded fan card), this document wins.

Calls made by the designer, not by the owner, are marked "Builder's call" or listed under "Left to the builder"; the
owner may overturn any of them.

## Intent

The owner found the current window "odd" and, after several rounds, named the cause: at a glance it is not clear what to
look at. What they want to see first when they open Fantec is **the state of every fan**. They like the look of Fan
Control (layout, overall feel) but not its colours and not its way of operating, and they do not want the stock
Windows 11 look.

Success: opening the window, the eye lands on one card per fan with a big duty figure, the speed, an output bar and a
one-word state; a fan in trouble stands out without searching.

## Goals

- Home page rebuilt as Fan Control style sections of cards: fans, then curves.
- Window chrome in Fan Control's arrangement: coloured title bar, narrow icon rail, round "+" button.
- One fixed light palette (below) across the whole app, applied to the existing WinUI controls.
- Fan parameters editable inside the fan card (expand), curves edited in a dialog.

## Non-goals

- No dark theme and no accent colour choice. The app is light only.
- No change of UI framework, no change to the service, CLI, MCP or `Fantec.Contracts`.
- Sensors panel, Pairing and Calibration panels, Settings page: no layout change, only the new palette and control look.
- No masonry layout, no animations beyond what WinUI controls already do.

## Anti-goals (a failure even if it works)

- Looking like stock Windows 11 again (system blue accent, Fluent defaults left untouched).
- Some values greyed or smaller than others in the same group. Text in a card or row is one size and weight; only the
  card's duty figure is large.
- The old teal `#0B7A75` anywhere, or a blue that reads as purple (`#2563EB` was rejected for that).
- Bluish greys. Greys must be neutral, otherwise they blur with the blue.
- Outline-only buttons on the title bar (unreadable on the gradient).

## Constraints

- WinUI 3, .NET 10, Native AOT (`PublishAot`), x64. Keep code plain and lenient, no defensive machinery.
- Font stays Segoe UI Variable (the WinUI default).
- Minimum window size stays 1180 × 680 DIP, default 1320 × 860.
- UI language English.
- Backend is owned by Codex (see `2026-11-29-fantec-design.md`); this work is App only.
- Fan Control is a layout reference only: no assets, icons, names or colours copied from it.

## Approaches

| Approach | Trade-off | Result |
|---|---|---|
| Restyle the existing WinUI 3 app: own resource dictionary for control colours and shapes, card layout on the home page, gradient on the existing custom title bar | keeps AOT, the code and every flow; control templates need some overriding | **chosen** |
| WPF with a Material control library (what Fan Control uses) | closest to Fan Control's controls, but a full UI rewrite and no AOT; the owner wants its layout, not its controls | rejected |
| WebView2 hosting the HTML mockup | pixel-identical to the mockup, but a new UI architecture with a bigger package and slower start | rejected |

Visual direction was settled through mockups in this order: table with unified fonts (A), Material look (B), A with
B's controls (C); then status-first table vs cards (cards won); then Fan Control layout with a palette tool.
Details kept from A: Segoe UI, 8 px corners, 1 px borders, boxed dropdowns. Kept from B: the thin output track.

## Palette (light only)

| Token | Colour | Use |
|---|---|---|
| Accent | `#0EA5E9` | toggles on, output fill, slider thumb, selected rail item marker, "+" button, links such as Edit, hover highlight |
| Title bar | `#A8B0BD` solid from the left edge to the right edge of Calibrate, a gradient to `#DBBEF4` across the empty space up to the left edge of the refresh button, `#DBBEF4` solid from there to the right edge. The two stop offsets are recomputed when the title bar resizes (offset = x / title bar width) | title bar background |
| Title bar text | `#141414` | title, status text, icon buttons, caption buttons |
| Title bar buttons | background `#FFFFFF`, text `#4B3E56`, semibold, shadow `0 1 2 #2E000000`, no border | Profile, Pair, Calibrate (all three the same) |
| Page background | `#F2F5F9` | content area |
| Rail | `#E4EAF1`, 1 px right border in Line | navigation rail |
| Card / field | `#FFFFFF` | cards, dropdowns, number boxes, dialogs |
| Text | `#13202E` | all body text |
| Secondary text | `#6E7074` (neutral) | labels, section counts, off states, "Motherboard" state |
| Line | `#DFE1E4` | borders, separators, empty part of the output track |
| Alert | `#C2410C` | stalled / failed / critical card border and state text |

Accent on white needs dark-enough text only where text sits on it; the toggle knob and the "+" glyph are white.

## Window layout

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ [fan] Fantec  Simulation  [Profile 1 ▾] [Pair] [Calibrate]              ⟳  _ □ ✕│  gradient title bar, 52 DIP
├──────┬───────────────────────────────────────────────────────────────────────┤
│ Home │ (InfoBars as today)                                                   │
│Sensors│ Fans  9                                                              │
│Settings│ [card][card][card][card]                                            │
│      │ [card][card]...                                                       │
│      │ ▸ Hidden (2)                                                          │
│      │ Curves  5                                                             │
│      │ [card][card][card][card]                                       ( + ) │
└──────┴───────────────────────────────────────────────────────────────────────┘
```

### Title bar

Replaces today's left brand block and the top row of the content column. It stays the drag region set with
`SetTitleBar` and keeps room for the caption buttons (`PreferredHeightOption = Tall`). Minimise, maximise and close
stay where they are today: the system caption buttons at the far right of the title bar, after the refresh button,
drawn on the gradient. Their foreground (Title bar text) and hover colours are set through `AppWindow.TitleBar`; close
keeps the system red hover.

Left: the existing fan logo (re-coloured to Title bar text or Accent), "Fantec", then the existing status text
(Simulation, Calibrating n %, Pairing n %), and right after it the Profile dropdown, Pair and Calibrate (Pair and
Calibrate only on Home, as today). Right: a refresh icon button that does what F5 does, then the caption buttons. No
"⋮" menu.

**Profile dropdown** takes over the sidebar slot list. Button text: the active slot's name, or "No profile" when none is
active. The flyout lists "Last unsaved" (when present) and every slot with its status line as today; clicking a slot
with data loads it. Each slot item offers Save here, Rename and Clear, as the current save icon and "…" menu do.
"Add slot" sits at the bottom while fewer than 10 slots exist. Ctrl+S, Ctrl+1…9 and every slot command keep their
current behaviour.

### Rail

84 DIP wide, icon above label: Home, Sensors, Settings. Sensors keeps opening the sensor side panel; Settings shows the
settings page. The current item gets a 14 % Accent wash and a 3 DIP Accent bar on its left edge.

### Home page

Sections with a 15 DIP semibold heading and a count in Secondary text. The page scrolls as a whole; the old fixed
curve area at the bottom goes away.

**No temperature section.** The owner removed it: the pinned sensor tiles and the "All sensors" button leave the home
page; sensors are reached through the rail. With nothing left to pin for, the Pin / Pinned action in the sensor panel
goes too (Builder's call). The `PinnedSensors` setting stays in the document untouched; a new curve still takes the
first pinned sensor as its source when one exists, otherwise the first temperature sensor, as today.

**Fans.** A wrapping grid of cards, minimum card width about 214 DIP, 12 DIP gaps, cards keep their natural height (an
expanded card leaves a gap beside it; accepted). Card contents top to bottom:

1. Gauge icon, fan name (semibold), "⋮" menu.
2. Enabled toggle and the curve dropdown (No curve, Manual, curves), same choices and behaviour as the current row.
3. Duty in 24 DIP semibold, speed ("1085 RPM") right aligned, expand chevron.
4. Output track: 4 DIP, Line background, Accent fill to the duty. In Manual the track becomes a slider with a 14 DIP
   round Accent thumb at the duty; dragging and keyboard commit exactly as the current manual slider does. A fan under
   firmware control shows the fill in Secondary text colour.
5. State: an 8 DIP dot and one word. Following (Accent dot), Manual (hollow Accent dot), Motherboard for Firmware
   (grey dot), Override, Boost, Calibrating (Accent dot), and Stalled, Sensor missing, Critical, Control failed in Alert
   colour with the card border also in Alert at 1.5 DIP (normal cards keep 1 DIP). The existing long status sentence becomes the tooltip.

Expanded (chevron), below a separator, a two-column grid of number boxes that commit on change like the curve
parameters do today (each change is an undoable edit): Step up %/s, Step down %/s, Start %, Stop %, Offset %,
Minimum %, Maximum %, and a "Proportional offset" toggle. Which cards are expanded is UI state only, not saved.

"⋮" menu: Rename, Hide / Show, Identify (full speed for 5 s, as in the dialog), More settings…. More settings opens the
existing fan dialog for name, role, speed sensor, avoid regions, calibration and the rest; that dialog keeps its
fields.

Hovering a curve card outlines the cards of the fans that follow it in Accent (replaces the selected-curve row
highlight).

Hidden fans: a "▸ Hidden (n)" toggle under the grid, expanding to the same cards. Empty-state texts stay as today.

**Curves.** A wrapping grid of cards of the same width. Contents:

1. Curve type icon, name (semibold), "⋮" menu with Edit, Duplicate, Delete.
2. Source line, drawn as a dropdown field like the mockup. For curves with a temperature source it shows the value and
   sensor name ("41 °C · CPU Package") and clicking it opens the sensor panel in pick mode for this curve, the same as
   today's "Temperature source" button. For Mix it is a real dropdown of the function (Max, Min, …) with the member
   curve names listed below the card's value. Flat shows "Fixed speed" and Sync "Follows <fan>" as plain text.
3. Current output in 22 DIP semibold and an "Edit" link in Accent.
4. For plotted curves a 64 DIP mini graph filling the card's bottom edge: Accent line, Accent fill at 14 %, and a dot
   at the current input.

Clicking the card anywhere outside the source field, or Edit, opens the curve dialog.

**"+" button.** 52 DIP round Accent button at the bottom right of the content area, floating above the scroll. It opens
the current new-curve menu (Graph, Linear, Mix, Trigger, Flat, Sync, Auto); the new curve is created as today and its
dialog opens straight away.

### Curve dialog

A wide dialog (about 900 DIP) holding what the right-hand editor shows today: editable name, type label, Duplicate and
Delete, the `CurveEditor` plot (or the Mix / Sync controls), and the parameter column built by `BuildParameters`.
Edits commit live exactly as today, so the dialog has only a Close button; undo works as before. The plot keeps
receiving the live input while the dialog is open. Delete closes the dialog; Duplicate switches the dialog to the copy,
as the editor does today.

It is a `ContentDialog` through the existing `Dialogs` helper. The sensor panel cannot open above it, so the
"Temperature source" button in the dialog closes the dialog and opens the sensor panel in pick mode for that curve; the
dialog does not reopen afterwards (the card shows the new source). Builder's call, chosen to keep one dialog mechanism.

## Controls and type

- Text: Segoe UI Variable 13 DIP everywhere; card duty 24, curve output 22, section headings 15, title 16 semibold.
  Labels inside cards and dialogs use Secondary text; values never do.
- Toggle: WinUI ToggleSwitch with the on fill in Accent. Off state: 2 DIP outline and knob in `#4A4D52` (the 1 DIP
  grey outline was too faint).
- Dropdown: white field, 1 px Line border on all four sides (no darker bottom edge), 4 DIP corners.
- Number boxes: same field look as the dropdown.
- Buttons in the content: white with a Line border; the primary action in a dialog uses Accent.
- Cards: white, 1 px Line border, 8 DIP corners, no shadow.
- Dialogs, flyouts, InfoBars, the sensor panel and the Settings page pick up the palette through the shared resources.

## Settings page

Remove the Theme and Accent colour rows, since the app is light only with a fixed palette. The settings fields stay in
the document untouched; the App ignores them.

## Left to the builder

- How the palette is applied: theme resource overrides for the WinUI brushes plus the app's own `F*` brushes, and
  `RequestedTheme = Light` on the window and dialogs. `Theming.cs` loses the accent recolouring.
- Control template overrides needed for the thin output track and the slider thumb, and whether the manual slider and
  the track are one control or two.
- Card grid implementation (`ItemsRepeater` with a wrap or uniform grid layout, or similar) and the view-model split
  between the fan row and the card.
- Exact spacing, icon glyphs (Segoe Fluent Icons) and hover states, following the mockup.
- Updating `docs/images/home.png` and the README screenshot after the change.
