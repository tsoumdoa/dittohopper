<img src="assets/icon.svg" width="64" height="64" alt="">

# DittoHopper

DittoHopper is an MIT open-source Grasshopper plug-in for Rhino 8 that compares two Rhino models
and shows what changed, and just as clearly what did not. **Model Diff** runs the diff, and its body
is the review panel, right on the canvas; Diff Filter and Diff Preview take its result further. From
0.3, DittoHopper also writes models as files: **Open Model** reads one, **Write Model** writes it, and
its body is the review of each write against the file on disk. **Merge Models** combines parts into one model,
**Split Model** splits a model into parts, and Model Diff with the parts on B is a **tally** that proves nothing was
lost, doubled or changed.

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

## Quick start

1. Put a **Panel** on the canvas holding the path of the revision to compare with, e.g.
   `C:\Projects\Tower\tower-rev12.3dm`.
2. Wire it into **Model Diff**'s **A**. Leave **B** empty: B is the open Rhino document, live, and the
   diff follows your edits shortly after you make them.
3. Optionally give Model Diff a **Scope** (what you meant to change, e.g. `Facade::*`) and a **Gate**
   (layers that must not change, e.g. `Structure::*`). Click a row to see what changed and zoom to it.

A and B also take Models: use **Open Model** to diff the open document against its last save (Saved =
True), **Filter Model** to keep some layers, or a Data Dam to hold a model back. Add **Diff Preview** on
Result to see every change in colour.

## The Model Diff panel

Model Diff is the review panel: a white card on the canvas, with no capsule around it, grips on its
edges and the parameter names outside (see the [mock](docs/mocks/v2-gh-panel.html)). Its border turns
green when selected and orange or red with a warning or error, whose message shows in the card. The
panel shows:

- **A → B**, the **verdict**: PASS or FAIL with the gate and its first reason (NO GATE without one;
  the tooltip lists every reason), and how many rows need a look; then the summary sentence.
- **Filter chips**: Needs a look, Modified, Added, Removed and Model show or hide their rows. The
  dashed **Unchanged** chip shows the count; click it to draw the unchanged objects too, in slate, as
  context in the viewport (off by default).
- **Changes**, in two sections that collapse and expand on a click (see the
  [hierarchy mock](docs/mocks/v3-review-hierarchy.html)):
  - **Model**: layer, block, material, linetype and group changes, and the document's user text and
    notes. A layer shown, hidden, locked or unlocked is tagged *ignorable*: it never fails a gate (add
    `visibility` or `lock` to Diff Settings' Ignore to leave it out). An edited block definition is one
    row that expands to its instances.
  - **Objects**: *Geometry* (added, removed, moved, reshaped) and *Attributes* (layer, name, colour,
    material, user text…). The switch in its header lists them **By change** (one row per change; user
    text one row per key, which expands to each value change) or **By object** (one row per object
    with all its changes).
  Rows that need a look (flagged, or outside the scope) come first in their group. Click a row to
  focus it: it opens a card with each property from → to, why it is flagged, how it was matched, and
  **Zoom (Z)**, **Isolate** and **Select in Rhino** (when B is the open document). Double-click a row
  to isolate it: the viewport draws it bold and fades everything else; double-click again or press
  Esc to exit.
- **Unchanged**: per layer, how many objects were checked and found identical, and which of them
  look different only because a layer, block, material or linetype they use changed.
- **7 changes · 2 need a look**, and ▲ ▼ for the previous and next row.

The chips, the tab, the focused row, By change / By object and the Unchanged chip are saved in the
`.gh` file. Esc and Z act after a click in the panel, until you click elsewhere on the canvas. Drag
the bottom-right corner to resize the panel; the mouse wheel zooms the canvas, so the list scrolls
with its scrollbar and ▲ ▼. Right-click → **Compact** for a small card with just the verdict and the
counts (saved with the file). Zoomed out below 60 %, the full panel shows the same. Approval and
sign-off of a review are not in this version; they will be designed later.

Outputs:
- **Result**, the whole diff, for Diff Filter and Diff Preview; a Panel on it shows the summary.
- **Changes**, the rows the filter chips show, as a result Diff Filter and Diff Preview take.
- **Focus**, the focused row's geometry.
- **Pass**, true when nothing on the Gate's layers changed and the diff is current; false when the
  gate fails or the diff is stale; no data without a Gate. Gate `*` checks the whole model. Use it to
  gate a Bake or a Data Dam.

The diff runs again only when A, B or the settings change. Focusing, the chips, the tabs, the
sections, isolating and Compact never rerun it; a new Gate only re-checks the gate, and a new Scope
only re-flags the changes.

The component's viewport preview draws every row the list shows in its status colour (removed
objects as a red ghost), the focused or isolated row bold with A's version as a dashed ghost. Diff
Preview still colours everything. There is no text in the viewport.

