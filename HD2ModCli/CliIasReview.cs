using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2ModCli.Regression;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.VpkConversion;

namespace HD2ModCli;

/// <summary>
/// <c>hd2mod ias review</c>：对 <c>ias pack</c> 产出的 IAS 角色包做离线评审。
/// 读回主包的最终补丁，在包自带（自定义比例）骨架上套原版站立 / 持枪 / 步行动作，
/// 指标与 <c>source regress</c> 同口径，可直接对照。
/// </summary>
internal static class CliIasReview
{
	internal const string Usage = "hd2mod ias review <IAS_MainMod.zip> [--companion <*.hd2irpack.zip>] [--source <源模型>] --out <目录> [--id <名称>] [--blender] --manager-root <管理器目录>";
	private static readonly Regex SafeId = new("^[A-Za-z0-9][A-Za-z0-9_-]*$", RegexOptions.Compiled);

	internal sealed record Arguments(string MainPackage, string? Companion, string Output, string Id, bool Blender, string? Source = null);

	internal static Arguments ParseArguments(CliInvocation invocation)
	{
		var command = invocation.Command;
		var options = invocation.Options;
		if (command.Count != 3 || !command[0].Equals("ias", StringComparison.OrdinalIgnoreCase) ||
			!command[1].Equals("review", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(command[2]))
			throw new CliUserException("InvalidIasReviewArguments", "ias review 需要一个 IAS_MainMod.zip。用法：" + Usage);
		if (string.IsNullOrWhiteSpace(options.Output))
			throw new CliUserException("OutputRequired", "ias review 需要 --out <目录>。用法：" + Usage);
		var package = Path.GetFullPath(command[2]);
		var id = options.IasPack?.ModelId ?? DefaultId(package);
		if (!SafeId.IsMatch(id))
			throw new CliUserException("InvalidIasReviewArguments", "--id 只接受字母、数字、连字符和下划线，且以字母或数字开头。");
		return new(package, options.IasCompanion is null ? null : Path.GetFullPath(options.IasCompanion),
			Path.GetFullPath(options.Output), id, options.RegressBlender,
			options.IasSource is null ? null : Path.GetFullPath(options.IasSource));
	}

	internal static string DefaultId(string package)
	{
		var stem = Regex.Replace(Path.GetFileNameWithoutExtension(package), "[^A-Za-z0-9_-]+", "-").Trim('-', '_');
		return SafeId.IsMatch(stem) ? stem : "ias-sample";
	}

	public static async Task<int> RunAsync(CliInvocation invocation)
	{
		var arguments = ParseArguments(invocation);
		var options = invocation.Options;
		foreach (var file in new[] { arguments.MainPackage, arguments.Companion, arguments.Source }.OfType<string>())
			if (!File.Exists(file)) throw new CliUserException("InputNotFound", $"找不到文件：{file}");
		var output = arguments.Output;
		if (Path.GetFullPath(output).Equals(Path.GetDirectoryName(arguments.MainPackage), StringComparison.OrdinalIgnoreCase))
			throw new CliUserException("InvalidIasReviewArguments", "--out 不能是输入包所在目录。");
		Directory.CreateDirectory(output);
		var resultPath = Path.Combine(output, "regress-result.json");
		var reportPath = Path.Combine(output, "regress-report.md");

		using var cancellation = new CancellationTokenSource();
		ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; cancellation.Cancel(); };
		Console.CancelKeyPress += cancel;
		var scratch = Directory.CreateDirectory(Path.Combine(output, ".work-" + Guid.NewGuid().ToString("N")[..8])).FullName;
		RegressionSampleResult result;
		IasPhysicsSummary? iasPhysics;
		try
		{
			(result, iasPhysics) = await ReviewAsync(arguments, options, scratch, cancellation.Token).ConfigureAwait(false);
		}
		finally
		{
			Console.CancelKeyPress -= cancel;
			try { Directory.Delete(scratch, recursive: true); }
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
		}

		var report = new RegressionReport(2, [result]);
		await WriteAsync(resultPath, JsonSerializer.Serialize(report, RegressionReport.Json)).ConfigureAwait(false);
		await WriteAsync(reportPath, ToMarkdown(report, result, arguments, iasPhysics)).ConfigureAwait(false);
		Console.WriteLine(reportPath);
		return result.Status == RegressionStatus.Fail ? 2 : 0;
	}

