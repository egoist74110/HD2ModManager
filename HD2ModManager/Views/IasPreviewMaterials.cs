using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using HD2SourceMigration.IasConversion;

namespace HD2ModManager.Views;

internal static class IasPreviewMaterials
{
    internal static PointCollection Coordinates((float U,float V)[] uv)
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
                map.Render(color),map.Width*4);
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
