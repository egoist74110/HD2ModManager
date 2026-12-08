using System.Globalization;
using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2ModAdaptation.PatchReconstruction;
using VpkConversionReport = HD2ModCore.Infrastructure.VpkConversionReport;
using VpkRebuildService = HD2ModCore.Infrastructure.VpkRebuildService;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal sealed record TextureRegression(AlphaResult[] Alpha, RegressionMetric Transparency, RegressionMetric Textures,
	IReadOnlyList<string> Diagnostics);

internal static class RegressionTextures
{
	internal sealed record MaterialOrigin(string Material, string BaseTexture, bool Placeholder, bool Emitted, string Package);
	private sealed record OpacityImage(int Width, int Height, byte[] Pixels, int OpaqueMin, int TransparentMax);

	public static bool IsTextureFailure(string message) =>
		(message.Contains("贴图", StringComparison.Ordinal) || message.Contains("底图", StringComparison.Ordinal) ||
		 message.Contains("texture", StringComparison.OrdinalIgnoreCase) || message.Contains("texconv", StringComparison.OrdinalIgnoreCase) ||
		 message.Contains("图像", StringComparison.Ordinal)) &&
		(message.Contains("缺", StringComparison.Ordinal) || message.Contains("失败", StringComparison.Ordinal) ||
		 message.Contains("无效", StringComparison.Ordinal) || message.Contains("无法", StringComparison.Ordinal) ||
		 message.Contains("超出", StringComparison.Ordinal) || message.Contains("截断", StringComparison.Ordinal) ||
		 message.Contains("failed", StringComparison.OrdinalIgnoreCase));

