using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

// Frame is the *end* of a two-display-frame interval. Mm is a regional
// RMS. The most mobile vertex in that region is only a visual locator.
public sealed record IasSkinStep(int Frame, double Mm, int Region, int Mesh, int Vertex);

internal sealed class IasSkinSteps
{
	private readonly (int Mesh, int Vertex, int Group)[] vertices;
	private readonly Vec3[] previous;
	private readonly int[] counts;
	private readonly double[] sums;
	private readonly double[] peaks;
	private readonly (double DistanceSquared, int Index)[] fastest;
	private int next;

	internal IasSkinSteps(int[][] owners)
	{
		var list = new List<(int, int, int)>();
		int max = 0;
		for (int m = 0; m < owners.Length; m++)
			for (int v = 0; v < owners[m].Length; v++)
			{
				int group = owners[m][v];
				if (group <= 0) continue;
				max = Math.Max(max, group);
				list.Add((m, v, group));
			}
		vertices = list.ToArray();
		previous = new Vec3[vertices.Length];
		counts = new int[max+1];
		sums = new double[max+1];
		peaks = new double[max+1];
		fastest = new (double, int)[max+1];
		foreach (var v in vertices) counts[v.Group]++;
	}

	internal IasSkinStep? Peak { get; private set; }

	// The additional odd samples used to check contacts must never change
	// the duration of a step. Capture the start-up, stop and recovery.
	internal void Include(int frame, IReadOnlyList<IasFitMesh> meshes)
	{
		if (frame != next) throw new InvalidDataException("蒙皮跳变检查时点不连续。");
		next += 2;
		Array.Clear(sums);
		Array.Clear(fastest);
		for (int i = 0; i < vertices.Length; i++)
		{
			var (mesh, vertex, group) = vertices[i];
			var point = meshes[mesh].Points[vertex];
			var delta = point - previous[i];
			previous[i] = point;
			if (frame == 0) continue;
			var squared = Vec3.Dot(delta, delta);
			sums[group] += squared;
			if (squared > fastest[group].DistanceSquared) fastest[group] = (squared, i);
		}
		for (int g = 1; g < counts.Length; g++)
		{
			if (counts[g] == 0) continue;
			var mm = 1000 * Math.Sqrt(sums[g]/counts[g]);
			if (!double.IsFinite(mm)) throw new InvalidDataException("蒙皮跳变检查发现无效位置。");
			peaks[g] = Math.Max(peaks[g], mm);
			if (mm <= (Peak?.Mm ?? 0)) continue;
			var point = vertices[fastest[g].Index];
			Peak = new(frame, mm, g, point.Mesh, point.Vertex);
		}
	}

	internal string? Failure(IasSkinSteps candidate)
	{
		if (next != candidate.next || !counts.SequenceEqual(candidate.counts))
			return "蒙皮跳变检查范围不一致";
		for (int g = 1; g < counts.Length; g++)
		{
			var a = peaks[g];
			var b = candidate.peaks[g];
			if (b > 1.12*a + 2.5)
				return $"第 {g} 条链蒙皮跳变 {a:0.0} → {b:0.0} mm，变化过大";
		}
		return null;
	}
}

// A joint can keep swinging while its weighted vertices barely move. Check
// the peak RMS displacement separately for each original skinned region.
internal sealed class IasSkinResponse
{
	private readonly int[][] owners;
	private readonly IReadOnlyList<IasFitMesh> settled;
	private readonly int[] counts;
	private readonly double[] sums;
	private readonly double[] peaks;
	private readonly double[] tail;
	private readonly double[] energy;
	private readonly double[] alignment;
	private int frames;

	internal IasSkinResponse(int[][] owners, IReadOnlyList<IasFitMesh> settled)
	{
		this.owners = owners;
		this.settled = settled;
		counts = new int[owners.SelectMany(g => g).DefaultIfEmpty(0).Max()+1];
		foreach (var mesh in owners)
			foreach (var group in mesh)
				counts[group]++;
		sums = new double[counts.Length];
		peaks = new double[counts.Length];
		tail = new double[counts.Length];
		energy = new double[counts.Length];
		alignment = new double[counts.Length];
	}

	// Do not compare peak magnitudes alone. A delayed (or reversed) response
	// can have the same amplitude. Pair each vertex at the same time relative
	// to its own settled pose. Opposite sides of a strip cannot cancel out.
	internal void IncludePair(IReadOnlyList<IasFitMesh> meshes, IasSkinResponse other,
		IReadOnlyList<IasFitMesh> proposed, bool finalSecond = false)
	{
		frames++;
		Array.Clear(sums);
		Array.Clear(other.sums);
		for (var m = 0; m < owners.Length; m++)
		{
			var pose = meshes[m].Points;
			var rest = settled[m].Points;
			var next = proposed[m].Points;
			var target = other.settled[m].Points;
			var groups = owners[m];
			for (var v = 0; v < groups.Length; v++)
			{
				var g = groups[v];
				if (g == 0) continue;
				var d = pose[v] - rest[v];
				var e = next[v] - target[v];
				sums[g] += Vec3.Dot(d, d);
				other.sums[g] += Vec3.Dot(e, e);
				alignment[g] += Vec3.Dot(d, e);
			}
		}
		Accumulate(finalSecond);
		other.Accumulate(finalSecond);
	}

	private void Accumulate(bool finalSecond)
	{
		for (var g = 1; g < counts.Length; g++)
		{
			if (counts[g] == 0) continue;
			energy[g] += sums[g];
			var mm = Math.Sqrt(sums[g]/counts[g])*1000;
			peaks[g] = Math.Max(peaks[g], mm);
			if (finalSecond) tail[g] = Math.Max(tail[g], mm);
		}
	}

	internal double TailMm => tail.Max();

	internal void IncludeTail(IReadOnlyList<IasFitMesh> meshes)
	{
		Array.Clear(sums);
		for (int m = 0; m < owners.Length; m++)
		{
			var groups = owners[m];
			var points = meshes[m].Points;
			var rest = settled[m].Points;
			for (int v = 0; v < groups.Length; v++)
			{
				if (groups[v] == 0) continue;
				var delta = points[v] - rest[v];
				sums[groups[v]] += Vec3.Dot(delta, delta);
			}
		}
		Accumulate(true);
	}

	internal string? Failure(IasSkinResponse candidate)
	{
		for (var g = 1; g < peaks.Length; g++)
		{
			double a = peaks[g], b = candidate.peaks[g];
			if (!double.IsFinite(a) || !double.IsFinite(b) || b + 1 < .90*a || b > 1.12*a + 2.5)
				return $"第 {g} 条链蒙皮摆幅 {a:0.0} → {b:0.0} mm，变化过大";
			if (candidate.tail[g] > tail[g]*1.1 + 2)
				return $"第 {g} 条链末秒蒙皮残余 {tail[g]:0.0} → {candidate.tail[g]:0.0} mm";
			// Below 1 mm RMS the direction of near-stationary vertices is noisy.
			if (energy[g] > counts[g] * (double)frames * 1e-6 &&
				alignment[g] < .90 * Math.Sqrt(energy[g] * candidate.energy[g]))
				return $"第 {g} 条链蒙皮运动方向或回弹时机变化过大";
		}
		return null;
	}
}
