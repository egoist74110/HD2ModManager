using System.Collections;
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2ModCore.Ias;

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = Encoding.UTF8;
var output = Console.Out;
Console.SetOut(Console.Error);
IasWorkerResponse response;
string? adaptationWarning = null;
try
{
	var request = JsonSerializer.Deserialize<IasWorkerRequest>(Console.In.ReadToEnd())
		?? throw new InvalidDataException("缺少 IAS worker 请求。");
	if (request.Command == "convert-official-role")
	{
		await OfficialRoleConverter.RunAsync(request, warning =>
		{
			adaptationWarning = warning;
			Console.Error.WriteLine(warning);
		});
		response = new(true, adaptationWarning);
	}
	else if (request.Command is "export-official-bootstrap" or "inspect-official-update" or "stage-official-update")
		response = await OfficialRoleConverter.WithClientAsync(request, client => OfficialClientTools.RunAsync(client, request));
	else if (request.Command == "export-official-stock")
		response = await OfficialRoleConverter.WithClientAsync(request, client =>
		{
			var type = client.GetType("IAS.PatchClient.StockAppearancePackage");
			const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
			var export = type?.GetMethod("Export", flags, null,
				[typeof(string), typeof(DateTimeOffset), typeof(bool), typeof(CancellationToken)], null);
			if (export?.ReturnType != typeof(void) || type?.GetProperty("Available", flags)?.GetValue(null) is not true)
				throw new InvalidOperationException("当前 IAS 客户端未提供兼容的注入幻化包导出接口。");
			export.Invoke(null, [request.Export, DateTimeOffset.Now, false, CancellationToken.None]);
			return Task.FromResult(new IasWorkerResponse(true));
		});
	else if (request.Command == "inspect-official-inputs")
		response = new(true, JsonSerializer.Serialize(await OfficialRoleConverter.InspectAsync(request)));
	else if (request.Command.StartsWith("official-graphics-", StringComparison.Ordinal))
		response = new(true, await OfficialGraphicsRunner.RunAsync(request));
	else
	{
		var load = System.Diagnostics.Stopwatch.StartNew();
		var official = new OfficialIas(request);
		OfficialIas.Timing("加载官方 DLL", load.Elapsed);
		response = new(true, official.Run());
	}
}
catch (Exception exception)
{
	var cause = exception;
	while (cause is TargetInvocationException { InnerException: { } inner }) cause = inner;
	Console.Error.WriteLine(cause);
	var error = cause is UnauthorizedAccessException ? "访问 IAS 文件被拒绝。" : cause.Message;
	if (adaptationWarning is not null) error += "\n" + adaptationWarning;
	response = new(false, Error: error,
		ErrorKind: cause is ReShadeConflictException ? IasWorkerErrorKind.ReShadeConflict :
			cause is OptionsRequiredException ? IasWorkerErrorKind.OptionsRequired : null,
		Value: cause is OptionsRequiredException options ? options.Payload(error) : null);
}
output.WriteLine(JsonSerializer.Serialize(response));
return response.Success ? 0 : 1;

sealed class ReShadeConflictException(string message) : InvalidOperationException(message);

sealed class OptionsRequiredException(string message, IasConversionOption[] options) : InvalidOperationException(message)
{
	internal string Payload(string reason) => JsonSerializer.Serialize(new IasOptionsRequest(reason, options));
}

static class OfficialRoleConverter
{
	internal static async Task RunAsync(IasWorkerRequest request, Action<string> warn)
	{
		var inputs = request.NativeRole ?? throw new InvalidDataException("缺少 IAS 2.0 模型转换源。");
		await WithClientAsync(request, async client =>
		{
			var method = client.GetType("HD2RuntimeManager.WinUI.PatchConversion")?.GetMethod("Run",
				[typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(Action<string>), typeof(CancellationToken)]);
			if (method is null) throw new InvalidOperationException("已安装的 IAS 客户端未提供 2.0 模型转换入口。");
			var staged = request.DisableLegacyRoleAdaptation ? null
				: IasLegacyRoleCompatibility.Stage(AppContext.BaseDirectory, inputs.Companion, request.Backup, warn,
					inputs.RepairRepeatedSkinIndex && inputs.Companion is null,
					inputs.Companion is null ? inputs.OrdinaryVariants : null);
			var chosen = await ReadSelectionAsync(client, inputs, !request.DisableLegacyRoleAdaptation && inputs.Companion is not null);
			if (staged is not null)
			{
				AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", staged.Directory + Path.DirectorySeparatorChar);
			}
			var conversion = chosen is null
				? method.Invoke(null, [
					request.GameRoot, inputs.Model, inputs.Companion ?? string.Empty, request.Export, string.Empty,
					(Action<string>)Console.Error.WriteLine, CancellationToken.None
				]) as Task ?? throw new InvalidOperationException("IAS 2.0 转换器未返回任务。")
				: ConvertSelectedAsync(client, request, inputs, chosen);
			await conversion;
			if (chosen?.Colors is { } palette)
				IasLegacyRoleCompatibility.RestorePalette(inputs.Model, request.Export, palette, inputs.Branches![0], warn);
			return 0;
		}).ConfigureAwait(false);
	}

