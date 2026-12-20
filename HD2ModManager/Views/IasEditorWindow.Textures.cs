using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HD2SourceMigration.IasConversion;

namespace HD2ModManager.Views;

internal sealed partial class IasEditorWindow
{
    private Dictionary<ulong,IasPreviewTexture> maps = [];
    private Dictionary<ulong,Material> painted = [];
    private readonly Dictionary<int,PointCollection> coordinates = [];
    private CancellationTokenSource? repaint;
    private bool sortQueued;

    // WPF writes depth even where an image brush is transparent. Draw opaque
    // geometry first, then composite masked pieces from far to near.
    private void QueueDrawOrder()
    {
        if (sortQueued || maps.Count==0) return;
        sortQueued=true;
        Dispatcher.InvokeAsync(() =>
        {
            sortQueued=false;
            if (lifetime.IsCancellationRequested) return;
            var direction=camera.LookDirection;
            var ordered=rows.Where(r=>!hidden.Contains(r.Index)).OrderByDescending(r=>
            {
                if (painted.Count==0 || !maps.TryGetValue(r.Mesh.MaterialId,out var map) || map.Flat)
                    return double.PositiveInfinity;
                var b=r.Geometry.Bounds;
                if (b.IsEmpty) return 0;
                return Vector3D.DotProduct(direction,new Vector3D(b.X+b.SizeX/2,b.Y+b.SizeY/2,b.Z+b.SizeZ/2));
            }).Select(r=>r.Model).ToArray();
            if (!scene.Children.SequenceEqual(ordered))
                scene.Children=new Model3DCollection(ordered);
        },System.Windows.Threading.DispatcherPriority.Render);
    }
    private readonly AmbientLight ambient = new(Color.FromRgb(95,95,95));
    private readonly DirectionalLight keyLight = new(Colors.White,new Vector3D(-1,-2,-3));
    private readonly DirectionalLight fillLight = new(Colors.Gray,new Vector3D(1,2,0));

    private void RestoreTexture(int index)
    {
        var row = rows[index];
        if (painted.TryGetValue(row.Mesh.MaterialId,out var material) &&
            row.Mesh.TextureCoordinates.Length == row.Mesh.Points.Length)
        {
            if (!coordinates.TryGetValue(row.Index,out var points))
            {
                points = IasPreviewMaterials.Coordinates(row.Mesh.TextureCoordinates);
                coordinates.Add(row.Index,points);
            }
            row.Geometry.TextureCoordinates = points;
            row.Model.Material = row.Model.BackMaterial = material;
        }
        else
        {
            row.Geometry.ClearValue(MeshGeometry3D.TextureCoordinatesProperty);
            row.Model.Material = row.Model.BackMaterial = normal;
        }
    }

    private async void RefreshTexturesAsync(bool enabled, AnimeTone? tone, TextBlock label, HairTone hair)
    {
        if (maps.Count==0 || lifetime.IsCancellationRequested) return;
        repaint?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        repaint = request;
        var ct = request.Token;
        try
        {
            Dictionary<ulong,Material> next = [];
            if (enabled)
            {
                await Task.Delay(90,ct);
                next = await Task.Run(() => IasPreviewMaterials.Create(maps,tone,hair,ct),ct);
            }
            ct.ThrowIfCancellationRequested();
            painted = next;
            QueueDrawOrder();
            ambient.Color = enabled ? Colors.White : Color.FromRgb(95,95,95);
            keyLight.Color = enabled ? Colors.Black : Colors.White;
            fillLight.Color = enabled ? Colors.Black : Colors.Gray;
            for (int i=0;i<rows.Count;i++)
                if (rows[i].Model.Material != focus && rows[i].Model.Material != heatMaterial)
                    RestoreTexture(i);
            label.Text = enabled
                ? $"已加载 {next.Count} 组底色 · 固定曝光预览，不含游戏灯光和泛光。"
                : "素模预览 · 不影响保存";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { label.Text = $"底色预览失败。{ex.Message}"; }
        finally { if (repaint == request) repaint = null; }
    }
}
