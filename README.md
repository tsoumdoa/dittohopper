<img src="assets/icon.svg" width="64" height="64" alt="">

# DittoHopper

DittoHopper is an MIT open-source Grasshopper plug-in for Rhino 8 that compares two Rhino models
and shows what changed, and just as clearly what did not. Review the changes in the **Review**
component's panel, right on the canvas; automate diffs and QA gates with the other components.

- **Incoming file:** "What did the consultant actually change between rev B and rev C?"
- **Self-check:** "I meant to change only `Facade::*`. Did I touch anything else?"

Each change is reported once, at its root cause: one layer rename is one change, not 212
object rows. Objects are matched by a cascade (stable key, GUID, geometry hash, shape, fuzzy),
and every pair records how it was matched and how sure that is. Likely accidents (a stray
nudge, objects dropped on `Default`, a select-all edit) are flagged first.

**Status: early beta.** See the [design](docs/design.md) for the full spec and roadmap.

## Install

Rhino 8.20 or later on Windows, running .NET 8 (use Rhino's `SetDotNetRuntime` command if
needed). macOS, Rhino 7 and .NET Framework are not supported yet.

Drop the `.yak` file onto a Rhino window, accept the installation, and restart Rhino. The
components are on Grasshopper's **DittoHopper** tab.

## Review on the canvas

**Review** is a Grasshopper component that is the review panel: a white card on the canvas, with no
capsule around it, grips on its edges and the parameter names outside (see the
[mock](docs/mocks/v2-gh-panel.html)). Its border turns green when selected and orange or red with a
warning or error, whose message shows in the card. Wire Model Diff's Result into it; Scope (what you meant to
change, overriding Diff Settings' Scope for this review) and Gate (layers that must not change) are
optional layer patterns. The panel shows:

- **A → B**, the **verdict**: PASS or FAIL with the gate and its first reason (NO GATE without one),
  and whether Ok is true; then the summary sentence.
- **Filter chips**: Needs a look, Modified, Added, Removed and Events show or hide their rows; the
  Unchanged count is beside them.
- **Changes**: *Needs a look* (flagged, or outside the scope), then *Table events* (layers, blocks,
  materials, linetypes, groups), then *In scope* (or *Changes* without a scope). Each row has a tick
  box, its status colour, what changed, its flags and its layer. Click a row to focus it: it opens a
  card with each property from → to, why it is flagged, how it was matched, and **Zoom to**,
  **Select in Rhino** (when B is the open document) and **Tick**. Double-click a row to zoom to it.
- **Unchanged**: per layer, how many objects were checked and found identical, and which of them
  look different only because a layer, block, material or linetype they use changed.
- **n of m ticked**, and ▲ ▼ for the previous and next row.

Tick a row once you've checked it. Ticks are saved in the `.gh` file, and a tick clears by itself
when that change becomes a different one on a later solve (an object edited again, moved further). A
new Scope keeps them. Drag the bottom-right corner to resize
the panel; the mouse wheel zooms the canvas, so the list scrolls with its scrollbar and ▲ ▼. Zoomed
out below 60 %, the panel shows just the verdict, the counts and the progress.

Outputs: **Changes**, the rows you picked as a result Diff Filter, Diff Preview and Assert Unchanged
take (the ticked rows, or every row the chips show when none is ticked); **Focus**, the focused
row's geometry; and **Ok**, true only when the gate passes, every row that needs a look is ticked,
and the review isn't stale. Use Ok to gate a Bake or a Data Dam.

The component's viewport preview draws only the focused row: bold in its status colour, with A's
version as a dashed ghost. Diff Preview still colours everything. There is no text in the viewport.

When B is the open document and you edit it, the review is **stale**: the panel says "Model changed
since this review" and Ok is false until Model Diff runs on the new model (a live Snapshot does
that by itself shortly after an edit). Clicking and ticking recompute only the Review component,
never Model Diff.

## Components

