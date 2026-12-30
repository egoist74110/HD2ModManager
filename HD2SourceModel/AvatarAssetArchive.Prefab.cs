using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Assimp;

namespace HD2SourceModel;

public sealed partial class AvatarAssetArchive
{
	/// <summary>
	/// 预制件里默认关掉的网格做成默认关闭、可再打开的开关：给这些网格单独分配材质序号，
	/// 和手工网格开关走同一套差分流程。
	/// </summary>
	private static (SourceGeometry, IReadOnlyList<SourceVisibilityOption>) PrefabSwitches(Scene scene, string model,
		AvatarPackage package, SourceGeometry geometry, List<string> materials, List<SourceModelDiagnostic> diagnostics)
	{
		var hidden = PrefabHiddenMeshes(scene, model, package, diagnostics);
		if (hidden.Count == 0) return (geometry, []);
		var triangles = geometry.Triangles.ToArray();
		var options = new List<SourceVisibilityOption>();
		foreach (var mesh in geometry.Parts.Where(p => hidden.Contains(p.BodyPart)).GroupBy(p => p.BodyPart))
		{
			var owned = new Dictionary<int, int>();
			foreach (var part in mesh)
				for (int i = part.TriangleStart; i < part.TriangleStart + part.TriangleCount; i++)
				{
					var source = triangles[i].MaterialIndex;
					if (!owned.TryGetValue(source, out var clone))
					{
						owned[source] = clone = materials.Count;
						materials.Add(materials[source]);
					}
					triangles[i] = triangles[i] with { MaterialIndex = clone };
				}
			options.Add(new(mesh.Key, [.. owned.Values], null, false) { InferredPart = true });
		}
		diagnostics.Add(new("AVATAR_PREFAB_HIDDEN", $"按预制件默认关闭：{string.Join("、", options.Select(o => o.Name))}（游戏内可打开）。"));
		return (geometry with { Triangles = triangles }, options);
	}

	private static HashSet<string> PrefabHiddenMeshes(Scene scene, string model, AvatarPackage package,
		List<SourceModelDiagnostic> diagnostics)
	{
		if (package.GuidOfPath(model) is not { } guid) return [];
		var source = new Regex(@"m_SourcePrefab:\s*\{fileID: -?\d+, guid: " + guid, RegexOptions.IgnoreCase);
		var prefabs = package.Paths.Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
			.Select(p => (Path: p, Text: Encoding.UTF8.GetString(package.Read(p))))
			.Where(p => source.IsMatch(p.Text)).ToArray();
		if (prefabs.Length == 0) return [];
		// Mesh nodes and every ancestor path: switching a parent object off hides its children.
		var meshes = new List<(string Name, string[] Paths)>();
		Walk(scene.RootNode, []);
		var meta = package.Paths.Contains(model + ".meta", StringComparer.OrdinalIgnoreCase)
			? Encoding.UTF8.GetString(package.Read(model + ".meta")) : "";
		// Importers before fileIdsGeneration 2 list their ids in the meta instead of hashing the object path.
		var recycled = Regex.Matches(meta, @"^\s+(\d+): (.+?)\s*$", RegexOptions.Multiline)
			.ToLookup(m => m.Groups[2].Value, m => long.Parse(m.Groups[1].Value));
		var target = new Regex(@"target: \{fileID: (-?\d+), guid: " + guid +
			@", type: \d+\}\s+propertyPath: m_(?:IsActive|Enabled)\s+value: 0\b", RegexOptions.IgnoreCase);
		var results = prefabs.Select(prefab =>
		{
			var off = target.Matches(prefab.Text).Select(m => long.Parse(m.Groups[1].Value)).ToHashSet();
			bool Off(string path) => recycled[path[(path.LastIndexOf('/') + 1)..]].Any(off.Contains) ||
				new[] { "GameObject->", "SkinnedMeshRenderer->" }.Any(type =>
				{
					var renderer = type.StartsWith('S') ? "/SkinnedMeshRenderer" : "";
					return off.Contains(UnityFileId($"Type:{type}//RootNode/root/{path}{renderer}0"));
				});
			return (prefab.Path, Hidden: meshes.Where(m => m.Paths.Any(Off)).Select(m => m.Name).ToHashSet());
		}).ToArray();
		var named = results.Where(r => Path.GetFileNameWithoutExtension(r.Path)
			.Equals(Path.GetFileNameWithoutExtension(model), StringComparison.OrdinalIgnoreCase)).ToArray();
		if (named.Length == 1) return named[0].Hidden;
		if (results.All(r => r.Hidden.SetEquals(results[0].Hidden))) return results[0].Hidden;
		diagnostics.Add(new("AVATAR_PREFAB_AMBIGUOUS", "多个预制件的默认显隐不一致，保留全部网格。"));
		return [];

		void Walk(Node node, List<string> path)
		{
			if (node.HasMeshes) meshes.Add((node.Name, [.. Enumerable.Range(1, path.Count)
				.Select(n => string.Join('/', path.Take(n)))]));
			foreach (var child in node.Children)
			{
				path.Add(child.Name);
				Walk(child, path);
				path.RemoveAt(path.Count - 1);
			}
		}
	}

	/// <summary>Unity 给导入模型里对象编的 fileID：XXH64（种子 0）按有符号数读。</summary>
	internal static long UnityFileId(string text)
	{
		const ulong P1 = 11400714785074694791, P2 = 14029467366897019727, P3 = 1609587929392839161,
			P4 = 9650029242287828579, P5 = 2870177450012600261;
		ReadOnlySpan<byte> data = Encoding.UTF8.GetBytes(text);
		static ulong Round(ulong a, ulong input) => BitOperations.RotateLeft(a + input * P2, 31) * P1;
		ulong hash;
		int at = 0;
		unchecked
		{
			if (data.Length >= 32)
			{
				ulong a = P1 + P2, b = P2, c = 0, d = 0 - P1;
				for (; at <= data.Length - 32; at += 32)
				{
					a = Round(a, BinaryPrimitives.ReadUInt64LittleEndian(data[at..]));
					b = Round(b, BinaryPrimitives.ReadUInt64LittleEndian(data[(at + 8)..]));
					c = Round(c, BinaryPrimitives.ReadUInt64LittleEndian(data[(at + 16)..]));
					d = Round(d, BinaryPrimitives.ReadUInt64LittleEndian(data[(at + 24)..]));
				}
				hash = BitOperations.RotateLeft(a, 1) + BitOperations.RotateLeft(b, 7) +
					BitOperations.RotateLeft(c, 12) + BitOperations.RotateLeft(d, 18);
				foreach (var lane in (ReadOnlySpan<ulong>)[a, b, c, d]) hash = (hash ^ Round(0, lane)) * P1 + P4;
			}
			else hash = P5;
			hash += (ulong)data.Length;
			for (; at + 8 <= data.Length; at += 8)
				hash = BitOperations.RotateLeft(hash ^ Round(0, BinaryPrimitives.ReadUInt64LittleEndian(data[at..])), 27) * P1 + P4;
			if (at + 4 <= data.Length)
			{
				hash = BitOperations.RotateLeft(hash ^ BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) * P1, 23) * P2 + P3;
				at += 4;
			}
			for (; at < data.Length; at++) hash = BitOperations.RotateLeft(hash ^ data[at] * P5, 11) * P1;
			hash = (hash ^ (hash >> 33)) * P2;
			hash = (hash ^ (hash >> 29)) * P3;
			return (long)(hash ^ (hash >> 32));
		}
	}
}
