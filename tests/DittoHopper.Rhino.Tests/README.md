# Rhino integration tests

These tests run headless Rhino 8 (RhinoCore, in process) on Windows x64. Plain `dotnet test` and
the pre-commit hook report them as skipped and never load Rhino.

They need an installed, licensed Rhino 8.20 or later. RhinoCommon and its dependencies load from the
Rhino `System` folder; no Rhino binaries are copied, and no Rhino.Inside resolver is needed. The tests
run serially on one STA thread that shares one RhinoCore. They never start, attach to or close an
interactive Rhino.

| Variable | Meaning |
| --- | --- |
| `DITTOHOPPER_RHINO_TESTS` | `1` to run the tests; anything else skips them |
| `DITTOHOPPER_RHINO_SYSTEM` | Rhino `System` folder. Default: `C:/Program Files/Rhino 8/System` |

```powershell
$env:DITTOHOPPER_RHINO_TESTS = '1'
# $env:DITTOHOPPER_RHINO_SYSTEM = 'D:/Rhino 8/System'   # only if Rhino is not in the default place
try {
    dotnet test tests/DittoHopper.Rhino.Tests -c Debug --filter Category=RhinoIntegration
} finally {
    Remove-Item Env:DITTOHOPPER_RHINO_TESTS, Env:DITTOHOPPER_RHINO_SYSTEM -ErrorAction SilentlyContinue
}
```

The first integration test includes RhinoCore startup. Run the two integration projects separately when comparing times.

## Grasshopper tests

`tests/DittoHopper.Grasshopper.Tests` shares this harness (`RhinoHost`, `FixturePair` and `Model`
are linked in) and the same variable. It boots RhinoCore without `/safemode`, because
Grasshopper is a plug-in, then loads the built `.gha` and solves real definitions: every
component loads with its icon and stable GUID; Snapshot → Model Diff → Diff Filter, Assert
Diff Preview and Model Diff's Pass (Assert Unchanged's tests, ported) on a generated pair; and Snapshot and Stamp IDs on a headless document.
Its plain tests (layer patterns, settings names, result wording, privacy) always run.

```powershell
$env:DITTOHOPPER_RHINO_TESTS = '1'
try { dotnet test tests/DittoHopper.Grasshopper.Tests -c Debug }
finally { Remove-Item Env:DITTOHOPPER_RHINO_TESTS -ErrorAction SilentlyContinue }
```

`ModelDiffPanelTests` solves Model Diff (the review panel) on generated pairs: its groups and outputs, Changes as the
rows the chips show (and Diff Filter taking it), Pass with a gate and the needs-a-look note, Pass turning False on a
stale diff of the open document while the result is held back, chips, tab, focus and size through a saved and reopened
`.gh` file, the panel's hit regions at several zooms, and the review fixes: a held True Pass turning False by itself
when live B changes, closes or changed while the definition was unloaded (no test step expires Model Diff); one diff
per component; a click on a row painted before a new result being ignored; malformed saved state loading as defaults,
and format 2's ticks ignored; an empty A clearing the verdict and preview but keeping the chips and focus; a two-line
Gate or Scope item not matching the cached two-item list; an edit made during a solution leaving that solution's
outputs alone and being picked up by the next; the stale check waiting the live Snapshot's debounce; the document
watch ending with A (also with the solver off) and staying off while unloaded; a missed close or an edit before Model
Diff in the same solution never changing what a downstream reader gets in that solution; only the card (and the
names' own boxes) picking the component; the diff computed again only for new snapshots or settings (a Scope only
re-flags, a Gate only re-checks, panel work never diffs: counted); a path in A with B empty diffing the open document
live; Compact; and Sol's round 4 repros: an edit during the solution before a live B is read, a document switch
before the refresh, and a held B disposed mid-solution, each judged against the solution start; a connected input
with no model being an error, not the open document; the live watches ending with A and never running while
unloaded; an overwritten file never reused; the refresh waiting for a
pause after the last edit; and the Compact verdict's tooltip; and round 5's: an edit in the first live solution counted from a cold
start, a file read through a Snapshot checked like a path, a file changed between the solution start and its read
being stale, folder watchers shared and released (and retired by an error), and the card turning STALE when another
document becomes the open one; and round 6's: a pasted Model Diff (through `MergeDocument`) judging its first
solution as of its start, an undone delete and an opened file keeping the start record, and a deleted file read again when
it comes back; and round 7's: a Snapshot re-reading a file changed during its solution in one follow-up, Sol's Data
Dam setup settling, follow-ups never chaining (also with a path's casing alternating on every solve), an edit during a follow-up caught by
the document watch, switching documents away and back and a restored file timestamp each settling, and unrelated
solutions with nothing changing scheduling nothing. `DocumentChangesTests` checks that a
document that is gone is forgotten. Headless documents raise no `RhinoDoc` events, so those tests count a change themselves
(`DocumentChanges.Note`); the screenshot run checks the real events.

`PanelPerformanceTests` always runs. It paints a 20,000-row review without Rhino and bounds the cost of the first
paint, resizing, changing focus and scrolling. It also checks that only visible rows get hit regions.

`PrivacyTests` always runs: it reads the shipped assemblies' metadata and fails on any networking reference, on reading
the user's or machine's name, or on starting a process.

`ScreenshotTests` writes evidence, not a gate: set `DITTOHOPPER_SCREENSHOTS` to a folder outside the repository and
Rhino boots with a hidden window instead of none. It opens a generated revision of the design mock, edits it, reviews it
and draws Model Diff with Grasshopper's own canvas, starting from the minimal setup (a Panel holding a path into A, B
empty), (`GH_Canvas.GenerateHiResImageTile`) into PNGs: a focused
row with its card, chips filtered, the Unchanged tab, the minimum size, the zoomed-out summary, selected, a warning
(two results), a stale review, and the input names alone with the card off screen (they must still draw). It
also captures the Perspective view once, with Diff Preview's colours and the Review's focused row drawn by a test
conduit (a headless Grasshopper runs no preview). Capture once per run: a second capture crashed Rhino. v3b adds Merge
Models with its clash report in a Panel, Split Model with leftovers (and Write Model with nothing to write) and with a
catch-all, and Model Diff's tally passing (and its Accounted tab) and failing (focused, zoomed out). The windowed
test host can hang on shutdown; stop it (only that `testhost`, by its PID) once the run has passed.