| Component | Inputs | Outputs | What it does |
| --- | --- | --- | --- |
| Snapshot | Source, Layers, Saved | Snapshot | Captures a `.3dm` file (cached until the file changes), or the open document when Source is empty: live, or as last saved with Saved = True |
| Diff Settings | Key, Tolerance, Ignore, Scope | Settings | Optional: the user-text key that identifies objects, the shape tolerance (empty = auto), properties to ignore, and Scope: what you meant to change, e.g. `Facade::*` |
| Model Diff | A, B, Settings | Added, Removed, Modified, Events, Result | Diffs A (before) against B (after). Geometry comes out in the Rhino document's units (A's without one), as Diff Preview draws it. A Panel on Result shows the summary sentence and up to 20 change sets, one line each, suspicious ones first |
| Diff Filter | Result, Kind, Layers | Objects, Info | Changed objects by kind (`placement`/`moved`, `layer`, `color`, `added`, `needs look`, `review`, a detector such as `tiny-nudge`…) and layer; Info says what changed, what didn't and how each was matched |
| Diff Preview | Result, Ghost A | | Draws the diff: added green, removed red, modified amber, unchanged grey, blue where only a layer, block, material or linetype the object uses changed |
| Assert Unchanged | Result, Layers | Pass, Why | A QA gate: fails, with reasons, if anything on those layers changed, if a fuzzy pairing there needs review, or if any pattern matches no layer. It sees only what the Snapshots captured, so a Snapshot Layers filter limits it |
| Review | Result, Scope, Gate | Changes, Focus, Ok | The review panel on the canvas: grouped changes to tick off, a card per change, the gate and Ok (above) |
| Stamp IDs | Objects, Key, Run | Objects | Writes a `diff:uid` into objects that lack one, once per press of a Button on Run. The only component that changes the model |

Layer patterns: `Structure::*` is every layer under `Structure` (not `Structure` itself); `*` matches any
text, `::` included; `?` one character; case is ignored. Several patterns, one per item, match when any of them
does; a comma is part of a layer name.

**Try it:** two Snapshots (one with Source set to the last revision's `.3dm`, one with Source
empty for the open document) into Model Diff A and B, then Review and Diff Preview on Result. Give
Review a Scope (what you meant to change) and a Gate (what must not change), and tick the rows off.

**Limitations:** files are read on Rhino's main thread, so a large model pauses Rhino while it is
read (in Grasshopper, once per file version). Geometry outputs give a block instance as its
insertion point; Diff Preview and the Review preview draw the whole block. The Layers matrix,
"intended" and sign-off, and Restore from A come later.

## Privacy

DittoHopper works fully offline. It sends nothing anywhere, has no telemetry, and reads only the
models you give it (the `.3dm` files you name, or the open document). It never reads who you are.
Review ticks are saved only inside your `.gh` file. A test checks the shipped assemblies for
network access on every commit that touches code.

## Build

```powershell
dotnet build DittoHopper.sln -c Debug   # warnings are errors
dotnet test DittoHopper.sln -c Debug    # Rhino-free tests
git config core.hooksPath .githooks     # local pre-commit build + test
```

Rhino integration tests are opt-in; see [tests/DittoHopper.Rhino.Tests](tests/DittoHopper.Rhino.Tests/README.md).

Requires the .NET 8 SDK or later. There is no cloud CI: the pre-commit hook builds and
tests every commit that touches code.

## Layout

| Path | What it is |
| --- | --- |
| `src/DittoHopper.Core` | The diff engine: matching, comparing, change sets, detectors; and the review's words (rows, cards, gate) and checklist (ticks, chips, Ok). No Rhino types |
| `src/DittoHopper.Rhino` | Snapshots `.3dm` files and documents; geometry deviation and topology; the viewport drawing; the document change counter |
| `src/DittoHopper.Grasshopper` | The Grasshopper components (`.gha`), the Review panel included |
| `tests/` | Unit tests, plus fixture tests that generate `.3dm` pairs at run time |
| `docs/design.md` | The design spec |

## License

[MIT](LICENSE)