When B is the open document and you edit it, the diff is **stale** until it runs again: the panel says
"Model changed since this diff" and Pass is false. Pass always describes the model as it was when the
solution that computed it started; a diff that could only see a later model (a component edited the
model during the solution) is stale too, and the next solution diffs again. B is the open document only
when nothing is connected to it: a connected B that brings no model (an Open Model of a missing file) is an
error. Files work as in Grasshopper's own file components: a `.3dm` file is read again when its size or
modified time changes, noticed on disk or at the next solution; the full guarantee above is for the live
document.

## Components

| Component | Inputs | Outputs | What it does |
| --- | --- | --- | --- |
| Open Model | Source, Saved | Model | Reads a `.3dm` file (cached until the file changes, and shared with every other reader of it), or the open document when Source is empty: live, or as last saved with Saved = True. The Model's name is the file name |
| Filter Model | Model, Layers | Model | Keeps the objects on matching layers, with the layers, blocks, materials, linetypes and groups they need |
| Merge Models | Models, Prefix | Model, Report | Combines Models into one, in list order (the first is the base); same-named entries merge when identical, otherwise the later is renamed `Name (file)` and reported (below) |
| Split Model | Model, and the rule's inputs | Models, Names, Leftovers | One Model per part, by named layer patterns (the default), top-level layer, layer depth or a user-text key; objects that match no part are an error (below) |
| Diff Settings | Key, Tolerance, Ignore | Settings | Optional: the user-text key that identifies objects, the shape tolerance (empty = auto), and properties to ignore |
| Model Diff | A, B, Settings, Scope, Gate | Result, Changes, Focus, Pass | Diffs A (before) against B (after) and is the review panel (above). A and B: Models or `.3dm` paths; B empty is the open document, live. Two or more Models on B are a tally of A against them (below) |
| Diff Filter | Result, Kind, Layers | Objects, Info, Events | Changed objects by kind (`added`, `removed`, `modified`, `placement`/`moved`, `layer`, `color`, `needs look`, `review`, a detector such as `tiny-nudge`…; for a tally `missing`, `doubled`, `extra`, `changed`, `ambiguous`) and layer, in the Rhino document's units; Info says what changed, what didn't and how each was matched; Events lists the table events |
| Diff Preview | Result, Ghost A | | Draws the diff: added green, removed red, modified amber, unchanged grey, blue where only a layer, block, material or linetype the object uses changed. A tally: missing red, extra green, doubled, changed and ambiguous amber |
| Write Model | Model, Path, Settings, Scope, Gate, Backup, Version | Result, Paths, Written | Writes each Model to a `.3dm` file; its body is the review of each write (below) |
| Stamp IDs | Objects, Key, Run | Objects | Writes a `diff:uid` into objects that lack one, once per press of a Button on Run. The only component that changes the model |

Snapshot (v2) is obsolete: it is off the tab, but v2 definitions that use it still open and solve, and it now outputs
a Model. Replace it with Open Model, and Filter Model for its Layers.

Layer patterns: `Structure::*` is every layer under `Structure` (not `Structure` itself); `*` matches any
text, `::` included; `?` one character; case is ignored. Several patterns, one per item, match when any of them
does; a comma is part of a layer name.

**Limitations:** files are read on Rhino's main thread, so a large model pauses Rhino while it is
read (in Grasshopper, once per file version). Geometry outputs give a block instance as its
insertion point; Diff Preview and Model Diff's preview draw the whole block. The Layers matrix,
approval and sign-off of a review, and Restore from A come later.

## Merging and splitting models

Merge Models and Split Model only build Models in memory: nothing reaches disk until you click **Write** in Write
Model. Check what they made with a **tally** first.

**Merge Models** combines **Models** in list order. The first is the base: its units, tolerances, settings, current
layer and carried tables win. **Prefix** (none by default) puts text before each model's top-level layers, one item
for every model or one per model: `{File}::` nests a model's layers under a layer named after its file, `{File}-`
renames them (`{Name}` and `{Index}` work too). Entries with the same name in two models (layers by full path, block
definitions, materials, linetypes, dimension styles) merge when they're identical; otherwise the later one is
renamed `Walls (facade)` and what uses it follows. Identical means every property, user text and a block definition's own user data included; only a
layer's visible, locked and expanded state doesn't count: the earlier model's is kept. Groups are never merged. An object id two models share (files from one template) gets a new
id for the later object, derived from its inputs, so a rerun gives the same ids. A model in other units is scaled
into the base's. The **Report** lists every clash, rename, conversion and id change; it travels on the Model, so Write
Model shows it too. What a merge can't carry (another model's notes and lights, linetype dash lengths in a scaled
model) is listed before Write.

