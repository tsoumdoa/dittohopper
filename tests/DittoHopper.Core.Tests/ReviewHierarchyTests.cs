using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>
/// The review's hierarchy (docs/mocks/v3-review-hierarchy.html): a Model section (tables and the document) above an
/// Objects section (Geometry and Attributes), By change or By object; user text by key; an edited block's instances under
/// it; the document's user text and notes; and the panel state that walks, collapses and isolates them.
/// </summary>
public class ReviewHierarchyTests
{
    private static Review Review(SnapshotBuilder a, SnapshotBuilder b, DiffSettings? settings = null, IEnumerable<string>? gate = null,
        Func<ModelSnapshot, ModelSnapshot>? editA = null, Func<ModelSnapshot, ModelSnapshot>? editB = null)
    {
        var ma = a.Build();
        var mb = b.Build();
        if (editA is not null) ma = editA(ma);
        if (editB is not null) mb = editB(mb);
        return Core.Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, settings), ma, mb), gate);
    }

    /// <summary>
    /// A layer renamed and one hidden; a material renamed; Panel-07 moved and given new user text; D-1, D-2 and D-3 with
    /// user text changed (D-3 renamed too); C-10 recoloured; C-12 deleted; B-31 added.
    /// </summary>
    private static (SnapshotBuilder A, SnapshotBuilder B) Tower()
    {
        var a = new SnapshotBuilder();
        var glass = a.Layer("Glass", a.Layer("Facade"));
        var furniture = a.Layer("Furniture");
        var doors = a.Layer("Doors");
        var columns = a.Layer("Columns");
        var concrete = a.NewId();
        a.Materials.Add(new TableRecord { Id = concrete, Name = "Concrete", ContentHash = 7 });
        var wip = new Dictionary<string, string> { ["status"] = "wip" };
        var p07 = a.Object(glass, o => o with { Name = "Panel-07", UserText = wip }, at: new Vec3(0, 0, 0));
        a.Object(furniture, o => o with { Name = "Desk" });
        var d1 = a.Object(doors, o => o with { Name = "D-1", UserText = wip });
        var d2 = a.Object(doors, o => o with { Name = "D-2", UserText = wip });
        var d3 = a.Object(doors, o => o with { Name = "D3", UserText = wip });
        var c10 = a.Object(columns, o => o with { Name = "C-10", Material = new(concrete, ValueSource.ByObject) });
        var c12 = a.Object(columns, o => o with { Name = "C-12" });
        a.Object(columns, o => o with { Name = "C-13" });

        var b = a.Clone();
        b.EditLayer(glass, l => l with { Name = "Glazing" });
        b.EditLayer(furniture, l => l with { Visible = false });
        b.Materials[0] = b.Materials[0] with { Name = "Concrete-C40" };
        var issued = new Dictionary<string, string> { ["status"] = "issued" };
        b.Edit(p07, o => o with { UserText = issued, Geometry = o.Geometry with { Hash = 99 } });
        b.Edit(d1, o => o with { UserText = issued });
        b.Edit(d2, o => o with { UserText = new Dictionary<string, string> { ["status"] = "hold" } });
        b.Edit(d3, o => o with { Name = "D-03", UserText = issued });
        b.Edit(c10, o => o with { Color = new(Fixtures.Red, ValueSource.ByObject) });
        b.RemoveObject(c12);
        b.Object(columns, o => o with { Name = "B-31" });
        return (a, b);
    }

    [Fact]
    public void TableChangesAreUnderModelAndObjectChangesUnderGeometryOrAttributes()
    {
        var (a, b) = Tower();
        var review = Review(a, b);

        Assert.Equal([ReviewGroupKind.Layers, ReviewGroupKind.Materials], review.ModelGroups.Select(g => g.Kind));
        Assert.All(review.ModelGroups, g => Assert.Equal(ReviewSection.Model, g.Section));
        Assert.Equal(["Facade::Glass", "Furniture"], review.ModelGroups[0].Rows.Select(r => r.Name).Order());
        Assert.Equal("Concrete", Assert.Single(review.ModelGroups[1].Rows).Name);

        var byChange = review.ObjectGroups(ObjectGrouping.ByChange);
        Assert.Equal([ReviewGroupKind.Geometry, ReviewGroupKind.Attributes], byChange.Select(g => g.Kind));
        // Geometry: what changed the objects themselves. Attributes: everything else.
        Assert.Equal([ReviewStatus.Modified, ReviewStatus.Added, ReviewStatus.Removed], byChange[0].Rows.Select(r => r.Status).Order());
        Assert.Equal(["C-10", "D-03", "User text · status"], byChange[1].Rows.Select(r => r.Name).Order());
        // The rows by change, by object and the Model rows are what each grouping lists, in order.
        Assert.Equal(review.ModelGroups.Concat(byChange).SelectMany(g => g.Rows), review.RowsOf(ObjectGrouping.ByChange));
    }

    [Fact]
    public void ByObjectGivesOneRowPerObjectUnderGeometryIfAnyChangeIsGeometryElseAttributesOnly()
    {
        var (a, b) = Tower();
        var review = Review(a, b);
        var groups = review.ObjectGroups(ObjectGrouping.ByObject);

        Assert.Equal([ReviewGroupKind.Geometry, ReviewGroupKind.AttributesOnly], groups.Select(g => g.Kind));
        Assert.Equal("Attributes only", groups[1].Label);
        Assert.Equal(["B-31", "C-12", "Panel-07"], groups[0].Rows.Select(r => r.Name).Order());
        Assert.Equal(["C-10", "D-03", "D-1", "D-2"], groups[1].Rows.Select(r => r.Name).Order());

        // Its changes are joined in the description, and all of them are in its card.
        var d3 = groups[1].Rows.Single(r => r.Name == "D-03");
        Assert.Equal("Name D3 → D-03 · user text status: wip → issued", d3.Description);
        Assert.Equal(2, d3.Sets.Count);
        Assert.Single(d3.Objects);
        var card = review.Card(d3);
        Assert.Contains(new CardChange("name", "D3", "D-03"), card.Changed);
        Assert.Contains(new CardChange("user text status", "wip", "issued"), card.Changed);

        // By change, an object that changed twice is in both sub-groups.
        var byChange = review.ObjectGroups(ObjectGrouping.ByChange);
        Assert.Contains(byChange[0].Rows, r => r.Objects.Any(p => review.Run.ObjectB(p.B!.Value)?.Name == "Panel-07"));
        Assert.Contains(byChange[1].Rows, r => r.Objects.Any(p => review.Run.ObjectB(p.B!.Value)?.Name == "Panel-07"));
    }

    [Fact]
    public void UserTextIsOneRowPerKeyWithAChildPerValueChange()
    {
        var (a, b) = Tower();
        var review = Review(a, b);
        var row = review.Rows.Single(r => r.Name == "User text · status");

        Assert.Equal(ReviewGroupKind.Attributes, row.Group);
        Assert.Equal("Changed on 4 objects", row.Description);
        Assert.Equal("2 values", row.Layer);
        Assert.Equal(4, row.Objects.Count);
        // Most objects first; each child has its own objects, a subset of the key's.
        Assert.Equal(["wip → issued", "wip → hold"], row.Children.Select(c => c.Name));
        Assert.Equal(["×3", "×1"], row.Children.Select(c => c.Layer));
        Assert.Equal("D-03, D-1, Panel-07", row.Children[0].Description);
        Assert.All(row.Children, c => Assert.Subset(row.Objects.ToHashSet(), c.Objects.ToHashSet()));
        Assert.Equal(row.Sets.Count, row.Children.Sum(c => c.Sets.Count));

        // An added key reads "added on".
        var (a2, b2) = Tower();
        foreach (var o in b2.Objects.Where(o => o.Name is "C-13" or "B-31").ToList())
            b2.Edit(o.Id, x => x with { UserText = new Dictionary<string, string> { ["fire"] = "R60" } });
        var added = Review(a2, b2).Rows.Single(r => r.Name == "User text · fire");
        Assert.Equal("Added on 1 object", added.Description); // B-31 is new: its user text is part of being added
        Assert.Equal("— → R60", Assert.Single(added.Children).Name);
    }

    [Fact]
    public void AnEditedBlockIsOneModelRowWithItsInstancesAndOnlyInstancesWithTheirOwnChangeAreUnderObjects()
    {
        var (a, b, inner, outer) = Fixtures.NestedBlock();
        // One outer instance also moved on its own.
        b.Edit(outer[0], o => o with { InstanceXform = Xform.Translation(5, 0, 0) });
        var review = Review(a, b);

        var block = Assert.Single(review.ModelGroups.Single(g => g.Kind == ReviewGroupKind.Blocks).Rows);
        Assert.Equal("Inner", block.Name);
        Assert.Equal("5 instances", block.Layer);
        // Its instances: the two placed directly and the three outer ones it changes through the nesting.
        Assert.Equal(5, block.Children.Count);
        Assert.All(block.Children, c => Assert.Equal(ReviewStatus.Event, c.Status));
        Assert.Contains(block.Sets, s => s.Change?.Property == PropertyKind.BlockContent);

        // Under Objects only the moved instance, for its move; never for the definition.
        var objects = review.ObjectGroups(ObjectGrouping.ByChange).SelectMany(g => g.Rows).ToList();
        var moved = Assert.Single(objects);
        Assert.Equal(PropertyKind.Transform, moved.Set!.Change!.Property);
        Assert.Equal([new ObjectPair(outer[0], outer[0])], moved.Objects);
        Assert.DoesNotContain(review.ObjectGroups(ObjectGrouping.ByObject).SelectMany(g => g.Rows), r => r.Sets.Any(s => s.Change?.Property == PropertyKind.BlockContent));

        // Changes still passes the definition's instance changes on, through the block's row.
        var state = new PanelState();
        state.Attach(review);
        Assert.Contains(state.Visible.SelectMany(r => r.Sets), s => s.Change?.Property == PropertyKind.BlockContent);
    }

    [Fact]
    public void DocumentUserTextAndNotesAreDiffedUnderModelDocumentAndNeverFailAGate()
    {
        var a = new SnapshotBuilder();
        var layer = a.Layer("Walls");
        a.Object(layer);
        var b = a.Clone();
        var review = Review(a, b, gate: ["*"],
            editA: m => m with
            {
                DocumentText = new Dictionary<string, string> { ["rev"] = "3", ["old"] = "x" },
                Notes = "Issued for coordination\nColumns as drawn",
            },
            editB: m => m with
            {
                DocumentText = new Dictionary<string, string> { ["rev"] = "4", ["stage"] = "IFC" },
                Notes = "Issued for construction\nColumns as drawn\nColumns re-checked 30 Nov",
            });

        var events = review.Run.Result.TableEvents;
        Assert.All(events, e => Assert.Equal(TableKind.Document, e.Table));
        Assert.Equal(["old", "rev", "stage", "Notes"], events.Select(e => e.Label).Order(StringComparer.Ordinal).OrderBy(l => l == "Notes"));
        Assert.Equal(TableEventKind.Removed, events.Single(e => e.Label == "old").Kind);
        Assert.Equal(TableEventKind.Added, events.Single(e => e.Label == "stage").Kind);
        Assert.Equal(("3", "4"), (events.Single(e => e.Label == "rev").From, events.Single(e => e.Label == "rev").To));

        var document = Assert.Single(review.ModelGroups);
        Assert.Equal(ReviewGroupKind.Document, document.Kind);
        var text = document.Rows.Single(r => r.Name == "User text");
        Assert.Equal("3 keys", text.Layer);
        Assert.Equal(3, text.Events.Count);
        Assert.Equal([new CardChange("old", "x", null), new CardChange("rev", "3", "4"), new CardChange("stage", null, "IFC")], review.Card(text).Changed);

        var notes = document.Rows.Single(r => r.Name == "Notes");
        Assert.Equal("Document notes changed: 1 line changed, 1 added", notes.Description);
        Assert.Equal(["- Issued for coordination", "+ Issued for construction", "+ Columns re-checked 30 Nov"], review.Card(notes).Diff.Select(l => l.ToString()));
        Assert.Contains(review.Card(notes).Why, w => w.Contains("never fail a gate", StringComparison.Ordinal));

        // Not on any layer: even a gate on the whole model passes.
        Assert.True(review.Gate!.Pass);
        Assert.Empty(text.Objects);
    }

    [Fact]
    public void LayerVisibilityAndLockAreIgnorableNeverFailAGateAndCanBeIgnored()
    {
        var a = new SnapshotBuilder();
        var furniture = a.Layer("Furniture");
        a.Object(furniture);
        var b = a.Clone();
        b.EditLayer(furniture, l => l with { Visible = false, Locked = true });

        var review = Review(a, b, gate: ["*"]);
        Assert.Equal(2, review.Rows.Count);
        Assert.All(review.Rows, r => Assert.True(r.Ignorable));
        Assert.All(review.Rows, r => Assert.Equal(ReviewGroupKind.Layers, r.Group));
        Assert.True(review.Gate!.Pass);
        Assert.Contains(review.Card(review.Rows[0]).Why, w => w.Contains("Ignore", StringComparison.Ordinal));

        // Outside the scope, still never a row that needs a look.
        Assert.All(Review(a, b, new DiffSettings { ScopeGlob = "Walls" }).Rows, r => Assert.False(r.NeedsLook));

        var ignored = Vocabulary.Ignore(new PropertyToggles(), ["visibility", "Locked"], out var unknown);
        Assert.Empty(unknown);
        Assert.Empty(Review(a, b, new DiffSettings { Toggles = ignored }).Rows);
    }

    [Fact]
    public void VisibilityAndLockAreInTheVocabularyComparedByDefaultAndNeverOnAnObjectCard()
    {
        Assert.Contains("visibility", Vocabulary.Names);
        Assert.Contains("lock", Vocabulary.Names);
        Assert.Equal("visibility", Vocabulary.Canonical("Visible"));
        Assert.Equal("lock", Vocabulary.Canonical("locked"));
        Assert.Equal([PropertyKind.Visible], Vocabulary.KindsOf("visibility"));
        var t = new PropertyToggles();
        Assert.True(t.Visibility && t.Lock);
        Assert.DoesNotContain("visibility", Vocabulary.Unchanged(t, instance: false, []));
        Assert.DoesNotContain("lock", Vocabulary.Unchanged(t, instance: true, []));
        Assert.DoesNotContain("visibility", Vocabulary.Describe(new DiffSettings()));
        Assert.EndsWith("display order, print width, visibility", Vocabulary.Describe(new DiffSettings { Toggles = t with { Visibility = false } }));
    }

    [Fact]
    public void NotesAreDiffedLineByLine()
    {
        Assert.Equal(["  a", "- b", "+ B", "  c", "+ d"], TextDiff.Lines("a\nb\nc", "a\r\nB\r\nc\r\nd").Select(l => l.ToString()));
        Assert.Equal(["+ only"], TextDiff.Lines(null, "only").Select(l => l.ToString()));
        Assert.Equal(["- gone"], TextDiff.Lines("gone", "").Select(l => l.ToString()));
        Assert.Equal("line endings only", Describe.NotesSummary("a\nb", "a\r\nb"));
        Assert.Equal("2 lines removed", Describe.NotesSummary("a\nb\nc", "a"));
    }

    // ---- The panel state. ----

    private static PanelState Attached(out Review review)
    {
        var (a, b) = Tower();
        review = Review(a, b);
        var state = new PanelState();
        state.Attach(review);
        return state;
    }

    [Fact]
    public void TheGroupingSwitchesTheObjectRowsKeepsAModelFocusAndMapsAnObjectOne()
    {
        var state = Attached(out var review);
        Assert.Equal(ObjectGrouping.ByChange, state.Grouping);
        int byChange = state.Total;

        var layer = review.Rows.First(r => r.Section == ReviewSection.Model);
        state.Focus(layer);
        int revision = state.Revision;
        state.Grouping = ObjectGrouping.ByObject;
        Assert.True(state.Revision > revision);
        Assert.Same(layer, state.Focused);
        Assert.Equal(review.RowsOf(ObjectGrouping.ByObject).Count, state.Total);
        Assert.NotEqual(byChange, state.Total);

        // An Objects row maps to the first row in the other grouping holding its first object, in its sub-group if it can
        // (review round 1, item 6): D-03 by object (Attributes only) is the name change by change (Attributes).
        var d3 = review.RowsOf(ObjectGrouping.ByObject).Single(r => r.Name == "D-03");
        state.Focus(d3);
        state.Grouping = ObjectGrouping.ByChange;
        Assert.Equal(ReviewGroupKind.Attributes, state.Focused!.Group);
        Assert.Contains(d3.Objects[0], state.Focused.Objects);
        // Panel-07 moved and got new user text: its move (Geometry) maps to its object row under Geometry, and back.
        var moved = review.Rows.Single(r => r.Group == ReviewGroupKind.Geometry && r.Status == ReviewStatus.Modified);
        state.Focus(moved);
        state.Grouping = ObjectGrouping.ByObject;
        Assert.Equal(("Panel-07", ReviewGroupKind.Geometry), (state.Focused!.Name, state.Focused.Group));
        state.Isolate(state.Focused);
        state.Grouping = ObjectGrouping.ByChange;
        Assert.Same(moved, state.Focused);
        Assert.Same(moved, state.Isolated);
        // Changes is by change, whatever the panel shows.
        Assert.Equal(review.Rows, state.Visible);
    }

    [Fact]
    public void TheModelChipHidesTheModelSectionAndNeedsALookFiltersFlaggedRows()
    {
        var state = Attached(out var review);
        Assert.Equal(review.ModelGroups.Sum(g => g.Rows.Count), state.Count(RowFilter.Events));
        state.ToggleFilter(RowFilter.Events);
        Assert.DoesNotContain(state.Shown, r => r.Section == ReviewSection.Model);
        Assert.DoesNotContain(state.Visible, r => r.Section == ReviewSection.Model);
    }

    [Fact]
    public void CollapsingASectionOrSubGroupHidesItsRowsFromTheListAndTheViewportButNotFromChanges()
    {
        var state = Attached(out var review);
        int all = state.Shown.Count;
        var attributes = review.ObjectGroups(ObjectGrouping.ByChange).Single(g => g.Kind == ReviewGroupKind.Attributes);

        state.ToggleCollapsed(PanelState.KeyOf(attributes));
        Assert.True(state.IsCollapsed("Objects:Attributes"));
        Assert.Equal(all - attributes.Rows.Count, state.Shown.Count);
        Assert.DoesNotContain(state.Drawn, r => r.Group == ReviewGroupKind.Attributes);
        Assert.Equal(review.Rows, state.Visible);

        state.ToggleCollapsed(PanelState.KeyOf(ReviewSection.Model));
        Assert.DoesNotContain(state.Shown, r => r.Section == ReviewSection.Model);
        Assert.Equal(review.ObjectGroups(ObjectGrouping.ByChange).Single(g => g.Kind == ReviewGroupKind.Geometry).Rows, state.Drawn);

        state.ToggleCollapsed(PanelState.KeyOf(ReviewSection.Model));
        state.ToggleCollapsed(PanelState.KeyOf(attributes));
        Assert.Equal(all, state.Shown.Count);
    }

    [Fact]
    public void AnExpandedRowsChildrenAreListedUnderItAndWalkedByPreviousAndNext()
    {
        var state = Attached(out var review);
        var key = review.Rows.Single(r => r.Name == "User text · status");
        Assert.DoesNotContain(key.Children[0], state.Shown);

        state.ToggleExpanded(key);
        Assert.True(state.IsExpanded(key));
        var shown = state.Shown.ToList();
        int at = shown.IndexOf(key);
        Assert.Equal(key.Children, shown.Skip(at + 1).Take(key.Children.Count));

        state.Focus(key);
        Assert.Same(key.Children[0], state.Move(+1));
        Assert.Same(key, state.ParentOf(key.Children[0]));
        Assert.Same(key.Children[1], state.Move(+1));
        Assert.Same(key.Children[0], state.Move(-1));
        // A focused child survives a solve of the same change.
        state.Attach(review);
        Assert.Same(key.Children[0], state.Focused);
        // Collapsed again, its children aren't walked; the focus on one stays, hidden.
        state.ToggleExpanded(key);
        Assert.DoesNotContain(key.Children[0], state.Shown);
        Assert.Same(key.Children[0], state.Focused);
    }

    [Fact]
    public void IsolatingARowFocusesItAndNullExits()
    {
        var state = Attached(out var review);
        var row = review.Rows.Single(r => r.Status == ReviewStatus.Removed);
        int revision = state.Revision;

        state.Isolate(row);
        Assert.Same(row, state.Isolated);
        Assert.Same(row, state.Focused);
        Assert.True(state.Revision > revision);

        // ▲ ▼ move the isolation with the focus.
        var next = state.Move(+1)!;
        Assert.Same(next, state.Isolated);

        // Never a toggle (review round 4, item 4): isolating the isolated row keeps it; null exits.
        Assert.True(state.Isolate(next));
        Assert.Same(next, state.Isolated);
        state.Isolate(null);
        Assert.Null(state.Isolated);
        Assert.Same(next, state.Focused);

        state.Isolate(row);
        state.Isolate(null);
        Assert.Null(state.Isolated);

        // Transient: a restore (a .gh opened) starts without one.
        state.Isolate(row);
        state.Restore([], ReviewTab.Changes, state.FocusKey);
        Assert.Null(state.Isolated);
        Assert.Same(row, state.Focused);
    }

    [Fact]
    public void TheUnchangedToggleIsOffByDefaultMovesTheRevisionAndIsRestored()
    {
        var state = Attached(out _);
        Assert.False(state.ShowUnchanged);
        int revision = state.Revision;
        state.ShowUnchanged = true;
        Assert.True(state.Revision > revision);

        var restored = new PanelState();
        restored.Restore([RowFilter.Events], ReviewTab.Unchanged, null, ObjectGrouping.ByObject, savedUnchanged: true);
        Assert.True(restored.ShowUnchanged);
        Assert.Equal(ObjectGrouping.ByObject, restored.Grouping);
        Assert.Equal(ReviewTab.Unchanged, restored.Tab);
    }

    // ---- Review round 1. ----

    /// <summary>Three doors and a wall go from status wip to issued; the scope is Doors, so the wall's needs a look.</summary>
    private static Review StatusOutsideScope(out ChangeSet inScope)
    {
        var a = new SnapshotBuilder();
        var doors = a.Layer("Doors");
        var walls = a.Layer("Walls");
        var wip = new Dictionary<string, string> { ["status"] = "wip" };
        var ids = Enumerable.Range(0, 3).Select(i => a.Object(doors, o => o with { Name = $"D-{i}", UserText = wip })).ToList();
        ids.Add(a.Object(walls, o => o with { Name = "W-1", UserText = wip }));
        var b = a.Clone();
        foreach (var id in ids) b.Edit(id, o => o with { UserText = new Dictionary<string, string> { ["status"] = "issued" } });
        var review = Review(a, b, new DiffSettings { ScopeGlob = "Doors" });
        inScope = review.Run.Result.ChangeSets.Single(s => !s.NeedsLook);
        return review;
    }

    [Fact]
    public void NeedsALookOffKeepsAKeysUnflaggedValueChangesInTheListTheViewportAndChanges()
    {
        var review = StatusOutsideScope(out var inScope);
        var key = Assert.Single(review.Rows);
        Assert.True(key.NeedsLook);
        // A child per value change, apart for the objects that need a look.
        Assert.Equal([(true, 1), (false, 3)], key.Children.Select(c => (c.NeedsLook, c.Objects.Count)));

        var state = new PanelState();
        state.Attach(review);
        state.ToggleExpanded(key);
        state.ToggleFilter(RowFilter.NeedsLook);
        // The three in-scope edits stay: in Changes, in the list (the key, then its unflagged child) and in the viewport.
        Assert.Equal([inScope], state.Changes.Sets);
        Assert.Equal([key, key.Children[1]], state.Shown);
        Assert.Equal([key], state.Drawn);
        Assert.Equal(inScope.Objects.ToHashSet(), state.ShownObjects(key).ToHashSet()); // drawn as the doors only
        // Changes doesn't depend on the grouping.
        state.Grouping = ObjectGrouping.ByObject;
        Assert.Equal([inScope], state.Changes.Sets);
        Assert.Equal(3, state.Shown.Count); // the three doors; the wall needs a look
    }

    [Fact]
    public void ANestedEditOnALockedLayerNeedsALookOnTheDefinitionAndTheInstance()
    {
        var (a, b, inner, outer) = Fixtures.NestedBlock();
        var locked = a.Layer("Locked", locked: true);
        a.Edit(outer[0], o => o with { LayerId = locked });
        b.Layers.Add(a.Layers.Single(l => l.Id == locked));
        b.Edit(outer[0], o => o with { LayerId = locked });
        var review = Review(a, b);

        var flagged = review.Run.Result.ChangeSets.Single(s => s.Flags.Contains(Detectors.LockedOrHiddenLayer));
        var block = review.Rows.Single(r => r.Group == ReviewGroupKind.Blocks);
        Assert.True(block.NeedsLook);
        Assert.Contains("Locked or hidden layer", block.Flags);
        var child = block.Children.Single(c => c.Objects[0] == new ObjectPair(outer[0], outer[0]));
        Assert.True(child.NeedsLook);
        Assert.Equal([flagged], child.Sets);
        Assert.All(block.Children.Where(c => c != child), c => Assert.False(c.NeedsLook));
        // Needs a look off: the definition's event and the unflagged instances stay, the flagged one goes.
        var state = new PanelState();
        state.Attach(review);
        state.ToggleExpanded(block);
        state.ToggleFilter(RowFilter.NeedsLook);
        Assert.Contains(block, state.Shown);
        Assert.DoesNotContain(child, state.Shown);
        Assert.DoesNotContain(flagged, state.Changes.Sets);
    }

    [Fact]
    public void AHiddenRowIsNotDrawnAndIsolatingKeepsHoldingUntilEscOrASecondDoubleClick()
    {
        var state = Attached(out var review);
        var removed = review.Rows.Single(r => r.Status == ReviewStatus.Removed);
        Assert.True(state.Isolate(removed));
        Assert.True(state.IsDrawn(removed));

        // A chip or a collapse hides it: not drawn, but nothing is cleared (review round 3): it draws again when shown.
        state.ToggleFilter(RowFilter.Removed);
        Assert.False(state.IsDrawn(removed));
        Assert.Same(removed, state.Isolated);
        state.ToggleFilter(RowFilter.Removed);
        Assert.True(state.IsDrawn(removed));
        state.ToggleCollapsed("Objects:Geometry");
        Assert.False(state.IsDrawn(removed));
        Assert.True(state.Isolating);
        state.ToggleCollapsed("Objects:Geometry");
        Assert.True(state.IsDrawn(removed));

        // A hidden row can't start an isolation.
        state.Isolate(null);
        state.ToggleFilter(RowFilter.Removed);
        Assert.False(state.Isolate(removed));
        Assert.False(state.Isolating);
    }

    [Fact]
    public void UserTextChildKeysDontCollideWhenKeysOrValuesHoldSeparators()
    {
        var a = new SnapshotBuilder();
        var layer = a.Layer("L");
        var x = a.Object(layer, o => o with { UserText = new Dictionary<string, string> { ["Spec"] = "Review:Draft" } });
        var y = a.Object(layer, o => o with { UserText = new Dictionary<string, string> { ["Spec:Review"] = "Draft" } });
        var b = a.Clone();
        b.Edit(x, o => o with { UserText = new Dictionary<string, string> { ["Spec"] = "Final" } });
        b.Edit(y, o => o with { UserText = new Dictionary<string, string> { ["Spec:Review"] = "Final" } });
        var review = Review(a, b);

        var children = review.Rows.SelectMany(r => r.Children).ToList();
        Assert.Equal(2, children.Count);
        Assert.NotEqual(PanelState.Identity(children[0]), PanelState.Identity(children[1]));
        var state = new PanelState();
        state.Attach(review);
        state.Focus(children[1]);
        Assert.Same(children[1], state.Focused);
    }

    [Fact]
    public void TheDocumentUserTextCardListsEveryKey()
    {
        var a = new SnapshotBuilder();
        a.Object(a.Layer("L"));
        var b = a.Clone();
        var keys = Enumerable.Range(0, 15).ToDictionary(i => $"k{i:00}", i => $"v{i}");
        var review = Review(a, b, editB: m => m with { DocumentText = keys });
        var row = review.Rows.Single(r => r.Name == "User text");
        Assert.Equal(15, review.Card(row).Changed.Count);
    }

    // ---- Review round 2. ----

    [Fact]
    public void WhatARowShowsIsDecidedOnceAndAHiddenChildIsNeitherShownNorIsolated()
    {
        var review = StatusOutsideScope(out var inScope);
        var key = Assert.Single(review.Rows);
        var wall = key.Children.Single(c => c.NeedsLook);
        var state = new PanelState();
        state.Attach(review);
        state.ToggleExpanded(key);
        Assert.Equal(4, state.ShownObjects(key).Count);
        state.ToggleFilter(RowFilter.NeedsLook);

        // (a) The wall's child shows nothing, isn't listed and can't be isolated.
        Assert.Empty(state.ShownObjects(wall));
        Assert.False(state.IsVisible(wall));
        Assert.False(state.Isolate(wall));
        Assert.False(state.Isolating);
        // (b) The key shows the three doors only: what its focus draws and outputs.
        Assert.Equal(inScope.Objects.ToHashSet(), state.ShownObjects(key).ToHashSet());
    }

    [Fact]
    public void AnEditedBlockShowsNoFlaggedInstanceWithNeedsALookOff()
    {
        var (a, b, inner, outer) = Fixtures.NestedBlock();
        var locked = a.Layer("Locked", locked: true);
        a.Edit(outer[0], o => o with { LayerId = locked });
        b.Layers.Add(a.Layers.Single(l => l.Id == locked));
        b.Edit(outer[0], o => o with { LayerId = locked });
        var review = Review(a, b);
        var block = review.Rows.Single(r => r.Group == ReviewGroupKind.Blocks);
        var state = new PanelState();
        state.Attach(review);
        var flagged = new ObjectPair(outer[0], outer[0]);
        Assert.Contains(flagged, state.ShownObjects(block));

        // (c) Needs a look off: the definition still shows its other instances, not the flagged one.
        state.ToggleFilter(RowFilter.NeedsLook);
        Assert.DoesNotContain(flagged, state.ShownObjects(block));
        Assert.Equal(4, state.ShownObjects(block).Count);
    }

    [Fact]
    public void AnObjectsRowNeverMapsToAModelRowOnAGroupingSwitch()
    {
        var state = Attached(out var review);
        // Panel-07 moved, its user text changed and its layer was renamed (a Model event that reaches it).
        var key = review.Rows.Single(r => r.Name == "User text · status");
        var child = key.Children.Single(c => c.Objects[0] == review.Rows.Single(r => r.Group == ReviewGroupKind.Geometry && r.Status == ReviewStatus.Modified).Objects[0]);
        state.Focus(child);
        state.Grouping = ObjectGrouping.ByObject;
        Assert.Equal(ReviewSection.Objects, state.Focused!.Section);
        Assert.Equal("Panel-07", state.Focused.Name);
    }

    [Fact]
    public void AReflaggedUserTextChildKeepsItsFocus()
    {
        var flagged = StatusOutsideScope(out _);
        var state = new PanelState();
        state.Attach(flagged);
        var wall = flagged.Rows[0].Children.Single(c => c.NeedsLook);
        state.Focus(wall);

        // The scope cleared: the wall's change is no longer apart, it's in the one child of wip → issued.
        var (ma, mb) = (flagged.Run.ModelA, flagged.Run.ModelB);
        var cleared = Core.Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb), ma, mb));
        state.Attach(cleared);
        var only = Assert.Single(cleared.Rows[0].Children);
        Assert.Same(only, state.Focused);
    }

    // ---- Review round 3. ----

    [Fact]
    public void ARescopedUserTextChildKeepsTheFocusOnTheObjectItWasOn()
    {
        // A door and a wall share wip → issued. Scope Doors flags the wall; Scope Walls flags the door: the two children
        // swap their objects, and the unflagged child's key still exists.
        var a = new SnapshotBuilder();
        var doors = a.Layer("Doors");
        var walls = a.Layer("Walls");
        var wip = new Dictionary<string, string> { ["status"] = "wip" };
        var door = a.Object(doors, o => o with { Name = "D-1", UserText = wip });
        var wall = a.Object(walls, o => o with { Name = "W-1", UserText = wip });
        var b = a.Clone();
        foreach (var id in new[] { door, wall }) b.Edit(id, o => o with { UserText = new Dictionary<string, string> { ["status"] = "issued" } });
        var byDoors = Review(a, b, new DiffSettings { ScopeGlob = "Doors" });
        var state = new PanelState();
        state.Attach(byDoors);
        var doorChild = byDoors.Rows[0].Children.Single(c => !c.NeedsLook);
        Assert.Equal(door, doorChild.Objects[0].A);
        state.Focus(doorChild);

        var byWalls = Review(a, b, new DiffSettings { ScopeGlob = "Walls" });
        state.Attach(byWalls);
        Assert.Equal(door, state.Focused!.Objects[0].A);
        Assert.True(state.Focused.NeedsLook);
    }

    // ---- Review round 4. ----

    [Fact]
    public void AChildShowsOnlyWhileItsParentIsExpanded()
    {
        var state = Attached(out var review);
        var key = review.Rows.Single(r => r.Name == "User text · status");
        var child = key.Children[0];
        state.ToggleExpanded(key);
        Assert.True(state.Isolate(child));
        Assert.True(state.IsDrawn(child));

        // The parent's twisty collapses it: not drawn, but focus and isolation stay, and expanding draws it again.
        state.ToggleExpanded(key);
        Assert.False(state.IsDrawn(child));
        Assert.Same(child, state.Isolated);
        state.ToggleExpanded(key);
        Assert.True(state.IsDrawn(child));
    }

    [Fact]
    public void TheGroupingSwitchPrefersARowThatShowsTheFocusedObject()
    {
        // A plate nudged 0.05 mm (a flagged tiny nudge) whose user text also changed (unflagged).
        var a = new SnapshotBuilder();
        var columns = a.Layer("Columns");
        var plate = a.Instance(columns, a.Block("Plate"));
        a.Edit(plate, o => o with { Name = "C-08", UserText = new Dictionary<string, string> { ["status"] = "wip" } });
        var b = a.Clone();
        b.Edit(plate, o => o with { InstanceXform = Xform.Translation(0.05, 0, 0), UserText = new Dictionary<string, string> { ["status"] = "issued" } });
        var review = Review(a, b);
        var state = new PanelState();
        state.Attach(review);
        Assert.Contains(review.Rows, r => r.Group == ReviewGroupKind.Geometry && r.NeedsLook);

        state.ToggleFilter(RowFilter.NeedsLook);
        state.Grouping = ObjectGrouping.ByObject;
        var plateRow = review.RowsOf(ObjectGrouping.ByObject).Single(r => r.Name == "C-08");
        Assert.NotEmpty(state.ShownObjects(plateRow)); // its user-text change passes the chips
        state.Focus(plateRow);

        // By change: not the hidden nudge (Geometry, like the object row), but a row that shows the plate.
        state.Grouping = ObjectGrouping.ByChange;
        Assert.NotNull(state.Focused);
        Assert.Contains(plateRow.Objects[0], state.ShownObjects(state.Focused!));
    }
}
