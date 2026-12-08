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
			if (!root.TryGetProperty("extensions", out var ext) || !root.TryGetProperty("nodes", out var nodes))
				throw new InvalidDataException("VRM 缺少 humanoid 或节点。");
			foreach (var array in new[] { "buffers", "images" })
				if (root.TryGetProperty(array, out var resources) && resources.EnumerateArray().Any(item => item.TryGetProperty("uri", out _)))
					throw new InvalidDataException("VRM 只支持包内嵌的缓冲区与贴图。");
			void ReadJoint(JsonElement binding, string role)
			{
				int index = binding.GetProperty("node").GetInt32();
				if ((uint)index >= nodes.GetArrayLength() || !nodes[index].TryGetProperty("name", out var name))
					throw new InvalidDataException($"VRM 人形骨 {role} 的节点无法匹配。");
				Add(name.GetString()!, role);
			}
			if (ext.TryGetProperty("VRMC_vrm", out var v1))
				foreach (var bone in v1.GetProperty("humanoid").GetProperty("humanBones").EnumerateObject())
				{
					var role = bone.Name.Replace("ThumbProximal", "ThumbIntermediate", StringComparison.Ordinal)
						.Replace("ThumbMetacarpal", "ThumbProximal", StringComparison.Ordinal);
					ReadJoint(bone.Value, role);
				}
			else if (ext.TryGetProperty("VRM", out var v0))
				foreach (var bone in v0.GetProperty("humanoid").GetProperty("humanBones").EnumerateArray()) ReadJoint(bone, bone.GetProperty("bone").GetString()!);
			else throw new InvalidDataException("找不到 VRM 人形映射。");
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

	internal static string? Canonical(string name)
	{
		if (name.StartsWith(SourceRigRecognition.Prefix, StringComparison.Ordinal)) return name;
		var s = name.Split(':')[^1].Trim().ToLowerInvariant();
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