	private const BindingFlags AnyVisibility = BindingFlags.NonPublic | BindingFlags.Public;

	private static (Type Type, MethodInfo Read)? FindInspector(Assembly client)
	{
		var type = client.GetType("HD2RuntimeManager.WinUI.PatchConversion")?.GetNestedType("InputInspector", AnyVisibility);
		var read = type?.GetMethods().FirstOrDefault(method => method.Name == "Read" &&
			method.GetParameters() is [var input, var log, var cancellation, .. var optional] &&
			input.ParameterType == typeof(string[]) && log.ParameterType == typeof(Action<string>) &&
			cancellation.ParameterType == typeof(CancellationToken) &&
			(optional.Length == 0 || optional is [{ IsOptional: true, DefaultValue: null }]));
		return type is null || read is null ? null : (type, read);
	}

	private sealed record ChosenOptions(string Manifest, string[] Branches, IasLegacyRoleCompatibility.Palette? Colors);

	/// <summary>
	/// 官方检查器认为这个模型包要选外观（4K/8K、Patch 版本、配色等）时：没有选择就回传选项请用户选；
	/// 有选择就核对后返回给转换用。不需要选择或检查器不可用时返回 null，仍走原来的直接转换。
	/// </summary>
	private static async Task<ChosenOptions?> ReadSelectionAsync(Assembly client, IasNativeRoleInputs inputs, bool paired)
	{
		if (FindInspector(client) is not var (type, read) || read.GetParameters().Length != 4) return null;
		var inspector = Activator.CreateInstance(type, nonPublic: true)!;
		try
		{
			var task = read.Invoke(inspector, [new[] { inputs.Model }, (Action<string>)Console.Error.WriteLine, CancellationToken.None, null])
				as Task ?? throw new InvalidOperationException("IAS 2.0 输入检查器未返回任务。");
			await task.ConfigureAwait(false);
			var item = ((IEnumerable)task.GetType().GetProperty("Result")!.GetValue(task)!).Cast<object>().FirstOrDefault();
			if (item is null || item.GetType().GetProperty("Kind")!.GetValue(item) as string != "options") return null;
			var manifest = item.GetType().GetProperty("Manifest")!.GetValue(item) as string
				?? throw new InvalidDataException("IAS 官方检查器没有返回选项清单指纹。");
			var options = ReadOptions(item);
			var reason = item.GetType().GetProperty("Detail")!.GetValue(item) as string ?? "这个 Mod 有多种外观，请选择要转换的。";
			var palette = paired ? IasLegacyRoleCompatibility.ProbePalette(AppContext.BaseDirectory, inputs.Model, options, Console.Error.WriteLine) : null;
			if (palette is not null)
			{
				options = [.. options.Where(option => option.Key != palette.Model).OrderByDescending(option => option.Key == palette.Base.Key)];
				reason = "请选择配色。模型和基础材质会一并转换。";
			}
			if (inputs.Branches is not { Length: > 0 } branches) throw new OptionsRequiredException(reason, options);
			if ((palette is not null && branches.Length != 1) || branches.Any(branch => options.All(option => option.Key != branch)))
				throw new OptionsRequiredException("所选选项已不在这个 Mod 里，请重新选择。", options);
			return new(manifest, palette is null ? branches : [palette.Model, palette.Base.Key], palette);
		}
		finally { (inspector as IDisposable)?.Dispose(); }
	}

	private static IasConversionOption[] ReadOptions(object input) =>
		input.GetType().GetProperty("Options")!.GetValue(input) is IEnumerable options
			? [.. options.Cast<object>().Select(option => new IasConversionOption(
				(string)option.GetType().GetProperty("Key")!.GetValue(option)!,
				(string)option.GetType().GetProperty("Name")!.GetValue(option)!,
				option.GetType().GetProperty("Conflicts")!.GetValue(option) as string[]))]
			: [];