	private static async Task<(RegressionSampleResult, IasPhysicsSummary?)> ReviewAsync(Arguments arguments, CliGlobalOptions options,
		string scratch, CancellationToken token)
	{
		var stage = "解包";
		var details = new List<string>();
		var metrics = new List<RegressionMetric>();
		LegResult[] legs = [];
		WeightResult? weights = null;
		PhysicsResult? physics = null;
		IasPhysicsSummary? iasPhysics = null;
		IReadOnlyList<string>? blenderFiles = null;
		var units = 0;
		try
		{
			var files = Directory.CreateDirectory(Path.Combine(scratch, "main")).FullName;
			var extracted = ExtractPrefix(arguments.MainPackage, "Files/", files);
			if (extracted == 0) throw new InvalidDataException("主包里没有 Files/ 下的补丁数据，不是 IAS_MainMod.zip。");
			details.Add($"主包 {Path.GetFileName(arguments.MainPackage)} · 解出 {extracted} 个文件");
			IReadOnlyDictionary<ulong, IasRigProfile>? profiles = null;
			string? rigs = null;
			if (arguments.Companion is not null)
			{
				rigs = Directory.CreateDirectory(Path.Combine(scratch, "companion")).FullName;
				ExtractPrefix(arguments.Companion, "HD2IndependentRig/", rigs);
				profiles = ReadProfiles(rigs, details);
			}

			stage = "读取游戏数据";
			var workspace = CliWorkspace.Open(options);
			if (workspace.GameDataRoot is not { } gameData || !Directory.Exists(gameData))
				throw new InvalidDataException("没有可读的游戏 data 目录。请用已有管理器设置或 --game-data。");
			var boneNames = SourceRetargetPipeline.ReadBoneHash(CliApplication.ResolveBoneHashPath(options, workspace));
			var texconv = Bc7Encoder.Locate(Environment.GetEnvironmentVariable("HD2_TEXCONV"));
			var motion = await RegressionMotion.ReadAsync(gameData, boneNames, token).ConfigureAwait(false);

			stage = "回读";
			var readback = await RegressionPatch.ReadAsync(Path.Combine(files, "Files"), boneNames, token, requireLayout: false).ConfigureAwait(false);
			units = readback.Units;
			var (fromCompanion, derived) = RegressionIas.AttachProfiles(readback.Surfaces, profiles);
			details.Add($"骨架资料 · 伴生包 rigbin {fromCompanion} 套，按 Unit 变换表推出 {derived} 套（保留 IAS 自带骨长，只套用原版旋转）");

			stage = "指标";
			weights = RegressionMetrics.Weights(readback.Vertices);
			// IAS 的物理在伴生包的 .hd2phys 里，主包没有弹簧骨；这里读伴生包，再与源模型的 jiggle/物理骨对照。
			var skeletonNames = (profiles?.Values.SelectMany(profile => profile.Nodes.Select(node => node.Name)) ?? [])
				.Concat(readback.Surfaces.SelectMany(surface => surface.Rig.Rig.Bones.Select(bone => bone.DisplayName)))
				.ToHashSet(StringComparer.Ordinal);
			var domains = rigs is null ? [] : RegressionIasPhysics.ReadDomains(rigs, skeletonNames);
			var physicsNotes = new List<string>();
			if (arguments.Companion is null) physicsNotes.Add("没给 --companion：IAS 物理在伴生包里，此项没有读取。");
			IReadOnlyList<string>? sourceBones = null;
			if (arguments.Source is not null)
			{
				sourceBones = RegressionIasPhysics.ReadSourceBones(arguments.Source);
				details.Add($"源模型 {Path.GetFileName(arguments.Source)} · jiggle/物理骨 {sourceBones.Count} 根");
			}
			iasPhysics = RegressionIasPhysics.Summarize(domains, sourceBones, physicsNotes);
			physics = new(iasPhysics.Bones, iasPhysics.Chains, sourceBones is { Count: > 0 });
			var (legResults, legMetric, feet) = RegressionIas.MeasureLegs(readback.Surfaces);
			legs = legResults;
			metrics.Add(legMetric);
			var meshMetrics = RegressionMetrics.MeshMetrics([], weights, physics);
			metrics.AddRange(meshMetrics.Where(metric => metric.Name is "权重合法"));
			metrics.Add(RegressionIasPhysics.Metric(iasPhysics));
			stage = "动作";
			metrics.AddRange(motion.Measure(readback.Surfaces, feet, token, stockProportions: false));
			var rifle = motion.RiflePalettes(readback.Surfaces);
			metrics.Add(RegressionIas.FingerDistance(readback.Surfaces, rifle));
			metrics.Add(motion.HandOffsets(rifle));

			if (arguments.Blender)
			{
				stage = "Blender";
				blenderFiles = await RegressionBlender.RunAsync(readback, motion, arguments.Id, scratch,
					arguments.Output, texconv, null, token, frameBody: true).ConfigureAwait(false);
			}
			return (Result(metrics.Any(metric => metric.Status == RegressionStatus.Fail) ? RegressionStatus.Fail : RegressionStatus.Pass, null, null), iasPhysics);
		}
		catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
		{
			return (Result(RegressionStatus.Fail, stage, $"{error.GetType().Name} · {error.Message}"), iasPhysics);
		}

		RegressionSampleResult Result(RegressionStatus status, string? at, string? error) =>
			new(arguments.Id, "ias", status, at, error, units, metrics, [], legs, weights, [], physics, [.. details.Distinct()],
				blenderFiles, MeasurementVersion: 2);
	}

