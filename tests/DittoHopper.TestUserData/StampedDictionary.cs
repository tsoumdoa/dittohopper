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

