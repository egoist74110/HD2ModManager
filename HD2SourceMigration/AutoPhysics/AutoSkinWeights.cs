using System.Buffers.Binary;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2SourceMigration.AutoPhysics;

internal static class AutoSkinWeights
{
	internal readonly record struct Influence(uint Index, float Weight);
	internal readonly record struct Layout(int IndexOffset, int IndexSize, int WeightOffset, int WeightSize)
	{
		internal float SumTolerance => WeightSize == 2 ? 1f / 1024 : 1f / (1 << 21);

		internal static Layout Read(UnitStreamInfo stream)
		{
			var offset = 0;
			var indices = (Offset: -1, Size: 0);
			var weights = (Offset: -1, Size: 0);
			foreach (var component in stream.Components)
			{
				if (component.Type == 6 && component.FormatName is "vec4_uint8" or "vec4_uint32")
					indices = (offset, (int)component.Size / 4);
				if (component.Type == 7 && component.FormatName is "vec4_half" or "vec4_float")
					weights = (offset, (int)component.Size / 4);
				offset += (int)component.Size;
			}
			if (indices.Offset < 0 || weights.Offset < 0) throw new InvalidDataException("当前顶点索引或权重编码不支持改写。");
			return new(indices.Offset, indices.Size, weights.Offset, weights.Size);
		}

		internal byte[] Write(byte[] original, Influence[] slots)
		{
			var bytes = (byte[])original.Clone();
			for (var i = 0; i < 4; i++)
			{
				var index = bytes.AsSpan(IndexOffset + i * IndexSize);
				var weight = bytes.AsSpan(WeightOffset + i * WeightSize);
				var slot = i < slots.Length ? slots[i] : default;
				if (IndexSize == 1) index[0] = checked((byte)slot.Index);
				else BinaryPrimitives.WriteUInt32LittleEndian(index, slot.Index);
				if (WeightSize == 2) BinaryPrimitives.WriteHalfLittleEndian(weight, (Half)slot.Weight);
				else BinaryPrimitives.WriteSingleLittleEndian(weight, slot.Weight);
			}
			return bytes;
		}
	}

	internal static Influence[] Read(UnitRawVertexRecord vertex)
		=> vertex.Components.Single(component => component.Type == 6).UIntValues
			.Zip(vertex.Components.Single(component => component.Type == 7).FloatValues, (index, weight) => new Influence(index, weight))
			.Where(slot => slot.Weight > 0).ToArray();

	internal static float Smooth(float t) => t * t * (3 - 2 * t);

	internal static float GuideTakeover(float geodesicProgress, float originalTakeover)
		=> originalTakeover * Smooth(Math.Clamp((geodesicProgress - 0.10f) / 0.22f, 0, 1));

	internal static Influence[] BlendGuide(Influence[] original, Influence[] guide, float amount, Layout encoding)
	{
		if (amount <= 0) return original;
		var total = original.Sum(slot => (double)slot.Weight);
		var combined = original.Select(slot => (slot.Index, Weight: (1d - amount) * slot.Weight))
			.Concat(guide.Select(slot => (slot.Index, Weight: amount * total * slot.Weight)))
			.Where(slot => slot.Weight > 0).GroupBy(slot => slot.Index)
			.Select(g => (Index: g.Key, Weight: g.Sum(slot => slot.Weight)))
			.OrderByDescending(slot => slot.Weight).ThenBy(slot => slot.Index).Take(4).ToArray();
		var selectedTotal = combined.Sum(slot => slot.Weight);
		var slots = combined.Select(slot => new Influence(slot.Index, 0)).ToList();
		var weights = combined.Select(slot => slot.Weight * total / selectedTotal).ToList();
		return Quantize(slots, weights, total, encoding) ?? slots.Select((slot, i) => slot with
		{
			Weight = encoding.WeightSize == 2 ? (float)(Half)weights[i] : (float)weights[i],
		}).Where(slot => slot.Weight > 0).ToArray();
	}

	internal static Influence[] Donate(Influence[] original, Influence[][] bases, float amount, Layout encoding)
	{
		var spare = 4 - original.Length;
		var output = new Influence[original.Length][];
		foreach (var i in Enumerable.Range(0, original.Length).OrderByDescending(i => original[i].Weight).ThenBy(i => i))
		{
			var donor = original[i];
			var basis = bases[i].OrderByDescending(slot => slot.Weight).ThenBy(slot => slot.Index)
				.Take(spare + (amount == 1 ? 1 : 0)).ToArray();
			if (basis.Length == 0)
			{
				output[i] = [donor];
				continue;
			}
			var sum = basis.Sum(slot => (double)slot.Weight);
			var slots = basis.ToList();
			var targets = basis.Select(slot => donor.Weight * (double)amount * slot.Weight / sum).ToList();
			if (amount < 1)
			{
				slots.Add(donor);
				targets.Add(donor.Weight * (1d - amount));
			}
			// 量化同一次捐赠，单个原骨的编码权重须守恒，避免在动画中改变不同原骨的比例。
			var replacement = Quantize(slots, targets, donor.Weight, encoding)
				?? [amount == 1 ? donor with { Index = basis[0].Index } : donor];
			output[i] = replacement;
			spare -= replacement.Length - 1;
		}
		return output.SelectMany(slots => slots).ToArray();
	}

