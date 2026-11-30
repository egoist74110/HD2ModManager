using System.Numerics;

namespace HD2SourceMigration.AutoPhysics;

// 网格桶只用于缩小搜索。最终以实际距离判定，跨桶的接缝也会参加核对。
internal sealed class SeamLookup<T>(float tolerance)
{
	private readonly Dictionary<(long X, long Y, long Z), List<(Vector3 Position, T Value)>> cells = [];

	internal void Add(Vector3 position, T value)
	{
		var cell = Cell(position);
		if (!cells.TryGetValue(cell, out var values))
			cells.Add(cell, values = []);
		values.Add((position, value));
	}

	internal IEnumerable<T> Find(Vector3 position)
	{
		if (cells.Count == 0) yield break;
		var cell = Cell(position);
		for (var x = -1; x <= 1; x++)
		for (var y = -1; y <= 1; y++)
		for (var z = -1; z <= 1; z++)
		{
			if (!cells.TryGetValue((cell.X + x, cell.Y + y, cell.Z + z), out var values)) continue;
			foreach (var (point, value) in values)
				if (Vector3.DistanceSquared(position, point) <= tolerance * tolerance) yield return value;
		}
	}

	private (long X, long Y, long Z) Cell(Vector3 point) =>
		((long)MathF.Floor(point.X / tolerance), (long)MathF.Floor(point.Y / tolerance), (long)MathF.Floor(point.Z / tolerance));
}
