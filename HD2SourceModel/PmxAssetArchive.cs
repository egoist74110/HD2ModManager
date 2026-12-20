using System.IO.Compression;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace HD2SourceModel;

/// <summary>Self-contained MMD ZIP. Only entries referenced by the selected PMX are decoded.</summary>
public sealed partial class PmxAssetArchive : EmbeddedCharacterArchive
{
	internal static HashSet<string> WarmMaterials(string? selection) =>
		new((selection ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
			StringComparer.OrdinalIgnoreCase);

	private const int MaxEncodedTextureBytes = 1040 * 1024 * 1024;
	private readonly SourceCharacter character;
	private readonly string archivePath;
	private readonly bool useShiftJis;
	private readonly IReadOnlyDictionary<string, (int Entry, string Path, float AlphaFactor)> originalImages;
	public string ModelPath { get; }
	public override SourceCharacter Character
	{
		get { ObjectDisposedException.ThrowIf(Disposed, this); return character; }
	}

	private PmxAssetArchive(string modelPath, SourceCharacter character, Dictionary<string, MaterialEntry> assets,
		string archivePath, bool useShiftJis, IReadOnlyDictionary<string, (int Entry, string Path, float AlphaFactor)> originalImages) : base(assets)
		=> (ModelPath, this.character, this.archivePath, this.useShiftJis, this.originalImages) =
			(modelPath, character, archivePath, useShiftJis, originalImages);

	public override SourceBaseImage? ReadOriginalBaseImage(string textureStem)
	{
		ObjectDisposedException.ThrowIf(Disposed, this);
		if (!originalImages.TryGetValue(textureStem, out var source)) return null;
		using var archive = ZipFile.OpenRead(archivePath);
		if (source.Entry >= archive.Entries.Count) throw new InvalidDataException($"PMX 缺少底色贴图：{source.Path}");
		var image = Decode(ReadBytes(archive.Entries[source.Entry], MaxEncodedTextureBytes), source.Path);
		return new(source.Path, image.Width, image.Height, image.Pixels) { AlphaFactor = source.AlphaFactor };
	}

	internal static bool ContainsModel(string path) => ListModels(path).Count != 0;

	public static IReadOnlyList<string> ListModels(string path) => ListModels(path, preferHumanoids: false, default);

	public static IReadOnlyList<string> ListCharacterModels(string path, CancellationToken token = default) =>
		ListModels(path, preferHumanoids: true, token);

	private static IReadOnlyList<string> ListModels(string path, bool preferHumanoids, CancellationToken token)
	{
		if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return [];
		try
		{
			using var archive = ZipFile.OpenRead(path);
			var (gbk, shiftJis) = ReadZipItems(path, archive);
			if (gbk.Concat(shiftJis).Any(e => e.Path.Contains(".patch_", StringComparison.OrdinalIgnoreCase) ||
				e.Path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))) return [];
			var models = gbk.Concat(shiftJis).Where(e => IsModel(e.Path)).DistinctBy(e => e.Index).ToArray();
			var choices = preferHumanoids ? CharacterChoices(models, token) : models;
			return choices.Select(e => NormalizePath(e.Path)).ToArray();
		}
		catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { return []; }
	}

