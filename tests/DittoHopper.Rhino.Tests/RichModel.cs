using System.Drawing;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;

namespace DittoHopper.Rhino.Tests;

/// <summary>
/// A generated model with something in every table a Model carries: nested layers, a material, a linetype, a group, a
/// hatch pattern, nested block definitions and their instances, every sample geometry type, a linear
/// dimension, object and document user text, a named construction plane, notes and an earth anchor.
/// Written into a temp folder at run time; never committed.
/// </summary>
internal static class RichModel
{
    /// <param name="subd">Include the SubD sample. A SubD can't be confirmed unchanged after a write, so a file holding one is always rewritten.</param>
    public static void Build(File3dm f, bool subd = true)
    {
        Model.Setup(f);
        f.Settings.ModelRelativeTolerance = 0.02;
        f.Settings.ModelUrl = "https://example.invalid/model";
        f.Settings.ModelBasepoint = new Point3d(10, 20, 0);
        var steel = new Material { Name = "Steel", DiffuseColor = Color.SteelBlue, Shine = 0.4 };
        f.AllMaterials.Add(steel);
        var dash = new Linetype { Name = "Dash" };
        dash.AppendSegment(5, true);
        dash.AppendSegment(2, false);
        f.AllLinetypes.Add(dash);
        int group = f.AllGroups.AddGroup();
        f.AllGroups.FindIndex(group).Name = "Pair";

        int structure = Model.Layer(f, "Structure", Color.Gray);
        int columns = Model.Layer(f, "Columns", Color.Red, structure);
        int facade = Model.Layer(f, "Facade", Color.Blue);
        var walls = f.AllLayers.FindIndex(facade);
        walls.RenderMaterialIndex = 0;
        walls.LinetypeIndex = 0;
        int samples = Model.Layer(f, "Samples");

        foreach (var (name, make) in Samples.All)
            if (subd || name != "subd") Model.Add(f, make(), samples, name);
        var col = Model.Attr(columns, "column", "C-01");
        col.SetUserString("Mark", "C-01");
        col.AddToGroup(group);
        col.ColorSource = ObjectColorSource.ColorFromObject;
        col.ObjectColor = Color.Orange;
        Model.Add(f, Brep.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(400, 400, 3000))), col);
        var beam = Model.Attr(columns, "beam");
        beam.AddToGroup(group);
        beam.MaterialSource = ObjectMaterialSource.MaterialFromObject;
        beam.MaterialIndex = 0;
        Model.Add(f, new LineCurve(new Point3d(0, 0, 3000), new Point3d(6000, 0, 3000)), beam);
        var dim = LinearDimension.Create(AnnotationType.Aligned, new DimensionStyle(), Plane.WorldXY, Vector3d.XAxis,
            new Point3d(0, 0, 0), new Point3d(6000, 0, 0), new Point3d(3000, -800, 0), 0);
        if (dim is not null) Model.Add(f, dim, Model.Attr(facade, "dimension"));

        // A nested block: Panel inside Bay; instances of both.
        int panel = Model.Block(f, "Panel", [new PolylineCurve([new Point3d(0, 0, 0), new Point3d(1000, 0, 0), new Point3d(1000, 0, 2000), new Point3d(0, 0, 2000), new Point3d(0, 0, 0)])],
            [new ObjectAttributes { LayerIndex = facade }]);
        var panelId = f.AllInstanceDefinitions.FindName("Panel")!.Id;
        Model.Block(f, "Bay", [new InstanceReferenceGeometry(panelId, Transform.Identity), new InstanceReferenceGeometry(panelId, Transform.Translation(1000, 0, 0))],
            [new ObjectAttributes { LayerIndex = facade }, new ObjectAttributes { LayerIndex = facade }]);
        var bayId = f.AllInstanceDefinitions.FindName("Bay")!.Id;
        Model.Add(f, new InstanceReferenceGeometry(bayId, Transform.Translation(0, 5000, 0)), Model.Attr(facade, "bay-1"));
        Model.Add(f, new InstanceReferenceGeometry(panelId, Transform.Translation(0, 9000, 0)), Model.Attr(facade, "panel-1"));
        _ = panel;

        f.Strings.SetString("Project", "Tower");
        f.Strings.SetString("Revision", "C");
        f.Notes = new File3dmNotes { Notes = "Issued for review" };
        f.AllNamedConstructionPlanes.Add(new ConstructionPlane { Name = "Level 3", Plane = new Plane(new Point3d(0, 0, 9000), Vector3d.ZAxis) });
        f.EarthAnchorPoint = new EarthAnchorPoint { EarthBasepointLatitude = 51.5, EarthBasepointLongitude = -0.12, Name = "Site" };
    }

    public static Guid Id(File3dm f, string truth) => Model.Find(f, truth).Id;
}
