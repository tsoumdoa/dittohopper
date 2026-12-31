# Changelog

## Unreleased

- Project scaffold: solution, build settings, local pre-commit hook and design spec.
- Diff core (M1): snapshot and result model, layer/block/material/linetype/group table diff with
  inferred layers and splits, object matching passes 1–3, property compare through the table maps,
  change sets linked to root-cause events, units/tolerance header, canonical hashing and stable JSON.
- Rhino snapshot (M2): snapshots of .3dm files, live documents and "active document vs last save";
  canonical geometry hash per type; geometry ladder steps 2–3 (Data-only by sampled deviation,
  Moved/rotated/mirrored by a rigid fit) behind a geometry service; `ShapeTolerance`; instance
  transforms compared as a delta; gated Rhino fixture suite with golden JSON and an opt-in noise report.
- Matching and detectors (M3): matching pass 4 (shape signature + nearest, unambiguous pairs only) and
  pass 5 (fuzzy score ≥ `FuzzyThreshold`, marked as needing review); Extrusion, Surface and Brep matched as
  one kind family; geometry ladder steps 4–5 (Edited with moved CV/vertex indices, "moved + edited", polyline
  vertex sequence diff, Reshaped with deviation, Topology changed with what broke), with the topology summary
  measured once into the snapshot signature; accidental-change detectors in `ChangeSet.Flags`
  (`ScopeGlob`, `NudgeFactor`) and `NeedsLook`; per-layer rows and the Level 1 summary sentence (`DiffSummary`).
- Grasshopper components (M4): Snapshot (files cached per version; the live document; the last
  save), Diff Settings, Model Diff, Diff Filter, Diff Preview, Assert Unchanged and the opt-in
  Stamp IDs, on a DittoHopper tab with icons drawn in code. Yak packaging (`tools/Pack-Yak.ps1`)
  and headless Grasshopper tests. Diff Settings' Scope, the Level 1 summary sentence, detector flags and
  fuzzy pairings to review come from the M3 core.
