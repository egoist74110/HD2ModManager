#if WINDOWS
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using HD2ModManager.Views;
using HD2SourceMigration.IasConversion;

namespace HD2ModCore.Tests;

public sealed class IasPhysicsPreviewComparisonTests
{
    [Fact]
    public void FitAndEquipmentKeepBodyTexturesWhenPosingAndOnlyFallbackOnInvalidPieces()
    {
        IasFitMesh body = new([new(0,0,0),new(1,0,0),new(0,1,0)],[0,1,2])
        {
            MaterialId=7, TextureCoordinates=[(0,0),(1,0),(0,1)]
        };
        var model = IasFitModel.Create("body",[body,body with { TextureCoordinates=[] },body with { MaterialId=8 }])
            with { PreviewTextures=new Dictionary<ulong,IasPreviewTexture> { [7]=new(1,1,[3,2,1,255],true) } };
        var paint = IasPreviewMaterials.ForModel(model,default)!;
        var group = new Model3DGroup();
        var surfaces = IasPreviewMaterials.Draw(group,model,new DiffuseMaterial(Brushes.Gray),paint,new(0,1,0),default);
        surfaces.Pose(IasFitModel.Create("pose",[body with { Points=[new(0,0,2),new(1,0,2),new(0,1,2)] },body,body]));
        Assert.Equal(2,surfaces.Pieces[0][0].Positions[0].Z);
        foreach (var scene in new[]{group,IasModelFitDialog.Build(model,true,default,paint,new(0,1,0)),
                     IasModelFitDialog.Build(model,false,default,paint,new(0,1,0))})
        {
            var pieces = scene.Children.OfType<GeometryModel3D>().ToArray();
            Assert.Equal(3,pieces.Length);
            Assert.Same(paint.Materials[7],pieces[0].Material);
            Assert.Same(pieces[0].BackMaterial,pieces[0].Material);
            Assert.Equal(new Point(0,1),((MeshGeometry3D)pieces[0].Geometry).TextureCoordinates[2]);
            Assert.All(pieces.Skip(1),p=>Assert.IsType<SolidColorBrush>(((DiffuseMaterial)p.Material).Brush));
        }
    }

    [Fact]
    public void PhysicsDrawSharesUvsAndKeepsWeightsOnOriginalTopology()
    {
        IasFitMesh mesh = new([new(0,0,0),new(1,0,0),new(1,1,0),new(0,1,0)],[0,1,2,0,2,3])
        {
            TextureCoordinates = [(0,0),(1,0),(1,1),(0,1)],
            PreviewSections = [new(2,[0,1,2]),new(1,[0,2,3])]
        };
        var model = IasFitModel.Create("test",[mesh]);
        var maps = new Dictionary<ulong,IasPreviewTexture>
        {
            [1]=new(1,1,[10,20,30,255],true),
            [2]=new(1,1,[40,50,60,100],false)
        };
        var paint = new IasPreviewMaterials.TextureSet(IasPreviewMaterials.Create(maps,null,null,default),[2]);
        foreach (bool right in new[]{false,true})
        {
            var scene = IasPhysicsPreviewDialog.Draw(model,right,default,null,paint,new(0,1,0));
            Assert.True(scene.IsFrozen);
            var faces = scene.Children.OfType<GeometryModel3D>().ToArray();
            Assert.Equal(2,faces.Length);
            Assert.Same(paint.Materials[1],faces[0].Material);
            Assert.Same(paint.Materials[2],faces[1].BackMaterial);
            var first = (MeshGeometry3D)faces[0].Geometry;
            Assert.Same(first.TextureCoordinates,((MeshGeometry3D)faces[1].Geometry).TextureCoordinates);
            Assert.Equal(new Point(1,0),first.TextureCoordinates[1]);
            Assert.Equal(new[]{0,2,3},first.TriangleIndices.ToArray());
            var heat = IasPhysicsPreviewDialog.Draw(model,right,default,[[0,.5f,1,0]],paint,new(0,1,0));
            var weighted = Assert.Single(heat.Children.OfType<GeometryModel3D>());
            Assert.IsType<LinearGradientBrush>(((DiffuseMaterial)weighted.Material).Brush);
            Assert.Equal(mesh.Indices,((MeshGeometry3D)weighted.Geometry).TriangleIndices.ToArray());
            var plain = IasPhysicsPreviewDialog.Draw(model,right,default,null,null,new(0,1,0));
            Assert.IsType<SolidColorBrush>(((DiffuseMaterial)Assert.Single(plain.Children.OfType<GeometryModel3D>()).Material).Brush);
        }
    }

