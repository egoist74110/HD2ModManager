using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.IasPackaging;

namespace HD2SourceMigration.Tests;

public sealed class IasPatchManifestTests : IDisposable
{
	private readonly string _root = Directory.CreateTempSubdirectory().FullName;
	private const string Options = """
		{"options":[{"name":"袖口","subOptions":[{"include":["A"]},{"include":["B"]}]}]}
		""";

	[Theory]
	[InlineData(1, true)]
	[InlineData(2, false)]
	public void SameFileNameNeedsSameUnit(int secondId, bool matched)
	{
		var first = Patch("A", 1);
		Patch("B", secondId);
		Assert.Equal(matched, IasPatchManifest.Read(_root, default) is not null);
		File.WriteAllText(Path.Combine(_root, "manifest.json"), Options);
		var plan = IasPatchManifest.Read(_root, default);
		if (matched) Assert.Equal(first, Assert.Single(Assert.IsType<IasPatchManifest>(plan).DefaultFiles));
		else Assert.Null(plan);
	}

	[Fact]
	public void IdenticalSkeletonResourcesDoNotPinAPartChoice()
	{
		ulong unit = HD2ModAdaptation.PatchReconstruction.UnitMesh.PatchUnitMeshReader.UnitTypeId,
			bone = HD2ModAdaptation.PatchReconstruction.UnitMesh.PatchUnitMeshReader.BoneTypeId;
		var keys = new HashSet<HD2ModAdaptation.PatchReconstruction.AssetKey> { new(unit, 1), new(bone, 1) };
		Dictionary<HD2ModAdaptation.PatchReconstruction.AssetKey, PatchExtractor.RawPatchEntry> Choice(byte mesh, byte skeleton) => new()
		{
			[new(unit, 1)] = new(unit, 1, "a", [mesh], [], []),
			[new(bone, 1)] = new(bone, 1, "a", [skeleton], [], []),
		};
		Assert.True(PatchExtractor.OnlyUnitsDiffer(keys, () => [Choice(1, 9), Choice(2, 9)]));
		Assert.False(PatchExtractor.OnlyUnitsDiffer(keys, () => [Choice(1, 9), Choice(2, 8)]));
		Assert.False(PatchExtractor.OnlyUnitsDiffer(
			new HashSet<HD2ModAdaptation.PatchReconstruction.AssetKey> { new(unit, 1), new(2, 1) }, () => []));
	}

	[Fact]
	public void UpdatesInOneDirectoryStayTogetherEvenWithBrokenManifest()
	{
		var first = Patch("A", 1);
		var second = Path.ChangeExtension(first, "patch_1");
		File.Copy(first, second);
		Assert.Null(IasPatchManifest.Read(_root, default));
		File.WriteAllText(Path.Combine(_root, "manifest.json"), "{");
		Patch("Z", 1);
		var plan = Assert.IsType<IasPatchManifest>(IasPatchManifest.Read(_root, default));
		Assert.Equal(new[] { first, second }, plan.DefaultFiles);
	}

	[Fact]
	public void IncludeCannotLeaveRoot()
	{
		Patch("A", 1);
		File.WriteAllText(Path.Combine(_root, "manifest.json"), Options.Replace("B", "../B"));
		Assert.Throws<InvalidDataException>(() => IasPatchManifest.Read(_root, default));
	}

	[Theory]
	[InlineData(false, "toc")]
	[InlineData(true, "toc")]
	[InlineData(false, "gpu")]
	[InlineData(true, "gpu")]
	[InlineData(false, "stream")]
	[InlineData(true, "stream")]
	[InlineData(false, "same")]
	[InlineData(true, "same")]
	public async Task AlternativeMustAgreeWithEffectiveDefaultsInEitherOrder(bool reverse, string difference)
	{
		var plan = new IasPatchManifest();
		var key = new AssetKey(0xeac0b497876adedf, 42);
		var template = Path.Combine(_root, "123456789abcdef0.patch_0");
		var header = new byte[72];
		BitConverter.GetBytes(0xF0000011u).CopyTo(header, 0);
		File.WriteAllBytes(template, header);
		async Task<string> Material(string folder, string change)
		{
			var dir = Path.Combine(_root, folder);
			await new PatchArchiveWriter().WriteAsync(template, dir, [],
				[new(key, [Value("toc")], [Value("stream")], [Value("gpu")])]);
			return Path.Combine(dir, Path.GetFileName(template));
			byte Value(string channel) => (byte)(change == channel ? 2 : 1);
		}
		var unit = Patch("unit", 1);
		var alternate = await Material("alternate", difference);
		var initial = await Material("initial", "toc");
		var effective = await Material("effective", "same");
		// 单选分组只含材质。保留默认项间的正常覆盖，单独验证备选依赖。
		plan.Families.Add(new("base", [new("default", [initial])]));
		plan.Families.Add(new("update", [new("default", [effective])]));
		plan.Families.Insert(reverse ? 0 : 2, new("parts", [new("first", [unit]), new("other", [unit, alternate])]));
		var looks = new List<PatchExtractor.Look>();
		Dictionary<AssetKey, PatchExtractor.RawPatchEntry> Read() =>
			PatchExtractor.ReadOptions(plan, new(), [1], looks, [], default);
		if (difference != "same")
		{
			Assert.Contains("parts / other", Assert.Throws<InvalidDataException>(Read).Message);
			return;
		}
		Assert.Equal(new byte[] { 1 }, Read()[key].TocData);
		Assert.Equal(2, looks.Count);
	}

	private string Patch(string folder, int id)
	{
		var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, folder)).FullName, "0123456789abcdef.patch_0");
		using var writer = new BinaryWriter(File.Create(path));
		writer.Write(4026531857u);
		writer.Write(1);
		writer.Write(1);
		writer.BaseStream.Position = 72;
		writer.Write(0UL);
		writer.Write(0xe0a48d0be9a7453fUL);
		writer.Write(1UL);
		writer.Write(0x4000000010UL);
		writer.Write((ulong)id);
		writer.Write(0xe0a48d0be9a7453fUL);
		writer.Write(new byte[64]);
		return path;
	}

	public void Dispose() => Directory.Delete(_root, true);
}
