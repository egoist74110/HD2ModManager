#if WINDOWS
using System.IO.Compression;
using System.Text.Json;
using HD2GameItemAssets;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.VpkConversion;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;
using Xunit;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

public sealed class IasPatchVisibility(ITestOutputHelper output)
{
	private sealed class LocalFactAttribute : FactAttribute
	{
		public LocalFactAttribute()
		{
			if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HD2_IAS_VISIBILITY")))
				Skip = "设置 HD2_IAS_VISIBILITY 指向本地成品对照清单。";
		}
	}

	private sealed record Fixture(string Official, string Companion, bool Disappeared);

	[LocalFact]
	public async Task PublishedControls()
	{
		var path = Environment.GetEnvironmentVariable("HD2_IAS_VISIBILITY")!;
		var fixtures = JsonSerializer.Deserialize<Fixture[]>(File.ReadAllText(path), JsonSerializerOptions.Web)!;
		Assert.Contains(fixtures, item => !item.Disappeared);
		Assert.Contains(fixtures, item => item.Disappeared);
		foreach (var item in fixtures)
		{
			var failures = await InspectAsync(item.Official, item.Companion, output.WriteLine, default);
			if (item.Disappeared)
			{
				Assert.Contains(failures, f => f.Contains("整段消失") && f.Contains("Helmet_") && f.Contains("三角形=11301"));
				Assert.Contains(failures, f => f.Contains("整段消失") && f.Contains("Torso_"));
			}
			else Assert.Empty(failures);
		}
	}

	internal static async Task CheckRepiAsync(string officialZip, string companionZip, Action<string> log, CancellationToken token,
		string? sdk = null)
	{
		var failures = await InspectAsync(officialZip, companionZip, log, token, sdk);
		Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
	}

