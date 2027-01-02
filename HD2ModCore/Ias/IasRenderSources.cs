namespace HD2ModCore.Ias;

/// <summary>
/// lilToon 渲染可以按模型来源分别开关。这里列出管理器能转换的全部来源，新增转换格式时必须一并加入。
/// </summary>
public static class IasRenderSources
{
	/// <summary>键写进设置文件，不能改名。求生 VPK、GMod 和 IAS 原包的作者可能自带渲染，默认关闭。</summary>
	public static IReadOnlyList<(string Key, bool Default)> All { get; } =
	[
		("pmx", true), ("blender", true), ("vrchat", true), ("vrm", true), ("glb", true), ("fbx", true), ("hd2", true),
		("l4d2", false), ("gmod", false), ("ias", false)
	];

	/// <summary>把导入时记下的来源名归到一类。没有记录或认不出时返回 null。</summary>
	public static string? KeyOf(string? origin) => origin switch
	{
		"PMX" => "pmx",
		"Blender" => "blender",
		"求生 VPK" => "l4d2",
		"GMod" or "GMod 散装" => "gmod",
		// 没有专门名称的模型压缩包和文件夹走同一条 Unity / FBX 读取流程。
		"VRChat" or "Unity 包" or "源模型" or "源模型目录" => "vrchat",
		"VRM" => "vrm",
		"GLB" => "glb",
		"FBX" => "fbx",
		IasDeploymentService.OrdinaryOrigin or "普通 Mod" => "hd2",
		"IAS 原包" => "ias",
		_ => null
	};

	/// <summary>只保存用户改过的来源，其余按默认值。</summary>
	public static bool IsEnabled(IReadOnlyDictionary<string, bool>? changes, string key) =>
		changes is not null && changes.TryGetValue(key, out var value) ? value : All.Any(s => s.Key == key && s.Default);

	/// <summary>来源不明的旧角色保留原渲染。</summary>
	public static bool Applies(IReadOnlyDictionary<string, bool>? changes, string? origin) =>
		KeyOf(origin) is { } key && IsEnabled(changes, key);
}
