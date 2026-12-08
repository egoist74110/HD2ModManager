using System.Numerics;
using Assimp;

namespace HD2SourceModel;

public sealed partial class AvatarAssetArchive
{
	internal sealed record Panel(int Left, int Right, Vector3 LeftStart, Vector3 RightStart, int AnchorSide = 0);

	// In a constrained skirt the side chains already follow the author's upper
	// and lower legs. The central front/back chains hang under the pelvis and
	// lose their constraints when exported to an ordinary humanoid. Recover the
	// corresponding pair of leg drivers from the side chains on this same mesh.
	private static Dictionary<int, Panel> FindSkirtPanels(Mesh mesh, List<Joint> joints,
		ILookup<string, int> byName, int[] drivers)
	{
		var result = new Dictionary<int, Panel>();
		var helpers = mesh.Bones.Where(b => b.Name.Contains("skirt", StringComparison.OrdinalIgnoreCase) &&
			b.VertexWeights.Any(w => w.Weight > 0)).SelectMany(b => byName[b.Name]).Distinct().ToArray();
		var central = new List<int>();
		var legHelpers = new Dictionary<int, string>();
		var sides = new Dictionary<string, int>();
		foreach (int helper in helpers)
		{
			for (int i = joints[helper].Parent; i >= 0; i = joints[i].Parent)
			{
				int driver = drivers[i];
				if (joints[driver].Role is not { } canonical) continue;
				string role = canonical[SourceRigRecognition.Prefix.Length..];
				if (role == "Pelvis") central.Add(helper);
				if (role is "L_Thigh" or "R_Thigh" or "L_Calf" or "R_Calf")
				{
					sides[role] = driver;
					legHelpers[helper] = role;
				}
				break;
			}
		}
		if (sides.Count != 4 || central.Count == 0) return result;
		Panel Pair(string segment)
		{
			int l = sides["L_" + segment], r = sides["R_" + segment];
			return new(l, r, joints[l].World.Translation, joints[r].World.Translation);
		}
		var thigh = Pair("Thigh");
		var calf = Pair("Calf");
		foreach (var (helper, role) in legHelpers)
		{
			var panel = role.EndsWith("_Thigh", StringComparison.Ordinal) ? thigh : calf;
			result[helper] = panel with { AnchorSide = role.StartsWith("L_", StringComparison.Ordinal) ? 1 : -1 };
		}
		float MeanHeight(Panel p) => (p.LeftStart.Y + p.RightStart.Y) / 2;
		foreach (int helper in central)
		{
			float height = joints[helper].World.Translation.Y;
			result[helper] = Math.Abs(height - MeanHeight(thigh)) < Math.Abs(height - MeanHeight(calf)) ? thigh : calf;
		}
		return result;
	}

	internal static List<SourceVertexWeight> ResolvePanelWeights(List<SourceVertexWeight> weights, Vector3 point,
		Dictionary<int, Panel> panels)
	{
		if (!weights.Any(w => panels.TryGetValue(w.BoneIndex, out var panel) && panel.AnchorSide == 0)) return weights;
		float left = 0, right = 0;
		foreach (var weight in weights)
		{
			if (!panels.TryGetValue(weight.BoneIndex, out var binding)) continue;
			if (binding.AnchorSide == 1) left += weight.Weight;
			if (binding.AnchorSide == -1) right += weight.Weight;
		}
		var resolved = new Dictionary<int, float>();
		foreach (var w in weights)
		{
			if (!panels.TryGetValue(w.BoneIndex, out var panel) || panel.AnchorSide != 0)
			{
				Add(w.BoneIndex, w.Weight);
				continue;
			}
			var across = panel.LeftStart - panel.RightStart;
			float t = Math.Clamp(Vector3.Dot(point - panel.RightStart, across) / Math.Max(1e-12f, across.LengthSquared()), 0, 1);
			// A small authored side-chain influence marks which leg drives the
			// otherwise unconstrained centre panel, including across pleats.
			t = left + right > 0 ? left / (left + right) : t * t * (3 - 2 * t);
			Add(panel.Left, t * w.Weight);
			Add(panel.Right, (1 - t) * w.Weight);
		}
		return resolved.Where(p => p.Value > 0).Select(p => new SourceVertexWeight(p.Key, p.Value)).ToList();

		void Add(int i, float value) => resolved[i] = resolved.GetValueOrDefault(i) + value;
	}
}