	private static Task ConvertSelectedAsync(Assembly client, IasWorkerRequest request, IasNativeRoleInputs inputs, ChosenOptions chosen)
	{
		var conversion = client.GetType("HD2RuntimeManager.WinUI.PatchConversion")!;
		var itemType = client.GetType("HD2RuntimeManager.WinUI.ConversionItem")
			?? throw new InvalidOperationException("已安装的 IAS 客户端不支持带选择的转换。");
		var selectionType = client.GetType("HD2RuntimeManager.WinUI.ConversionSelection")!;
		var batch = conversion.GetMethod("RunBatch", AnyVisibility | BindingFlags.Static)
			?? throw new InvalidOperationException("已安装的 IAS 客户端不支持带选择的转换。");
		var item = Activator.CreateInstance(itemType, inputs.Model, inputs.Companion ?? string.Empty, request.Export)!;
		itemType.GetProperty("Selection")!.SetValue(item, Activator.CreateInstance(selectionType, chosen.Manifest, chosen.Branches));
		var items = Array.CreateInstance(itemType, 1);
		items.SetValue(item, 0);
		var log = new List<string>();
		var task = batch.Invoke(null, [request.GameRoot, items, string.Empty,
			(Action<string>)(line => { Console.Error.WriteLine(line); lock (log) log.Add(line); }), CancellationToken.None])
			as Task<int> ?? throw new InvalidOperationException("IAS 2.0 转换器未返回任务。");
		return Check(task, log);

		// RunBatch 把单个 Mod 的失败原因只写进日志、返回成功数；这里把原因带出来，别只说「没完成」。
		static async Task Check(Task<int> task, List<string> log)
		{
			if (await task.ConfigureAwait(false) == 1) return;
			string reason;
			lock (log) reason = log.FindLast(line => line.StartsWith("转换失败", StringComparison.Ordinal)) is { } failure
				? failure.ReplaceLineEndings("|").Split('|', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault() ?? failure : "";
			throw new InvalidOperationException(reason.Length > 0 ? reason : "IAS 2.0 转换器没有完成这个 Mod 的转换。");
		}
	}

	// 调用官方客户端自己的输入检查器（internal 嵌套类 PatchConversion.InputInspector），
	// 每个路径得到 kind（rig / ready / ordinary / model / unsupported）和 detail。
	internal static Task<IasOfficialInput[]> InspectAsync(IasWorkerRequest request)
	{
		var paths = request.InspectPaths ?? throw new InvalidDataException("缺少要检查的 IAS 2.0 输入。");
		return WithClientAsync(request, async client =>
		{
			if (FindInspector(client) is not var (type, read)) throw new InvalidOperationException("已安装的 IAS 客户端未提供输入检查入口。");
			object?[] arguments = [paths, (Action<string>)Console.Error.WriteLine, CancellationToken.None];
			if (read.GetParameters().Length == 4) arguments = [.. arguments, null];
			var inspector = Activator.CreateInstance(type, nonPublic: true)!;
			try
			{
				var result = new List<IasOfficialInput>();
				foreach (var item in await ReadAsync(arguments))
				{
					var itemType = item.GetType();
					var input = new IasOfficialInput((string)itemType.GetProperty("Path")!.GetValue(item)!,
						(string)itemType.GetProperty("Kind")!.GetValue(item)!, itemType.GetProperty("Detail")!.GetValue(item) as string);
					if (input.Kind == "options")
						input = input with { Manifest = itemType.GetProperty("Manifest")!.GetValue(item) as string, Options = ReadOptions(item) };
					if (input.Kind == "options" && arguments.Length == 4 && input.Manifest is string fingerprint &&
						input.Options is { Length: > 0 } options)
					{
						async Task<string?> InspectSelection(string[] keys)
						{
							var selection = Activator.CreateInstance(read.GetParameters()[3].ParameterType, fingerprint, keys);
							var selected = (await ReadAsync([new[] { input.Path }, arguments[1], arguments[2], selection])).Cast<object>().ToArray();
							var kind = selected.Length == 1 ? itemType.GetProperty("Kind")!.GetValue(selected[0]) as string : null;
							Console.Error.WriteLine($"IAS 选项检查 {string.Join(",", keys)}: {kind}");
							return kind;
						}
						if (await IasLegacyRoleCompatibility.IsReadySelectionAsync(input.Path, options, InspectSelection, Console.Error.WriteLine))
							input = input with { Kind = "ready", Detail = null };
					}
					result.Add(input);
				}
				return result.ToArray();

				async Task<IEnumerable> ReadAsync(object?[] values)
				{
					var task = read.Invoke(inspector, values) as Task
						?? throw new InvalidOperationException("IAS 2.0 输入检查器未返回任务。");
					await task.ConfigureAwait(false);
					return (IEnumerable)task.GetType().GetProperty("Result")!.GetValue(task)!;
				}
			}
			finally { (inspector as IDisposable)?.Dispose(); }
		});
	}

	internal static async Task<T> WithClientAsync<T>(IasWorkerRequest request, Func<Assembly, Task<T>> action)
	{
		var app = Path.GetFullPath(Path.Combine(request.Components, "app"));
		var dll = Path.Combine(app, "HD2综合护甲系统.dll");
		if (!File.Exists(dll))
		{
			app = Path.GetFullPath(request.Components);
			dll = Path.Combine(app, "HD2综合护甲系统.dll");
		}
		if (!File.Exists(dll)) throw new FileNotFoundException("找不到 IAS 2.0 官方转换器。", dll);
		var previousBaseDirectory = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY");
		AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.TrimEndingDirectorySeparator(app) + Path.DirectorySeparatorChar);
		AssemblyLoadContext.Default.Resolving += Resolve;
		try
		{
			var client = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
			return await action(client).ConfigureAwait(false);
		}
		finally
		{
			AssemblyLoadContext.Default.Resolving -= Resolve;
			AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", previousBaseDirectory);
		}

		Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
		{
			var path = Path.Combine(app, name.Name + ".dll");
			return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
		}
	}
}