    [Fact]
    public async Task LocalTexturedPhysicsFrame()
    {
        if (Environment.GetEnvironmentVariable("IAS_PHYSICS_TEXTURE_SAMPLE") is not { } root) return;
        var files = Directory.GetFiles(root).Where(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"\.patch_\d+$"));
        var part = (await IasStandardConverter.ReadOutfitAsync(files,default)).First(p=>p.IsOutfit);
        var game = Environment.GetEnvironmentVariable("HD2_IAS_COMPONENT_FIXTURE")!;
        var scene = await IasStandardConverter.TestPhysicsAsync(part,1,game,default);
        var maps = await IasStandardConverter.ReadPreviewTexturesAsync(part,scene.Model,
            Environment.GetEnvironmentVariable("IAS_TEXTURE_GAME"),default);
        Assert.NotEmpty(maps);
        var paint = new IasPreviewMaterials.TextureSet(IasPreviewMaterials.Create(maps,AnimeTone.Read(part,default),part.Hair,default),
            maps.Where(p=>!p.Value.Flat).Select(p=>p.Key).ToHashSet());
        var pose = scene.Frame(45,default);
        for (int i=0;i<pose.Meshes.Count;i++)
        {
            var mesh = pose.Meshes[i];
            Assert.Same(scene.Model.Meshes[i].PreviewSections,mesh.PreviewSections);
            Assert.Equal(mesh.Points.Length,mesh.TextureCoordinates.Length);
            Assert.Equal(mesh.Indices,mesh.PreviewSections.SelectMany(s=>s.Indices).ToArray());
            Assert.All(mesh.PreviewSections,s=>Assert.True(maps.ContainsKey(s.MaterialId)));
        }
        var direction = new Vector3D(Math.Sin(.32),-Math.Cos(.32),-Math.Sin(.08));
        var left = IasPhysicsPreviewDialog.Draw(scene.Model,false,default,null,paint,direction);
        var right = IasPhysicsPreviewDialog.Draw(pose,true,default,null,paint,direction);
        foreach (var side in new[]{left,right})
            Assert.All(side.Children.OfType<GeometryModel3D>(),surface=>Assert.IsType<ImageBrush>(((DiffuseMaterial)surface.Material).Brush));
        if (Environment.GetEnvironmentVariable("IAS_PHYSICS_TEXTURE_IMAGE") is not { } path) return;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var panel = new StackPanel { Orientation=Orientation.Horizontal, Background=Brushes.DarkSlateGray };
                foreach (var side in new[]{left,right})
                {
                    var view = new Viewport3D { Width=500,Height=700,
                        Camera=new OrthographicCamera(new Point3D(0,0,(pose.Min.Z+pose.Max.Z)/2)-direction*4,
                            direction,new(0,0,1),pose.Height*1.1) };
                    view.Children.Add(new ModelVisual3D { Content=side });
                    panel.Children.Add(view);
                }
                panel.Measure(new Size(1000,700));
                panel.Arrange(new Rect(0,0,1000,700));
                panel.UpdateLayout();
                var image = new RenderTargetBitmap(1000,700,96,96,PixelFormats.Pbgra32);
                image.Render(panel);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var stream = File.Open(path,FileMode.CreateNew);
                png.Save(stream);
            }
            catch (Exception ex) { error=ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(error);
    }

    [Fact]
    public void FailedMotionRecheckReportsRejectionAndClearsCandidateForNextMotion()
    {
        var mesh = IasFitModel.Create("part", [new([new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], [0, 1, 2])]);
        IasPreviewPart part = new(new("", null!, []));
        var clip = new IasPhysicsClip(mesh, [], new([new()], 1d / 30, 1, 1, 0, new(0, 0, 0, 0, 0, 0)));
        IasPhysicsScene Scene(int motion, bool hasCandidate) =>
            new([new(part, mesh, clip, hasCandidate ? clip : null, hasCandidate ? "return {}" : null, null)])
            { Subject = part, Motion = motion };

        var optimized = IasPhysicsPreviewDialog.UpdateComparison(Scene(1, true), null, optimize: true);
        Assert.NotNull(optimized.Comparison);

        var passedRecheck = IasPhysicsPreviewDialog.UpdateComparison(Scene(2, true), optimized.Comparison, optimize: false);
        Assert.Same(optimized.Comparison, passedRecheck.Comparison);

        var failedRecheck = IasPhysicsPreviewDialog.UpdateComparison(Scene(3, false), passedRecheck.Comparison, optimize: false);
        Assert.True(failedRecheck.Attempted);
        Assert.Null(failedRecheck.Comparison);

        var nextMotion = IasPhysicsPreviewDialog.UpdateComparison(Scene(0, false), failedRecheck.Comparison, optimize: false);
        Assert.False(nextMotion.Attempted);
        Assert.Null(nextMotion.Comparison);
    }
}
#endif