**Split Model** makes one Model per part. Right-click to choose the rule:

- **Named layer patterns** (the default): **Names**, one per part, and **Patterns**, a tree with one branch per name
  and one pattern per item (a comma is part of a layer name). An object goes to the first part whose patterns match
  its layer, so a catch-all `*` goes last. `Structure::*` doesn't match `Structure` itself: list both.
- **Top-level layer**: one part per top-level layer.
- **Layer depth**: one part per layer path cut to **Depth** levels.
- **User-text key**: one part per value of **Key**.

Every object must go to exactly one part. Objects that match none are an error, and **nothing goes out**: Models and
Names are empty, so a Write Model downstream writes nothing. The error lists them by layer with counts and suggests a
catch-all part (`rest` ← `*`); **Leftovers** has every such layer. Each part keeps the whole's ids, and carries the
layers its objects use (with their parents), the block definitions it uses (nested ones too, copied into each part
that uses them), and the materials, linetypes and groups they need.

**The tally:** connect the whole to Model Diff's A and the parts (Split Model's Models, or the files a merge was made
from) to B. Two or more Models on B make a tally, not several diffs. The panel says **TALLY PASS** when every object of
the whole is in exactly one part, no part has an extra object and nothing changed; otherwise **TALLY FAIL** with the
first reason, and rows for objects missing from every part, in two or more parts, extra in a part, changed, and
ambiguous. Parts straight from Split Model, or the Models a merge was made from, are matched by what DittoHopper
recorded when it made them (each object's and table entry's id in the whole), so a move to another layer or a
duplicate in a missing object's place always shows. Parts read from files are matched by id, stable key and geometry;
where those disagree (an id points at one object, the geometry at another, or a name at a third) the row is
**ambiguous** and the tally fails. A tally passes only on what it could verify. **Known limit:** where the whole and a part have different
tolerances or units, a block definition is verified only when its members are byte for byte the same; otherwise its
instances are ambiguous, "can't verify block X (different tolerance or units)". So a merge of models in different
units that holds blocks fails its tally with that reason, and says so. An instance whose block definition changed, its own or a nested one, is changed. Table events (a layer renamed
by a prefix or a clash) are listed and never fail a tally. Pass is always set, and turns False when a live document
the whole or a part came from changes; a Gate limits the tally to layers.

## Writing models: Write Model

A **Model** wire carries a whole `.3dm` in memory. Open Model reads one; Write Model writes it, and
nothing reaches disk until you ask:

1. Wire a Model (Open Model, Filter Model) into **Write Model**'s Model, and give **Path** a `.3dm` path,
   or one template for many Models, such as `out/{Name}.3dm` (`{File}` is the Model's source file name,
   `{Name}` its name, `{Index}` its index from 0; `::` in a value becomes `-`). A relative path is relative
   to the `.gh` file, which must be saved. A token value that isn't one file name (a `/`, a `..`, a
   trailing dot, `CON`…), a partly qualified path (`C:file.3dm`, `\file.3dm`), an extended path
   (`\\?\…`) and a folder or file name ending in a dot or a space are errors. Two spellings of one file
   (an 8.3 name, a link, `\\localhost\C$\…`) are the same file.
2. Read the body. It's the review of the write, one row per file, against the file on disk now:
   - *new file*, with its object count;
   - *no change*: the file already holds exactly this Model, so it's skipped and never rewritten;
   - the counts against the file on disk, such as `+4 −0 ~38 · 1 table event · 2,901 identical`.

   Click a file's row (or **Open panel…**) to see its full review, as in Model Diff, with A the file on
   disk and B the Model; **‹ Files** goes back.
3. Click **Write** in the body: the only way a file is written (each click writes once). The write happens once every solution has finished, never during one, and only
   if nothing changed since you asked: the plan you saw, the component and its inputs, and the open
   document it reviewed. A write that can't run within 10 seconds (Rhino kept busy) is dropped, never
   run late; the bar says why.

Skipping uses an exact fingerprint, never the review's tolerances: a file is skipped only when, read as it
is, it already holds exactly what the write would put there, in the version you chose. When in doubt, a
file is written. A file Rhino saved is rewritten once (it holds views and other data DittoHopper doesn't
carry); a file DittoHopper wrote is skipped while the Model is unchanged, SubD and all.