/// <summary>
/// IAS 2.0 的画面组件（ReShade 效果、DLSS5）：直接调官方客户端 IAS.PatchClient 里公开的
/// GraphicsComponents（读取/安装/卸载/检查）和 GraphicsProfileData（DLSS 启动包），不自己复刻部署逻辑。
/// </summary>
static class OfficialGraphicsRunner
{
	private const string Namespace = "IAS.PatchClient.";

	internal static Task<string?> RunAsync(IasWorkerRequest request) =>
		OfficialRoleConverter.WithClientAsync<string?>(request, client =>
		{
			var components = client.GetType(Namespace + "GraphicsComponents")
				?? throw new InvalidOperationException("已安装的 IAS 客户端没有画面组件入口，请先更新 IAS 客户端。");
			var profile = client.GetType(Namespace + "GraphicsProfileData")
				?? throw new InvalidOperationException("已安装的 IAS 客户端没有 DLSS 启动包入口，请先更新 IAS 客户端。");
			MethodInfo Method(Type owner, string name, params Type[] parameters) => owner.GetMethod(name, BindingFlags.Public | BindingFlags.Static, parameters)
				?? throw new InvalidOperationException($"已安装的 IAS 客户端的画面组件接口已变化（{name}），请更新管理器。");
			var game = request.GameRoot;
			string? value;
			switch (request.Command)
			{
				case "official-graphics-read":
				{
					var status = Method(components, "Read", typeof(string)).Invoke(null, [game])!;
					string Text(string property) => status.GetType().GetProperty(property)!.GetValue(status)?.ToString() ?? "";
					var inspected = (System.Runtime.CompilerServices.ITuple)Method(profile, "Inspect", typeof(string), typeof(CancellationToken))
						.Invoke(null, [game, CancellationToken.None])!;
					value = JsonSerializer.Serialize(new IasOfficialGraphics(Text("Variant") is { Length: > 0 } variant ? variant : null,
						Text("Shader") == "True", Text("Fog") == "True", Text("Cape") == "True",
						inspected[0]?.ToString() ?? "Missing", inspected[1]?.ToString() ?? "Missing"));
					break;
				}
				case "official-graphics-install":
				{
					var flags = (request.Argument ?? "").Split(',');
					if (flags.Length != 3) throw new InvalidDataException("画面组件安装参数无效。");
					Method(components, "Install", typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(CancellationToken))
						.Invoke(null, [game, flags[0] == "1", flags[1] == "1", flags[2] == "1", CancellationToken.None]);
					value = null;
					break;
				}
				case "official-graphics-uninstall":
					Method(components, "Uninstall", typeof(string)).Invoke(null, [game]);
					value = null;
					break;
				case "official-graphics-check":
					value = JsonSerializer.Serialize((string[])Method(components, "Check", typeof(string), typeof(CancellationToken))
						.Invoke(null, [game, CancellationToken.None])!);
					break;
				case "official-graphics-pack":
					Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.Export))!);
					Method(profile, "Export", typeof(string), typeof(string)).Invoke(null, [request.Export, game]);
					value = null;
					break;
				default:
					throw new InvalidDataException("未知的画面组件命令：" + request.Command);
			}
			return Task.FromResult(value);
		});
}

sealed class OfficialIas
{
	private readonly IasWorkerRequest _request;
	private readonly ConstructorInfo _store;
	private readonly MethodInfo _applyGraphics;
	private readonly Dictionary<string, MethodInfo> _methods = new();
	private readonly string _runtime;

