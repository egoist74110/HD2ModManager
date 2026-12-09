using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

internal static class IasLegacyRoleCompatibility
{
	// Known hashes keep their verified profiles. For unknown hashes, probe all anchors for the
	// selected profile before staging. Airi defaults to color selection without the legacy preview edits.
	private const string Worker200Hash = "09FAC486139D24B81B2916EBD3A33A073F4A4785EDD4D0D68B8654B3EF2C5752";
	private const string Worker202Hash = "77181BC27AEEEF05B301ADB85FA8ECE3D8FAFF36DDEE32ED96F0D534B1BFF126";
	private const string Module = "hd2mm_legacy_roles";
	internal const string ManifestKey = "Hd2mmIasLegacyRole";
	internal const string AiriGroup = "e15613694193441e88898aba85ec4bef";

	internal enum Adaptation { None, Wendy, Milfy, AiriLegacy, AiriColorChoice }

	internal static Adaptation FindAdaptation(string? group, string? workerHash) =>
		group switch
		{
			"f24765287b544ae3bac28f3c302251f1" => Adaptation.Wendy,
			AiriGroup when workerHash == Worker200Hash => Adaptation.AiriLegacy,
			AiriGroup when workerHash == Worker202Hash => Adaptation.AiriColorChoice,
			AiriGroup => Adaptation.AiriColorChoice,
			"deca3070d87752dc9f291677f680b2c7" when workerHash == Worker200Hash => Adaptation.Milfy,
			_ => Adaptation.None,
		};

	internal sealed record StagedWorker(string Directory, Adaptation Role);

	internal static StagedWorker? Stage(string appDirectory, string? companion, string workspace, Action<string> warn)
	{
		var group = ReadManifestValue(companion, "mod_group.json", "id");
		if (FindAdaptation(group, Worker200Hash) == Adaptation.None) return null;

		var assets = Path.Combine("Assets", "Patch");
		var workerPath = Path.Combine(appDirectory, assets, "Worker.zip");
		FileStream original;
		try { original = File.OpenRead(workerPath); }
		catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
		{
			warn("IAS 旧角色适配已跳过：找不到 Assets/Patch/Worker.zip，将尝试官方原样转换。");
			return null;
		}
		using var worker = original;
		var role = FindAdaptation(group, Convert.ToHexString(SHA256.HashData(worker)));
		if (role == Adaptation.None) return null;
		worker.Position = 0;
		using var source = new ZipArchive(worker, ZipArchiveMode.Read, leaveOpen: true);
		var scripts = Probe(source, role, warn);
		if (scripts is null) return null;

		var root = Path.Combine(workspace, "legacy-role");
		Directory.CreateDirectory(Path.Combine(root, assets));
		using (var adapted = ZipFile.Open(Path.Combine(root, assets, "Worker.zip"), ZipArchiveMode.Create))
		{
			foreach (var entry in source.Entries)
			{
				using var output = adapted.CreateEntry(entry.FullName, CompressionLevel.Fastest).Open();
				if (scripts.TryGetValue(entry.FullName, out var script))
				{
					using var writer = new StreamWriter(output);
					writer.Write(script);
				}
				else
				{
					using var input = entry.Open();
					input.CopyTo(output);
				}
			}
			using var code = Assembly.GetExecutingAssembly().GetManifestResourceStream(Module + ".py")
				?? throw new InvalidOperationException("IAS 旧角色适配脚本缺失。");
			using var module = adapted.CreateEntry(Module + ".py").Open();
			code.CopyTo(module);
		}
		return new(root, role);
	}

