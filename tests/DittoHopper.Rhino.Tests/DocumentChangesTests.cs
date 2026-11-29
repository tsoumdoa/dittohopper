using Rhino;
using Xunit;

namespace DittoHopper.Rhino.Tests;

/// <summary>DocumentChanges keeps only what the open documents need.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class DocumentChangesTests(RhinoHost host)
{
    /// <summary>
    /// Sol's should-fix (round 6): counts, settings and close markers of a document are forgotten once it is gone, so the
    /// history and the cost of a capture follow the open documents. While its close is in progress (still open), the
    /// marker stays; once gone, a capture still says a snapshot of it is out of date.
    /// </summary>
    [RhinoFact]
    public void ADocumentThatIsGoneIsForgotten() => host.Run(() =>
    {
        var doc = RhinoDoc.CreateHeadless(null);
        uint sn = doc.RuntimeSerialNumber;
        DocumentChanges.Note(doc);
        Assert.True(DocumentChanges.Knows(sn));

        DocumentChanges.NoteClosed(doc); // the close event: the document still exists
        var closing = DocumentChanges.Capture();
        Assert.True(DocumentChanges.IsClosed(sn));
        Assert.True(closing.Outdates(sn, DocumentChanges.Count(doc)));

        doc.Dispose();
        var after = DocumentChanges.Capture();
        Assert.False(DocumentChanges.Knows(sn));
        Assert.False(DocumentChanges.IsClosed(sn));
        Assert.True(after.Outdates(sn, 1));
    });
}
