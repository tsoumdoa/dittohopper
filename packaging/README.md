# DittoHopper

Compare two Rhino models in Grasshopper and see what changed, and what did not.
For Rhino 8.20+ on Windows, running .NET 8.

Drop the `.yak` file onto a Rhino window, accept the installation, then restart
Rhino. In Grasshopper, the components are on the **DittoHopper** tab:

- **Diff:** Snapshot, Diff Settings, and Model Diff, which is the review panel on the canvas: the
  changes grouped, a card per change, tick boxes saved in the .gh file, a gate (Pass) and Ok
- **Review:** Diff Filter (objects by kind, and the table events) and Diff Preview
- **Write:** Stamp IDs, the only component that changes the Rhino model: once per press of a Button wired to Run

Quick start: a Panel holding the path of the revision to compare with, into
Model Diff's A. Leave B empty: it is the open document, live. Tick the rows off in
the panel; connect Diff Preview to Result to see the changes in colour.

Use Rhino's `SetDotNetRuntime` command to select .NET 8 if necessary. macOS,
Rhino 7 and .NET Framework are not supported. Keep the package files together:
the .gha needs the DLLs beside it.

DittoHopper works offline: it sends nothing anywhere and has no telemetry.

Source, documentation and issues: https://github.com/tsoumdoa/dittohopper
