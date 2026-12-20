using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record IasAppearance(string Label, string[] Units, string? Family = null);

public sealed class IasPreviewPart
{
    internal (string Text, PatchTocEntry Entry)? Owner { get; init; }
	public bool MaterialOnly { get; internal init; }
	internal IReadOnlyList<PatchTocEntry> ToneEntries { get; set; } = [];
	public IReadOnlyDictionary<string,string> OriginalGpu { get; set; } = new Dictionary<string,string>();
	public string? ToneGameData { get; set; }
	public HairTone? Hair { get; set; }
	public IasAppearance[] Appearances { get; internal init; } = [];
	internal PartData Data { get; }
	internal IReadOnlyList<IasPreviewPart> PhysicsLooks { get; init; } = [];
	internal IReadOnlyList<IasPreviewPart>? Ensemble { get; init; }
	internal IReadOnlyList<string> Profiles { get; init; } = [];
	internal int ProfileIndex { get; init; }
	internal PatchTocEntry? PhysicsEntry { get; init; }
	public bool IsOutfit => Ensemble is not null;
	public string? LayoutIssue { get; internal set; }
	internal sealed record PartData(string Profile, PatchTocEntry Unit, IReadOnlyList<PatchTocEntry> Entries);
	internal IasPreviewPart(PartData data) => Data = data;
	public string Id => Data.Unit.AssetKey.FileId.ToString("x16");
	public string Label { get; internal init; } = "";
}

public sealed class IasPhysicsClip
{
	public sealed record Movement(double Peak, double Jump, double Tail, int? JumpFrame);
	public sealed record Evaluation(double Peak, double Jump, double Tail, double Travel, double Swing, double Auc,
		double? Overlap = null, double? SkinOverlap = null, double? LeverOverlap = null, int? JumpFrame = null,
		Movement? Driven = null);
	internal sealed record Capsule(int Start, int End, double[] A, double[] B, double Radius);
	internal sealed record Guide(int[][] Paths, Capsule[] Capsules, int[] Levers, int Restricted = 0);
	internal sealed record Result(Dictionary<int, float[]>[] Frames, double Interval, int Chains, int Bones, int Colliders, Evaluation Metrics,
		Guide? Guides = null);
	internal sealed record Trial(Result Candidate, string Payload, string Note, Dictionary<int, float[]>[] Checks,
		double Ratio = 1, bool NeedsSurface = false, string? MotionNote = null, bool ExactMirror = false);
	internal sealed record Analysis(Result Base, Trial[]? Options, Dictionary<int, float[]>[]? Checks, string? Note,
		int Attempts = 0, int Rounds = 0);
	public Evaluation Metrics => result.Metrics;
	private readonly Result result;
	private readonly Mat4[] inverse;
	private readonly Mat4[] bind;
	internal Guide? Guides => result.Guides;
	public IasFitModel Model { get; }
	public int Count => result.Frames.Length;
	public double Interval => result.Interval;
	public int Chains => result.Chains;
	public int Bones => result.Bones;
	public int Colliders => result.Colliders;
	public double PeakMm => Metrics.Peak;

	internal IasPhysicsClip(IasFitModel model, Mat4[] bind, Result output)
	{
		Model = model;
		result = output;
		this.bind = bind;
		inverse = bind.Select(m => m.Inverse()).ToArray();
		if (output.Guides is { } g && (g.Paths.SelectMany(p => p).Any(s => (uint)s >= bind.Length)
			|| g.Capsules.Any(c => (uint)c.Start >= bind.Length || (uint)c.End >= bind.Length || c.A.Length != 3 || c.B.Length != 3)))
			throw new InvalidDataException("物理辅助线骨槽或碰撞体偏移无效。");
	}

	internal IasPhysicsClip WithFrames(Dictionary<int, float[]>[] frames) => new(Model, bind, result with { Frames = frames });

