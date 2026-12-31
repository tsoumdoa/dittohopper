# DittoHopper — Design

Nov 27, 2026. DittoHopper is the plugin that implements this design (working title: Rhino Model Diff).

## Handover summary

DittoHopper compares two Rhino models and shows what changed, and just as clearly what did not. Status: the design is agreed in outline and v0–v2, v3a and v3b are built (see Roadmap).

- **Start here:** build the UI-free diff core first (Architecture through Geometry below), tested against fixture file pairs. Then build the Grasshopper components on top.
- **Settled:** items under Decisions were agreed with the owner. Don't reopen them without asking.
- **Unsettled:** the v3 questions under Open questions. Items marked proposed are suggestions and can still change.
- **Mocks:** the interactive HTML mocks are listed under Sources. They show the intended look; this doc is the spec. The current UI is [v2-gh-panel.html](mocks/v2-gh-panel.html), with the review hierarchy of [v3-review-hierarchy.html](mocks/v3-review-hierarchy.html) (0.3.0-beta.3); v3 is [v3-authoring.html](mocks/v3-authoring.html).
- **Direction (2026-11-29):** Grasshopper first. The v1a Rhino plug-in and viewport HUD were tried and dropped. The diff is the panel: Model Diff runs the diff and its body is the review panel on the GH canvas (see Decisions).
- **v3 (2026-11-29):** DittoHopper also authors models as files: a Model wire, Open / Filter / Merge / Split / Add to / Write Model, with the diff as the check before every write. See Authoring (v3). **v3a is built** (0.3.0-beta.1: the Model type, Open, Filter and Write Model) and **v3b is built** (0.3.0-beta.2: Merge Models, Split Model, the tally); what differs from this spec is under "v3a as built" and "v3b as built". The review panel's hierarchy (Model and Objects sections, By change / By object, isolation) is built in 0.3.0-beta.3: see "Review hierarchy as built". Nest Layers and Filter Model's Objects are built in 0.3.0-beta.5: see "Nest Layers and picked objects as built". Next: v3c (Add to Model).
- **Terms:** A is the baseline model, B the later one. A *pair* is one A object matched to one B object. *Added* exists only in B, *removed* only in A.

## Purpose and goals

The tool exists to give confidence: you made only the changes you meant to, or you know exactly what someone else changed. Showing what did *not* change matters as much as listing what did.

Two jobs it must do well:

- **Self-check:** "I meant to change only `Facade::*`. Did I touch anything else?" This is usually the active document compared with its last save.
- **Incoming file (main use, so the default view):** "What did the consultant actually change between rev B and rev C?"

Goals:

1. Report each change once, at its root cause. One layer rename is one change, not 212 object rows.
2. Show untouched things explicitly: untouched layers, and unchanged properties on a changed object.
3. Put likely-accidental changes first (see Accidental-change detectors).
4. Make matching explainable. Every pair records how it was matched and how confident that is.
5. Give the same inputs the same result every time, so a diff can be signed off and re-checked.

Non-goals for v0 to v2:

- Merging two models. A per-change "Restore from A" action is in scope later.
- Writing to either model unless the user explicitly asks (Stamp IDs, Restore from A). The diff itself is read-only.

From v3, a third job (decided 2026-11-29): **authoring.** Combine separate files into the model the team issues, split a model into files for consultants, and write Grasshopper output to files instead of baking it, each checked by the diff before it is written (see Authoring (v3)). Merge Models combines *parts*. Merging two *revisions* of one model (a three-way merge) is still a non-goal. The diff itself stays read-only, and files are written only when the user presses Write (or opts in to auto-write).

## Architecture

Build one UI-free diff core (a plain .NET 8 library with no Rhino types; a separate Rhino adapter snapshots models into it) and put thin shells on it. Grasshopper is the shell: Model Diff runs the diff and is the review panel on the canvas, where people review the changes; the other components filter, draw and automate.

*Architecture: inputs (two .3dm files / active doc vs last save / snapshot history) -> Diff core [Snapshot -> Match tables -> Match objects -> Compare -> Group + flag] -> DiffResult -> shells: Grasshopper components (v0), Model Diff's panel on the GH canvas (v2), Headless on Rhino.Compute (later).*

Any two inputs can be A and B. The core's result is plain data, so every shell shows the same answer.

**Shells, in build order:**

| Shell | Phase | Who it serves | What it does |
| --- | --- | --- | --- |
| Grasshopper components | v0 | Computational designers | Automate diffs, filter results, run QA gates, bake, export reports |
| Model Diff as the review panel on the GH canvas | v2 | Modelers, PMs, reviewers | Diff, browse, zoom to and gate, in one component |
| Authoring components on the Model wire | v3 | Computational designers, whoever issues the model | Open, filter, merge, split, add to and write models as files, with Write Model's body as the review of each write |
| ~~Rhino plug-in: `DittoReview` command, docked panel, viewport HUD~~ | ~~v1a~~ | | Tried and dropped (2026-11-29), see Decisions |
| Headless (Rhino.Compute) | Later | Teams, CI | Diff on every save, or in CI on each commit |

