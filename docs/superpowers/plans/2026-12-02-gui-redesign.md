# GUI Redesign Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Restyle Fantec.App into the approved Fan Control style layout: gradient title bar, icon rail, fan and curve cards, curve dialog, one light palette.

**Architecture:** Same WinUI 3 app, same `Session` and view models. The palette moves into one light theme dictionary that also overrides the WinUI brushes and sizing resources the stock controls read, so no control templates are rewritten. The home page becomes a scroll of two card grids laid out by a small wrapping panel; the curve editor moves from the home page into a `ContentDialog`.

**Tech Stack:** .NET 10, WinUI 3 (Windows App SDK 2.7), C# with x:Bind, Native AOT, Segoe Fluent Icons.

**Spec:** `docs/superpowers/specs/2026-12-02-gui-redesign-design.md` (mockup: `docs/superpowers/specs/2026-12-02-gui-redesign-mockup.html`, default preset). Read both before any task.

## Global Constraints

- Light only: `RequestedTheme = Light` on the window root and on every dialog. No dark dictionary, no accent setting.
- Palette, exact values: Accent `#0EA5E9`; title bar `#A8B0BD` → `#DBBEF4`; title bar text `#141414`; title bar buttons white with text `#4B3E56`, semibold, no border; page `#F2F5F9`; rail `#E4EAF1`; card and field `#FFFFFF`; text `#13202E`; secondary text `#6E7074`; line `#DFE1E4`; alert `#C2410C`; toggle off outline and knob `#4A4D52`, 2 DIP.
- Text: Segoe UI Variable 13 DIP; card duty 24 semibold; curve output 22 semibold; section headings 15 semibold; title 16 semibold. Values are never in secondary text.
- Cards: white, 1 DIP line border, 8 DIP corners, no shadow; alert cards 1.5 DIP alert border.
- No changes outside `src/Fantec.App` and docs. `Fantec.Contracts` is untouched; `Theme`, `AccentColor` and `PinnedSensors` stay in the document unused or as today.
- Keep code plain: no converters framework, no new packages, no defensive machinery (`no-over-design`). `TreatWarningsAsErrors` is on; AOT must stay clean.
- Commits: no Claude or Codex author or co-author trailers.

## Verification used by every task

There is no App test project and this work is visual, so each task ends with a build and a look at the running window instead of unit tests.

- Build: `dotnet build src/Fantec.App/Fantec.App.csproj -c Debug` → `Build succeeded.` with `0 Warning(s)`.
- Run (two terminals, or the first one in the background):
  - `dotnet run --project src/Fantec.Service -- --simulate --demo --data-dir "$env:TEMP\fantec-ui" --pipe fantec-ui`
  - `src\Fantec.App\bin\Debug\net10.0-windows10.0.26100.0\win-x64\Fantec.App.exe --pipe fantec-ui`
- Look: take a screenshot of the window and compare it with the mockup and the task's checklist. Close the app and stop the service afterwards.

## Review Focus

1. Clicking the Profile, Pair, Calibrate and refresh buttons inside the dragable title bar: they must click, not drag the window, at any width and after switching Home ↔ Settings (Pair and Calibrate hide on Settings).
2. Editing a number in an expanded fan card while the service pushes snapshots every second: the box must keep focus and the typed value; a reload must not reset it mid-edit.
3. Undo (Ctrl+Z) while the curve dialog is open, and deleting a curve that fans use: the dialog shows the restored curve or closes; no stale editor writes the deleted curve back.
4. Narrow window (1180 DIP minimum) with 9 fans and one card expanded: cards wrap to fewer columns, nothing is clipped, the "+" button never covers the last card's controls (bottom padding).
5. A fan with no speed sensor, a firmware-controlled fan and a stalled fan: "–" speed, "Motherboard" in grey, "Stalled" in alert colour with the 1.5 DIP border.

Each line is checked in the owning task's look step below.

---

### Task 1: Light palette and control look

**Files:**
- Modify: `src/Fantec.App/App.xaml` (theme dictionaries, styles)
- Modify: `src/Fantec.App/Services/Theming.cs`
- Modify: `src/Fantec.App/Views/SettingsView.cs:57-60` (remove Theme and Accent colour rows)
- Modify: `src/Fantec.App/Views/FanDialog.cs` (`Dialogs.Create`: `RequestedTheme = ElementTheme.Light`)
- Modify: `src/Fantec.App/MainWindow.xaml.cs` (drop the `ActualThemeChanged` caption handler)