	public static async Task<TextureRegression> MeasureAsync(RegressionSample sample, ISourceAssetArchive archive,
		SourceCharacter character, string modDirectory, RegressionPatch patch, string? texconv, CancellationToken token)
	{
		var original = archive as EmbeddedCharacterArchive;
		var sourceFiles = VpkRebuildService.FindSourceVpkPaths(modDirectory);
		var switches = VpkImportPlanner.FindComponentSwitches(sourceFiles)
			.Select(item => item.VpkPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var availableSources = (sample.Format == "gma" ? sample.Files : sourceFiles)
			.Where(path => !switches.Contains(path)).ToArray();
		var materialSource = original is null ? SourceMaterialSource.Open(availableSources) : null;
		var scopedSources = availableSources.ToDictionary(path => Path.GetFileName(path),
			path => materialSource?.ScopedTo(path), StringComparer.OrdinalIgnoreCase);
		var encoder = texconv is null ? null : new Bc7Encoder(texconv);
		var reader = new PatchEntryPayloadReader();
		var conversionPath = VpkConversionReport.GetPath(modDirectory);
		using var report = JsonDocument.Parse(File.ReadAllText(conversionPath));
		var origins = ReadOrigins(report.RootElement);
		var textureNames = report.RootElement.GetProperty("patches").EnumerateArray()
			.SelectMany(package => package.GetProperty("textureDetails").EnumerateArray())
			.Where(row => row.GetProperty("emitted").GetBoolean())
			.ToLookup(row => ReadId(row, "texture"), row => row.GetProperty("name").GetString() ?? "");
		var warnings = VpkConversionReport.TryRead(modDirectory)?.Warnings ?? [];
		var diagnostics = character.Model.Diagnostics.Where(item => item.Code.Contains("TEXTURE_RESIZED", StringComparison.Ordinal)).ToArray();
		var details = character.Model.Diagnostics
			.Where(d => d.Code.Contains("TEXTURE_RESIZED", StringComparison.Ordinal) ||
				d.Code is "PMX_TEXTURE_RELOCATED" or "PMX_TEXTURE_MISSING" or "PMX_ZIP_ENCODING" or "PMX_ALPHA_MODE")
			.Select(d => $"{d.Code} · {d.Message}").ToList();
		var failures = warnings.Where(IsTextureFailure).ToHashSet(StringComparer.Ordinal);
		var undiagnosed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var resized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var alpha = new List<AlphaResult>();
		var values = new Dictionary<string, double>();
		var textureCache = new Dictionary<ulong, Hd2TextureAsset>();
		var opacityCache = new Dictionary<(ulong Texture, string Parent, float Threshold, float Scale), OpacityImage>();
		var cutout = VpkConversionReport.TryRead(modDirectory)?.Settings.Cutout;
		var surfacesByMaterial = patch.Surfaces.ToLookup(surface => surface.Material);

		foreach (var materialId in patch.UsedMaterials.Order())
		{
			token.ThrowIfCancellationRequested();
			var rows = origins[materialId].ToArray();
			var emitted = rows.Where(row => row.Emitted).ToArray();
			if (emitted.Length > 0) rows = emitted;
			var matches = rows.GroupBy(row => (VmtDocument.NormalizePath(row.BaseTexture).ToLowerInvariant(), row.Placeholder)).ToArray();
			if (matches.Length != 1)
			{
				alpha.Add(Unavailable($"0x{materialId:x16}", "—", rows.Length == 0
					? "最终材质 ID 在转换报告里找不到源材质" : "最终材质 ID 对应多个源材质或底图"));
				continue;
			}
			var origin = matches[0].OrderBy(row => row.Material, StringComparer.Ordinal).First();
			var stem = Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(origin.BaseTexture));
			if (origin.Placeholder || string.IsNullOrWhiteSpace(stem))
			{
				alpha.Add(Unavailable(origin.Material, stem, origin.Placeholder ? "最终材质使用兜底材质" : "源材质没有可对应的底图"));
				continue;
			}
			try
			{
				var source = original?.ReadOriginalBaseImage(stem);
				var scoped = scopedSources.GetValueOrDefault(origin.Package) ?? materialSource;
				VmtDocument? sourceMaterial = null;
				if (scoped?.TryReadVmt(origin.Material, out var vmtBytes) == true)
					sourceMaterial = VmtDocument.Parse(vmtBytes, scoped.CreateIncludeReader());
				if (source is null && scoped is not null && scoped.TryReadVtf(origin.BaseTexture, out var vtfBytes))
				{
					var vtf = VtfFile.Read(vtfBytes);
					if (vtf.Frames == 1 && vtf.Depth <= 1 && encoder is not null)
						source = new SourceBaseImage(origin.BaseTexture, vtf.Width, vtf.Height,
							encoder.DecodeToRgba(SourceMaterialConverter.BuildSourceDds(vtf)));
				}
				if (source is null)
				{
					alpha.Add(Unavailable(origin.Material, stem, original is null
						? "找不到可逐像素对应的源 VTF，或源 VTF 不是单帧二维图"
						: "源材质使用纯色或缺少原图映射"));
					continue;
				}
				var materialKey = new AssetKey(MaterialDependencyResolver.MaterialTypeId, materialId);
				if (!patch.Entries.TryGetValue(materialKey, out var entry))
					throw new InvalidDataException("最终 patch 缺少生效材质的贴图槽");
				var material = Hd2MaterialAsset.Read((await reader.ReadPayloadAsync(entry, token).ConfigureAwait(false)).TocData);
				var (baseSlot, opacitySlot) = Slots(material);
				if (baseSlot < 0)
				{
					alpha.Add(Unavailable(origin.Material, source.Name, $"无法确认 {material.ParentName} 的底色和透明槽"));
					continue;
				}
				var baseId = material.TextureIds.ElementAtOrDefault(baseSlot);
				var opacityId = material.TextureIds.ElementAtOrDefault(opacitySlot);
				var effectiveId = opacitySlot < 0 ? baseId : opacityId;
				var texture = await ReadTextureAsync(effectiveId).ConfigureAwait(false);
				var isBase = textureNames[effectiveId].Any(name => IsBaseVariant(stem, name));
				var isMask = textureNames[effectiveId].Any(name =>
					name.Equals(stem + "_opacity", StringComparison.OrdinalIgnoreCase) ||
					name.StartsWith(stem + "_opacity_", StringComparison.OrdinalIgnoreCase) ||
					name.StartsWith(stem + "_add_opacity", StringComparison.OrdinalIgnoreCase));
				if (!(opacitySlot < 0 ? isBase : isMask || (opacitySlot == baseSlot && isBase)) ||
					!SameTextureLayout(source.Width, source.Height, texture.Width, texture.Height))
				{
					alpha.Add(Unavailable(origin.Material, source.Name,
						$"生效 {material.ParentName} 贴图 {string.Join(", ", textureNames[effectiveId])} ({texture.Width}×{texture.Height}) " +
						$"与源图 ({source.Width}×{source.Height}) 的 UV 对应无法确认"));
					continue;
				}
				CheckResize(source, texture);
				var image = opacitySlot < 0
					? new OpacityImage(texture.Width, texture.Height, [], 255, 0) // Advanced opaque material ignores albedo alpha.
					: await ReadOpacityAsync(material, opacityId).ConfigureAwait(false);
				var sourceRgba = source.Rgba;
				var sourceMode = "底图 alpha";
				if (sourceMaterial is { WantsAdditive: true })
				{
					sourceRgba = (byte[])sourceRgba.Clone();
					MaterialAppearance.ConvertAdditiveToAlpha(sourceRgba);
					sourceMode = "VMT 加法混合亮度";
				}
				else if (sourceMaterial is { WantsTransparency: false, WantsAlphaToCoverage: false } &&
					(opacitySlot < 0 || sourceMaterial.Value("$alphatest") is not null || sourceMaterial.Value("$translucent") is not null))
				{
					sourceRgba = (byte[])sourceRgba.Clone();
					for (var pixel = 3; pixel < sourceRgba.Length; pixel += 4) sourceRgba[pixel] = 255;
					sourceMode = "VMT 实心，底图 alpha 不参与透明";
				}
				else if (sourceMaterial is { WantsTransparency: false, WantsAlphaToCoverage: false })
					sourceMode = "VMT 无透明声明，按 UV 覆盖的底图 alpha 推断";
				var footprint = sample.Format == "pmx" && diagnostics.Any(item => item.Message.StartsWith(source.Name + "：", StringComparison.Ordinal))
					? PmxFootprint(source.Width, source.Height, image.Width, image.Height) : 1;
				var covered = ReadCoverage(surfacesByMaterial[materialId], source.Width, source.Height);
				if (covered is null)
				{
					alpha.Add(Unavailable(origin.Material, source.Name, "最终材质未取得可栅格化的 UV 范围"));
					continue;
				}
				var measurement = RegressionMetrics.Alpha(origin.Material, source.Name, source.Width, source.Height,
					sourceRgba, image.Width, image.Height, image.Pixels, image.OpaqueMin, image.TransparentMax,
					footprint, covered, source.AlphaFactor) with
				{
					Interpretation = $"生效 UV 内{sourceMode}" +
						(source.AlphaFactor != 1 ? $" × 漫反射 alpha {source.AlphaFactor:P2}" : "") +
						$" → {material.ParentName} / {string.Join(", ", textureNames[effectiveId])}" +
						(footprint > 1 ? $" · PMX 缩图仅统计 {footprint}×{footprint} 内 alpha 端点一致的像素块" : "")
				};
				alpha.Add(measurement);
				var key = $"{origin.Material}/{source.Name}";
				AddRatio($"{key}.opaque", measurement.OpaqueRatio);
				AddRatio($"{key}.transparent", measurement.TransparentRatio);
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or ArgumentException or InvalidOperationException)
			{
				alpha.Add(Unavailable(origin.Material, stem, ex.Message));
				failures.Add($"{origin.Material} · {ex.Message}");
			}
		}
		var unmeasured = alpha.Count(item => item.Reason is not null);
		var alphaStatus = values.Values.Any(ratio => ratio < RegressionMetrics.MinAlphaRatio) ? RegressionStatus.Fail
			: values.Count == 0 || unmeasured > 0 ? RegressionStatus.Unavailable : RegressionStatus.Pass;
		var minOpaque = MinRatio(alpha.Select(item => item.OpaqueRatio));
		var minTransparent = MinRatio(alpha.Select(item => item.TransparentRatio));
		return new([.. alpha],
			new("透明", alphaStatus,
				$"实心 {RegressionReport.Percent(minOpaque)} / 镂空 {RegressionReport.Percent(minTransparent)}，{unmeasured} 项无法计算", values),
			new("贴图", failures.Count > 0 || undiagnosed.Count > 0 ? RegressionStatus.Fail : RegressionStatus.Pass,
				$"{failures.Count} 错误，{diagnostics.Length} 条缩图诊断，{undiagnosed.Count} 次无诊断",
				new() { ["failures"] = failures.Count, ["undiagnosedResizes"] = undiagnosed.Count }),
			[.. details, .. failures]);

		void AddRatio(string key, double? ratio)
		{
			if (ratio is { } value) values[key] = Math.Min(value, values.GetValueOrDefault(key, 1));
		}

		void CheckResize(SourceBaseImage source, Hd2TextureAsset output)
		{
			if (output.Width >= source.Width && output.Height >= source.Height) return;
			if (!resized.Add($"{source.Name}:{output.Width}x{output.Height}")) return;
			var from = $"{source.Width}×{source.Height}";
			var to = $"{output.Width}×{output.Height}";
			if (!diagnostics.Any(item => item.Message.StartsWith(source.Name + "：", StringComparison.Ordinal) &&
				item.Message.Contains($"{from} → {to}", StringComparison.Ordinal)))
			{
				undiagnosed.Add($"{source.Name}:{output.Width}x{output.Height}");
				details.Add($"缩图无诊断 · {source.Name} {from} → {to}");
			}
		}

		async Task<Hd2TextureAsset> ReadTextureAsync(ulong textureId)
		{
			if (textureCache.TryGetValue(textureId, out var texture)) return texture;
			if (textureId == 0 || !patch.Entries.TryGetValue(new(MaterialDependencyResolver.TextureTypeId, textureId), out var entry))
				throw new InvalidDataException($"最终 patch 缺少贴图 0x{textureId:x16}");
			var payload = await reader.ReadPayloadAsync(entry, token).ConfigureAwait(false);
			texture = Hd2TextureAsset.Read(payload.TocData, payload.GpuResourceData);
			if (texture.ArraySize != 1) throw new NotSupportedException("最终贴图不是单张二维图");
			textureCache.Add(textureId, texture);
			return texture;
		}

		async Task<OpacityImage> ReadOpacityAsync(Hd2MaterialAsset material, ulong textureId)
		{
			var threshold = Scalar(material, SourceMaterialConverter.OpacityThresholdVariableId, 0.5f);
			var scale = Scalar(material, SourceMaterialConverter.TranslucentOpacityBaseVariableId, 1f);
			var key = (textureId, material.ParentName, threshold, scale);
			if (opacityCache.TryGetValue(key, out var cached)) return cached;
			var texture = await ReadTextureAsync(textureId).ConfigureAwait(false);
			if (encoder is null) throw new InvalidOperationException("未找到用于回读贴图的 texconv。");
			var rgba = encoder.DecodeToRgba(texture.ToDds());
			var pixels = new byte[checked(texture.Width * texture.Height)];
			var blended = material.ParentName == "translucent";
			var channel = blended || cutout is "alpha" or "alpha-inv" ? 3 : 0;
			var inverted = !blended && cutout is "rgb-inv" or "alpha-inv";
			for (var pixel = 0; pixel < pixels.Length; pixel++)
			{
				var value = rgba[pixel * 4 + channel];
				pixels[pixel] = blended ? (byte)Math.Clamp(Math.Round(value * scale), 0, 255)
					: inverted ? (byte)(255 - value) : value;
			}
			var clip = Math.Clamp((int)Math.Ceiling(threshold * 255), 1, 255);
			var result = blended ? new OpacityImage(texture.Width, texture.Height, pixels, 255, 0)
				: new OpacityImage(texture.Width, texture.Height, pixels, clip, clip - 1);
			opacityCache.Add(key, result);
			return result;
		}
	}

