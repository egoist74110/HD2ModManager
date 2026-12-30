namespace HD2SourceMigration.IasPackaging;

/// <summary>模型里一个可以穿脱的开关，<paramref name="Materials"/> 只列它落在本部位的材质。</summary>
public sealed record IasPartItem(int Id, string Name, bool DefaultOn, int[] Materials);

/// <summary>一个部位：开关归属由网格分区决定。</summary>
/// <param name="Copies">写出的网格份数（原版部件数 × 细节层级）；0 表示不计预览几何记录（头盔）。</param>
public sealed record IasPart(string Region, string Label, int Copies, int[] Materials, int[] Hidden, IReadOnlyList<IasPartItem> Items)
{
	public int[] DefaultWorn => Items.Where(item => item.DefaultOn).Select(item => item.Id).ToArray();

	/// <summary>其他整套外观下，本部位要隐藏的材质；键是外观编号。</summary>
	public IReadOnlyDictionary<int, int[]> OutfitHidden { get; init; } = new Dictionary<int, int[]>();

	public int[] HiddenFor(int? outfit) => outfit is { } id && OutfitHidden.TryGetValue(id, out var hidden) ? hidden : Hidden;

	/// <summary>穿着这套外观和这些配件时，本部位的这个材质是否显示。</summary>
	public bool Shows(int material, IReadOnlyCollection<int> worn, int? outfit = null) =>
		!HiddenFor(outfit).Contains(material) && !Items.Any(item => !worn.Contains(item.Id) && item.Materials.Contains(material));

	/// <summary>穿着这些配件时，这一套占用的预览几何记录。</summary>
	public int Records(IReadOnlyCollection<int> worn, int? outfit = null) =>
		Copies * Materials.Count(material => Shows(material, worn, outfit));
}

/// <param name="FixedRecords">默认外观和整套换色等固定内容占用的记录。</param>
public sealed record IasPartMenuRequest(IReadOnlyList<IasPart> Parts, int FixedRecords, int RecordLimit)
{
	/// <summary>可挑的整套外观，原本那套编号为 null；只有一套时为空。</summary>
	public IReadOnlyList<IasOutfit> Outfits { get; init; } = [];

	/// <summary>弹窗前读取实时预览；沿用已记下的预设时不调用。</summary>
	public Func<CancellationToken, Task<IasPartPreview?>>? LoadPreview { get; init; }
}

public sealed record IasOutfit(int? Id, string Name);

/// <summary>部位菜单里的一项：穿戴 <paramref name="Items"/>，本部位其余配件摘下。</summary>
/// <param name="Default">进游戏时这个部位默认穿的一项；有整套外观可挑时每个部位各记一条。</param>
public sealed record IasPartPreset(string Region, string? Name, int[] Items, int? Outfit = null, bool Default = false);

/// <summary>返回 null 表示沿用按部位合并的开关；空列表表示不做开关差分。</summary>
public delegate Task<IReadOnlyList<IasPartPreset>?> IasPartMenuChooser(IasPartMenuRequest request, CancellationToken token);
