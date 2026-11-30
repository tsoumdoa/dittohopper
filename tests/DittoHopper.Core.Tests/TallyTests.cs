using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>
/// The tally on hand-built snapshots (v3b): a whole against its parts, matched with the certain passes only. Missing,
/// in two parts, extra and changed are counted; table events never fail it; two parts sharing an id (one template) don't
/// pair the wrong object; a Gate limits it.
/// </summary>
public sealed class TallyTests
{
    /// <summary>A whole with 3 objects on Structure and 2 on Facade, and its two parts (each a copy of it, cut down).</summary>
    private static (SnapshotBuilder Whole, SnapshotBuilder Structure, SnapshotBuilder Facade, Guid S, Guid F) Building()
    {
        var w = new SnapshotBuilder();
        var s = w.Layer("Structure");
        var f = w.Layer("Facade");
        w.Many(s, 3);
        w.Many(f, 2);
        var structure = w.Clone();
        structure.Info = structure.Info with { Source = "structure" };
        foreach (var id in structure.On(f)) structure.RemoveObject(id);
        structure.RemoveLayer(f);
        var facade = w.Clone(0x2000);
        facade.Info = facade.Info with { Source = "facade" };
        foreach (var id in facade.On(s)) facade.RemoveObject(id);
        facade.RemoveLayer(s);
        return (w, structure, facade, s, f);
    }

    private static TallyResult Run(SnapshotBuilder whole, IReadOnlyList<string>? gate = null, params SnapshotBuilder[] parts) =>
        Tally.Run(whole.Build(), [.. parts.Select(p => new TallyInput(p.Info.Source, p.Build()))], gate: gate);

    [Fact]
    public void EveryObjectInExactlyOnePartPasses()
    {
        var (w, s, f, _, _) = Building();
        var t = Run(w, null, s, f);
        Assert.True(t.Pass);
        Assert.Empty(t.Why);
        Assert.Equal(5, t.Checked);
        Assert.Equal(5, t.Accounted);
        Assert.Equal([3, 2], t.Parts.Select(p => p.Matched));
        Assert.Equal([0, 0], t.Parts.Select(p => p.Extra));
        Assert.All(t.Diffs.SelectMany(d => d.Result.Matches), m => Assert.True(m.By is MatchedBy.StableKey or MatchedBy.Guid or MatchedBy.GeometryHash));
    }

    /// <summary>The test plan's tally-fail: a split part with one object removed and another copied into a second part.</summary>
    [Fact]
    public void AnObjectRemovedAndAnotherCopiedIntoASecondPartFails()
    {
        var (w, s, f, structure, _) = Building();
        var lost = s.On(structure)[0];
        var copied = s.Objects.Single(o => o.Id == s.On(structure)[1]);
        s.RemoveObject(lost);
        f.Layers.Add(w.Layers.Single(l => l.Id == structure));
        f.Objects.Add(copied);
        var t = Run(w, null, s, f);
        Assert.False(t.Pass);
        Assert.Equal(lost, Assert.Single(t.Missing).Whole);
        var doubled = Assert.Single(t.Doubled);
        Assert.Equal(copied.Id, doubled.Whole);
        Assert.Equal([0, 1], doubled.Parts);
        Assert.Empty(t.Extra);
        Assert.Empty(t.Changed);
        Assert.Equal("1 object of the whole is in no part", t.Why[0]);
        Assert.Equal(3, t.Accounted);
    }

    [Fact]
    public void AnObjectOnlyAPartHasIsExtra()
    {
        var (w, s, f, _, facade) = Building();
        var extra = f.Object(facade);
        var t = Run(w, null, s, f);
        Assert.False(t.Pass);
        var item = Assert.Single(t.Extra);
        Assert.Equal(extra, item.PartObject);
        Assert.Equal([1], item.Parts);
        Assert.Equal("Facade", item.Layer);
        Assert.Equal(1, t.Parts[1].Extra);
    }

    [Fact]
    public void AMatchedObjectThatDiffersIsChanged()
    {
        var (w, s, f, structure, _) = Building();
        var id = s.On(structure)[0];
        s.Edit(id, o => o with { Name = "renamed" });
        var t = Run(w, null, s, f);
        Assert.False(t.Pass);
        var item = Assert.Single(t.Changed);
        Assert.Equal(id, item.Whole);
        Assert.Equal(id, item.PartObject);
        Assert.Equal(PropertyKind.Name, item.Change!.Change!.Property);
        Assert.Equal(4, t.Accounted);
    }

