using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HD2SourceModel;

internal static class AvatarHumanoid
{
	internal static Dictionary<string, string> ReadRoles(string path, byte[] bytes, AvatarPackage package, out bool hasSprings)
	{
		hasSprings = false;
		var roles = new Dictionary<string, string>(StringComparer.Ordinal);
		void Add(string bone, string role)
		{
			var canonical = Canonical(role);
			if (canonical is not null && !roles.TryAdd(bone, canonical) && roles[bone] != canonical)
				throw new InvalidDataException($"人形映射将 {bone} 指向多个关节。");
		}

		if (path.EndsWith(".vrm", StringComparison.OrdinalIgnoreCase))
		{
			if (bytes.Length < 20 || !bytes.AsSpan(0, 4).SequenceEqual("glTF"u8) || !bytes.AsSpan(16, 4).SequenceEqual("JSON"u8))
				throw new InvalidDataException("VRM 缺少 glTF 2.0 JSON 块。");
			int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
			if (size <= 0 || size > bytes.Length - 20 || size > 16 << 20) throw new InvalidDataException("VRM JSON 长度无效。");
			using var doc = JsonDocument.Parse(bytes.AsMemory(20, size));
			var root = doc.RootElement;
			var ext = Require(root, "extensions", "extensions", JsonValueKind.Object);
			var nodes = Require(root, "nodes", "nodes", JsonValueKind.Array);
			foreach (var array in new[] { "buffers", "images" })
				if (root.TryGetProperty(array, out var resources) && resources.EnumerateArray().Any(item => item.TryGetProperty("uri", out _)))
					throw new InvalidDataException("VRM 只支持包内嵌的缓冲区与贴图。");
			void ReadJoint(JsonElement binding, string role)
			{
				var nodeField = Require(binding, "node", $"humanBones[{role}].node", JsonValueKind.Number);
				if (!nodeField.TryGetInt32(out int index) || (uint)index >= nodes.GetArrayLength())
					throw new InvalidDataException($"VRM 人形骨 {role} 的 node 索引无效。");
				var name = Require(nodes[index], "name", $"nodes[{index}].name", JsonValueKind.String);
				Add(name.GetString()!, role);
			}
			if (ext.TryGetProperty("VRMC_vrm", out var v1))
				foreach (var bone in HumanBones(v1, "VRMC_vrm", JsonValueKind.Object).EnumerateObject())
				{
					var role = bone.Name.Replace("ThumbProximal", "ThumbIntermediate", StringComparison.Ordinal)
						.Replace("ThumbMetacarpal", "ThumbProximal", StringComparison.Ordinal);
					ReadJoint(bone.Value, role);
				}
			else if (ext.TryGetProperty("VRM", out var v0))
				foreach (var (bone, index) in HumanBones(v0, "VRM", JsonValueKind.Array).EnumerateArray().Select((b, i) => (b, i)))
					ReadJoint(bone, Require(bone, "bone", $"extensions.VRM.humanoid.humanBones[{index}].bone", JsonValueKind.String).GetString()!);
			else throw new InvalidDataException("VRM 缺少 extensions.VRMC_vrm 或 extensions.VRM。");
			hasSprings = ext.TryGetProperty("VRMC_springBone", out var spring) && spring.TryGetProperty("springs", out var chains) && chains.GetArrayLength() > 0 ||
				ext.TryGetProperty("VRM", out var legacy) && legacy.TryGetProperty("secondaryAnimation", out var physics) && physics.TryGetProperty("boneGroups", out chains) &&
				chains.EnumerateArray().Any(g => g.TryGetProperty("bones", out var bones) && bones.GetArrayLength() > 0);
			foreach (var group in nodes.EnumerateArray().Where(n => n.TryGetProperty("name", out _)).GroupBy(n => n.GetProperty("name").GetString()))
				if (group.Key is { } key && roles.ContainsKey(key) && group.Count() != 1)
					throw new InvalidDataException($"VRM 人形节点重名：{key}");
		}
		else if (package.Paths.Contains(path + ".meta", StringComparer.OrdinalIgnoreCase))
		{
			var meta = Encoding.UTF8.GetString(package.Read(path + ".meta"));
			foreach (Match match in Regex.Matches(meta, @"(?m)^\s*-\s*boneName:[ \t]*(.+)\r?\n\s*humanName:[ \t]*(.+)$"))
				Add(match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim());
		}
		return roles;
	}