**Interfaces:**
- Produces resource keys used by later tasks (all in the `Light` theme dictionary): `FBackground #F2F5F9`, `FSide #E4EAF1`, `FCard #FFFFFF`, `FField #FFFFFF`, `FLine #DFE1E4`, `FInk #13202E`, `FSub #6E7074`, `FHot #C2410C`, `FAccent #0EA5E9`, `FWash #240EA5E9`, `FBarStart #A8B0BD`, `FBarEnd #DBBEF4`, `FBarInk #141414`, `FBarButtonInk #4B3E56`, `FOff #4A4D52`.
- Produces styles: `CardStyle` (8 corners, 1 line border), `SectionText` (15 semibold), `TitleBarButton` (Button: white, `FBarButtonInk`, semibold, height 30, padding 12,0, corner 4, no border), `RailButton` (Button: stretches to the rail width, height 64, subtle, vertical content).
- Produces `Theming.Apply(FrameworkElement root, AppWindow window)` (settings parameter removed) and `Theming.Brush(FrameworkElement, string)` unchanged.

- [ ] **Step 1: Replace the two theme dictionaries in `App.xaml` with one `Light` dictionary** holding the keys above, plus these WinUI overrides so stock controls follow the palette:
  - Accent fill: `AccentFillColorDefaultBrush`, `…SecondaryBrush`, `…TertiaryBrush` → `#0EA5E9` (secondary at E6, tertiary at CC alpha); `TextOnAccentFillColorPrimaryBrush` → white.
  - Toggle off: `ToggleSwitchStrokeOff`, `ToggleSwitchStrokeOffPointerOver`, `ToggleSwitchKnobFillOff`, `ToggleSwitchKnobFillOffPointerOver` → `#4A4D52`; `x:Double ToggleSwitchOuterBorderStrokeThickness` → 2.
  - Flat field borders (no darker bottom edge): `ControlElevationBorderBrush`, `TextControlElevationBorderBrush`, `ComboBoxBorderBrush`, `TextControlBorderBrush` → solid `#DFE1E4`; field backgrounds (`ControlFillColorDefaultBrush`, `TextControlBackground`, `ComboBoxBackground`) → white.
  - Thin bars: `x:Double ProgressBarTrackHeight` 4, `ProgressBarMinHeight` 4; slider `SliderTrackThemeHeight` 4, `SliderHorizontalThumbWidth`/`Height` 14, `SliderThumbCornerRadius` 7, `SliderTrackFill` `#DFE1E4`, `SliderTrackValueFill` and `SliderThumbBackground` `#0EA5E9`.
  Set `RequestedTheme="Light"` on the `Application`. Update `CardStyle`, add `SectionText`, `TitleBarButton`, `RailButton`.

- [ ] **Step 2: Simplify `Theming`**: `Apply` sets `root.RequestedTheme = ElementTheme.Light` and calls `ApplyCaption(window)`; `ApplyCaption` sets caption buttons to background transparent, foreground `#141414`, hover background `#1A000000`, pressed `#33000000` (close keeps the system red). Delete `SetColors`, `Recolor`, `Lighten`, `TryParse` and `_accent`. Update the call in `MainWindow.OnDocument`.

- [ ] **Step 3: Remove the Theme and Accent colour rows** from the Appearance section in `SettingsView.Build`; keep Temperature unit. Force `RequestedTheme = ElementTheme.Light` in `Dialogs.Create`.

- [ ] **Step 4: Build** — `dotnet build src/Fantec.App/Fantec.App.csproj -c Debug` → `Build succeeded.`, `0 Warning(s)`.

- [ ] **Step 5: Look** (run as in "Verification"): toggles on are sky blue, off toggles have a dark 2 DIP outline, dropdowns and number boxes have an even grey border on all four sides, Settings has no Theme or Accent colour row, dialogs (fan gear) are light.

- [ ] **Step 6: Commit** — `git commit -am "Use one light palette and flat control borders"`

---

### Task 2: Title bar, rail and profile dropdown

**Files:**
- Modify: `src/Fantec.App/MainWindow.xaml` (whole layout)
- Modify: `src/Fantec.App/MainWindow.xaml.cs`