Each file goes to a staging file beside it first, held so no other program can touch it. When every
one is written, each target is checked again and locked (no other program can open, change or move it
until the write ends), then the new file is swapped in. No step ever overwrites a file. Until the first file is replaced the write is all or
nothing; if something fails after that, the write stops there and each row says what happened and where
the old file is. A write that was interrupted (Rhino closed, say) leaves side files beside its targets
(`name.3dm.dittohopper-staging`, `name.3dm.dittohopper-original`, or a placeholder at a new file's name);
the next review says what happened, Write waits, and the row's **Clean up** moves the write's own leftovers
into a `.dittohopper-recovered` folder beside the file, saying where each went (delete them when you're sure;
DittoHopper deletes nothing; where a move can't be done the file stays and the row says so), and puts an
original back where its file is missing. It never moves an original: one beside a new file is yours to keep or
delete. A file another write still holds (in another session, say) is left where it is: "in use by another write".
**Backup** keeps the replaced file as `name.bak.3dm`, or `name.bak-2.3dm` and so on.
**Version** is 8 or 7. Some files aren't written, and the row says why:

- a file that changed on disk since the review, or appeared there, even while the write runs: review it
  again;
- a file open in Rhino;
- a file with a Rhino lock file beside it;
- a file another program holds.

With a **Gate**, a file that fails it stops the whole write. Writes happen only when you click **Write**: there is
no Run input and no automatic write (both were removed in 0.3.0-beta.1; a definition saved with either opens with a
remark and writes nothing by itself).

Some data can't be carried, and the body says so on each file it affects, before you press Write:

- text is written as plain text, keeping its words, font, height and justification; a text that shows more (bold or
  underlined words, a second font, a mask or frame, its orientation or scale, wrapping or rotation) is listed, plain
  text isn't. Its style is
  the file's first one with its font (RhinoCommon can't set a text's style in a file), and a text whose style that
  changes is listed;
- a live document's lights (a file's lights are carried, each on its layer);
- anything else the writer can't keep exactly (another plug-in's data on an object, a block's units):
  each such object or block definition is found by reading the built file back, and listed;
- model views, the viewport layout (RhinoCommon's file reader can't list them, so a file on disk is marked
  as not checked; named views are carried);
- Rhino 8 render content, embedded files and other plug-ins' document data, in the Model or in the file
  on disk that the write would replace;
- render meshes (Rhino rebuilds them).

A Model in custom units (SurveyLink, say), model or page units, isn't written at all: RhinoCommon's file
writer can't write a custom unit's name and scale, so the file would be rescaled. A new file's name is
reserved with an empty placeholder while the write runs, so another program saving there meanwhile fails
instead of being overwritten. A replaced file keeps the original's access
rules (or isn't replaced) and its alternate data streams. On a drive that can't confirm file identity
(FAT, exFAT, some network servers) the row says so.

A write isn't on any undo stack.

## What's next

v3c adds Add to Model, for writing Grasshopper geometry to a file instead of baking. See
[Authoring (v3)](docs/design.md#authoring-v3) and the [mock](docs/mocks/v3-authoring.html).

## Privacy

DittoHopper works fully offline. It sends nothing anywhere, has no telemetry, and reads only the
models you give it (the `.3dm` files you name, or the open document), and writes only the paths you
give Write Model. It never reads who you are. Write Model adds no author name (it writes no revision
history) and no local path (the file is made in memory, then saved) to the files it writes. What the
model itself carries from its source files is written as it is: notes, the model URL, user text, layer
and object names and the rest of the content. While a write runs, its side files sit next to the target
(`name.3dm.dittohopper-staging`, `name.3dm.dittohopper-original`); only an interrupted write leaves
them, and the next review says what they are. The panel's state is saved only inside
your `.gh` file. A test checks the shipped assemblies for network access on every commit that touches
code.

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
| `src/DittoHopper.Core` | The diff engine: matching, comparing, change sets, detectors; the review's words (rows, cards, gate) and the panel's state (chips, focus, verdict); the write plan, path templates, the exact fingerprint and the auto-write loop rules. No Rhino types |
| `src/DittoHopper.Rhino` | The Model type (read, fingerprint, write with temp-and-swap, the shared file cache); snapshots `.3dm` files and documents; geometry deviation and topology; the viewport drawing; the document change counter |
| `src/DittoHopper.Grasshopper` | The Grasshopper components (`.gha`), Model Diff's and Write Model's panel included |
| `tests/` | Unit tests, plus fixture tests that generate `.3dm` pairs at run time |
| `docs/design.md` | The design spec |

## License

[MIT](LICENSE)
