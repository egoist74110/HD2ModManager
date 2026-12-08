using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HD2ModCli.Regression;

/// <param name="Unsupported">非空时表示该样本的格式当前转换器还不支持：报告里显示原因并跳过，不读取文件。</param>
internal sealed record RegressionSample(string Id, string Format, string[] Files, string? Unsupported = null, string? Entry = null);

internal sealed record RegressionManifest(int Version, string Root, RegressionSample[] Samples)
{
	public const string DefaultPath = @"D:\HD2Samples\samples.local.json";

	public static RegressionSample[] Read(string path, string? only)
	{
		var json = File.ReadAllText(path);
		RegressionManifest? manifest;
		try
		{
			manifest = JsonSerializer.Deserialize<RegressionManifest>(json, RegressionReport.Json);
			if (manifest?.Root?.Any(char.IsControl) == true ||
				manifest?.Samples?.Any(sample => sample?.Files?.Any(file => file?.Any(char.IsControl) == true) == true) == true)
				throw new JsonException("Windows 路径中出现了控制字符。");
		}
		catch (JsonException)
		{
			// The local v1 manifest was written with literal Windows separators. Repair only
			// root/files string values, including paths where \n would otherwise become a newline.
			var repaired = Regex.Replace(json, """("root"\s*:\s*)("\s*[^"]*")|("files"\s*:\s*\[)([^\]]*\])""", match =>
				match.Groups[1].Success
					? match.Groups[1].Value + QuotePath(match.Groups[2].Value)
					: match.Groups[3].Value + Regex.Replace(match.Groups[4].Value, "\"[^\"]*\"", file => QuotePath(file.Value)));
			manifest = JsonSerializer.Deserialize<RegressionManifest>(repaired, RegressionReport.Json);
		}

		if (manifest is not { Version: 1, Samples.Length: > 0 } || string.IsNullOrWhiteSpace(manifest.Root))
			throw new InvalidDataException("清单需要 version: 1、root 和非空 samples。");
		var root = Path.GetFullPath(manifest.Root, Path.GetDirectoryName(Path.GetFullPath(path))!);
		var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var samples = new List<RegressionSample>();
		foreach (var sample in manifest.Samples)
		{
			if (sample is not null && !string.IsNullOrWhiteSpace(sample.Unsupported) &&
				!string.IsNullOrWhiteSpace(sample.Id) && ids.Add(sample.Id) && sample.Files is { Length: > 0 })
			{
				samples.Add(sample with { Files = sample.Files.Select(file => Path.GetFullPath(file, root)).ToArray() });
				continue;
			}
			if (sample is null || string.IsNullOrWhiteSpace(sample.Id) || !ids.Add(sample.Id) ||
				sample.Format is not ("pmx" or "glb" or "gma" or "vpk" or "vrchat") || sample.Files is not { Length: > 0 } ||
				(sample.Format != "vpk" && sample.Files.Length != 1))
				throw new InvalidDataException($"清单样本无效或 ID 重复：{sample?.Id}");
			if (sample.Entry is { } entry && (sample.Format != "pmx" || entry.Any(char.IsControl) ||
				Path.IsPathRooted(entry) || !entry.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase) ||
				entry.Replace('\\', '/').Split('/').Contains("..")))
				throw new InvalidDataException($"{sample.Id} 的 entry 必须是 ZIP 内的 PMX 相对路径：{entry}");
			string[] extensions = sample.Format switch
			{
				"vrchat" => [".zip", ".unitypackage", ".fbx", ".vrm"],
				"pmx" => [".zip"],
				_ => ["." + sample.Format]
			};
			var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var file in sample.Files)
			{
				if (string.IsNullOrWhiteSpace(file) || Path.IsPathRooted(file) ||
					!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
					throw new InvalidDataException($"{sample.Id} 的文件必须是相对路径、扩展名为 {string.Join("、", extensions)}：{file}");
				var full = Path.GetFullPath(file, root);
				if (Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar)[0] == ".." || !files.Add(full))
					throw new InvalidDataException($"{sample.Id} 的文件超出 root 或重复：{file}");
			}
			samples.Add(sample with { Files = sample.Files.Select(file => Path.GetFullPath(file, root)).ToArray() });
		}

		if (only is null) return [.. samples];
		var selected = only.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (selected.Count == 0 || !selected.IsSubsetOf(ids))
			throw new InvalidDataException($"--only 需要清单内的样本 ID。未知 ID：{string.Join(", ", selected.Except(ids))}");
		return samples.Where(sample => selected.Contains(sample.Id)).ToArray();
	}

	private static string QuotePath(string quoted) =>
		JsonSerializer.Serialize(quoted[1..^1].Replace(@"\\", @"\", StringComparison.Ordinal), RegressionReport.Json);
}

internal enum RegressionStatus { Pass, Fail, Unavailable, Missing }

internal sealed record RegressionMetric(string Name, RegressionStatus Status, string Summary,
	Dictionary<string, double>? Values = null, IReadOnlyList<string>? Regressions = null);

internal sealed record RegressionSampleResult(string Id, string Format, RegressionStatus Status,
	string? Stage, string? Error, int ReadbackUnits, IReadOnlyList<RegressionMetric> Metrics,
	IReadOnlyList<SourceBoneResult> SourceBones, IReadOnlyList<LegResult> Legs,
	WeightResult? Weights, IReadOnlyList<AlphaResult> Alpha, PhysicsResult? Physics,
	IReadOnlyList<string> Diagnostics, IReadOnlyList<string>? BlenderFiles = null, int MeasurementVersion = 1);

internal sealed record RegressionReport(int Version, IReadOnlyList<RegressionSampleResult> Samples)
{
	public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
	{
		WriteIndented = true,
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
	};

	public static readonly string[] MetricNames = ["识别完整", "识别把握", "双腿独立", "可露凯膝面", "权重合法", "透明", "物理链", "贴图", "部件开关", .. RegressionMotion.MetricNames];

	// P0 allows at most one tenth of a percentage point between runs for pixel/vertex
	// ratios (BC7 quantization and tessellation boundaries). Weight error has one
	// hundredth of the absolute 1e-4 validity budget. Counts and physics are exact.
	private const double RatioTolerance = 0.001;
	private const double WeightErrorTolerance = 0.000001;

	public static RegressionReport Read(string path)
	{
		var baseline = JsonSerializer.Deserialize<RegressionReport>(File.ReadAllText(path), Json);
		if (baseline is not { Version: 1 or 2, Samples: not null } ||
			baseline.Samples.Any(sample => sample is null || string.IsNullOrWhiteSpace(sample.Id) || sample.Metrics is null ||
				sample.Metrics.Any(metric => metric is null || !MetricNames.Contains(metric.Name)) ||
				sample.Metrics.Select(metric => metric.Name).Distinct().Count() != sample.Metrics.Count) ||
			baseline.Samples.Select(sample => sample.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != baseline.Samples.Count)
			throw new InvalidDataException("基线格式无效（需要受支持的版本和唯一的样本 ID）。");
		return baseline;
	}

	public RegressionReport Compare(RegressionReport baseline)
	{
		var prior = baseline.Samples.ToDictionary(sample => sample.Id, StringComparer.OrdinalIgnoreCase);
		return this with
		{
			Samples = Samples.Select(sample => sample.Status != RegressionStatus.Missing &&
				prior.TryGetValue(sample.Id, out var old) && old.Status != RegressionStatus.Missing
				? sample with { Metrics = CompareMetrics(sample, old, sample.MeasurementVersion != old.MeasurementVersion) }
				: sample).ToArray()
		};
	}

	private static RegressionMetric[] CompareMetrics(RegressionSampleResult current, RegressionSampleResult previous, bool recalibrated)
	{
		var names = current.Metrics.Select(metric => metric.Name).Union(previous.Metrics.Select(metric => metric.Name));
		return names.Select(name =>
		{
			var metric = current.Metrics.FirstOrDefault(metric => metric.Name == name)
				?? new RegressionMetric(name, RegressionStatus.Unavailable, $"{current.Stage ?? "回读"}未取得本项结果");
			var old = previous.Metrics.FirstOrDefault(metric => metric.Name == name);
			return recalibrated && old is not null && name is "识别完整" or "双腿独立" or "透明"
				? metric with { Summary = $"{metric.Summary}，首批 {Label(old.Status)}（旧口径）" }
				: Compare(metric, old);
		}).ToArray();
	}

	internal static RegressionMetric Compare(RegressionMetric current, RegressionMetric? previous)
	{
		if (previous is null) return current;
		var changes = new List<string>();
		// Batch 2 used Pass to indicate that a walk maximum was available.
		var hasPriorPassThreshold = current.Name != "步行跟随" || previous.Values?.ContainsKey("l.p95") == true;
		if (hasPriorPassThreshold && previous.Status == RegressionStatus.Pass && current.Status != RegressionStatus.Pass)
			changes.Add($"原通过，现{Label(current.Status)}");
		if (previous.Values is not null)
		{
			foreach (var (key, before) in previous.Values)
			{
				if (current.Values is null || !current.Values.TryGetValue(key, out var now))
				{
					changes.Add($"{key} 缺少原有测量");
					continue;
				}
				var worse = current.Name switch
				{
					"物理链" => now != before,
					"双腿独立" when key.EndsWith(".pelvis", StringComparison.Ordinal) => now > before + RatioTolerance,
					"双腿独立" or "透明" => now < before - RatioTolerance,
					"权重合法" when key == "maxError" => now > before + WeightErrorTolerance,
					"权重合法" or "贴图" => now > before,
					"肩缝站姿" or "持枪手腕" or "步行跟随" => now > before + 0.001,
					"足底定位" => false, // Sole-to-ankle distance varies with shoe design. Compare pass/fail.
					"手部拉伸" or "手臂拉伸" when key.EndsWith(".max", StringComparison.Ordinal) => now > before + 0.001,
					"手部拉伸" or "手臂拉伸" => now > before,
					_ => now < before
				};
				if (worse) changes.Add($"{key} {before:G6} → {now:G6}");
			}
		}
		return current with { Regressions = changes };
	}

	public bool HasFailures => Samples.Any(sample => sample.Status == RegressionStatus.Fail ||
		sample.Metrics.Any(metric => metric.Regressions is { Count: > 0 }));

	public string ToMarkdown()
	{
		var md = new StringBuilder("# 角色转换回归\n\n")
			.AppendLine("| 样本 | 检查范围 | " + string.Join(" | ", MetricNames) + " | Blender |")
			.AppendLine("|" + string.Concat(Enumerable.Repeat(" --- |", MetricNames.Length + 3)));
		foreach (var sample in Samples)
		{
			var scope = sample.ReadbackUnits > 0 ? $"最终补丁回读（{sample.ReadbackUnits} Unit）"
				: sample.Stage is null ? "—" : $"{sample.Stage} {Label(sample.Status)}";
			md.Append($"| {Cell(sample.Id)} | {scope} |");
			foreach (var name in MetricNames)
			{
				var metric = sample.Metrics.FirstOrDefault(metric => metric.Name == name);
				if (name == "部件开关" && metric is null && sample.Error is null && sample.ReadbackUnits > 0)
				{
					md.Append(" 无 PMX 材质开关 |");
					continue;
				}
				var status = metric?.Status ?? (sample.Status == RegressionStatus.Missing ? RegressionStatus.Missing : RegressionStatus.Unavailable);
				var marker = metric?.Regressions is { Count: > 0 } ? "**✗** " : "";
				md.Append($" {marker}{Label(status)}{(metric is null ? "" : $"（{Cell(metric.Summary)}）")} |");
			}
			md.AppendLine(sample.BlenderFiles is { Count: > 0 } ? " [回放](#" + sample.Id + ") |" : " — |");
		}
		foreach (var sample in Samples)
		{
			md.AppendLine().AppendLine($"### {Cell(sample.Id)}").AppendLine();
			if (sample.Error is { } error) md.AppendLine($"- {sample.Stage} · {Cell(error)}");
			if (sample.BlenderFiles is { Count: > 0 } files)
				md.AppendLine("- Blender 回放 · " + string.Join(" · ", files.Select(file =>
					$"[{Path.GetFileName(file)}]({string.Join('/', file.Split('/').Select(Uri.EscapeDataString))})")));
			if (sample.SourceBones.Count > 0)
				md.AppendLine("- 源骨名及带权顶点数 · " + string.Join("，", sample.SourceBones.Select(bone =>
					$"{bone.Part}＝{string.Join(" / ", bone.Bones.Select(Describe).DefaultIfEmpty("缺骨"))}")));
			foreach (var leg in sample.Legs.Where(leg => leg.OtherBones is { Count: > 0 }))
				md.AppendLine($"- {leg.Side} 腿对应点的其它主骨 · " + string.Join("，",
					leg.OtherBones!.Select(row => $"{Cell(row.Key)} {row.Value}")));
			foreach (var result in sample.Alpha)
				md.AppendLine($"- 透明 · {Cell(result.Material)} / {Cell(result.Texture)} · 不透明 {Percent(result.OpaqueRatio)}，全透明 {Percent(result.TransparentRatio)}" +
					$"{(result.Reason is null ? "" : $" · {Cell(result.Reason)}")}{(result.Interpretation is null ? "" : $" · {Cell(result.Interpretation)}")}");
			foreach (var metric in sample.Metrics.Where(metric => metric.Regressions is { Count: > 0 }))
				md.AppendLine($"- **✗** {metric.Name} · {Cell(string.Join("，", metric.Regressions!))}");
			foreach (var diagnostic in sample.Diagnostics) md.AppendLine($"- {Cell(diagnostic)}");
		}
		return md.ToString();

		static string Describe(BoneMatch match) => $"{Cell(match.SourceName)}（直接 {match.Vertices}，含子骨 {match.IncludingChildren ?? match.Vertices}" +
			(match.WeightedChildren is { Length: > 0 } children
				? $"，{string.Join("、", children.Select(child => $"{Cell(child.SourceName)} {child.Vertices}"))}）" : "）");
	}

	public static string Percent(double? ratio) => ratio?.ToString("P2", CultureInfo.InvariantCulture) ?? "—";
	private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");
	private static string Label(RegressionStatus status) => status switch
	{
		RegressionStatus.Pass => "通过", RegressionStatus.Fail => "失败",
		RegressionStatus.Missing => "缺样本", _ => "无法计算"
	};
}
