namespace HD2SourceModel;

public sealed partial class PmxAssetArchive
{
	private static readonly string[] ProtectedSurfaces =
	[
		"顔", "脸", "面部", "口腔", "牙", "舌", "瞳", "眼球", "眼白", "眼睛", "目玉", "まつ", "眉", "睫",
		"素体", "身体", "肌", "皮肤", "颈部", "高光", "阴影", "表情", "腮红", "チーク", "泪", "涙",
		"face", "body", "skin", "eye", "iris", "pupil", "lash", "brow", "mouth", "teeth", "tongue", "highlight", "shadow"
	];
	private static readonly string[] Accessories =
	[
		"头饰", "头箍", "发饰", "发夹", "发卡", "髪飾", "髪留", "耳环", "耳饰", "耳飾", "吊坠", "项链",
		"蝴蝶结", "リボン", "眼镜", "眼鏡", "メガネ", "帽子", "腰包", "背包", "腕饰", "手环", "腿环", "腰装饰",
		"翅膀", "尾巴", "hairpin", "hairclip", "earring", "necklace", "pendant", "ribbon", "backpack", "glasses", "bracelet"
	];

	private static bool Matches(string name, string[] terms) =>
		terms.Any(term => name.Contains(term, StringComparison.OrdinalIgnoreCase));

	internal static PmxModel InferAccessories(PmxModel pmx)
	{
		var materials = pmx.Materials;
		var geometry = pmx.Geometry;
		var options = pmx.VisibilityOptions.ToList();
		var reserved = options.SelectMany(o => o.Materials).ToHashSet();
		var starts = new int[materials.Length + 1];
		for (int i = 0; i < materials.Length; i++) starts[i + 1] = starts[i] + materials[i].IndexCount / 3;
		var owner = new Dictionary<Vec3, int>();
		var boneOwner = new Dictionary<int, int>();
		for (int i = 0; i < materials.Length; i++)
			foreach (var index in Vertices(i))
			{
				var vertex = geometry.Vertices[index];
				Claim(owner, vertex.Position, i);
				foreach (var w in vertex.Influences()) Claim(boneOwner, w.BoneIndex, i);
			}

		var visible = Enumerable.Range(0, materials.Length).Where(i => materials[i].Diffuse.W == 1 &&
			materials[i].IndexCount > 0 && !reserved.Contains(i)).ToLookup(i => materials[i].IndexCount);
		var families = new Dictionary<int, string>();
		for (int i = 0; i < materials.Length; i++)
		{
			var m = materials[i];
			if (reserved.Contains(i) || m.Diffuse.W != 0 || m.IndexCount == 0 || Matches(m.Name, ProtectedSurfaces)) continue;
			// A coincident alternative replaces its surface. Never turn both on together.
			var possible = visible[m.IndexCount].Take(17).ToArray();
			if (possible.Length > 16) continue;
			var matches = possible.Where(j => !Matches(materials[j].Name, ProtectedSurfaces)
				&& SameSurface(geometry, starts[j], starts[i], m.IndexCount / 3)).Take(2).ToArray();
			if (matches.Length != 1) continue;
			int basis = matches[0];
			if (m.Texture == materials[basis].Texture && m.Diffuse with { W = 1 } == materials[basis].Diffuse) continue;
			if (!families.TryGetValue(basis, out var group))
			{
				group = UniqueGroup(options, $"surface-{basis}");
				families.Add(basis, group);
				options.Add(new(Label(basis), [basis], group, true));
				reserved.Add(basis);
			}
			options.Add(new(Label(i), [i], group, false));
			reserved.Add(i);
		}

		for (int i = 0; i < materials.Length; i++)
		{
			var m = materials[i];
			if (reserved.Contains(i) || m.Diffuse.W is not (0 or 1) || m.IndexCount < 12 ||
				m.IndexCount > geometry.Triangles.Count * 0.45 || Matches(m.Name, ProtectedSurfaces)) continue;
			// Shared seams indicate a necessary piece of the underlying surface.
			var vertices = Vertices(i).Distinct().Select(v => geometry.Vertices[v]).ToArray();
			if (vertices.Any(v => owner[v.Position] != i)) continue;
			var influences = vertices.SelectMany(v => v.Influences()).GroupBy(w => w.BoneIndex)
				.Select(g => (Bone: pmx.Bones[g.Key], Weight: g.Sum(w => w.Weight))).ToArray();
			if (influences.Length == 0) continue;
			var dedicated = influences.Where(b => !b.Bone.IsPmxHumanoid && boneOwner[b.Bone.Index] == i).ToArray();
			var named = Matches(m.Name, Accessories) || influences.Any(b => !b.Bone.IsPmxHumanoid &&
				b.Weight > vertices.Length * .5 && Matches(b.Bone.OriginalName ?? b.Bone.Name ?? "", Accessories));
			// Unlabelled ornaments need an isolated, rigid child joint and closed geometry.
			if (!named && !(dedicated.Length == 1 && influences.Length == 1 &&
				dedicated[0].Bone.ParentIndex is var parent && (uint)parent < pmx.Bones.Length &&
				pmx.Bones[parent].IsPmxHumanoid && !Matches(dedicated[0].Bone.Name ?? "", ProtectedSurfaces) &&
				m.IndexCount <= geometry.Triangles.Count * 0.09 && Closed(i))) continue;
			options.Add(new(Label(i), [i], null, m.Diffuse.W == 1));
		}
		return pmx with { VisibilityOptions = options };

		string Label(int i) => string.IsNullOrWhiteSpace(materials[i].Name) ? $"配件 {i + 1}" : materials[i].Name;
		static void Claim<T>(Dictionary<T, int> table, T key, int id) where T : notnull =>
			table[key] = table.TryGetValue(key, out int previous) && previous != id ? -1 : id;
		IEnumerable<int> Vertices(int i)
		{
			for (int j = starts[i]; j < starts[i + 1]; j++)
			{
				var t = geometry.Triangles[j];
				yield return t.A;
				yield return t.B;
				yield return t.C;
			}
		}
		bool Closed(int i)
		{
			var edges = new Dictionary<(int, int), int>();
			for (int j = starts[i]; j < starts[i + 1]; j++)
			{
				var t = geometry.Triangles[j];
				Edge(t.A, t.B); Edge(t.B, t.C); Edge(t.C, t.A);
			}
			return edges.Values.All(n => n == 2);
			void Edge(int a, int b)
			{
				var key = (Math.Min(a, b), Math.Max(a, b));
				edges[key] = edges.GetValueOrDefault(key) + 1;
			}
		}
	}

	private static string UniqueGroup(List<SourceVisibilityOption> options, string key)
	{
		while (options.Any(o => o.ExclusiveGroup == key)) key += "_";
		return key;
	}
}