	public static bool IsModel(string path) => path.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase)
		&& !path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase);

	public static IReadOnlyList<string> ReadTextureReferences(string modelPath, CancellationToken token)
	{
		using var reader = new BinaryReader(File.OpenRead(modelPath));
		return new PmxReader(reader).ReadTextureReferences(token);
	}

	public static InvalidDataException ModelSelectionRequired(IReadOnlyList<string> models) =>
		new($"PMX 包含多个角色模型。请在管理器中选择一个，或使用 --model-stem 指定完整包内路径。候选：{string.Join("、", models)}");

	private enum ModelRole { Humanoid, NonHumanoid, Uncertain }

	private static ZipItem[] CharacterChoices(ZipItem[] models, CancellationToken token)
	{
		if (models.Length < 2) return models;
		var profiles = models.Select(item => (Item: item, Role: InspectRole(item, token))).ToArray();
		// With no confirmed character, keep the previous choices. A partially
		// recognized or unreadable model may still be the user's intended input.
		return profiles.Any(profile => profile.Role == ModelRole.Humanoid)
			? profiles.Where(profile => profile.Role != ModelRole.NonHumanoid).Select(profile => profile.Item).ToArray()
			: models;
	}

	private static ModelRole InspectRole(ZipItem item, CancellationToken token)
	{
		token.ThrowIfCancellationRequested();
		try
		{
			using var reader = new BinaryReader(new MemoryStream(ReadBytes(item.Entry), writable: false));
			var pmx = new PmxReader(reader).Read();
			token.ThrowIfCancellationRequested();
			var model = new SourceModelDocument(2, pmx.Name, 0, pmx.Bones, [], [], []);
			var rig = SourceRigRecognition.Analyze(model, pmx.Geometry);
			if (rig.HighConfidence) return ModelRole.Humanoid;
			return rig.Parts.Any(part => part.SelectedBone is not null) ? ModelRole.Uncertain : ModelRole.NonHumanoid;
		}
		catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
		{
			return ModelRole.Uncertain;
		}
	}

	public static PmxAssetArchive Open(string path, string? entryPath = null, bool iasVariants = false) =>
		Open(path, entryPath, iasVariants, Environment.GetEnvironmentVariable("HD2_PMX_WARM_MATERIALS"));

	internal static PmxAssetArchive Open(string path, string? entryPath, bool iasVariants, string? warmMaterials)
	{
		using var archive = ZipFile.OpenRead(path);
		var (gbk, shiftJis) = ReadZipItems(path, archive);
		var models = gbk.Where(e => IsModel(e.Path)).ToArray();
		var alternateModels = shiftJis.Where(e => IsModel(e.Path)).ToArray();
		var candidates = models.Concat(alternateModels).DistinctBy(e => e.Index).ToArray();
		if (entryPath is not null && (string.IsNullOrWhiteSpace(entryPath) || Path.IsPathRooted(entryPath) ||
			entryPath[0] is '/' or '\\' || entryPath.Replace('\\', '/').Split('/').Contains("..")))
			throw new InvalidDataException($"PMX 条目必须是包内相对路径：{entryPath}");
		if (entryPath is null)
			candidates = CharacterChoices(candidates, default);
		var selected = entryPath is null
			? candidates.Length == 1 ? gbk[candidates[0].Index] : null
			: SelectModel(models, entryPath);
		var alternateSelected = entryPath is null
			? selected is null ? null : shiftJis[selected.Index]
			: SelectModel(alternateModels, entryPath);
		if (selected is null && alternateSelected is null)
		{
			if (entryPath is null && candidates.Length > 1)
				throw ModelSelectionRequired(candidates.Select(e => NormalizePath(e.Path)).ToArray());
			throw new InvalidDataException($"PMX ZIP 需要选定一个角色模型，当前找到 {candidates.Length} 个。"
				+ (entryPath is null ? "" : $"请求的条目：{entryPath}。")
				+ $"候选：{string.Join("、", candidates.Select(e => NormalizePath(e.Path)))}");
		}
		if (selected is not null && alternateSelected is not null && selected.Index != alternateSelected.Index)
			throw new InvalidDataException($"PMX 条目在不同文件名编码下对应不同模型：{entryPath}");

		var data = ReadBytes((selected ?? alternateSelected!).Entry);
		using var reader = new BinaryReader(new MemoryStream(data, writable: false));
		var pmx = new PmxReader(reader).Read();
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		hash.AppendData(data);
		int authored = pmx.VisibilityOptions.Count;
		if (iasVariants)
		{
			var selectedItem = selected ?? alternateSelected!;
			var items = selected is null ? shiftJis : gbk;
			pmx = MergeSiblings(pmx, selectedItem, items, default, hash) ?? pmx;
			pmx = InferAccessories(pmx);
			pmx = pmx with { VisibilityOptions = pmx.VisibilityOptions.Select((o, i) =>
				i < authored ? o : o with { InferredPart = true }).ToArray() };
		}
		var referenced = pmx.Materials.Where(m => m.Texture >= 0).GroupBy(m => m.Texture).OrderBy(g => g.Key).ToArray();
		var contents = selected is not null && IsModel(selected.Path) ? new ZipContents(gbk, selected) : null;
		var alternateContents = alternateSelected is not null && IsModel(alternateSelected.Path) ? new ZipContents(shiftJis, alternateSelected) : null;
		var references = referenced.Select(group => pmx.Textures[group.Key]);
		bool useShiftJis = alternateContents is not null && (contents is null ||
			alternateContents.ReferenceMatches(references).CompareTo(contents.ReferenceMatches(references)) > 0);
		var selectedContents = (useShiftJis ? alternateContents : contents)!;
		var diagnostics = new List<SourceModelDiagnostic> { new("PMX_BIND", "采用绑定网格、骨权重和漫反射材质。表情、描边和 toon/sphere 效果不参与普通潜兵写出。") };
		if (useShiftJis)
			diagnostics.Add(new("PMX_ZIP_ENCODING", "未标记为 UTF-8 的条目按 Shift-JIS 解码。"));
		if (pmx.RepairedFootWeights > 0)
			diagnostics.Add(new("PMX_FOOT_WEIGHT_REPAIRED", $"按同材质重合顶点还原了 {pmx.RepairedFootWeights} 个远离脚部的蒙皮权重。"));
		if (pmx.VisibilityOptions.Count > authored)
		{
			diagnostics.Add(new("PMX_IAS_VARIANTS", $"IAS 根据模型结构补充了 {pmx.VisibilityOptions.Count - authored} 个材质选项。"));
			foreach (var option in pmx.VisibilityOptions.Skip(authored))
				hash.AppendData(System.Text.Encoding.UTF8.GetBytes(option.Name));
		}
		var plans = new Dictionary<int, TexturePlan>();
		foreach (var group in referenced)
		{
			var reference = pmx.Textures[group.Key];
			var expected = selectedContents.ReferencePath(reference);
			var entry = ResolveTexture(selectedContents, reference);
			if (entry is null)
			{
				diagnostics.Add(new("PMX_TEXTURE_MISSING", $"{expected}：{string.Join("、", group.Select(m => m.Name))} 改用漫反射纯色。"));
				continue;
			}
			var texturePath = NormalizePath(entry.Path);
			if (texturePath != expected)
				diagnostics.Add(new("PMX_TEXTURE_RELOCATED", $"{expected} → {texturePath}"));
			var bytes = ReadBytes(entry.Entry, MaxEncodedTextureBytes);
			hash.AppendData(bytes);
			var (width, height) = ReadSize(bytes, texturePath);
			plans.Add(group.Key, new(entry, texturePath, width, height, group.Select(m => m.Diffuse).Distinct().Count()));
		}
		if (referenced.Length > 0 && plans.Count == 0)
			throw new InvalidDataException("PMX 缺少全部底色贴图：" +
				string.Join("、", referenced.Select(g => selectedContents.ReferencePath(pmx.Textures[g.Key]))));
		long solidBytes = pmx.Materials.Where(m => !plans.ContainsKey(m.Texture)).Select(m => m.Diffuse).Distinct().Count() * 4L;
		FitTextureBudget(plans.Values, solidBytes);
		var images = new Dictionary<int, SourceRgbaImage>();
		foreach (var (index, plan) in plans)
		{
			var image = Decode(ReadBytes(plan.Item.Entry, MaxEncodedTextureBytes), plan.Path);
			while (image.Width != plan.Width || image.Height != plan.Height) image = image.HalfSize();
			images.Add(index, image);
		}
		var geometry = BakeHighlightLayers(pmx, images, out var bakedLayers);
		var warm = WarmMaterials(warmMaterials);
		var prefix = "pmx_" + Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, 8)).ToLowerInvariant();
		var assets = new Dictionary<string, MaterialEntry>(StringComparer.OrdinalIgnoreCase);
		void Add(string stem, string ext, byte[] bytes)
		{
			var key = $"materials/{stem}.{ext}";
			assets.Add(key, new(key, stem, ext, bytes));
		}
		var variants = new Dictionary<(int Index, Vector4 Factor), (string Name, byte[] Vtf, int Width, int Height)>();
		var originalImages = new Dictionary<string, (int Entry, string Path, float AlphaFactor)>(StringComparer.OrdinalIgnoreCase);
		var names = new List<string>();
		var trianglesByMaterial = geometry.Triangles.ToLookup(t => t.MaterialIndex);
		var revealable = pmx.VisibilityOptions.Where(o => o.ExclusiveGroup != null || !o.DefaultEnabled)
			.SelectMany(o => o.Materials).ToHashSet();
		var solid = new SourceRgbaImage(1, 1, [255, 255, 255, 255]);
		foreach (var material in pmx.Materials)
		{
			var image = images.GetValueOrDefault(material.Texture);
			var diffuse = material.Diffuse;
			if (diffuse.W == 0 && revealable.Contains(names.Count)) diffuse.W = 1;
			var key = (Texture: image is null ? -1 : material.Texture, Diffuse: diffuse);
			if (!variants.TryGetValue(key, out var variant))
			{
				var pixels = image ?? solid;
				var vtf = CreateRgbaVtf(pixels.Width, pixels.Height);
				var factors = new[] { key.Diffuse.X, key.Diffuse.Y, key.Diffuse.Z, key.Diffuse.W };
				for (int i = 0; i < pixels.Pixels.Length; i++)
					vtf[64 + i] = (byte)Math.Round(Math.Clamp(pixels.Pixels[i] * factors[i % 4], 0, 255));
				variant = ($"{prefix}_t{variants.Count}", vtf, pixels.Width, pixels.Height);
				variants.Add(key, variant);
				if (plans.TryGetValue(material.Texture, out var plan))
					originalImages.Add(variant.Name, (plan.Item.Index, plan.Path, diffuse.W));
				Add(variant.Name, "vtf", vtf);
			}
			var name = $"{prefix}_m{names.Count}";
			var vmt = new StringBuilder().AppendLine("VertexLitGeneric").AppendLine("{")
				.AppendLine($"\t\"$basetexture\" \"{variant.Name}\"");
			if (image is not null && warm.Contains(material.Name.Trim()))
			{
				// C 组的线性倍率。按材质派生，保留共享底图和原始透明度。
				vmt.AppendLine("\t\"$color2\" \"[0.6225 0.54 0.51]\"");
				diagnostics.Add(new("PMX_WARM_TINT", $"{name} / {material.Name} 已应用暖肤调色。"));
			}
			var alpha = MaterialAlpha.Measure(variant.Vtf.AsSpan(64), variant.Width, variant.Height,
				geometry.Vertices, trianglesByMaterial[names.Count]);
			if (alpha.Mode == MaterialAlphaMode.Cutout) vmt.AppendLine("\t\"$alphatest\" \"1\"");
			if (alpha.Mode == MaterialAlphaMode.Translucent) vmt.AppendLine("\t\"$translucent\" \"1\"");
			if (alpha.Total > 0 && image is not null)
				diagnostics.Add(new("PMX_ALPHA_MODE", $"{name} / {material.Name} / {plans[material.Texture].Path}："
					+ $"{alpha}，漫反射 alpha {material.Diffuse.W:P2}"));
			if (material.DoubleSided) vmt.AppendLine("\t\"$nocull\" \"1\"");
			Add(name, "vmt", Encoding.UTF8.GetBytes(vmt.AppendLine("}").ToString()));
			names.Add(name);
		}
		var part = geometry.Parts.Single();
		// Multiple equipped PMX models can reuse identical MMD bone names. Keep the spring
		// records and their skinning nodes unique to the model when the runtime matches rigs.
		var bones = pmx.Bones.Select(b => b with
		{
			Namespace = prefix,
			Name = b.Jiggle is null ? b.Name : $"{prefix}_hair_{b.Index}_{b.Name}",
		}).ToArray();
		foreach (var plan in plans.Values.Where(p => p.Width != p.SourceWidth || p.Height != p.SourceHeight))
			diagnostics.Add(new("PMX_TEXTURE_RESIZED", $"{plan.Path}：{plan.SourceWidth}×{plan.SourceHeight} → {plan.Width}×{plan.Height}"));
		foreach (var layer in bakedLayers)
			diagnostics.Add(new("PMX_HIGHLIGHT_BAKED", $"已将重合的高光层 {pmx.Materials[layer].Name} 合入底色。"));
		int springs = bones.Count(b => b.Jiggle is not null);
		if (springs > 0) diagnostics.Add(new("PMX_ACCESSORY_PHYSICS", $"{springs} 根头部或手臂附属骨按 PMX 动态刚体与父子关节转换为弹簧骨。"));
		if (pmx.ReducedWeights > 0) diagnostics.Add(new("PMX_WEIGHTS", $"{pmx.ReducedWeights} 个顶点保留最高三条权重并归一化。"));
		var model = new SourceModelDocument(2, pmx.Name, 0, bones,
			[new(part.BodyPart, [new(part.Model, part.VertexCount, 0, [])])], names, diagnostics)
		{
			MaterialRefs = names.Select(n => new SourceMaterialRef(n, "", 0)).ToArray(),
			VisibilityOptions = pmx.VisibilityOptions,
			PmxPhysics = pmx.Physics,
		};
		var character = new SourceCharacter(model, geometry, part.VertexCount, false) { HasAuthoredPhysics = pmx.HasAuthoredPhysics };
		return new(selectedContents.ModelPath, character, assets, path, useShiftJis, originalImages);
	}

	private static string NormalizePath(string path)
	{
		var parts = new List<string>();
		foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
		{
			if (part == ".") continue;
			if (part != "..") parts.Add(part);
			else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
			else throw new InvalidDataException("PMX 贴图路径超出包根目录。");
		}
		return string.Join('/', parts);
	}

	private static byte[] ReadBytes(ZipArchiveEntry entry, int maxBytes = 128 * 1024 * 1024)
	{
		if (entry.Length <= 0 || entry.Length > maxBytes)
			throw new InvalidDataException($"PMX 包文件大小无效：{entry.FullName}");
		var bytes = new byte[(int)entry.Length];
		using var stream = entry.Open();
		stream.ReadExactly(bytes);
		return bytes;
	}

	private sealed record TexturePlan(ZipItem Item, string Path, int SourceWidth, int SourceHeight, int Variants)
	{
		public int Width { get; private set; } = SourceWidth;
		public int Height { get; private set; } = SourceHeight;
		public long Bytes => Width * (long)Height * 4;
		public void Halve() => (Width, Height) = ((Width + 1) / 2, (Height + 1) / 2);
	}

	private static (int Width, int Height) ReadSize(byte[] bytes, string path)
	{
		int width, height;
		if (path.EndsWith(".tga", StringComparison.OrdinalIgnoreCase))
		{
			if (bytes.Length < 18) throw new InvalidDataException($"PMX TGA 文件头不完整：{path}");
			width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12));
			height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(14));
		}
		else
		{
			using var stream = new MemoryStream(bytes, writable: false);
			using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException($"无法读取 PMX 贴图：{path}");
			(width, height) = (codec.Info.Width, codec.Info.Height);
		}
		SourceRgbaImage.ValidateSize(width, height, $"PMX 源贴图 {path}");
		return (width, height);
	}

	private static void FitTextureBudget(IEnumerable<TexturePlan> plans, long solidBytes)
	{
		var largest = new PriorityQueue<TexturePlan, (long, int)>();
		long decoded = 0, total = solidBytes;
		int order = 0;
		foreach (var p in plans)
		{
			while (Math.Max(p.Width, p.Height) > SourceRgbaImage.MaxSide) p.Halve();
			decoded += p.Bytes;
			total += p.Bytes * (1 + p.Variants);
			largest.Enqueue(p, (-p.Bytes, order++));
		}
		while (decoded > 256L * 1024 * 1024 || total > 512L * 1024 * 1024)
		{
			var p = largest.Dequeue();
			long before = p.Bytes;
			p.Halve();
			decoded -= before - p.Bytes;
			total -= (before - p.Bytes) * (1 + p.Variants);
			largest.Enqueue(p, (-p.Bytes, order++));
		}
	}

	internal static SourceRgbaImage Decode(byte[] data, string path)
	{
		using var stream = new MemoryStream(data, writable: false);
		if (path.EndsWith(".tga", StringComparison.OrdinalIgnoreCase)) return DecodeTga(stream, path);
		using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException($"无法读取 PMX 贴图：{path}");
		var info = codec.Info;
		SourceRgbaImage.ValidateSize(info.Width, info.Height, $"PMX 源贴图 {path}");
		var rgba = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
		if (codec.GetPixels(rgba, out var pixels) != SKCodecResult.Success)
			throw new InvalidDataException($"PMX 贴图解码失败：{path}");
		return new(info.Width, info.Height, pixels);
	}

	private static SourceRgbaImage DecodeTga(Stream input, string path)
	{
		using var r = new BinaryReader(input);
		int idLength = r.ReadByte(), colourMap = r.ReadByte(), type = r.ReadByte();
		input.Position = 12;
		int width = r.ReadUInt16(), height = r.ReadUInt16(), bits = r.ReadByte(), descriptor = r.ReadByte();
		SourceRgbaImage.ValidateSize(width, height, $"PMX 源贴图 {path}");
		if (colourMap != 0 || type is not (2 or 10) || bits is not (24 or 32) || (descriptor & 0xC0) != 0)
			throw new InvalidDataException("仅支持 24/32 位真彩 TGA（原始或 RLE）。");
		input.Position += idLength;
		var pixels = new byte[width * height * 4];
		Span<byte> pixel = stackalloc byte[4];
		pixel[3] = 255;
		int position = 0;
		while (position < width * height)
		{
			int packet = type == 10 ? r.ReadByte() : 0;
			int run = (packet & 127) + 1;
			if (run > width * height - position) throw new InvalidDataException("TGA 数据包越界。");
			for (int n = 0; n < run; n++, position++)
			{
				if (n == 0 || (packet & 128) == 0) input.ReadExactly(pixel[..(bits / 8)]);
				int x = position % width, y = position / width;
				if ((descriptor & 16) != 0) x = width - 1 - x;
				if ((descriptor & 32) == 0) y = height - 1 - y;
				int offset = (y * width + x) * 4;
				pixels[offset] = pixel[2];
				pixels[offset + 1] = pixel[1];
				pixels[offset + 2] = pixel[0];
				pixels[offset + 3] = pixel[3];
			}
		}
		return new(width, height, pixels);
	}
}