	private static JsonElement HumanBones(JsonElement extension, string name, JsonValueKind kind)
	{
		var path = $"extensions.{name}.humanoid";
		var humanoid = Require(extension, "humanoid", path, JsonValueKind.Object);
		return Require(humanoid, "humanBones", path + ".humanBones", kind);
	}

	private static JsonElement Require(JsonElement parent, string field, string path, JsonValueKind kind)
	{
		if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(field, out var value))
			throw new InvalidDataException($"VRM 缺少字段 {path}。");
		if (value.ValueKind != kind) throw new InvalidDataException($"VRM 字段 {path} 的类型应为 {kind}。");
		return value;
	}

	internal static string? Canonical(string name)
	{
		if (name.StartsWith(SourceRigRecognition.Prefix, StringComparison.Ordinal)) return name;
		var s = name.Split(':')[^1].Trim().ToLowerInvariant();
		if (s.StartsWith("cf_j_", StringComparison.Ordinal))
			return KkRole(s[5..]);
		var side = "";
		if (s.StartsWith("left", StringComparison.Ordinal)) { side = "L_"; s = s[4..]; }
		else if (s.StartsWith("right", StringComparison.Ordinal)) { side = "R_"; s = s[5..]; }
		else if (s.EndsWith("_l", StringComparison.Ordinal) || s.EndsWith(".l", StringComparison.Ordinal)) { side = "L_"; s = s[..^2]; }
		else if (s.EndsWith("_r", StringComparison.Ordinal) || s.EndsWith(".r", StringComparison.Ordinal)) { side = "R_"; s = s[..^2]; }
		s = s.Replace("_", "").Replace(" ", "").Replace("-", "");
		string? role = side.Length == 0 ? s switch
		{
			"hips" or "pelvis" => "Pelvis", "spine" => "Spine", "chest" => "Spine2", "upperchest" => "Spine4",
			"neck" => "Neck1", "head" => "Head1", _ => null
		} : s switch
		{
			"shoulder" or "sholder" or "clavicle" => "Clavicle", "upperarm" or "arm" => "UpperArm",
			"lowerarm" or "forearm" => "Forearm", "hand" or "wrist" => "Hand",
			"upperleg" or "upleg" or "thigh" => "Thigh", "lowerleg" or "calf" or "shin" or "leg" => "Calf",
			"foot" or "ankle" => "Foot", "toes" or "toe" or "toebase" => "Toe0", _ => Finger(s)
		};
		return role is null ? null : SourceRigRecognition.Prefix + side + role;
	}

	private static string? KkRole(string name)
	{
		var side = name.EndsWith("_l", StringComparison.Ordinal) ? "L_" :
			name.EndsWith("_r", StringComparison.Ordinal) ? "R_" : "";
		if (side.Length > 0) name = name[..^2];
		string? role = side.Length == 0 ? name switch
		{
			"hips" => "Pelvis", "spine01" => "Spine", "spine02" => "Spine2",
			"spine03" => "Spine4", "neck" => "Neck1", "head" => "Head1", _ => null
		} : name switch
		{
			"shoulder" => "Clavicle", "arm00" => "UpperArm", "forearm01" => "Forearm",
			"hand" => "Hand", "thigh00" => "Thigh", "leg01" => "Calf", "foot" => "Foot",
			"toes" => "Toe0", _ when name.Length > 2 && name[^2] == '0' => Finger(name[..^2] + name[^1]),
			_ => null
		};
		return role is null ? null : SourceRigRecognition.Prefix + side + role;
	}

	private static string? Finger(string name)
	{
		string[] fingers = ["thumb", "index", "middle", "ring", "little"];
		for (int i = 0; i < fingers.Length; i++)
		{
			string f = fingers[i];
			var segment = name.StartsWith(f, StringComparison.Ordinal) ? name[f.Length..] :
				name.EndsWith(f, StringComparison.Ordinal) ? name[..^f.Length] : null;
			var joint = segment switch { "proximal" or "1" => "", "intermediate" or "2" => "1", "distal" or "3" => "2", _ => null };
			if (joint is not null) return $"Finger{i}{joint}";
		}
		return null;
	}
}
