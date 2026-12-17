namespace HD2SourceModel.Tests;

public sealed class StaticHandBinderTests
{
	[Theory]
	[InlineData(false, 0)]
	[InlineData(true, 0)]
	[InlineData(true, .30)]
	public void DistalCutsFindTheThumbBeyondAWideCuff(bool denseSleeve, double displacement)
	{
		Vec3[] tips = [new(.41, -.73, 0), new(.82, -.56, 0), new(.96, -.38, 0), new(.99, -.116, 0), new(.80, .14, 0)];
		Vec3[] roots = [new(.38, -.25, 0), new(.55, -.39, 0), new(.56, -.30, 0), new(.58, -.18, 0), new(.53, -.04, 0)];
		var grid = new Dictionary<(int X, int Y), int>();
		var points = new List<Vec3>();
		var triangles = new List<SourceTriangle>();
		const double step = .014;
		for (var x = 0; x <= 73; x++)
		{
			for (var y = -58; y <= 24; y++)
			{
				var p = new Vec3(step * x, step * y, 0);
				var palm = p.X is > .20 and < .62 && p.Y is > -.39 and < .025;
				var cuff = p.X is > .01 and < .26 && p.Y is > -.48 and < .20;
				if (!palm && !cuff && !tips.Select((tip, i) => Gap(p, roots[i], tip)).Any(distance => distance < .048))
					continue;
				grid.Add((x, y), points.Count);
				points.Add(p);
			}
		}
		foreach (var ((x, y), a) in grid)
		{
			var right = grid.TryGetValue((x + 1, y), out var b);
			var above = grid.TryGetValue((x, y + 1), out var c);
			var diagonal = grid.TryGetValue((x + 1, y + 1), out var d);
			if (right && above) triangles.Add(new(a, b, c, 0));
			if (right && above && diagonal) triangles.Add(new(b, d, c, 0));
		}

		var handCount = points.Count;
		if (denseSleeve)
		{
			// A disconnected cuff has more vertices than the hand, but ends before the knuckles.
			for (var x = 0; x <= 70; x++)
				for (var y = 0; y <= 70; y++)
				{
					var i = points.Count;
					points.Add(new(.02 + x * .002, y * .003, .1));
					if (x == 0 || y == 0) continue;
					triangles.Add(new(i - 72, i - 71, i, 0));
					triangles.Add(new(i - 72, i, i - 1, 0));
				}
		}
		var nail = points.Count;
		foreach (var tip in tips.Skip(1))
		{
			var start = points.Count;
			points.Add(tip + new Vec3(0, 0, .015));
			var extension = denseSleeve ? (tip - roots[Array.IndexOf(tips, tip)]).Normalized() * .14 : new Vec3(.01, 0, 0);
			points.Add(tip + extension + new Vec3(0, 0, .015));
			points.Add(tip + new Vec3(0, .01, .015));
			triangles.Add(new(start, start + 1, start + 2, 0));
		}
		var skin = points.Select(p => new SourceVertex(p, new(0, 0, 1), 0, 0, new(0, 1), default, default)).ToArray();
		var hands = StaticHandBinder.BindWithWristRecovery(points.ToArray(), triangles, skin, handBone: 0, firstFingerBone: 1,
			elbow: new(-1, 0, 0), wrist: new(displacement, 0, 0), out var wrist, out var recovered);

		Assert.NotNull(hands);
		Assert.Equal(displacement > 0, recovered);
		Assert.All(skin[handCount..nail], vertex => Assert.Equal(new SourceVertexWeight(0, 1), vertex.Weight0));
		for (var i = nail; i < skin.Length; i++)
			Assert.Equal(new SourceVertexWeight(6 + (i - nail) / 3 * 3, 1), skin[i].Weight0);
		Assert.Equal(tips.Length, hands.Length);
		var thumb = hands[0];
		Assert.True(Vec3.Distance(wrist, thumb[0]) < Vec3.Distance(wrist, thumb[1]));
		// The far side of the palm must stay out of the thumb when it opposes the fingers.
		var farPalm = skin.Where(vertex => vertex.Position.X is > .32 and < .55 && vertex.Position.Y > -.02).ToArray();
		Assert.NotEmpty(farPalm);
		Assert.All(farPalm, vertex => Assert.DoesNotContain(
			new[] { vertex.Weight0, vertex.Weight1, vertex.Weight2 },
			weight => weight.BoneIndex is >= 1 and <= 3 && weight.Weight > .01));
		for (var i = 0; i < tips.Length; i++)
		{
			Assert.InRange(Vec3.Distance(hands[i][^1], tips[i]), 0, .09);
			var distalIndex = (i + 1) * 3;
			Assert.Contains(skin, vertex =>
				(vertex.Weight0.BoneIndex == distalIndex && vertex.Weight0.Weight > .5) ||
				(vertex.Weight1.BoneIndex == distalIndex && vertex.Weight1.Weight > .5));
		}
		Assert.All(skin.Where(vertex => vertex.Position.X < .14),
			vertex => Assert.Equal(new SourceVertexWeight(0, 1), vertex.Weight0));
	}

	private static double Gap(Vec3 p, Vec3 start, Vec3 end)
	{
		var delta = end - start;
		var fraction = Math.Clamp(Vec3.Dot(p - start, delta) / Vec3.Dot(delta, delta), 0, 1);
		return Vec3.Distance(p, start + delta * fraction);
	}
}
