using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

internal static class IasLegacyRoleCompatibility
{
	// The hooks below target the worker shipped by the public 2.0.0 installer.
	// Later workers run unmodified until their conversion behavior is verified.
	private const string VerifiedWorkerHash = "09FAC486139D24B81B2916EBD3A33A073F4A4785EDD4D0D68B8654B3EF2C5752";
	private const string Module = "hd2mm_legacy_roles";
	internal const string ManifestKey = "Hd2mmIasLegacyRole";
	internal const string AiriGroup = "e15613694193441e88898aba85ec4bef";

	internal static string? Stage(string appDirectory, string? companion, string workspace)
	{
		var role = ReadManifestValue(companion, "mod_group.json", "id") switch
		{
			"f24765287b544ae3bac28f3c302251f1" => "wendy",
			AiriGroup => "airi",
			"deca3070d87752dc9f291677f680b2c7" => "milfy",
			_ => null
		};
		if (role is null) return null;

		var assets = Path.Combine("Assets", "Patch");
		using var original = File.OpenRead(Path.Combine(appDirectory, assets, "Worker.zip"));
		if (!Convert.ToHexString(SHA256.HashData(original)).Equals(VerifiedWorkerHash, StringComparison.Ordinal)) return null;
		original.Position = 0;
		var root = Path.Combine(workspace, "legacy-role");
		Directory.CreateDirectory(Path.Combine(root, assets));
		using var source = new ZipArchive(original, ZipArchiveMode.Read);
		using var adapted = ZipFile.Open(Path.Combine(root, assets, "Worker.zip"), ZipArchiveMode.Create);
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
		return root;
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

	private static string Adapt(string path, string source, string role)
	{
		if (path == "convert.py" && role == "airi")
			return ReplaceOnce(source, "if __name__=='__main__':\n", """
				if __name__=='__main__':
				    from hd2mm_legacy_roles import configure_airi
				    configure_airi(globals())

				""");
		if (path == "converter/material_layers.py" && role == "wendy")
			return ReplaceOnce(source, "if slot(previous) >= slot(stem) or not is_material_overlay(units[key], data, materials):", """
				from hd2mm_legacy_roles import is_wendy_patch_override
				                if slot(previous) >= slot(stem) or not (is_material_overlay(units[key], data, materials) or is_wendy_patch_override(previous, stem)):
				""");
		if (path != "converter/native_menu_host.py" || role == "wendy") return source;

		if (role == "milfy")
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
