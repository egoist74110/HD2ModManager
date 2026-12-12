using System.Text.Json;

namespace HD2ModCore.Ias;

/// <summary>要让用户选一选的转换前提示。<paramref name="Retry"/> 为 true 表示上一次的选择官方不接受。</summary>
public sealed record IasOptionPrompt(string RoleName, string Reason, IReadOnlyList<IasConversionOption> Options, bool Retry,
	IReadOnlyList<string> Preselected)
{
	public bool SingleChoice { get; init; }
	public bool Verified { get; init; }
	public string? Description { get; init; }
}

/// <summary>返回选中的分支键；null 表示用户跳过这个 Mod。</summary>
public delegate Task<string[]?> IasOptionChooser(IasOptionPrompt prompt, CancellationToken token);

/// <summary>官方转换器要求先选择外观（4K/8K、Patch 版本、配色等）才能转换。</summary>
public sealed class IasOptionsRequiredException(IasOptionsRequest request) : InvalidOperationException(request.Reason)
{
	public IasOptionsRequest Request { get; } = request;

	public static IasOptionsRequiredException? From(IasWorkerResponse response)
	{
		if (response is not { Success: false, ErrorKind: IasWorkerErrorKind.OptionsRequired, Value.Length: > 0 }) return null;
		try
		{
			return JsonSerializer.Deserialize<IasOptionsRequest>(response.Value) is { Options.Length: > 0 } request
				? new(request) : null;
		}
		catch (JsonException) { return null; }
	}
}

public static class IasOptionGroups
{
	/// <summary>
	/// 按官方的互斥关系把选项分组：互相排斥的项放进同一组（只能选一个），不与任何项互斥的项各自成组（可勾选）。
	/// </summary>
	public static IReadOnlyList<IReadOnlyList<IasConversionOption>> Split(IReadOnlyList<IasConversionOption> options)
	{
		var parent = options.Select((_, index) => index).ToArray();
		int Find(int index) => parent[index] == index ? index : parent[index] = Find(parent[index]);
		for (var i = 0; i < options.Count; i++)
			foreach (var key in options[i].Conflicts ?? [])
				if (options.ToList().FindIndex(option => option.Key == key) is var j and >= 0)
					parent[Find(i)] = Find(j);
		return [.. options.Select((option, index) => (option, root: Find(index))).GroupBy(item => item.root)
			.Select(group => (IReadOnlyList<IasConversionOption>)[.. group.Select(item => item.option)])];
	}

	/// <summary>一个组里有互斥关系（只能选一个）。</summary>
	public static bool IsExclusive(IReadOnlyList<IasConversionOption> group) =>
		group.Count > 1 && group.Any(option => option.Conflicts is { Length: > 0 });
}