**Interfaces:**
- Consumes: Task 1 keys and styles.
- Produces: unchanged public surface (`MainWindow(IFantecClient)`, `BringToFront()`); `Home.SensorsRequested` wiring stays.

Layout: root grid rows `52, *`; row 0 is the title bar across the whole width; row 1 has columns `84, *` (rail | content). `Scrim` and `PanelHost` span everything.

- [ ] **Step 1: Title bar markup.** A `Grid x:Name="TitleBar"` with a `LinearGradientBrush x:Name="TitleGradient"` (horizontal, four stops: `FBarStart` at 0, `FBarStart` at `StopA`, `FBarEnd` at `StopB`, `FBarEnd` at 1; named `StopA`, `StopB`). Children left to right: the fan logo path (fill `FBarInk`), "Fantec" (16 semibold), `StatusText` (`FBarInk`, opacity 0.7), then 18 DIP gap, `ProfileButton` (DropDownButton, `TitleBarButton` look, content `TextBlock x:Name="ProfileText"`), `HomeActions` panel with `PairButton` and `CalibrateButton` (both `TitleBarButton`), a star spacer, `RefreshButton` (subtle icon button, glyph `&#xE72C;`, foreground `FBarInk`), and right padding equal to the caption buttons (`AppWindow.TitleBar.RightInset / scale`). Remove the old brand block, `PageTitle` and the old top row.

- [ ] **Step 2: Profile flyout.** Move the existing `SlotList` `ItemsControl` (its template unchanged) and `AddSlotButton` into `ProfileButton.Flyout` as a `Flyout` with a 280 DIP wide `StackPanel`. In `OnDocument`, set `ProfileText.Text` to the active slot row's `Name` (it already carries " •" for unsaved changes) or `"No profile"`. Hide the flyout after a slot loads (`OnLoadSlot`). All slot handlers and Ctrl+S / Ctrl+1…9 stay as they are.

- [ ] **Step 3: Drag region and gradient stops.** Keep `SetTitleBar(TitleBar)`. Add `private void UpdateTitleBar()`, called from `TitleBar.SizeChanged`, `ProfileButton.SizeChanged` (its text changes) and at the end of `Select` (Pair/Calibrate visibility changes). It:
  - sets `StopA.Offset` = right edge of `CalibrateButton` (or of `ProfileButton` when `HomeActions` is collapsed) ÷ `TitleBar.ActualWidth`, and `StopB.Offset` = left edge of `RefreshButton` ÷ width (positions via `TransformToVisual(TitleBar)`);
  - sets the passthrough regions so the buttons click instead of dragging: `InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, rects)` with the bounds of `ProfileButton`, `HomeActions` (when visible) and `RefreshButton`, converted to physical pixels with `Scale()`.

- [ ] **Step 4: Refresh button.** `RefreshButton.Click` and `OnRefreshKey` both call one `private async Task RefreshAsync()` holding the existing `RefreshSensorsAsync` call.

- [ ] **Step 5: Rail.** A `Border` (background `FSide`, right border 1 `FLine`) with `HomeButton`, `SensorsButton`, `SettingsButton` in `RailButton` style: glyph (20) above the label. Each button content is a grid with a 3 × 32 DIP `Rectangle` (fill `FAccent`) on its left edge, named `HomeMark`, `SensorsMark`, `SettingsMark`. `Select(button)` sets the selected button background to `FWash` and shows only its mark. Sensors still only opens the panel (no selection change).

- [ ] **Step 6: Build** — `Build succeeded.`, `0 Warning(s)`.

- [ ] **Step 7: Look:** title bar matches the mockup (grey under the left buttons, change only between Calibrate and refresh, light purple at the right, caption buttons dark on the gradient); Review Focus 1: click Profile, Pair, Calibrate, refresh at default width, at 1180 DIP and maximised, and after Home → Settings → Home; drag the window by the empty title bar; the profile flyout loads, saves, renames, clears and adds slots; the rail marks the current page.

- [ ] **Step 8: Commit** — `git commit -am "Move to a gradient title bar with profile menu and an icon rail"`

---

### Task 3: Fan cards and removal of the temperature tiles

