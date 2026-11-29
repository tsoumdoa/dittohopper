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

A cold run takes about 5 s, and about 3.7 s of that is the RhinoCore boot.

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

`PanelPerformanceTests` always runs: it paints a 5,000-row review without Rhino and bounds the cost of a warm repaint
(the layout is kept, only visible rows are drawn).

`PrivacyTests` always runs: it reads the shipped assemblies' metadata and fails on any networking reference, on reading
the user's or machine's name, or on starting a process.

`ScreenshotTests` writes evidence, not a gate: set `DITTOHOPPER_SCREENSHOTS` to a folder outside the repository and
Rhino boots with a hidden window instead of none. It opens a generated revision of the design mock, edits it, reviews it
and draws Model Diff with Grasshopper's own canvas, starting from the minimal setup (a Panel holding a path into A, B
empty), (`GH_Canvas.GenerateHiResImageTile`) into PNGs: a focused
row with its card, chips filtered, the Unchanged tab, the minimum size, the zoomed-out summary, selected, a warning
(two results), a stale review, and the input names alone with the card off screen (they must still draw). It
also captures the Perspective view once, with Diff Preview's colours and the Review's focused row drawn by a test
conduit (a headless Grasshopper runs no preview). Capture once per run: a second capture crashed Rhino. The windowed
test host can hang on shutdown; stop it (only that `testhost`, by its PID) once the run has passed.

```powershell
$env:DITTOHOPPER_RHINO_TESTS = '1'; $env:DITTOHOPPER_SCREENSHOTS = "$env:TEMP/dittohopper-shots"
try { dotnet test tests/DittoHopper.Grasshopper.Tests -c Debug --filter Category=Screenshots }
finally { Remove-Item Env:DITTOHOPPER_RHINO_TESTS, Env:DITTOHOPPER_SCREENSHOTS -ErrorAction SilentlyContinue }
```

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