	private static Dictionary<string, string>? Probe(ZipArchive archive, Adaptation role, Action<string> warn)
	{
		var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
		var problems = new List<string>();
		foreach (var file in Edits(role).GroupBy(edit => edit.Path))
		{
			var entries = archive.Entries.Where(entry => entry.FullName == file.Key).ToArray();
			if (entries.Length != 1)
			{
				foreach (var edit in file)
					problems.Add($"{file.Key} 的锚点「{edit.Marker.Trim()}」（文件匹配 {entries.Length} 次）");
				continue;
			}

			using var reader = new StreamReader(entries[0].Open());
			var source = reader.ReadToEnd().ReplaceLineEndings("\n");
			var updated = source;
			foreach (var edit in file)
			{
				var offset = source.IndexOf(edit.Marker, StringComparison.Ordinal);
				if (offset < 0 || source.IndexOf(edit.Marker, offset + 1, StringComparison.Ordinal) >= 0)
					problems.Add($"{file.Key} 的锚点「{edit.Marker.Trim()}」（{(offset < 0 ? "缺失" : "重复")}）");
				else
					updated = updated.Replace(edit.Marker, edit.Replacement, StringComparison.Ordinal);
			}
			scripts.Add(file.Key, updated);
		}
		if (archive.GetEntry(Module + ".py") is not null) problems.Add($"压缩包已包含 {Module}.py");
		if (problems.Count == 0) return scripts;
		warn($"IAS 旧角色适配已跳过（{role}）：{string.Join("；", problems)}。将尝试官方原样转换。");
		return null;
	}

	internal static string? ReadManifestValue(string? path, string member, string property)
	{
		if (path is null || !File.Exists(path)) return null;
		try
		{
			using var archive = ZipFile.OpenRead(path);
			var manifest = archive.GetEntry(member);
			if (manifest is null || manifest.Length > 1024 * 1024) return null;
			using var stream = manifest.Open();
			using var document = JsonDocument.Parse(stream);
			return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(property, out var value)
				&& value.ValueKind == JsonValueKind.String ? value.GetString() : null;
		}
		catch (Exception exception) when (exception is InvalidDataException or JsonException)
		{
			// Leave invalid source inputs to the official validation and its diagnostic.
			return null;
		}
	}

	private sealed record Edit(string Path, string Marker, string Replacement);

	private static readonly Edit AiriColors = new("convert.py", "if __name__=='__main__':\n", """
				if __name__=='__main__':
				    from hd2mm_legacy_roles import configure_airi
				    configure_airi(globals())

				""");
	private static readonly Edit WendyLayers = new("converter/material_layers.py", "if slot(previous) >= slot(stem) or not is_material_overlay(units[key], data, materials):", """
				from hd2mm_legacy_roles import is_wendy_patch_override
				                if slot(previous) >= slot(stem) or not (is_material_overlay(units[key], data, materials) or is_wendy_patch_override(previous, stem)):
				""");
	private const string MenuHost = "converter/native_menu_host.py";
	private static readonly Edit MilfyPreview = new(MenuHost, "        donor_count=u(d,u(d,52))", """
				        from hd2mm_legacy_roles import milfy_preview_nodes
				        nodes=milfy_preview_nodes(self,target,d,m,palette,pal,nodes)
				        donor_count=u(d,u(d,52))
				""");
	private static readonly Edit AiriPreviewBase = new(MenuHost, "        base=self.oldnodes+len(self.newnodes)", """
			        from hd2mm_legacy_roles import airi_preview_base
			        base=airi_preview_base(self,target)
			""");
	private static readonly Edit AiriPreviewNames = new(MenuHost, """
			        assert not self.used.intersection(names) and len(names)==len(set(names))
			        self.used.update(names);self.newnodes.extend(names)
			""", """
			        new_names=names[max(0,self.oldnodes+len(self.newnodes)-base):]
			        assert not self.used.intersection(new_names) and len(new_names)==len(set(new_names))
			        self.used.update(new_names);self.newnodes.extend(new_names)
			""");

	private static Edit[] Edits(Adaptation role) => role switch
	{
		Adaptation.Wendy => [WendyLayers],
		Adaptation.Milfy => [MilfyPreview],
		Adaptation.AiriLegacy => [AiriColors, AiriPreviewBase, AiriPreviewNames],
		Adaptation.AiriColorChoice => [AiriColors],
		_ => [],
	};
}
