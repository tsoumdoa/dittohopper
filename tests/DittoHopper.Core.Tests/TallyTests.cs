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
    /// second a new id. With the merge's provenance (the second part's object is the whole's renewed one) the tally passes;
    /// without it, the GUID points one way and the geometry another, so the pairing is ambiguous and the tally fails.
    /// </summary>
    [Fact]
    public void AnIdTwoPartsShareIsDecidedByProvenanceAndIsAmbiguousWithout()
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
        var without = Run(w, null, a, b);
        Assert.False(without.Pass);
        var ambiguous = Assert.Single(without.Ambiguous);
        Assert.Equal(renewed.Id, ambiguous.Whole);
        Assert.Contains("ambiguous", without.Why[0], StringComparison.Ordinal);
        var t = Tally.Run(w.Build(),
        [
            new TallyInput("a", a.Build()) { Provenance = Identity("a", a) },
            new TallyInput("b", b.Build()) { Provenance = new TallyProvenance("merge input 1") { Objects = new Dictionary<Guid, Guid> { [shared] = renewed.Id }, Layers = new Dictionary<Guid, Guid> { [layer] = layer } } },
        ]);
        Assert.True(t.Pass, string.Join("; ", t.Why));
        Assert.All(t.Diffs.SelectMany(d => d.Result.Matches), m => Assert.Equal(MatchedBy.Provenance, m.By));
        Assert.All(t.Parts, p => Assert.True(p.ByProvenance));
    }

    private static TallyProvenance Identity(string how, SnapshotBuilder part) => new(how)
    {
        Objects = part.Objects.ToDictionary(o => o.Id, o => o.Id),
        Layers = part.Layers.ToDictionary(l => l.Id, l => l.Id),
        Blocks = part.Blocks.ToDictionary(x => x.Id, x => x.Id),
    };

    /// <summary>
    /// Sol's review, item 1: objects moved to another layer that already exists are changed. The whole has o on S and f on
    /// F; the first part has o moved onto F (S still there, now empty), the second has f. v3b's first head let a membership
    /// vote re-map the part's F onto the whole's S (all F's objects came from S), and the tally passed. Without provenance
    /// and with it, o is changed.
    /// </summary>
    [Fact]
    public void AnObjectMovedToAnExistingLayerIsChanged()
    {
        var w = new SnapshotBuilder();
        var s = w.Layer("S");
        var f = w.Layer("F");
        var o = w.Object(s);
        var other = w.Object(f);
        var one = w.Clone();
        one.RemoveObject(other);
        one.Move([o], f);
        var two = w.Clone(0x2000);
        two.RemoveObject(o);
        foreach (var t in new[] { Run(w, null, one, two), Tally.Run(w.Build(), [new TallyInput("one", one.Build()) { Provenance = Identity("split", one) }, new TallyInput("two", two.Build()) { Provenance = Identity("split", two) }]) })
        {
            Assert.False(t.Pass);
            var item = Assert.Single(t.Changed);
            Assert.Equal(o, item.Whole);
            Assert.Equal(PropertyKind.Layer, item.Change!.Change!.Property);
        }
    }

    /// <summary>
    /// Sol's review, item 2: a duplicate moved into a missing object's place doesn't stand in for it. The whole has a and b
    /// (same shape, two places); one part has b moved onto a's place, the other has b where it was; a is in no part. The hash
    /// pairs a with the moved b, whose GUID is b's: ambiguous, so the tally fails. With provenance, a is missing and b doubled.
    /// </summary>
    [Fact]
    public void AMovedDuplicateDoesNotStandInForAMissingObject()
    {
        var w = new SnapshotBuilder();
        var layer = w.Layer("Walls");
        var a = w.Object(layer, hash: 111, at: new Vec3(0, 0, 0));
        var b = w.Object(layer, hash: 222, at: new Vec3(5000, 0, 0));
        var one = new SnapshotBuilder { Info = w.Info with { Source = "one" } };
        one.Layers.Add(w.Layers[0]);
        one.Objects.Add(w.Objects.Single(o => o.Id == b) with { Geometry = w.Objects.Single(o => o.Id == a).Geometry });
        var two = new SnapshotBuilder { Info = w.Info with { Source = "two" } };
        two.Layers.Add(w.Layers[0]);
        two.Objects.Add(w.Objects.Single(o => o.Id == b));
        var t = Run(w, null, one, two);
        Assert.False(t.Pass);
        Assert.Contains(t.Ambiguous, i => i.Whole == a && i.PartObject == b);
        Assert.Equal(1, t.Accounted); // b, exactly in part two; a is not accounted for
        var proven = Tally.Run(w.Build(), [new TallyInput("one", one.Build()) { Provenance = Identity("split", one) }, new TallyInput("two", two.Build()) { Provenance = Identity("split", two) }]);
        Assert.False(proven.Pass);
        Assert.Equal(a, Assert.Single(proven.Missing).Whole);
        Assert.Equal(b, Assert.Single(proven.Doubled).Whole);
    }

    /// <summary>
    /// Sol's review, item 3: an edit inside a placed block's own definition changes the instance. A diff reports it as a
    /// table event only (never a failure); the tally counts every instance whose definitions (its own or nested) changed.
    /// </summary>
    [Fact]
    public void AnEditInsideAPlacedBlocksOwnDefinitionIsAChange()
    {
        var w = new SnapshotBuilder();
        var layer = w.Layer("Blocks");
        var inner = w.Block("Inner", content: 7);
        var door = w.Block("Door", 1, inner);
        var direct = w.Instance(layer, door);
        var part = w.Clone();
        part.EditBlock(door, x => x with { ContentHash = 2 });
        var t = Run(w, null, part);
        Assert.False(t.Pass);
        var item = Assert.Single(t.Changed);
        Assert.Equal(direct, item.Whole);
        Assert.Equal(PropertyKind.BlockContent, item.Change!.Change!.Property);
        Assert.Equal("Door", item.Change.Change.Key);
        // A nested edit counts too, on the same instance, once per definition.
        var nested = w.Clone();
        nested.EditBlock(inner, x => x with { ContentHash = 8 });
        var n = Run(w, null, nested);
        Assert.False(n.Pass);
        Assert.Contains(n.Changed, i => i.Whole == direct && i.Change!.Change!.Key == "Inner");
        var review = Review.Tally(t, "m");
        Assert.Contains("Block definition Door changed", review.Rows.Single(r => r.Filter == RowFilter.Changed).Description);
    }

    /// <summary>A geometry service that answers only the definition question, as told.</summary>
    private sealed class Verifier(bool? answer) : IGeometryService, IDefinitionVerifier
    {
        public int Asked;
        public bool? SameDefinition(Guid a, Guid b, Func<Guid, Guid?> layer, Func<Guid, Guid?> block) { Asked++; return answer; }
        public ShapeDeviation? Deviation(Guid a, Guid b, Xform? moveA, double tolerance) => null;
        public PointCorrespondence? CorrespondingPoints(Guid a, Guid b) => null;
        public string? DataOnlyReason(Guid a, Guid b) => null;
        public StructureArrays? Structure(Guid a, Guid b) => null;
    }

    /// <summary>
    /// Sol's review round 2, item 3: when the whole and a part hash on different grids, member hashes can't be compared,
    /// and a member edit passed. The tally passes only on positive verification: each definition a paired instance uses is
    /// compared on a common grid by the part's verifier; without one, or when it can't tell, the instance is ambiguous
    /// ("can't verify block X"); when it differs, the instance is changed; only when it is the same does the tally pass.
    /// </summary>
    [Fact]
    public void ABlockOnAnotherGridPassesOnlyWhenVerified()
    {
        var w = new SnapshotBuilder();
        var layer = w.Layer("Blocks");
        var inner = w.Block("Inner", content: 7);
        var door = w.Block("Door", 1, inner);
        var placed = w.Instance(layer, door);
        var part = w.Clone();
        part.Info = part.Info with { AbsoluteTolerance = 0.001, HashGrid = 0.001 };
        part.EditBlock(inner, x => x with { ContentHash = 8 }); // the member edit the grids hide

        TallyResult With(bool? answer, out Verifier v)
        {
            var verifier = v = new Verifier(answer);
            return Tally.Run(w.Build(), [new TallyInput("B", part.Build())], geometry: _ => verifier);
        }
        var none = Run(w, null, part);
        Assert.False(none.Pass);
        var item = Assert.Single(none.Ambiguous);
        Assert.Equal(placed, item.Whole);
        Assert.Contains("can't verify block", item.Detail, StringComparison.Ordinal);

        var unknown = With(null, out _);
        Assert.False(unknown.Pass);
        Assert.Contains("can't verify block", Assert.Single(unknown.Ambiguous).Detail, StringComparison.Ordinal);

        var differs = With(false, out _);
        Assert.False(differs.Pass);
        Assert.Contains(differs.Changed, i => i.Whole == placed && i.Change!.Change!.Property == PropertyKind.BlockContent);
        Assert.Empty(differs.Ambiguous);

        var same = With(true, out var asked);
        Assert.True(same.Pass, string.Join("; ", same.Why));
        Assert.Equal(2, asked.Asked); // Door and Inner, each once
    }

    /// <summary>A GUID pairing whose geometry is exactly another object's is ambiguous, not a change.</summary>
    [Fact]
    public void AGuidPairingWhoseGeometryIsAnotherObjectsIsAmbiguous()
    {
        var w = new SnapshotBuilder();
        var layer = w.Layer("Walls");
        var a = w.Object(layer, hash: 111);
        var b = w.Object(layer, hash: 222);
        var part = w.Clone();
        part.RemoveObject(b);
        part.Edit(a, o => o with { Geometry = o.Geometry with { Hash = 222 } }); // a, but with b's exact geometry
        var t = Run(w, null, part);
        Assert.False(t.Pass);
        // The geometry pairs b with the part's a, whose GUID is a's: ambiguous; a is then in no part.
        Assert.Contains(t.Ambiguous, i => i.Whole == b && i.PartObject == a && i.Detail!.Contains("GUID", StringComparison.Ordinal));
        Assert.Equal(a, Assert.Single(t.Missing).Whole);
    }

    /// <summary>
    /// Sol's review round 2, item 2: two parts from one template, merged and read back from disk. The merge gave the later
    /// part's object a new id; on disk that part still has the template's id, which in the whole is the first part's
    /// object. Names unique in both models paired them before, as a stable key would, and the tally passed: the GUID says
    /// otherwise, so the pairing is ambiguous and the tally fails.
    /// </summary>
    [Fact]
    public void ANameMatchWhoseGuidIsAnotherObjectsIsAmbiguous()
    {
        var w = new SnapshotBuilder();
        var layer = w.Layer("Walls");
        var column = w.Object(layer, o => o with { Name = "column" }, hash: 111);
        var beam = w.Object(layer, o => o with { Name = "beam" }, hash: 222); // the merge's new id for the later part's object
        var first = w.Clone();
        first.RemoveObject(beam);
        var second = w.Clone();
        second.RemoveObject(column);
        second.Edit(beam, o => o with { Id = column }); // on disk: the template's id
        var t = Run(w, null, first, second);
        Assert.False(t.Pass);
        var item = Assert.Single(t.Ambiguous);
        Assert.Equal(beam, item.Whole);
        Assert.Equal(column, item.PartObject);
        Assert.Contains("paired by name", item.Detail, StringComparison.Ordinal);
        // A name pairing is recorded as one, never as a stable key.
        Assert.Equal(MatchedBy.Name, t.Diffs[1].MatchOfA(beam)!.By);
    }

    /// <summary>The same pairing by an explicit stable key (<c>diff:uid</c>) is the user's identity: it decides, and the tally passes.</summary>
    [Fact]
    public void AStableKeyDecidesOverATemplateGuid()
    {
        var w = new SnapshotBuilder();
        var layer = w.Layer("Walls");
        var column = w.Object(layer, o => o with { Name = "column", UserText = new Dictionary<string, string> { ["diff:uid"] = "c" } }, hash: 111);
        var beam = w.Object(layer, o => o with { Name = "beam", UserText = new Dictionary<string, string> { ["diff:uid"] = "b" } }, hash: 222);
        var first = w.Clone();
        first.RemoveObject(beam);
        var second = w.Clone();
        second.RemoveObject(column);
        second.Edit(beam, o => o with { Id = column });
        var t = Run(w, null, first, second);
        Assert.True(t.Pass, string.Join("; ", t.Why));
        Assert.Equal(MatchedBy.StableKey, t.Diffs[1].MatchOfA(beam)!.By);
    }

    /// <summary>The audit: a hash pairing whose names are each another object's is ambiguous too.</summary>
    [Fact]
    public void AGeometryPairingWhoseNameIsAnotherObjectsIsAmbiguous()
    {
        var w = new SnapshotBuilder();
        var layer = w.Layer("Walls");
        var left = w.Object(layer, o => o with { Name = "left" }, hash: 111);
        var right = w.Object(layer, o => o with { Name = "right" }, hash: 222);
        var part = w.Clone();
        // In the part, left has new ids and the names swapped, so names pair them one way and the geometry the other;
        // the names claim first, and both name pairings are ambiguous by their geometry.
        part.Edit(left, o => o with { Id = Guid.NewGuid(), Name = "right" });
        part.Edit(right, o => o with { Id = Guid.NewGuid(), Name = "left" });
        var t = Run(w, null, part);
        Assert.False(t.Pass);
        Assert.Equal(2, t.Ambiguous.Count);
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