**Files:**
- Create: `src/Fantec.App/Controls/CardGrid.cs`
- Create: `src/Fantec.App/Services/Look.cs`
- Modify: `src/Fantec.App/Views/HomeView.xaml`, `src/Fantec.App/Views/HomeView.xaml.cs`
- Modify: `src/Fantec.App/ViewModels/HomeModels.cs` (`FanRow`; delete `SensorTile`)
- Modify: `src/Fantec.App/Views/SensorPanel.cs` (Browse mode without Pin)

**Interfaces:**
- Produces `public sealed class CardGrid : Panel` with `double MinItemWidth` (default 214) and `double Spacing` (default 12): columns = max(1, ⌊(width + Spacing) / (MinItemWidth + Spacing)⌋), equal item width filling the row, each row as tall as its tallest item, items top aligned.
- Produces `public static class Look` (x:Bind functions, brushes from the Light dictionary): `Brush CardBorder(bool alert, bool highlighted)` (alert → `FHot`, highlighted → `FAccent`, else `FLine`), `Thickness CardBorderWidth(bool alert)` (1.5 or 1), `Brush StateDot(FanState state)`, `Brush StateText(FanState state)`, `Brush BarFill(FanState state)` (`FSub` for Firmware, else `FAccent`).
- Produces in `FanRow`: `enum FanState { Ok, Manual, Firmware, Alert }` (top level in `HomeModels.cs`), properties `FanState State`, `string StateText`, `bool Expanded` (+ `Visibility DetailsVisibility`, `string ChevronGlyph` `&#xE70D;`/`&#xE70E;`), and two-way numbers that commit an undoable `UpsertFanAsync` like `Enabled` does: `double StepUpValue`, `StepDownValue`, `StartValue`, `StopValue`, `OffsetValue`, `MinimumValue`, `MaximumValue`, `bool ProportionalOffset`. `Highlighted` stays (now drives the border). Delete `Offset`, `StepUp`, `StepDown`, `Minimum` strings and `RowOpacity`.

- [ ] **Step 1: `CardGrid`** as specified above (`MeasureOverride` / `ArrangeOverride`).

- [ ] **Step 2: `FanRow` state.** In `Update(FanReading?)` set `State` and `StateText` by status:

  | `FanStatus` | `StateText` | `State` |
  |---|---|---|
  | Following | Following | Ok |
  | Manual | Manual | Manual |
  | Firmware | Motherboard | Firmware |
  | Override | Override | Ok |
  | Boost | Boost | Ok |
  | Calibrating | Calibrating | Ok |
  | Stalled | Stalled | Alert |
  | SensorMissing | Sensor missing | Alert |
  | Critical | Critical | Alert |
  | ControlFailed | Control failed | Alert |
  | no reading | "–" | Firmware |

  `Status` (the long sentence) stays and becomes the tooltip of the state line. In `Load(Fan, …)` fill the number properties from the fan (`MinimumValue` as entered, not the pump floor) without committing (`_loading`). Number setters ignore values equal to the fan's current one, so a reload never writes back.

- [ ] **Step 3: Fan card template** (`FanCardTemplate`, `x:DataType="vm:FanRow"`) in a `Border` (`CardStyle`, `BorderBrush="{x:Bind look:Look.CardBorder(Alert, Highlighted), Mode=OneWay}"`, thickness via `CardBorderWidth`, padding 14,12), rows as in the spec: header (glyph `&#xEC4A;`, name semibold, "⋮" button), toggle + curve `ComboBox` (existing `OnCurveChosen`), duty (24 semibold) + speed right + chevron button toggling `Expanded`, `ProgressBar` (Foreground `Look.BarFill(State)`, Background `FLine`, visible when not manual) or the existing manual `Slider` with its `PointerCaptureLost`/`KeyUp` commit, state line (8 DIP `Ellipse` with `Look.StateDot`, hollow for Manual via stroke, text with `Look.StateText`, tooltip `Status`), then the details grid (separator, two columns of label + `NumberBox` with `SpinButtonPlacementMode="Compact"`): Step up %/s 0.1–100 step 1, Step down %/s 0.1–100 step 1, Start % 0–100, Stop % 0–100, Offset % −100–100 step 0.5, Minimum % 0–100, Maximum % 0–100, and a "Proportional offset" `ToggleSwitch`.

- [ ] **Step 4: "⋮" menu** (`MenuFlyout`): Rename (dialog with a `TextBox`, `MaxLength` 40, commit `fan with { Name = text }`), Hide / Show (text from `fan.Hidden`, commit `Hidden = !fan.Hidden`), Identify (`OverrideFanAsync(id, 100, 5)`), More settings… (existing `FanDialog.ShowAsync`). Handlers in `HomeView.xaml.cs`, the fan from `DataContext`.

