using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class PmxPinnedEndsTests
{
	private static RetargetInputs Example(double scale, bool reversed, string prefix)
	{
		var bodies = new[]
		{
			new PmxRigidBody(0,0,0,0,0,default,default,default,0),
			new PmxRigidBody(1,1,0,0,0,default,default,default,0),
			new PmxRigidBody(2,1,0,0,0,default,new(0,0,scale*.5),default,0),
			new PmxRigidBody(3,0,0,0,0,default,new(0,0,scale),default,0)
		};
		PmxRigidJoint Joint(int a, int b) => new(0,reversed ? b : a,reversed ? a : b,
			default,default,default,default);
		var joints = new[] { Joint(0,1), Joint(1,2), Joint(2,3) with { SourcePosition = new(0, scale*.0254/.08, 0) } };
		var bones = bodies.Select((body, i) => new SourceBone(i, prefix+i, i==3 ? 0 : i-1,
			Mat4.Identity, Mat4.Identity, null) { PmxMotion = i is 1 or 2 ? joints[i-1].MotionFor(i,body,1) : null }).ToArray();
		var model = new SourceModelDocument(0,"",0,bones,[],[],[]) { PmxPhysics = new(bodies,joints) };
		SourceVertex Vertex(double x, float part) => new(new(x*scale,0,scale),default,0,0,
			new(3,part),new(1,.1f),new(2,.9f-part));
		SourceVertex[] vertices = [Vertex(0,.1f), Vertex(.05,.6f), Vertex(.4,.45f),
			Vertex(.05,.6f) with { U = .9f }, Vertex(.03,0), Vertex(.04,.8f) with { Weight1 = new(0,.1f) }];
		return new("", "", "", model, new(vertices, [new(0,1,2,0),new(3,4,5,1)], []), Hd2Rig.Empty);
	}

	[Theory]
	[InlineData(1.0,false,"left")]
	[InlineData(25.0,true,"无关名字")]
	[InlineData(.04,true,"")]
	public void SpreadsOnlyTheSharedChannelsWithoutChangingSurfaceOrSource(double scale, bool reversed, string prefix)
	{
		var input = Example(scale,reversed,prefix);
		var before = input.Geometry.Vertices;
		var output = PmxPinnedEnds.Apply(input, default, out int changed);
		Assert.InRange(changed,3,4);
		var after = output.Geometry.Vertices;
		Assert.Equal(.1f, before[0].Weight0.Weight);
		Assert.True(after[1].Weight0.Weight - after[0].Weight0.Weight < .1);
		Assert.Equal(after[1].Weight0, after[3].Weight0);
		Assert.Equal(after[1].Weight2, after[3].Weight2);
		Assert.Equal(before[4],after[4]);
		Assert.Equal(before[5],after[5]);
		Assert.Same(input.Model,output.Model);
		Assert.Same(input.Geometry.Triangles,output.Geometry.Triangles);
		for (int i=0; i<before.Count; i++)
		{
			Assert.Equal(before[i] with { Weight0=after[i].Weight0,Weight2=after[i].Weight2 },after[i]);
			Assert.Equal(before[i].Influences().Select(w=>w.BoneIndex), after[i].Influences().Select(w=>w.BoneIndex));
			Assert.Equal(1f, after[i].Influences().Sum(w=>w.Weight),5);
		}
	}

	[Fact]
	public void RequiresUniqueFixedTerminalJointAndDirectSharedSkin()
	{
		var input = Example(1,false,"");
		var physics = input.Model.PmxPhysics!;
		var root = physics.Joints[0];
		var parent = physics.Joints[1];
		var end = physics.Joints[2];
		var moving = end with { TranslationMaximum=new(.01,0,0) };
		foreach (var other in new[]
		{
			physics with { Joints = [root,parent] },
			physics with { Joints = [root,parent,moving] },
			physics with { Joints = [root,parent,end with { SourcePosition = new(0,0,1) }] },
			physics with { Joints = [root,parent,end,end] },
			physics with { UnsupportedJoints = [end with { Type=3 }] },
			physics with { Bodies = physics.Bodies.Select((b,i) => i==3 ? b with { Mode=1 } : b).ToArray() }
		})
		{
			var test = input with { Model = input.Model with { PmxPhysics = other } };
			Assert.Same(test,PmxPinnedEnds.Apply(test,default,out int changed));
			Assert.Equal(0,changed);
		}
		var detached = input with { Geometry = input.Geometry with { Triangles = [new(0,4,5,0)] } };
		Assert.Same(detached, PmxPinnedEnds.Apply(detached,default,out _));
		Assert.Throws<OperationCanceledException>(() => PmxPinnedEnds.Apply(input,new(true),out _));
	}
}