    /// <summary>
    /// Two parts from one template share an object id for two different objects; the merge kept the first and gave the
    /// second a new id. The tally finds each by its geometry first, so neither the shared id nor the new one is a failure.
    /// </summary>
    [Fact]
    public void AnIdTwoPartsShareDoesNotPairTheWrongObject()
    {
        var w = new SnapshotBuilder();
        var layer = w.Layer("Walls");
        var shared = SnapshotBuilder.Id(0x500);
        var first = new ObjectRecord { Id = shared, Kind = ObjectKind.Curve, LayerId = layer, Geometry = new GeometrySignature { Hash = 111, Centroid = new Vec3(0, 0, 0) } };
        var second = first with { Geometry = new GeometrySignature { Hash = 222, Centroid = new Vec3(5000, 0, 0) } };
        var renewed = second with { Id = SnapshotBuilder.Id(0x501) };
        w.Objects.AddRange([first, renewed]);
        var a = new SnapshotBuilder { Info = w.Info with { Source = "a" } };
        a.Layers.Add(w.Layers[0]);
        a.Objects.Add(first);
        var b = new SnapshotBuilder { Info = w.Info with { Source = "b" } };
        b.Layers.Add(w.Layers[0]);
        b.Objects.Add(second);
        var t = Run(w, null, a, b);
        Assert.True(t.Pass, string.Join("; ", t.Why));
        Assert.Equal(MatchedBy.GeometryHash, t.Diffs[1].Result.Matches.Single().By);
    }

    /// <summary>A changed object keeps its id, so it is still found by GUID once no part found it by its geometry.</summary>
    [Fact]
    public void AChangedObjectIsStillFoundByItsId()
    {
        var (w, s, f, structure, _) = Building();
        var id = s.On(structure)[0];
        s.Edit(id, o => o with { Geometry = o.Geometry with { Hash = 999 } });
        var t = Run(w, null, s, f);
        Assert.Empty(t.Missing);
        Assert.Empty(t.Extra);
        var changed = Assert.Single(t.Changed);
        Assert.Equal(id, changed.Whole);
        Assert.Equal(MatchedBy.Guid, t.Diffs[0].MatchOfA(id)!.By);
    }

    [Fact]
    public void ARenamedLayerIsATableEventThatNeverFails()
    {
        var (w, s, f, structure, _) = Building();
        s.EditLayer(structure, l => l with { Name = "Structure (team)" });
        var t = Run(w, null, s, f);
        Assert.True(t.Pass);
        var e = Assert.Single(t.Events);
        Assert.Equal(0, e.Part);
        Assert.Equal(TableEventKind.Renamed, e.Event.Kind);
        // A layer the whole has and a part lacks is what a part is: never listed.
        Assert.DoesNotContain(t.Events, x => x.Event.Kind == TableEventKind.Removed);
    }

    [Fact]
    public void AGateLimitsTheTallyToItsLayers()
    {
        var (w, s, f, structure, facade) = Building();
        s.RemoveObject(s.On(structure)[0]);
        f.Object(facade);
        Assert.False(Run(w, ["Structure"], s, f).Pass); // the missing one is on Structure
        var facadeOnly = Run(w, ["Facade"], s, f);
        Assert.False(facadeOnly.Pass); // the extra one is on Facade
        Assert.Empty(facadeOnly.Missing);
        Assert.Equal(2, facadeOnly.Checked);
        var none = Run(w, ["Nothing"], s, f);
        Assert.False(none.Pass);
        Assert.Equal(["Nothing"], none.GateUnmatched);
    }

    [Fact]
    public void PartsInOtherUnitsAreConvertedAndSaySo()
    {
        var (w, s, f, _, _) = Building();
        s.Info = s.Info with { Units = UnitSystem.Meters, HashGrid = 0.00001 };
        foreach (var o in s.Objects.ToList()) s.Edit(o.Id, x => x with { Geometry = x.Geometry with { Centroid = x.Geometry.Centroid * 0.001 } });
        var t = Run(w, null, s, f);
        Assert.True(t.Pass, string.Join("; ", t.Why));
        Assert.Contains(t.Notes, n => n.StartsWith("structure (B): Units differ", StringComparison.Ordinal));
    }