- [ ] **Step 5: Home layout.** `HomeView` root: a `Grid` holding a `ScrollViewer` (padding 18,14,18,90 so the "+" button never covers a card) with a `StackPanel`: "Fans" `SectionText` + count, `MainFans` as `ItemsControl` with `ItemsPanel` = `CardGrid`, `NoFans` text, the existing hidden toggle, `HiddenFans` (same panel), then a placeholder for the curve section (Task 5 fills it; until then keep the current curve list and editor below in the scroll, unchanged). Delete the temperature tiles (`Tiles`, `SensorCount`, `OnAllSensors`, `SensorTile`) and the old table header and row template.

- [ ] **Step 6: Sensor panel without Pin.** In `SensorPanel`, Browse mode shows no action button and `ActAsync` does nothing for Browse; Pick and Edit modes unchanged.

- [ ] **Step 7: Build** — `Build succeeded.`, `0 Warning(s)`.

- [ ] **Step 8: Look:** cards match the mockup; Review Focus 2: expand CPU Fan, type a new Step up value and wait 5 s — value and focus stay, Ctrl+Z restores the old value; Review Focus 4: at 1180 DIP with one card expanded the grid wraps and nothing clips; Review Focus 5: set a fan to No curve (Motherboard, grey), the demo's unpaired fan shows "–", force a stall if the simulator offers one (otherwise check the template binding by temporarily mapping Following → Alert, then revert); Manual shows the slider and dragging commits; ⋮ menu items all work.

- [ ] **Step 9: Commit** — `git commit -am "Show fans as cards with inline settings and drop the temperature tiles"`

---

### Task 4: Curve dialog

**Files:**
- Create: `src/Fantec.App/Views/CurveDialog.cs`
- Modify: `src/Fantec.App/Views/HomeView.xaml.cs` (move `BuildParameters`, `AddDamping`, `BuildMix`, `MaxValue`, `Save`, rename/duplicate/delete handlers into the dialog)
- Modify: `src/Fantec.App/Views/HomeView.xaml` (remove the editor card)

**Interfaces:**
- Produces `public sealed class CurveDialog` with `public static Task ShowAsync(Session session, string curveId, XamlRoot root, Action<string> pickSource)`. Duplicate and the new-curve flow use the returned id themselves; `pickSource(curveId)` is called after the dialog hides when the user presses "Temperature source".
- Consumes: `Dialogs.Create(root, title, content, primary: null, close: "Close", width: 900)` and `OpenAsync()` from `FanDialog.cs`; `CurveEditor` (`Show`, `SetInput`, `Committed`).