	private static BitArray? ReadCoverage(IEnumerable<RegressionSurface> surfaces, int width, int height)
	{
		var vertices = new List<SourceVertex>();
		var triangles = new List<SourceTriangle>();
		foreach (var surface in surfaces)
		{
			int start = vertices.Count;
			vertices.AddRange(surface.Uvs.Select(uv => new SourceVertex(default, default, uv.U, uv.V, default, default, default)));
			triangles.AddRange(surface.Faces.Select(face => new SourceTriangle(start + face.A, start + face.B, start + face.C, 0)));
		}
		return MaterialAlpha.Cover(width, height, vertices, triangles, topOriginV: true);
	}

	internal static (int Base, int Opacity) Slots(Hd2MaterialAsset material) => material.ParentName switch
	{
		"alphaclip" or "alphaclip+" => (SourceMaterialConverter.AlphaClipBaseColorSlot, SourceMaterialConverter.AlphaClipOpacitySlot),
		"original" => (SourceMaterialConverter.OriginalBaseColorSlot, SourceMaterialConverter.OriginalOpacitySlot),
		"advanced" => (SourceMaterialConverter.AdvancedAlbedoSlot, -1),
		"translucent" => (0, 0),
		_ => (-1, -1)
	};

	internal static float Scalar(Hd2MaterialAsset material, uint id, float fallback) =>
		material.Variables.FirstOrDefault(variable => variable.Id == id)?.Values.FirstOrDefault() ?? fallback;