	// Preserve each animation anchor's encoded mass. Coordinate the choice of
	// adjacent joints across all four slots instead of rounding every donor to
	// the same joint at the midpoint of a segment.
	internal static Influence[] InterpolateSupports(Influence[] source, (uint A, uint B)[] pairs, float mix, Layout encoding)
	{
		var moving = Enumerable.Range(0, source.Length).Where(i => pairs[i].A != pairs[i].B)
			.OrderBy(i => pairs[i].A).ToArray();
		var blend = new double[source.Length];
		var spare = 4 - source.Length;
		if (moving.Length <= spare || mix is 0 or 1)
		{
			foreach (var i in moving) blend[i] = mix;
		}
		else
		{
			var target = moving.Sum(i => (double)source[i].Weight) * mix;
			if (spare > 0)
			{
				foreach (var i in moving)
				{
					var portion = Math.Clamp(target, 0, source[i].Weight);
					blend[i] = portion / source[i].Weight;
					target -= portion;
				}
			}
			else
			{
				var best = 0;
				var error = double.PositiveInfinity;
				for (var mask = 0; mask < 1 << moving.Length; mask++)
				{
					double weight = 0;
					for (var j = 0; j < moving.Length; j++)
						if ((mask & (1 << j)) != 0) weight += source[moving[j]].Weight;
					if (Math.Abs(target - weight) >= error) continue;
					error = Math.Abs(target - weight);
					best = mask;
				}
				for (var j = 0; j < moving.Length; j++) blend[moving[j]] = (best >> j) & 1;
			}
		}
		var result = new List<Influence>(4);
		for (var i = 0; i < source.Length; i++)
		{
			var weight = source[i].Weight;
			if (blend[i] is 0 or 1)
				result.Add(new(blend[i] == 0 ? pairs[i].A : pairs[i].B, weight));
			else
				result.AddRange(Quantize([new(pairs[i].A, 0), new(pairs[i].B, 0)],
					[weight * (1 - blend[i]), weight * blend[i]], weight, encoding) ??
					[new(blend[i] < 0.5 ? pairs[i].A : pairs[i].B, weight)]);
		}
		return result.ToArray();
	}

	private static Influence[]? Quantize(List<Influence> slots, List<double> weights, double total, Layout encoding)
	{
		float Encode(double weight) => encoding.WeightSize == 2 ? (float)(Half)weight : (float)weight;
		var rounded = weights.Select(Encode).ToArray();
		var error = total - rounded.Sum(weight => (double)weight);
		if (error != 0)
		{
			// 优先在最接近目标值的可编码槽中补偿舍入残差，正权重仍用原格式落盘。
			var correction = Enumerable.Range(0, rounded.Length)
				.Select(i => (Index: i, Value: (double)rounded[i] + error))
				.Where(row => row.Value >= 0 && Encode(row.Value) == row.Value)
				.OrderBy(row => Math.Abs(row.Value - weights[row.Index]) - Math.Abs(rounded[row.Index] - weights[row.Index]))
				.FirstOrDefault((Index: -1, Value: 0d));
			if (correction.Index >= 0) rounded[correction.Index] = (float)correction.Value;
			else if (!CorrectPair()) return null;
		}
		return slots.Select((slot, i) => slot with { Weight = rounded[i] }).Where(slot => slot.Weight > 0).ToArray();

		bool CorrectPair()
		{
			var best = (First: -1, Second: -1, A: 0f, B: 0f, Cost: double.PositiveInfinity);
			for (var i = 0; i < rounded.Length; i++)
			for (var j = 0; j < rounded.Length; j++)
			{
				if (i == j || rounded[i] <= 0) continue;
				var pairSum = (double)rounded[i] + rounded[j] + error;
				var bits = encoding.WeightSize == 2 ? BitConverter.HalfToUInt16Bits((Half)rounded[j]) : BitConverter.SingleToUInt32Bits(rounded[j]);
				// 先检查常规舍入附近的格点，再看恰好能容纳更细残差的指数边界。
				var boundary = MathF.ScaleB(1, MathF.ILogB(rounded[i]));
				for (var step = -2; step <= 2; step++)
				{
					if (bits + (long)step < 0) continue;
					var candidate = (uint)(bits + (long)step);
					var b = encoding.WeightSize == 2 ? (float)BitConverter.UInt16BitsToHalf((ushort)candidate) :
						BitConverter.UInt32BitsToSingle(candidate);
					Offer(pairSum - b, b);
				}
				var nearBoundary = Encode(pairSum - boundary);
				Offer(pairSum - nearBoundary, nearBoundary);
				void Offer(double a, float b)
				{
					if (a < 0 || b < 0 || Encode(a) != a || Math.Abs(a - weights[i]) > encoding.SumTolerance ||
						Math.Abs(b - weights[j]) > encoding.SumTolerance) return;
					var cost = Math.Abs(a - weights[i]) + Math.Abs(b - weights[j]);
					if (cost < best.Cost) best = (i, j, (float)a, b, cost);
				}
			}
			if (best.First < 0) return false;
			rounded[best.First] = best.A;
			rounded[best.Second] = best.B;
			return true;
		}
	}
}