```powershell
$env:DITTOHOPPER_RHINO_TESTS = '1'; $env:DITTOHOPPER_SCREENSHOTS = "$env:TEMP/dittohopper-shots"
try { dotnet test tests/DittoHopper.Grasshopper.Tests -c Debug --filter Category=Screenshots }
finally { Remove-Item Env:DITTOHOPPER_RHINO_TESTS, Env:DITTOHOPPER_SCREENSHOTS -ErrorAction SilentlyContinue }
```

## v3a: Models and writes

`ModelTests` (Rhino) builds `RichModel` into a temp folder. It has something in every table a Model carries: nested
layers, a material, a linetype, a group, nested blocks and their instances, every sample geometry type, a dimension,
user text, document user text, a named construction plane, notes and an earth anchor. The tests check:

- every table read;
- round trips in versions 8 and 7: written, read back, the same fingerprint and 0 changes, and the same again on a
  second write;
- a filtered Model written with its table references renumbered;
- a live document's Model written and read back the same;
- copy-on-write hashing only what changed (counted per entry);
- `ModelWrite`: a fault injected after a temp file (every target untouched, no temp left) and before a swap
  (reported per file, Backup kept);
- held, changed-on-disk, lock-file and open-in-Rhino targets;
- the shared file cache.

`WriteModelTests` (Grasshopper) solves real definitions for v3a's acceptance criteria:

- Open → Write → Open: 0 changes and equal fingerprints;
- an unchanged Model skipped with its bytes and modified time untouched;
- a file changed on disk after the review not overwritten;
- a failed temp file leaving every target alone;
- a v2 definition with a Snapshot (and its Layers) opening and solving;
- no write during a solution: a click queued and dropped when the plan changed.

It also checks:

- a reader of the written file expiring once;
- paths and tokens, and the unsaved-definition error;
- Version, Backup, the Gate and a target open in Rhino;
- a stale live Model;
- Filter Model's cache and the shared file cache;
- the body's hit regions and saved state.

`WriteSafetyTests` (Rhino) reproduces each probe of the PR #12 review:

- the fingerprint: one test per edit family (object user strings, layer and material properties, PBR roughness,
  `DimensionStyle.SuppressExtension1`, notes visibility, text bold and italic, a hatch's pattern, render settings),
  each a round trip that is equal and an edit that differs, plus a SubD's user string and edge sharpness; the
  normalisations (copy count, derived caches) shown not to be content;
- a save during staging and just before the swap, and a file created where a new one goes, never overwritten;
- a backup never overwriting a file or taking a planned path; staging never overwriting a file; a failed replace
  restoring the original and saying where each file is;
- lights and render settings surviving a write, and a live document's lights listed as a loss;
- no caller able to change a Model after it is hashed;
- written files carrying no author and no local path.

Round 2 added to `WriteSafetyTests`: a save after the last check by path (the lock catches it); a backup name taken
during the write; a last-check failure writing nothing; a failed swap putting the original back; a file appearing
during the swap keeping the old file aside; a staging failure leaving nothing (not retried); point, text and block-member user text, nested block definitions' user text and a light's
layer surviving a write; and the audit listing what the writer drops. `ModelTests` checks a failure after the first
replacement saying what was written.

Round 3 added to `WriteSafetyTests`: a staging file that can't be swapped before it is published; a replacement
keeping the original's access rules (an explicit deny) and streams (a named one, `Zone.Identifier`), and refusing
when the rules can't be copied; Sol's three-job repro (a file appearing at an absent target during the checks);
named views and every file setting surviving a write; and an unexpected exception anywhere ending in an outcome.

Round 4 added: a concurrent save to an absent target failing for the other program (the name is reserved) and the
placeholder a crash leaves; any exception once staged ending cleanly; a stream that can't be flushed; and every
ModelSettings field covered by a check, with the current layer carried.

Round 5 (no journal): an interruption at each step (staged, checked, reserved, aside, published) leaving side files the
next review reads, the write refusing them, and Clean up resolving only what is safe; an exception right after the move
aside putting the original back; a failed publish leaving no placeholder; only the exact marker being a placeholder;
the current layer listed as a loss where Rhino can't carry it; and SubD stable through a write, in a block too.

Round 6: the prepared-placeholder state; a case-insensitive marker; an
unexpected exception at a new file's publish leaving nothing; and, in `AuthoringTests`, the SubD mask never touching
user data (Sol's repro: a one-byte counter beside a user value 17 → 42) and seeing a geometry edit beside the counter.

Round 7: Clean up deleting nothing (each leftover found in `.dittohopper-recovered` with its content, a second
Clean up taking free names), never moving another program's save that replaced the placeholder after the check, and
leaving a file in place where the move can't be done; a full disk right after a placeholder is created leaving
nothing, and a placeholder Windows won't delete closed and named; an empty folder a failed write made removed; real
SubDs of several kinds parsing as the known layout; and, in `AuthoringTests`, a malformed SubD (an invalid nested
length, a CRC-only chunk, truncated data, no presence byte, a wrong CRC, an unknown minor version) compared raw, no
truncation or byte change throwing, and a counter that carries still comparing equal.

Round 8: the parent folder a write made removed when the leaf can't be made; an empty folder another program made
first kept; a folder replaced before the rollback kept (its identity changed); a rolled-back reservation Windows won't
delete named with its path and error, never "untouched"; and, in `AuthoringTests`, a flipped level-chunk CRC and a
flipped packing-hash CRC compared raw.

Round 9: a folder the write made can't be replaced by another program between its creation and the write holding it;
and a rolled-back reservation named where it is (at the target) even when no handle's path can be read. Round 10: no
folder handle outliving a rollback that throws. Round 11: Clean up leaving the staging file and original an active
write holds ("in use by another write"), and resolving them once it lets go.

`WriteSafetyGhTests` (Grasshopper): no write inside an outer solution (a click made during it); a live
Model whose carried settings changed not written; the obsolete Snapshot keeping v2's projection (with a rename of an
unused block); what a write would remove from the file on disk listed; a `\\localhost\C$` alias of a file being the
same file (and `\\?\` rejected); a queued write dropped when an input, the component, its definition or the active
document changed, or after 10 s; an interrupted write shown on its file; and a file skipped only when, read as it
is, it equals what the write would make. Round 3: each queued write checking its own deadline; an embedded PNG or a
named view on disk never skipped (against a control that is); Sol's SurveyLink custom units never written; and a
drive that can't confirm file identity noted. Round 4: custom page units never written; a
live Model whose named views changed (no event counts it) not written. Round 5: an interrupted write shown on its row
with Clean up; a filtered live Model written unless its source changed; a live SubD inside a block written. Round 6:
one recapture of a live document per write. Round 11 (Write on every change removed, and with it rounds 6 to 10's
auto-write tests): a definition saved with "Auto" True, or with a legacy "ManualOnly", reading without error,
writing nothing, and saying so in one remark (hand-built chunks, each against a control; round 12: the copy
reconnected to a source, able to write, with nothing queued). Round 13 (the Run input removed, and with it its tests):
a definition saved with a Run input wired to a True toggle loading without error, Backup and Version keeping their
values, nothing written, the button still writing; and nothing but a click on Write writing, through many solutions,
undo and redo, a reload and pastes.

`AuthoringTests` (Core, always run) covers the token parser, rejected token values, partly qualified and extended
paths, aliases (an administrative share included) and collisions, the plan and its quiet-change wording, the
fingerprint's ordering and immutability, the archive normaliser (copy counts, opaque payloads, member lists),
`NameUuid` and the plan's verdicts.

`ScreenshotTests.CaptureWriteModelOnTheCanvas` draws Write Model's body: a new file, a file with changes and its
expanded review, a refused overwrite (changed on disk), an unchanged file (skipped), three files from one template,
and zoomed out. It captures no viewport, so it can run in the same process as the Model Diff capture.

## Fixture pairs

No `.3dm` file is committed. `FixturePair` writes each A/B pair into a temp folder for the run,
and the folder is deleted when the run ends:

- `FixturePair.Create(name, build, editB)` builds A, then reads A back and edits it to make B.
  GUIDs survive, as they do for an in-place edit.
- `FixturePair.CreateFromScratch(name, build, buildB)` builds B from nothing, so every GUID
  differs, as after a re-bake or a rebuild.

Run anything that touches RhinoCommon through `host.Run(...)`, so it runs on the Rhino thread.
Enumerate `File3dm.Objects` with `foreach`. Its `IList` indexer and `CopyTo` return nulls, so LINQ
`Select`/`ToList` on it breaks.

## Fixture suite and golden files

`FixtureTests` builds every test-plan row from `docs/design.md` with `FixturePair`, snapshots
both sides with `RhinoSnapshot`, diffs them with the geometry ladder and compares the result with
`golden/<fixture>.json`. Each fixture also asserts the plan's two numbers: noise (reported rows,
meaning table events plus change sets, minus true changes) is 0, and no pair is wrong. Every
top-level object carries a truth label in user text (`fixture:truth`), which is stripped before
the diff. GUIDs are renumbered in record order, so the golden files don't change between runs.

To rewrite the golden files after an intended change, set `DITTOHOPPER_UPDATE_GOLDEN=1` for one
run, then review the diff before committing.

## Noise report

`NoiseReportTests` generates building-like models (about 3,000 objects, nested layers and blocks,
groups, user text) and realistic B sides: a consultant revision with a partial rebuild that loses
GUIDs, Grasshopper re-bakes, an in-place conversion, and a save/reopen round trip. For each pair it
prints reported rows against true changes, wrong pairings and timings. It gates nothing and writes
nothing to the repository. It needs its own variable, so neither the hook nor the command above
runs it:

```powershell
$env:DITTOHOPPER_RHINO_TESTS = '1'; $env:DITTOHOPPER_NOISE_REPORT = '1'
try {
    dotnet test tests/DittoHopper.Rhino.Tests -c Debug --filter Category=NoiseReport --logger "console;verbosity=detailed"
} finally {
    Remove-Item Env:DITTOHOPPER_RHINO_TESTS, Env:DITTOHOPPER_NOISE_REPORT -ErrorAction SilentlyContinue
}
```

## v3b: Merge, Split and the tally

`BuildingModel` is the noise report's generated building (levels as asked, and optionally a `Zone` user-text key on
every object), shared by the v3b tests. `SplitMergeTests` (Rhino) covers v3b's acceptance criteria on generated
models:

- a split of the building model tallies under each rule (A, B, C, D), with every part's layers holding their parents
  and the definitions it uses (nested ones too);
- the parts merged back change no object (with a prefix: table events and the block content changes of a layer two
  parts share), and the merged model tallies against them;
- a leftover lists every unmatched layer with its count, and nothing goes out;
- every clash kind is merged when identical and renamed and reported when not, and what uses a renamed entry follows
  it; the merged model written reads back as itself;
- colliding object and layer ids get the same new ids on every rerun, and the tally still passes;
- a part in metres is scaled into millimetres (curves, a block and its placement, a hatch pattern, text and its
  style), with what the tally can't confirm (scaled text and hatches) checked to be the only thing it flags;
- rerunning a merge or a split gives the same fingerprints, so a second write skips every file;
- a merge's carried tables and listed losses.

`AuthoringGhTests` (Grasshopper) solves real definitions: Split Model's leftover error reaching Write Model as nothing
to write; a catch-all split tallied, written and then skipped; a failing tally's rows, focus, Changes, Diff Filter and
Diff Preview; Merge Models' report, cache and tally, and a rerun merge skipping the file it wrote; and the rule menu,
undone, saved and read back. `TallyTests` and `SplitMergeRulesTests` (Core) cover the tally and the rules without Rhino.

## 0.3.0-beta.5: Nest Layers and picked objects

`NestLayersTests` (Rhino) builds a tower (Facade::Panels and Facade::Mullions, Structure::Columns, and Fixings, used
only by a block's member) and checks Filter Model's Objects (exactly the picks, as the Model's own entries, with the
layers, definition and material they need; Layers and Objects intersecting; unknown ids listed) and Nest Layers (the
owner's Facade example under Issue-A with the parent's id from its path, equal across runs, and every moved layer's id
kept; an existing parent used; a clash renamed and an identical layer merged; tokens; the Layers subset; a nested path
Parent). `NoOperationChangesItsInputModels` covers both. `NestLayersGhTests` (Grasshopper) solves Open Model (the open
document) → Filter Model (picked Model Objects) → Nest Layers → Write Model: written once, then nothing to write on a
rerun and in a fresh definition, and two more picks reviewed as two added. A headless document can't be picked from, so
it sets on each Model Object the reference a pick records.
