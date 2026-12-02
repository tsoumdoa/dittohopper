using System.Runtime.InteropServices;
using Rhino.DocObjects.Custom;
using Rhino.FileIO;

namespace DittoHopper.TestUserData;

/// <summary>
/// Another plug-in's user data, as Sol's review of PR #16 (round 4) found it: a <see cref="UserDictionary"/> subclass that
/// serialises one more field, <see cref="Stamp"/>, after the dictionary. Copying its entries into Rhino's own dictionary
/// drops the stamp and the type.
/// </summary>
[Guid("5B0C7F43-2E1D-4A8B-9C61-3F7E2D9A1B04")]
public sealed class StampedDictionary : UserDictionary
{
    public int Stamp { get; set; }

    public override string Description => "DittoHopper test: a stamped dictionary";

    protected override bool Write(BinaryArchiveWriter archive)
    {
        if (!base.Write(archive)) return false;
        archive.WriteInt(Stamp);
        return true;
    }

    protected override bool Read(BinaryArchiveReader archive)
    {
        if (!base.Read(archive)) return false;
        Stamp = archive.ReadInt();
        return true;
    }

    protected override void OnDuplicate(UserData source)
    {
        base.OnDuplicate(source);
        if (source is StampedDictionary stamped) Stamp = stamped.Stamp;
    }
}

/// <summary>
/// User data a plug-in keeps in memory only while stamped: it isn't written then (<see cref="ShouldWrite"/> false), and
/// its copy forgets its stamp, so the copy is written. Nothing serialised covers the original, so no comparison can
/// verify it, and a check made on a copy would be fooled (Sol's fifth and sixth reviews of PR #16). A dictionary, since a
/// bare UserData subclass needs a loaded plug-in to own it.
/// </summary>
[Guid("8E3A1D62-7C4B-4F19-B5A0-2D6E9C13F7A8")]
public sealed class UnsavedStamp : UserDictionary
{
    public int Stamp { get; set; }

    public override string Description => "DittoHopper test: an unsaved stamp";

    public override bool ShouldWrite => Stamp == 0;
}
