using System.Text.Json;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;

namespace HD2ModCli;

/// <summary>
/// <c>ias convert2</c> / <c>ias inspect2</c>：把模型包交给已安装的官方 IAS 2.0 客户端转换器，不经过管理器模组库，
/// 也不碰游戏目录和任何配置（转换只写 <c>--output</c> 指定的 zip）。供回归脚本把同一份样本一路转到 2.0。
/// </summary>
internal static class CliIasOfficial
{
	internal static async Task<int> RunAsync(string verb, CliInvocation invocation)
	{
		var options = invocation.Options;
		var args = invocation.Command.Skip(2).ToArray();
		const string usage = "hd2mod ias convert2 <模型> [--rig <配套包.zip>] [--branch <键,键>] --output <输出.zip> --manager-root <目录> [--client <IAS 2.0 客户端目录>]\n" +
			"hd2mod ias inspect2 <路径...> --manager-root <目录> [--client <IAS 2.0 客户端目录>] [--json]";
		if (args is ["help"])
		{
			Console.WriteLine(usage);
			return 0;
		}
		if (verb == "convert2" && (args.Length != 1 || string.IsNullOrWhiteSpace(options.Output)) ||
			verb == "inspect2" && (args.Length == 0 || options.Output is not null))
			throw new CliUserException("IasArguments", usage);

		var gameData = options.IasGameRoot is { } root ? Path.Combine(Path.GetFullPath(root), "data") : options.GameData;
		var workspace = CliWorkspace.Open(options with { GameData = gameData });
		var manager = workspace.ManagerRoot ?? throw new CliUserException("IasManagerRoot", "请指定 --manager-root。");
		var game = workspace.GameDataRoot is { } data
			? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(data)))
			: null;
		if (string.IsNullOrWhiteSpace(game))
			throw new CliUserException("IasGameRoot", "管理器设置里没有游戏目录，请先在管理器里选择，或用 --game-root 指定。");
		var client = options.IasClient ?? IasOfficialClient.Find()?.Directory
			?? throw new CliUserException("IasClient", "找不到已安装的 IAS 2.0 客户端，请用 --client 指定它的安装目录。");
		client = Path.GetFullPath(client);
		if (!Directory.Exists(client))
			throw new CliUserException("IasClient", $"IAS 2.0 客户端目录不存在：{client}");

		var paths = new StoragePaths(manager, workspace.LibraryRoot);
		var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory),
			Path.Combine(paths.IasDirectory, "worker"))
		{
			Diagnostics = log => Console.Error.WriteLine(log)
		};
		using var cancellation = new CancellationTokenSource();
		ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
		Console.CancelKeyPress += cancel;
		try
		{
			return verb == "convert2"
				? await ConvertAsync(worker, game, client, Path.GetFullPath(args[0]), options, cancellation.Token).ConfigureAwait(false)
				: await InspectAsync(worker, game, client, args.Select(Path.GetFullPath).ToArray(), options.Json, cancellation.Token)
					.ConfigureAwait(false);
		}
		finally { Console.CancelKeyPress -= cancel; }
	}

	private static async Task<int> ConvertAsync(IasProcessWorker worker, string game, string client, string model,
		CliGlobalOptions options, CancellationToken token)
	{
		var output = Path.GetFullPath(options.Output!);
		if (!output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
			throw new CliUserException("IasArguments", "--output 必须是以 .zip 结尾的文件路径。");
		if (File.Exists(output) || Directory.Exists(output))
			throw new CliUserException("IasArguments", $"输出已存在：{output}");
		if (!File.Exists(model) && !Directory.Exists(model))
			throw new CliUserException("IasArguments", $"找不到模型：{model}");
		string? rig = null;
		if (options.IasRig is { } rigOption)
		{
			rig = Path.GetFullPath(rigOption);
			if (!File.Exists(rig)) throw new CliUserException("IasArguments", $"找不到配套包：{rig}");
		}
		Directory.CreateDirectory(Path.GetDirectoryName(output)!);
		var request = new IasWorkerRequest("convert-official-role", game, client, string.Empty, Path.GetDirectoryName(output)!,
			output, string.Empty, "2.0") { NativeRole = new(model, rig) { Branches = options.IasBranches } };
		var watch = System.Diagnostics.Stopwatch.StartNew();
		var response = await worker.RunAsync(request, token).ConfigureAwait(false);
		watch.Stop();
		var size = File.Exists(output) ? new FileInfo(output).Length : 0;
		var success = response.Success && size > 0;
		if (options.Json)
			CliOutput.WriteJson(new { success, output, bytes = size, seconds = Math.Round(watch.Elapsed.TotalSeconds, 1), error = response.Error });
		else if (success)
			Console.WriteLine($"{output}\n{size} 字节，用时 {watch.Elapsed.TotalSeconds:F1} 秒");
		else if (IasOptionsRequiredException.From(response) is { } need)
		{
			Console.Error.WriteLine($"{need.Message}\n用 --branch <键,键> 指定要转换的选项：");
			foreach (var option in need.Request.Options)
				Console.Error.WriteLine($"  {option.Key}	{option.Name}{(option.Conflicts is { Length: > 0 } ? "	与 " + string.Join(",", option.Conflicts) + " 互斥" : "")}");
		}
		else
			Console.Error.WriteLine(response.Error ?? "转换器没有生成输出。");
		return success ? 0 : 2;
	}

	private static async Task<int> InspectAsync(IasProcessWorker worker, string game, string client, string[] inputs, bool json,
		CancellationToken token)
	{
		var request = new IasWorkerRequest("inspect-official-inputs", game, client, string.Empty, Path.GetTempPath(),
			string.Empty, string.Empty, "2.0") { InspectPaths = inputs };
		var response = await worker.RunAsync(request, token).ConfigureAwait(false);
		if (!response.Success)
		{
			Console.Error.WriteLine(response.Error ?? "输入检查失败。");
			return 2;
		}
		var items = JsonSerializer.Deserialize<IasOfficialInput[]>(response.Value ?? "[]") ?? [];
		if (json) CliOutput.WriteJson(items);
		else
			foreach (var item in items)
				Console.WriteLine($"{item.Kind}\t{item.Path}{(string.IsNullOrEmpty(item.Detail) ? "" : "\t" + item.Detail)}");
		return 0;
	}
}