	public OfficialIas(IasWorkerRequest request)
	{
		_request = request;
		var dll = Path.Combine(request.Components, "app", "HD2综合护甲系统.dll");
		if (!File.Exists(dll))
			throw Missing("官方客户端 DLL（HD2综合护甲系统.dll）");

		Assembly client;
		try { client = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll); }
		catch (Exception error) when (error is BadImageFormatException or FileLoadException)
		{
			throw Missing($"可加载的官方客户端 DLL（{error.Message}）");
		}
		Type TypeOf(string name) => client.GetType("HD2RuntimeManager." + name)
			?? throw Missing($"类型 HD2RuntimeManager.{name}");
		MethodInfo RequireMethod(Type owner, string name, Type result, bool isStatic, params Type[] parameters)
		{
			var flags = BindingFlags.Public | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
			return owner.GetMethods(flags).FirstOrDefault(method => method.Name == name && method.ReturnType == result &&
				!method.ContainsGenericParameters && method.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters))
				?? throw Missing($"方法 {(isStatic ? "static " : "")}{result.Name} {owner.Name}.{name}({string.Join(", ", parameters.Select(p => p.Name))})");
		}
		void Bind(Type owner, string name, Type result, bool isStatic, params Type[] parameters) =>
			_methods.Add(name, RequireMethod(owner, name, result, isStatic, parameters));
		var str = typeof(string);
		var none = typeof(void);
		var token = typeof(CancellationToken);
		var log = typeof(Action<string>);
		var inputs = TypeOf("NativeRuntimeInputs");
		var prep = TypeOf("NativeRuntimePreparation");
		var deployment = TypeOf("ExternalRuntimeDeployment");
		var plan = TypeOf("ExternalRuntimePlan");
		var change = TypeOf("ExternalRuntimeChange");
		var component = TypeOf("ExternalRuntimeComponent");
		var package = TypeOf("ExternalRuntimePackage");
		var file = TypeOf("ExternalRuntimeFile");
		var store = TypeOf("OwnedStore");
		var libraryEntry = TypeOf("ModLibraryEntry");
		var libraryState = TypeOf("ModLibraryState");
		_store = store.GetConstructors().FirstOrDefault(ctor =>
			ctor.GetParameters().Select(p => p.ParameterType).SequenceEqual([str, str]))
			?? throw Missing("构造函数 OwnedStore(String, String)");
		Bind(inputs, "PrepareSystem", prep, true, str, str, str, token);
		Bind(inputs, "Create", prep, true, str, str, str, typeof(bool));
		Bind(inputs, "Generate", none, true, prep, str, token, log);
		Bind(inputs, "Apply", str, true, prep, str, log);
		Bind(inputs, "Discard", typeof(bool), true, prep);
		Bind(deployment, "RuntimeDirectory", str, true, str, str);
		Bind(deployment, "ExportData", str, true, str, str, str, str, str);
		Bind(deployment, "Restore", none, true, str, str, log);
		Bind(store, "ImportToLibrary", libraryEntry, false, str);
		Bind(store, "SetLibraryEnabled", none, false, str, typeof(bool));
		Bind(store, "RemoveFromLibrary", none, false, str);
		Bind(store, "LibraryStatus", libraryState, false);
		Bind(deployment, "PrepareRuntime", plan, true, str, str, str, typeof(ISet<string>));
		Bind(deployment, "PrepareReShadeRemoval", plan, true, str, str);
		Bind(deployment, "PrepareDlss", plan, true, str, str, str);
		Bind(deployment, "PrepareDlssRemoval", plan, true, str, str);
		Bind(deployment, "ApplyPurge", none, true, plan, log);
		_applyGraphics = RequireMethod(deployment, "Apply", str, true, plan, str, log);
		Bind(deployment, "InstalledComponent", component, true, str, str, str, typeof(bool));
		Bind(deployment, "ReadPackage", package, true, str);
		Bind(TypeOf("ReShadeInstallCheck"), "Inspect", str, true, str, str, str);
		RequireField(prep, "Plan", plan);
		RequireField(plan, "RuntimeOnly", typeof(bool));
		RequireField(plan, "RuntimeRoot", str);
		RequireField(plan, "Game", str);
		RequireField(plan, "Component", str);
		RequireField(plan, "Changes", typeof(List<>).MakeGenericType(change));
		RequireField(change, "scope", str);
		RequireField(change, "path", str);
		RequireField(component, "variant", str);
		RequireField(package, "files", file.MakeArrayType());
		RequireField(file, "path", str);
		RequireField(file, "sha256", str);
		RequireField(libraryEntry, "id", str, publicOnly: true);
		RequireField(libraryEntry, "error", str);
		RequireField(libraryEntry, "enabled", typeof(bool), publicOnly: true);
		RequireField(libraryState, "entries", libraryEntry.MakeArrayType(), publicOnly: true);

		if (request.Command is "archive-occupancy" or "companion-archives")
		{
			var bundle = TypeOf("OwnedBundle");
			var archiveReader = store.GetMethod("BundleArchives", BindingFlags.NonPublic | BindingFlags.Instance,
				null, [bundle], null);
			if (archiveReader?.ReturnType != typeof(HashSet<string>))
				throw Missing("方法 HashSet<String> OwnedStore.BundleArchives(OwnedBundle)");
			_methods.Add("BundleArchives", archiveReader);
			RequireField(libraryEntry, "bundle", bundle);
			RequireField(bundle, "name", str);
			Bind(store, "ImportSdkZip", bundle, false, str);
			if (request.Argument == "*")
			{
				var blob = store.GetMethod("Blob", BindingFlags.NonPublic | BindingFlags.Instance, null, [str], null);
				if (blob?.ReturnType != str) throw Missing("方法 String OwnedStore.Blob(String)");
				_methods.Add("Blob", blob);
				var ownedFile = TypeOf("OwnedFile");
				RequireField(bundle, "id", str);
				RequireField(bundle, "source_id", str);
				RequireField(bundle, "files", ownedFile.MakeArrayType());
				RequireField(ownedFile, "path", str);
				RequireField(ownedFile, "sha256", str);
			}
		}

		if (request.Command == "retarget-patch-keys")
		{
			var archive = TypeOf("Archive");
			_methods.Add("InspectRetargetArchive", RequireMethod(archive, "Inspect", archive, true, str, str, str));
			Bind(archive, "ResourceKeys", typeof(string[]), true, str);
			RequireField(archive, "Duplicate", typeof(bool));
		}

		if (request.Command is "check-interface" or "archive-occupancy" or "companion-archives" or "retarget-patch-keys")
		{
			_runtime = string.Empty;
			return;
		}
		NativeLibrary.SetDllImportResolver(client, (name, _, _) =>
			name == "Microsoft.WindowsAppRuntime.dll"
			? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, name)) : IntPtr.Zero);
		_runtime = (string)Call("RuntimeDirectory", null, request.GameRoot, null)!;
		var expected = Path.Combine(Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.FullName, "Runtime");
		if (!Same(Path.GetDirectoryName(_runtime)!, expected))
			throw new InvalidDataException("IAS 运行目录超出指定位置。");
	}

	private string Expanded(string name) => Path.Combine(_request.Components, "expanded", name);
	private object Store() => _store.Invoke([_request.Library, _request.GameRoot]);
	private object? Call(string name, object? target, params object?[] args) => _methods[name].Invoke(target, args);
	private InvalidDataException Missing(string member) =>
		new($"此 IAS 版本 {_request.Version} 的接口有变化：缺少 {member}，请等待管理器更新。");
	private static FieldInfo? FindField(Type type, string name) => type.GetField(name,
		BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
	private void RequireField(Type type, string name, Type fieldType, bool publicOnly = false)
	{
		if (FindField(type, name) is not { } field || field.FieldType != fieldType || publicOnly && !field.IsPublic)
			throw Missing($"字段 {fieldType.Name} {type.Name}.{name}");
	}
	private static object? Field(object value, string name) => FindField(value.GetType(), name)!.GetValue(value);
	private static readonly Action<string> Log = value => Console.Error.WriteLine(value);
	internal static void Timing(string stage, TimeSpan elapsed) =>
		Console.Error.WriteLine($"IAS计时\t{stage}\t{elapsed.TotalMilliseconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)}");
	private static T Timed<T>(string stage, Func<T> run)
	{
		var clock = System.Diagnostics.Stopwatch.StartNew();
		try { return run(); }
		finally { Timing(stage, clock.Elapsed); }
	}

	public string? Run()
	{
		var game = _request.GameRoot;
		var assets = Expanded("ArmorAssets");
		var argument = _request.Argument;
		switch (_request.Command)
		{
			case "check-interface":
				return null;
			case "prepare-base":
				Console.Error.WriteLine("IAS prepare-base：PrepareSystem");
				return Deploy(Timed("PrepareSystem", () => Call("PrepareSystem", null, game, assets, Expanded("ArmorBase"), CancellationToken.None)!), false);
			case "regenerate":
				Console.Error.WriteLine("IAS regenerate：Create");
				return Deploy(Timed("Create", () => Call("Create", null, game, _request.Library, assets, true)!), true);
			case "graphics-status":
				return JsonSerializer.Serialize(ReadGraphics());
			case "reshade-install":
			case "reshade-remove":
			case "dlss-install":
			case "dlss-remove":
				return ChangeGraphics();
			case "import":
				var store = Store();
				var entry = Call("ImportToLibrary", store, Required(argument))!;
				if (Field(entry, "error") is string { Length: > 0 } error)
					throw new InvalidDataException($"无法登记 IAS 配套包：{error}");
				var id = Required(Field(entry, "id") as string);
				Call("SetLibraryEnabled", store, id, _request.Enabled);
				return id;
			case "remove":
				Call("RemoveFromLibrary", Store(), Required(argument));
				return null;
			case "set-enabled":
				Call("SetLibraryEnabled", Store(), Required(argument), _request.Enabled);
				return null;
			case "status":
				return JsonSerializer.Serialize(new { RuntimeDirectory = _runtime, Library = Call("LibraryStatus", Store()) },
					new JsonSerializerOptions { IncludeFields = true });
			case "archive-occupancy":
				return JsonSerializer.Serialize(ReadArchiveOwners(argument));
			case "retarget-patch-keys":
				var patch = Required(argument);
				if (Field(Call("InspectRetargetArchive", null, patch, null, null)!, "Duplicate") is true)
					throw new InvalidDataException("换绑 patch 含重复资源键。");
				return JsonSerializer.Serialize((string[])Call("ResourceKeys", null, patch)!);
			case "companion-archives":
				// 官方解析器会写 CAS。只在 worker 的一次性临时源库中执行。
				var scratch = Directory.CreateTempSubdirectory("ias-companion-").FullName;
				try
				{
					var reader = _store.Invoke([scratch, game]);
					var bundle = Call("ImportSdkZip", reader, Required(argument))!;
					return JsonSerializer.Serialize(BundleArchives(reader, bundle));
				}
				finally { Directory.Delete(scratch, recursive: true); }
			case "restore":
				var record = Required(argument);
				using (var journal = JsonDocument.Parse(File.ReadAllBytes(record)))
				{
					var root = journal.RootElement;
					if (!root.GetProperty("runtime_only").GetBoolean() ||
						!Same(root.GetProperty("game").GetString()!, game) ||
						!Same(root.GetProperty("runtime_root").GetString()!, _runtime) ||
						!Path.GetFullPath(record).StartsWith(Path.TrimEndingDirectorySeparator(_request.Backup) + Path.DirectorySeparatorChar,
							StringComparison.OrdinalIgnoreCase))
						throw new InvalidDataException("IAS 恢复事务超出指定范围。");
				}
				Call("Restore", null, record, game, Log);
				return null;
			default:
				throw new InvalidDataException($"未知 IAS worker 命令：{_request.Command}");
		}
	}

	private IEnumerable<IasArchiveOwner> ReadArchiveOwners(string? includeRole)
	{
		var store = Store();
		var state = Call("LibraryStatus", store)!;
		foreach (var entry in ((IEnumerable)Field(state, "entries")!).Cast<object>())
		{
			var id = (string)Field(entry, "id")!;
			var enabled = (bool)Field(entry, "enabled")!;
			if (!enabled && id != includeRole && includeRole != "*") continue;
			var bundle = Field(entry, "bundle");
			if (bundle is null && !enabled && includeRole == "*") continue;
			if (bundle is null) throw new InvalidDataException($"IAS 配套无效：{id}");
			var archives = includeRole == "*" ? ReadArchiveHeaders(store, bundle) : BundleArchives(store, bundle);
			yield return new(id, (string?)Field(bundle, "name") ?? id, enabled, archives);
		}
	}

	private string[] ReadArchiveHeaders(object store, object bundle)
	{
		// 列表刷新只读归属头。实际启用仍用官方 BundleArchives 校验配套和 CAS。
		var archives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var key in new[] { "id", "source_id" })
		{
			var match = Regex.Match((string?)Field(bundle, key) ?? "", @"^sdk\.[0-9a-f]{32}\.([0-9a-f]{16})$");
			if (match.Success) archives.Add(match.Groups[1].Value);
		}
		Span<byte> header = stackalloc byte[104];
		foreach (var file in ((IEnumerable)Field(bundle, "files")!).Cast<object>())
		{
			var path = (string)Field(file, "path")!;
			var match = Regex.Match(path, @"^bin/HD2IndependentRig/[0-9a-fA-F]{32}\.([0-9a-fA-F]{16})\.rigbin$");
			if (match.Success) archives.Add(match.Groups[1].Value);
			if (!path.EndsWith(".hd2shared", StringComparison.Ordinal)) continue;
			var blob = (string)Call("Blob", store, Field(file, "sha256"))!;
			using var stream = File.OpenRead(blob);
			if (stream.Length < 148 || stream.ReadAtLeast(header, header.Length, false) != header.Length ||
				!header[..8].SequenceEqual("HD2SHR1\0"u8))
				throw new InvalidDataException("IAS 共享配套归属清单损坏。");
			archives.Add(BinaryPrimitives.ReadUInt64LittleEndian(header[96..]).ToString("x16"));
		}
		return archives.Order(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private string[] BundleArchives(object store, object bundle) =>
		((HashSet<string>)Call("BundleArchives", store, bundle)!).Order(StringComparer.Ordinal).ToArray();

	private IasGraphicsState ReadGraphics()
	{
		var dlss = Call("InstalledComponent", null, _request.GameRoot, "dlss", null, false);
		var mode = dlss is null ? IasDlssMode.Off : Field(dlss, "variant") switch
		{
			"frame-generation" => IasDlssMode.FrameGeneration,
			"neural-rendering" => IasDlssMode.NeuralRendering,
			_ => throw new InvalidDataException("IAS 运行目录中的 DLSS 模式无效。")
		};
		return new(Call("InstalledComponent", null, _request.GameRoot, "reshade", null, false) is not null, mode);
	}

	private string? ChangeGraphics()
	{
		var game = _request.GameRoot;
		var reshade = _request.Command.StartsWith("reshade-", StringComparison.Ordinal);
		var removing = _request.Command.EndsWith("-remove", StringComparison.Ordinal);
		var component = reshade ? "reshade" : "dlss";
		object? plan;
		if (removing)
		{
			plan = Call(reshade ? "PrepareReShadeRemoval" : "PrepareDlssRemoval", null, game, null);
			if (plan is null) return null;
		}
		else if (reshade)
		{
			var package = Expanded("ReShade");
			var files = (IEnumerable)Field(Call("ReadPackage", null, package)!, "files")!;
			var dxgi = files.Cast<object>().Single(row => Field(row, "path") is "dxgi.dll");
			var bundled = Path.Combine(package, "files", "dxgi.dll");
			var conflict = Call("Inspect", null, Path.Combine(game, "bin", "dxgi.dll"), bundled, Field(dxgi, "sha256"));
			if (conflict is string message) throw new ReShadeConflictException(message);
			// 与官方界面一致，只准备运行目录和披风设置，data 包交给托管 Mod。
			plan = Call("PrepareRuntime", null, game, package, null, null);
		}
		else
		{
			if (!ReadGraphics().ReShadeEnabled) throw new InvalidOperationException("请先打开 ReShade 滤镜。");
			var package = _request.Argument switch
			{
				"fg" => "DLSSFrameGeneration",
				"nr" => "DLSSNeuralRendering",
				_ => throw new InvalidDataException("DLSS 模式必须为 fg 或 nr。")
			};
			plan = Call("PrepareDlss", null, game, Expanded(package), null);
		}

		if (plan is null || Field(plan, "RuntimeOnly") is not true || Field(plan, "Component") is not string actual ||
			actual != component || !Same((string)Field(plan, "Game")!, game) || !Same((string)Field(plan, "RuntimeRoot")!, _runtime))
			throw new InvalidDataException("IAS 画面增强计划超出指定运行范围。");
		foreach (var change in (IEnumerable)Field(plan, "Changes")!)
		{
			if (Field(change, "scope") is "runtime") continue;
			if (reshade && !removing && Field(change, "scope") is "game" && Field(change, "path") is "bin/ShaderToggler.ini")
				continue;
			throw new InvalidDataException("IAS 画面增强计划包含未经允许的游戏文件。");
		}

		Console.Error.WriteLine($"IAS {_request.Command}：{(removing ? "ApplyPurge" : "Apply")}");
		if (removing)
		{
			// 官方删除计划是永久清理，失败恢复由 Core 的运行目录快照负责。
			Call("ApplyPurge", null, plan, Log);
			return null;
		}
		return (string)_applyGraphics.Invoke(null, [plan, _request.Backup, Log])!;
	}

	private string Deploy(object prep, bool generate)
	{
		return PreparedIasDeployment.Run(generate ? Generate : null, Apply, Discard, generate ? ExportData : null);

		void Generate()
		{
			Console.Error.WriteLine("IAS regenerate：Generate");
			Timed("Generate", () => Call("Generate", null, prep, Expanded("Generator"), CancellationToken.None, Log));
		}

		string Apply()
		{
			var plan = Field(prep, "Plan")!;
			if (Field(plan, "RuntimeOnly") is not true || Field(plan, "RuntimeRoot") is not string root || !Same(root, _runtime))
				throw new InvalidDataException("IAS 部署计划超出护甲运行目录。");
			Console.Error.WriteLine($"IAS {_request.Command}：Apply");
			return Timed("Apply", () => (string)Call("Apply", null, prep, _request.Backup, Log)!);
		}

		void Discard()
		{
			Console.Error.WriteLine($"IAS {_request.Command}：Discard");
			if (Timed("Discard", () => Call("Discard", null, prep)) is not true)
				Console.Error.WriteLine("官方 IAS 暂存目录清理失败。");
		}

		string ExportData()
		{
			Console.Error.WriteLine("IAS regenerate：ExportData");
			return Timed("ExportData", () => (string)Call("ExportData", null, _request.GameRoot, _request.Export, _request.Icon, _request.Version, null)!);
		}
	}

	private static string Required(string? path) => string.IsNullOrWhiteSpace(path)
		? throw new InvalidDataException("IAS worker 缺少命令参数。") : path;

	private static bool Same(string first, string second) => string.Equals(
		Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
		Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);
}

