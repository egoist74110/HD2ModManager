using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class PmxAttachmentSeamsTests
{
	private static RetargetInputs Panels(double scale, bool reverse)
	{
		PmxRigidJoint Joint(int a, int b) => new(0, reverse ? b : a, reverse ? a : b, default,
			new(-.2,-.2,0),new(.2,.2,0),default);
		var bodies = Enumerable.Range(0,5).Select(i =>
			new PmxRigidBody(i,(byte)(i == 0 ? 0 : 1),0,0,0,default,default,default,0)).ToArray();
		var joints = new[] { Joint(0,1), Joint(1,2), Joint(0,3), Joint(3,4) };
		var bones = bodies.Select((body,i) =>
		{
			double x = i == 0 ? 0 : i < 3 ? -scale : scale;
			var bind = new Mat4(1,0,0,x,0,1,0,0,0,0,1,i is 2 or 4 ? -scale : 0,0,0,0,1);
			return new SourceBone(i,(reverse ? "任意名称" : "s")+i,i == 3 ? 0 : i-1,bind.Inverse(),bind,null)
				{ PmxMotion = i == 0 ? null : joints[i-1].MotionFor(i,body,scale) };
		}).ToArray();
		var model = new SourceModelDocument(0,"",0,bones,[],[],[])
			{ PmxPhysics = new(bodies,reverse ? joints.Reverse().ToArray() : joints) };
		SourceVertex Point(int root,double x,double y) => new(new(x*scale,y*scale,0),default,0,0,
			new(root,.6f),new(0,.1f),new(root+1,.3f));
		SourceVertex[] vertices = [Point(1,-.05,0),Point(3,.05,0),Point(1,-.05,.1),Point(3,.05,.1),
			Point(1,-.25,0),Point(1,-.8,0),Point(1,-.05,0) with { U = .9f },Point(1,-.19,.25)];
		SourceTriangle[] triangles = [new(0,1,2,0),new(2,1,3,0),new(0,2,4,0),new(2,4,5,0)];
		return new("","","",model,new(vertices,triangles,[]),Hd2Rig.Empty);
	}

	[Theory]
	[InlineData(1,false)]
	[InlineData(.05,true)]
	[InlineData(20,true)]
	public void ExistingSupportBlendTapersAlongTheConnectedSurface(double scale, bool reverse)
	{
		var source = Panels(scale,reverse);
		var result = PmxAttachmentSeams.Apply(source,default,out int count);
		Assert.Equal(6,count);
		var v = result.Geometry.Vertices;
		Assert.Equal(.91,v[0].Weight1.Weight,5);
		Assert.Equal(.55,v[4].Weight1.Weight,5);
		Assert.Equal(v[0].Weight1,v[6].Weight1);
		Assert.Equal(source.Geometry.Vertices[5],v[5]);
		Assert.Equal(source.Geometry.Vertices[7],v[7]);
		Assert.Same(source.Geometry.Triangles,result.Geometry.Triangles);
		Assert.Same(source.Model,result.Model);
		for (int i = 0; i < v.Count; i++)
		{
			var before = source.Geometry.Vertices[i];
			Assert.Equal(before.Position,v[i].Position);
			Assert.Equal(before.Influences().Select(w=>w.BoneIndex),v[i].Influences().Select(w=>w.BoneIndex));
			Assert.Equal(1,v[i].Influences().Sum(w=>w.Weight),5);
			Assert.Equal(2,v[i].Weight0.Weight/v[i].Weight2.Weight,5);
		}
	}

	[Fact]
	public void OnlyIndependentStripsWithTheSameLockedSupportAndARealSeamQualify()
	{
		var source = Panels(1,false);
		var p = source.Model.PmxPhysics!;
		void Unchanged(RetargetInputs input)
		{
			Assert.Same(input,PmxAttachmentSeams.Apply(input,default,out int changed));
			Assert.Equal(0,changed);
		}
		foreach (var variant in new[]
		{
			p with { Joints = [..p.Joints,p.Joints[0] with { A=1,B=3 }] },
			p with { Joints = [p.Joints[0] with { TranslationMinimum=new(-.1,0,0) },..p.Joints.Skip(1)] },
			p with { UnsupportedJoints = [p.Joints[0] with { Type=3 }] },
			p with { Bodies = [..p.Bodies,p.Bodies[0]], Joints = [p.Joints[0] with { A=5 },..p.Joints.Skip(1)] }
		}) Unchanged(source with { Model = source.Model with { PmxPhysics = variant } });
		var g = source.Geometry;
		Unchanged(source with { Geometry = g with { Triangles=[g.Triangles[0]] } });
		Unchanged(source with { Geometry = g with { Vertices=g.Vertices.Select(v=>v with { Weight1=default }).ToArray() } });
		Assert.Throws<OperationCanceledException>(() => PmxAttachmentSeams.Apply(source,new(true),out _));
	}
}