	private Mat4[] Palette(int index)
	{
		var palette = Enumerable.Repeat(Mat4.Identity, inverse.Length).ToArray();
		foreach (var (slot, p) in result.Frames[index])
		{
			var r = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(new(p[3], p[4], p[5], p[6])));
			palette[slot] = new Mat4(r.M11,r.M21,r.M31,p[0], r.M12,r.M22,r.M32,p[1], r.M13,r.M23,r.M33,p[2], 0,0,0,1) * inverse[slot];
		}
		return palette;
	}

	internal IEnumerable<IasPhysicsLine> Lines(int index)
	{
		if (Guides == null) yield break;
		var palette = Palette(index);
		Vec3 Point(int slot, double[]? offset = null) =>
			(palette[slot] * bind[slot]).TransformPoint(offset == null ? Vec3.Zero : new(offset[0], offset[1], offset[2]));
		foreach (var path in Guides.Paths)
			for (int i = 1; i < path.Length; i++)
				yield return new(Point(path[i - 1]), Point(path[i]), 0, Guides.Levers.Contains(path[i]));
		foreach (var c in Guides.Capsules)
			yield return new(Point(c.Start, c.A), Point(c.End, c.B), c.Radius);
	}

	public IasFitModel Frame(int index, CancellationToken ct)
	{
		var palette = Palette(index);
		return IasFitMotion.Skin(Model, _ => palette, ct);
	}
}

public sealed record IasPhysicsLine(Vec3 A, Vec3 B, double Radius, bool Lever = false);

public sealed partial class IasStandardConverter
{
	public static IReadOnlyList<IasPreviewPart> PreviewParts(IEnumerable<string> files, CancellationToken ct)
		=> ReadParts(files, ct, out _, out _);

	public static async Task<IReadOnlyList<IasPreviewPart>> ReadOutfitAsync(IEnumerable<string> files, CancellationToken ct, bool variants = false)
	{
		var resources = new List<PatchTocEntry>();
		var parts = ReadParts(files, ct, out var owners, out var models, allowStatic: true, resources: resources);
		try
		{
			if (owners.Count != 1) throw new InvalidDataException("无法确认唯一的外观清单。");
			var owner = owners.Single().Text;
			var appearances = await RunPhysicsWorkerAsync<IasAppearance[]>(new { owner, variants = true }, ct).ConfigureAwait(false);
            var ids = appearances.SelectMany(a => a.Units).Distinct().ToArray();
			if (ids.Length == 0) throw new InvalidDataException("默认外观没有可见分件。");
			var selected = new List<IasPreviewPart>();
			foreach (var id in ids)
			{
				var matches = parts.Where(p => p.Id == id).ToArray();
				if (matches.Length > 1 || !models.TryGetValue(id, out var model))
					throw new InvalidDataException($"外观分件 {id} 缺失或不唯一。");
				selected.Add(matches.SingleOrDefault() ?? model);
			}
			if (variants)
			{
				// Only the editor needs the union of mutually exclusive pieces.
				parts.Insert(0, new(selected[0].Data) { Label = "完整角色", Ensemble = selected, Appearances = appearances, Owner = owners.Single() });
			}
			else
			{
				var byId = selected.ToDictionary(p => p.Id);
				var looks = new List<IasPreviewPart>();
				foreach (var look in appearances.DistinctBy(a => string.Join(",", a.Units.Order(StringComparer.Ordinal))))
				{
					var members = look.Units.Select(id => byId[id]).ToArray();
					looks.Add(new(members[0].Data)
					{
						Label = $"完整角色 · {look.Label}（{members.Length} 件）",
						Ensemble = members, Appearances = [look], PhysicsLooks = looks
					});
				}
				parts.InsertRange(0, looks);
			}
		}
		catch (InvalidDataException ex) when (parts.Count > 0)
		{
			foreach (var part in parts) part.LayoutIssue = ex.Message;
		}
		foreach (var part in parts) part.ToneEntries = resources;
		return parts;
	}

