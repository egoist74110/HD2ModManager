using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using HD2SourceMigration.IasConversion;

namespace HD2ModManager.Views;

internal static class IasPreviewMaterials
{
    internal sealed record TextureSet(Dictionary<ulong,Material> Materials, HashSet<ulong> Masked);
    private static readonly ConditionalWeakTable<int[],Int32Collection> Triangles = new();
    private static readonly ConditionalWeakTable<(float U,float V)[],PointCollection> Uvs = new();
    private static readonly ConditionalWeakTable<IasFitModel,TextureSet> Cached = new();

    internal static TextureSet Prepare(IReadOnlyDictionary<ulong,IasPreviewTexture> maps,
        AnimeTone? tone, HairTone? hair, CancellationToken ct) =>
        FromMaterials(maps,Create(maps,tone,hair,ct));

    internal static TextureSet FromMaterials(IReadOnlyDictionary<ulong,IasPreviewTexture> maps,
        Dictionary<ulong,Material> materials) =>
        new(materials,maps.Where(p=>!p.Value.Flat).Select(p=>p.Key).ToHashSet());

    internal static TextureSet? ForModel(IasFitModel model, CancellationToken ct) =>
        model.PreviewTextures.Count == 0 ? null : Cached.GetValue(model,m=>Prepare(m.PreviewTextures,null,null,ct));

    internal static void Bind(GeometryModel3D surface, IasFitMesh mesh, ulong id,
        IReadOnlyDictionary<ulong,Material>? materials, Material fallback)
    {
        var geometry = (MeshGeometry3D)surface.Geometry;
        if (mesh.TextureCoordinates.Length == mesh.Points.Length && materials != null &&
            materials.TryGetValue(id,out var paint))
        {
            geometry.TextureCoordinates = Uvs.GetValue(mesh.TextureCoordinates,Coordinates);
            surface.Material = surface.BackMaterial = paint;
        }
        else
        {
            geometry.ClearValue(MeshGeometry3D.TextureCoordinatesProperty);
            surface.Material = surface.BackMaterial = fallback;
        }
    }

    // One position buffer per source mesh, even when several materials split the draw.
    internal sealed class Surfaces
    {
        internal readonly List<List<MeshGeometry3D>> Pieces = [];
        internal readonly List<GeometryModel3D> Masked = [];

        internal void Pose(IasFitModel model)
        {
            for (int i=0;i<Pieces.Count;i++)
            {
                var points = Positions(model.Meshes[i]);
                foreach (var geometry in Pieces[i]) geometry.Positions = points;
            }
        }

        internal void Sort(Model3DGroup group,Vector3D direction)
        {
            if (Masked.Count < 2) return;
            double Depth(GeometryModel3D surface)
            {
                var geometry = (MeshGeometry3D)surface.Geometry;
                var positions = geometry.Positions;
                var indices = geometry.TriangleIndices;
                double depth = 0;
                foreach (int vertex in indices)
                    depth += Vector3D.DotProduct(direction,(Vector3D)positions[vertex]);
                return depth / indices.Count;
            }
            int first = group.Children.Count - Masked.Count;
            var ordered = Masked.OrderByDescending(Depth).ToArray();
            if (!group.Children.Skip(first).SequenceEqual(ordered))
                group.Children = new Model3DCollection(group.Children.Take(first).Concat(ordered));
        }
    }

    private static Point3DCollection Positions(IasFitMesh mesh)
    {
        var p = new Point3DCollection(mesh.Points.Length);
        foreach (var v in mesh.Points) p.Add(new(v.X,v.Y,v.Z));
        p.Freeze();
        return p;
    }

    internal static Surfaces Draw(Model3DGroup group, IasFitModel model, Material fallback,
        TextureSet? textures, Vector3D direction, CancellationToken ct, Func<int,PointCollection>? heat = null)
    {
        // Updating a live WPF collection per piece resends the whole group each time.
        var children = new Model3DCollection(group.Children);
        var result = new Surfaces();
        for (int i=0;i<model.Meshes.Count;i++)
        {
            ct.ThrowIfCancellationRequested();
            var mesh = model.Meshes[i];
            var positions = Positions(mesh);
            var pieces = new List<MeshGeometry3D>();
            result.Pieces.Add(pieces);
            if (heat == null && textures != null && mesh.PreviewSections.Length > 0 &&
                mesh.TextureCoordinates.Length == mesh.Points.Length)
            {
                foreach (var section in mesh.PreviewSections) Add(section.Indices,section.MaterialId);
            }
            else Add(mesh.Indices,mesh.MaterialId);

            void Add(int[] indices,ulong id)
            {
                var geometry = new MeshGeometry3D
                {
                    Positions = positions,
                    TriangleIndices = Triangles.GetValue(indices,static values =>
                    {
                        var faces = new Int32Collection(values);
                        faces.Freeze();
                        return faces;
                    })
                };
                pieces.Add(geometry);
                var surface = new GeometryModel3D(geometry,fallback) { BackMaterial=fallback };
                if (heat != null) geometry.TextureCoordinates = heat(i);
                else Bind(surface,mesh,id,textures?.Materials,fallback);
                if (heat == null && surface.Material != fallback && textures!.Masked.Contains(id))
                    result.Masked.Add(surface);
                else children.Add(surface);
            }
        }
        foreach (var surface in result.Masked) children.Add(surface);
        group.Children = children;
        result.Sort(group,direction);
        return result;
    }

    private static PointCollection Coordinates((float U,float V)[] uv)
    {
        var points = new PointCollection(uv.Select(p => new Point(p.U,p.V)));
        points.Freeze();
        return points;
    }

    internal static Dictionary<ulong,Material> Create(IReadOnlyDictionary<ulong,IasPreviewTexture> maps,
        AnimeTone? tone, HairTone? hair, CancellationToken ct)
    {
        var result = new Dictionary<ulong,Material>();
        foreach (var (id,map) in maps)
        {
            ct.ThrowIfCancellationRequested();
            var color = tone == null ? null : hair?.ForTexture(map.ColorId,tone) ?? tone;
            var bitmap = BitmapSource.Create(map.Width,map.Height,96,96,PixelFormats.Bgra32,null,
                map.Render(color,hair?.Colors.GetValueOrDefault(map.ColorId)),map.Width*4);
            bitmap.Freeze();
            var brush = new ImageBrush(bitmap)
            {
                ViewportUnits=BrushMappingMode.Absolute, Viewport=new Rect(0,0,1,1),
                TileMode=TileMode.Tile, Stretch=Stretch.Fill
            };
            var material = new DiffuseMaterial(brush);
            material.Freeze();
            result.Add(id,material);
        }
        return result;
    }
}
