using HD2SourceMigration.Segmentation;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal static class PmxShoulderSegmentation
{
	[Flags]
	private enum Support
	{
		None = 0, Chest = 1, TorsoCore = 2, Left = 4, Right = 8, LeftArm = 16, RightArm = 32,
	}

	// Only the slot assignment changes. A clavicle moves both the upper back and a sleeve cap.
	internal static void Refine(SourceGeometry geometry, BodyRegionResolver resolver,
		IReadOnlyDictionary<int, int> resolved, BodyRegion[] regions)
	{
		var components = PmxMeshComponents.FindByVertex(geometry);
		var support = new Support[regions.Length];
		var armWeight = new float[regions.Length];
		for (int i = 0; i < regions.Length; i++)
		{
			if (regions[i] is not (BodyRegion.Chest or BodyRegion.LeftArm or BodyRegion.RightArm))
				continue;
			ref var part = ref support[components[i]];
			float chest = 0, left = 0, right = 0;
			foreach (var influence in geometry.Vertices[i].Influences())
			{
				if (!resolved.TryGetValue(influence.BoneIndex, out int bone) || (uint)bone >= resolver.Bones.Count)
					continue;
				switch (resolver.Bones[bone].Name)
				{
					case "chest" or "neck" or "spine2" or "spine1": chest += influence.Weight; break;
					case "l_clavicle": part |= Support.Left; break;
					case "r_clavicle": part |= Support.Right; break;
					default:
						if (resolver.RegionOf(bone) == BodyRegion.LeftArm) left += influence.Weight;
						if (resolver.RegionOf(bone) == BodyRegion.RightArm) right += influence.Weight;
						break;
				}
			}
			if (chest > 0.5f) part |= Support.Chest;
			// A mixed sleeve rim can be chest-dominant. Require an almost rigid torso anchor.
			if (chest >= 0.9f) part |= Support.TorsoCore;
			if (left >= 2f / 3) part |= Support.LeftArm;
			if (right >= 2f / 3) part |= Support.RightArm;
			armWeight[i] = Math.Max(left, right);
		}

		for (int i = 0; i < regions.Length; i++)
		{
			var part = support[components[i]];
			if ((part & (Support.Left | Support.Right)) == 0)
				continue;
			// A separate sleeve follows one arm, including the blended vertices around its opening.
			var arms = part & (Support.LeftArm | Support.RightArm);
			if ((part & Support.TorsoCore) == 0 && arms != Support.None)
			{
				if (regions[i] == BodyRegion.Chest && arms == Support.LeftArm && (part & Support.Right) == 0)
					regions[i] = BodyRegion.LeftArm;
				else if (regions[i] == BodyRegion.Chest && arms == Support.RightArm && (part & Support.Left) == 0)
					regions[i] = BodyRegion.RightArm;
				continue;
			}
			// Connected jacket: split at the upper arm, keeping the clavicle band with the torso.
			if ((part & Support.Chest) == 0)
				continue;
			if (regions[i] == BodyRegion.LeftArm && ((part & Support.LeftArm) == 0 || armWeight[i] <= 0.5f)
				|| regions[i] == BodyRegion.RightArm && ((part & Support.RightArm) == 0 || armWeight[i] <= 0.5f))
				regions[i] = BodyRegion.Chest;
		}
	}
}
