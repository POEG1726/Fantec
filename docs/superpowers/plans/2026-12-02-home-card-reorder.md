# Home Card Reordering Implementation Plan

> **Note:** Later commits superseded parts of this plan: the drop slot is taken from the lifted card's top against the other cards' rows (fd4472e, b183b1d), Escape is hooked at lift, and Home reloads with LoadDocument after a drop.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Drag fan and curve cards on Home into the user's own order, inside their own section, saved in the document as one undo step.

**Architecture:** The service gets `reorderFans` / `reorderCurves`, implemented in `ControlEngine` on top of one generic slot-preserving reorder. In the app, `CardGrid` learns to show a drag preview (lifted card follows the pointer, the others slide to their would-be places), and a small `CardDrag` helper turns pointer input on an `ItemsControl` into that preview and, on release, into one reorder call.

**Tech Stack:** C# / .NET 10, WinUI 3 (WindowsAppSDK 2.7), xUnit.

**Spec:** `docs/superpowers/specs/2026-12-02-home-card-reorder-design.md`

## Global Constraints

- One drag = one `store.Edit` = one undo step.
- Fans: after a reorder, `Order` runs 0, 1, 2 … across all fans. Curves: the order is the order of `Document.Curves`.
- Unknown ids are ignored; items missing from `ids` keep their place; duplicate ids count once.
- Drag only within a section: main fans, Hidden fans, curves. No dragging between them.
- A press that a control handles (toggle, combo box, buttons, slider, More menu, number boxes) never starts a drag. A plain click on a curve card still opens its editor.
- The lifted card is flat and slightly transparent: no shadow, no scale-up, no heavier bottom edge.
- The slide follows `Motion.Enabled` and `Motion.Milliseconds`; instant when Animations are off.
- No keyboard reordering, no CLI/MCP command.
- Keep the code plain: no recovery machinery or extra guards beyond what is listed here.
- Commits: author `POEG1726 <73727028+POEG1726@users.noreply.github.com>`, no AI attribution lines. Do not commit `build/package.ps1`.

## Review Focus

- **Snapshot during a drag.** `UpdateLive` runs every second and re-syncs the three collections; a fan can also move into or out of Hidden fans. Expected: the drag is unaffected (no re-sync while dragging), and the sections catch up after the drop. Pinned in Task 4, step "Hold sync while dragging".
- **Snapshot between drop and service reply.** Expected: the dropped order does not flash back to the old order. Pinned in Task 4 (local `Move` plus the same hold until `EditAsync` returns).
- **Drag that ends on a curve card.** Expected: releasing after a drag does not open the curve editor; a click without movement still does. Pinned in Task 4 manual check 3.
- **Cards of different heights** (an expanded fan card). Expected: the drop slot is the one whose centre is nearest the pointer in the preview layout, and rows stay as tall as their tallest card. Pinned in Task 3 manual check.
- **Lost capture** (Alt+Tab, a dialog opening, window deactivated). Expected: the card goes back, nothing is sent. Pinned in Task 4 manual check 5.

---

### Task 1: Reorder in the engine

**Files:**
- Modify: `src/Fantec.Core/ControlEngine.cs` (next to `UpsertFan`, around line 235)
- Test: `tests/Fantec.Backend.Tests/EngineTests.cs`

**Interfaces:**
- Produces: `public Document ControlEngine.ReorderFans(IReadOnlyList<string> ids)`, `public Document ControlEngine.ReorderCurves(IReadOnlyList<string> ids)`, both call `RequireIdle()` then one `Store.Edit`.
- Produces: `internal static T[] ControlEngine.Reorder<T>(IReadOnlyList<T> items, IReadOnlyList<string> ids, Func<T, string> key)` (private is fine if the tests go through the public methods).

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact]
public void ReorderFansKeepsOtherFansInPlaceAndRenumbers()
{
    using var f = new Fixture();
    var ordered = f.Engine.Document.Fans.OrderBy(x => x.Order).Select(x => x.Id).ToArray();
    Assert.True(ordered.Length >= 4);
    // Swap the 1st and 3rd fan; the 2nd and the rest are not mentioned and keep their places.
    var doc = f.Engine.ReorderFans([ordered[2], ordered[0], "unknown", ordered[2]]);
    var after = doc.Fans.OrderBy(x => x.Order).ToArray();
    Assert.Equal([ordered[2], ordered[1], ordered[0], .. ordered[3..]], after.Select(x => x.Id));
    Assert.Equal(Enumerable.Range(0, after.Length), after.Select(x => x.Order));
    f.Engine.Store.Undo();
    Assert.Equal(ordered, f.Engine.Document.Fans.OrderBy(x => x.Order).Select(x => x.Id));
}