- [ ] **Step 1: Move the editor.** `CurveDialog` builds the same content the right-hand editor has today (name `TextBox`, type label, Duplicate, Delete, `CurveEditor` or the Mix/Sync controls, parameter column) in code, with today's logic moved over unchanged: live commits through `Session.EditAsync`, the `_parametersFor` echo guard, `MaxValue`, "Used by".
- [ ] **Step 2: Live updates while open.** Subscribe to `session.SnapshotChanged` (feed `Editor.SetInput` with the curve's reading input) and `session.DocumentChanged` (re-show the curve; if it no longer exists, hide the dialog — covers undo of a create and delete). Unsubscribe when the dialog closes.
- [ ] **Step 3: Actions.** Delete: `DeleteCurveAsync` then hide. Duplicate: create the copy as today and switch the dialog's curve id to it. "Temperature source": hide, then `pickSource(curveId)`.
- [ ] **Step 4: Wire it temporarily** from the existing curve list click (`OnSelectCurve` opens the dialog) and `SensorsRequested` as `pickSource`; remove the editor card from `HomeView.xaml`.
- [ ] **Step 5: Build** — `Build succeeded.`, `0 Warning(s)`.
- [ ] **Step 6: Look:** each curve type opens and edits live (fan duties follow), the plot's input marker moves, rename, duplicate switches to the copy; Review Focus 3: change a point, Ctrl+Z with the dialog open shows the old shape; delete a curve used by a fan — the dialog closes and the fan falls back as today; Temperature source closes the dialog and opens the sensor panel in pick mode.
- [ ] **Step 7: Commit** — `git commit -am "Edit curves in a dialog"`

---

### Task 5: Curve cards, "+" button and hover highlight

**Files:**
- Create: `src/Fantec.App/Controls/MiniCurve.cs`
- Modify: `src/Fantec.App/Views/HomeView.xaml`, `src/Fantec.App/Views/HomeView.xaml.cs`
- Modify: `src/Fantec.App/ViewModels/HomeModels.cs` (`CurveRow`)

**Interfaces:**
- Consumes: `CardGrid`, `Look`, `CurveDialog.ShowAsync`.
- Produces `public sealed class MiniCurve : UserControl` (height 64): `void Show(CurveShape shape, double maxValue)` and `void SetReading(double? input, double? output)`; draws the line (`FAccent`, 2 DIP), the area under it (`FAccent` at 14 %) and a 10 DIP dot (white fill, 2 DIP `FAccent` stroke) at (input, output); redraws on `SizeChanged`; x spans `shape.RangeMin…RangeMax`, y spans 0…`maxValue`.
- Produces in `CurveRow`: `string TypeGlyph`, `string SourceText` (today's `Source` strings), `bool HasSource`, `bool IsMix`, `MixFunction Function`, `string Members` (member curve names, one per line), `bool IsPlotted` (not Mix, not Sync), `Visibility` helpers for those, and `Output`. Remove `Points`, `Selected`, `SelectedOpacity`.

- [ ] **Step 1: `MiniCurve`** as specified.
- [ ] **Step 2: `CurveRow`** properties above, filled in `Load` / `Update`.
- [ ] **Step 3: Curve card template** (`CardStyle`, padding 14,12,14,0): header (type glyph, name semibold, "⋮" with Edit, Duplicate, Delete), source field — for `HasSource` a full-width `Button` styled as a field (white, `FLine` border, corner 4, caret `&#xE70D;`) raising `SensorsRequested(curveId)`; for Mix a `ComboBox` of `MixFunction` committing `m with { Function = … }`; otherwise a `TextBlock` with `SourceText`; output (22 semibold) + "Edit" `HyperlinkButton`; `MiniCurve` when `IsPlotted`, else the member list. Tapping the card body or Edit opens `CurveDialog` (buttons and the combo mark their taps handled).
- [ ] **Step 4: Curve section** in the home scroll: "Curves" `SectionText` + count, `ItemsControl` with `CardGrid`, `NoCurves` text. Delete the old list. Card `PointerEntered` sets `Highlighted = true` on the `FanRow`s whose fan has `CurveId == id` and `ManualDuty is null`; `PointerExited` clears all.
- [ ] **Step 5: "+" button** over the scroll, bottom right, margin 22: 52 DIP round, `FAccent`, white glyph `&#xE710;`, a light `ThemeShadow`; its flyout is the existing new-curve `MenuFlyout` (`OnNewCurve`). After the create succeeds, open `CurveDialog` for the new id (replaces `_pendingSelect`).
- [ ] **Step 6: Build** — `Build succeeded.`, `0 Warning(s)`.
- [ ] **Step 7: Look:** curve cards match the mockup for Graph, Linear, Flat, Mix, Sync; the source field opens the sensor panel and the card updates after picking; Mix function changes from the card; hovering a card outlines its fans; "+" creates each type and opens its dialog; Review Focus 4 again with the curve grid (last card's Edit link stays clickable above the "+" button).
- [ ] **Step 8: Commit** — `git commit -am "Show curves as cards with a new-curve button"`

---

### Task 6: Acceptance and screenshots

**Files:**
- Modify: `docs/images/home.png`
- Modify: `README.md` (only if it describes the old layout: sidebar, profile list, fan table, theme setting)

- [ ] **Step 1: Release build** — `dotnet publish src/Fantec.App/Fantec.App.csproj -c Release` → succeeds with no AOT or trim warnings.
- [ ] **Step 2: Full walk-through** against the spec and the mockup in the demo setup: every Review Focus line once more, Pairing and Calibration panels, Setup dialog, Settings page and sensor panel in the light palette.
- [ ] **Step 3: Replace `docs/images/home.png`** with a screenshot of the new home page at the default window size, and update README text that names removed UI.
- [ ] **Step 4: Commit** — `git commit -am "Update screenshots and README for the new layout"`
