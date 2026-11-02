using Autodesk.Revit.DB;

namespace DFRevit.Addin;

/// <summary>
/// Element geometry as triangle meshes, one layer per category, in the shape of the app's model
/// exports (scripts/upload-reference.mjs): metres, z up, in the model's internal coordinates unless
/// shared are asked for (the project's Rhino models sit on the internal origin; its shared coordinates
/// are hundreds of kilometres away). `elements` adds, per Revit element, the run of indices it owns,
/// so a triangle picked in three.js can be traced back to its element.
/// </summary>
internal static class GeometryExport
{
    private const double MetresPerFoot = 0.3048;
    private const double TriangulationDetail = 0.5;

    internal sealed class Layer(string name)
    {
        public string Name { get; } = name;
        public int Objects { get; set; }
        public List<double> Positions { get; } = [];
        public List<int> Indices { get; } = [];
        public List<ElementRange> Elements { get; } = [];
    }

    internal sealed record ElementRange(long Id, string UniqueId, int FirstIndex, int IndexCount);

    public static List<Layer> Export(Document doc, IEnumerable<Element> elements, ViewDetailLevel detail, bool shared)
    {
        var toOutput = shared ? SharedTransform(doc) : Transform.Identity;
        var options = new Options { DetailLevel = detail };
        var layers = new Dictionary<string, Layer>();

        foreach (var element in elements)
        {
            var geometry = element.get_Geometry(options);
            if (geometry is null) continue;
            var name = element.Category?.Name ?? "Uncategorized";
            if (!layers.TryGetValue(name, out var layer)) layers[name] = layer = new Layer(name);

            var first = layer.Indices.Count;
            Walk(geometry, layer, toOutput);
            if (layer.Indices.Count == first) continue;
            layer.Objects++;
            layer.Elements.Add(new ElementRange(element.Id.Value, element.UniqueId, first, layer.Indices.Count - first));
        }
        return layers.Values.Where(l => l.Indices.Count > 0).OrderBy(l => l.Name).ToList();
    }

    /// <summary>
    /// From Revit's internal coordinates to its shared ones, for the active site. GetTotalTransform
    /// goes the other way; revit_status reports the base points through this, to check it against Revit's own.
    /// </summary>
    public static Transform SharedTransform(Document doc) => doc.ActiveProjectLocation.GetTotalTransform().Inverse;

    private static void Walk(GeometryElement geometry, Layer layer, Transform toOutput)
    {
        foreach (var obj in geometry)
        {
            switch (obj)
            {
                case GeometryInstance instance:
                    Walk(instance.GetInstanceGeometry(), layer, toOutput);
                    break;
                case Solid solid when solid.Faces.Size > 0:
                    foreach (Face face in solid.Faces) Add(face.Triangulate(TriangulationDetail), layer, toOutput);
                    break;
                case Mesh mesh:
                    Add(mesh, layer, toOutput);
                    break;
            }
        }
    }

    private static void Add(Mesh? mesh, Layer layer, Transform toOutput)
    {
        if (mesh is null || mesh.NumTriangles == 0) return;
        var offset = layer.Positions.Count / 3;
        foreach (XYZ vertex in mesh.Vertices)
        {
            var p = toOutput.OfPoint(vertex);
            // To the millimetre: enough for display, and far shorter as text.
            layer.Positions.Add(Math.Round(p.X * MetresPerFoot, 3));
            layer.Positions.Add(Math.Round(p.Y * MetresPerFoot, 3));
            layer.Positions.Add(Math.Round(p.Z * MetresPerFoot, 3));
        }
        for (var i = 0; i < mesh.NumTriangles; i++)
        {
            var triangle = mesh.get_Triangle(i);
            for (var v = 0; v < 3; v++) layer.Indices.Add(offset + (int)triangle.get_Index(v));
        }
    }
}