	private static (ulong[] On, ulong[] Off, Dictionary<ulong, ulong> Native, Dictionary<ulong, string> Head) Choices(string companionZip)
	{
		using var zip = ZipFile.OpenRead(companionZip);
		var rows = zip.Entries.Where(e => e.Name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)).SelectMany(e =>
		{
			using var reader = new StreamReader(e.Open());
			return reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries);
		}).Select(line => line.Split('=', 2)).Where(pair => pair.Length == 2)
			.ToLookup(pair => pair[0], pair => pair[1].Split(',', StringSplitOptions.TrimEntries));
		static ulong Id(string value) => Convert.ToUInt64(value, 16);
		var defaults = rows["unit"].Select(row => Id(row[1])).ToArray();
		Dictionary<ulong, ulong> switches;
		var grouped = rows["body_base_group"].Any();
		if (grouped)
		{
			var on = rows["body_base_group"].Single()[0];
			Assert.Contains(rows["body_base_group_display_name"], r => r[0] == on && r[1] == "夹克（开）");
			var off = rows["body_group_display_name"].Single(r => r[1] == "夹克（关）")[0];
			switches = rows["body_group_member"].Where(r => r[0] == off)
				.Select(r => rows["body_option"].Single(o => o[0] == r[1] && o[1] == r[2]))
				.ToDictionary(o => Id(o[2]), o => Id(o[3]));
		}
		else
		{
			var arm = Assert.Single(rows["free_part"], r => r[1] == "LeftArm");
			var off = Assert.Single(rows["free_option_display_name"], r => r[0] == arm[0] && r[2] == "关");
			Assert.NotEqual(arm[2], off[1]);
			switches = rows["free_route"].Where(r => r[0] == arm[0] && r[1] == off[1])
				.ToDictionary(r => Id(r[3]), r => Id(r[4]));
		}
		Assert.Equal(2, switches.Count);
		Assert.All(switches.Keys, id => Assert.Contains(id, defaults));
		var native = rows["unit"].ToDictionary(row => Id(row[1]), row => Id(row[0]));
		foreach (var (original, alternate) in switches) native.Add(alternate, native[original]);
		// Both generations route all head alternatives through a single part.
		var head = Assert.Single(rows["free_part"], p => p[1] == "Head");
		var labels = rows["free_option_display_name"].Where(p => p[0] == head[0]).ToDictionary(p => p[1], p => p[2]);
		if (grouped)
		{
			Assert.Equal("基础组", labels[head[2]]);
			Assert.Equal(new[] { "基础组", "兽耳（关）", "发带右（关）", "发带左（关）", "鱼发夹（关）" }.Order(), labels.Values.Order());
		}
		else
		{
			Assert.Equal("默认", labels[head[2]]);
			Assert.Equal(7, labels.Count);
			for (int i = 1; i <= 4; i++) Assert.Contains($"faceeffect · fe{i}", labels.Values);
			Assert.Contains("头部（关）", labels.Values);
			Assert.Contains(labels.Values, value => value.Contains("兽耳") && value.Contains("鱼发夹"));
		}
		var routes = rows["free_route"].Where(p => p[0] == head[0]).ToDictionary(p => p[1]);
		Assert.Equal(labels.Keys.Order(), routes.Keys.Order());
		var baseHead = Id(routes[head[2]][4]);
		Assert.Contains(baseHead, defaults);
		var alternatives = new Dictionary<ulong, string>();
		foreach (var (key, route) in routes)
		{
			Assert.Equal(baseHead, Id(route[3]));
			Assert.Equal(native[baseHead], Id(route[2]));
			if (key == head[2]) continue;
			var target = Id(route[4]);
			native.Add(target, native[baseHead]);
			alternatives.Add(target, labels[key]);
		}
		return (defaults, defaults.Select(id => switches.GetValueOrDefault(id, id)).ToArray(), native, alternatives);
	}

	private sealed record Draw(string Part, ulong Material, int Triangles, int Visible, int Covered);

	private static async Task<List<string>> InspectAsync(string officialZip, string companionZip, Action<string> log, CancellationToken token,
		string? sdk = null)
	{
		var (on, off, native, headOptions) = Choices(companionZip);
		var catalog = sdk is null ? null : IasAssets.ReadPartCatalog(new IasPackagingDependencies("", sdk, null).PartCatalog);
		var root = Directory.CreateTempSubdirectory();
		try
		{
			ZipFile.ExtractToDirectory(officialZip, root.FullName);
			using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "manifest.json")));
			var guid = doc.RootElement.GetProperty("Guid").GetGuid();
			var folder = doc.RootElement.GetProperty("Options").EnumerateArray().Single().GetProperty("Include").EnumerateArray().Single().GetString();
			Assert.Equal("Addon", folder);
			var scanner = new PatchTocScanner();
			var entries = new Dictionary<AssetKey, PatchTocEntry>();
			foreach (var file in Directory.GetFiles(Path.Combine(root.FullName, "Addon"), "*.patch_*")
				.Where(f => int.TryParse(Path.GetExtension(f).AsSpan(7), out _)).OrderBy(f => int.Parse(Path.GetExtension(f).AsSpan(7))))
				foreach (var entry in await scanner.ScanEntriesAsync(file, token))
					entries[entry.AssetKey] = entry;
			var reader = new PatchEntryPayloadReader();
			ValueTask<PatchEntryPayload> Read(ulong type, ulong id) =>
				entries.TryGetValue(new(type, id), out var entry) ? reader.ReadPayloadAsync(entry, token)
					: throw new InvalidDataException($"未验证：缺少 {type:x16}/{id:x16}。");
			var templates = Hd2MaterialTemplateLibrary.Locate();
			var masks = new Dictionary<ulong, (int W, int H, byte[] Pixels)>();
			var results = new Dictionary<ulong, List<Draw>>();
			var failures = new List<string>();
			log($"成品 {officialZip}，配套 {companionZip}");
			foreach (var original in on.Union(off).Concat(headOptions.Keys))
			{
				var unit = StingrayHash.Murmur64A($"mods/ias_port/ias_{guid:N}/{PatchUnitMeshReader.UnitTypeId:x16}/{original:x16}");
				var data = await Read(PatchUnitMeshReader.UnitTypeId, unit);
				var model = new UnitMeshReader().Read(data.TocData, data.GpuResourceData);
				var state = headOptions.GetValueOrDefault(original) ?? (on.Contains(original) ? off.Contains(original) ? "共用" : "夹克开" : "夹克关");
				var draws = results[original] = [];
				foreach (var mesh in model.RawMeshData.Where(m => m.LodIndex <= 0 && model.Meshes[m.MeshInfoIndex].SemanticInfo.IsVisualMesh))
				foreach (var section in mesh.Sections.Where(s => s.Triangles.Count > 0))
				{
					if (mesh.Triangles.Count == 1 && mesh.Vertices.Count is 1 or 3 &&
						mesh.Vertices.All(v => v.Components.Single(c => c.Type == 0).FloatValues.Take(3).All(x => Math.Abs(x) <= 0.00011f)))
						continue; // CanonicalPlaceholderMinifier
					var part = model.Meshes[mesh.MeshInfoIndex].SemanticInfo.Name;
					if (catalog is not null)
					{
						// The game can omit a semantic mesh name. The companion still binds the native part.
						var slots = catalog.Where(p => p.Value.Contains(native[original]))
							.Select(p => p.Key switch { "Head" => "Helmet", "Hips" => "Hip", "Torso_Armor" => "Torso", _ => p.Key })
							.Where(s => s is "Helmet" or "Hip" or "Torso" or "LeftArm" or "RightArm" or "LeftLeg" or "RightLeg")
							.Distinct().ToArray();
						part = Assert.Single(slots) + "_";
					}
					var id = model.Materials.Single(m => m.SectionId == section.MaterialSlotId).MaterialId;
					var mat = Hd2MaterialAsset.Read((await Read(MaterialDependencyResolver.MaterialTypeId, id)).TocData);
					var context = $"{state} Unit={unit:x16} {part} 三角形={section.Triangles.Count} 材质={id:x16} {mat.ParentName}";
					if (mat.ParentName is not ("advanced" or "alphaclip" or "alphaclip+"))
						throw new InvalidDataException($"未验证：{context}");
					var advanced = mat.ParentName == "advanced";
					var template = templates.Load(mat.ParentName);
					var mask = Texture(advanced ? SourceMaterialConverter.AdvancedOpacitySlot : SourceMaterialConverter.AlphaClipOpacitySlot);
					var color = Texture(advanced ? SourceMaterialConverter.AdvancedAlbedoSlot : SourceMaterialConverter.AlphaClipBaseColorSlot);
					context += $" 底色={color:x16} 遮罩={mask:x16}";
					Assert.True(entries.ContainsKey(new(MaterialDependencyResolver.TextureTypeId, color)), $"未验证：缺少底色 {context}");
					int visible = 1, covered = 1;
					if (advanced)
					{
						// Stock SclarFieldOpacity is a 1×1 R8 scalar. Custom fields need independent interpretation.
						if (mask != template.TextureIds[SourceMaterialConverter.AdvancedOpacitySlot] ||
							entries.ContainsKey(new(MaterialDependencyResolver.TextureTypeId, mask)))
							throw new InvalidDataException($"未验证：自定义标量 {context}");
					}
					else
					{
						if (!masks.TryGetValue(mask, out var image))
						{
							var tex = await Read(MaterialDependencyResolver.TextureTypeId, mask);
							var asset = Hd2TextureAsset.Read(tex.TocData, tex.GpuResourceData);
							var decoder = new Bc7Encoder(Bc7Encoder.Locate() ?? throw new InvalidDataException("未验证：缺少 texconv"));
							image = masks[mask] = (asset.Width, asset.Height, decoder.DecodeToRgba(asset.ToDds()));
						}
						var threshold = mat.Variables.Single(v => v.Id == SourceMaterialConverter.OpacityThresholdVariableId).Values.Single();
						var vertices = mesh.Vertices.Select(v =>
						{
							var uv = v.Components.Single(c => c.Type == 4 && c.Index == 0).FloatValues;
							return new SourceVertex(default, default, uv[0], uv[1], default, default, default);
						}).ToArray();
						var tris = section.Triangles.Select(t => new SourceTriangle((int)t.A, (int)t.B, (int)t.C, 0));
						(visible, covered) = Measure(image.Pixels, image.W, image.H, threshold, vertices, tris);
						context += $" 阈值={threshold} 可见={visible}/{covered}";
					}
					log(context);
					draws.Add(new(part, id, section.Triangles.Count, visible, covered));
					// The two explicitly hidden source sections use the converter’s all-zero shared nodraw texture.
					var hidden = (part.StartsWith("Helmet_", StringComparison.Ordinal) && section.Triangles.Count == 2 ||
						part.StartsWith("Torso_", StringComparison.Ordinal) && section.Triangles.Count == 340);
					if (hidden)
					{
						if (visible != 0 || mask != color) failures.Add($"隐藏部件异常 {context}");
					}
					else if (visible == 0) failures.Add($"整段消失 {context}");

					ulong Texture(int slot) => mat.TextureIds[mat.TextureKeys.Select((key, index) => (key, index))
						.Single(pair => pair.key == template.TextureKeys[slot]).index];
				}
			}
			foreach (var (id, label) in headOptions)
				if (!results[id].Any(d => d.Visible > 0 && d.Part.StartsWith("Helmet_", StringComparison.Ordinal)))
					failures.Add($"{label} 头部缺失或不可见");
			foreach (var (active, label) in new[] { (on, "夹克开"), (off, "夹克关") })
			{
				var selected = active.SelectMany(id => results[id]).ToArray();
				foreach (var slot in new[] { "Torso", "Hip", "LeftArm", "RightArm", "LeftLeg", "RightLeg", "Helmet" })
					if (!selected.Any(d => d.Part.StartsWith(slot + "_", StringComparison.Ordinal) && d.Visible > 0))
						failures.Add($"{label} {slot} 缺失或不可见");
				// Triangle counts identify the source draws in this pinned regression fixture only.
				var head = selected.Where(d => d.Part.StartsWith("Helmet_", StringComparison.Ordinal)).ToArray();
				if (!head.Any(d => d.Triangles == 11301 && d.Visible > 0)) failures.Add($"{label} 头发缺失或不可见");
				if (!head.Any(d => d.Triangles == 320 && d.Visible > 0 && d.Visible < d.Covered))
					failures.Add($"{label} 眼部镂空缺失或填实");
			}
			foreach (var (a, b) in on.Zip(off).Where(pair => pair.First != pair.Second))
			{
				var arm = Assert.Single(results[b]);
				Assert.Equal(6552, arm.Triangles);
				Assert.Contains(arm, results[a]);
				Assert.Equal(new[] { 148, 9512 }, results[a].Except([arm]).Select(d => d.Triangles).Order());
			}
			Assert.Equal(2, on.Except(off).Count());
			foreach (var failure in failures) log(failure);
			return failures;
		}
		finally { root.Delete(true); }
	}

	[Theory]
	[InlineData(0, 0, 0)]
	[InlineData(0, 255, 1)]
	[InlineData(255, 255, 2)]
	public void SamplesOnlyDrawnTexelsInUnitRowOrder(byte a, byte b, int expected)
	{
		// Unrelated bottom row is opaque. Red carries the mask, not alpha.
		byte[] rgba = [a, 0, 0, 255, b, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255];
		SourceVertex[] vertices = [default, default(SourceVertex) with { U = 1 }, default(SourceVertex) with { V = .2f }];
		Assert.Equal((expected, 2), Measure(rgba, 2, 2, .5f, vertices, [new(0, 1, 2, 0)]));
	}

	private static (int Visible, int Covered) Measure(byte[] pixels, int width, int height, float threshold,
		SourceVertex[] vertices, IEnumerable<SourceTriangle> triangles)
	{
		// Unit UV0 is already in texture row order. Cover converts this back to bottom-origin before rasterizing.
		var coverage = MaterialAlpha.Cover(width, height, vertices, triangles, topOriginV: true)
			?? throw new InvalidDataException("未验证：无法计算 UV 覆盖");
		Assert.Equal(checked(width * height * 4), pixels.Length);
		int visible = 0, total = 0;
		for (int i = 0; i < coverage.Length; i++)
		{
			if (!coverage[i]) continue;
			total++;
			if (pixels[i * 4] >= threshold * 255) visible++;
		}
		Assert.True(total > 0);
		return (visible, total);
	}
}
#endif
