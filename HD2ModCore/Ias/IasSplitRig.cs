using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2ModCore.Ias;

// SDK single-member exports omit mod_group.json. Rebuild only the envelope, never the rig payload.
internal static class IasSplitRig
{
	private sealed record Member(string Project, string Archive, string[] Files, HashSet<ulong> Units);
	private const string RigRoot = "HD2IndependentRig";

	internal static void Combine(List<IasInputContents> inputs, string stage, CancellationToken token)
	{
		var dirs = inputs.SelectMany(i => i.RigDirectories).ToArray();
		// A bundled archive can also ship a VPK edition. Never consume a separately dropped VPK.
		if (inputs.Any(i => i.Companions.Count != 0 || i.Sources.Count != 0 ||
			i.Vpks.Count != 0 && (i.Main.Count == 0 || i.RigDirectories.Count == 0)))
			throw new InvalidDataException("独立骨架分包请与对应的模型和材质单独拖入，不能混入合并包或源模型。");
		var members = dirs.Select(ReadMember).OrderBy(m => m.Archive, StringComparer.Ordinal).ToArray();
		if (members.Select(m => m.Project).Distinct().Count() != 1 ||
			members.Select(m => m.Archive).Distinct().Count() != members.Length)
			throw new InvalidDataException("骨架来自不同项目或同一装备有多套骨架，请一次拖入同一角色的一组分包。");

		var main = Directory.CreateDirectory(Path.Combine(stage, "main")).FullName;
		var companion = Path.Combine(stage, "companion");
		var owner = CollectPatches(inputs, members, main, token);
		var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var grouped = members.Select(member => new
		{
			project = member.Project, archive = member.Archive,
			files = member.Files.Select(file =>
			{
				token.ThrowIfCancellationRequested();
				var path = RigRoot + "/" + Path.GetFileName(file);
				if (!names.Add(path)) throw new InvalidDataException($"骨架包内有冲突的同名资源：{path}");
				var dest = IasFileTree.Under(companion, path);
				IasFileTree.Copy(file, dest);
				using var stream = File.OpenRead(dest);
				return new { path, sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() };
			}).ToArray()
		}).ToArray();
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(grouped));
		foreach (var file in Directory.EnumerateFiles(main).Order(StringComparer.Ordinal))
		{
			token.ThrowIfCancellationRequested();
			hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file)));
			using var stream = File.OpenRead(file);
			hash.AppendData(SHA256.HashData(stream));
		}
		var id = Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, 16)).ToLowerInvariant();
		var name = Path.GetFileNameWithoutExtension(Path.TrimEndingDirectorySeparator(owner));
		File.WriteAllBytes(Path.Combine(companion, "mod_group.json"),
			JsonSerializer.SerializeToUtf8Bytes(new { id, name, members = grouped }));
		// Keep every origin in the direct import so the transaction rechecks every source.
		for (int i = 0; i < inputs.Count; i++)
			inputs[i] = inputs[i] with { Main = i == 0 ? [main] : [], Companions = i == 0 ? [companion] : [],
				HasNamedMain = true, HasExplicitMain = true, RigDirectories = [] };
	}

	private static Member ReadMember(string dir)
	{
		var files = Directory.EnumerateFiles(dir, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint,
			IgnoreInaccessible = false }).Order(StringComparer.Ordinal).ToArray();
		var identities = new HashSet<(string Project, string Archive)>();
		var units = new HashSet<ulong>();
		var archives = new HashSet<string>();
		foreach (var file in files)
		{
			var name = Path.GetFileName(file);
			var match = Regex.Match(name, @"^([0-9a-f]{32})\.([0-9a-f]{16})\.rigbin$");
			if (match.Success) identities.Add((match.Groups[1].Value, match.Groups[2].Value));
			if (name.EndsWith(".hd2shared", StringComparison.Ordinal))
			{
				// Official SDK shared member header: <8s6I64sQQ32sI>.
				using var stream = File.OpenRead(file);
				Span<byte> h = new byte[148];
				stream.ReadExactly(h);
				if (!h[..8].SequenceEqual("HD2SHR1\0"u8) || BinaryPrimitives.ReadUInt32LittleEndian(h[8..]) is < 1 or > 3 ||
					BinaryPrimitives.ReadUInt32LittleEndian(h[12..]) != h.Length ||
					BinaryPrimitives.ReadUInt32LittleEndian(h[16..]) != stream.Length)
					throw new InvalidDataException($"共享骨架头无效：{name}");
				var project = Encoding.ASCII.GetString(h[32..96]).TrimEnd('\0');
				if (!Regex.IsMatch(project, "^[0-9a-f]{32}$")) throw new InvalidDataException("共享骨架项目标识无效。");
				identities.Add((project, BinaryPrimitives.ReadUInt64LittleEndian(h[96..]).ToString("x16")));
			}
			if (!name.EndsWith(".isolation.ini", StringComparison.Ordinal) && !name.EndsWith(".difference.ini", StringComparison.Ordinal)) continue;
			foreach (var line in File.ReadLines(file))
			{
				var field = line.Split('=', 2, StringSplitOptions.TrimEntries);
				if (field.Length != 2) continue;
				var values = field[1].Split(',', StringSplitOptions.TrimEntries);
				if (field[0] == "archive") archives.Add(Id(0).ToString("x16"));
				if (field[0] == "unit") units.Add(Id(1));
				if (field[0] is "body_option" or "helmet_option") units.Add(Id(3));
				if (field[0] == "free_route")
				{
					units.Add(Id(3));
					units.Add(Id(4));
				}

				ulong Id(int index)
				{
					if (index < values.Length)
					{
						var value = values[index];
						if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
						if (ulong.TryParse(value, System.Globalization.NumberStyles.HexNumber,
							System.Globalization.CultureInfo.InvariantCulture, out var id)) return id;
					}
					throw new InvalidDataException($"独立骨架的 {field[0]} 路由无效：{name}");
				}
			}
		}
		if (identities.Count != 1 || units.Count == 0 || !archives.SetEquals([identities.Single().Archive]) ||
			!files.Any(f => f.EndsWith(".rigbin", StringComparison.Ordinal)))
			throw new InvalidDataException("无法确认独立骨架的归档与模型路由，请检查配套文件是否完整。");
		var identity = identities.Single();
		return new(identity.Project, identity.Archive, files, units);
	}

	private static string CollectPatches(List<IasInputContents> inputs, Member[] members, string main, CancellationToken token)
	{
		var scanner = new PatchTocScanner();
		var reader = new UnitMaterialReferenceReader();
		var materialReader = new StingrayMaterialReferenceReader();
		var used = new HashSet<ulong>();
		var textureRefs = new Dictionary<ulong, IReadOnlyList<ulong>>();
		var found = members.ToDictionary(m => m.Archive, _ => new HashSet<ulong>());
		var layers = new List<(string Path, HashSet<ulong> Materials, HashSet<ulong> Textures)>();
		string? owner = null;
		foreach (var input in inputs)
		foreach (var root in input.Main)
		foreach (var path in Directory.EnumerateFiles(root, "*", IasPackageDetector.SafeEnumeration).Where(IasPackageDetector.IsPatchPayload))
		{
			token.ThrowIfCancellationRequested();
			var archive = Path.GetFileName(path)[..16].ToLowerInvariant();
			var data = File.ReadAllBytes(path);
			var materials = new HashSet<ulong>();
			var images = new HashSet<ulong>();
			bool model = false;
			foreach (var e in scanner.ScanEntries(data, path))
			{
				var body = data.AsSpan(checked((int)e.TocDataOffset), checked((int)e.TocDataSize));
				var key = e.AssetKey;
				switch (key.TypeId)
				{
					case PatchUnitMeshReader.UnitTypeId:
						if (!found.TryGetValue(archive, out var seen) || !seen.Add(key.FileId))
							throw new InvalidDataException($"模型缺少配套骨架或有重复的部件：{archive} / {key.FileId:x16}");
						model = true;
						owner ??= input.PatchOrigins.GetValueOrDefault(root, input.OriginalPath);
						used.UnionWith(reader.ReadBindings(body).Select(b => b.MaterialId));
						break;
					case MaterialDependencyResolver.MaterialTypeId:
						materials.Add(key.FileId);
						if (!textureRefs.TryAdd(key.FileId, materialReader.ReadTextureIds(body)))
							throw new InvalidDataException($"材质分包存在重复材质，无法确定应用顺序：{key.FileId:x16}");
						break;
					case MaterialDependencyResolver.TextureTypeId: images.Add(key.FileId); break;
					case 0xad9c6d9ed1e5e77aUL: break; // package
					default: throw new InvalidDataException($"分包包含无法确认归属的资源：{key.TypeId:x16}");
				}
			}
			if (!model) layers.Add((path, materials, images));
			foreach (var suffix in new[] { "", ".gpu_resources", ".stream" })
			{
				if (!File.Exists(path + suffix)) continue;
				var dst = Path.Combine(main, Path.GetFileName(path) + suffix);
				if (File.Exists(dst)) throw new InvalidDataException($"独立分包内有重名补丁：{Path.GetFileName(dst)}");
				IasFileTree.Copy(path + suffix, dst);
			}
		}
		if (owner is null) throw new InvalidDataException(IasPackageDetector.MissingMainHint);
		foreach (var member in members)
			if (!member.Units.IsSubsetOf(found[member.Archive]))
				throw new InvalidDataException($"模型与独立骨架或差分不匹配：{member.Archive}");
		var textures = textureRefs.Where(p => used.Contains(p.Key)).SelectMany(p => p.Value).ToHashSet();
		foreach (var layer in layers)
			if (!layer.Materials.Overlaps(used) && !(layer.Materials.Count == 0 && layer.Textures.Overlaps(textures)))
				throw new InvalidDataException($"无法确认材质分包与模型的关联：{Path.GetFileName(layer.Path)}");
		return owner;
	}
}