	private static bool SameTextureLayout(int sourceWidth, int sourceHeight, int width, int height) =>
		Math.Abs(sourceWidth * (double)height - sourceHeight * (double)width) <= Math.Max(sourceWidth, sourceHeight);

	private static bool IsBaseVariant(string stem, string name) => name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) &&
		Regex.IsMatch(name[stem.Length..], @"^(?:_add)?(?:_c[\da-f]{6})?(?:_w[\da-f]{6})?$", RegexOptions.IgnoreCase);

	private static int PmxFootprint(int sourceWidth, int sourceHeight, int width, int height)
	{
		var footprint = 1;
		while (sourceWidth > width || sourceHeight > height)
		{
			sourceWidth = (sourceWidth + 1) / 2;
			sourceHeight = (sourceHeight + 1) / 2;
			footprint *= 2;
		}
		return sourceWidth == width && sourceHeight == height ? footprint : 1;
	}

	private static double? MinRatio(IEnumerable<double?> values) => values.Min();

	private static AlphaResult Unavailable(string material, string texture, string reason) =>
		new(material, texture, 0, 0, 0, 0, 0, 0, 0, 0, reason);

	internal static ILookup<ulong, MaterialOrigin> ReadOrigins(JsonElement report)
	{
		var origins = new List<(ulong Id, MaterialOrigin Origin)>();
		foreach (var patch in report.GetProperty("patches").EnumerateArray())
		{
			foreach (var row in patch.GetProperty("materialDetails").EnumerateArray())
			{
				var parsed = ReadId(row, "material");
				if (parsed == 0) continue;
				origins.Add((parsed, new(row.GetProperty("name").GetString() ?? "",
					row.GetProperty("baseTexture").GetString() ?? "", row.GetProperty("placeholder").GetBoolean(),
					row.GetProperty("emitted").GetBoolean(), Path.GetFileName(patch.GetProperty("vpk").GetString() ?? ""))));
			}
		}
		return origins.ToLookup(item => item.Id, item => item.Origin);
	}

	private static ulong ReadId(JsonElement row, string field)
	{
		var id = row.GetProperty(field).GetString();
		return id is { Length: > 2 } && ulong.TryParse(id.AsSpan(2), NumberStyles.HexNumber,
			CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
	}
}