**Packaging (decided 2026-11-29, replacing 2026-11-28's two plug-ins):** one Yak package, `dittohopper`, with one plug-in: `DittoHopper.Grasshopper.gha`, with the shared `DittoHopper.Core.dll` and `DittoHopper.Rhino.dll` beside it. There is no `.rhp`.

**Why GH fits:** computational designers already work there. The diff is data, so added and moved objects feed filters, tags, bakes and reports. Rule-based QA ("fail if anything on `Structure::*` changed") falls out naturally. GH is also the fastest way to iterate on the matching logic.

**Why GH alone is not enough:**

- Review means browsing a list and zooming to objects. The GH canvas is built for data flow, not that.
- Every upstream tweak re-solves the diff, so snapshots must be cached per file version.
- Preview belongs to each component. You can't click a row to zoom to it, and selection doesn't sync.
- Modelers and PMs who never open GH can't use it.

**Where A and B come from.** Each side can be any of:

- **A file:** read with `File3dm`. The file doesn't have to be open in Rhino (`v12.3dm` against `v13.3dm`).
- **The active document against its last save:** "What did I change this session?" This is the second use, after incoming files.
- **A stored snapshot:** save a small fingerprint file on each save, so any two versions diff in seconds (later phase).

## Object matching

Match objects with a cascade of signals, cheapest and most certain first. Use the Rhino GUID as an early signal, never the only one. GUIDs survive in-place edits but not the things GH users do all day.

| GUID survives | GUID is lost (a new object) |
| --- | --- |
| Move, Rotate, Scale, Gumball | Re-baking from Grasshopper (delete, then bake again) |
| Control-point and sub-object edits | Join, Explode, Booleans |
| Changing layer, name, color or user text | Copy or Mirror, then deleting the original |
| Save, Save As, reopening the file | Round-trips through DWG, IFC or other tools; a consultant rebuilding the model |

**The cascade.** Each pass sees only objects that no earlier pass claimed.

| Pass | Signal | Catches | Confidence |
| --- | --- | --- | --- |
| 1. Stable key | Own ID in user text (`diff:uid`, or a configured key such as `mark=C-12`), or a name unique in both models | Anything tagged. Survives everything | Certain |
| 2. Rhino GUID | Same object ID, and the object type matches | Objects edited in place | Certain |
| 3. Geometry hash | Exact match on a canonical hash, coordinates snapped to model tolerance | Untouched objects that got a new ID from a re-bake or paste | Very high |
| 4. Shape signature + nearest | Position-free measures (area, volume, edge lengths), then the closest candidate | Objects moved or rotated *and* given a new ID | High |
| 5. Fuzzy score ≥ 0.75 | Weighted score of type, bounding-box overlap, area/volume ratio, layer, name | Objects edited *and* given a new ID | Needs review |
| Leftovers | No match | Reported as added (B only) or removed (A only) | None |

**Rules that keep matching trustworthy:**

- **Identity is not change.** Matching decides which object is which; comparing decides what changed. A pair matched by geometry hash has unchanged geometry by definition, so only its attributes can differ.
- **Every pair carries evidence.** Store `matchedBy` and `confidence` on each pair and show them in the UI as a badge (`GUID`, `hash`, `fuzzy 0.91`). Low-confidence pairs go to a review bucket instead of being shown as certain.
- **Users can unlink and relink pairs.** A wrong pairing is worse than an honest added + removed pair.
- **Kind families.** Extrusion, Surface and Brep are one family, since the same solid is stored either way. Passes 2, 4 and 5 compare within a family, so an extrusion converted to a Brep keeps its pair and is Data-only ("Extrusion ↔ Brep"). Every other kind is its own family.
- **Stamp IDs is opt-in.** A Stamp IDs command or component writes `diff:uid` into user text on objects that lack one. Bakes that carry it forward let pass 1 catch almost everything. It runs only when the user asks (decided), because it writes to the model.

## Tables: layers, blocks, materials, linetypes, groups

Diff the model's tables before its objects. Build an A→B map for each table, then compare every object through those maps. A renamed or re-parented layer then produces zero object rows.

**Pipeline:** diff tables → build A→B maps → match objects → compare through the maps → collapse to root causes.

**Layer matching order** (decided: stable ID first):

1. `Layer.Id`. Survives rename and re-parent within the same file lineage.
2. Full path, e.g. `Structure::Slabs`.
3. Leaf name, if it is unique in both models.
4. Inferred from where the matched objects went: if at least 60% of an A layer's matched objects now sit on one B layer, treat it as that layer. If no B layer reaches 60% and the objects spread over new B layers, report a split with each share. Mark the result *inferred* with its share.
5. Anything left is an added or removed layer.

Blocks, materials and linetypes use the same order: stable ID, then name. Groups are compared by membership.

**Collapse to root causes.** In one example model, 362 per-object rows collapse into 6 cause rows, each expandable to its objects:

| Cause | Example | Object rows |
| --- | --- | --- |
| Rename | `Walls` → `A-WALL`, 212 objects follow | 0 |
| Layer property | `Doors` color changed; 36 objects look different (ByLayer) | 0 |
| Re-parent | `Furniture` moved under `Interior`; 88 objects follow | 0 |
| New layer | `Interior` added as a new parent | 0 |
| Split | `Slabs` → `Slabs-L01` (7) + `Slabs-L02` (5), inferred, confidence 0.92 | 0 |
| Delete | `Temp` deleted; 14 objects removed with it | 14 removed |

**Rules:**

- **A rename is not an object change.** Objects reference a layer by ID, not by name. Compare `map(A.layer)` with `B.layer`.
- **A ByLayer change belongs to the layer.** If an object's color, material or linetype is ByLayer, the object did not change. Report it once, on the layer.
- **Blocks work the same way.** Editing a definition gives one row: "Window-A changed, 48 instances". An instance gets its own row only when its own transform or attributes change.
- **Nested blocks report to the instance** (decided). A change inside a nested definition appears on every affected top-level instance, with the inner definition shown as the root cause.
- **No shared IDs? Infer them.** For rebuilt files, match by path, then name, then where the objects went. If 95% of `A::Slabs` now sits on `B::Floor`, that is a rename, marked inferred.

**Source tracking.** Every appearance property stores its value *and* its source: ByObject, ByLayer, ByParent (and ByMaterial where Rhino allows it). This tells you whether the object changed or only its layer did. The default view shows *own* changes. An "effective appearance" view shows what the object now looks like (agreed).

## Property change tracking

Each matched pair is compared property by property. Each difference becomes one `PropertyChange`, and identical changes are grouped into change sets. Accidents usually happen in batches (select-all, then a layer change), so grouping makes them easy to spot.

1. **Record per object.** Store references as IDs, never names: layer `#8c1e`, color `ByLayer`, material `ByLayer`, name `"W-042"`, user text `{mark, fire}`, geometry hash `77c2…`.
2. **Compare through the table maps.** `map(A.layer)` against `B.layer`, value *and* source for each appearance property, user text per key, the geometry hash.
3. **Emit a PropertyChange** for each property that differs: `{object, property, from, to}`. Count the unchanged properties too, so the UI can confirm them.
4. **Group into change sets** by identical signature (property, from, to, plus the same flags). "Layer `Walls` → `Default` on 23 objects" is one row, not 23.

**User text is diffed per key** (decided): each key is added, removed or changed. Example: `panel_type` A → B, `+ supplier = FX-02`, `− temp_note`. The stable key (`diff:uid`) is identity, not data, so it is never reported as a change.

**What counts as a change.** Defaults, editable in Diff Settings:

| Group | On by default | Off by default |
| --- | --- | --- |
| Geometry | Placement (rigid move, rotate, mirror; reported as a transform); Shape (everything else; with Δ area, volume or length) | None |
| Organization | Layer; block definition; group membership | Display order |
| Layer state | Visibility; lock (a layer shown, hidden, locked or unlocked: listed as ignorable, never failing a gate) | None |
| Appearance | Color; material; linetype | Print width (own value vs ByLayer) |
| Data | Name; user text, per key | Plugin user data; render meshes (always noisy) |

Geometry changes have their own ladder, below.

## Geometry changes

"Geometry changed" alone is not useful. Each pair whose geometry differs goes down a ladder of questions, and stops at the first yes. A rebuild that kept the shape is then reported differently from a dragged control point or a solid that became open.

| Step | Question | If yes, label | What the report shows |
| --- | --- | --- | --- |
| 1 | Geometry hash equal (coordinates snapped to tolerance)? | Unchanged | Nothing |
| 2 | Same shape within tolerance? Sampled deviation ≤ shape tolerance, even though the data differs | Data-only | Which kind: rebuilt, knots added, reparameterized, direction flipped, seam moved, NURBS ↔ polyline |
| 3 | Explained by a rigid transform? | Moved / rotated / mirrored | The transform, e.g. "moved 120 mm in X" |
| 4 | Same structure? Type, degree, CV count, knots, vertex count | Edited | Which CVs or vertices moved and by how much, compared index by index |
| 5 | Same topology? Faces, edges, naked edges, closed or solid | Reshaped | Deviation: max, mean, and where (heatmap). Polylines use a vertex sequence diff, like a text diff |
| — | All no | Topology changed | What broke, e.g. "solid became open", "face split" |

Only step 1 runs on every pair, and it is a hash compare. Steps 2–5 run only on pairs whose hash differs, usually a few percent of the model, so deviation sampling stays cheap. Data-only changes are shown in a collapsed bucket, but they never count as changes and never fail a QA gate (decided).

**What the snapshot stores per geometry type:**

| Type | Structure | Arrays for index diff | Measures |
| --- | --- | --- | --- |
| Curves | Type, degree, CV count, knot hash; closed, periodic, planar | CV array | Length, start and end points, direction |
| Surfaces and Breps | Faces, edges, naked edges; solid or not; per face: CV grid size + hash; trim loop hash | Per-face CV grids | Area, volume, centroid |
| Meshes and SubD | Vertex and face count; closed, manifold, welded | Vertex array | Area, volume, bounding box |

**Edge cases to handle so the report stays honest:**

- **Closed curve with a moved seam.** The CV list is the same, rotated to start elsewhere. Rotate it before comparing, or a seam move looks like every CV moved.
- **Flipped direction.** Also compare against the reversed list. A flip alone is Data-only.
- **Two tolerances.** The *shape tolerance* decides whether a deviation is a real change (default: document absolute tolerance). A larger *nudge threshold* flags small moves as possible slips. One number can't do both jobs.
- **Moved and edited at once** (proposed). Fit the best rigid transform first, then diff the residual, and report "Moved + edited" instead of every CV moving.
- **Breps.** v0 reports deviation for the whole object. Matching individual faces ("face 3 changed") is a v2 feature.

## Accidental-change detectors

Each detector flags a whole change set, and a flagged set goes to "Needs a look". A set is also flagged when it falls outside the declared scope. Thresholds marked *starting value* are agreed defaults, to tune on real files.

| Detector | Fires when | Default threshold | Typical cause |
| --- | --- | --- | --- |
| Outside declared scope | A change on a layer that doesn't match the scope glob | Glob set by the user | Edited the wrong thing |
| Moved to Default or current layer | Objects' B layer is `Default` or the layer that was current | Any | Wrong layer was active |
| Tiny nudge | Moved by more than tolerance but less than the nudge threshold | 10 × absolute tolerance | Gumball or arrow-key slip |
| ByLayer → override | Color, material or linetype source changed from ByLayer to ByObject | Any | Property set directly on the object |
| Duplicate | An added object has the same geometry hash as an existing one | Exact hash | Copy in place |
| Edit on locked or hidden layer | Something changed on a layer that was locked or hidden in A | Any | Should not be possible by hand |
| Lone deletion | A few objects removed from a layer where nothing else changed | ≤ 3 objects (starting value) | Stray Delete key |
| Mass identical change | The same change on many objects across unrelated layers (related = same top-level ancestor) | ≥ 3 layers (starting value) | Select-all, then a change |

Rule: a set needs a look when it is not yet marked intended, and it is either flagged or outside scope. Sets that hold fuzzy pairs (pass 5) are flagged too, and a fuzzy pair with no other change still gets a Pairing set, so a low-confidence pairing never reads as certain or as identical.

## UX

The output people want is a sentence like "Outside `Facade::*`, only 28 objects changed, in 3 sets", not 300 rows. The review UI gets there in three levels of detail: matrix → change sets → one object. Every surface (the GH components and the Review panel) uses the same colors and the same evidence badges.

**Colors:** added = green, removed = red (shown as a ghost), modified = amber, table events = blue, unchanged = grey.

**Level 1: what changed and what didn't.**

- **Scope field:** "I meant to change", an optional layer glob such as `Facade::*`.
- **Summary sentence:** with a scope, "Outside `Facade::*`, N objects changed in M sets. K layers are untouched." Without one, "2,104 of 2,416 objects are identical. 3 change sets look suspicious."
- **Layer × property matrix:** one row per A layer. Columns: Placement, Shape, Layer, Color, Material, Name, User text, Added, Removed. Cells hold counts; empty cells are a dot. A status column says *untouched*, *N to check* or *expected*. Clicking a cell highlights its change set.

**Level 2: change sets,** in the review panel's two sections, Model and Objects (see "Model Diff, the review panel"); rows that need a look sort first in their sub-group. Each row shows the count, the layer, each property's from → to, and the flag reason. Actions: Show, Intended (with Undo), and Restore from A (Delete for added objects). If the restored object's layer or block is gone from B, it is recreated from A and listed (decided).

**Level 3: the object card.** The header gives status, name, "1 of 23 in set …" and how it was matched. Then *Changed · N* with from → to, flags and side effects ("color is ByLayer, so it now looks different though its own settings didn't change"). Then *Unchanged · M* as compact chips. Showing the unchanged properties is what gives confidence; leaving them out makes people wonder whether they were checked.

**Layer flow view.** A Sankey with A layers on the left and B layers on the right. Objects that stayed are faint bands; moves stand out; an unexpected move into `Default` is in the warning color. Untouched layers are collapsed. Clicking a band selects those objects in Rhino.

**Viewport (later; the Rhino panel that was to carry these was dropped):**

- Color modes: *Status* (default), *By property* (one color per changed property), *Layer from → to* (fill = new layer color, halo = old layer color).
- Layout modes: Overlay, Side by side, Swipe, Changes only. A's previous state can show as a ghost.
- Unchanged objects draw in a dark slate (`#374151`): it must stay readable against Rhino's default grey background and against white.

**No viewport HUD (decided 2026-11-29).** The v1a HUD (card, tags, nudge rings, strip; [v1-review.html](mocks/v1-review.html), superseded) was dropped with the plug-in. Words appear only in the panel; the viewport shows geometry: Diff Preview's colours, and Model Diff's shown rows with the focused (or isolated) one bold.

**Model Diff, the review panel (v2, see [v2-gh-panel.html](mocks/v2-gh-panel.html); its list and viewport since 0.3.0-beta.3, see [v3-review-hierarchy.html](mocks/v3-review-hierarchy.html)).** Model Diff runs the diff and its body is the review panel (decided 2026-11-29: "the diff is the panel"; the separate Review and Assert Unchanged components were folded into it). On the DittoHopper tab's Diff panel: no grey capsule, the white card is the whole component (rounded, a thin neutral border, a faint shadow). Input grips sit on its left edge and output grips on its right, near the top; their names are drawn outside the card, just above each grip's line, so a wire doesn't strike through them. The border carries the state the capsule would: selected green, warning orange, error red (the message shows as a one-line strip under the header, the full text in its tooltip); a disabled component is faded, and "preview off" shows beside the title.

- **Inputs:** *A*, a Snapshot or a .3dm path (read and cached like Snapshot's); *B*, a Snapshot, a path, or, with nothing connected, the open document, live (the shared `SnapshotSource`: the same cache, document watch and debounce as Snapshot: a live snapshot is taken again once edits have paused for 400 ms, each edit starting the pause again). A connected A or B that brings no model (a Snapshot of a missing file, say) is an error naming it: the result and preview go, Pass is False with a Gate, and B never falls back to the open document. A file is cached by its version, its length and last write time (`FileVersion`), as Grasshopper's own file components see it; *Settings*, optional; *Scope*, optional layer globs, "I meant to change", the one place for a scope; *Gate*, optional layer globs that must not change (`*` for the whole model). Scope and Gate are lists, one pattern per item; a comma is part of a layer name, never a separator. With several items on A or B, the first is used and a warning says so (from v3, two or more Models on B make a tally; see Authoring (v3)). Only the card and the names' own boxes pick the component; the canvas beside the card stays empty canvas, and a name's tooltip is its parameter's.
- **Outputs:** *Result*, the whole diff (for Diff Filter and Diff Preview). *Changes*, the rows the filter chips show, by change, as a result holding only their change sets and table events (the whole diff with every chip on); the By change / By object switch and collapsed sections never change it. *Focus*, the focused row's geometry (B's, or A's for removed objects). *Pass*, the one verdict: true when the gate passes and the diff is current (not stale, judged as of the solution start; see Evaluation order), false when the gate fails or the diff is stale, no data without a Gate; its reasons are in the verdict line's tooltip. (Ok, which also needed every *Needs a look* row ticked, was removed with the ticks on 2026-11-29.) The added, removed and modified objects and the table events come from Diff Filter.
- **Caching:** the diff is matched and compared (`ModelDiff.Match`) only when A, B or the settings change; Scope only flags and groups, so a new Scope re-flags the matched diff (`ModelDiff.Flag`) without matching again; a new Gate only re-checks the gate. Focus, chips, tabs, the grouping, collapse, isolation, the Unchanged chip and Compact never touch the diff. Tests count the computations.
- **Compact:** right-click → Compact gives a small card with the verdict and "7 changes · 2 need a look", grips and names as normal; saved with the file. The full panel is the default.
- **Panel:** the logo, title and A → B; the verdict line (PASS / FAIL / NO GATE / STALE badge, the gate and its first reason, and "2 need a look" on the right); the summary sentence; filter chips (Needs a look, Modified, Added, Removed and Model toggle rows; the dashed Unchanged chip shows its count and toggles the unchanged objects in the viewport); tabs Changes and Unchanged (identical objects per layer). The Changes tab has two collapsible sections (since 0.3.0-beta.3; owner's requirements of 2026-12-01, [v3-review-hierarchy.html](mocks/v3-review-hierarchy.html)):
  - **Model:** the table and document changes, in sub-groups Layers, Blocks, Materials, Linetypes, Groups and Document (only those with rows). A layer's Visible or Locked change is tagged *ignorable*. An edited block definition is one row ("Inner · definition changed · 5 instances") that expands to its instances; an instance whose only difference comes through that definition is listed only there, never under Objects, and one with a change of its own (a move) is under Objects too. Document: the document's user text as one row (a card line per key: + added, − removed, key a → b) and the notes as another (its card shows the changed lines, "- old", "+ new").
  - **Objects:** sub-groups *Geometry* (added, removed, placement, shape (text content included), a block swapped, a fuzzy pairing) and *Attributes* (layer, name, colour, material, linetype, print width, display order, user text, groups). A switch in the section's header lists them **By change** (a row per change set: an object that moved and was renamed is in both sub-groups) or **By object** (a row per object, its changes joined in the description and all of them in its card; under Geometry if any of its changes is a geometry change, else under *Attributes only*). By change, user text is one row per key ("User text · status", changed on 5 objects) that expands to a child row per value change ("wip → issued", ×4), each with its own objects. A tally keeps its own sub-groups (Missing, In two parts, Extra, Changed, Ambiguous) under Objects, without the switch, and its parts' table events under Model.
  - "Needs a look" is no group of its own: a row that needs a look sorts first in its sub-group and shows its flag tags; the chips filter the change sets and table events under the rows (a row shows while any of them passes, so a user-text key that needs a look for one object keeps its unflagged value changes with Needs a look off; the list, the viewport and Changes show only what passes), and the Model chip (formerly Events) hides the whole Model section. Section and sub-group headers collapse and expand on a click. Each row has a stripe in its kind's colour at the left padding (a twisty left of it when it has children), its name, a description of at most two lines (without the layer, which has its own column; a shape edit in a few words, "12 of 24 control points moved 700 mm in Z", with the per-point list in the card), its tags (flags, *ignorable*, *isolated*) and its layer or count. The focused row expands into a card: each property from → to, why it is flagged, "Matched by", and Zoom (Z), Isolate (or Exit isolate (Esc)) and Select in Rhino. The footer shows "7 changes · 2 need a look" (rows of the current grouping), and Prev ▲ ▼ Next for the previous and next row the list shows, an expanded row's children included.
- **Interaction:** click a row to focus it; double-click it to isolate it (again to exit); a twisty shows or hides a row's children. Keys: Grasshopper gives a component's attributes no key events, so the panel listens to its canvas's KeyDown only while armed, from a click in the panel until a click anywhere else on the canvas: Esc exits isolation, Z zooms to the focused row (no modifier keys; Ctrl+Z stays Grasshopper's undo). The card's Zoom and Isolate buttons do the same. The mouse wheel zooms the canvas, so the list scrolls with its own scrollbar and ▲ ▼. Resize by dragging the bottom-right grip (default about 520 × 560 overall, minimum about 380 × 350); the size is saved. Hit regions are in canvas units, so clicks land at any canvas zoom. Below 60 % canvas zoom the panel draws only the verdict and the counts. A click expires only this component, and only when an output changes (a chip changes Changes, a new focus Focus): a collapse, an expanded row, the Unchanged chip and isolating the focused row only redraw the canvas and the views, and the By change / By object switch solves only when the focus it maps changes what Focus outputs.
- **Panel state:** the size, chips, tab, focus, Compact, By change / By object and the Unchanged chip are saved in the .gh file (format 4; formats 1 and 2 also held ticks, which are ignored on read, and formats 1 to 3 read as By change with the Unchanged chip off). Collapsed sections, expanded rows and the isolation are transient: a definition opens with everything expanded and nothing isolated. The focus is kept by the row's identity (its event; for a change set its kind, property and objects; for a user-text key, an object By object or a child row, its own key), so it survives a solve of the same change and a new Scope; switching the grouping keeps a Model row's focus and moves an Objects row's to the first row in the new grouping that holds its first object, in the same sub-group when there is one. The logic is Core's `PanelState`, unit tested. Resizing and Compact can be undone and mark the file modified; tab, chips, focus, the grouping, the Unchanged chip and scrolling are view state, saved with the next save without making the file dirty.
- **One diff:** one Model Diff compares one A with one B, and outputs only for that one. From v3 the rule is one verdict per component: a diff, or a tally of A against a list of parts on B (see Tally).
- **Saved state** is read defensively: a missing, older, newer or corrupt chunk loads as defaults and never throws.
- **Viewport:** the component's preview (it follows the preview toggle) draws every row the list shows, through the chips and the collapsed sections and sub-groups, in its status colour, as Diff Preview does (`DiffScene`): removed objects as their red ghost, every member of a block instance, the focused row bold (a focused row hidden by a chip or a collapsed section keeps its focus but gets no overlay), and the dashed A ghost of a modified object only for the focused (or isolated) row. With the Unchanged chip on, the unchanged objects are drawn too, in slate (`#374151`) as context. **Isolate** (review round 3, coordinator decision: isolation is view state, and the wash a pure function of it evaluated every frame). The panel state holds *Isolating* beside the focus, and the isolated row is always the focused row: a double-click on a row focuses it and sets Isolating; a double-click on the row that was focused and isolated when the gesture began, or Esc, clears it, and a double-click on any other row isolates that row (decided from the focus as it was before the gesture's first click; review rounds 5 to 8: the panel follows the canvas's own mouse sequence, never a clock or a place: only a first press on a row (Grasshopper's Clicks 1) records its row; the canvas's next left release is that press's own; the next press, if it reaches the panel and Windows calls it a double-click's second (Clicks 2), is consumed, so a repaint or a slow solve between the presses can't redirect or reject it; the double-click callback, which WinForms raises before that press's release and wherever it is released over the panel, then completes against the recorded row if it is still in the review; any other release ends the record (the second press's, completed or not, or one after a press that went to another component), so a double-click begun on a twisty or another component, or whose presses the panel never saw, never acts on an earlier row; review rounds 9 and 10: a lost mouse capture ends it unless it is waiting between its presses (WinForms releases the capture after a press's MouseUp, so a capture lost before the canvas saw the release, WM_CANCELMODE say, ends it), only a left double-click completes it, and the panel stops listening to the canvas, forgetting the gesture, when it is removed or the canvas shows another definition (its DocumentChanged event, judged by the event's new document, since a switch made inside another delivers both events with the canvas already back)); ▲ ▼ and clicks move the focus and the isolation follows, so you can step through rows while isolated. It isn't saved. A static weak reference records the most recent isolator; an isolate click there clears Isolating on the previous one (one isolation at a time, across every Model Diff). While isolating, Model Diff's own preview draws the focused row bold and fades the rest to about 12 %, and a display conduit paints a translucent wash (about 80 %) of the viewport's background colour over the whole view and draws the focused row on top, so Rhino's own objects (B the open document) and other previews fade too, without touching the document (still drawn, never hidden). The wash paints in a view if and only if, checked every frame from cached data: the component is the most recent isolator, alive, in a definition that isn't closing or unloaded; Isolating is set; Grasshopper drew its preview in that viewport this frame (review round 4: Grasshopper decides, so a hidden or disabled component, a disabled definition, a closed editor without Keep Open or the preview off give no wash, while a definition that Grasshopper keeps previewing (Rhino 8.36 does with its remote panel visible) keeps it; GH_Document draws previews in the PreDrawTransparentObjects stage, so the conduit clears the viewport's flag at PreDrawObjects, the component sets it in DrawViewportWires, and DrawForeground paints only where it is set); the cached scene holds a bold item for the focused row (built from what it shows; a child row shows only while its parent is expanded, so collapsing the parent by its twisty stops the wash, and expanding it brings it back); and the view's document is the scene's document, still alive. Nothing clears the isolation when a condition stops holding: the wash just doesn't paint, and it comes back when the condition holds again (the preview back on, the row shown again, a new result in which the row still exists), as the focus overlay does. The panel shows the "isolated" tag only while the first, second and fourth hold. A row with nothing shown (a document change, or every object hidden by the chips) can't start an isolation, and the card says so; stepping onto one with ▲ ▼ while isolating shows no wash. The conduit gets the isolated items before painting anything, paints nothing if that fails, and keeps the depth state with push and pop; the scene and its cache key are published together, only once the scene is built. The drawing is built once per result and per change of what is shown (each row's items cached per result and per output units), never per frame, so a large model stays responsive. Diff Preview is unchanged.
- **Zoom** (the card's button, or Z) zooms the active view to the focused row. **Select in Rhino** works only when B is the open document (live); otherwise it says B is a file.
- **Gate and the Model section:** a layer's visibility or lock change (an *ignorable* row) never fails a gate, and neither does the document's user text or notes, which sit on no layer, even with a gate of `*`. To leave visibility or lock out of the review, add "visibility" or "lock" to Diff Settings' Ignore (both compared by default; "user text" also leaves out the document's user text).
- **Stale:** when B is the open document and it changes or closes after the diff (`DocumentChanges`), or the diff read a model newer than its solution's start (an edit made during the solution before Model Diff read B), or another document is now the open one that a live B reads, the verdict line says "Model changed since this diff" and Pass is false until a solve with a new diff. A stale diff never shows PASS. A True Pass expires the component by itself when B changes or closes, and is checked again when the definition loads, so a held result can't keep it True.
- **Evaluation order (decided 2026-11-29):** Pass reflects the model as of the start of the solution that computed it, regardless of component order. At each top-level solution start Model Diff captures every document's change count, which documents are open and which have closed (`DocumentChanges.Capture`), and the open document; it judges Pass against that record, never by looking documents up later: a snapshot of B taken at another change count than the start's (older, or newer because an edit came during the solution) or of a document that wasn't open then is stale, and so is a live B of another document than the one open at the start. When a live B was read after such an edit, Model Diff asks for a follow-up solution, whose start includes the edit. In the same step, before any object is computed, a cached True Pass that the record outdates (an edit, a close, a document switch, even a document disposed without a close event), or a cached result whose A or B file has another version now, expires Model Diff and its downstream, so that solution recomputes it before anything reads it. Model Diff never changes its outputs during a solution: an edit made while one runs (a component writing to the model, even upstream of Model Diff) is picked up by the next solution, which the edit schedules. Outside a solution the edit expires Model Diff at once. The solution it asks for waits as long as the live Snapshot's debounce (400 ms), never less, so it doesn't make a live diff upstream rebuild sooner; pending checks are coalesced and re-checked just before they expire Model Diff. **Files follow Grasshopper's file semantics; the live document has the full guarantee (decided 2026-11-29).** With B the open document (nothing connected), Pass reflects the model as of the solution start and is never stale-True in a new solution, as above; document tracking starts when Grasshopper loads DittoHopper or the first DittoHopper component is added, so even the first solution's edits count. A file (A or B as a path, or a Snapshot of a file) is read when its component solves; a change on disk (its length or last write time) is noticed by a watcher on its folder (`FileWatch`: one per folder, shared by the components that read files there, released with the last of them; an error retires it until a component re-arms it, and its events are marshalled to the UI thread and debounced, never acting mid-solution) and by a metadata check at every solution start, and either expires the component that read it, so the next solution re-reads it; a Snapshot's expiry reaches Model Diff through the wire, and a Data Dam can still hold a revision. A file that changes during a solution (its length or time at the read differs from the solution start's) is picked up by an automatic follow-up solution: the component that read it (Snapshot, or Model Diff for a path in A or B) asks for one, which reads it again. A path read directly by Model Diff also makes that solution's result stale (Pass False); through a Snapshot, the verdict computed in that same solution may already reflect the newer file. A missing file stays watched and checked, so it is read again when it comes back. Follow-ups never chain: a solve that a component's own follow-up started never asks for another one, so there is at most one follow-up in a row per component, and with nothing changing outside, solutions schedule nothing. Any other solve (an input change, a refresh, a document event, the user) may ask again. A change made during a follow-up solution is caught by the event-driven paths: the document watch and its refresh, the folder watcher, and the solution-start check. Out of scope: a file written by an upstream component during the same solution (with or without a change to its length or time), including the first read of a path; the verdict of the solution in which a file changed reflecting the newer file (the follow-up settles it); a replacement that keeps the length and both timestamps; and a watcher event delivered late, racing a solution (the next solution's check catches it). Every way into a definition keeps the solution-start record: a component listens to its definition's solution start and end from when it is added (a new component, an undone delete, an opened file) or moved there (a paste, an inserted user object), and a live B in a solution without a start record for the component fails closed (STALE, Pass False) after its one follow-up. `DocumentChanges` forgets documents once they are gone (their counts, settings and close markers), so a capture costs as much as the open documents. The document watches (Model Diff's, and its snapshot source's) exist only while there is a live result and the definition is loaded: they end when A clears, even with the solver off, they never start while the definition is unloaded or closing, and a pending refresh checks again that the component is still in that definition, loaded and unlocked before it acts.
- **Empty A:** the verdict, outputs and preview of the last diff go; the chips and focus stay for when it comes back. The preview draws nothing while the component's preview is off.
- **Later: approval / sign-off review.** Ticks (and Ok, which needed every *Needs a look* row ticked) were removed on 2026-11-29 so that approval and sign-off can be designed as a whole. The tick design is at commit 165a13d, in `ReviewChecklist` and its tests: each tick acknowledged a row's members (each object of a change set with its kind of change and property, or the table event) with a fingerprint built from the snapshots' structured values (geometry hash and representation, transforms, attributes, table entries, the change's from → to, the geometry verdict); every field and list item a length-prefixed part, so values can't collide by concatenation; a change with a root cause (a nested block edited inside) carried that event's fingerprint; blocks hashed through every reachable definition at any depth, cycles marked; and per-member acknowledgements, so a Scope that splits or joins rows keeps the ticks. Lessons from Sol's reviews: a tick must clear when its change becomes a different one (an added object edited in place, a move of another distance), not only when the row's text changes; display text is not a fingerprint; a stale hit region must never tick the row now under it; and the verdict a tick feeds must be judged as of the solution start, like Pass.

**Review hierarchy as built (0.3.0-beta.3, 2026-12-01).** The owner tried 0.3.0-beta.2 and asked for easier isolation, a toggle for unchanged objects, and a hierarchy that keeps model (table) changes apart from object changes; the approved mock is [v3-review-hierarchy.html](mocks/v3-review-hierarchy.html), and the bullets above are the spec. Decisions made while building it, each the simplest that meets the requirements:

- *Sub-groups.* Geometry is what changed the object itself: added, removed, placement, shape, a block swapped for another, and a fuzzy pairing (an uncertain pairing is about which object it is). A text object's new content is a shape change (the geometry hash covers text), so it is under Geometry. Everything else is an attribute. Objects' own visibility and lock aren't compared (snapshots don't record them), so only a layer's appear, under Model.
- *Edited blocks.* A definition edited directly changes no instance's own record, so its instances appear only as the Model row's children. An edit nested inside an instance's definition (a `BlockContent` change, caused by the inner definition's event) is listed under that inner definition's row and never under Objects, in both groupings; By object, an instance with such a change and a change of its own lists only its own in the description, and both in the card.
- *User text.* By change only: one row per key, a child per (from, to) pair, and apart for the sets that need a look (flagged first, then most objects first); a child's focus key is its length-prefixed id, so keys and values with separators can't collide. By object, each object's keys are part of its joined description. The document's user text is one row (a card line per key), as the mock shows; "user text" in Diff Settings' Ignore leaves it out too. The notes are one row; their card shows at most 12 changed lines ("- old", "+ new", from a longest-common-subsequence line diff). Notes in A only or B only are a removed or added event.
- *Ignorable rows.* A layer shown, hidden, locked or unlocked is never flagged outside the scope: an ignorable row never needs a look, as it never fails a gate.
- *Counts.* The chips, the footer and the verdict's "N need a look" count the top-level rows of the current grouping (By object counts objects). *Changes* is always the change sets and table events the chips let through (filtered set by set, not row by row: review round 1, item 2), taken from the rows by change, so the grouping and collapsing never change it.
- *State.* By change / By object and the Unchanged chip are saved (format 4); collapsed sections, expanded rows and isolation are transient. Isolation moves with ▲ ▼. Switching the grouping keeps a focused Model row; a focused (or isolated) Objects row moves to the first row of the new grouping that holds its first object pair, in the same sub-group when one does (Attributes and Attributes only count as one). The switch expires the component only when that changes what Focus outputs, as a focus click does (review round 1, item 6).
- *Beside other plug-ins' overlays.* Rhino runs the conduit enabled last first, so each isolate click turns the wash's conduit off and on: it goes under the cards Conduit+ (or another plug-in) already shows in the foreground, and over whatever is drawn with the model (M2D+'s view boxes), which fades. What decides it is when the other plug-in's conduit was enabled, not when the card appeared (Conduit+ draws all of a view's cards from the first of its conduits there): cards drawn by a conduit enabled while a row is isolated are under the wash until the next isolate click.
- *Keys.* Grasshopper has no key events for a component's attributes, so the panel arms its canvas's KeyDown on a click in the panel and disarms on a click elsewhere (and when it is no longer in the canvas's definition). Esc only acts while a row is isolated, Z only with a row focused, both without modifier keys; otherwise the key stays Grasshopper's. It also leaves a key that another plug-in already handled (HopperGroup's Esc for a pending GG) and every key while HopperDraw says it is drawing (`CanvasPeers`: its published `Hopper.Grasshopper.CanvasShortcut.DrawingActive.v1` window message, the one HopperGroup asks; without HopperDraw nothing answers and nothing changes). The card's Zoom (Z) and Isolate / Exit isolate (Esc) buttons cover the same actions with the mouse.
- *Viewport.* Each row's items are built once per result (`DiffScene.Of`, or the tally's rows) and the drawing once per change of the panel's revision; each object is drawn by one row: the bold row first, then Objects rows, then Model rows, so an object keeps its own change's colour over a layer event's blue. A row's batch claims its objects by source (the tally's part), side and id, and draws every item of them, so each member of a block instance is drawn (review round 1, item 1). The items are cached per review and per output units, so the same files solved in a document in other units draw at its scale (item 4). The unchanged objects (Diff Preview's grey, `DiffScene.Build`) are built only when the chip is first switched on, once per result.
- *What a row shows (review round 2).* `PanelState.ShownObjects(row)` is the one place that decides a row's objects after the chips, change set by change set (an object a row has through its table event alone counts while the event passes). The list lays out only children that show an object (no hit region otherwise), and the viewport, the bold and isolated drawing, Zoom and Focus all use it. A grouping switch maps an Objects row only to Objects rows (never to a table event that reaches the object), preferring rows that show the object, then its sub-group, and a user-text child whose flags change (a new Scope) keeps its focus on the child with the same key, from and to that holds the object it was on (review round 3). The items drawn for a row are built from its shown pairs themselves, by side and id, so with GUIDs crossed between A and B a hidden pair is never drawn or zoomed to. `ShownObjects` is memoized per review and chips, with no allocation for a row of one change set: a pass over 10,000 one-object rows allocates about 0.8 MB the first time and 0.4 MB after a focus change (17.6 MB each before). Select in Rhino selects what the row shows, and the grouping switch compares what the focus shows before and after.
- *Edited blocks and flags (review round 1, item 3).* An instance child carries the instance changes its definition causes and their flags (on a locked layer, say); the definition's row needs a look when its event or any instance does.
- *Write Model and the tally.* Write Model's expanded review has the same list, switch and collapse (its grouping saved, format 2); it has no preview, so its Unchanged chip isn't a toggle and a double-click focuses and zooms, as before. A tally has no By object (its rows are already per finding); its Accounted chip isn't a toggle.

**Grasshopper components (v2):**

| Component | Inputs | Outputs | Notes |
| --- | --- | --- | --- |
| Snapshot | Source (file path or active doc), Layers filter, Saved | Snapshot | Cached per file version; for a Layers filter, the last save, or a snapshot held back |
| Diff Settings | Key (stable-key name), Tolerance (default auto), Ignore (property toggles) | Settings | Scope moved to Model Diff |
| Model Diff | A, B, Settings, Scope, Gate | Result, Changes, Focus, Pass | The diff and the review panel (above). Replaces the earlier Model Diff, Review and Assert Unchanged |
| Diff Filter | Result, Kind (e.g. moved, added), Layer glob | Objects, Info, Events | The objects by kind, and the table events |
| Diff Preview | Result, Ghost A | None (viewport preview) | Status colors |
| Stamp IDs | Objects, Key, Run | Objects | Opt-in utility; writes `diff:uid` |

## Authoring (v3)

v3 grows DittoHopper from diffing models into writing them as files, with the diff as the check step (decided 2026-11-29). It stays one plug-in: the authoring components and the diff share the Model type, and the diff is how you check what you authored. The mock is [v3-authoring.html](mocks/v3-authoring.html); the split rules are compared in [v3-split-options.html](mocks/v3-split-options.html). Plain `.3dm` files only: no worksessions, and no attached or linked blocks (decided).

**The workflows it serves** (owner, 2026-11-29):

- **Issue one combined model.** People work in separate files for convenience, but the team issues one combined model. Open each file, Merge Models, check the result with a tally, then Write Model.
- **Split a model for consultants.** One model goes out as one file per discipline: Split Model, then Write Model with `out/{Name}.3dm`, then a tally to prove nothing was lost or doubled.
- **Write Grasshopper output to a file instead of baking.** Add to Model, then Write Model. Rhino's open document is never touched, and every write says what it changes.

### The Model type

A **Model** wire carries a whole `.3dm` in memory: objects (geometry and attributes, user text included), layers, block definitions, materials, linetypes, dimension styles, groups, named views, document user text, units and tolerances. Its type name is "DittoHopper Model", so it isn't confused with Rhino 8's own Model Object and Model Layer types.

**Implementation (proposed): DittoHopper's own immutable model, with `File3dm` only at the edges.** v2's internal `ModelSource` grows into a public, immutable `Model` in `DittoHopper.Rhino`. `ModelSource` holds the RhinoCommon objects and tables gathered from a `File3dm` or a `RhinoDoc`.

- A Model is a set of tables and a list of objects. Each entry is frozen once it is in a Model: nothing changes it afterwards. An entry is an object (its `GeometryBase` and `ObjectAttributes`), a layer, a block definition with its members, a material, and so on.
- **Copy-on-write between components.** A component that changes a Model calls `model.Edit()`. That returns a builder that shares every entry with the input. The component replaces only the entries it changes (duplicating their geometry or attributes) and builds a new Model. The input Model is untouched, so two components wired to one output never see each other's edits, and `Duplicate()` on the Goo costs nothing. A Split into four parts shares the geometry of the whole; it doesn't copy 18,000 objects four times.
- **Reading:** `File3dm.Read`, copy out, dispose. A Model never holds a `File3dm` open: `File3dm` is `IDisposable` and native, and Grasshopper data can sit in a cache for hours. Models read from files are cached by path and `FileVersion`. Every component that reads the same file shares the one cached Model: Open Model, Model Diff's paths, and Write Model's disk side. So each file version is read only once.
- **Writing:** Write Model builds a fresh `File3dm` from the Model and writes it. A file that was read is never changed in place and written back.
- **Why not wrap `File3dm` directly:** it has no cheap clone (a deep copy means serialising and reading it again). Changing a shared instance breaks Grasshopper's data sharing. Its table indexers return nulls in RhinoCommon 8 (see the Rhino tests README). The price of an own model is the fidelity work below.
- **Fidelity.** The Model carries everything in the list above. A file can also hold tables that DittoHopper never edits: named construction planes, notes, render settings and environments, Rhino 8 render content, embedded files, the earth anchor. Each Model has one *base* source (the first model of a Merge, the whole of a Split). These tables are copied unchanged from the base and written back. Some data can't be carried: plug-in user data whose plug-in isn't loaded (if RhinoCommon drops it on copy), and render and analysis meshes, which are never written. Write Model's body lists that loss as a warning on each file it affects; it is never lost silently. Verify each item's RhinoCommon API against Rhino 8.20 before relying on it.
- **Provenance.** Every Model records its sources: each file's path and `FileVersion`, or, for a live document, the document and its change count. Write Model uses this for the loop rule and for staleness (see Evaluation order for writes).
- **Deterministic IDs.** Every ID a DittoHopper component creates is derived from its inputs, never random. That covers a layer made from a prefix or a path, an object from Add to Model, and an ID reassigned on a clash. Each is a name-based UUID in a fixed DittoHopper namespace. The same inputs give the same Model with the same IDs, so a rerun that changes nothing writes nothing.

**Model Diff's snapshot comes from the Model.** The diff core still takes a `ModelSnapshot`, which has no Rhino types. A Model computes its snapshot (`RhinoSnapshot`) lazily, once, and keeps it. A Model never changes, so the cached snapshot is always valid. Per-object records (geometry signature and hash) are cached per entry. A Model made by copy-on-write therefore hashes only the entries it changed: a Split's parts, a Merge's result and an Add to Model all reuse the input's hashes. The snapshot's own normalising stays inside the snapshot (it diffs a Surface as a Brep and keeps its own copies of geometry); the Model keeps the original geometry. **Reading a Model never changes its geometry (0.3.0-beta.4, Sol's second review of PR #16):** measuring geometry caches derived values that opennurbs serialises (a mesh's closed flag, a Brep's boxes and solid flag, a SubD's boxes), so the snapshot's signature, the geometry ladder, the tally, the drawing and every other read work on the entry's private copy (`ObjectEntry.Copy`: made once, kept with the entry, shared by every snapshot of every Model holding it, top-level objects and block members alike), never on the entry's own geometry. User data is a set, so `ModelFingerprint.Normalised` puts an object's top-level user data chunks in a canonical order and leaves its class data exactly as it is (a copy or a write may attach the same pieces in another order: Rhino's own user text and dictionary on an instance or a definition were listed as "can't be written exactly"). Diffs and tallies run one at a time, process-wide (`RhinoDiff.OneAtATime`), because the ladder reads geometry copies Models share from several threads within one call: background and synchronous callers share a cancellable queue. Recursive comparisons in the same execution context are rejected. Comparisons never change what they compare either: `ModelFingerprint.Normalised` settles a copy of a SubD, never the SubD, and a user dictionary is read through the user data list (`ModelFingerprint.DictionaryOf`, Rhino's own dictionary type exactly, learnt from what its getter makes; another plug-in's subclass is its own user data), never the `UserDictionary` getter, which attaches an empty one (Sol's third review: Merge's block comparison settled shared SubD members, and the writer and Merge attached dictionaries to clean definitions and instances, the latter giving a false plug-in data loss). One test holds the invariant for every operation (`NoOperationChangesItsInputModels`: fingerprints, losses, Write Model's review, Merge, Split, Filter, tallies, a review and its drawing over two Models covering every kind, blocks of SubD, mesh, Brep and text, a material and a linetype in use, a named view, document user text and definitions' user text): every Model an operation is given, inputs and results alike, is recorded when it appears and checked after each operation (named in the failure): its objects, attributes, block definitions, members, tables, document text and carried tables serialise as before, with as many pieces of user data. Threads: each entry measures its copy only under its own lock (two snapshots built at once measured some entries twice before, Sol's fourth review); after that the copy is only read, by the geometry ladder (one pair per object, so one thread per copy) and by the diff, tally and preview on Grasshopper's and Rhino's UI thread, one at a time (`ObjectEntry.Snapshot`). On the 10-storey building (2,985 objects) a Model's snapshot takes about 100 to 120 ms, as before the copies (memory measured noisily, 0.4 to 25 MB more per snapshot). The fingerprint's settling stays as a second guard. A tally's provenance matches a wired part to a merge's input by reference, so an input nobody wired never has its snapshot built. When Model Diff's B is empty and Compare with open doc is enabled, it keeps v2's live `SnapshotSource` for the open document and copies no Model, so a diff-only user pays nothing extra.

**Open Model replaces Snapshot (decided here; a stated breaking change).** Open Model does what Snapshot's Source and Saved did, and Filter Model does what its Layers filter did. To hold a snapshot back, put a Data Dam on a Model. The Snapshot component stays registered, hidden and marked obsolete, with its GUID and inputs, and outputs a Model, so v2 `.gh` files open and still work. What breaks: the "Model Snapshot" wire type is gone (Model Diff, its only consumer, takes Models), and Snapshot is no longer on the tab. v2 wasn't published, so this breaks nobody outside the repo.

### Components (v3)

| Component | Inputs | Outputs | What it does |
| --- | --- | --- | --- |
| Open Model | Source, Saved | Model | Reads a `.3dm` path (cached and watched by `FileVersion`), or the open document when Source is empty: live (debounced 400 ms, like v2's live Snapshot), or as last saved with Saved = True. The Model's name is the file name without extension |
| Filter Model | Model, Layers, Objects (0.3.0-beta.5) | Model | Keeps the objects on matching layers (v2 layer patterns) and, when Objects is given, only those objects (picked in Rhino), with the tables they need (the carry rules under Split Model). Replaces Snapshot's Layers filter |
| Merge Models | Models, Prefix | Model, Report | Combines parts into one Model. A clash is merged if identical, otherwise renamed and reported |
| Split Model | Model, rule inputs | Models, Names, Leftovers | One Model per part. Leftovers are an error |
| Nest Layers (0.3.0-beta.5) | Model, Parent, Layers | Model, Report | Moves top-level layers under a parent layer path; moved layers keep their ids. See "Nest Layers as built" |
| Add to Model | Model, Geometry, Layer, Name, Colour, User text, Key, Replace | Model | Adds Grasshopper geometry with attributes to a Model (empty = a new model). Replaces baking into the document |
| Write Model | Model, Path, Settings, Scope, Gate, Backup, Version (Run removed from v3a, 2026-11-30: see "v3a as built") | Result, Paths, Written | Diffs each Model against its file on disk and writes only when asked. Its body is the review |
| Model Diff | A, B, Settings, Scope, Gate | Result, Changes, Focus, Pass | As in v2. A and B also take Models; a list of Models on B is a tally |

Diff Settings, Diff Filter, Diff Preview and Stamp IDs don't change. Stamp IDs is still the only component that writes to the open document.

### Open Model

- **Source:** a path, or empty for the open document. A connected Source with no value is an error, never the open document (v2's rule for B).
- **Saved:** with Source empty, reads the open document as last saved. An unsaved document is an error.
- Files follow v2's file semantics exactly: the `FileVersion` cache, `FileWatch`, the solution-start check, and one follow-up for a file that changed while it was read. The live document follows the live Snapshot's rules: the debounce and the stale record. A Model of the live document is a copy taken at a known change count. Its provenance carries that count, so a downstream Write Model knows when the Model is out of date.
- Relative paths resolve against the `.gh` file's folder. If the `.gh` file is unsaved, a relative path is an error. The same rule holds for every path input in v3.

### Merge Models

**Inputs:** *Models*, a list; *Prefix*, optional. **Outputs:** *Model*; *Report*, one line per clash, rename, unit conversion and ID change (also shown as the component's remarks). Models merge in list order. The first is the *base*: its settings, current layer and carried tables win.

**Prefix (decided: customizable, no prefix by default).** With Prefix empty, layer paths stay as they are. Otherwise Prefix takes one item per model, or one item for every model; any other count is an error. The prefix is text put in front of each top-level layer's name: `{File}::` nests a model's layers under a parent layer named after its file, and `{File}-` renames its top-level layers. Prefixes apply to layers only. Blocks, materials, linetypes, dimension styles and groups follow the clash policy.

**Tokens** (proposed; Write Model's Path uses the same ones):

| Token | Value | Error when |
| --- | --- | --- |
| `{File}` | The model's source file name without extension (`structure` for `team/structure.3dm`). A Split part keeps its whole's file. For the open document, its file name | The model has no file (a new Add to Model model, an unsaved document) |
| `{Name}` | The model's name: the file name for Open Model, the part name for Split Model | The name is empty |
| `{Index}` | The model's index in the list, counted from 0 as in Grasshopper | Never |

Tokens ignore case. `{{` and `}}` are literal braces. An unknown token is an error that names it. A prefix that would give an empty layer name (`::Walls`) is an error. Parent layers created by a prefix get deterministic IDs, so the next run finds the same layers.

**Clash policy (decided: merge if identical, otherwise rename and flag, never silently overwrite).** For entries with the same name in two parts:

| Table | A clash is | Identical means | If they differ |
| --- | --- | --- | --- |
| Layers | The same full path, after the prefix | Same colour, linetype, material, print colour and print width. Visible, locked and expanded are working state: they don't count, the base's values win, and the Report says so | The later layer becomes `Walls (facade)` (its model's `{File}`, or `(2)` if it has none). Its objects follow it, and it is flagged |
| Block definitions | The same name | Same members, compared the way the diff compares definitions (geometry hashes, attributes, nested definitions) | Renamed to `Door-A (facade)`. That part's instances, nested ones included, point to the renamed definition |
| Materials, linetypes, dimension styles | The same name | Same properties | Renamed the same way; references follow |
| Groups | The same name | Never merged: membership in different files isn't the same group | The later group is renamed |
| Named views, document user text | The same name or key | Same value | Views are renamed; for user text the base's value is kept and the Report says so |

The Report also travels on the merged Model, so Write Model's body can show "1 block renamed on merge". A renamed entry that clashes again gets a counter (`Door-A (facade 2)`).

**Units.** The merged Model takes the base's units and tolerances. A part in other units is scaled about the origin into them, geometry and block definitions included. The Report lists it as a warning, e.g. "site.3dm: metres → millimetres, scaled ×1000". How annotations scale was checked in v3b: see "v3b as built". A part with a tighter absolute tolerance than the base gets a warning.

**Object IDs.** Unique IDs are kept. Two parts can hold the same object ID, which is common when files started from one template or one file was saved as another. Then the first object keeps it, and the later one gets a deterministic new ID, derived from its old ID and its model's index and file, so rerunning the merge gives the same IDs. The Report counts these. Layer and table IDs that collide under different names are handled the same way. Two objects that share a stable key (`diff:uid` or the Settings key) keep their user text, and a warning says Model Diff will pair only one of each.

### Split Model

**Inputs:** *Model*, then the rule's inputs. **Outputs:** *Models*, one per part, each named after its part; *Names*, the part names; *Leftovers*, lines of `layer (count)` for objects that match no part.

**Rules (decided for v3).** You choose the rule from the right-click menu (saved in the `.gh` file). The menu swaps the inputs, as Grasshopper's own variable components do:

| Rule | Inputs | Parts | Leftovers possible |
| --- | --- | --- | --- |
| **C. Named layer patterns (default)** | *Names*, a list; *Patterns*, a tree with one branch per name, one pattern per item | One per name. An object goes to the first part with a pattern that matches its layer | Yes |
| A. Top-level layer | None | One per top-level layer, named after it | No |
| B. Layer depth N | *Depth* | One per layer path cut to N levels (`Structure::Columns` at depth 2). An object on a shallower layer goes to that layer's part | No |
| D. User-text key | *Key* | One per distinct value (exact, case-sensitive) | Yes: objects without the key, or with an empty value |

Patterns are v2's layer patterns, one per list item, like Scope and Gate. There is no comma or semicolon splitting, because commas are part of layer names (decided). `Structure::*` matches the layers under `Structure` but not `Structure` itself, so a part that should hold both lists `Structure` and `Structure::*`. Names must be unique and not empty, and the number of branches must equal the number of names; otherwise it's an error. A part that matches nothing gives an empty Model with a warning, so the lists stay aligned with Names. Levels (Z bands) and a custom key computed in Grasshopper are not in v3 (see Roadmap: Later).

**Leftovers are an error, and nothing is written (decided).** If any object matches no part, Split Model outputs no Models and no Names, so Write Model downstream has nothing to write. The error lists the unmatched objects grouped by layer, with counts, largest first:

```
17 objects match no part, so nothing was split:
  Default  17
Add a catch-all part as the last branch, e.g. Names "rest", Patterns "*".
```

A leftover layer can be the parent of a layer a pattern matches, such as objects on `Structure` when only `Structure::*` is given. Then the message says so and suggests adding `Structure`. The message shows the first 12 layers and "and N more"; the Leftovers output has them all, for a Panel.

**What each part carries:**

- **Objects** keep their IDs and attributes. A part then diffs against the previous issue of that part as modified, not removed + added, and a tally matches by ID.
- **Layers:** every layer its objects use (the objects inside its block definitions included), plus all their parent layers, so the tree keeps its shape. Empty sibling layers are left out. Layer IDs are kept.
- **Block definitions** are copied into each part that uses them, nested definitions included, at any depth (decided). A definition that no part uses is in no part, and the component remarks on it.
- **Materials, linetypes, dimension styles:** those that its objects, layers and copied definitions reference.
- **Groups:** a group whose members fall into two parts is in both, each with its members there, and a warning names it.
- **Units, tolerances, named views, document user text and the carried tables** are copied into every part.

### Add to Model

**Inputs:**

- *Model*: optional. Empty means a new Model in the open document's units and tolerances, with no file.
- *Geometry*: a list.
- *Layer*: a full path per object. Missing layers and their parents are created, with deterministic IDs and default properties.
- *Name*.
- *Colour*: empty means ByLayer.
- *User text*: one branch per object, with `key=value` items, split at the first `=`.
- *Key*: optional. The user-text key that identifies objects, e.g. `Panel-ID`.
- *Replace*: false by default.

Per-object inputs follow Grasshopper's longest-list matching. **Output:** *Model*.

- **Stable IDs (proposed, from v0's Stamp IDs idea).** With a Key, an object's ID is derived from its key value, so the panel with `Panel-ID = F-0412` is the same object on every run: if it moves, it diffs as modified, not removed + added. An object without the key, or two objects with the same value, is an error. Without a Key, the ID is derived from the object's geometry hash, its layer, and its position among objects with the same hash and layer. Unchanged geometry keeps its ID; edited geometry gets a new one, which the diff still pairs by shape. Random IDs are never used: with them, an unchanged rerun would differ on every object and be rewritten every time.
- **An ID already in the input Model** is an error, unless Replace is True. Then the new object replaces the old one. This is the in-place update: Open Model → Add to Model → Write Model to the same file.
- Geometry is in the open document's units. If the Model uses other units, the geometry is scaled into them and a warning says so.
- Kinds in v3c: points, curves, surfaces, Breps, extrusions, meshes, SubD and text. Block instances, hatches and dimensions come later.

### Write Model

**Inputs:**

- *Model*: a list.
- *Path*: one per Model, or one template for all (`out/{Name}.3dm`, with the tokens above).
- *Settings*, *Scope* and *Gate*: as in Model Diff.
- *Run*: a Boolean for a Button, to write from the definition. *Removed from v3a (2026-11-30): see "v3a as built".*
- *Backup*: false by default.
- *Version*: the `.3dm` version, 8 by default.

**Outputs:** *Result*, one diff per file (for Diff Filter and Diff Preview); *Paths*, the resolved paths; *Written*, per file, whether the last write wrote it.

**The body is the review (decided).** Write Model is a frameless panel like Model Diff. Collapsed, its body has one row per file: the resolved path, then one of:

- *new file*, with its object count;
- *no change*, skipped;
- the Model Diff counts against the file on disk now (`+46 −12 ~131 · 3 layer events · 18,220 identical`), plus "changed by part" for a merged Model.

Select a file's row (or click **Open panel…**) to expand it into the full Model Diff review panel for that file, with A = the file on disk and B = the Model, and a back arrow to the file list. The **Write** button ("Write 3 files") is in the body and says what it will do. It is disabled while the review is stale, while a gate fails, or while any file has an error. The chips, the expanded file and the focused row are saved in the `.gh` file, as for Model Diff.

- **Path resolution.** `{Name}` is made safe for a file name: `::` becomes `-` (`Structure::Columns` → `Structure-Columns`), and `< > : " / \ | ? *` each become `_`. Missing folders are created on write, and the row says so. Two Models that resolve to one path (after making the names safe, and ignoring case) are an error. A path count other than 1 or the number of Models is an error. With no Model connected, or an empty list, nothing is written and nothing is deleted.
- **Unchanged files are never rewritten (decided).** The review diff uses tolerances and ignores some properties (data-only geometry, display order, a move inside one hash grid cell), so it can't decide whether to skip a file. Write Model also compares an *exact fingerprint* of the Model with one of the file on disk read as a Model. The fingerprint covers every carried property, with coordinates unsnapped, in a fixed order. If they are equal, the row says *no change* and the file is skipped. If they differ but the review finds no change, the row says "no reviewable change; 3 objects differ below tolerance or in ignored properties", and the file is written. A round-trip test proves that a written file, read back, has the Model's fingerprint. Any property that doesn't survive a round trip is left out of the fingerprint and documented.
- **Atomic per file (decided).** Each file is written to a temp file in the target's folder (so on the same volume), then swapped in with `File.Replace`, or `File.Move` for a new file. With Backup, the replaced file is kept as `name.bak.3dm`: one generation, overwritten by the next write. The name doesn't collide with Rhino's own `.3dmbak`, and the file opens directly. A multi-file write writes every temp file first: if any fails, none is swapped in. If a swap fails after others succeeded (say a file was locked in between), the result is reported per file: a set of files can't be swapped atomically.
- **What you saw is what is written.** Pressing Write binds to the plan the body shows: each file's Model, the `FileVersion` of the disk file that was diffed, and the settings. Just before writing, each target's `FileVersion` is checked again. A file that changed on disk since the diff is not written ("changed on disk since this review; review again"). The other files are still written, unless there is a Gate: then the whole write stops, as an issue set is all or nothing. A Model whose live-document source has changed since is stale: the body says "Model changed since this review", and Write waits for the next solution.
- **Target open or locked (built in v3a).** A target that is open as a document in this Rhino is refused ("open in Rhino: close it or write elsewhere"). Otherwise Rhino's next save would overwrite the write, and the open document wouldn't show it. A target that another program holds (a sharing violation on the swap) is not written, and neither is one with a Rhino lock file beside it (another Rhino session; check how Rhino 8 uses lock files). The row says why. A target that the open document references in a worksession is just a file: writing it is allowed, and Rhino's worksession refresh picks it up.
- **Version (built in v3a).** *Version* is 8 (the default) or 7. An older version is an error in v3, since SubD and other data need version 7 or later. If the file on disk is older than the version being written, the row warns: "file on disk is version 7; writing 8; set Version 7 to keep it". Render and analysis meshes are not written (Rhino rebuilds them on open), and the body says so once.
- **Gate.** With a Gate, a file whose diff fails the gate blocks the whole write, since an issue set is all or nothing. The failing file's row says why.
- **Write on every change (opt-in).** *Removed from v3a (2026-11-30): see "v3a as built".* A right-click option, saved in the `.gh` file and shown as a badge in the body. It writes after every solution that changes a file's plan. It is never on by default, and the loop rules below switch it off for any file it would loop on.

### Tally: Model Diff with a list of parts

A tally checks a whole against its parts: the merged model against the files merged into it, or a model against the parts it was split into. **A is the whole and B is the list of parts, whichever was made first.**

- **One verdict per component.** v2's rule becomes: one Model Diff gives one verdict, either a diff of one A with one B, or a tally of one A against a list of parts. Two or more Models on B make a tally, not several diffs; a single item is a normal diff. With several items on A, the first is still used, with a warning. This is a stated breaking change for B: in v2, several items on B meant "the first, with a warning".
- **How it matches.** The whole is matched against each part separately, using only the cascade's certain passes (1–3: stable key, GUID, geometry hash). Splitting and merging never move geometry, and fuzzy passes against a part that lacks most of the whole would pair the wrong objects. Table maps work as in a diff: a layer renamed by a prefix, or a block renamed on a clash, is one table event and no object rows.
- **What it reports:**
  - *Missing*: objects of the whole that are in no part.
  - *In two parts*: objects of the whole matched in more than one part.
  - *Extra*: objects in a part that aren't in the whole.
  - *Changed*: objects that matched but differ, in attributes or geometry.

  Each is grouped by layer and part. Table events (renames from prefixes and clashes, unit conversions, definitions in no part) are listed and never fail a tally.
- **Pass for a tally** is true when every object of the whole is in exactly one part, no part has an extra object, and no matched object changed. It is false otherwise, or when the tally is stale (as in v2). A tally always gives a Pass, with or without a Gate: the tally is the check. A Gate, if given, limits the tally to objects on matching layers. A tally doesn't use Scope, and a remark says so.
- **The panel** shows TALLY PASS or TALLY FAIL with the first reason; chips for Missing, In two parts, Extra and Changed; the rows, grouped by kind and layer; and an Accounted tab with how many objects each part holds. Diff Filter takes the kinds `missing`, `doubled`, `extra` and `changed`. Diff Preview draws missing red and extra green; doubled and changed are amber, as modified is.

### Evaluation order for writes

These rules extend v2's evaluation order and file semantics. They don't change how anything is read.

1. **A write never happens during a solution.** In `SolveInstance`, Write Model only plans: it resolves the paths, reads the files on disk (cached by `FileVersion`), diffs, fingerprints and shows the plan. Writing happens on Rhino's UI thread after a solution ends (`SolutionEnd`), never while one runs. So no reader in the same definition ever sees a file change mid-solution because of DittoHopper. v2's out-of-scope case, "a file written by an upstream component during the same solution", therefore can't come from Write Model.
2. **What triggers a write:** a click on the body's Write button, a True on Run, or an auto-write (Run and auto-write were removed from v3a: see "v3a as built"; in v3a only the click writes). A click during a solution waits until the solution ends. If that solution changed the plan, the click is dropped and the body says "the review changed; check it and press Write again". A True on Run commits the plan of the solution in which Run was True, after that solution ends, and only if Write Model had no error in it.
3. **After a write**, Write Model records each written file's new `FileVersion`, expires itself, and asks for one solution after the 400 ms file debounce. That solution's plan should say *no change* for every file it wrote; if not, a warning says the written file differs from the Model (a round-trip loss). Every other component that reads a written file is expired by `FileWatch`, as for any file change, through v2's paths: the watcher, its debounce, and the solution-start check. Such readers include Open Model, Model Diff with a path, and a Write Model that writes elsewhere but shows that file.
4. **No loops.** A write can change its own input: Open Model reads `out/a.3dm` → Add to Model → Write Model writes `out/a.3dm`. The rules:
   - A Model's provenance lists every file it was read from, through every component. If a target is among its own Model's sources, auto-write is off for that target, with a remark ("out/a.3dm is read upstream; press Write"). A manual Write is allowed: it's a deliberate in-place update, and the next review shows what a second write would change.
   - The solution started by a write's own refresh never auto-writes. Follow-ups don't chain, as in v2.
   - An auto-write never writes content that this component last wrote to that file (compared by fingerprint), and writes each target at most once per solution.
   - A safety net covers loops the provenance can't see, such as another definition that reads and writes the same files, or a Pass that gates something upstream. If a target is auto-written five times within a minute, auto-write switches off, with a warning.
5. **Undo.** A write isn't on Grasshopper's or Rhino's undo stack. Backup keeps one generation, and the body says when Backup is off.

### Safety rules (summary)

- Nothing reaches disk until the Write button is clicked (Run and the opt-in auto-write were removed from v3a).
- Unchanged files are never rewritten. The test is the exact fingerprint, not the review diff.
- Writes go to a temp file, then swap in. All temp files are written before any swap. A `.bak.3dm` is optional.
- The file written is the one reviewed: a file that changed on disk since the review is not overwritten.
- A clash on merge is merged if identical, otherwise renamed and reported. Nothing is silently overwritten.
- A split never drops an object: leftovers are an error, and nothing is written.
- Rhino's open document is never written, and a file open in Rhino is never overwritten.
- No network, as always: the authoring components read and write only the paths you give them.

### v3a as built (2026-11-30, after review round 13)

v3a (0.3.0-beta.1) implements the sections above. The RhinoCommon 8.20 APIs and the Win32 file calls were spiked first. Sol's reviews of PR #12 found unintended overwrites, skipped changes, silent losses, path aliases and a write loop (round 1); a remaining overwrite window, partial batches, writes outliving their request and data the writer dropped without saying (round 2); then staging files reachable by path, lost access rules and streams, tables the fingerprint missed, silent custom units and fragile journals (round 3); then custom page units, the current layer, a live check narrower than the fingerprint, a concurrent save to an absent target, and journal entries written after the step they describe (round 4); then journal states again, a live check that compared a filtered Model with the whole document, SubD in blocks, and the current layer before Rhino 8.36 (round 5), after which the journal was dropped for side files with fixed names; then a Clean up that could delete a user's file (round 6, answered with the Recycle Bin) and, in round 7, could still move another program's save or delete for good while saying "recycled", an auto-write exclusion lost on reopening, a malformed SubD that could compare equal, a reservation handle leaked on a full disk, and an empty folder left behind; and in round 8, an exclusion lost when the project folder is renamed, SubD child chunks whose CRCs weren't checked, a folder rollback that could remove another program's folder, and a rolled-back reservation left unnamed; and in round 9, an exclusion saved relative to the .gh that binds to another file when only the .gh moves, after which the per-target exclusion was replaced; and in round 10, a lockout kept only in the definition (as Auto off), which undo, an unsaved or older definition or a legacy one could lose, so the lockout moved onto disk; and in round 11, automatic writes still able to replace a recovered target across sessions, after which auto-write was removed; and in round 12, Run fired by Undo or Redo of a connected toggle, and Run's pause lifting by itself; and in round 13, five more paths through Run's own machinery, after which the Run input was removed. The fixes below answer all thirteen. This section records what was found, the reviews' fixes, and every place the build differs from the text above, which it overrides.

**Where things live.**

- Core (Rhino-free, unit tested):
  - `FileVersion`;
  - `ExactHash`, `Fingerprint` (immutable: adding makes another) and `ArchiveNormaliser`;
  - `NameUuid` (RFC version 5, namespace `8c9d3f2e-5b7a-4e61-9f0d-3a2b1c4d5e6f`);
  - `PathTemplate`, `WritePaths`, `PathIdentity` and `NativeFile` (the Win32 calls: an exclusive open, identity and version through a handle, a non-replacing rename and a delete through it);
  - `FilePlan` and `WriteSummary`;
  - (Run's loop guard, `RunLimit`, was removed with the Run input in round 13.)
- Rhino:
  - `Model`, `ModelBuilder` (internal) and `ObjectEntry`;
  - `ModelOrigin` (the provenance record, so that the snapshot reader's internal `ModelSource` keeps its name);
  - `CarriedTables`, `ModelReader`, `ModelFingerprint`, `ModelWriter`;
  - `ModelWrite` (staging, the locked commit, side files and Clean up);
  - `ModelFiles` (the one file cache);
  - `ModelFilter`, and `ModelFilterV2` for the obsolete Snapshot.
- Grasshopper:
  - Open Model and Filter Model (on a new "Model" panel), Write Model (on "Write"), and the obsolete Snapshot;
  - `UiQueue`, where every write waits for the solutions to end;
  - Model Diff and Write Model share `ReviewPanel` and `ReviewAttributes` through `IReviewHost`.

**The Model.**

- *Immutable from outside (review probe 8).*
  - An entry's geometry and attributes are private. `ObjectEntry.Geometry`, `ObjectEntry.Attributes` and `RhinoSnapshot.GeometryOf` hand out copies, and the public `ObjectEntry` constructor copies what it is given.
  - Table entries (layers, materials…), `BlockEntry` and `ModelBuilder` are internal; their names and counts are public.
  - `DiffScene.Item`'s geometry is internal.
  - A test checks by reflection that no public member exposes a shared Rhino object.
- *Table references.* References in attributes and layers stay indices, as in a `.3dm`. Each table entry keeps its base source's `Index`, so a filtered Model keeps the numbers of the entries it keeps; the writer renumbers tables and every reference, a hatch on a built-in pattern keeping its own.
- *Copying entries out.* Table entries are copied out of a file with `EnsurePrivateCopy`, and geometry and attributes with `Duplicate`. The file is then closed.
- *Snapshot caching.* Each entry caches its snapshot record under a key that names only the table names its hash uses (`GeometryHasher.NamesKey`), so a filtered Model reuses every record (tested by counting).
- *Snapshot geometry.* A Model's snapshot owns no geometry: disposing it does nothing, and it shares the entries' private geometry; only a bare surface gets its own Brep copy.
- *Canonical paths.* Provenance paths are canonical for display (`PathIdentity.Canonical`); files are compared by identity (see Paths).
- *Block definitions.* A `BlockEntry` keeps the definition's user text and a private copy of the definition as read, so the writer carries the first and checks itself against the second.

**The fingerprint (review probe 6; coordinator decision: "when in doubt, it differs").**

- *What it compares (round 2, blocker 5).* A file is skipped only when the file on disk, **read as it is**, has the same fingerprint as the **candidate**: the file this write would put there, in the chosen version. The candidate is the Model built (`ModelWriter.Build`), serialised in that version, and read back as any reader would read it (`Model.FingerprintFor(version)`); the file on disk is read from its bytes (`ModelFingerprint.OfBytes`, cached per file version), never rebuilt through the writer. So anything the file holds that the writer would drop shows as a difference, and the .3dm version is part of both. A file DittoHopper wrote is skipped next time; a file Rhino saved (views, render content, settings the Model doesn't carry) is rewritten.
- *What it is.* The full persisted form of a file. That covers:
  - every object, layer, material, linetype, dimension style, group, hatch pattern and block definition (its members included), each as opennurbs serialises it (`ToJSON`, user data included, no render or analysis meshes);
  - every public property of the settings (render settings included), the notes, the earth anchor and the named construction planes;
  - document user text, the preview image, and lights.

  There is no field selection, and no lossy substitute: the earlier SubD-control-net and plain-text forms are gone.
- *Normalised, each only because a round trip proved it volatile, each with a test that it is not content.* `ArchiveNormaliser` parses only the framing whose meaning is known (round 2, item 7): an object's class chunk, its class id, data and user data chunks, and each user data's version byte and header chunk. Everything else, every user data payload and an object's own data included, is kept byte for byte, so bytes that merely look like a nested object are never touched. Lengths are checked without overflow.
  - the user data copy count (`m_userdata_copycount`, which every copy moves): a positive count becomes 1 and 0 stays 0 (0 means the user data is never copied), and the header chunk's CRC, derived from it, is left out;
  - block definition member ids, which every `AllInstanceDefinitions.Add` reassigns: cleared only in the definition's member list (a count, then exactly those ids in order, inside the one chunk its data is), with the CRCs around it; a member's own id is blanked in a copy of its attributes through the API, not found in the bytes;
  - derived caches a write, a snapshot or a review computes (bounding boxes, a Brep's solid flag, a mesh's closed, manifold and solid orientation flags), settled before serialising. A cache the fingerprint doesn't settle makes it depend on what was asked of the geometry before: 0.3.0-beta.3's Write never settled on a merge with an open terrain mesh, because Write Model's review took the Model's fingerprint, then the tally's snapshot asked the shared mesh whether it is closed (its topology summary), and every later write carried the flag the fingerprint didn't (fixed in 0.3.0-beta.4; every geometry kind checked, only an open mesh's closed flag moved; Sol's review of PR #16 found a mesh's manifold flag, `IsManifold()`, and its solid orientation cached and serialised alike, so they are settled too).

  Not normalised, so the file is rewritten each time: user data nested inside an object's own data (a Brep face's).
- *SubD (round 5, blocker 1; rebuilt in round 7, item 4).* A SubD's data holds `GeometryContentSerialNumber`, a runtime counter every read and copy moves, and the CRC that follows from it. It is normalised wherever a SubD appears (objects, block definitions' members): the SubD is round-tripped twice through its own serialization (`ToJSON`/`FromJSON`, so user data and all stay), and `ArchiveNormaliser.ClearVolatile` clears the counter only when the SubD and both copies parse as the known layout, in the same places (`ArchiveNormaliser.SubDLayout`, from openNURBS's `ON_SubD::Write` and `ON_SubDimple::Write`, measured on Rhino 8.36): the class chunk is exactly the whole serialization; its content is the class id, the class data, then whole chunks to its end; the class data holds the presence byte `1` and then exactly one anonymous chunk (`0x40008000`) to its CRC; that chunk holds version 1.*minor* (minor 0 to 4; a higher one isn't known), the level count, three maximum ids, a 48-byte box, one anonymous chunk per level, then by minor version a byte and the texture mapping tag's chunk (1), the symmetry's chunk (2), the 8-byte counter (3), and a bool, a uuid, a bool and the face packing hash's chunk (4), to its end exactly. Every chunk is bounded by its parent, a chunk with a CRC must hold at least its CRC, and every CRC is checked, children included (round 8, item 2): an openNURBS chunk's CRC covers the bytes written directly in it, its nested chunks left out (measured; the class data's CRC is that of its presence byte alone). The children's layouts, measured on Rhino 8.36: a level, the texture mapping tag and the symmetry are leaf chunks (a level begins with version 1); the face packing hash is version 1.*x*, two bytes, then up to three pairs of a count and a leaf hash chunk (8, 12 and 6 for a box: vertices, edges, faces), its CRC leaving those chunks out. A bad CRC anywhere (Sol's fixture: a flipped level-chunk CRC) means no layout: compared raw. Then every byte that differs between the SubD and its copies must be inside the counter or that CRC; the counter's 8 bytes (the field the layout bounds, never beyond it: a counter that carries, 0xFF to 0x100, changes a byte no copy changed) and the CRC are cleared. Anything else, a malformed, truncated or unknown archive, or a difference anywhere else, leaves the bytes as they are: compared raw, rewritten, never wrongly skipped; the parse never throws (Sol's round-7 repros: an invalid nested length, a CRC-only chunk, truncated data, no presence byte, each compared raw; every truncation and single-byte change tested). User data is never touched. The SubD and each copy are settled alike first: the level data serialises cached bounding boxes, which a copy lacks until they are computed, and round 6's looser mask had been clearing those. A file holding SubD is skipped when unchanged.
- *Regression fixtures.* Each of these changes the fingerprint, with a test per family:
  - object user strings;
  - layer colour and locked;
  - material shine;
  - PBR roughness;
  - `DimensionStyle.SuppressExtension1`;
  - notes visibility;
  - text bold and italic;
  - a hatch's pattern;
  - render image size;
  - a SubD's user string and edge sharpness.

  Against the fingerprint of 3c63e9f, the PBR, notes and hatch edits went unseen, and the other seven families failed their round trip.
- *The audit (round 2, blocker 5 and 6).* Building the candidate also checks it: each object (block members included) and each block definition read back from the built file must serialise as what it was meant to be (the Model's geometry, its renumbered attributes, the definition as read), normalised as above. Whatever differs is listed by kind before Write ("2 Point objects can't be written exactly…"), per version, never called "no change". Text (its own listed loss) isn't compared.

**The write (review probes 1, 2, 4, 5).**

*Threat model (coordinator decision, round 3).* The write protects against:

- ordinary concurrent saves by people and programs: Rhino, other users on a share, sync clients;
- crashes and exceptions at any step;
- power loss, as far as the file system allows (every staged file and placeholder is flushed to disk);
- DittoHopper's own bugs.

Out of scope: a hostile local process deliberately tampering with DittoHopper's side files during a write. Such gaps are still closed where that is cheap and natural: the staging files and the targets are held by handles with no sharing, so they can't be swapped by path.

*No journal (coordinator decision, round 5).* Rounds 2 to 4 kept a journal beside each target; each review found new states it could misreport. It is gone: the side files' fixed names and contents are the whole record, and their presence says how far a write got. For a target `X.3dm`:

| On disk | What happened | The row says | Clean up |
| --- | --- | --- | --- |
| `X.3dm.dittohopper-staging` | stopped after staging, before the new file went in | "a previous write left its staging file, X.3dm.dittohopper-staging, beside it" | moves it to `.dittohopper-recovered\X.3dm.dittohopper-staging` |
| `X.3dm.dittohopper-placeholder` | stopped while reserving an absent target (round 6), or its partial placeholder couldn't be removed (round 7) | "a previous write was interrupted while reserving this name; it left X.3dm.dittohopper-placeholder beside it" | moves it to `.dittohopper-recovered\X.3dm.dittohopper-placeholder` |
| `X.3dm.dittohopper-original`, no `X.3dm` | stopped after moving the original aside | "a previous write was interrupted; your original is at …" | moves it back (never over a file) |
| `X.3dm.dittohopper-original` and `X.3dm` | stopped after the new file went in (or its backup name was taken) | "interrupted after the new file was written; the previous version is at …: keep or delete it yourself" | nothing: it never deletes an original; it explains |
| `X.3dm` holding exactly the placeholder marker | stopped after reserving an absent target | "interrupted before writing; this is an empty DittoHopper placeholder" | opens it exclusively, checks the marker through that handle, and moves it through the same handle to `.dittohopper-recovered\X.3dm`; anything else there is left alone |

While any side file is there, the target's row is an error and the write refuses it; the row's **Clean up** does only what the table says. A file is a placeholder only when its content is exactly `DITTOHOPPER-PLACEHOLDER v1`, a line break, the target's leaf name (compared without case, as Windows names are) and a line break: an empty file, or anything else, is the user's.

*Nothing is ever deleted; Clean up moves leftovers to `.dittohopper-recovered` (coordinator decision, round 7).* Round 6 sent them to the Recycle Bin; Sol's round-7 review showed that wrong twice over: the bin was reached by path after the check (another program's completed save could be what got recycled), and Windows can delete for good while reporting success. The Recycle Bin path is gone (no `SHFileOperation`, no shell). Each leftover is now opened with no sharing (`NativeFile.OpenExclusive`), so nobody can change, replace or move it meanwhile; the placeholder is verified through that same handle (its exact marker, read through it); then it is renamed through that handle (`SetFileInformationByHandle`, `FileRenameInfo`, ReplaceIfExists false) into `<target folder>\.dittohopper-recovered\`, to its own name or, when that is taken, `name (2)`, `name (3)` and so on, never over a file. The same volume, so a rename: atomic, no copy, no quota, no shell. The row says where each went: "moved the staging file to .dittohopper-recovered\X.3dm.dittohopper-staging; delete it when you're sure". Where the move can't be done (the folder can't be made, a junction to another volume, an access error, the file held open), the file stays where it is and the row says so. Moving an original back to a missing target is unchanged: a non-overwriting rename through its handle. DittoHopper deletes nothing a user could own: the only deletes left are of its own files, through the handles it created them with (a staging file or placeholder discarded within the write, an original replaced without Backup).

*Auto-write: removed from v3a (2026-11-30, coordinator decision, round 11).* Rounds 8–11 showed that keeping a recovered original safe from automatic writes needs cross-session locking; revisit later with automatic writes that always keep a backup. Each round's safeguard opened a new path: a per-target exclusion saved with the definition (rounds 6 to 8: lost on reopening, then a relative path binding to another file), the component's own Auto switched off (round 9: undone, unsaved, older or legacy definitions), an on-disk marker (round 10: a marker that can't be created, a queued write racing another session's Clean up, an access error read as "absent", another session's live staging file). Writes now happen only on a press of Write or a Run press (edge-triggered, once per False → True), both through every check above; Sol agreed throughout that a press may write after a recovery, the user's intent with the review in front of them. Removed: the "Write on every change" menu item and the panel's AUTO badge, the setting, the queueing of automatic writes, the on-disk `.dittohopper-autowrite-off` marker and the switch-off (git history: 73b1d92, fe0f3b5, b86b05a, be9e575). Kept: Run's loop guard (`RunLimit`: five Run writes of one file within a minute, and Run waits until you press Write); the interrupted-state block (a row with recovery side files is refused until Clean up). A definition saved with "Auto" True, or with round 7/8's `ManualOnly` exclusions, reads without error: both are ignored (no path resolved) and the component says "Write on every change was removed in 0.3.0-beta.1; use Write or Run." *Clean up and an active write (round 11).* Clean up opens each side file exclusively before it moves it, so a file another write (in another session, say) still holds is never moved: the open fails, the file stays, and the result says "left X in place: it is in use by another write (or another program)".

*Reservation and folders (round 7, items 5 and 6).* An absent target's placeholder is owned by the write from the moment it is created, before its marker is written: a full disk (or any failure) while writing or flushing it removes it through its handle and closes it. Where Windows refuses even that delete, the handle is closed all the same and the outcome names what was left ("target.3dm.dittohopper-placeholder (Windows error 5) couldn't be removed …: the next review shows it"); the next review shows it and Clean up moves it aside. Folders (round 8, item 3; round 9, item 1): each missing level is created on its own, shallowest first, and opened in the same call (`NtCreateFile` with `FILE_CREATE` and `FILE_DIRECTORY_FILE`, which never succeeds on an existing folder), held without delete sharing until the write ends: nobody can delete, rename or replace it meanwhile, so the folder held is the one this write created (round 8 identified it through a second open just after creating it, a window in which another program could have put its own empty folder in its place). A level another program creates first is not this write's and is never held. When the write ends with a held folder still empty (nothing was published into it), it is removed, deepest first, through its handle, and every folder handle is then closed in a `finally` whatever the removal did (round 10, item 4) (delete-on-close, closed at once so its parent can go next; Windows refuses it for a folder that isn't empty by then). A level whose creation fails leaves the levels already made recorded, so they go too. Not after a crash: a crash leaves everything as it was.

Rollback names what it couldn't remove (round 8, item 4). Every path that gives up a target (a later file of a stopped batch, an unexpected error, a failed publish) discards its staging file and releases its reservation through their handles; where Windows refuses a delete, that file's outcome names the file left, in full, with the Windows error (a reservation's path is tracked across its rename into place, round 9, item 2, so it is named where it is even when Windows can't give a handle's path) ("C:\…\second.3dm (Windows error 5) couldn't be removed and is left there: the next review shows it"), and never calls the target untouched.

No step ever overwrites an existing file, and the file replaced is exactly the one the review saw (round 2, blocker 1):

- *Checks.* Every target is checked first: its version, or still absent; not open in Rhino (by file identity, every open document, headless ones included: `RhinoDoc.OpenDocuments(true)`); no lock file; not held.
- *Staging (round 3, item 1).* Each file's bytes are made in memory (`File3dm.ToByteArray`) and written to its staging file `X.3dm.dittohopper-staging`, created exclusively (`CREATE_NEW`) beside the target, through a handle held with no sharing from creation until the write ends (`NativeFile.CreateExclusive`). It is published by a rename through that handle and discarded through it (delete-on-close), never by path, so nothing can swap it in between. A staging file that fails after it was created is discarded, and so are the folders the write made (round 2, item 9); one already there is an earlier write's, so the write refuses.
- *Locking (round 3, item 3).* Once all are staged, every target is checked again and each existing one is opened with no sharing at all (`NativeFile.OpenExclusive`), its version read through that handle. Every lock is held for the whole write: until it ends nobody else can open, change, rename or delete an existing target. A target the review saw absent is reserved (round 4, item 4; coordinator decision), atomically (round 6): the marker is written and flushed in `X.3dm.dittohopper-placeholder` (`CREATE_NEW`), then renamed through its handle to `X.3dm` (never over a file) and held with no sharing until its new file replaces it, so a crash leaves either that side file or a complete marker. A concurrent save to any target, existing or absent, then fails for the other program instead of being lost, so a write stays all or nothing until its first replacement. A file that appeared at an absent target before it could be reserved is a conflict that stops the whole write (Sol's three-job repro, round 3). On abort, or when a publish fails, the placeholders are deleted through their handles (round 5, blocker 3a); a crash leaves one, which the next review recognises by its marker.
- *What the replaced file carries besides its content (round 3, item 2).* Before the first replacement, each original's named data streams are copied onto its staged file, and its security: the access rules always (checked identical afterwards, or the file isn't replaced: a write must not change who can open it), the owner where permitted (another user's owner needs a privilege; then the new file is the writer's, and the outcome says so). Both through handles: the original's stream opened relative to its lock, `FileSystemAclExtensions` on both handles. `:Zone.Identifier` is copied like any stream, so a file keeps the original's mark and never gains one. The SACL (auditing) isn't copied: reading it needs a privilege ordinary users don't have. The backup is the original file itself, renamed, so it keeps its own. If a stream or the access rules can't be copied, nothing is written.
- *All or nothing until the first replacement (round 2, blocker 2), for every write, Gate or not.* Any failure so far stops the whole write: every staging file and folder it made is removed and every target is as it was. The plan already blocks Write while any file can't be written, so this is the same rule at write time.
- *The commit, file by file (round 5).* The original is renamed, through the handle that verified it, to `X.3dm.dittohopper-original` (the rename never replaces). The staged file is renamed to the target through its own handle, refusing to replace a file; over an absent target, the commit's own placeholder is deleted through its handle just before (the only file this commit ever removes from a target's name). Then the original is renamed, through the same handle, to a backup name that overwrites nothing (`name.bak.3dm`, then `name.bak-2.3dm` and so on, never a path of the plan), or marked to be deleted when the handle closes (no Backup). A crash at any step leaves the side files of the table above. `ReplaceFile` is no longer used: it replaced the target without a lock, and could overwrite the backup name.
- *Failures after the first replacement.* The write stops there. Files already replaced stay written; the rest are untouched and say so ("the write stopped at two.3dm"). For the file that failed: when the move in fails and the target's name is free, the original is put back; when a file appeared at the target, it is left alone and the original stays at its recovery name; when the backup name was taken in the moment before, the new file is in and the old one stays at its `-original` name, the user's to keep or delete. Every outcome names each path.
- *Failures (round 3, item 7; round 4, item 5; round 5, blocker 4).* Any failure in this process once the original is aside, an exception included (Sol's repro: one right after the move aside), puts the original back at once when its name is free, discards the staging file, and ends in an outcome; otherwise the outcome says exactly where the original is. No exception anywhere in a write (an `InvalidOperationException` once everything is staged, say) ends without an outcome for every file, and before the first replacement it also removes every staging file and placeholder. A test-only `Interruption` stands for a crash (power cut, Rhino stopped) and is the one thing the write lets through, so the tests can leave side files as a crash would.
- *No write during any solution, and none outliving its request (round 2, blocker 4).* A click on Write is posted to the UI thread (`UiQueue`, run on `RhinoApp.Idle`, waiting while any definition is solving), bound to its definition and component, a review generation, the plan it saw (`PlanKey`: every file's plan key, the version, Backup and the gate), and the live document a blank-path Open Model read with the active-document switch count. The generation moves on every expiry of the component (any input change, even with the solver off), every edit, removal, unload and close. At commit the request is dropped, with the reason on the bar, when any of these changed, or when another document became the active one. A nested definition's `SolutionEnd` therefore can't write while the outer solution runs. A click made during a solution is bound to all of this at the click, not when the solution ends, so another definition shown in between, or another Rhino document for a live Model, drops it too (HopperCode activates both from its own callbacks). A queued write that throws leaves the others queued.
- *The 10-second bound.* A request that can't run within 10 s of being posted (`UiQueue.TimeoutMs`) is dropped with a remark, never run late. Each request's deadline is checked just before it runs (round 3, item 4), so an earlier request that took long can't push a later one past its bound. It is posted when the solution that planned it ends and normally runs within milliseconds; anything still blocking it after 10 s (a long outer solution, a dialog, a command) means the user has moved on, and pressing Write again costs one click.
- *Run: removed from v3a (2026-11-30, coordinator decision, round 13).* In v3a a file is written only when the user clicks **Write** on the component: the explicit, reviewed action Sol has accepted throughout. Rounds 11 to 13 showed a programmatic trigger needs ever more guards, as auto-write did (round 12: Undo or Redo of a connected toggle firing Run, Run's pause lifting by itself; round 13: undo through a cluster owner, an unlock replaying an undo-restored edge, a display-only undo swallowing a real press, the fifth write not latching, the pause not surviving reload, paste or a rename). Programmatic triggering (Run, auto-write) can come back later, designed with an always-keep-a-backup rule. Removed: the Run input, its edge detection, `RunLimit`, the Undo/Redo suppression and `DittoComponent`'s `UndoStateChanged` subscription (nothing else used it); git history keeps them (6e57438). A definition saved by an earlier head with a Run input loads without error: Grasshopper reads inputs by index, so Write Model finds the saved Run input by name, reads Backup and Version again from the chunks that are theirs (the Run chunk would otherwise land on Backup, with its source), ignores Run, and says "Write on every change and Run were removed in 0.3.0-beta.1; use the Write button." A test puts a definition through many solutions with changing inputs, undo and redo, a reload and pastes, and finds nothing posted or written until one click writes once.
- *A live document's Model (round 4, item 3; round 5, blocker 1).* It is checked again just before writing (`ModelReader.LiveSettingsChanged`): the live source document is compared with the source as it was captured, never the derived Model with the whole document. Each live provenance record keeps the whole Model captured from the document (`ModelOrigin.Captured`), carried through Filter Model and every other derivation; at commit the document's whole fingerprint is recomputed and compared with that one's: objects, every table, the settings, named views, everything the fingerprint compares, so a change no event counts (a named view deleted, say) still stops the write, and a filtered Model of an unchanged document is written. SubD needs no exception any more (it is normalised). It costs one more fingerprint of the document per write, the same work the plan does; within one write each live document is captured and fingerprinted once, however many rows come from it (round 6). A change no event counted is counted then, so the next solution reviews the document as it is. `DocumentChanges` also counts relative tolerance, page settings, the base point, notes, the earth anchor and document user text (`UserStringChanged`).
- *Side files* are named after the target (`X.3dm.dittohopper-staging`, `X.3dm.dittohopper-original`); a write that ends leaves none, and only an interrupted one leaves them (the table above).
- *Lock files.* The lock file is checked as both `name.rhl` and `name.3dm.rhl`. Which one Rhino 8 writes is **unverified**: it needs an interactive Rhino, which the tests never start.

**Paths (review probe 3).**

- *Token values.* `::` becomes `-`. Any other value that isn't one file name is an error naming it, instead of the design's `_` replacement: a dot segment, a path separator or another character a file name can't hold, a trailing dot or space, or a device name.
- *Partly qualified paths* (`C:file.3dm`, `\file.3dm`) are errors.
- *Paths Windows would rewrite are rejected, not interpreted (round 2, blocker 3):* extended and device paths (`\\?\`, `\\.\`), and any segment ending in a dot or a space (Windows drops those). Blanks around the whole path are trimmed as input text.
- *File identity.* Targets, collisions, backups, Rhino's open documents and the upstream-provenance guard compare files by identity (`PathIdentity.Of`): an existing file is its volume serial number and file index (`GetFileInformationByHandle`), so an 8.3 name, another casing, a link or junction, a hard link and a share of the same disk (`\\localhost\C$\…`, Sol's repro) are one file; a path that doesn't exist yet is its nearest existing folder's identity plus the rest of the path without case. Round 1's canonical path string missed the share.
- *When identity can't be confirmed (round 3, item 10).* A file index is trusted only on NTFS, ReFS and CSVFS, and only when it isn't 0: FAT and exFAT number files by their directory position, and some network servers give no stable index. Elsewhere, or when the query fails, files are compared by canonical path, the row says "this drive can't confirm file identity; aliases may not be detected".
- *Unsaved definitions.* A relative path while the `.gh` file is unsaved is an error on every path input: Open Model, the obsolete Snapshot, Model Diff's A and B, and Write Model. In v2 such a path was taken relative to the working folder.

**What RhinoCommon 8's `File3dm` can and can't carry (review probe 7, item 11).**

- **Carried:**
  - **lights** from a file, with their ids and attributes, each on its layer as the Model has it, renumbered (round 2, blocker 6). `File3dm` can't add a light from its geometry, but it copies a light object from another file's table, so the carried tables keep a file's lights as objects; the layer is then set on the added object. (`FindId` doesn't see a light in a `File3dm`: lights are found by enumerating.)
  - **geometry user text** on every writer path (round 2, blocker 5): adding a point or text to a `File3dm` drops it, so it is set again on the object added; block members too;
  - **block definitions' user text**, at every nesting level (each definition is an entry of its own), set before the definition's id;
  - **render settings**, copied property by property and checked whole by their serialization (a partial copy is reported);
  - the **preview image**, named construction planes, notes (visibility included) and the earth anchor;
  - **named views** (round 3, item 5), from a file or the open document;
  - **every file setting** RhinoCommon can set (round 3, item 6): display modes and precision, linetype scale, meshing parameters, grid defaults, the current colour and the rest, copied by reflection and checked one by one after the build (`CarriedTables.Uncarried`), so one that doesn't come back as the source has it is a listed loss. RhinoCommon's settings colour getter and setter disagree about alpha (each copy flips it); the copy compensates, and the check confirms. The current layer is the Model's. From the open document, every setting it exposes under the same name.
- **Listed as losses before Write, never dropped silently:**
  - **text** formatting: `AddText` writes plain text with its words, height, plane, font and justification. The audit compares each text as read back with the Model's by what it shows (`ModelFingerprint.TextLook`): every public property of the text (orientation, dimension scale, rich text as Rhino normalises it, justification, mask, wrapping, rotation, DrawForward, and whatever a later RhinoCommon adds) and its effective dimension style (parent with overrides) whole, as the tally compares a member annotation's style, with only identity set aside (which style entry, the font's table index, the effective style's id, index, name and parent). Any difference is a formatting loss; a plain text written as plain text is none (0.3.0-beta.4; every text was listed before). A list of fields (the first beta.4 head) missed an InView text written InPlane and a dimension scale of 5 written as 1 (Sol's review of PR #16). The look is taken from a copy with its rich text settled: a text just read reports its rich text in another form until first asked, and reading a text's `UserDictionary` attaches one. Values are compared strictly (`ModelFingerprint.Exact`): a font by every field (face, family, weight, bold, italic…), RhinoCommon's planes, points, vectors and intervals by their properties; a value it can't compare (an unknown type, a getter that throws) is unverifiable and counts as a loss. A text's user data (its user data chunks, compared byte for byte, taken apart only in the exact layout opennurbs writes, a 20-byte class id and an end chunk whose value is 0 included, else the whole bytes) and its attributes are audited as any object's are;
  - an open document's **lights** (RhinoCommon writes lights only from a file);
  - **model views** (the viewport layout): RhinoCommon's `File3dm.AllViews` and `AllNamedViews` return one shared table (whichever is read first), and reading `AllViews` first empties both, so model views can't be read or written; DittoHopper never touches `AllViews`, and every file on disk a write would replace is marked "not checked" for them. (Round 1 said named views couldn't be read either: a headless document can't make one, which hid that `File3dm` reads them.) Named views are carried (below);
  - **Rhino 8 render content, embedded files** and other plug-ins' **document data**, both in the Model and in the file on disk that the write would replace. Plug-in data that every written file regains (found by writing an empty file once) isn't reported.
- **Dimension styles.** Adding plain text can add a style named after the font; the writer deletes any style the Model doesn't have. A file with no dimension style gains Rhino's default on write, so Filter Model keeps every style: a deviation from the carry rules, which list referenced styles only.
- **Block definition ids.** `AllInstanceDefinitions.Add` gives a new id. The writer sets the Model's id on the added definition (verified to persist) and writes nested definitions first.
- **Anything else** the writer can't carry (another plug-in's user data on a point, a definition's units) is found by the audit and listed before Write.
- **Every ModelSettings field is checked (round 4, item 2).** Units, the three tolerances and the current layer each have a check against the file a write builds (`ModelFingerprint.SettingsChecks`); what comes back otherwise is a listed loss, and a test asserts the checks cover every field, so one added later can't be dropped silently. The current layer is now read from a file too (it was left unset, and the written file's current layer reset), carried by id (layer ids survive renumbering) and written; when a filtered Model doesn't hold it, that is listed. `File3dmSettings.CurrentLayerId` exists only from Rhino 8.36 (round 5, blocker 2): on Rhino 8.20 to 8.35 the current layer is unknown, never silently null, and every file lists "its current layer can't be carried on this Rhino version" before Write.
- **Custom units block the write (round 3, item 6; round 4, item 1: page units too).** `File3dmSettings` exposes the unit system but not a custom unit's name and scale (only `RhinoDoc` does), so a written file would silently get another scale: Sol's SurveyLink (0.201168 m) would become 1 m per unit. A Model in custom units, model or page (layout) units alike, is therefore an error on its row and never written, and its losses say why. The audit for other unit and scale fields found none silent: render settings (their own units included) are copied and checked whole, dimension styles and block definitions carry theirs in their serialization, which the audit compares, and the linetype display scale is a carried, checked setting. A deviation: the custom unit isn't carried, because RhinoCommon 8 can't write it to a file.
- **What the file on disk has that the write removes (round 3, item 5).** The fingerprint takes every table the file reader lists, named views, embedded files, render content and plug-in data included, so a file holding any of them that the candidate doesn't is never "no change"; the row lists embedded files, render content and plug-in data, and named views by name ("the file on disk has 1 named view (Front door) this Model doesn't; this write removes it"). Embedded files are never carried: embedding a copy would record a local temp path in the file.

**Privacy.** DittoHopper adds no author and no local path to a file it writes; what the Model carries from its sources (notes, the model URL, user text, names) is written as it is:

- `Revision = 1` before writing, so opennurbs writes no revision history and `CreatedBy` and `LastEditedBy` stay empty;
- the bytes come from `ToByteArray` and DittoHopper writes them itself, so no staging path is embedded.

A test checks both, in versions 7 and 8.

**Write Model's body and outputs.**

- *What the body shows.* The body is `ReviewPanel` with a file list (`FileList`), a Write bar and a back arrow. The verdict badge is one of WRITE n, NO CHANGE, BLOCKED, FAIL, STALE or NO MODEL.
- *Notes that age.* The bar's note, and a file's failed outcome, go once the plan they describe is gone. A file's last successful write stays on its row.
- *Outputs.* *Result* is null for a new file and for an unchanged one: neither is diffed, since the fingerprint decides first. *Written* is the set the last write wrote.
- *Path templates.* One template for several Models must hold a token; otherwise they would all go to one file, which is an error. A missing extension gets `.3dm`.
- *A quiet change says what differs* (round 2, item 11): objects below tolerance, "settings changed", "tables changed (layers, materials, named views…)", or "file version changes (7 → 8)" (round 3, item 11: the .3dm version is its own fingerprint section); never "1 object differs" when none does.

**The obsolete Snapshot (item 10).** It keeps v2's projection exactly (`ModelFilterV2`): objects on matching layers, and matching layers with their parents; every other table is kept whole. It also keeps v2's rule that a connected but empty Source means the open document; Open Model makes that an error, as designed.

### v3b as built (2026-11-30)

v3b (0.3.0-beta.2) implements Merge Models, Split Model and the tally above. This section records the detail the spec left open and every place the build differs from it; where they disagree, this section wins. Merge and Split only build Models in memory: writing stays with Write Model's Write button, and v3b adds no other way to write. Sol's review of PR #13 (at 9eff4dc) found ten serious issues and a minor one; the coordinator's two principles that answer them are below, and each fix is marked "review, item N".

**Principles (coordinator decision, v3b review).**

- *Tally: provenance decides.* If a part came from Split or Merge of this whole, its recorded provenance (each part object and table id ↔ whole id, every reassignment included) decides identity. Heuristic matching is only the fallback for parts without provenance. Any unresolved conflict (a GUID pointing one way while the geometry hash points another) is a tally failure, "ambiguous", never a Pass.
- *Merge and Split: when in doubt, it differs.* Same-named entries that differ in anything but the agreed identity fields (and a layer's visible, locked and expanded state) are renamed and reported. No field-picking.
- *Tally: positive verification only (round 2).* The tally passes only on what it verified. What it can't verify fails it, with a clear reason, never passes: a block definition it can't compare ("can't verify block X"), evidence that conflicts (ambiguous), a source it isn't watching (stale).
- *Blocks across grids or units: bytes, not geometry (coordinator decision, round 3).* No geometric verifier: a definition on another grid or in other units is verified only when it is byte for byte the same; otherwise the tally fails with "can't verify block X (different tolerance or units)". The round-2 verifier compared on a common grid and grew edge cases (Sol found three), the same pattern as before.

Sol's second review (at 7487bfd) found six serious gaps and a minor one; each fix is marked "round 2, item N". Sol's third (at 9819a4a) found five; their fixes are marked "round 3". Sol's fourth (at 14ffe9d) found three small ones, marked "round 4"; Sol's fifth (at 49177d2), three more, marked "round 5"; Sol's sixth (at 8bf74be), two, marked "round 6".

**Where things live.**

- Core (Rhino-free, unit tested): `Tally`, `TallyResult` and its items, `Review.Tally` (the tally's rows, chips and cards), `SplitRules` (rules A to D, the leftover error), `MergeNames` (prefixes and renames), and the matcher's tally stages (`ObjectMatcher.TallyFirst`, `TallyFinish`; `ModelDiff.Finish` is the rest of a diff once objects are paired).
- Rhino: `ModelMerge`, `ModelSplit`, `TallyRun` (the tally with its snapshots, for drawing), `ModelFilter.Keep` (the carry rules Filter Model and Split Model share), `CarriedTables.Merge`.
- Grasshopper: Merge Models and Split Model on the Model panel; Model Diff's tally mode (`TallyGoo` on Result and Changes); Diff Filter's and Diff Preview's tally kinds.

**Merge Models.**

- *Indices.* The base keeps its entries and their indices, so its objects' attributes are shared, not copied. A later model's table entries are fresh copies numbered after the base's highest index: layers through their serialization (an entry read from a file can't be renumbered in place), materials and linetypes through their copy constructors, dimension styles through `Duplicate`, groups made in a scratch file (a group's index can't be set otherwise).
- *Hatch pattern indices (review, item 4).* A pattern read from a file reports `Index` -1, so v3b's first head keyed every pattern at -1 and a hatch's hash never saw its pattern: a custom pattern replaced at the same index passed. A Model now carries an explicit index for each pattern (`HatchPatternIndices`: its place in a file's table, or a document's own index, gaps after a delete included), used by the snapshot (and v2's snapshot reader), the writer (each index to its place in the new file) and Merge.
- *Identical (review, item 6: no field-picking).* Every table entry is compared by its whole serialization once its references are mapped into the merged tables and its identity fields set aside: materials, linetypes and hatch patterns with id and index aligned; dimension styles likewise, after scaling and with their arrow blocks and parent mapped; layers with id, index, name and parent aligned (the path is the identity), their linetype and render material mapped, and their working state (visible, locked, expanded, persistent visibility and locking) taken from the earlier layer. Layer user text, and every other field, must agree. (v3b's first head compared a layer's colour, linetype, material and print settings only, and merged same-named layers whose user text differed, dropping the later one's.) Block definitions compare their members' serializations as a multiset (geometry with nested definitions through the merge's map; attributes with layers and other tables through it, their own ids aside) and their description, URL, user text and link, and (round 2, item 4) the definitions' own serializations, whole, with member ids cleared and the definition's own id set aside: its user dictionary, other user data and units count. A definition can't be copied through its serialization (RhinoCommon can't read one back) nor its id set once its file is closed (both measured), so the id is set aside in the bytes, and only where the layout puts it (round 3, item 1; `ArchiveNormaliser.NormaliseDefinition`, `OwnIdField`): the class chunk, its class data, the one anonymous chunk in it, two ints, then the model component attributes chunk, whose content is a version int, an int, a bool, the "has an id" bool, then the id. Every chunk type and version is required as measured on Rhino 8 (round 4, item 3; round 5, item 3: the major and minor pair exactly): the anonymous chunk `0x40008000` with version 1.0, the attributes chunk `0x40008002` with version 1.0, its bool 0 or 1, its "has an id" bool 1; an unrecognised layout is never guessed at. That id and the CRCs of its chunk and those enclosing it are cleared; nothing else. The same GUID anywhere else (a user dictionary entry holding the definition's own id, say) is data and stays: round 2 replaced the id's bytes everywhere, which made two such dictionaries look alike. When the field isn't exactly there, the definitions differ. One read from a file beside one made in code differs (its data can't be compared). The writer carries a definition's user dictionary; what else it can't carry (another plug-in's user data, its units) the write audit lists. A definition holding an annotation differs, since its members are compared before the styles are merged. This is exact, stricter than the diff's tolerant comparison of definitions (a deviation): when in doubt they differ, and the later one is renamed and reported.
- *Renames.* `Name (file)`, where file is the model's `{File}`; a further clash is `Name (file 2)`; a model with no file gives `Name (2)`, `Name (3)`. Everything that uses a renamed entry follows it: objects their layer, material, linetype and groups; instances their definition, nested ones included; annotations their dimension style; hatches their pattern.
- *Ids (review, item 8; prefix wording 0.3.0-beta.4).* An id already taken, by an object or a table entry, is replaced by `NameUuid("dittohopper-merge", table, old id, model index, file, counter)`, the counter retried until the id is free in the result: v3b's first head didn't check, so merging a merge with one of its inputs again handed out an id the first merge had already given. A later model's layer whose id an earlier model's layer at another path has becomes a layer of its own with a new id. Under a prefix that is expected when every earlier layer with that id had the same path in its own model (every path an id was seen at is kept: one id on Walls, then Slabs, then Walls again is a conflict for both later files) (two files from one template, or a layer two parts share, such as the one their definitions' members sit on): one Report line for the whole merge says how many, never a warning. Otherwise (the id at another path in its own model: a layer renamed in one copy of a template, say) it is a real conflict: a warning names each such layer. A diff of the merged model against the original then shows what moved to it; a tally matches by what the objects use (below). Parent layers a prefix makes get `NameUuid("dittohopper-merge", "layer-path", path)`.
- *Units (checked in RhinoCommon 8, as the decision asked).* A model in other units is scaled about the origin by `RhinoMath.UnitScale(its units, the base's)`. A plain `Transform` scales an annotation's plane and a hatch's boundary but not text heights or a hatch's pattern scale (measured), so: geometry is transformed; block definitions are scaled once and their placements become S·T·S⁻¹ (never scaled twice); hatches also get `ScalePattern`; dimension styles get `ScaleLengthValues` (a scaled style differs from the base's of the same name, so it's renamed); annotations keep their overrides (round 2, item 6): assigning a style drops an annotation's overrides and a transform doesn't scale them, so every field an annotation overrides is captured from the original first (its style as it sees it, parent and overrides), its arrow blocks mapped, and set again as overrides of its merged style. Each length it overrides is converted by an explicit rule (round 3, item 2; `References.Lengths`, every length field of RhinoCommon 8.20's `DimensionStyle.Field` audited): the value wanted is computed from the original's value and its units (model lengths, tolerances included, times the scale; a roundoff times the scale only when its style shows lengths in model units, since it is in display units), set, read back and checked; so is every other override (still overridden; arrow blocks by id). Any mismatch is listed before Write. (Round 2 scaled them with `ScaleLengthValues`, which doesn't convert a tolerance: a 0.19 m upper tolerance stayed 0.19 in millimetres, unlisted.) The other fields aren't lengths: flags, colours, enums, text, ids, angles, ratios, resolutions, and plot weights (in millimetres in any model). On objects and block members alike. (The first heads multiplied a text height override and listed other length overrides; restyling a block member then dropped even the height.) Linetype dash lengths aren't scaled, and are listed. Custom units are an error (their scale isn't known for a file); a model with no units isn't scaled, with a warning; a part whose tolerance is tighter than the base's gets a warning, in the same units too (review, item 11).
- *Carried tables, and their lengths (review, item 10).* The base's win. Other models' named views and named construction planes are merged into them (one with a name already there and other content is renamed `Name (file)`). Every length-valued carried field was audited, and each is converted or listed, never left in the source's units:
  - named construction plane from a part in other units: origin, grid spacing and snap spacing, converted;
  - named view from a part in other units: camera, target, frustum and focal blur distance can't be rewritten through RhinoCommon (a view in a file table hands out a copy of its viewport, and adding a view with a changed viewport resets its camera, measured on Rhino 8), so such a view is left out and listed;
  - the base point, the earth anchor, render settings (the ground plane's altitude, the sun), the linetype display scale, grid defaults and page tolerances: the base's, already in the merged model's units; another model's are not carried (reported);
  - a merged-in named view's clipping planes are object ids: listed when the merge gave one of them a new id.

  Another model's notes, and its lights (RhinoCommon writes a light only from the file it was read from), are listed as lost; differing file settings, render settings and earth anchor are reported. Document user text with the same key keeps the base's value, with a warning. Two objects with the same `diff:uid` get a warning, as designed.
- *Member annotations (round 2, item 5).* A definition's member annotations are remapped once every definition and style of their model is in the merged tables, never while the definitions are being added: an arrow block (a leader's, a centre mark's, or one a style override names) can be a definition listed after the annotation's own. The arrow blocks an annotation overrides are set again with its other overrides (above), so they follow too; the first heads listed them as a loss.
- *References (review, item 7).* Every id- or index-valued reference a Model's entries make was audited (RhinoCommon 8.20's public properties on attributes, layers, styles, annotations, instances, definitions, hatches, materials, linetypes, groups, hatch patterns, clipping planes and named views):
  - remapped by Merge: an object's layer, material, linetype and groups; a layer's parent, linetype and render material; an instance's definition (nested ones in definitions too); an annotation's style; a style's arrow blocks (`ArrowBlockId1`, `ArrowBlockId2`, `LeaderArrowBlockId`) and parent style; a leader's and a centre mark's own arrow blocks; a hatch's pattern; a clipping plane's participation lists (object ids and layer indices);
  - carried by Split (and Filter Model): the definitions instances use and every arrow block of a kept style or annotation, with their nested definitions;
  - re-pointed with the annotation's other overrides (round 2): an arrow block an annotation overrides;
  - listed, since RhinoCommon can't re-point them: a text field naming an object Merge gave a new id, or (Split, Filter) an object the part doesn't hold; a clipping plane whose participation names an object the part doesn't hold;
  - not applicable: an object's viewport id (page views aren't carried); a material's render content ids (render content isn't carried, and is listed); a hatch's boundary (RhinoCommon keeps no boundary ids); a light's id (lights are carried whole, as v3a).
- *Instances (review, item 9).* A placement that only scales is the instance itself, re-placed, so every piece of its user data stays. An instance pointed at another definition (merged or renamed with a new id) is rebuilt, since a definition can't be changed in place: its user data is copied by RhinoCommon itself (`UserData.Copy`), every piece with its type and payload, and then verified: the new instance's user data must serialise as the original's (`ModelMerge.SameUserData`), or the instance is listed as losing plug-in user data, naming the pieces' types. **The rule (Sol's fifth and sixth reviews of PR #16), one helper, `ModelFingerprint.Verified(original, copy)`:** user data is the same only when each piece attached to the ORIGINAL is accounted for by a chunk of its own in the original's bytes (`CoveredUserData`: as many chunks as pieces, each chunk's header read for its user data id, the ids distinct and each one the object holds by `UserDataList.Contains`, and no managed piece that declines to be written), and the copy compared, kept or written in its place carries exactly those chunks. Coverage is checked on the original before any copy, because a copy can reset a piece and make it look covered. A piece that isn't covered (one never written; another plug-in's piece on a definition, which RhinoCommon leaves out of the definition's serialization; two chunks of one id; bytes that can't be taken apart) makes the claim unverifiable: a block definition, or a member as its model holds it, is never merged with another, so it is renamed and reported under the clash policy, and the tally lists the rename; an instance Merge rebuilds is listed in the Report as a loss, naming only the kinds that failed; a table entry is renamed like any that differs. The write audit uses the same helper for definitions and text. Definitions compare their own data with its user data in a canonical order (attachment order isn't the definition's), and a layer's comparison takes the earlier layer's material and linetype from its own entry (a copy through its serialization drops them). Never by hand: Sol's fourth review of PR #16 found that copying the user dictionary's entries into Rhino's own dictionary dropped another plug-in's subclass of it (its type and an extra serialised field), and with both kinds attached dropped Rhino's own keys, and nothing was listed. v3b's first head copied the user text only.
- *The merged Model.* Its name is the base's (so `{Name}` works); its label says how many models it merged; its sources are all of theirs (the loop rule's provenance); its current layer is the base's, or none when that isn't in the merged model. It records, for each input Model, the id every input entry has in it (objects, layers, blocks, materials, linetypes, groups: `ModelLineage.MergedFrom`). Merge Models caches its result on its inputs, so an unchanged definition keeps the same Model (and Write Model's plan).

**Split Model.**

- *Rules.* C (the default), A, B and D from the right-click menu, saved in a `DittoSplit` chunk; the inputs are rebuilt for the saved rule before Grasshopper reads them by index; a change is undoable. Depth defaults to 2.
- *Order of parts.* Rule C: the names in order (a part that matches nothing is an empty Model, with a warning). A and B: the layer table's order. D: the values in ordinal order. Names must be unique ignoring case, since they become file names; a name Write Model can't use as a file name is Write Model's error, as in v3a.
- *Carry rules.* As designed, through `ModelFilter.Keep`, shared with Filter Model, except (as in v3a's Filter Model) that every dimension style and hatch pattern is kept: a file always has a style, and an empty table gains Rhino's default on write. Each part shares the whole's entries, so ids are kept and nothing is copied.
- *Lineage.* Each part records its whole (`ModelLineage.SplitOf`): its ids are the whole's. A Model filtered from a part (or from a merge) keeps the lineage, which a subset doesn't break.
- *Current layer.* A part that doesn't hold the whole's current layer has none (the file written gets its own) and its Report says so, instead of a loss listed on every such part.
- *The error.* As designed, with the first 12 layers and "and N more"; Leftovers has them all. Rule D's error says the objects have no value for the key.

**The tally.**

- *Provenance (review, items 1 and 2).* A part that is a Split part of this whole, or an input of this merged whole, carries its provenance: the same snapshot, so a Model read again from a file has none. With it, the part's recorded ids alone decide which object, layer, block, material, linetype and group of the whole each of its entries is: an object with no recorded whole id is extra, and an object of the whole no part records is missing. Nothing is matched by GUID, hash or vote.
- *The fallback, for a part without provenance.* Passes 1 to 3 only, in two stages: every part first pairs by stable key, by GUID where the geometry hash also agrees, and by hash; then the GUID pass runs for the whole's objects no part paired (a changed object keeps its id). Tables match as in a diff (id, path, name). A name pairing (a name unique in both models) is kept apart from a stable key (`MatchedBy.Name`, round 2, item 2): it is evidence, where a `diff:uid` is an identity the user stamped. Any pairing the evidence disagrees about is **ambiguous**, a failure. The audit of every heuristic pass:
  - a name pairing whose GUIDs name another object on the other side (a template's id after a round trip through disk: the merge gave the later object a new id, the part on disk still has the template's), or whose geometry differs while another object on the other side has its partner's exact geometry;
  - a hash pairing whose GUIDs name another object on the other side (a duplicate moved into a missing object's place, a template's shared id), or whose names are each another object's;
  - a GUID pairing whose geometry is exactly another object's, or whose names are each another object's;
  - a stable key (`diff:uid`): explicit, so it decides, as provenance does; a geometry difference is then a change.

   So a merge of one template's files tallies against its inputs by provenance, and the same merge read back from disk is ambiguous, never a Pass. v3b's first head re-mapped tables by a vote of what the paired objects use; that hid an object moved to another existing layer (item 1), and a hash pairing let a moved duplicate stand in for a missing object (item 2). Both are gone.
- *Definitions (review, item 3).* An instance is changed when any definition it uses changed, its own or one nested in it: a diff reports an edit of an instance's own definition as a table event only, which never fails a tally, so the tally counts it on every instance.
- *Definitions on other grids or units (round 3, coordinator decision).* When the whole and a part hash on different grids (other tolerances, or units), a diff can't compare member hashes and compares only nested definitions and member layers. The tally then verifies a definition an instance uses (its own and every nested one) only when its members are the same on both sides, as multisets (`RhinoSnapshot.DefinitionKey`, computed on first use; `Tally.SameMembers`). A member is its full content, its geometry and attributes as opennurbs serialises them, normalised, compared in full (no hash stands in for it), with its own id and every index-valued reference set aside (the attributes' layer, material and linetype indices and groups, a hatch's pattern index), and those references resolved and compared (round 4, item 1; `DefinitionMember`): its layer, material, linetype and groups by id through the tally's table maps (id, path, name, and provenance where there is one), a nested definition by id through the block map, a dimension style by name, a hatch pattern by its content key. A reference that doesn't map can't be verified. *Every reference set aside and resolved follows one rule (round 5; `MemberRef`)*: an entry (by id through a table map, or by a key), a special index as itself, or unresolved; never a shared placeholder. Negative and special indices are explicit identities compared as themselves (Sol: Solid, -1, against Hatch1, -2, and Continuous, -1, against ByParent, -3, each resolved to one placeholder, `?` or `Guid.Empty`, and passed); an index that resolves to nothing, on either side, can't be verified. The audit, every index- or id-valued reference a member makes (RhinoCommon 8.20's `ObjectAttributes`, `Hatch`, `AnnotationBase`, `InstanceReferenceGeometry`, `ClippingPlaneSurface`):
  - layer index: an entry by id through the layer map; negative: special; past the table: unresolved;
  - material index: an entry by id through the material map; negative (the default material): special; past the table: unresolved;
  - linetype index: an entry by id through the linetype map; negative (Continuous, ByLayer, ByParent…): special; past the table: unresolved;
  - group indices: each an entry by id through the group map; negative: special; past the table: unresolved;
  - a hatch's pattern index: an entry by its pattern's content key; negative (Solid, Hatch1… built in): special; past the table: unresolved;
  - an annotation's dimension style (round 6): its *effective* style, the parent from the annotation's own model's style table with the annotation's overrides applied (`GetDimensionStyle(parent)`), by name and its whole serialised content with its identity (id, index, name) aside; so every property the member inherits from its style counts (font, text height, gaps, arrow types, sizes and blocks, extension and dimension line lengths, tolerances, roundoff, length display and units, prefix and suffix, colours, mask, alignment and the rest; the id stays in the bytes too); a parent the model lacks: unresolved. Round 5 compared the style by name and the font as the annotation alone reports it, so a parent changing Arial to Courier New, with the same id and name, passed;
  - an annotation's font (round 6): the effective style's font, by name (quartet, face, weight, slant; `FontIndex` is obsolete, not a stored reference); none: unresolved;
  - a nested instance's definition id: through the block map (and in the bytes); unmapped: not verified;
  - a clipping plane's participation (object ids and layer indices inside its geometry): can't be resolved, so a definition holding one is never verified across grids; checked on the member as read (round 6), since normalising turns a clipping plane into a Brep, which has no participation (round 5 checked after, and passed it);
  - what a member inherits from a table entry other than a style (its layer's colour or linetype, a linetype's dashes, a material's content): the entry is the same by its identity through the table maps; a change to the entry itself is a table event, listed and never failing a tally, on one grid as on two (the tally's rule for table events);
  - not references: an object's own id (set aside), its viewport id (page views; kept in the bytes as content), display order, wire density and the rest (content).

  In the bytes an index is the same number for different entries once a table is reordered: Sol swapped two nested members between Red and Blue and reversed those layers' order in the part's table, and round 3's byte key passed it. A nested instance's definition id and an annotation's style id also stay in its bytes: they must be the same ids too (when in doubt, it differs). In every other case the instance is ambiguous: "can't verify block X (different tolerance or units)", and the tally fails. So a part saved at another tolerance passes when its blocks are byte for byte the same (one model's definitions, ids kept), and a cross-unit merge with blocks always fails its tally with that reason: its members' coordinates differ in their bytes. Honest, under "positive verification only": the user sees why. (Round 2's geometric verifier, `IDefinitionVerifier`, compared on the coarser grid; it passed a 0.98 mm move, a nested placement scaled ×1000 against the units, and a swap of two members' layers. It is removed.)
- *What is reported.* Missing, in two or more parts (doubled), extra, changed (a matched pair in a modified change set, or an instance whose definitions changed) and ambiguous. Table events are listed except Removed and Split: a part lacking the whole's entries is what a part is. They read old → new, as the rest of the panel does: a part a Merge made the whole from (`TallyProvenance.WholeMadeFromPart`) is the older side, so its renames and moves read part → whole ("Layer renamed: Annotation → Annotation (facade)"); its other events (a document user text the base's value won) and every event of a split part, or a part without provenance, read whole → part (0.3.0-beta.4: a merge's rows read backwards before). Only a wired Model carries provenance: a .3dm path on B can share the snapshot the file cache read for an Open Model, but it is matched as a fresh read of the file is; repeated Models count among wired ones, and Model Diff's tally cache is keyed by each input's kind. Definitions of the whole in no part, and each part's unit and tolerance notes, are listed as notes.
- *Pass* is always output: True when nothing is missing, doubled, extra, changed or ambiguous (and no Gate pattern is unmatched), False otherwise or when stale. *Staleness (review, item 5)*: Model Diff watches every live document the whole or a part was copied from, and judges them as of the solution's start, as it does a live B: a held True Pass turns False by itself when any of them changes. v3b's first head watched nothing for a tally. *Every live origin (round 2, item 1)*: a Model's snapshot lists every live document it was copied from, each with its change count then (`RhinoSnapshot.LiveOrigins`), not only the first: a merge of two open documents is stale when either changes. Model Diff watches and preflights each for a tally and for a diff's B; Write Model's commit-time check already compared each of a Model's sources. An origin without a count is out of date at once.
- *Repeated inputs (round 2, item 7).* A Model listed twice on a merge is two inputs, each with its own id map; on the tally, its n-th occurrence among the parts is the merge's n-th input of it. A Gate limits it: the whole's layers for missing, doubled and changed objects, the part's for extra ones. Scope isn't used, with a remark.
- *The panel.* TALLY PASS or TALLY FAIL with the first reason; chips Missing, In two parts, Extra, Changed, Ambiguous and Events count objects (a diff's chips count rows); the rows are grouped by kind, then layer and part; a row's card says which parts; the Accounted tab has one line per part. Part names are the Models' names (a path's file name); a repeated name gets `#2`.
- *Inputs.* Several items on A are the first, with a warning; one item on B is a diff. B connected but empty is an error, as in v2: the mock's NO PARTS state isn't built, since Split Model's own error already says why it has no parts.
- *Known limits.* A tally can't verify block definitions across tolerances or units unless they are byte for byte the same: a cross-unit merge with blocks fails its tally with "can't verify block X (different tolerance or units)". A tally can't confirm text and hatches scaled from another unit: the geometry ladder doesn't measure them and their hashes can't match across units, so they show as changed. With a prefix, a layer two parts share becomes one per part (above): a diff of the merge against the original shows block content changes for the definitions whose members moved to the later copy; the tally passes by provenance. Provenance lives in memory: a merge or split written and read back is matched, so ids shared by two parts of one template are ambiguous there.

**The writer (found by v3b's tests).** v3a passed a text's `Font.FaceName` ("Regular", the face) to `AddText` as its font name. `AddText` made a style for a font called Regular, the writer's clean-up deleted that style, and the text came back at the default height, unlisted: the audit skipped text. The writer now passes the font's name (`QuartetName`), so `AddText` uses the Model's own style for that font and keeps the height. The audit now compares each text's words, height, plane and style, and lists any that differ. One limit remains, and is listed: `AddText` gives a text the file's first style with its font, and RhinoCommon can't set a text's style in a `File3dm`.

**v3a follow-ups.**

- *Legacy input layouts.* Write Model now puts saved input chunks in this version's order by name before Grasshopper reads them, for any earlier layout (Run, Backup, Version; Run, Version; Run alone; another order). Absent inputs get a new component's defaults, and Run is dropped with its wire. This replaces v3a's re-read of Backup and Version after `base.Read`, which assumed one layout. No input can receive another's value or source.
- *Undo and Redo.* An Undo or Redo in the definition drops a Write click still waiting for its solution and a write already posted, even when the plan is unchanged (a display-only undo). `DittoComponent` listens to `UndoStateChanged` again for this alone.

**Tests (round 6).** Each is Sol's repro, revert-checked. Rhino: a block's clipping plane whose participation stores one layer index, Red in the whole and Blue in the part (its layer table reversed), on another grid, fails; a member text's parent style changing its font Arial to Courier New (same id and name), its gap or its height, on another grid, fails, and the unedited part passes.

**Tests (round 5).** Each is Sol's repro, revert-checked. Core: special and unresolved references are never alike (built-in patterns −1 and −2, linetypes −1 and −3, a special index against an entry, an unresolved index on one side and on both); the own-id locator rejects minor version 99 on either chunk. Rhino: across grids, a member hatch's built-in pattern changed, a member's system linetype changed, and a material index past the table each fail; the unedited part passes.

**Tests (round 4).** Each is Sol's repro, revert-checked. Core: members compared by their resolved layers (a swap fails, a reordering passes, an unmapped layer can't be verified); the own-id locator rejects a changed chunk type, a changed inner chunk type and another attributes version. Rhino: Sol's swap hidden by reversing the part's layer table fails across grids, and the reordering alone passes; a file's snapshot disposes the member attributes it copied, and a Model's snapshot shares (and never disposes) the Model's own.

**Tests (round 3).** Each is Sol's repro, revert-checked. Core: a block on another grid passes only with equal content keys (none, unreadable or another: "can't verify"). Rhino: on another grid or in other units, a member moved 0.98 mm, a nested placement scaled ×1000 in metres, and two members' layers swapped in a nested definition each fail the tally, while the same block unchanged passes on the same grid and, byte for byte, on another; two definitions whose dictionaries hold their own GUIDs are renamed (and two with the same dictionary merge); a block member dimension's 0.19 m upper tolerance merged into millimetres is 190 (or listed).

**Tests (round 2).** Each is Sol's repro, revert-checked (with only that fix undone, it fails). Grasshopper: a merge of two open documents, split and held, goes stale when the second changes. Core: a name pairing with a template's GUID after a disk round trip is ambiguous (and a stable key decides); a hash pairing with swapped names is ambiguous; a block on another grid passes only when verified (replaced in round 3). Rhino: a member moved 5 mm in a part saved at a finer tolerance (replaced in round 3); definitions differing in their own user dictionary renamed, written with it; a member leader's arrow block listed after its definition, plain and restyled; a member text's scaled height and gap overrides kept through its restyle; a Model merged with itself tallied by occurrence.

**Tests (review).** Each item has a test that is Sol's repro, revert-checked: with only that fix undone, the test fails. Core: a move to an existing layer (with and without provenance), a moved duplicate, a GUID pairing with another object's geometry, a shared template id (provenance passes, matching is ambiguous), an edit inside an instance's own definition and a nested one. Rhino: the move on a Split part; a template merge by provenance and read back (ambiguous); a hatch pattern replaced at its index, and the writer's index map; layers differing in user text; arrow blocks carried and remapped; a repeated merge's ids; a re-pointed and a re-placed instance's user data; a merge's carried lengths and member annotations; a tighter tolerance in the same units. Grasshopper: a stale tally's Pass.

**Tests.** Core: the tally on hand-built snapshots (missing, doubled, extra, changed, a shared id, a changed object found by id, a renamed layer, the Gate, units, a definition in no part, the review's chips, groups, cards and verdict, determinism), the split rules and the leftover message, prefixes and renames. Rhino, on generated models: a split of the noise report's building model tallies under each rule; the parts merged back change no object; leftovers list every layer with its count; a part that matches nothing; blocks in two parts and a group across them; every clash kind; colliding ids; a part in metres; a prefix's parent layers; rerunning a merge or split gives the same fingerprints, so a second write skips; a merge's carried tables and losses. Grasshopper: the leftover error reaching Write Model as nothing to write; a catch-all split written and then skipped; a failing tally's rows, focus, Changes, Diff Filter and Diff Preview; Merge Models' report and cache, and its tally; a rerun merge skipping the file it wrote; the rule menu saved; several items on A and B; the legacy layouts; Undo/Redo dropping a queued write. Screenshots: Merge's clash report, Split's leftover error and success, the tally passing (with Accounted) and failing (focused, zoomed out).

### Nest Layers and picked objects as built (0.3.0-beta.5, 2026-12-02)

The owner's request: objects picked in Rhino, exported under a new parent layer. Picking in the viewport is the main way in: a Rhino 8 Model Object parameter → Filter Model's Objects → Nest Layers (Parent `Issue-A`) → Write Model. `Facade::Panels` and `Facade::Mullions` export as `Issue-A ▸ Facade ▸ Panels, Mullions`, with the layers holding the picks and their parents only, colours, materials, linetypes and print settings kept.

- *Filter Model's Objects* (`ModelFilter.Objects`). Optional. It takes Model Objects (their `Id`, which a pick sets), referenced Grasshopper geometry (`ReferenceID`), ids and id text; anything else is one warning and ignored. It keeps only those objects, the Model's own entries, with the tables they need by Split's carry rules (a picked block instance carries its whole definition and its members' layers); only the layers the kept objects need are kept, never the empty ones Layers matches. With Layers too, an object must match both. Ids the Model doesn't hold are one warning with the count and the first three. Connected but empty is an error with nothing out, so a cleared pick never writes an empty file; so is a pick that keeps nothing (every id deleted, or none on the matching layers: review of 5c826c4, item 1), and the empty id is no object's. The cache key is the patterns and the ids in order, so a re-solve with the same picks reuses the Model.
- *Nest Layers* (`ModelMerge.Nest`) is Merge Models' layer pass on one model with the prefix `Parent::`, not a second implementation. Parent takes Merge's tokens (`{Index}` is the item's place in Grasshopper's iteration) and must give non-empty levels Rhino takes as layer names, none starting or ending with `:` (review of 9cff806: `Issue:` ▸ `Walls` and `Issue` ▸ `:Walls` are both `Issue:::Walls`, so such a level is an error, never a guess). Layers (the usual patterns) picks the top-level layers that move, matched by name; empty moves them all; the parent path's own top-level layer never moves. The layers that stay are placed first, so a parent already in the model is used (its id, settings and children kept) and a moved layer meets whatever is at its new path. A level that isn't there gets `NameUuid("dittohopper-merge", "layer-path", PATH)`, the path upper-cased as Rhino compares it, so reruns, and Parent retyped in another case, give the same id (the name keeps the casing typed); it never takes an id one of the input's layers has, so a renamed earlier parent nested under a new one keeps its id (review of 5c826c4, items 2 and 4). Merge's prefix ids are unchanged. Clashes follow Merge: identical (by Merge's whole-serialisation rule) merges, objects and all, reported; different renames the moved layer `Name (file)`, warned.
- *Ids.* Merge's prefix already kept a layer's id unless another layer had it, so moved layers keep theirs and a diff against the un-nested export reads `Layer Facade moved from top level to Issue-A` plus `Layer added: Issue-A`, never deleted + added. Merge Models' behaviour is unchanged; the nest options only apply to Nest Layers. The result carries Merge's lineage (`before Nest Layers (file)`), so a tally of it against its input passes by provenance. The current layer follows its layer through the id map: a moved layer merged into an identical one makes that one current (review of 5c826c4, item 3; the same for Merge, where only a duplicate path in the base can merge a base layer).
- *Wording.* A Model made by Merge Models or Nest Layers lists that operation's Report lines first, then its inputs' (review of 4a632c7), so Write Model's first notes are the latest step's; Split Model still appends its notes after the inherited ones. The Report leads with `N layers nested under Issue-A: Facade → Issue-A::Facade, …`, then the parent made or used and any clash; it travels on the Model, so Write Model's notes show it (`made: …`). The review's own layer rows (moved from top level to Issue-A, the parent added) already read sensibly and are unchanged.
- *Tests.* Rhino (`NestLayersTests`): the picks kept exactly, as the Model's entries, with their layers, definition and material; Layers and Objects intersecting; unknown ids; the Facade example's tree, parent id, kept ids, colours, material and print width, a diff of moves, a write read back as itself and a tally; an existing parent used; a clash renamed and an identical one merged; tokens and bad Parents; the Layers subset; a nested path Parent. `NoOperationChangesItsInputModels` covers both. Grasshopper (`NestLayersGhTests`): picked Model Objects from the open document → Filter → Nest → Write, settling on a rerun and in a fresh definition, then two more picks reviewed as two added and nothing else; Filter Model's inputs, warnings and the connected-but-empty error; Nest Layers' cache, `{Index}` per iteration and errors. A headless document can't be picked from, so the tests set the reference a pick records on each Model Object.

## Prior art (v3)

Checked on the web on 2026-11-29. The plug-ins' own documentation is thin, so several points rest on component listings and forum posts, and are marked as such.

| Tool | Bake with attributes | Write a `.3dm` from GH | Read a `.3dm` without opening it | Merge or split files |
| --- | --- | --- | --- | --- |
| eleFront 5 | Yes: Bake Objects (layer, name, colour, user text as key-value pairs); a BakeName replaces earlier bakes ([food4rhino](https://www2.food4rhino.com/en/node/1830), [Grasshopper Docs](https://grasshopperdocs.com/addons/elefront.html)) | Yes. Bake Objects To File bakes to an external file with attributes ([docs](https://grasshopperdocs.com/components/elefront/bakeObjectsToFile.html)). Modify Rhino File adds objects to or removes them from an external file ([docs](https://grasshopperdocs.com/components/elefront/modifyRhinoFile.html)). Export Objects to a 3dm File takes baked objects' GUIDs ([docs](https://grasshopperdocs.com/components/elefront/exportToRhinoFile.html)) | Reference by BakeName takes an optional file path (a forum report: [thread](https://discourse.mcneel.com/t/reference-gh-geometry/202909)) | Merge Rhino Files merges each branch's files into one destination, with inputs for block-name and dimstyle-name handling ([docs](https://grasshopperdocs.com/components/elefront/mergeRhinoFiles.html)). No split component is listed |
| Human (last listed 2019) | Yes: Bake Geometry, with Create / Modify Object Attributes ([Grasshopper Docs](https://grasshopperdocs.com/addons/human.html)) | None listed | Read 3dm File. A 2020 report says its attributes output showed the active document's tables ([thread](https://discourse.mcneel.com/t/read-3dm-file-human-plugin/98807)) | None |
| Rhino 8 Grasshopper | Native Model Object, Model Layer and other Rhino types; bake from the component. A dedicated bake component was "still being worked on" when the guide was written ([guide](https://www.rhino3d.com/docs/guides/grasshopper/object-attributes/), [forum](https://discourse.mcneel.com/t/rhino-8-feature-gh1-is-now-more-than-just-geometry/147294)). Content Cache bakes and loads without duplicates ([forum guide](https://discourse.mcneel.com/t/content-cache-updated-guide/181883)) | Export Model Block Definition writes a block definition to a file ([docs](https://grasshopperdocs.com/components/grasshopperrhino/exportModelBlockDefinition.html)); later 8.x builds reportedly write other formats too ([thread](https://discourse.mcneel.com/t/q-to-exporting-rhino8-geometries-into-separate-files-each/174150)). Otherwise, a script with `File3dm.Write` ([thread](https://discourse.mcneel.com/t/exporting-3dm-file-from-grasshopper-without-baking/173146)) | Import 3DM; also Import Model, per the guide | None found |
| LunchBox, Pancake | | Forum reports only: LunchBox's object export writes GH geometry to files; Pancake's Export As writes one file per branch ([thread](https://discourse.mcneel.com/t/what-is-the-best-plugin-component-to-export-multiple-objects-generated-by-gh-to-multiple-rhino-files/96474), [thread](https://discourse.mcneel.com/t/q-to-exporting-rhino8-geometries-into-separate-files-each/174150)) | Pancake reportedly imports 3dm (forum) | None found |

Still uncertain: which Rhino 8 service release added native multi-format export; whether eleFront's Merge Rhino Files reports or renames clashing layers (its listing names only block and dimstyle handling); and how current the Human listing is.

**Overlap.** These already exist: writing GH output to a `.3dm` without the open document (eleFront Bake Objects To File, Pancake, LunchBox, scripts), merging files (eleFront Merge Rhino Files), and baking with rich attributes (eleFront, Human, Rhino 8). DittoHopper shouldn't compete on baking breadth.

**What is distinctive here:**

- **Diff before write.** Every write shows, per file, what it changes against the file on disk. That expands to the full review, and unchanged files are skipped. None of the tools above shows what a write will change.
- **A Model wire.** Open, filter, merge, split and add compose in memory, and nothing touches disk or the document until Write. eleFront's file components each go from file to file.
- **Tally checks.** A whole against its parts: missing, doubled, extra and changed, with a Pass to gate on.
- **Split and merge you can trust.** Leftovers in a split are an error. A merge clash is merged if identical, otherwise renamed and reported. Deterministic IDs make the next issue diff as modified.

## Data model

The core is a pure function from two snapshots and settings to a serializable `DiffResult`. This is a sketch to start from, not a frozen API. Names are proposals. The implemented API is in `src/DittoHopper.Core`: it uses Core value types in place of RhinoCommon ones, and fields join it when the milestone that uses them lands.

```csharp
// Entry point: no UI, no RhinoDoc dependency after snapshotting.
public static class ModelDiff
{
    public static ModelSnapshot Snapshot(File3dm file, SnapshotOptions opt);
    public static ModelSnapshot Snapshot(RhinoDoc doc, SnapshotOptions opt);
    public static DiffResult Diff(ModelSnapshot a, ModelSnapshot b, DiffSettings s);
    // Diff = TableDiff -> ObjectMatcher -> Comparer -> GeometryClassifier
    //        -> ChangeSetGrouper -> Detectors
}

public sealed record ModelSnapshot(
    string Source, DateTime CapturedAt, UnitSystem Units,
    double AbsTolerance, double AngleTolerance,
    IReadOnlyList<LayerRecord> Layers,
    IReadOnlyList<BlockRecord> Blocks,
    IReadOnlyList<TableRecord> Materials,
    IReadOnlyList<TableRecord> Linetypes,
    IReadOnlyList<GroupRecord> Groups,
    IReadOnlyList<ObjectRecord> Objects,
    Guid CurrentLayerId,
    IReadOnlyDictionary<string, string> DocumentText,  // document user text, by key (0.3.0-beta.3)
    string? Notes);                                    // the notes, diffed as lines

public enum ValueSource { ByObject, ByLayer, ByParent, ByMaterial }
public sealed record Sourced<T>(T Value, ValueSource Source);

public sealed record LayerRecord(
    Guid Id, string FullPath, Guid ParentId,
    int Color, Guid LinetypeId, Guid MaterialId, double PrintWidth,
    bool Visible, bool Locked);

public sealed record ObjectRecord(
    Guid Id, ObjectType Type, Guid LayerId, string? Name,
    Sourced<int> Color, Sourced<Guid> Material, Sourced<Guid> Linetype,
    Sourced<double> PrintWidth, bool Visible, bool Locked,
    IReadOnlyList<Guid> GroupIds,
    IReadOnlyDictionary<string, string> UserText,
    Guid? BlockDefinitionId, Transform? InstanceXform,
    GeometrySignature Geometry);

public sealed record GeometrySignature(
    ulong Hash,                    // canonical, coordinates snapped to tolerance
    string Kind, int Degree, int CvCount, ulong KnotHash,
    bool Closed, bool Periodic, bool Planar, bool Solid,
    int Faces, int Edges, int NakedEdges, int Vertices,
    double Length, double Area, double Volume,
    Point3d Centroid, BoundingBox BBox);
    // CV / vertex arrays are loaded lazily, only for pairs that reach steps 2-5.

public enum MatchedBy { StableKey, Guid, GeometryHash, ShapeSignature, Fuzzy, Manual }
public sealed record Match(Guid A, Guid B, MatchedBy By, double Confidence);

public enum TableEventKind { Added, Removed, Renamed, Reparented, Split, Merged, PropertyChanged }
// As built, TableKind also has Document: the document's user text (one event per key) and notes, about no layer (0.3.0-beta.3).
public sealed record TableEvent(
    string Id, TableKind Table, TableEventKind Kind,
    Guid? AId, IReadOnlyList<Guid> BIds, string Detail,
    bool Inferred, double Confidence, int AffectedObjects);

public sealed record PropertyChange(
    Guid A, Guid B, string Property, string? From, string? To,
    ValueSource? FromSource, ValueSource? ToSource);

public enum GeometryLevel { Unchanged, DataOnly, Moved, Edited, Reshaped, TopologyChanged }
public sealed record GeometryChange(
    Guid A, Guid B, GeometryLevel Level, string Detail,
    Transform? Rigid, double MaxDeviation, double MeanDeviation,
    IReadOnlyList<int> MovedIndices);

public sealed record ChangeSet(
    string Id, string Signature,          // e.g. "layer:8c1e->0000"
    IReadOnlyList<Guid> Objects,
    IReadOnlyList<PropertyChange> Changes,
    IReadOnlyList<string> Flags,           // detector ids
    string? RootCauseEventId,              // links to a TableEvent
    ReviewState Review);                   // Unreviewed | Intended | Restored

public sealed record DiffSettings(
    string StableKey = "diff:uid",
    double? ShapeTolerance = null,         // null = document absolute tolerance
    double NudgeFactor = 10,               // nudge threshold = factor x tolerance
    double FuzzyThreshold = 0.75,
    double LayerInferShare = 0.60,
    string? ScopeGlob = null,
    PropertyToggles Toggles = default);

public sealed record DiffResult(
    SnapshotInfo A, SnapshotInfo B, DiffSettings Settings,
    IReadOnlyList<Match> Matches,
    IReadOnlyList<Guid> Added, IReadOnlyList<Guid> Removed,
    IReadOnlyList<TableEvent> TableEvents,
    IReadOnlyList<GeometryChange> Geometry,
    IReadOnlyList<ChangeSet> ChangeSets,
    int UnchangedCount);                   // serialized to JSON for sign-off
```

The v3 Model (proposed) lives in `DittoHopper.Rhino`, since it holds RhinoCommon types; the core still sees only snapshots:

```csharp
public sealed class Model                  // immutable; entries are frozen once added
{
    public string Name { get; }            // {Name}: file name, part name, or empty
    public IReadOnlyList<ModelOrigin> Sources { get; }  // path + FileVersion, or document + change count (as built: ModelOrigin)
    public ModelSettings Settings { get; } // units, tolerances, current layer
    public ModelTable<Layer> Layers { get; }            // also Blocks, Materials, Linetypes,
    public IReadOnlyList<ObjectEntry> Objects { get; }  // DimStyles, Groups, NamedViews, DocumentText
    public CarriedTables Carried { get; }  // opaque copies from the base source, written back unchanged
    public IReadOnlyList<string> Report { get; }        // merge and split notes, shown by Write Model
    public RhinoSnapshot Snapshot { get; } // lazy, cached; per-entry records shared with the parent
    public ModelBuilder Edit();            // copy-on-write: shares every entry it doesn't replace
}
public sealed record ObjectEntry(Guid Id, GeometryBase Geometry, ObjectAttributes Attributes);
```

## Implementation notes

The building blocks are in RhinoCommon. Rigid-transform fitting, sequence diffs and hashing need custom code. Target Rhino 8.20 and later on .NET 8 (decided). Verify each API name against Rhino 8 before relying on it.

| Need | RhinoCommon | Note |
| --- | --- | --- |
| Read a file without opening it | `File3dm.Read(path)`; `Objects`, `AllLayers`, `AllInstanceDefinitions`, `AllMaterials`, `AllLinetypes`, `AllGroups`, `Settings.ModelAbsoluteTolerance` | Each `File3dmObject` has `Geometry` and `Attributes` |
| Active doc vs last save | `RhinoDoc.Objects` and tables for B; `File3dm.Read(doc.Path)` for A | An unsaved doc has no last save; a snapshot taken on open covers it later |
| Value sources | `ObjectAttributes.ColorSource`, `MaterialSource`, `LinetypeSource`, `PlotWeightSource` | Maps to `ValueSource` |
| User text | `ObjectAttributes.GetUserStrings()` | Diff per key |
| Curve deviation (step 2, 5) | `Curve.GetDistancesBetweenCurves` | Returns max and min distance and where they occur |
| Surface and Brep deviation | Sample points on B, `Brep.ClosestPoint` or `Mesh.ClosestPoint` on A | Same approach as Rhino's `PointDeviation` command |
| Structure (step 4) | `NurbsCurve.Points`, `Knots`; `NurbsSurface.Points`; `Mesh.Vertices`; `SubD.Vertices` | Use `ToNurbsCurve()` to compare mixed curve types |
| Topology (step 5) | `Brep.Faces`, `Brep.Edges`, `BrepEdge.Valence == EdgeAdjacency.Naked`, `Brep.IsSolid`; `Mesh.IsClosed`, `Mesh.IsManifold` |  |
| Polyline vertex diff | `Curve.TryGetPolyline`, then an LCS or Myers diff with tolerance equality | Reports inserted, removed, moved and untouched vertices |
| Rigid fit (step 3) | Custom Kabsch on CVs, vertices or a frame, solved in Horn's quaternion form (stays defined for planar and collinear points) | Accept when the residual and the moved shape's deviation are both ≤ shape tolerance; determinant −1 means mirrored |
| Nearest candidate (pass 4) | `RTree` on bounding-box centers |  |
| Viewport overlay | `DisplayConduit` | Status colors, ghosts, halos |
| Review panel | Eto.Forms dockable panel registered with `Panels.RegisterPanel` |  |

**Hashing.** Write a canonical serialization (type tag + coordinates snapped to the tolerance grid) and hash it, for example with xxHash64. Don't hash Rhino's binary serialization, which can carry non-geometric data. A value near a grid boundary can snap differently. That only sends the pair to step 2, so it costs time, never correctness. The converse is accepted (decided): equal snapped hashes mean Unchanged, so a move that stays inside one grid cell (at most the cell diagonal, about 1.7 × the grid) is not reported. Set a shape tolerance finer than the grid to measure such pairs instead.

**Performance.** Hash every object once per snapshot. Run steps 2–5 only on hash-differing pairs, in parallel, since geometry is read-only. Read files off the UI thread. In GH, cache snapshots by path, file size and last-write time.

**Tolerances.** Shape tolerance defaults to the document's absolute tolerance. The nudge threshold defaults to 10 × that. If A and B use different units or tolerances, convert to A's units and use the larger tolerance, and say so in the result header.

## Decisions

| Topic | Choice | Status |
| --- | --- | --- |
| Main use | Incoming files (two .3dm files) first, so the tool opens on two files by default. Self-check is second | Decided |
| Table identity (layers, blocks, materials, linetypes) | Stable ID first, then path or name, then inferred from object membership | Decided |
| User text | Diffed per key: added, removed, changed | Decided |
| Nested block changes | Reported on each affected instance, with the inner definition as root cause | Decided |
| Appearance | Own changes by default; effective appearance as a separate view | Decided |
| Data-only geometry (rebuilds, knot changes) | Shown in a collapsed bucket; never counted as a change; never fails a QA gate | Decided |
| Stamp IDs | Manual only, when the user runs the command or component | Decided |
| Rhino target | Rhino 8.20+ on .NET 8 only (replaces the earlier net48 + net7 plan) | Decided |
| Worksessions, linked blocks, referenced files | Not in v1; skipped and noted in the result header. v3 authors plain `.3dm` files only: no worksessions, no attached or linked blocks (2026-11-29) | Decided |
| Object join and split | Reported as removed + added for now; a later version links them ("split into 3", "joined from 4") | Decided |
| Restore from A with a missing layer or block | Recreate the layer or block from A, and list what was recreated | Decided |
| Detector thresholds | Keep the starting values (lone deletion ≤ 3 objects, mass change ≥ 3 layers); tune on real files | Decided |
| Platform | UI-free core; GH components v0; ~~from v1 mainly a Rhino plug-in (`.rhp`: command, panel, HUD)~~ superseded 2026-11-29: Grasshopper first, see the next row; headless later | Decided |
| No ticks for now (2026-11-29) | The owner removed ticks: approval and sign-off will be designed later, as a whole. Ok goes with them; Pass is the one verdict (the gate, and false when stale); Changes is the visible rows. See "Later: approval / sign-off review" under UX | Decided |
| The diff is the panel (2026-11-29) | "I don't see the benefit of separating the panel from the diff runner": Model Diff runs the diff and is the review panel; Review and Assert Unchanged are folded into it (Pass replaces Assert Unchanged), Scope moves from Diff Settings to Model Diff, and Model Diff takes paths and the open document directly. Five components plus the Stamp IDs utility. Breaking: new GUID, the old ones retired (none was published) | Decided |
| Grasshopper first (2026-11-29) | The owner tried the v1a Rhino plug-in (PR #9: `DittoReview`, the docked panel, the viewport HUD) and didn't enjoy it. Dropped: the `.rhp`, the HUD, `ReviewHub` and Open Review. The review panel is the Review component on the GH canvas (since folded into Model Diff, see the row above). Supersedes the 2026-11-28 decision that v1 is mainly a Rhino plug-in | Decided |
| Viewport HUD | ~~Card + tags by default; Strip and Off as options~~ Dropped 2026-11-29: no text or HUD in the viewport | Decided |
| Privacy | Works fully offline: no network code, no telemetry, never reads who the user is. The panel's state lives only in the .gh file. A plain test guards the shipped assemblies | Decided |
| v3: authoring, in the same plug-in (2026-11-29) | DittoHopper grows from diffing into authoring models as files, with the diff as the check step. One plug-in, not a separate one: the Model type is shared, and the diff is how you check what you authored. Workflows: issue one combined model from separate files, split a model for consultants, write GH output to files instead of baking | Decided |
| Merge prefixes (2026-11-29) | Customizable, with no prefix by default. A Prefix input takes one entry per model and supports tokens: `{File}`, `{Name}`, `{Index}` (the token set is proposed, under Merge Models) | Decided |
| Split rules for v3 (2026-11-29) | A top-level layer, B layer depth N, C named layer patterns (a Names list plus a pattern tree, one branch per part; the first matching part wins), D a user-text key. The default is C. Patterns are list items, one per item, with no comma or semicolon splitting. Z bands and a custom GH key come later | Decided |
| Split leftovers (2026-11-29) | Objects that match no part are an error, and nothing is written. The error lists them by layer with counts and suggests a catch-all part (`rest ← *`) | Decided |
| Files only (2026-11-29) | v3 authors plain `.3dm` files. No worksessions, no attached or linked blocks for now | Decided |
| Merge: layer state (2026-11-29) | Visible, locked and expanded don't count when comparing same-named layers: they merge, the base's state wins, and the Report says so | Decided |
| Merge: units (2026-11-29) | A part in other units is scaled into the base's units with a warning in the Report. Check how dimension styles and text heights scale in RhinoCommon before v3b | Decided |
| Add to Model: existing ID (2026-11-29) | An error unless Replace is True; Replace is the deliberate in-place update (Open → Add → Write to the same file) | Decided |
| Add to Model: Rhino 8 Model Objects (2026-11-29) | Accepted: Geometry also takes Rhino 8 Grasshopper's Model Objects, keeping their layer, name, colour and user text; explicit inputs override. Spike the API before v3c | Decided |
| Merge clashes | Same-named layers, blocks, materials, linetypes and dimension styles are merged if identical, otherwise renamed and flagged. Never silently overwritten | Decided |
| Write safety | Nothing is written until the Write button is clicked (Run and auto-write were removed from v3a). Unchanged files are never rewritten. Writes go through a temp file and a swap, with an optional `.bak.3dm` | Decided |
| Snapshot becomes Open Model | Open Model and Filter Model replace Snapshot. Snapshot stays hidden and obsolete, outputting a Model, so v2 `.gh` files still work. The Model Snapshot wire type goes. Breaking, but v2 was never published. Built in v3a (2026-11-29) | Decided |
| Model implementation | DittoHopper's own immutable Model with copy-on-write entries, and `File3dm` only for reading and writing; deterministic IDs for everything DittoHopper creates. Built in v3a (2026-11-29); see "v3a as built" for what RhinoCommon 8 can't carry | Decided |
| Tally | A list of two or more Models on Model Diff's B is a tally of A (the whole) against the parts; one verdict per component. Pass: every object in exactly one part, none extra, none changed. Built in v3b (0.3.0-beta.2): see "v3b as built" | Proposed |
| Blocks across grids or units (2026-11-30, coordinator, v3b review round 3) | No geometric verifier: a definition on another grid or in other units is verified only byte for byte; otherwise "can't verify block X (different tolerance or units)", and the tally fails | Decided |
| Review hierarchy (2026-12-01, owner, after trying 0.3.0-beta.2) | The Changes tab has a Model section (tables, document) above an Objects section (Geometry, Attributes), By change or By object; user text by key; an edited block's instances under it; double-click isolates (fading the rest); the Unchanged chip toggles unchanged context; layer visibility and lock and the document's user text and notes never fail a gate. See "Review hierarchy as built" | Decided |
| Tally: positive verification only (2026-11-30, coordinator, v3b review round 2) | The tally passes only on what it verified; what it can't verify (a definition it can't compare, conflicting evidence, a source it isn't watching) fails it with a reason | Decided |
| Tally identity (2026-11-30, coordinator, v3b review) | A part from Split or Merge of this whole: its recorded provenance decides identity. Matching (passes 1–3) is only the fallback for parts without it, and an unresolved conflict (GUID one way, geometry another) is "ambiguous", a failure, never a Pass | Decided |
| Merge and Split equality (2026-11-30, coordinator, v3b review) | When in doubt, it differs: same-named entries that differ in anything but the identity fields (and a layer's visible, locked and expanded state) are renamed and reported. No field-picking | Decided |
| Object matching | Five-pass cascade, each pair with `matchedBy` and confidence | Proposed |
| Geometry classification | Six-level ladder, steps 2–5 only on hash-differing pairs | Proposed |

## Open questions

The owner answered the seven earlier questions on 2026-11-27 and the v3 questions on 2026-11-29; the answers are in Decisions. Nothing is open: the four v3 questions were answered on 2026-11-29 and are in Decisions (Merge layer state, Merge units, Add to Model ID clash, Rhino 8 Model Objects).

## Roadmap

1. **v0a, core and fixtures.** Snapshot, table diff, matching passes 1–3, property compare, ladder steps 1–3, change sets, JSON output. Gate: the fixture suite passes, and noise is measured on two or three real project revisions.
2. **v0, Grasshopper.** The components in the UX table, matching passes 4–5, ladder steps 4–5, detectors. Gate: the owner uses it on a real revision and trusts the result.
3. ~~**v1a, Rhino plug-in.**~~ Built (PR #9), tried by the owner and dropped on 2026-11-29. Its presentation model (Core's `Review`), the gate, `DiffScene` and `DocumentChanges` carried over.
4. **v2, the diff is the panel (0.2.0-beta.2).** Model Diff as the review panel on the GH canvas, as specified under UX: grouped rows, chips, card, the panel's state saved in the .gh file, Result / Changes / Focus / Pass, Compact, the focused row in the viewport, stale detection.
5. **v3a, the Model type, Open Model and Write Model with diff before write.** **Built (0.3.0-beta.1, 2026-11-29);** see "v3a as built" under Authoring (v3). The immutable Model with copy-on-write and per-entry snapshot caching; Open Model (which replaces Snapshot, kept hidden as obsolete) and Filter Model; Model Diff taking Models; Write Model with its review body, the exact fingerprint, the temp-and-swap write, Backup, Version, the target-open and locked checks, and the evaluation order for writes (auto-write was built, then removed from v3a in review: see "v3a as built").
   - *Acceptance:* Open → Write to a new path, then Open that file again: Model Diff between the two reports 0 changes, and the fingerprints are equal. Writing an unchanged Model skips the file and leaves its bytes and modified time alone. A file changed on disk after the review is not overwritten. A failure while writing a temp file leaves every target untouched. A Write Model writing a file that an Open Model upstream of it reads, with auto-write on, writes at most once and then stops with its remark. A v2 `.gh` with a Snapshot still opens and solves. Everything follows v2's evaluation order: no write during a solution, and no follow-up chains.
   - *Tests:* Rhino-free unit tests for the token parser, path sanitising and collisions, the plan (new, no change, changed, blocked), and the fingerprint's ordering. Rhino integration tests (opt-in, as today) generate fixture models at run time with `FixturePair`-style builders into a temp folder and never commit a `.3dm`: round trips for every carried table, units and the version 7 and 8 writes; the temp-and-swap under a file held open by the test (a sharing violation) and under a fault injected between temp and swap; Grasshopper tests that solve real definitions (Open → Write, Button on Run, the queued click during a solution, and a reader of the written file expiring once).
6. **v3b, Split, Merge and the tally.** **Built (0.3.0-beta.2, 2026-11-30);** see "v3b as built" under Authoring (v3). Split Model with rules A–D and the leftovers error; Merge Models with Prefix and its tokens, the clash policy, units and ID collisions; Model Diff's tally with its panel, Pass, Diff Filter kinds and Diff Preview colours.
   - *Acceptance:* split → tally passes on a generated building-like model (the noise-report generator's) under each rule; merging those parts back gives a model whose diff against the original is 0 object changes (table events only for prefixes); a leftover lists every unmatched layer with the right counts and writes nothing; every clash kind is merged when identical and renamed and reported when not; rerunning a merge or split gives the same IDs, so a second Write skips every file.
   - *Tests:* Rhino-free tests for pattern assignment (first match wins, `Structure` vs `Structure::*`, commas in names), the leftover message, clash decisions and rename counters, deterministic IDs, and the tally's counting on hand-built snapshots (missing, doubled, extra, changed). Integration fixtures generated at run time: parts with clashing layers, blocks (nested), materials, linetypes and dimension styles, a part in metres among millimetres, two parts from one template (colliding IDs), groups spanning parts, and a definition used by no part. New rows in the test plan below.
7. **Review hierarchy (0.3.0-beta.3, 2026-12-01).** Built: the review panel's Model and Objects sections, By change / By object, user text by key, an edited block's instances under it, document user text and notes, layer visibility and lock as ignorable, isolation and the Unchanged chip, and Model Diff's preview of every shown row. See "Review hierarchy as built" under UX.
7a. **Nest Layers and picked objects (0.3.0-beta.5, 2026-12-02).** Built: Filter Model's Objects and Nest Layers; see "Nest Layers and picked objects as built" under Authoring (v3).
8. **v3c, Add to Model.** Geometry with layer, name, colour and user text into a new or existing Model; stable IDs from a key, or deterministic IDs without one; Replace.
   - *Acceptance:* a GH definition writing 1,000 panels through Add to Model → Write Model, rerun unchanged, writes nothing; after moving 12 panels it reports 12 modified, not removed + added; a duplicate key value is an error that names the value; no Rhino document object is created at any point.
   - *Tests:* Rhino-free tests for ID derivation (with and without a key, ties among equal hashes) and user-text parsing; Grasshopper integration tests on generated geometry, checking the open document's object count stays the same.
9. **v2b, review state** (after v3). The Layers matrix tab; approval and sign-off of a review (see "Later: approval / sign-off review"), "intended"; Restore from A; the layer flow view; the other viewport modes.
10. **Later.** Split by levels (Z bands) and by a custom key from Grasshopper (a Model Objects component that exposes attributes, and Keys in); worksessions, attached and linked blocks, and referenced files; block instances, hatches and dimensions in Add to Model; snapshot history sidecar, headless runs on Rhino.Compute or CI, per-face Brep matching, object join and split detection.

## Test plan

Build a fixture pair of .3dm files for each case, with the expected `DiffResult` stored as golden JSON. Track two numbers per fixture: reported rows against true changes (noise), and wrong pairings (must be zero for certain passes).

| Fixture | Edit made in B | Expected result |
| --- | --- | --- |
| layer-rename | Rename `Walls` to `A-WALL` | 1 Renamed event, 0 object rows |
| layer-reparent | Move `Furniture` under a new `Interior` | 1 Reparented + 1 Added layer event |
| layer-split | Split `Slabs` across two new layers | 1 Split event, inferred, with shares |
| bylayer-color | Change a layer color | 1 layer event, 0 own object changes |
| gh-rebake | Delete and re-bake everything from GH | All matched by hash, 0 changes |
| paste-between-files | Copy objects into a new file | Matched by hash or shape signature |
| tiny-nudge | Move one column 0.8 mm | Moved, flagged Tiny nudge |
| default-layer | Move 23 objects to `Default` | 1 change set, flagged |
| curve-rebuild | Rebuild a curve, keeping its shape | Data-only |
| cv-edit | Drag one control point | Edited, CV index and distance |
| seam-and-flip | Move a closed curve's seam; flip another | Both Data-only |
| brep-open | Delete one face of a solid | Topology changed: solid became open |
| nested-block | Edit a nested block definition | Each instance reports it; definition is root cause |
| user-text | Change, add and remove keys | One change per key |
| copy-in-place | Duplicate an object in place | Added, flagged Duplicate |

**Authoring fixtures (v3).** Generated at run time like the pairs above; no `.3dm` is committed.

| Fixture | Setup | Expected result |
| --- | --- | --- |
| write-roundtrip | Open a generated model, write it to a new path, open that | Diff 0 changes; fingerprints equal; every carried table present |
| write-unchanged | Write the same Model twice | Second write skips the file; bytes and modified time unchanged |
| write-raced | Change the target on disk after the review, then press Write | Not written; the row says it changed on disk |
| write-loop | Open `a.3dm` → Add to Model → Write `a.3dm` | Nothing writes but a click on Write (Run and auto-write removed from v3a); each click writes once |
| split-patterns | Names `structure`, `facade`, `mep`; Patterns `Structure::*`, `Facade::*`, `MEP::*`; 17 objects on `Default` | Error listing `Default 17`, suggests `rest ← *`; no Models out |
| split-catch-all | As above, plus `rest ← *` | 4 parts; tally passes |
| split-blocks | Nested blocks used in two parts | Each part holds the definitions it uses, nested ones included |
| merge-clash | Two parts with a same-named identical layer, a differing block and a differing material | Layer merged; block and material renamed `(file)` and reported |
| merge-ids | Two parts from one template (colliding object and layer IDs) | IDs reassigned deterministically; a rerun gives the same IDs |
| merge-units | A part in metres among millimetre parts | Scaled ×1000, reported; tally passes |
| tally-fail | A split part with one object removed and another copied into a second part | Missing 1, In two parts 1; Pass false |
| add-stable | 1,000 panels with `Panel-ID`; move 12 | 12 modified, 0 added or removed |

## Sources

Interactive HTML mocks from the design session. Open them in a browser:

- [p1-gh-fit.html](mocks/p1-gh-fit.html): GH fit and architecture
- [p2-matching.html](mocks/p2-matching.html): GUID vs cascade demo
- [p3-layers.html](mocks/p3-layers.html): layer mapping and root causes
- [p4-ui.html](mocks/p4-ui.html): GH definition and Rhino review panel. **Superseded 2026-11-29**: its Open Review and Rhino panel were dropped; see v2-gh-panel
- [p5-props-a.html](mocks/p5-props-a.html): scope, matrix and change sets
- [p5-props-b.html](mocks/p5-props-b.html): object cards, layer flow, viewport modes, detectors
- [p6-geometry.html](mocks/p6-geometry.html): geometry ladder and examples
- [v1-review.html](mocks/v1-review.html): v1 review panel and viewport HUD, using real output from a generated revision (added 2026-11-28; supersedes panel B of p4-ui). **Superseded 2026-11-29** by v2-gh-panel
- [v2-gh-panel.html](mocks/v2-gh-panel.html): Model Diff as the review panel on the Grasshopper canvas (a path into A, B empty), with the viewport, Compact and zoomed-out states (added 2026-11-29; the current UI)
- [v3-authoring.html](mocks/v3-authoring.html): v3 authoring on the canvas: issuing one combined model (Merge → Write, with a tally), splitting a model for consultants (the leftovers error, then a catch-all part), and writing GH output to a file with Add to Model (added 2026-11-29)
- [v3-split-options.html](mocks/v3-split-options.html): the split rules compared on one example model, with the ones chosen for v3 marked (added 2026-11-29)
- [v3-review-hierarchy.html](mocks/v3-review-hierarchy.html): the review panel's Model and Objects sections, By change / By object, user text by key, an edited block's instances, isolation by double-click and the Unchanged chip (approved 2026-12-01; built in 0.3.0-beta.3)