- v2, version 0.2.0-beta.2 (0.2.0-beta.1 was never published): **Grasshopper first.** The owner tried the v1a
  Rhino plug-in (PR #9: `DittoHopper.rhp` with the `DittoReview` command, a docked review panel and a viewport HUD)
  and it was dropped, with `ReviewHub` and the Open Review component; the package holds the `.gha` alone again.
- **Review** component: the review panel as the component's body on the GH canvas (docs/mocks/v2-gh-panel.html).
  A → B, a PASS / FAIL / NO GATE / STALE verdict with the gate's first reason and Ok, the summary, filter chips,
  Changes (Needs a look, Table events, In scope) and Unchanged tabs, rows with tick boxes, flags and layers, the
  focused row's card (from → to, why, matched by, Zoom to, Select in Rhino, Tick), ticked progress and ▲ ▼.
  Resizable by its grip, scrolls with its own scrollbar, a summary below 60% canvas zoom. Inputs Result, Scope (a
  re-diff of the same snapshots for this review only) and Gate; outputs Changes (the ticked rows, or the visible
  rows, as a result Diff Filter takes), Focus and Ok (gate passes, every needs-a-look row ticked, not stale). The
  preview draws the focused row bold with A's version dashed. Ticks, size, chips, tab and focus are saved in the .gh
  file; a tick clears when its change becomes a different one. Clicks expire only this component.
- Kept from v1a: Core's `Review` presentation model (groups, rows, chips, cards, unchanged layers), the gate,
  `Vocabulary`, `DiffIndex`, `Describe` and `LayerPatterns` in Core; `DiffRun`, `DiffScene` and `DocumentChanges`
  in `DittoHopper.Rhino`; Snapshot's live cache keyed by the document change count. New: Core's `ReviewChecklist`
  (ticks, chips, focus, Ok); `DiffSettings.ScopeGlobs`, several scope patterns (Review's Scope list, one per item).
- Review fixes before release: ticks acknowledge each object (or event) with a fingerprint of structured snapshot
  values, so an added object edited in place clears its tick and a Scope that splits a row keeps it; a True Ok held
  back expires by itself when live B changes or closes, and on load; one result per Review; a click on a row painted
  before a new result is ignored; corrupt saved state loads as defaults; an empty Result clears the verdict and
  preview; no preview while the preview is off; the panel's layout is cached and only visible rows are drawn. Row
  descriptions leave out the layer (it has its own column), and a shape edit reads "12 of 24 control points moved
  700 mm in Z" (`GeometryChange.Summary`; the card keeps the per-point list). The library version reads 0.2.0-beta.2.
- **Breaking: the diff is the panel.** Model Diff now runs the diff and is the review panel (new GUID); the earlier
  Model Diff (Added, Removed, Modified, Events, Result), the Review component and Assert Unchanged are removed, with
  their GUIDs retired. Model Diff takes A and B as Snapshots or `.3dm` paths, B empty for the open document, live
  (Snapshot's cache, watch and debounce, shared through `SnapshotSource`); Scope moved from Diff Settings to Model
  Diff; outputs Result, Changes, Focus, Ok and Pass (the gate alone, replacing Assert Unchanged). Diff Filter gains an
  Events output (the table events). Right-click → Compact gives a small card. The diff is matched again only for new
  snapshots or settings (`ModelDiff.Match`); a new Scope only re-flags (`ModelDiff.Flag`), a new Gate only re-checks
  it, and ticks, focus, chips, tabs and Compact never rerun it. None of 0.1.0-beta.1 or 0.2.0-beta.1 was published.
- **Breaking: no ticks for now.** Approval and sign-off of a review will be designed later, so the tick boxes, the
  Tick button, the "n of m ticked" progress, Core's `ReviewChecklist` (tick fingerprints, per-member
  acknowledgements) and the Ok output are removed. Pass is the one verdict: true when the gate passes and the diff is
  current, false when the gate fails or the diff is stale (as of the solution start), no data without a Gate; Model
  Diff's outputs are Result, Changes, Focus and Pass. Changes is the rows the chips show. The verdict line and the
  footer show "7 changes · 2 need a look"; Compact shows the verdict and the counts. Core's `PanelState` keeps the
  chips, tab and focus; the saved state is format 3, and an older format's ticks are ignored on read. The tick
  design is kept in design.md's "Later: approval / sign-off review" note (commit 165a13d).
- Review fixes, round 4: Pass is judged against the solution start's record of each document's change count, which
  documents were open and which one was the open one, so an edit made during the solution before a live B is read,
  a document switch, or a held B's document disposed mid-solution never gives a verdict the start's model wouldn't
  (the result is STALE, and a follow-up solution diffs again). A connected A or B with no model is an error naming
  it, never a fallback to the open document. The document watches end when A clears (also with the solver off) and
  never start while the definition is unloaded; pending refreshes check again before acting. Files are versioned by
  a content hash (`FileVersions`, hashed only when a check is due), and the solution-start check expires a result
  whose file changed. The live refresh waits for a 400 ms pause after the last edit, not the first. The Compact
  card's verdict has the gate's reasons as its tooltip, and the names outside the card sit on a canvas-coloured
  pill so wires don't strike them through.
- Review fixes, round 5 (and a scoping decision): files follow Grasshopper's file semantics, and the live document
  keeps the full guarantee. Content hashing is gone: a file's version is its length and last write time. Folder
  watchers (`FileWatch`) are shared per folder by the components that read files there, released with the last of
  them (unloaded or removed), retired by an error until re-armed, and their events are marshalled to the UI thread. A
  Snapshot of a file gets the same solution-start check as a path in Model Diff, and a file that changed between the
  solution start and its read makes the result stale. Document tracking starts when DittoHopper loads or its first
  component is added, so the first live solution counts edits too. The card turns STALE at once when another
  document becomes the open one.
- Review fixes, round 6: a pasted (or inserted) Model Diff or Snapshot listens to its new definition's solution start
  and end (`MovedBetweenDocuments`), and a live B in a solution without a start record fails closed. A Snapshot's
  stale file read travels on its snapshot to Model Diff. A missing file stays watched and checked, and is read again
  when it comes back. `DocumentChanges` forgets documents that are gone. The switch test now checks that the
  active-document event is heard.
- Review fixes, round 7: the stale-read flag on Snapshot's output is removed (it could keep a held snapshot stale
  forever, and a script round-trip dropped it). A file that changes during a solution is picked up by Snapshot's
  automatic follow-up re-read; that solution's verdict may reflect the newer file. Follow-ups are bounded: each is
  tied to its cause and never asked for twice for the same one, so solutions with nothing changing schedule nothing.
- Review fixes, round 8: cause keys were both too strict (a repeated document version or restored timestamp
  suppressed a needed follow-up) and too loose (a path's casing alternating defeated them). They are replaced by a
  structural rule: follow-ups never chain. A solve that a component's own follow-up started asks for no further one;
  any other solve may. Changes during a follow-up are caught by the document watch, the folder watcher and the
  solution-start check.
- Privacy: a plain test checks that the shipped assemblies reference no networking, never read the user's or
  machine's name and start no process. The README says DittoHopper works offline with no telemetry.
- v3a, version 0.3.0-beta.1: **authoring models as files, with the diff as the check.**
  - **The Model type** (`DittoHopper.Rhino.Model`): an immutable whole `.3dm` in memory (objects, layers,
    block definitions, materials, linetypes, dimension styles, groups, hatch patterns, document user text, units and
    tolerances). It has copy-on-write entries (`Edit()` shares every entry it doesn't replace), and `File3dm` is used
    only to read and write. It carries the base source's other tables (named construction planes, notes, the earth
    anchor, page settings) and lists what it can't carry as warnings. It records provenance (each file's path and
    `FileVersion`, or a live document and its change count). Its snapshot is derived lazily, once, and each entry
    caches its own hash, so a filtered or edited Model hashes only what changed. Name-based UUIDs (`NameUuid`,
    version 5) are used for anything DittoHopper creates.
  - **One file cache** (`ModelFiles`), keyed by path and `FileVersion`, shared by Open Model, Model Diff's paths and
    Write Model's file on disk: each file version is read once.
  - **Open Model** (Source, Saved → Model) and **Filter Model** (Model, Layers → Model), on a new Model panel.
  - **Model Diff** takes Models on A and B; B empty keeps v2's live path.
  - **Write Model** (Model, Path, Settings, Scope, Gate, Run, Backup, Version → Result, Paths, Written):
    - Its frameless body is the review against the file on disk: one row per file (new file, no change and
      skipped, or the counts), and a file expands into the full review panel. The Write button is in the body.
    - Skipping is decided by an exact fingerprint of the file the writer would build, as opennurbs serialises
      every entry, never by the tolerant diff: when in doubt, a file is written. A file holding SubD is rewritten
      every time.
    - Each file is staged beside its target in a file created exclusively, and every target is checked again once
      all are staged and just before its swap. A new target is moved in only if nothing appeared there; an existing
      one is replaced only if its version still matches. Backup keeps the old file under a name that overwrites
      nothing (`name.bak.3dm`, `name.bak-2.3dm`…); a failed replace says where each file is. Version is 8 or 7.
    - A file that changed on disk since the review, is open in Rhino, has a lock file beside it, or is held by another
      program is not written.
    - Writes happen on Rhino's UI thread once every solution has ended, nested ones included, and only for the plan
      the click saw. (Run and Write on every change were built and then removed before release: see rounds 11 and 13.)
    - A live document's Model is checked again just before writing, settings included.
    - Path templates take `{File}`, `{Name}` and `{Index}`. A token value that isn't one file name, and a partly
      qualified path, are errors. Paths are compared canonically (8.3 names, links, case).
    - A written file carries no author name and no local path.
  - **Breaking:** Snapshot is replaced by Open Model (and Filter Model for its Layers). Snapshot stays registered with
    its GUID and inputs, hidden and obsolete, and now outputs a Model with v2's exact layer projection, so v2
    definitions open and solve. The "Model Snapshot" wire type is gone. A relative path with an unsaved `.gh` file is
    now an error on every path input.
  - Carried besides the tables: a file's lights, render settings, the preview image, named construction planes, notes
    and the earth anchor.
  - Sol's second review (round 2) tightened the write:
    - the file replaced is the one the review saw: each existing target is opened exclusively, its version read
      through that handle, and renamed through it to a recovery name; the new file moves in without replacing,
      and the old one becomes the backup without replacing. `ReplaceFile` is gone;
    - every write is all or nothing until its first replacement; a later failure stops it and says which
      files were written;
    - a queued write is dropped when its definition, component, inputs or open document changed, when
      auto-write was turned off, or after 10 s, never run late;
    - paths: extended paths and names ending in a dot or space are errors; files are compared by Windows
      file identity (a `\\localhost\C$` alias is the same file);
    - the writer keeps geometry user text on points, text and block members, block definitions' user text
      at every level and each light's layer; whatever else it can't keep is found by reading the built file
      back and listed before Write; a file is skipped only when, read as it is, it equals the file the
      write would make in the chosen version;
    - the fingerprint normaliser parses only known framing (payloads stay byte for byte); fingerprints are
      immutable; a settings-only change says "settings changed".
  - Sol's third review (round 3), under a stated threat model (ordinary concurrent saves, crashes, power loss, our
    own bugs; not a hostile local process):
    - staging files are held by handle from creation and published or discarded through it, never by path;
    - a replaced file keeps the original's access rules (or isn't replaced), its owner where permitted, and its
      alternate data streams;
    - every target stays locked for the whole write, and absent ones are checked again before the first
      replacement; each queued write's deadline is checked just before it runs;
    - the fingerprint takes named views, embedded files, render content and plug-in data; named views are
      carried; what the file on disk has that the write removes is listed;
    - every file setting is carried and checked; a Model in custom units is never written (RhinoCommon can't
      write their scale);
    - no exception leaves a commit without an outcome;
    - a drive that can't confirm file identity is noted on the row, and auto-write leaves its files alone; a
      version-only change says "file version changes".
  - Sol's fourth review (round 4): custom page units block the write too; the current layer is read, carried and
    checked, with every ModelSettings field covered by a check; a live Model's commit-time check compares the whole
    fingerprint; absent targets are reserved with held placeholders, so a concurrent save can't split a write; any
    exception ends in an outcome; stream flush failures stop the write.
  - Sol's fifth review (round 5): the progress journal of rounds 2 to 4 is gone. The side files' fixed names
    (`X.3dm.dittohopper-staging`, `X.3dm.dittohopper-original`) and the placeholder's exact marker content are the
    record; a target with any of them beside it is refused, its row says what happened, and Clean up deletes the
    write's own staging file and placeholder or moves an original back to a missing target (it never deletes an
    original). An exception right after the move aside puts the original back; a failed publish leaves no
    placeholder. The live check compares the source document with the source as captured (a filtered Model of an
    unchanged document is written). SubD is normalised wherever it appears, so a file with SubD is skipped when
    unchanged. Before Rhino 8.36 the current layer is a listed loss.
  - Sol's sixth review (round 6): Clean up never deletes for good: it sends what it removes to the Recycle Bin (no
    dialog), or leaves it in place where a drive has none; a recovered target isn't auto-written until a press of
    Write; the SubD mask stays in the SubD's own geometry data (user data untouched) and clears exactly the bytes that
    differ; the placeholder is prepared beside the target and renamed into place; an unexpected exception at a new
    file's publish releases its placeholder; a write recaptures each live document once.
  - Sol's seventh review (round 7): Clean up deletes nothing and no longer uses the Recycle Bin: it moves each
    leftover into `.dittohopper-recovered` beside the target through an exclusive handle on the file it verified (so
    another program's save is never moved), and says where; a recovered target stays manual-only when the definition
    is saved and reopened; the SubD mask runs only on a SubD that parses as the known layout with its CRCs checked
    (anything malformed is compared raw); a placeholder is owned from creation, so a full disk leaves nothing held; an
    empty folder a failed write made is removed.
  - Sol's eighth review (round 8): a recovered target is saved relative to the .gh file when inside its folder, so a
    renamed project folder keeps it manual-only, and a saved exclusion that matches no target keeps auto-write off
    (with a remark naming it) until a press of Write or Run; every SubD child chunk's CRC is checked before masking;
    folders are created one level at a time and only those this write made (checked by identity) are removed; a
    rolled-back reservation Windows won't delete is named, with its path and error.
  - Sol's ninth review (round 9): the per-target exclusion is gone; an interrupted write, a row in an interrupted
    state or Clean up switches the component's own Write on every change off (undoable, with a remark), which holds
    through saving, reopening and moving the definition; each new folder is created and held in one call; a
    reservation's path is tracked across its rename into place.
  - Sol's tenth review (round 10): the auto-write lockout lives on disk, as a marker in `.dittohopper-recovered` beside
    each recovered target (written before Clean up moves anything), refused by every automatic write when queued and
    when run, whatever the definition says; the component's switch-off has no undo record; switching auto-write on
    removes the markers of its targets (verified through the handle); a legacy ManualOnly reads as auto-write off;
    folder handles always close, even if their removal throws.
  - Sol's eleventh review (round 11): **Write on every change is removed from v3a** (coordinator decision): rounds 8
    to 11 showed that keeping a recovered original safe from automatic writes needs cross-session locking. Writes
    happen only on a press of Write or Run. A definition saved with it on, or with round 7/8's exclusions, opens with
    a remark and writes nothing by itself. Clean up leaves a side file another write still holds ("in use by another
    write").
  - Sol's twelfth review (round 12): a solution started by Undo or Redo never fires Run (a connected toggle restored
    to True isn't a press; its value is the next edge's baseline); Run's five-a-minute pause is latched until a press
    of Write for the file, which clears it and its history.
  - Sol's thirteenth review (round 13): **the Run input is removed from v3a** (coordinator decision): a file is
    written only by a click on Write. Run's loop guard and the Undo/Redo suppression went with it. A definition saved
    with a Run input loads without error (Backup and Version keep their values), ignores it, and says so.
  - Limits found in RhinoCommon 8 (see design.md, "v3a as built"), each listed on the file it affects before Write:
    - `File3dm.AllViews` shares one table with `AllNamedViews` and, read first, empties both, so model views aren't
      carried and a file on disk is marked "not checked" for them; named views are carried.
    - Custom units' name and scale (model or page) can't be written, so such a Model isn't written.
    - Text is written as plain text with its font, bold and italic, since `File3dm` has no way to add a `TextEntity`.
    - An open document's lights can't be written.
    - Render content, embedded files and other plug-ins' document data can't be carried, in the Model or in the file
      the write would replace.
- v3b, version 0.3.0-beta.2: **Split Model, Merge Models and the tally check.** Both build Models in memory only:
  nothing reaches disk until Write Model's Write button is clicked.
  - **Merge Models** (Models, Prefix → Model, Report), on the Model panel. Models merge in list order; the first is
    the base, whose settings, current layer and carried tables win. Prefix (none by default; one for all, or one per
    model) puts text before each top-level layer, with `{File}`, `{Name}` and `{Index}`; `{File}::` nests a model's
    layers under a layer named after its file, made with an id from its path. Same-named layers (the full path after
    the prefix), block definitions (nested first), materials, linetypes, dimension styles and hatch patterns merge
    when identical and are otherwise renamed `Name (file)` (then `(file 2)`, or `(2)` without a file), with what uses
    them following; groups are never merged. A layer's visible, locked and expanded state is working state: the
    earlier model's wins and the Report says so. Document user text keeps the base's value. Object ids two models
    share (one template) get name-based ids for the later object; so do table ids taken under another name. A model
    in other units is scaled about the origin into the base's (geometry, block definitions once and their placements,
    hatch patterns, dimension styles, and every annotation override), with a warning; linetype dash lengths aren't
    scaled and are listed as losses. Named views and named construction planes merge into
    the base's carried tables; another model's notes and lights are listed as lost. The Report travels on the Model,
    and Write Model's rows show it.
  - **Split Model** (Model and the rule's inputs → Models, Names, Leftovers), on the Model panel. Rules from the
    right-click menu, saved in the `.gh` file and undoable: named layer patterns (the default: Names, and a Patterns
    tree with one branch per name, one pattern per item; the first match wins; commas are part of names), top-level
    layer, layer depth N, a user-text key. Objects that match no part are an error: no Models and no Names go out,
    the error lists them by layer with counts (largest first, 12 shown) and suggests a catch-all part (`rest` ← `*`),
    and names a leftover layer whose sublayers a pattern matches. Each part shares the whole's entries (ids kept) and
    carries the layers its objects and their block definitions use with their parents, the definitions it uses at any
    depth, and the materials, linetypes and groups they need; a group split across parts is in each, with a warning; a
    definition no part uses is remarked.
  - **The tally**: two or more Models (or paths) on Model Diff's B make a tally of A (the whole) against them (the
    parts), one verdict per component. A part Split Model or Merge Models made from this whole is matched by its
    recorded provenance (the whole's id of each of its objects and table entries, every reassignment included); a
    part without it (read from a file) by the certain passes only, and any pairing the evidence disagrees about (a
    GUID one way, the geometry another) is **ambiguous**, a failure. An instance is changed when a definition it uses,
    its own or a nested one, changed. The panel
    shows TALLY PASS or TALLY FAIL with the first reason, chips for Missing, In two parts, Extra, Changed, Ambiguous and Events
    (objects counted), the rows grouped by kind, layer and part, an Accounted tab per part, and the focused row drawn.
    Pass is always set: every object of the whole in exactly one part, none extra, none changed, none ambiguous, and
    False when any live document the whole or a part came from has changed since. A Gate limits it to
    layers; Scope isn't used. Diff Filter takes the kinds `missing`, `doubled`, `extra`, `changed` and `ambiguous`;
    Diff Preview draws missing red, extra green, doubled, changed and ambiguous amber.
  - Fixed after review (Sol, PR #13 at 9eff4dc), each with its repro as a test that fails with the fix undone:
    1. a tally passed an object moved to another existing layer (the tables were re-mapped by a vote of the paired
       objects): provenance decides now, and the vote is gone;
    2. a duplicate moved into a missing object's place stood in for it: provenance, and an ambiguous pairing fails;
    3. an edit inside a placed block's own definition passed: its instances are changed;
    4. a custom hatch pattern replaced at the same index passed (patterns read from a file report index -1): a Model
       carries each pattern's index, used by snapshots, fingerprints, Merge and the writer;
    5. a stale tally kept Pass True: Model Diff watches every live source of a tally;
    6. same-named layers merged though their user text differed: every table entry is compared whole, after mapping,
       with only its identity (and a layer's working state) set aside;
    7. Split dropped dimension styles' arrow blocks and Merge didn't re-point them: carried and remapped, with leader
       and centre mark arrows (every id-valued reference audited: design.md);
    8. merging a merge again could reuse a generated id: a counter retries until the id is free;
    9. a re-pointed instance lost its user dictionary: kept, and other plug-in data is listed as lost;
    10. named construction planes and block members' text heights weren't converted between units: converted; a
        named view from other units is left out and listed, as are annotation length overrides (every carried length
        audited: design.md);
    11. a tighter tolerance in the same units wasn't warned: it is.
  - Fixed after Sol's second review (at 7487bfd), each with its repro as a test that fails with the fix undone. The
    tally passes only on positive verification: what it can't verify fails it, with a reason.
    1. a merge of two open documents tallied True after the second changed: a Model's snapshot lists every live
       document it came from, and Model Diff watches and checks each;
    2. a name pairing hid a template's GUID after a round trip through disk: name pairings are evidence, apart from a
       `diff:uid`, and one the GUID or geometry contradicts is ambiguous (every heuristic pass audited: design.md);
    3. a block member edit passed when the whole and a part had other tolerances: one that can't be verified is
       "can't verify block X" (round 3 replaced the comparison on a common grid: below);
    4. same-named definitions merged though their own user data differed: compared whole now, identity aside; the
       writer carries a definition's user dictionary;
    5. a block member leader's arrow block didn't follow the merge when listed after its definition: member
       annotations are remapped once every definition and style is in;
    6. restyling a block member dropped its scaled text height override: every override is captured, scaled and set
       again (length overrides are scaled now, not listed);
    7. a Model merged with itself shared one provenance map on the tally: keyed by occurrence.
  - Fixed after Sol's third review (at 9819a4a), each with its repro as a test that fails with the fix undone:
    - no geometric verifier (coordinator decision): round 2's comparison on a common grid passed a 0.98 mm move, a
      nested placement scaled ×1000 and a swap of members' layers. Across tolerances or units, a block definition is
      verified only byte for byte; otherwise "can't verify block X (different tolerance or units)", and the tally
      fails (a known limit for cross-unit merges with blocks);
    - a definition's own id was set aside by replacing its bytes everywhere, so a dictionary entry holding the id
      matched another's: only the id field the layout puts it in is cleared now, or the definitions differ;
    - an annotation's tolerance override was written unconverted, unlisted: every length an annotation overrides is
      set from the original's value and units, read back, and any mismatch listed.
  - Fixed after Sol's fourth review (at 14ffe9d), each with its repro as a test that fails with the fix undone:
    - a layer swap inside a nested definition passed across grids when the part's layer table was reordered (the
      layer index in the bytes stayed the same): index-valued fields are references now, resolved and compared
      through the tally's table maps, never bytes;
    - a disposed file snapshot kept its copies of definition members' attributes: disposed with it;
    - the own-id locator accepted an unrecognised chunk layout: every chunk type and version is required as
      measured, or the definitions differ.
  - Fixed after Sol's fifth review (at 49177d2), each with its repro as a test that fails with the fix undone: built-in
    hatch patterns (Solid against Hatch1) and system linetypes (Continuous against ByParent) compared alike across
    grids, each resolved to one placeholder; every reference is now an entry, a special index compared as itself, or
    unresolved (never verified), with an annotation's font resolved by name and a clipping plane never verified across
    grids (design.md lists the audit). The own-id locator requires version 1.0 exactly.
  - Fixed after Sol's sixth review (at 8bf74be), each with its repro as a test that fails with the fix undone: a
    block's clipping plane participation was checked after normalising it into a Brep (which has none), so a list
    pointing at another layer passed across grids: checked as read now; a member annotation's font was read without
    its parent style, so a style changing Arial to Courier New passed: its effective style (parent and overrides) is
    compared whole, font included.
  - **Breaking:** several items on Model Diff's B are a tally, not "the first, with a warning" (several on A are still
    the first, with a warning).
  - **Fixed in the writer:** v3a passed a text's face name ("Regular") as its font to `AddText`, which made a style
    for a font of that name; the clean-up deleted it, and text came back at the default height, unlisted. It now
    passes the font's name, and the audit compares each text's words, height, plane and style (a text whose style
    RhinoCommon can't keep is listed).
  - v3a follow-ups: Write Model reads a definition saved in an earlier input layout (Run, Backup, Version; Run, Version;
    Run alone) by name, with defaults for absent inputs and Run dropped with its wire; an Undo or Redo drops a Write
    click still queued, even with the plan unchanged.
  - Limits (see design.md, "v3b as built"): with a prefix, a layer two parts share (the one their definitions'
    members sit on) becomes one layer per part, so a diff of the merge against the original shows block content
    changes for the definitions on the later copy (a tally passes); a tally can't confirm text and hatches scaled from
    other units (the geometry ladder doesn't measure them): they show as changed.
- Review hierarchy, version 0.3.0-beta.3: **Model Diff's panel keeps model changes apart from object changes, and
  isolates a row in the viewport** (the owner's requests after trying 0.3.0-beta.2; docs/mocks/v3-review-hierarchy.html).
  - The Changes tab has two collapsible sections. **Model**: layer, block, material, linetype and group changes and the
    document, in sub-groups (only those with rows). **Objects**: *Geometry* (added, removed, placement, shape, block
    swap, fuzzy pairing) and *Attributes* (layer, name, colour, material, linetype, print width, display order, user
    text, groups). "Needs a look" is no longer a group: flagged rows sort first in their sub-group with their flag tags;
    the Needs a look chip still filters them and the verdict still says "N need a look". The Events chip is now
    **Model** and hides the Model section. A tally keeps its own groups under Objects and its table events under Model.
  - **By change / By object** in the Objects header (saved): one row per change set, or one row per object with its
    changes joined (under Geometry if any of them is one, else *Attributes only*). By change, user text is one row per
    key ("User text · status", changed on 5 objects) that expands to a child row per value change, each focusable and
    isolatable. An edited block definition is one Model row that expands to its instances; an instance whose only
    difference comes through that definition is no longer listed under Objects.
  - **Isolate**: double-click a row (or the card's Isolate) to draw it bold and fade everything else; double-click again
    or press Esc to exit. Zoom moves to the card's **Zoom (Z)** button and the Z key. Keys act after a click in the
    panel, until a click elsewhere on the canvas.
  - **Viewport**: Model Diff's preview now draws every row the chips and the sections let through, in the status
    colours (removed objects as their red ghost), the focused or isolated row bold with A's dashed ghost. The drawing is
    built once per change of what is shown, never per frame. The dashed **Unchanged** chip is a toggle (off by default,
    saved): it draws the unchanged objects in slate as context, faded while isolating.
  - **Document user text and notes** are read from files, Models and the live document and diffed (a known gap: Model
    Diff didn't report them): user text key by key, the notes as text with a line diff in the card, under Model ›
    Document. They never fail a gate.
  - **Layer visibility and lock** are tagged *ignorable* and never fail a gate; `visibility` and `lock` join Diff
    Settings' Ignore (compared by default). The golden results gain the two toggles.
  - Saved state: Model Diff's format 4 adds the grouping and the Unchanged chip, Write Model's format 2 the grouping;
    older formats read as By change with the chip off. Collapsed sections, expanded rows and isolation aren't saved.
  - Unchanged: Diff Preview, Compact, matching and comparing. Limits: objects' own visibility and lock aren't compared;
    named views, styles and material contents are out of scope for the document; Write Model has no preview, so a
    double-click there focuses and zooms as before.
  - Fixed after Sol's first review of PR #15 (at 456c7c6):
    - every member of a block instance is drawn (only the first was): each row's batch of items claims its objects;
    - the chips filter the change sets under a row, so Needs a look off keeps a user-text key's unflagged value changes
      in the list, the viewport and Changes (each key's children are split by whether they need a look);
    - an edited block's row and its instances carry the flags of the instance changes it causes (a locked layer);
    - the drawing's caches are keyed by the output units as well as the result;
    - a focused row hidden by a chip or a collapsed section gets no overlay, and a hidden isolated row ends isolation;
    - By change / By object moves the focus to the row holding the same object, and solves only when Focus changes;
    - user-text child rows are focused by a length-prefixed id (separators in keys and values no longer collide);
    - the document's user-text card lists every key;
    - isolating fades the whole view, Rhino's own objects included, through a display conduit's translucent wash (the
      document is never touched); the isolated row is drawn on top.
  - Fixed after Sol's second review (at f014b92), by simplifying:
    - one source of truth for what a row shows: `PanelState.ShownObjects`, used by the list (a child that shows nothing
      is neither laid out nor clickable), the viewport, the bold and isolated drawing, Zoom and Focus; a row with
      nothing shown can't be isolated (a document change included);
    - one isolation at a time across every Model Diff: one conduit and one owner, started only by an isolate click and
      ended by Esc, a second double-click, the row hidden, removal, A cleared, the preview off, the definition unloaded,
      closed or read again, or the Rhino document closed or disposed; eligibility is checked each frame against the
      cached isolated items; the conduit gets them before painting and keeps the depth state with push and pop;
    - a grouping switch maps an Objects row only to Objects rows, and a reflagged user-text child keeps its focus.
  - Reworked after Sol's third review (at e18149d), coordinator decision: isolation is view state (`Isolating`, beside
    the focus; the isolated row is always the focused row, and ▲ ▼ step through rows while isolated), and the wash is a
    pure function of it, checked every frame from cached data (the latest isolator, isolating, its preview drawing, a
    bold item for the focused row, the view's document the scene's and alive). Every transition-driven clear is gone:
    when a condition stops holding the wash doesn't paint, and it comes back when it holds again. The panel's
    "isolated" tag shows only when the isolation can draw. Also: a row's items are built from its shown pairs by side
    and id (crossed GUIDs no longer draw a hidden pair); the scene and its key are published together after a
    successful build; the grouping switch compares what the focus shows; a rescoped user-text child keeps the object
    it was on; Select in Rhino uses what the row shows; `ShownObjects` is memoized (17.6 MB → 0.8 MB, then 0.4 MB, per
    pass over 10,000 rows).
  - Fixed after Sol's fourth review (at fbcb14a): the wash paints in a viewport only if Grasshopper drew Model Diff's
    preview there in the same frame (a per-viewport flag cleared at PreDrawObjects and set in DrawViewportWires;
    Grasshopper draws previews in PreDrawTransparentObjects, before DrawForeground), so whatever stops Grasshopper
    previewing (a disabled definition, a closed editor, a hidden component) stops the wash; a child row
    shows only while its parent is expanded, and its twisty redraws the views; the grouping switch prefers rows that
    show the focused object; a double-click on another row while isolating isolates that row (decided from the focus
    before the gesture); Write Model's Zoom frames what the row shows.
  - Fixed after Sol's fifth review (at 923705d): a double-click completes against the row its first press landed on
    (the second press, Clicks 2, is consumed), so a repaint between the presses can't swallow it; any other press starts
    a new gesture, so an earlier single click no longer leaks into the next double-click.
  - Fixed after Sol's confirmation (at 881a9af): only a first press on a row arms a double-click, and only its own second
    press (Clicks 2, the same canvas, within the double-click time) completes it, so a double-click that never came, or
    one begun on a twisty or another component, can't isolate a row later.
  - Fixed after Sol's next confirmation (at 791029e): no clock; a double-click belongs to the recorded row only by place
    (Windows' double-click rectangle around its first press, on the same canvas), so slow handling between the presses
    no longer rejects it, and a double-click elsewhere never completes an earlier row's.
  - Fixed after Sol's next confirmation (at 02b885c): the gesture follows the canvas's mouse releases instead of a place;
    the release after a press that went to another component, or the pair's own second release, ends it, and the
    double-click completes wherever it is released over the panel.
  - Fixed after Sol's next confirmation (at 142b1a1): a capture lost with the left button held ends the gesture, only a
    left double-click completes it, and a removed panel (Model Diff or Write Model) stops listening to the canvas. A
    test drives the canvas's own MouseUp and MouseCaptureChanged events.
  - Fixed after Sol's next confirmation (at 0aac85e): a lost capture ends the gesture unless it is waiting between its
    presses (no button-state read), and the canvas's DocumentChanged stops the panel listening at once, so switching
    away and back forgets a pending double-click.
  - Fixed after Sol's next confirmation (at a76b7e0): the document switch is judged by the event's new document, so a
    switch made inside another (a solution end switching back) still forgets the gesture.
- Fix pack, version 0.3.0-beta.4 (the owner's four fixes after trying the 0.3.0-beta.3 samples), each with a test that
  fails with the fix undone:
  - **Write settles.** After a merge with an open mesh (the sample kit's site.3dm terrain), every click on Write rewrote
    the file ("read back it differs from the Model (a round-trip loss): no reviewable change; 1 object differs").
    Cause: Write Model took the merged Model's fingerprint, then the tally's snapshot asked the shared mesh whether it is
    closed, a derived flag opennurbs caches and serialises, so each write carried a flag the fingerprint didn't. The
    fingerprint now settles a mesh's closed flag as it does bounding boxes and a Brep's solid flag; every geometry kind was
    checked, and only this flag moved. Merge → Write → Write again skips the file: its bytes and modified time stay.
  - **Text is warned only when it loses formatting.** "N text objects are written as plain text" was on every file with
    text. The write's audit now compares each text as read back by what it shows (rich text, justification, mask and
    frame, wrapping, rotation) and lists only those that lose something; plain text written as plain text isn't listed.
  - **A `{File}::` prefix no longer warns about layer ids.** A template's layer (the same path and id in each file)
    under a prefix is a layer of its own with a new id, as expected: one Report line for the merge says how many. An id
    an earlier model has at another path is still a warning naming each layer.
  - **The tally's renames read old → new.** A part a merge was made from is the older side, so its events read part →
    whole ("Layer renamed: Annotation → Annotation (facade)"); before, a merge's rows read backwards. Split parts and
    parts without provenance read whole → part, as before.
  - Fixed after Sol's review of PR #16 (at 2bbf7b0), each with its repro as a test that fails with the fix undone:
    1. text could lose what it shows unlisted (an InView text written InPlane, a dimension scale of 5 written as 1): the
       audit compares every public property of the text and its effective dimension style whole, identity aside; any
       difference is a formatting loss;
    2. one layer id on Walls, then Slabs, then Walls again under a prefix counted the third as a template match: every
       path an id was seen at is kept, and only an id seen at one path is expected;
    3. a .3dm path on a tally's B could inherit a merge's provenance through the file cache (its events read part →
       whole, and a template id passed that a fresh read fails as ambiguous): only a wired Model carries provenance,
       repeated Models count among wired ones, and the tally cache is keyed by each input's kind;
    4. a merge was quadratic in layers (two files of 4,000: 5.1 s): each model's layer paths are built once (79 ms);
    5. a mesh's manifold flag and solid orientation are cached and serialised too: settled with its closed flag;
    6. a text's user data and attributes skipped the audit: compared as any object's are;
    7. a merge's tally turned every event round, a document user text too: only renames and moves.
  - Fixed after Sol's second review of PR #16 (at 5df5447), each with its repro as a test that fails with the fix undone:
    - reading a Model changed its shared geometry (a tally set an open mesh's closed flag, and Breps, SubD and point
      clouds moved too): a Model's snapshot, and so the diff, the tally and the drawing, work on a private copy per
      entry, block members included (a snapshot of 2,985 objects: about 140 ms against 110 ms, about 10 MB more);
    - a text's fonts were compared by their type alone (Arial and Times New Roman alike): by every field now, and a value
      that can't be compared exactly is unverifiable, a loss (a text in a font the Model has no style for, which the
      writer writes in Arial, is now listed);
    - a text's user data was taken from its serialization leniently (two different suffixes compared alike): only the
      exact layout opennurbs writes is taken apart, anything else is compared whole.
  - Fixed after Sol's third review of PR #16 (at fe42e24), each with a test that fails with the fix undone. One test now
    holds the invariant that nothing changes an input Model (fingerprints, losses, Write Model's review, Merge, Split,
    Filter, tallies, a review and its drawing, over every geometry kind and blocks of SubD, mesh, Brep and text):
    - Merge's block comparison settled the inputs' SubD members: a SubD is serialised from a settled copy;
    - the writer and Merge attached empty user dictionaries to clean definitions and instances (a clean instance
      pointed at a deduplicated definition then reported lost plug-in data): dictionaries are read without attaching;
    - a block member was copied per snapshot: each entry keeps one private copy, shared by every snapshot;
    - a tally's provenance built snapshots of merge inputs nobody wired: inputs are matched by reference;
    - the user data extractor accepted any end-chunk value and class-id length: only 0 and 20 bytes;
    - a text value in a struct other than RhinoCommon's planes, points, vectors and intervals was compared by its
      properties (two Vector2 alike): unverifiable now.
  - Fixed after Sol's fourth review of PR #16 (at c6838e2), each with a test that fails with the fix undone:
    - Merge could lose another plug-in's user data silently: an instance it rebuilt had its user dictionary's entries
      copied into Rhino's own (a subclass with an extra field lost it and its type, and with both kinds attached Rhino's
      keys went), and nothing was listed. RhinoCommon's own copy (`UserData.Copy`) is used, and the copy is verified
      piece by piece as serialised, or the instance is listed. The writer carries Rhino's own dictionary type exactly,
      and a definition's other user data, which RhinoCommon leaves out of its serialization, is audited item by item.
      The test's plug-in user data lives in a test-only assembly (DittoHopper.TestUserData), registered as Rhino
      registers a plug-in's types;
    - two snapshots built at once could measure the same entry's copy together: measured under the entry's lock;
    - the read-only test checks every Model an operation is given after each operation, results included, with
      materials, linetypes, named views, document user text and definitions' user text in its fixture;
    - the user data extractor accepted class data too short for its CRC: at least 4 bytes.
  - Fixed after Sol's fifth review of PR #16 (at cbfae0d), each with a test that fails with the fix undone, by one rule:
    Merge treats user data as the same only when every piece on each side is covered by serialised bytes that match.
    - two otherwise identical definitions, the later holding another plug-in's data its serialization leaves out, were
      merged into one with nothing listed: they stay apart, renamed and reported, and the tally lists the rename;
    - an instance Merge rebuilt holding a piece never written (its copy forgot its stamp) was certified kept: listed,
      naming the piece's type; table entries follow the rule too;
    - Rhino's own user text and dictionary on an instance or definition were listed as "can't be written exactly" (a copy
      reversed their order): only the order of top-level user data is made canonical, the class data compared as is;
    - two diffs or tallies called at once could read the same shared geometry together: one runs at a time;
    - the read-only test compares the union of keys before and after each operation.
  - Fixed after Sol's sixth review of PR #16 (at e0b670e), each with a test that fails with the fix undone, with the rule in
    one helper (`ModelFingerprint.Verified`): each piece of the original's user data accounted for by a chunk of its own
    in the original's bytes, checked before any copy, and the copy carrying exactly those chunks.
    - a count of chunks could be fooled (one piece's chunk twice standing in for another's): each chunk's header gives
      its user data id; the ids must be distinct and held by the object, and a piece that declines to be written is
      never covered;
    - a block member and a table entry were checked on the merge's copy, which had reset an unwritten piece: checked as
      their model holds them;
    - the one-at-a-time lock could deadlock: a call made while another runs fails at once instead;
    - a layer with a material was renamed when a file was merged with itself: the earlier layer's references come from
      its own entry;
    - definitions differing only in the order their user data was attached were renamed: compared in a canonical order;
    - a rebuilt instance's loss named every kind of its user data: only the kinds that failed.
- Nest Layers and picked objects, version 0.3.0-beta.5 (the owner's request: "I grab objects from Rhino and I want to be
  able to put them under a new parent layer when exported"):
  - **Filter Model's Objects** (optional): keeps only the objects picked in Rhino (a Model Object parameter), or given
    as referenced geometry, ids or id text, with the layers they need and their parents, their block definitions,
    materials, linetypes and groups. With Layers too, an object must match both. Ids not in the Model are one warning
    (count and the first three); connected but empty is an error with nothing out. The same picks reuse the cached Model.
  - **Nest Layers** (Model, Parent, Layers → Model, Report): moves top-level layers under a parent layer path
    (`Issue-A`, `Issue-A::Consultant`, Merge's tokens), in memory. It is Merge Models' prefix pass on one model: moved
    layers keep their ids, sublayers, colours, materials and print settings, so a diff reads them as moved; a parent
    that isn't there gets an id from its path (the same on every run), one that is there is used; a clash merges when
    identical and is renamed `Name (file)` and reported when not. Layers picks which top-level layers move. Merge
    Models' own behaviour is unchanged.
  - Fixed after the review of 5c826c4, each with a test: picks that keep nothing (every id deleted, the empty id, or
    none on the matching layers) are an error with nothing out, so Write Model can't overwrite an export with an empty
    file; a parent's id comes from its path without case; a new parent never takes an id one of the input's layers has;
    the current layer follows a layer merged into an identical one.
  - Fixed after the review of 4a632c7, each with a test: a Parent level starting or ending with ':' is an error (it
    reads two ways in a layer path, Issue:::Walls; it moved the ':' into the child's name, review of 9cff806); picks excluded by Layers name Layers as the input to change, not
    the picks; a Model Merge Models or Nest Layers made lists that operation's Report lines before its inputs', so Write
    Model's notes show the nest summary after a prefixed merge.
  - Write Model's notes lead with Nest Layers' summary ("2 layers nested under Issue-A: Facade → Issue-A::Facade, …");
    the review's layer rows already read "Layer Facade moved from top level to Issue-A" and are unchanged.
- Beside the other Hopper plug-ins, each with a test that fails with the fix undone:
  - Model Diff's Esc and Z left alone while HopperDraw is drawing, and when another plug-in (HopperGroup) already took
    the key;
  - the isolate wash goes under Conduit+'s cards also when they were shown after the session's first isolation (they were
    washed out from then on);
  - a click on Write made during a solution is dropped, as a queued one is, when its definition is unloaded before
    the solution ends or, for a Model of the open Rhino document, another document becomes the open one (a write of
    file Models doesn't depend on it); a queued write that throws no longer loses the others.
  - Tests only: a queued write across a canvas switch, and user text, dictionaries and another plug-in's user data on
    meshes, SubDs and Breps through Merge, Write and a reopened file (versions 7 and 8).