	private static List<IasPreviewPart> ReadParts(IEnumerable<string> files, CancellationToken ct,
		out List<(string Text, PatchTocEntry Entry)> owners, out Dictionary<string, IasPreviewPart> models,
		bool allowStatic = false, List<PatchTocEntry>? resources = null)
	{
		owners = [];
		models = [];
		var units = new Dictionary<ulong, List<(PatchTocEntry Unit, IReadOnlyList<PatchTocEntry> Entries)>>();
		var profiles = new List<(ulong Id, string Text, PatchTocEntry Entry)>();
		foreach (var file in files)
		{
			ct.ThrowIfCancellationRequested();
			using var stream = File.OpenRead(file);
			var head = new byte[12];
			stream.ReadExactly(head);
			long size = 72 + 32L * BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4))
				+ 80L * BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8));
			if (size > stream.Length || size > 16 * 1024 * 1024) throw new InvalidDataException("角色补丁目录异常。");
			stream.Position = 0;
			var table = new byte[size];
			stream.ReadExactly(table);
			var entries = scanner.ScanEntries(table, file);
			if (resources != null)
			{
				var preview = entries;
				if (entries.Any(e => e.StreamSize != 0 && AnimeTone.IsPreviewResource(e)))
				{
					try { preview = PatchStreamCompatibility.NormalizeKnownEmptyStreamSentinel(file,entries); }
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						Trace.TraceWarning($"无法检查预览贴图侧车，保留原始声明：{ex.Message}");
					}
				}
				resources.AddRange(preview.Where(AnimeTone.IsPreviewResource));
			}
			foreach (var e in entries)
			{
				ct.ThrowIfCancellationRequested();
				if (e.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId)
				{
					if (!units.TryGetValue(e.AssetKey.FileId, out var group)) units.Add(e.AssetKey.FileId, group = []);
					group.Add((e, entries));
				}
				if (e.AssetKey.TypeId != LuaAssetKeys.LuaTypeId || e.TocDataSize <= 8) continue;
				stream.Position = checked((long)e.TocDataOffset + 8);
				var prefix = new byte[Math.Min(128, e.TocDataSize - 8)];
				stream.ReadExactly(prefix);
				var start = Encoding.ASCII.GetString(prefix).TrimStart();
				var owner = start.StartsWith("-- HD2-Addon: mods/ias_port/", StringComparison.Ordinal);
				if (!owner && !Regex.IsMatch(start, @"^return\s*\{")) continue;
				if (e.TocDataSize > 4 * 1024 * 1024) throw new InvalidDataException("成品数据表过大，无法安全预览。");
				stream.Position -= prefix.Length;
				var bytes = new byte[e.TocDataSize - 8];
				stream.ReadExactly(bytes);
				var text = new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\0');
				if (owner) { owners.Add((text, e)); continue; }
				if (!text.Contains("definition", StringComparison.Ordinal) || !text.Contains("chains", StringComparison.Ordinal)) continue;
				var id = Regex.Match(text, "(?:\\[\"unit\"\\]|\\bunit)\\s*=\\s*\"([0-9a-fA-F]{16})\"");
				if (!id.Success) throw new InvalidDataException("物理定义缺少 Unit 标识。");
				profiles.Add((Convert.ToUInt64(id.Groups[1].Value, 16), text, e));
			}
		}
		foreach (var (id, rows) in units.Where(p => p.Value.Count == 1))
			models.Add(id.ToString("x16"), new(new("", rows[0].Unit, rows[0].Entries)) { Label = $"外观 {id:x16}" });
		var parts = new List<IasPreviewPart>();
		var definitions = profiles.Select(p => p.Text).ToArray();
		foreach (var index in Enumerable.Range(0, profiles.Count).OrderByDescending(i => definitions[i].Length))
		{
			var (id, text, entry) = profiles[index];
			if (!units.TryGetValue(id, out var matches)) continue;
			var local = matches.Where(m => m.Unit.SourceFilePath == entry.SourceFilePath).ToList();
			if (local.Count == 0) local = matches;
			if (local.Count != 1) continue;
			var names = Regex.Matches(text, """(?:false|true),"([^"]+)"\}""")
				.Select(match => match.Groups[1].Value).ToArray();
			var regions = new List<string>();
			foreach (var (pattern, label) in new[] { ("hair|ponytail|twintail|pigtail|髪|发|髮", "头发"), ("dress|skirt|裙", "裙摆"),
				("breast|bust|胸", "上身"), ("hips|臀", "腰臀"), (@"\btail|尻尾|尾巴", "尾部"), ("ribbon|リボン|飘带", "飘带") })
				if (names.Any(n => Regex.IsMatch(n, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
					regions.Add(label);
			var description = regions.Count > 0 ? string.Join(" / ", regions) : names.FirstOrDefault() ?? "物理骨链";
			parts.Add(new(new(text, local[0].Unit, local[0].Entries))
			{
				PhysicsEntry = entry,
				Profiles = definitions, ProfileIndex = index,
				Label = $"分件 {parts.Count + 1:00}   ·   {description}   ·   {id & 0xffff:x4}"
			});
		}
		if (parts.Count == 0 && !(allowStatic && profiles.Count == 0 && models.Count > 0)) throw new InvalidDataException(profiles.Count == 0
			? "成品中未找到可识别的 IAS 骨链定义。原生物理或其他格式暂不支持预览。"
			: "物理定义无法唯一匹配成品网格，请检查分件是否齐全。");
		return parts;
	}

	private static async Task<T> RunPhysicsWorkerAsync<T>(object request, CancellationToken ct, IProgress<string>? progress = null, bool physics = false)
	{
		var script = Path.Combine(AppContext.BaseDirectory, "data", "resources", "ias", "physics_preview.py");
        var python = await IasPreviewPython.ResolveAsync(physics,ct).ConfigureAwait(false);
		using var process = new Process { StartInfo = new(python)
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
			RedirectStandardOutput = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8,
			ArgumentList = { "-I", "-B", script }
		}};
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeout.CancelAfter(TimeSpan.FromSeconds(120));
		var token = timeout.Token;
		token.ThrowIfCancellationRequested();
		process.Start();
		try
		{
			var output = process.StandardOutput.ReadToEndAsync(token);
			async Task<string> ReadDiagnostics()
			{
				const string prefix = "@progress ";
				var errors = new StringBuilder();
				while (await process.StandardError.ReadLineAsync(token).ConfigureAwait(false) is { } line)
				{
					if (line.StartsWith(prefix, StringComparison.Ordinal)) progress?.Report(line[prefix.Length..]);
					else if (errors.Length < 4096) errors.AppendLine(line[..Math.Min(line.Length, 4096 - errors.Length)]);
				}
				return errors.ToString().Trim();
			}
			var errors = ReadDiagnostics();
			await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, request, cancellationToken: token).ConfigureAwait(false);
			process.StandardInput.Close();
			await process.WaitForExitAsync(token).ConfigureAwait(false);
			var error = await errors.ConfigureAwait(false);
			if (process.ExitCode != 0) throw new InvalidDataException((error.Contains("lupa", StringComparison.OrdinalIgnoreCase) || error.Contains("luajit21", StringComparison.OrdinalIgnoreCase))
				? "无法加载物理组件 lupa。请在 IAS 页「Python 环境」中重新检测或修复。" : string.IsNullOrWhiteSpace(error) || error.Contains("Python was not found",StringComparison.OrdinalIgnoreCase)
                    ? "Python 未能运行。请打开 IAS 页「Python 环境」重新检测。"
                    : $"IAS 脚本执行失败 · {error}");
			return JsonSerializer.Deserialize<T>(await output.ConfigureAwait(false))
				?? throw new InvalidDataException("求解器未返回动作。");

		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested)
		{
			throw new TimeoutException("物理测试超过 120 秒，请切换分件重试。");
		}
		finally
		{
			if (!process.HasExited) process.Kill(entireProcessTree: true);
			await process.WaitForExitAsync().ConfigureAwait(false);
		}
	}
}