    [Fact]
    public void ADefinitionInNoPartIsANote()
    {
        var (w, s, f, _, _) = Building();
        w.Block("Unused door");
        var t = Run(w, null, s, f);
        Assert.True(t.Pass);
        Assert.Contains(t.Notes, n => n.Contains("Unused door", StringComparison.Ordinal));
    }

    /// <summary>The panel's presentation of a failing tally: groups, chips, cards, the verdict and its Pass.</summary>
    [Fact]
    public void TheReviewOfATallyHasItsOwnChipsGroupsAndVerdict()
    {
        var (w, s, f, structure, facade) = Building();
        s.RemoveObject(s.On(structure)[0]);
        f.Layers.Add(w.Layers.Single(l => l.Id == structure));
        f.Objects.Add(s.Objects[0]);
        f.Object(facade);
        s.Edit(s.On(structure)[1], o => o with { Name = "edited" });
        s.EditLayer(structure, l => l with { Name = "Structure (team)" });
        var review = Review.Tally(Run(w, null, s, f), "model.3dm");
        Assert.Equal(Review.TallyFilters, review.Filters);
        Assert.Equal([ReviewGroupKind.Missing, ReviewGroupKind.Doubled, ReviewGroupKind.Extra, ReviewGroupKind.Changed, ReviewGroupKind.TableEvents],
            review.Groups.Select(g => g.Kind));
        Assert.Equal("Accounted", review.UnchangedLabel);
        Assert.Equal(review.TallyResult!.Accounted, review.UnchangedCount);
        var state = new PanelState();
        state.Attach(review);
        Assert.Equal(1, state.Count(RowFilter.Missing));
        Assert.Equal(1, state.Count(RowFilter.Doubled));
        Assert.Equal(1, state.Count(RowFilter.Extra));
        Assert.Equal(1, state.Count(RowFilter.Changed));
        Assert.Equal(1, state.Count(RowFilter.Events));
        var v = state.Verdict(stale: false);
        Assert.Equal("TALLY FAIL", v.Badge);
        Assert.Equal(VerdictTone.Fail, v.Tone);
        Assert.False(v.Pass);
        Assert.Equal("1 object of the whole is in no part", v.Text);
        Assert.False(state.Verdict(stale: true).Pass);
        var missing = review.Rows.First(r => r.Filter == RowFilter.Missing);
        Assert.Equal(ReviewStatus.Removed, missing.Status);
        Assert.Equal("Missing", review.Card(missing).Status);
        var extra = review.Rows.Single(r => r.Filter == RowFilter.Extra);
        Assert.Equal(1, extra.Part);
        Assert.Equal(ReviewStatus.Added, extra.Status);
        var changed = review.Rows.Single(r => r.Filter == RowFilter.Changed);
        Assert.Contains("in structure", changed.Description);
        Assert.Contains(review.Card(changed).Changed, c => c.Property == "name");
        state.ToggleFilter(RowFilter.Missing);
        Assert.DoesNotContain(state.Visible, r => r.Filter == RowFilter.Missing);
        Assert.Contains("1 missing", state.Counts);
        Assert.Equal(["structure", "facade"], review.Unchanged.Select(u => u.Path));
    }

    [Fact]
    public void APassingTallysVerdictIsAlwaysAPass()
    {
        var (w, s, f, _, _) = Building();
        var state = new PanelState();
        state.Attach(Review.Tally(Run(w, null, s, f), "model.3dm"));
        var v = state.Verdict(stale: false);
        Assert.Equal("TALLY PASS", v.Badge);
        Assert.True(v.Pass);
        Assert.Empty(state.Review!.Rows);
        Assert.Contains("each of its 5 objects is in exactly one part", state.Review.Sentence);
    }

    [Fact]
    public void ATallyIsDeterministic()
    {
        var (w, s, f, structure, _) = Building();
        s.RemoveObject(s.On(structure)[0]);
        var one = Review.Tally(Run(w, null, s, f), "m");
        var two = Review.Tally(Run(w, null, s, f), "m");
        Assert.Equal(one.Rows.Select(r => (r.Id, r.Name, r.Description)), two.Rows.Select(r => (r.Id, r.Name, r.Description)));
    }
}
