using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Assimp;

namespace HD2SourceModel;

public sealed partial class AvatarAssetArchive
{
	/// <summary>实例化所选模型的预制件。Objects 把模型里对象的 fileID 对到节点名和各级路径。</summary>
	private sealed record Prefab(string Guid, string Text, HashSet<string> Hidden,
		Dictionary<long, string> Objects);

	/// <summary>
	/// 预制件里默认关掉的网格做成默认关闭、可再打开的开关：给这些网格单独分配材质序号，
	/// 和手工网格开关走同一套差分流程。
	/// </summary>
	private static (SourceGeometry, IReadOnlyList<SourceVisibilityOption>) PrefabSwitches(Prefab? prefab,
		SourceGeometry geometry, List<string> materials, List<SourceModelDiagnostic> diagnostics)
	{
		if (prefab is null || prefab.Hidden.Count == 0) return (geometry, []);
		var triangles = geometry.Triangles.ToArray();
		var options = new List<SourceVisibilityOption>();
		foreach (var mesh in geometry.Parts.Where(p => prefab.Hidden.Contains(p.BodyPart)).GroupBy(p => p.BodyPart))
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

	private static Prefab? SelectPrefab(Scene scene, string model, AvatarPackage package, List<SourceModelDiagnostic> diagnostics)
	{
		if (package.GuidOfPath(model) is not { } guid) return null;
		var source = new Regex(@"m_SourcePrefab:\s*\{fileID: -?\d+, guid: " + guid, RegexOptions.IgnoreCase);
		var prefabs = package.Paths.Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
			.Select(p => (Path: p, Text: Encoding.UTF8.GetString(package.Read(p)).Replace("\r\n", "\n")))
			.Where(p => source.IsMatch(p.Text)).ToArray();
		if (prefabs.Length == 0) return null;
		// Every node with its ancestor paths: switching a parent object off hides its children.
		var nodes = new List<(string Name, string[] Paths)>();
		Walk(scene.RootNode, []);
		var meta = package.Paths.Contains(model + ".meta", StringComparer.OrdinalIgnoreCase)
			? Encoding.UTF8.GetString(package.Read(model + ".meta")) : "";
		// Importers before fileIdsGeneration 2 list their ids in the meta instead of hashing the object path.
		var recycled = Regex.Matches(meta, @"^\s+(\d+): (.+?)\s*$", RegexOptions.Multiline)
			.ToLookup(m => m.Groups[2].Value, m => long.Parse(m.Groups[1].Value));
		var objects = new Dictionary<long, string>();
		var switches = new Dictionary<string, List<long>>();
		foreach (var (name, paths) in nodes)
		{
			foreach (var id in recycled[name]) objects.TryAdd(id, name);
			if (paths.Length == 0) continue;
			var path = paths[^1];
			long gameObject = UnityFileId($"Type:GameObject->//RootNode/root/{path}0");
			long transform = UnityFileId($"Type:Transform->//RootNode/root/{path}/Transform0");
			long renderer = UnityFileId($"Type:SkinnedMeshRenderer->//RootNode/root/{path}/SkinnedMeshRenderer0");
			objects.TryAdd(gameObject, name);
			objects.TryAdd(transform, name);
			switches.TryAdd(path, [gameObject, renderer, .. recycled[name]]);
		}
		var target = new Regex(@"target: \{fileID: (-?\d+), guid: " + guid +
			@", type: \d+\}\s+propertyPath: m_(?:IsActive|Enabled)\s+value: 0\b", RegexOptions.IgnoreCase);
		var results = prefabs.Select(prefab =>
		{
			var off = target.Matches(prefab.Text).Select(m => long.Parse(m.Groups[1].Value)).ToHashSet();
			var hidden = nodes.Where(n => n.Paths.Any(p => switches[p].Any(off.Contains))).Select(n => n.Name).ToHashSet();
			return new Prefab(guid, prefab.Text, hidden, objects) is var read ? (prefab.Path, Read: read) : default;
		}).ToArray();
		var named = results.Where(r => Path.GetFileNameWithoutExtension(r.Path)
			.Equals(Path.GetFileNameWithoutExtension(model), StringComparison.OrdinalIgnoreCase)).ToArray();
		if (named.Length == 1) return named[0].Read;
		if (results.All(r => r.Read.Hidden.SetEquals(results[0].Read.Hidden))) return results[0].Read;
		diagnostics.Add(new("AVATAR_PREFAB_AMBIGUOUS", "多个预制件的默认显隐不一致，保留全部网格，作者物理也未读取。"));
		return null;

		void Walk(Node node, List<string> path)
		{
			nodes.Add((node.Name, [.. Enumerable.Range(1, path.Count).Select(n => string.Join('/', path.Take(n)))]));
			foreach (var child in node.Children)
			{
				path.Add(child.Name);
				Walk(child, path);
				path.RemoveAt(path.Count - 1);
			}
		}
	}

	/// <summary>VRChat PhysBone 和碰撞体。按字段认组件；编号或节点对不上的项跳过，那些部位仍走自动补链。</summary>
	private static (IReadOnlyList<SourceSpringChain>, IReadOnlyList<SourceSpringCollider>) PrefabPhysics(Prefab? prefab,
		IReadOnlyList<SourceBone> bones, List<SourceModelDiagnostic> diagnostics)
	{
		if (prefab is null) return ([], []);
		var blocks = new Dictionary<long, string>();
		foreach (var block in Regex.Split(prefab.Text, @"^(?=--- !u!)", RegexOptions.Multiline))
			if (Regex.Match(block, @"^--- !u!\d+ &(-?\d+)") is { Success: true } head)
				blocks[long.Parse(head.Groups[1].Value)] = block;
		var transforms = blocks.Where(b => b.Value.Contains("\n  m_Father:", StringComparison.Ordinal))
			.ToLookup(b => Reference(b.Value, "m_GameObject"), b => b.Key);
		var byName = bones.ToLookup(b => b.OriginalName ?? "", StringComparer.Ordinal);

		var colliders = new List<SourceSpringCollider>();
		var colliderIds = new HashSet<long>();
		var chains = new List<SourceSpringChain>();
		int skipped = 0;
		foreach (var (id, block) in blocks)
		{
			bool shape = Field(block, "shapeType") is not null && Field(block, "insideBounds") is not null;
			bool chain = Field(block, "pull") is not null && Field(block, "spring") is not null;
			if (!shape && !chain || Field(block, "m_Enabled") == "0") continue;
			long at = Reference(block, "rootTransform") is var root and not 0 ? root : Reference(block, "m_GameObject");
			if (Attach(at, 0) is not { } attached) { skipped++; continue; }
			var bone = bones[attached.Bone];
			if (shape)
			{
				// Planes and inside-only shapes have no counterpart.
				int type = (int)Number(block, "shapeType");
				if (type > 1 || Number(block, "insideBounds") != 0 || !colliderIds.Add(id)) continue;
				double radius = Math.Max(0, Number(block, "radius")), half = type == 1 ? Math.Max(0, Number(block, "height") / 2 - radius) : 0;
				if (radius <= 0) continue;
				var centre = attached.Position + Vector3.Transform(Vector(block, "position"), attached.Rotation);
				var axis = Vector3.Transform(Vector3.UnitY, attached.Rotation * Rotation(block, "rotation")) * (float)half;
				colliders.Add(new(attached.Bone, World(bone, centre - axis), World(bone, centre + axis), radius / 0.0254));
				continue;
			}
			var excluded = List(block, "ignoreTransforms").Select(x => Attach(x, 0)?.Bone).OfType<int>().ToArray();
			var endpoint = Vector(block, "endpointPosition");
			var tip = bone;
			while (bones.FirstOrDefault(b => b.ParentIndex == tip.Index && !excluded.Contains(b.Index)) is { } next) tip = next;
			int limit = (int)Number(block, "limitType");
			chains.Add(new(attached.Bone, excluded, Number(block, "multiChildType") == 0, Number(block, "pull"), Number(block, "spring"),
				Number(block, "stiffness"), Number(block, "gravity"), Number(block, "gravityFalloff"),
				endpoint == Vector3.Zero ? null : World(tip, endpoint) - World(tip, Vector3.Zero),
				limit == 0 ? null : Number(block, "maxAngleX") * Math.PI / 180));
		}
		if (chains.Count + colliders.Count + skipped > 0)
			diagnostics.Add(new("AVATAR_SPRINGS_READ",
				$"读到作者动态骨 {chains.Count} 组、碰撞体 {colliders.Count} 个" + (skipped > 0 ? $"，{skipped} 项对不上骨头已跳过。" : "。")));
		return (chains, colliders);

		// The bone a component sits on, with the offset of objects the prefab added below it.
		(int Bone, Vector3 Position, Quaternion Rotation)? Attach(long id, int depth)
		{
			if (depth > 64 || !blocks.TryGetValue(id, out var block)) return null;
			if (block.Split('\n')[0].EndsWith("stripped", StringComparison.Ordinal))
			{
				var origin = Regex.Match(block, @"m_CorrespondingSourceObject: \{fileID: (-?\d+), guid: (\w+)");
				if (!origin.Success || !origin.Groups[2].Value.Equals(prefab.Guid, StringComparison.OrdinalIgnoreCase) ||
					!prefab.Objects.TryGetValue(long.Parse(origin.Groups[1].Value), out var name) || byName[name].ToArray() is not [var only])
					return null;
				return (only.Index, Vector3.Zero, Quaternion.Identity);
			}
			if (!block.Contains("\n  m_Father:", StringComparison.Ordinal))
				return transforms[id].FirstOrDefault() is var own and not 0 ? Attach(own, depth + 1) : null;
			if (Attach(Reference(block, "m_Father"), depth + 1) is not { } parent) return null;
			return (parent.Bone, parent.Position + Vector3.Transform(Vector(block, "m_LocalPosition"), parent.Rotation),
				parent.Rotation * Rotation(block, "m_LocalRotation"));
		}

		// Unity keeps the FBX node axes with X mirrored, in metres.
		static Vec3 World(SourceBone bone, Vector3 local)
		{
			var m = bone.WorldBind;
			var x = new Vec3(m.M11, m.M21, m.M31).Normalized();
			var y = new Vec3(m.M12, m.M22, m.M32).Normalized();
			var z = new Vec3(m.M13, m.M23, m.M33).Normalized();
			return bone.WorldOrigin + (x * -local.X + y * local.Y + z * local.Z) * (1 / 0.0254);
		}

		static string? Field(string block, string key) =>
			Regex.Match(block, @"^  " + key + @": (.*)$", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value.Trim() : null;
		static double Number(string block, string key) =>
			double.TryParse(Field(block, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : 0;
		static long Reference(string block, string key) =>
			Regex.Match(block, @"^  " + key + @": \{fileID: (-?\d+)", RegexOptions.Multiline) is { Success: true } m ? long.Parse(m.Groups[1].Value) : 0;
		static IEnumerable<long> List(string block, string key) =>
			Regex.Match(block, @"^  " + key + @":\s*\n((?:  - .*\n)+)", RegexOptions.Multiline) is { Success: true } m
				? Regex.Matches(m.Groups[1].Value, @"fileID: (-?\d+)").Select(x => long.Parse(x.Groups[1].Value)) : [];
		static float[] Parts(string block, string key) => Field(block, key) is { } text
			? [.. Regex.Matches(text, @"[xyzw]: ([-+\w.]+)").Select(m => float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))] : [];
		static Vector3 Vector(string block, string key) => Parts(block, key) is [var x, var y, var z] ? new(x, y, z) : Vector3.Zero;
		static Quaternion Rotation(string block, string key) => Parts(block, key) is [var x, var y, var z, var w]
			? Quaternion.Normalize(new(x, y, z, w)) : Quaternion.Identity;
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