[Fact]
public void ReorderCurvesMovesOnlyTheNamedCurves()
{
    using var f = new Fixture();
    f.Engine.Store.Edit(doc => doc with
    {
        Curves = [new FlatCurve { Id = "a", Name = "A" }, new FlatCurve { Id = "b", Name = "B" },
                  new FlatCurve { Id = "c", Name = "C" }, new FlatCurve { Id = "d", Name = "D" }]
    });
    var doc = f.Engine.ReorderCurves(["d", "b"]);
    Assert.Equal(["a", "d", "c", "b"], doc.Curves.Select(x => x.Id));
    f.Engine.Store.Undo();
    Assert.Equal(["a", "b", "c", "d"], f.Engine.Document.Curves.Select(x => x.Id));
}
```

- [ ] **Step 2: Run them and see them fail**

Run: `dotnet test tests/Fantec.Backend.Tests --filter "FullyQualifiedName~Reorder"`
Expected: build error, `ReorderFans` / `ReorderCurves` not defined.

- [ ] **Step 3: Implement**

`Reorder<T>`: take the distinct known ids in the given order, find the indices those items hold in `items` (ascending), and put the named items into those indices in the given order; every other index is unchanged.

`ReorderFans`: sort `doc.Fans` by `Order` (stable), `Reorder` by `Id`, then `fan with { Order = index }`. `ReorderCurves`: `Reorder(doc.Curves, ids, x => x.Id)`.

- [ ] **Step 4: Run the tests and see them pass**

Run: `dotnet test tests/Fantec.Backend.Tests --filter "FullyQualifiedName~Reorder"`
Expected: 2 passed.

- [ ] **Step 5: Commit** — `Reorder fans and curves in the engine, one undo step each`

---

### Task 2: IPC methods and client

**Files:**
- Modify: `src/Fantec.Contracts/IFantecClient.cs` (after `DeleteCurveAsync`)
- Modify: `src/Fantec.Client/FantecClient.cs` (after `DeleteCurveAsync`, line ~216)
- Modify: `src/Fantec.Service/ServiceHost.cs` `Dispatch` (after `"deleteCurve"`)
- Test: `tests/Fantec.Backend.Tests/PipeTests.cs` (`SimulatorServiceSupportsClientCliMcpAndReconnect`)

**Interfaces:**
- Consumes: `ControlEngine.ReorderFans/ReorderCurves` from Task 1.
- Produces: `Task<Document> IFantecClient.ReorderFansAsync(IReadOnlyList<string> ids, CancellationToken ct = default)` and `ReorderCurvesAsync(...)`, sending `"reorderFans"` / `"reorderCurves"` with `PipeArguments.Ids`.

- [ ] **Step 1: Add to the pipe test, right after the `UpsertFanAsync` assertions**

```csharp
var fanIds = editedName.Fans.OrderBy(f => f.Order).Select(f => f.Id).Reverse().ToArray();
var reordered = await client.ReorderFansAsync(fanIds, ct);
Assert.Equal(fanIds, reordered.Fans.OrderBy(f => f.Order).Select(f => f.Id));
var curveIds = reordered.Curves.Select(c => c.Id).Reverse().ToArray();
Assert.Equal(curveIds, (await client.ReorderCurvesAsync(curveIds, ct)).Curves.Select(c => c.Id));
```

- [ ] **Step 2: Run and see it fail to build**

Run: `dotnet test tests/Fantec.Backend.Tests --filter "FullyQualifiedName~PipeTests"`
Expected: build error, `ReorderFansAsync` not defined.

- [ ] **Step 3: Implement** — interface members, client calls (`CallAsync<Document>("reorderFans", new() { Ids = ids }, ct)`), and in `Dispatch`: `"reorderFans" => Element(engine.ReorderFans(Required(a.Ids, "ids")))`, same for curves. The engine methods already call `RequireIdle`, so no `Mutate` wrapper.

- [ ] **Step 4: Build everything and run the whole backend suite**

Run: `dotnet build Fantec.slnx -c Debug` then `dotnet test tests/Fantec.Backend.Tests`
Expected: build succeeds (FantecClient is the only implementation), all tests pass.

- [ ] **Step 5: Commit** — `Add reorderFans and reorderCurves to the service and client`

---

### Task 3: Drag preview in CardGrid

**Files:**
- Modify: `src/Fantec.App/Controls/CardGrid.cs`

**Interfaces:**
- Produces on `CardGrid`:
  - `void BeginDrag(UIElement child, Point pointer)` — `pointer` is relative to the grid; remembers the grab offset inside the card, lifts it (`Canvas.SetZIndex` high, `Opacity = 0.8`).
  - `void MoveDrag(Point pointer)` — the card follows the pointer; picks the drop index; re-arranges if it changed.
  - `int? EndDrag()` — returns the drop index (or `null` if it equals the start index), drops the lift, re-arranges. `CancelDrag()` does the same and returns nothing.
  - `bool Dragging { get; }`

- [ ] **Step 1: Layout with a dragged child**

`ArrangeOverride` lays out a sequence of children: normally `Children`; while dragging, `Children` with the dragged child moved to the current drop index. Row heights come from that sequence. The dragged child is arranged at its slot but shown at the pointer through a `TranslateTransform` (pointer − grab offset − slot origin).

Drop index: the slot whose centre (in the current preview layout) is nearest the pointer. Keep the last arranged slot rects in a field for this.

- [ ] **Step 2: Slide the others**

At the end of `ArrangeOverride`, for every non-dragged child whose slot origin changed since the last arrange, give it a `TranslateTransform` from old origin − new origin that eases to 0 over `Motion.Milliseconds` (same `Math.Sin(t·π/2)` ease-out as `Motion`), driven from `CompositionTarget.Rendering` and unhooked when no child is moving. With `Motion.Enabled` false or `Milliseconds` 0, no offset. A child arranged for the first time gets no offset.

On `EndDrag`/`CancelDrag` the lifted card slides from where it was shown to its slot the same way.

- [ ] **Step 3: Build**

Run: `dotnet build src/Fantec.App/Fantec.App.csproj -c Debug -p:Platform=x64`
Expected: success. (Behaviour is checked after Task 4.)

- [ ] **Step 4: Commit** — `Let the card grid show a dragged card and slide the others aside`

---

### Task 4: Dragging on Home

**Files:**
- Create: `src/Fantec.App/Controls/CardDrag.cs`
- Modify: `src/Fantec.App/Views/HomeView.xaml.cs`

**Interfaces:**
- Consumes: `CardGrid` drag API from Task 3; `ReorderFansAsync` / `ReorderCurvesAsync` from Task 2.
- Produces: `static class CardDrag` with
  - `static void Attach(ItemsControl list, ScrollView scroll, Action<int, int> dropped)` — `dropped(from, to)` is called on release with indices in `list.Items`.
  - `static bool Active { get; }` — any list is dragging.
  - `static bool JustDropped(object card)` — true for the card dropped by the last drag, until the next press (for tap suppression).

- [ ] **Step 1: Pointer handling in `CardDrag.Attach`**

- `PointerPressed` on `list`, *not* handled-events-too (so presses taken by controls never start a drag), left button only: remember the pointer id, the start point and the container (`list.ContainerFromItem` of the pressed card's `DataContext`, found by walking up from `e.OriginalSource` to a direct child of `list.ItemsPanelRoot`).
- `PointerMoved`: once more than 6 px from the start, `list.CapturePointer`, `grid.BeginDrag`; then `grid.MoveDrag` on every move.
- `PointerReleased`: `grid.EndDrag()`; if it returned an index, `dropped(from, to)`. Release the capture.
- `PointerCaptureLost` and Escape (a `KeyDown` handler with handled-events-too on `list.XamlRoot.Content`, added on attach) → `grid.CancelDrag()`.
- Edge scroll: while dragging, on each `CompositionTarget.Rendering` frame, if the pointer is within 48 px of the top or bottom of `scroll`, `scroll.ScrollBy(0, ±speed, Disabled)` with speed growing to 14 px per frame at the edge, then `grid.MoveDrag` with the pointer converted again (the content moved under it).

- [ ] **Step 2: Wire Home**

In the `HomeView` constructor: `CardDrag.Attach(MainFans, Scroll, …)`, same for `HiddenFans` and `CurveList`. Each `dropped` handler: `collection.Move(from, to)`, then `await _session.EditAsync(c => c.ReorderFansAsync(collection.Select(r => r.Id).ToArray()))` (curves: `ReorderCurvesAsync`).

- [ ] **Step 3: Hold sync while dragging**

A `_holdOrder` counter in `HomeView`: raised for the whole drag and until `EditAsync` returns. While it is above 0, `LoadDocument` and `UpdateLive` skip the three `Sync` calls but still load and update the rows. After `EditAsync` returns, lower it and call `UpdateLive()` (`EditAsync` already reloads on failure).

- [ ] **Step 4: No editor after a drag**

`OnCurveCardTapped` returns early when `CardDrag.JustDropped(sender)`.

- [ ] **Step 5: Install and check by hand**

Run the usual Debug build, stop `Fantec.App`, `build/package.ps1 -Fast`, install the setup silently, start Fantec.
Checks:
1. Dragging a main fan card by its title or empty area moves it; the others slide; after release the order stays, and after a restart of the app it is still there.
2. Pressing on the toggle, the curve combo box, the More button, the chevron, a number box or the manual slider never lifts the card.
3. Clicking a curve card opens the editor; dragging one and releasing does not.
4. A Hidden fans card only moves within Hidden fans; a main card cannot be dropped there; curves only among curves.
5. Ctrl+Z after a drop puts the old order back. Escape during a drag, and Alt+Tab during a drag, put the card back with nothing saved.
6. With a fan card expanded (taller), dragging across rows lands in the slot nearest the pointer.
7. Dragging near the bottom edge scrolls Home; with Animations off in Settings, cards jump instead of sliding.

- [ ] **Step 6: Commit** — `Reorder fan and curve cards on Home by dragging`

---

### Task 5: Docs

**Files:**
- Modify: `README.md` (feature list: one bullet, "Arrange fan and curve cards on Home by dragging them")
- Add: `docs/superpowers/specs/2026-12-02-home-card-reorder-design.md`, `docs/superpowers/plans/2026-12-02-home-card-reorder.md`

- [ ] **Step 1: Add the README bullet.**
- [ ] **Step 2: Commit** — `Describe card reordering, add its design and plan`, then push `main`.
