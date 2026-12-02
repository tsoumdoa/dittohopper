# DittoHopper

Compare Rhino models in Grasshopper and see what changed, and what did not. Author
.3dm files (open, filter, merge, split, write) with the diff as the check before
every write. For Rhino 8.20+ on Windows, running .NET 8.

Drop the `.yak` file onto a Rhino window, accept the installation, then restart
Rhino. In Grasshopper, the components are on the **DittoHopper** tab:

- **Model Diff**: the review panel on the canvas. The changes are grouped, with a
  card per change, filter chips, and a gate (Pass); model changes apart from object
  changes, by change or by object; double-click a row to isolate it in the viewport.
  Give it two or more parts on
  B and it tallies a whole against its parts.
- **Open Model, Filter Model, Merge Models, Split Model, Nest Layers**: build
  models in memory, without touching the Rhino document. Filter Model's Objects
  keeps just the objects you pick in Rhino (a Model Object parameter); Nest Layers
  puts top-level layers under a new parent layer, such as Issue-A, keeping their
  ids, so a diff shows them as moved.
- **Write Model**: shows what each write will change on disk, and writes only
  when you click Write. Files are swapped in safely; an interrupted write is
  reported and can be cleaned up, and DittoHopper never deletes your files.
- **Diff Filter, Diff Preview, Diff Settings, Stamp IDs**: helpers.

Quick start: a Panel holding the path of the revision to compare with, into
Model Diff's A. Leave B empty: it is the open document, live. Click a row in the
panel to see it; connect Diff Preview to Result to see the changes in colour.

This is a beta. Known limits: writing on every change and a Run input are not in
this version; models in custom units can't be written; a tally across different
units or tolerances can't verify blocks.

Use Rhino's `SetDotNetRuntime` command to select .NET 8 if necessary. macOS,
Rhino 7 and .NET Framework are not supported. Keep the package files together:
the .gha needs the DLLs beside it.

DittoHopper works offline: it sends nothing anywhere and has no telemetry.

Source, documentation and issues: https://github.com/tsoumdoa/dittohopper
