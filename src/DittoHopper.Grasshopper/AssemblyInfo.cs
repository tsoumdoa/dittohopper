using System.Drawing;
using Grasshopper.Kernel;

namespace DittoHopper.Grasshopper;

public sealed class AssemblyInfo : GH_AssemblyInfo
{
    // Stable plug-in GUID; also listed in packaging/manifest.yml. Never change it.
    public override Guid Id => new("e59805d1-fcad-4d4f-b916-57b439bf9d91");
    public override string Name => "DittoHopper";
    public override string Description => "Compare two Rhino models and see what changed, and what did not; write models as files, checked by the diff.";
    public override string AuthorName => "aectooling by tomoS";
    public override string AuthorContact => "https://github.com/tsoumdoa/dittohopper";
    public override GH_LibraryLicense License => GH_LibraryLicense.opensource;
    public override Bitmap Icon => Icons.Logo(24);
    /// <summary>The release version with its pre-release tag (0.3.0-beta.3), as the Yak manifest and package name have it.</summary>
    public override string Version =>
        typeof(AssemblyInfo).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute { InformationalVersion: { Length: > 0 } v }, ..]
            ? v
            : typeof(AssemblyInfo).Assembly.GetName().Version?.ToString(3) ?? "";
}

/// <summary>Gives the DittoHopper tab its icon.</summary>
public sealed class DittoHopperPriority : GH_AssemblyPriority
{
    public override GH_LoadingInstruction PriorityLoad()
    {
        global::Grasshopper.Instances.ComponentServer.AddCategoryIcon(DittoComponent.Tab, Icons.Logo(16));
        global::Grasshopper.Instances.ComponentServer.AddCategorySymbolName(DittoComponent.Tab, 'D');
        // Count document changes from the start, before any definition's first solution captures a document.
        DittoHopper.Rhino.DocumentChanges.Start();
        return GH_LoadingInstruction.Proceed;
    }
}
