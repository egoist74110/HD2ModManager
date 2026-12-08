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
	private readonly SourceCharacter character;
	private readonly string archivePath;
	private readonly IReadOnlyDictionary<string, (string Entry, string Path)> originalImages;
	public string ModelPath { get; }
	public override SourceCharacter Character
	{
		get { ObjectDisposedException.ThrowIf(Disposed, this); return character; }
	}

	private PmxAssetArchive(string modelPath, SourceCharacter character, Dictionary<string, MaterialEntry> assets,
		string archivePath, IReadOnlyDictionary<string, (string Entry, string Path)> originalImages) : base(assets)
		=> (ModelPath, this.character, this.archivePath, this.originalImages) = (modelPath, character, archivePath, originalImages);

	public override SourceBaseImage? ReadOriginalBaseImage(string textureStem)
	{
		ObjectDisposedException.ThrowIf(Disposed, this);
		if (!originalImages.TryGetValue(textureStem, out var source)) return null;
		using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Read, LegacyZipEncoding);
		var entry = archive.GetEntry(source.Entry) ?? throw new InvalidDataException($"PMX 缺少底色贴图：{source.Path}");
		var image = Decode(ReadBytes(entry), source.Path);
		return new(source.Path, image.Width, image.Height, image.Pixels);
	}

	private static readonly Encoding LegacyZipEncoding = ChineseEncoding();
	private static Encoding ChineseEncoding()
	{
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		return Encoding.GetEncoding(936);
	}

	internal static bool ContainsModel(string path)
	{
		if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
		try
		{
			using var archive = ZipFile.Open(path, ZipArchiveMode.Read, LegacyZipEncoding);
			return archive.Entries.Any(IsModel) && !archive.Entries.Any(e =>
				e.Name.Contains(".patch_", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase));
		}
		catch (InvalidDataException) { return false; }
	}

	private static bool IsModel(ZipArchiveEntry entry) => entry.FullName.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase)
		&& !entry.FullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase);

	public static PmxAssetArchive Open(string path)
	{
		using var archive = ZipFile.Open(path, ZipArchiveMode.Read, LegacyZipEncoding);
		var models = archive.Entries.Where(IsModel).ToArray();
		if (models.Length != 1)
			throw new InvalidDataException($"PMX ZIP 需要包含一个角色模型，当前找到 {models.Length} 个。");
		var modelEntry = models[0];
		var data = ReadBytes(modelEntry);
		using var reader = new BinaryReader(new MemoryStream(data, writable: false));
		var pmx = new PmxReader(reader).Read();
		var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in archive.Entries.Where(e => e.Name.Length > 0))
			if (!entries.TryAdd(NormalizePath(entry.FullName), entry))
				throw new InvalidDataException($"PMX ZIP 包含重复文件：{entry.FullName}");

		var modelPath = NormalizePath(modelEntry.FullName);
		var folder = modelPath[..(modelPath.LastIndexOf('/') + 1)];
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		hash.AppendData(data);
		var plans = new Dictionary<int, TexturePlan>();
		foreach (var group in pmx.Materials.Where(m => m.Texture >= 0).GroupBy(m => m.Texture).OrderBy(g => g.Key))
		{
			var texturePath = NormalizePath(folder + pmx.Textures[group.Key]);
			if (!entries.TryGetValue(texturePath, out var entry)) throw new InvalidDataException($"PMX 缺少底色贴图：{texturePath}");
			var bytes = ReadBytes(entry);
			hash.AppendData(bytes);
			var (width, height) = ReadSize(bytes, texturePath);
			plans.Add(group.Key, new(entry, texturePath, width, height, group.Select(m => m.Diffuse).Distinct().Count()));
		}
		long solidBytes = pmx.Materials.Where(m => m.Texture < 0).Select(m => m.Diffuse).Distinct().Count() * 4L;
		FitTextureBudget(plans.Values, solidBytes);
		var images = new Dictionary<int, Image>();
		foreach (var (index, plan) in plans)
		{
			var image = Decode(ReadBytes(plan.Entry), plan.Path);
			while (image.Width != plan.Width || image.Height != plan.Height) image = HalfSize(image);
			images.Add(index, image);
		}
		var geometry = BakeHighlightLayers(pmx, images, out var bakedLayers);
		var prefix = "pmx_" + Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, 8)).ToLowerInvariant();
		var assets = new Dictionary<string, MaterialEntry>(StringComparer.OrdinalIgnoreCase);
		void Add(string stem, string ext, byte[] bytes)
		{
			var key = $"materials/{stem}.{ext}";
			assets.Add(key, new(key, stem, ext, bytes));
		}
		var variants = new Dictionary<(int Index, Vector4 Factor), (string Name, bool Alpha)>();
		var originalImages = new Dictionary<string, (string Entry, string Path)>(StringComparer.OrdinalIgnoreCase);
		var names = new List<string>();
		foreach (var material in pmx.Materials)
		{
			var key = (material.Texture, material.Diffuse);
			if (!variants.TryGetValue(key, out var variant))
			{
				var image = material.Texture < 0 ? new Image(1, 1, [255, 255, 255, 255]) : images[material.Texture];
				var vtf = CreateRgbaVtf(image.Width, image.Height);
				var factors = new[] { key.Diffuse.X, key.Diffuse.Y, key.Diffuse.Z, key.Diffuse.W };
				bool alpha = false;
				for (int i = 0; i < image.Pixels.Length; i++)
				{
					var value = (byte)Math.Round(Math.Clamp(image.Pixels[i] * factors[i % 4], 0, 255));
					vtf[64 + i] = value;
					if (i % 4 == 3 && value != 255) alpha = true;
				}
				variant = ($"{prefix}_t{variants.Count}", alpha);
				variants.Add(key, variant);
				if (plans.TryGetValue(material.Texture, out var plan))
					originalImages.Add(variant.Name, (plan.Entry.FullName, plan.Path));
				Add(variant.Name, "vtf", vtf);
			}
			var name = $"{prefix}_m{names.Count}";
			var vmt = new StringBuilder().AppendLine("VertexLitGeneric").AppendLine("{")
				.AppendLine($"\t\"$basetexture\" \"{variant.Name}\"");
			if (variant.Alpha) vmt.AppendLine("\t\"$translucent\" \"1\"");
			if (material.DoubleSided) vmt.AppendLine("\t\"$nocull\" \"1\"");
			Add(name, "vmt", Encoding.UTF8.GetBytes(vmt.AppendLine("}").ToString()));
			names.Add(name);
		}
		var part = geometry.Parts.Single();
		// Multiple equipped PMX models can reuse identical MMD bone names. Keep the spring
		// records and their skinning nodes unique to the model when the runtime matches rigs.
		var bones = pmx.Bones.Select(b => b.Jiggle is null ? b :
			b with { Name = $"{prefix}_hair_{b.Index}_{b.Name}" }).ToArray();
		var diagnostics = new List<SourceModelDiagnostic> { new("PMX_BIND", "采用绑定网格、骨权重和漫反射材质。表情、描边和 toon/sphere 效果不参与普通潜兵写出。") };
		foreach (var plan in plans.Values.Where(p => p.Width != p.SourceWidth || p.Height != p.SourceHeight))
			diagnostics.Add(new("PMX_TEXTURE_RESIZED", $"{plan.Path}：{plan.SourceWidth}×{plan.SourceHeight} → {plan.Width}×{plan.Height}"));
		foreach (var layer in bakedLayers)
			diagnostics.Add(new("PMX_HIGHLIGHT_BAKED", $"已将重合的高光层 {pmx.Materials[layer].Name} 合入底色。"));
		int springs = bones.Count(b => b.Jiggle is not null);
		if (springs > 0) diagnostics.Add(new("PMX_ACCESSORY_PHYSICS", $"{springs} 根头部或手臂附属骨按 PMX 动态刚体与父子关节转换为弹簧骨。"));
		if (pmx.ReducedWeights > 0) diagnostics.Add(new("PMX_WEIGHTS", $"{pmx.ReducedWeights} 个顶点保留最高三条权重并归一化。"));
		var model = new SourceModelDocument(2, pmx.Name, 0, bones,
			[new(part.BodyPart, [new(part.Model, part.VertexCount, 0, [])])], names, diagnostics)
		{ MaterialRefs = names.Select(n => new SourceMaterialRef(n, "", 0)).ToArray() };
		var character = new SourceCharacter(model, geometry, part.VertexCount, false) { HasAuthoredPhysics = pmx.HasAuthoredPhysics };
		return new(modelPath, character, assets, path, originalImages);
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

	private static byte[] ReadBytes(ZipArchiveEntry entry)
	{
		if (entry.Length is <= 0 or > 134_217_728) throw new InvalidDataException($"PMX 包文件大小无效：{entry.FullName}");
		var bytes = new byte[(int)entry.Length];
		using var stream = entry.Open();
		stream.ReadExactly(bytes);
		return bytes;
	}

	private sealed record Image(int Width, int Height, byte[] Pixels);
	private sealed record TexturePlan(ZipArchiveEntry Entry, string Path, int SourceWidth, int SourceHeight, int Variants)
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
		if (width is <= 0 or > 8192 || height is <= 0 or > 8192)
			throw new InvalidDataException($"PMX 源贴图 {path} 为 {width}×{height}，支持的单边范围为 1–8192。");
		return (width, height);
	}

	private static void FitTextureBudget(IEnumerable<TexturePlan> plans, long solidBytes)
	{
		var largest = new PriorityQueue<TexturePlan, (long, int)>();
		long decoded = 0, total = solidBytes;
		int order = 0;
		foreach (var p in plans)
		{
			while (Math.Max(p.Width, p.Height) > 4096) p.Halve();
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

	private static Image HalfSize(Image image)
	{
		int width = (image.Width + 1) / 2, height = (image.Height + 1) / 2;
		var dst = new byte[width * height * 4];
		var src = image.Pixels;
		for (int y = 0; y < height; y++)
		for (int x = 0; x < width; x++)
		{
			int r = 0, g = 0, b = 0, alpha = 0, count = 0;
			for (int sy = y * 2; sy < Math.Min(y * 2 + 2, image.Height); sy++)
			for (int sx = x * 2; sx < Math.Min(x * 2 + 2, image.Width); sx++)
			{
				int i = (sy * image.Width + sx) * 4, a = src[i + 3];
				r += src[i] * a; g += src[i + 1] * a; b += src[i + 2] * a;
				alpha += a; count++;
			}
			int at = (y * width + x) * 4;
			if (alpha > 0)
			{
				dst[at] = (byte)((r + alpha / 2) / alpha);
				dst[at + 1] = (byte)((g + alpha / 2) / alpha);
				dst[at + 2] = (byte)((b + alpha / 2) / alpha);
			}
			dst[at + 3] = (byte)((alpha + count / 2) / count);
		}
		return new(width, height, dst);
	}

	private static Image Decode(byte[] data, string path)
	{
		using var stream = new MemoryStream(data, writable: false);
		if (path.EndsWith(".tga", StringComparison.OrdinalIgnoreCase)) return DecodeTga(stream);
		using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException($"无法读取 PMX 贴图：{path}");
		var info = codec.Info;
		var rgba = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
		if (codec.GetPixels(rgba, out var pixels) != SKCodecResult.Success)
			throw new InvalidDataException($"PMX 贴图解码失败：{path}");
		return new(info.Width, info.Height, pixels);
	}

	private static Image DecodeTga(Stream input)
	{
		using var r = new BinaryReader(input);
		int idLength = r.ReadByte(), colourMap = r.ReadByte(), type = r.ReadByte();
		input.Position = 12;
		int width = r.ReadUInt16(), height = r.ReadUInt16(), bits = r.ReadByte(), descriptor = r.ReadByte();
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
