using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

internal static class IasLegacyRoleCompatibility
{
	// The 2.0.2 worker can build Airi's previews itself. Its material selector still needs to
	// distinguish the required base material from the optional texture overlays.
	private const string Worker200Hash = "09FAC486139D24B81B2916EBD3A33A073F4A4785EDD4D0D68B8654B3EF2C5752";
	private const string Worker202Hash = "77181BC27AEEEF05B301ADB85FA8ECE3D8FAFF36DDEE32ED96F0D534B1BFF126";
	private const string Module = "hd2mm_legacy_roles";
	internal const string ManifestKey = "Hd2mmIasLegacyRole";
	internal const string AiriGroup = "e15613694193441e88898aba85ec4bef";

	internal enum Adaptation { None, Wendy, Milfy, AiriLegacy, AiriColorChoice }

	internal static Adaptation FindAdaptation(string appDirectory, string? companion) =>
		ReadManifestValue(companion, "mod_group.json", "id") switch
		{
			"f24765287b544ae3bac28f3c302251f1" => Adaptation.Wendy,
			AiriGroup => ReadWorkerHash(appDirectory) switch
			{
				Worker200Hash => Adaptation.AiriLegacy,
				Worker202Hash => Adaptation.AiriColorChoice,
				_ => Adaptation.None,
			},
			"deca3070d87752dc9f291677f680b2c7" when ReadWorkerHash(appDirectory) == Worker200Hash => Adaptation.Milfy,
			_ => Adaptation.None,
		};

	internal static string? Stage(string appDirectory, Adaptation role, string workspace)
	{
		if (role == Adaptation.None) return null;

		var assets = Path.Combine("Assets", "Patch");
		var root = Path.Combine(workspace, "legacy-role");
		try
		{
			Directory.CreateDirectory(Path.Combine(root, assets));
			using var original = File.OpenRead(Path.Combine(appDirectory, assets, "Worker.zip"));
			using var source = new ZipArchive(original, ZipArchiveMode.Read);
			using (var adapted = ZipFile.Open(Path.Combine(root, assets, "Worker.zip"), ZipArchiveMode.Create))
			{
				foreach (var entry in source.Entries)
				{
					using var input = entry.Open();
					using var output = adapted.CreateEntry(entry.FullName, CompressionLevel.Fastest).Open();
					if (entry.FullName is "convert.py" or "converter/native_menu_host.py" or "converter/material_layers.py")
					{
						using var reader = new StreamReader(input);
						using var writer = new StreamWriter(output);
						writer.Write(Adapt(entry.FullName, reader.ReadToEnd().ReplaceLineEndings("\n"), role));
					}
					else input.CopyTo(output);
				}
				using var code = Assembly.GetExecutingAssembly().GetManifestResourceStream(Module + ".py")
					?? throw new InvalidOperationException("IAS 旧角色适配脚本缺失。");
				using var module = adapted.CreateEntry(Module + ".py").Open();
				code.CopyTo(module);
			}
			return root;
		}
		catch (InvalidDataException) when (role == Adaptation.Wendy)
		{
			// 官方转换器里要放宽的那处检查已经改了：不适配，按官方原样转换，由官方给出结果或原因。
			Directory.Delete(root, recursive: true);
			return null;
		}
	}

	internal static bool IsVerifiedAiriWorker(string appDirectory) => ReadWorkerHash(appDirectory) is Worker200Hash or Worker202Hash;

	private static string? ReadWorkerHash(string appDirectory)
	{
		var path = Path.Combine(appDirectory, "Assets", "Patch", "Worker.zip");
		if (!File.Exists(path)) return null;
		using var stream = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(stream));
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

	private static string Adapt(string path, string source, Adaptation role)
	{
		if (path == "convert.py" && role is Adaptation.AiriLegacy or Adaptation.AiriColorChoice)
			return ReplaceOnce(source, "if __name__=='__main__':\n", """
				if __name__=='__main__':
				    from hd2mm_legacy_roles import configure_airi
				    configure_airi(globals())

				""");
		if (path == "converter/material_layers.py" && role == Adaptation.Wendy)
			return ReplaceOnce(source, "if slot(previous) >= slot(stem) or not is_material_overlay(units[key], data, materials):", """
				from hd2mm_legacy_roles import is_wendy_patch_override
				                if slot(previous) >= slot(stem) or not (is_material_overlay(units[key], data, materials) or is_wendy_patch_override(previous, stem)):
				""");
		if (path != "converter/native_menu_host.py" || role is Adaptation.Wendy or Adaptation.AiriColorChoice) return source;

		if (role == Adaptation.Milfy)
			return ReplaceOnce(source, "        donor_count=u(d,u(d,52))", """
				        from hd2mm_legacy_roles import milfy_preview_nodes
				        nodes=milfy_preview_nodes(self,target,d,m,palette,pal,nodes)
				        donor_count=u(d,u(d,52))
				""");

		source = ReplaceOnce(source, "        base=self.oldnodes+len(self.newnodes)", """
			        from hd2mm_legacy_roles import airi_preview_base
			        base=airi_preview_base(self,target)
			""");
		return ReplaceOnce(source, """
			        assert not self.used.intersection(names) and len(names)==len(set(names))
			        self.used.update(names);self.newnodes.extend(names)
			""", """
			        new_names=names[max(0,self.oldnodes+len(self.newnodes)-base):]
			        assert not self.used.intersection(new_names) and len(new_names)==len(set(new_names))
			        self.used.update(new_names);self.newnodes.extend(new_names)
			""");
	}

	private static string ReplaceOnce(string source, string marker, string replacement)
	{
		var offset = source.IndexOf(marker, StringComparison.Ordinal);
		if (offset < 0 || source.IndexOf(marker, offset + marker.Length, StringComparison.Ordinal) >= 0)
			throw new InvalidDataException("IAS 2.0 旧角色适配的转换入口已改变。");
		return string.Concat(source.AsSpan(0, offset), replacement, source.AsSpan(offset + marker.Length));
	}
}
