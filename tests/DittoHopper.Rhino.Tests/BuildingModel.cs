using System.Drawing;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;

namespace DittoHopper.Rhino.Tests;

/// <summary>The noise report's generated building model, shared by the v3b split, merge and tally tests.</summary>
internal static class BuildingModel
{
    public const double Storey = 4000;

    /// <summary>Ten storeys by default: columns grouped with base plates, slabs, walls, facade panels and mullions, windows
    /// and workstations as (nested) blocks, annotation; plus site terrain and a grid. About 3,000 objects. With <paramref name="zone"/>, every object has that user-text key: its level (L00…) or "site".</summary>
    public static void Build(File3dm f, int levels = 10, string? zone = null)
    {
        Model.Setup(f);
        var random = new Random(20261128);
        int site = Model.Layer(f, "Site", Color.OliveDrab), grid = Model.Layer(f, "Grid", Color.Gray), blocks = Model.Layer(f, "Blocks");
        var member = new ObjectAttributes { LayerIndex = blocks };

        int mullion = Model.Block(f, "Mullion", [new LineCurve(Point3d.Origin, new Point3d(0, 0, 1500))], [member]);
        int window = Model.Block(f, "Window",
            [new PolylineCurve([new Point3d(0, 0, 0), new Point3d(1200, 0, 0), new Point3d(1200, 0, 1500), new Point3d(0, 0, 1500), new Point3d(0, 0, 0)]),
             new PlaneSurface(new Plane(Point3d.Origin, Vector3d.XAxis, Vector3d.ZAxis), new Interval(0, 1200), new Interval(0, 1500)),
             new InstanceReferenceGeometry(IdefId(f, mullion), Transform.Translation(400, 0, 0)),
             new InstanceReferenceGeometry(IdefId(f, mullion), Transform.Translation(800, 0, 0))],
            [member, member, member, member]);
        int desk = Model.Block(f, "Desk", [Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(1600, 800, 740)))], [member]);
        int chair = Model.Block(f, "Chair", [Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(500, 500, 450)))], [member]);
        int workstation = Model.Block(f, "Workstation",
            [new InstanceReferenceGeometry(IdefId(f, desk), Transform.Identity), new InstanceReferenceGeometry(IdefId(f, chair), Transform.Translation(550, 900, 0))],
            [member, member]);

        var terrain = Mesh.CreateFromPlane(new Plane(new Point3d(-20000, -20000, -500), Vector3d.ZAxis), new Interval(0, 100000), new Interval(0, 80000), 50, 50);
        for (int i = 0; i < terrain.Vertices.Count; i++)
        {
            var p = terrain.Vertices.Point3dAt(i);
            terrain.Vertices.SetVertex(i, p.X, p.Y, p.Z + 300 * Math.Sin(p.X / 9000) * Math.Cos(p.Y / 7000));
        }
        Model.Add(f, terrain, site, "terrain");
        for (int i = 0; i < 8; i++) Model.Add(f, new LineCurve(new Point3d(i * 7500, -2000, 0), new Point3d(i * 7500, 32000, 0)), grid, $"grid-x{i}");
        for (int j = 0; j < 6; j++) Model.Add(f, new LineCurve(new Point3d(-2000, j * 6000, 0), new Point3d(54500, j * 6000, 0)), grid, $"grid-y{j}");

        for (int level = 0; level < levels; level++)
        {
            double z = level * Storey;
            string l = $"L{level:00}";
            int root = Model.Layer(f, l);
            int structure = Model.Layer(f, "Structure", parent: root);
            int columns = Model.Layer(f, "Columns", parent: structure), slabs = Model.Layer(f, "Slabs", parent: structure);
            int walls = Model.Layer(f, "Walls", Color.Firebrick, root);
            int facade = Model.Layer(f, "Facade", parent: root);
            int panels = Model.Layer(f, "Panels", Color.SteelBlue, facade), mullions = Model.Layer(f, "Mullions", parent: facade);
            int windows = Model.Layer(f, "Windows", parent: facade);
            int furniture = Model.Layer(f, "Furniture", parent: root), notes = Model.Layer(f, "Annotation", parent: root);

            int n = 0;
            for (int i = 0; i < 8; i++)
                for (int j = 0; j < 6; j++, n++)
                {
                    double x = i * 7500, y = j * 6000;
                    int group = f.AllGroups.AddGroup();
                    var column = Model.Attr(columns, $"column-{level}-{n}");
                    column.SetUserString("mark", $"C-{level}-{n}");
                    column.SetUserString("fire", "R60");
                    column.AddToGroup(group);
                    f.Objects.AddExtrusion(Extrusion.Create(Rectangle(x - 200, y - 200, z, 400, 400), Storey - 250, true), column);
                    var plate = Model.Attr(columns, $"plate-{level}-{n}");
                    plate.AddToGroup(group);
                    f.Objects.AddBrep(Brep.CreateFromBox(new BoundingBox(new Point3d(x - 400, y - 400, z), new Point3d(x + 400, y + 400, z + 20))), plate);
                }
            for (int s = 0; s < 4; s++)
                Model.Add(f, Brep.CreateFromBox(new BoundingBox(new Point3d(s * 13125, 0, z - 250), new Point3d(s * 13125 + 13125, 30000, z))), slabs, $"slab-{level}-{s}");
            for (int w = 0; w < 20; w++)
            {
                double x = random.Next(0, 50000), y = random.Next(0, 28000);
                Model.Add(f, Brep.CreateFromBox(new BoundingBox(new Point3d(x, y, z), new Point3d(x + 3000 + random.Next(0, 4000), y + 200, z + 3500))), walls, $"wall-{level}-{w}");
            }
            for (int p = 0; p < 60; p++)
            {
                double x = p * 875;
                var panel = Model.Attr(panels, $"panel-{level}-{p}");
                panel.SetUserString("panel_type", p % 3 == 0 ? "P-B" : "P-A");
                f.Objects.AddBrep(Brep.CreateFromCornerPoints(new Point3d(x, -300, z), new Point3d(x + 875, -300, z),
                    new Point3d(x + 875, -300, z + Storey), new Point3d(x, -300, z + Storey), Model.Tolerance), panel);
                Model.Add(f, new LineCurve(new Point3d(x, -350, z), new Point3d(x, -350, z + Storey)), mullions, $"mullion-{level}-{p}");
            }
            for (int w = 0; w < 30; w++)
                f.Objects.AddInstanceObject(window, Transform.Translation(w * 1750 + 200, -300, z + 900), Model.Attr(windows, $"window-{level}-{w}"));
            for (int d = 0; d < 20; d++)
                f.Objects.AddInstanceObject(workstation,
                    Transform.Translation(2000 + (d % 5) * 4000, 3000 + (d / 5) * 3000, z) * Transform.Rotation(d % 2 * Math.PI / 2, Point3d.Origin),
                    Model.Attr(furniture, $"workstation-{level}-{d}"));
            f.Objects.AddText($"Level {level:00}", new Plane(new Point3d(-1500, -1500, z), Vector3d.ZAxis), 350, "Arial", false, false, Model.Attr(notes, $"title-{level}"));
            for (int r = 0; r < 5; r++)
                Model.Add(f, new TextDot($"Room {level}{r:00}", new Point3d(5000 + r * 9000, 15000, z + 100)), notes, $"room-{level}-{r}");
            Model.Add(f, Hatch.Create(new ArcCurve(new Circle(new Point3d(52000, 28000, z), 900)), 0, 0, 1, Model.Tolerance)[0], notes, $"core-{level}");
        }
        if (zone is not null)
            foreach (var o in Model.All(f))
                o.Attributes.SetUserString(zone, f.AllLayers.FindIndex(o.Attributes.LayerIndex).FullPath.Split("::")[0] is var top && top.StartsWith('L') ? top : "site");
        Survey(f);
    }

    /// <summary>
    /// Places the model in survey coordinates (an odd offset and a 17.3° project north), so coordinates are
    /// arbitrary decimals, as in real projects, rather than round numbers far from any hash-grid boundary.
    /// </summary>
    private static void Survey(File3dm f)
    {
        var world = Transform.Translation(31234.567, 52345.678, 12.345) * Transform.Rotation(17.3 * Math.PI / 180, Point3d.Origin);
        var all = Model.All(f).Select(o => (Geometry: o.Geometry.Duplicate(), Attributes: o.Attributes.Duplicate(), o.Id)).ToList();
        f.Objects.Delete(all.Select(o => o.Id).ToList());
        foreach (var (geometry, attributes, id) in all)
        {
            geometry.Transform(world);
            attributes.ObjectId = id;
            Model.Add(f, geometry, attributes);
        }
    }

    private static Guid IdefId(File3dm f, int index)
    {
        foreach (var d in f.AllInstanceDefinitions) if (d.Index == index) return d.Id;
        throw new InvalidOperationException($"No block {index}.");
    }

    private static PolylineCurve Rectangle(double x, double y, double z, double w, double h) =>
        new([new Point3d(x, y, z), new Point3d(x + w, y, z), new Point3d(x + w, y + h, z), new Point3d(x, y + h, z), new Point3d(x, y, z)]);
}