	private static IReadOnlyDictionary<ulong, IasRigProfile> ReadProfiles(string directory, List<string> details)
	{
		var profiles = new Dictionary<ulong, IasRigProfile>();
		foreach (var path in Directory.EnumerateFiles(directory, "*.rigbin", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
		{
			// requires-shared-v2 是给旧版加载器看的 22 字节占位，真正的骨架在同组 canonical / consumers rigbin 里。
			if (path.EndsWith(".requires-shared-v2.rigbin", StringComparison.OrdinalIgnoreCase))
			{
				details.Add($"伴生包 {Path.GetFileName(path)} 是 shared-v2 占位标记（不含骨架），骨架读 canonical / consumers rigbin。");
				continue;
			}
			try
			{
				using var stream = File.OpenRead(path);
				foreach (var (unit, profile) in IasRigReader.Read(stream)) profiles.TryAdd(unit, profile);
			}
			catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
			{
				details.Add($"伴生包 {Path.GetFileName(path)} 部分读取失败（该文件覆盖的 Unit 改用 Unit 变换表）· {error.Message}");
			}
		}
		details.Add($"伴生包 · 读到 {profiles.Count} 个 Unit 的骨架资料");
		return profiles;
	}

	/// <summary>只解出 ZIP 内指定前缀下的文件，拒绝越出目标目录的条目。</summary>
	internal static int ExtractPrefix(string zipPath, string prefix, string destination)
	{
		var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
		using var archive = ZipFile.OpenRead(zipPath);
		var count = 0;
		foreach (var entry in archive.Entries)
		{
			var name = entry.FullName.Replace('\\', '/');
			if (name.EndsWith('/') || !name.StartsWith(prefix, StringComparison.Ordinal)) continue;
			var target = Path.GetFullPath(Path.Combine(destination, name));
			if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) || name.Split('/').Contains(".."))
				throw new InvalidDataException($"压缩包条目越出目标目录：{entry.FullName}");
			Directory.CreateDirectory(Path.GetDirectoryName(target)!);
			entry.ExtractToFile(target, overwrite: true);
			count++;
		}
		return count;
	}

	internal static string ToMarkdown(RegressionReport report, RegressionSampleResult result, Arguments arguments,
		IasPhysicsSummary? iasPhysics = null)
	{
		var body = report.ToMarkdown();
		body = body[(body.IndexOf('\n') + 1)..].TrimStart('\r', '\n');
		var md = new StringBuilder("# IAS 角色评审（hd2mod ias review）\n\n");
		md.AppendLine($"- 主包：`{Path.GetFileName(arguments.MainPackage)}`" +
			(arguments.Companion is null ? "" : $"；伴生包：`{Path.GetFileName(arguments.Companion)}`") +
			(arguments.Source is null ? "" : $"；源模型：`{Path.GetFileName(arguments.Source)}`"));
		md.AppendLine("- 口径：读回主包最终补丁，在包自带（自定义比例）骨架上套用原版站立首帧、持枪首帧和 46 帧步行（60 fps）的旋转，平移取 IAS 绑定；指标与 `source regress` 同口径。");
		md.AppendLine("- **已知限制**：IAS 运行时有手部 IK，离线回放没有，因此“持枪手腕偏移”单独列出、不计失败；肩缝站姿、持枪手腕因包自带比例不与原版站姿比对。识别、可露凯膝面、透明、贴图、部件开关依赖源模型，对 IAS 包不适用。");
		md.AppendLine("- 双腿独立按骨架膝踝连线把膝下顶点分左右腿，没有源模型对应；裙摆等离腿轴较远的顶点不计入。");
		md.AppendLine().AppendLine(body);
		if (iasPhysics is not null) md.AppendLine().AppendLine(RegressionIasPhysics.ToMarkdown(iasPhysics));
		md.AppendLine().AppendLine("## IAS 专项（参考项，不计失败）").AppendLine();
		foreach (var name in new[] { RegressionIas.HandOffsetName, RegressionIas.FingerDistanceName })
			if (result.Metrics.FirstOrDefault(metric => metric.Name == name) is { } metric)
				md.AppendLine($"- **{name}**：{metric.Summary.Replace("|", "\\|", StringComparison.Ordinal)}");
		foreach (var metric in result.Metrics.Where(metric => metric.Name is "肩缝站姿" or "持枪手腕"))
			md.AppendLine($"- {metric.Name}：{metric.Summary}");
		foreach (var leg in result.Legs.Where(leg => leg.OtherBones is { Count: > 0 }))
			md.AppendLine($"- {leg.Side} 腿膝下顶点的非同侧主骨：" + string.Join("，", leg.OtherBones!.Select(row => $"{row.Key} {row.Value}")));
		return md.ToString();
	}

	private static async Task WriteAsync(string path, string text)
	{
		var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			await File.WriteAllTextAsync(temporary, text).ConfigureAwait(false);
			File.Move(temporary, path, overwrite: true);
		}
		finally
		{
			File.Delete(temporary);
		}
	}
}
