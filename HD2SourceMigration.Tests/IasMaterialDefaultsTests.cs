using System.Buffers.Binary;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

public sealed class IasMaterialDefaultsTests
{
    [Fact]
    public async Task BlinkDoesNotPromoteStockChildrenWithMatchingTextureSlots()
    {
        var dir = Directory.CreateTempSubdirectory("ias-blink-");
        try
        {
            var path = Path.Combine(dir.FullName, "0000000000000001.patch_0");
            var header = new byte[72];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 4026531857u);
            File.WriteAllBytes(path, header);
            var dest = Path.Combine(dir.FullName, "main");
            const ulong mat = MaterialDependencyResolver.MaterialTypeId;
            await new PatchArchiveWriter().WriteAsync(path, dest, [], [
                new(new(mat,1),Material(Parent,(0xe67ac0c7,10)),[],[]),
                new(new(mat,2),Material(Parent,(0xcbde381b,11),(0x848ba63b,10)),[],[]),
                new(new(mat,3),Material(0,(0xff2c91cc,12)),[],[1])]);
            var programs = IasMaterialResolver.MaterialsWithPrograms(Path.Combine(dest, Path.GetFileName(path)));
            Assert.Equal(3UL, Assert.Single(programs));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void PreviewMaskPreservesCoverageAndLace(int stride)
    {
        // Same coverage at opposite phases, then solid and empty lace cells.
        var source = new byte[8*8*stride];
        for (int y=0;y<4;y++)
        {
            source[(y*8+y)*stride]=255;
            source[(y*8+7-y)*stride]=255;
            for (int x=0;x<4;x++) source[((y+4)*8+x)*stride]=255;
        }
        var result = new byte[16];
        IasMaterialResolver.ReduceOpacity(source,stride,8,8,result,2,2,default);
        Assert.Equal(new byte[]{64,64,255,0},new[]{result[0],result[4],result[8],result[12]});
    }

    [Fact]
    public void PreviewMaskIncludesLastRowAndColumn()
    {
        var source = new byte[15];
        source[^1]=255;
        var result = new byte[8];
        IasMaterialResolver.ReduceOpacity(source,1,5,3,result,2,1,default);
        Assert.Equal(0,result[0]);
        Assert.Equal(28,result[4]);
    }

    [Theory]
    [InlineData(1,2048)]
    [InlineData(38,1024)]
    [InlineData(160,512)]
    [InlineData(640,256)]
    public void PreviewBudgetScalesWithMaterialCount(int count,int expected)
    {
        int side=IasMaterialResolver.PreviewSide(count);
        Assert.Equal(expected,side);
        Assert.True(4L*side*side*count<=160L*1024*1024);
    }

    [Fact]
    public void PreviewFiltersThinLinesWithoutTreatingMetalAsOpacity()
    {
        byte[] result=new byte[4];
        IasMaterialResolver.ReduceColor([255,0,0,0, 0,0,255,255],98,2,1,result,1,1,default);
        Assert.Equal(new byte[]{128,0,128,128},result);
        IasMaterialResolver.ReduceColor([12,20,80,0, 12,20,80,0],87,2,1,result,1,1,default);
        Assert.Equal(new byte[]{80,20,12,255},result);
    }

    [Fact]
    public void HigherResolutionKeepsMixedMaskEdgeAndClearsFade()
    {
        var pixels=new byte[64*64*4];
        for(int i=0;i<64*64;i++)
        {
            int row=i/64/2;
            pixels[4*i+3]=(byte)(row<16 ? row*2 : row==16 ? 90 : 255);
        }
        OpacityEdgeFade.CleanPreview(pixels,64,64,32);
        Assert.Equal(0,pixels[31*64*4+3]);
        Assert.Equal(90,pixels[32*64*4+3]);
        Assert.Equal(255,pixels[34*64*4+3]);
    }

	private const ulong Parent = 123;
	private const uint Slot = 10;
	private static readonly StingrayMaterialReferenceReader References = new();

	[Fact]
	public void ReplacesUnchangedTemplateSlotsByKey()
	{
		var defaults = new IasMaterialDefaults();
		defaults.Add(Parent, Material(0, (Slot, 100), (11, 200), (12, 300), (13, 400)),
			Material(0, (13, 0), (12, 300), (Slot, 101), (14, 501)));
		var source = Material(Parent, (14, 500), (13, 400), (12, 300), (11, 200), (Slot, 100));

		var output = defaults.Migrate(source);

		Assert.NotSame(source, output);
		Assert.Equal(Parent, IasMaterialDefaults.ReadParent(output));
		Assert.Equal(new ulong[] { 500, 0, 300, 200, 101 }, References.ReadTextureIds(output));
		Assert.Equal(new ulong[] { 500, 400, 300, 200, 100 }, References.ReadTextureIds(source));
	}

	[Theory]
	[InlineData(Slot, 999UL, Parent)]
	[InlineData(0x4c567810u, 100UL, Parent)]
	[InlineData(0x90b84a53u, 100UL, Parent)]
	[InlineData(0xe67ac0c7u, 100UL, Parent)]
	[InlineData(Slot, 100UL, 456UL)]
	public void KeepsAuthorOverridesProtectedSlotsAndUnknownParents(uint slot, ulong texture, ulong parent)
	{
		var defaults = new IasMaterialDefaults();
		defaults.Add(Parent, Material(0, (slot, 100)), Material(0, (slot, 101)));
		var source = Material(parent, (slot, texture));

		Assert.Same(source, defaults.Migrate(source));
		Assert.Equal(texture, Assert.Single(References.ReadTextureIds(source)));
	}

	[Fact]
	public void MigratesUnparentedMaterialWhenTemplateSlotMatchesUnambiguously()
	{
		var defaults = new IasMaterialDefaults();
		defaults.Add(Parent, Material(0, (Slot, 100), (0xe67ac0c7u, 200)), Material(0, (Slot, 101), (0xe67ac0c7u, 201)));
		var source = Material(0, (0xe67ac0c7u, 200), (Slot, 100), (99, 777));

		var output = defaults.Migrate(source);

		Assert.NotSame(source, output);
		Assert.Equal(0UL, IasMaterialDefaults.ReadParent(output));
		Assert.Equal(new ulong[] { 200, 101, 777 }, References.ReadTextureIds(output));
	}

	[Fact]
	public void SkipsUnparentedMaterialSlotWhenTemplatesDisagree()
	{
		var defaults = new IasMaterialDefaults();
		defaults.Add(Parent, Material(0, (Slot, 100)), Material(0, (Slot, 101)));
		defaults.Add(Parent + 1, Material(0, (Slot, 100)), Material(0, (Slot, 102)));
		var source = Material(0, (Slot, 100));

		Assert.Same(source, defaults.Migrate(source));
		Assert.Equal(100UL, Assert.Single(References.ReadTextureIds(source)));
	}

	[Fact]
	public void MigratesMissingNonAuthoredSlotsFromCurrentParentOrTemplate()
	{
		var defaults = new IasMaterialDefaults();
		defaults.Add(Parent, Material(0, (Slot, 100)), Material(0, (Slot, 101)));
		var source = Material(456, (0xe67ac0c7u, 900), (20, 800), (Slot, 100), (30, 700));
		var currentParentSlots = new Dictionary<uint, ulong>
		{
			[0xe67ac0c7u] = 901,
			[20] = 801,
			[30] = 701,
		};
		var missing = new HashSet<ulong> { 900, 800, 100 };

		var output = defaults.MigrateMissing(source, missing.Contains, currentParentSlots);

		Assert.NotSame(source, output);
		Assert.Equal(new ulong[] { 900, 801, 101, 700 }, References.ReadTextureIds(output));
	}

	[Fact]
	public void MigratesMissingKnownSlotWithOlderUnlistedTextureId()
	{
		var defaults = new IasMaterialDefaults();
		defaults.Add(Parent, Material(0, (Slot, 100)), Material(0, (Slot, 101)));
		var source = Material(0, (Slot, 555), (0xe67ac0c7u, 900));
		var missing = new HashSet<ulong> { 555, 900 };

		var output = defaults.MigrateMissing(source, missing.Contains);

		Assert.NotSame(source, output);
		Assert.Equal(new ulong[] { 101, 900 }, References.ReadTextureIds(output));
	}

	[Theory]
	[InlineData(10u, true, true)]
	[InlineData(10u, false, false)]
	[InlineData(0x4c567810u, true, false)]
	[InlineData(10u, true, true, true)]
	[InlineData(10u, true, false, true, 502)]
	[InlineData(0x90b84a53u, true, false, true)]
	[InlineData(10u, false, false, true)]
	public async Task SplitRigOnlyRestoresAvailableDefaults(uint slot, bool available, bool safe,
		bool flattened = false, int secondDefault = 500)
	{
		var dir = Directory.CreateTempSubdirectory("ias-split-material-");
		try
		{
			const string archive = "0000000000000001";
			var source = Path.Combine(dir.FullName, archive + ".patch_0");
			var header = new byte[72];
			BinaryPrimitives.WriteUInt32LittleEndian(header, 4026531857u);
			File.WriteAllBytes(source, header);
			var mod = Path.Combine(dir.FullName, "main");
			var game = Path.Combine(dir.FullName, "game");
			var writer = new PatchArchiveWriter();
			await writer.WriteAsync(source, mod, [], [
				new(new(MaterialDependencyResolver.MaterialTypeId, 9), Material(flattened ? 0 : Parent, (slot, 900), (11, 800)), [], []),
				new(new(MaterialDependencyResolver.MaterialTypeId, 10), Material(Parent), [], []),
				new(new(MaterialDependencyResolver.MaterialTypeId, 11), Material(Parent + 1), [], []),
				new(new(MaterialDependencyResolver.TextureTypeId, 800), [1], [], [])]);
			await writer.WriteAsync(source, game, [], [
				new(new(MaterialDependencyResolver.MaterialTypeId, Parent), Material(0, (11, 700), (slot, 500)), [], []),
				new(new(MaterialDependencyResolver.MaterialTypeId, Parent + 1), Material(0, (slot, (ulong)secondDefault)), [], []),
				new(new(MaterialDependencyResolver.TextureTypeId, available ? 500UL : 501UL), [1], [], [])]);
			var resolver = new SplitGame(File.ReadAllBytes(Path.Combine(game, Path.GetFileName(source))));
			var file = Path.Combine(mod, Path.GetFileName(source));
			var before = File.ReadAllBytes(file);
			if (!safe)
			{
				await Assert.ThrowsAsync<InvalidDataException>(() => IasSplitMaterialMigration.RepairStagedAsync(mod, resolver, default));
				Assert.Equal(before, File.ReadAllBytes(file));
				return;
			}
			var exported = new IasPackaging.PatchExtractor.RawPatchEntry[]
			{
				new IasPackaging.PatchExtractor.RawPatchEntry(MaterialDependencyResolver.MaterialTypeId, 9, "",
					Material(flattened ? 0 : Parent, (slot, 900), (11, 800)), [], []),
				new(MaterialDependencyResolver.MaterialTypeId, 10, "", Material(Parent), [], []),
				new(MaterialDependencyResolver.MaterialTypeId, 11, "", Material(Parent + 1), [], []),
				new(MaterialDependencyResolver.TextureTypeId, 800, "", [1], [], [])
			};
			await IasPackaging.PatchExtractor.CheckPatchTexturesAsync(exported, [9, 10, 11], resolver, [], default);
			Assert.Equal(1, await IasSplitMaterialMigration.RepairStagedAsync(mod, resolver, default));
			Assert.Equal(0, await IasSplitMaterialMigration.RepairStagedAsync(mod, resolver, default));
			var material = (await new PatchTocScanner().ScanEntriesAsync(file)).Single(e => e.AssetKey.FileId == 9);
			var payload = await new PatchEntryPayloadReader().ReadPayloadAsync(material, default);
			Assert.Equal(new ulong[] { 500, 800 }, References.ReadTextureIds(payload.TocData));
			Assert.Equal(exported[0].TocData, payload.TocData);
		}
		finally { dir.Delete(true); }
	}

	[Fact]
	public async Task TemplateRecoveryNeverReplacesBundledOrCurrentGameTextures()
	{
		var dir = Directory.CreateTempSubdirectory("ias-template-");
		try
		{
			var path = Path.Combine(dir.FullName, "0000000000000001.patch_0");
			var header = new byte[72];
			BinaryPrimitives.WriteUInt32LittleEndian(header, 4026531857u);
			File.WriteAllBytes(path, header);
			var dest = Path.Combine(dir.FullName, "stock");
			await new PatchArchiveWriter().WriteAsync(path, dest, [], [
				new(new(MaterialDependencyResolver.MaterialTypeId, Parent), Material(0, (10, 501), (11, 502), (12, 503)), [], []),
				new(new(MaterialDependencyResolver.TextureTypeId, 101), [1], [], []),
				new(new(MaterialDependencyResolver.TextureTypeId, 503), [1], [], [])]);
			var game = new SplitGame(File.ReadAllBytes(Path.Combine(dest, Path.GetFileName(path))));
			var source = Material(0, (10, 101), (11, 102), (12, 103));
			var warnings = new List<string>();
			var result = await IasMaterialResolver.ResolveAsync(new Dictionary<ulong, byte[]> { [8] = source },
				new HashSet<ulong> { 102 }, IasMaterialResolver.CreateLookup(game), default,
				new Dictionary<ulong, byte[]> { [Parent] = source }, warnings: warnings);
			Assert.Equal(new ulong[] { 101, 102, 503 }, References.ReadTextureIds(result[8]));
			Assert.Equal(new ulong[] { 101, 102, 103 }, References.ReadTextureIds(source));
			Assert.Single(warnings);
		}
		finally { dir.Delete(true); }
	}

	[Theory]
	[InlineData(1408, 0xe67ac0c7u)]
	[InlineData(2548, 0xe67ac0c7u)]
	[InlineData(1248, 0xff2c91ccu)]
	[InlineData(512, 0x848ba63bu)]
	public void PreviewUsesSemanticSlotsWithoutExpandingBakeEligibility(int size, uint key)
	{
		var bytes = Material(Parent, (0x4c567810, 12), (key, 81));
		Array.Resize(ref bytes, size);
		Assert.Equal(81UL, IasMaterialResolver.PreviewSlots(bytes)!.Value.Color);
		Assert.Null(IasMaterialResolver.EditorSlots(bytes));
		Assert.Null(IasMaterialResolver.PreviewSlots(Material(Parent, (key, 0))));
		Assert.Null(IasMaterialResolver.PreviewSlots(Material(Parent, (0xe67ac0c7, 1), (0x848ba63b, 2))));
	}

	[Fact]
	public void LayeredPreviewRequiresMatchingMainColorInputs()
    {
        var material = Material(Parent,(0xff2c91cc,11),(0xe67ac0c7,22),(0xc364cf09,22));
        Assert.Equal(22UL,IasMaterialResolver.PreviewSlots(material)!.Value.Color);
        Assert.Null(IasMaterialResolver.EditorSlots(material));
        Assert.Null(IasMaterialResolver.PreviewSlots(Material(Parent,(0xff2c91cc,11),(0xe67ac0c7,22),(0xc364cf09,33))));
    }

    [Fact]
    public async Task PreviewReadsSplitAndGameTexturesAndIsolatesBrokenInputs()
	{
		var dir = Directory.CreateTempSubdirectory("ias-preview-");
		try
		{
			var path = Path.Combine(dir.FullName, "0000000000000001.patch_0");
			var header = new byte[72];
			BinaryPrimitives.WriteUInt32LittleEndian(header, 4026531857u);
			File.WriteAllBytes(path, header);
			var writer = new PatchArchiveWriter();
			var color = new Hd2TextureAsset();
			color.FromDds(Hd2TextureAsset.BuildDds(2,1,29,[[10,20,30,0,40,50,60,1],[0,0,0,0]]));
			var mask = new Hd2TextureAsset();
			mask.FromDds(Hd2TextureAsset.BuildDds(1,1,87,[[12,34,56,78]]));
			const ulong mat = MaterialDependencyResolver.MaterialTypeId, tex = MaterialDependencyResolver.TextureTypeId;
			await writer.WriteAsync(path, Path.Combine(dir.FullName,"main"), [], [
				new(new(mat,1),Material(Parent,(0xe67ac0c7,10),(0x4c567810,999)),[],[]),
				new(new(mat,2),Material(Parent,(0x848ba63b,10),(0xcbde381b,11)),[],[]),
				new(new(mat,3),Material(Parent,(0xff2c91cc,12)),[],[]),
				new(new(mat,4),new byte[2],[],[]),
				new(new(mat,5),Material(Parent,(0x848ba63b,10),(0xcbde381b,12)),[],[])]);
			await writer.WriteAsync(path, Path.Combine(dir.FullName,"split"), [], [
				new(new(tex,10),color.WriteToc(),[],color.Pixels),
				new(new(tex,12),color.WriteToc(),[],[1])]);
			await writer.WriteAsync(path, Path.Combine(dir.FullName,"game"), [], [
				new(new(tex,11),mask.WriteToc(),[],mask.Pixels)]);
			string FileIn(string name) => Path.Combine(dir.FullName,name,Path.GetFileName(path));
			var scanner = new PatchTocScanner();
			var entries = (await scanner.ScanEntriesAsync(FileIn("main"))).Concat(await scanner.ScanEntriesAsync(FileIn("split"))).ToArray();
			var game = IasMaterialResolver.CreateLookup(new SplitGame(File.ReadAllBytes(FileIn("game")),
				File.ReadAllBytes(FileIn("game")+".gpu_resources")));
			var originals = new Dictionary<string,string>();
			var maps = await IasMaterialResolver.ReadPreviewAsync(entries,[1,2,3,4,5],game,default,originals);
			Assert.Equal(3,maps.Count);
			Assert.Equal(new byte[]{30,20,10,255,60,50,40,255},maps[1].Bgra);
			Assert.Equal(new byte[]{30,20,10,56,60,50,40,56},maps[2].Bgra);
			Assert.Equal(maps[1].Bgra,maps[5].Bgra);
			Assert.Single(await IasMaterialResolver.ReadPreviewAsync(entries,[1],null,default,originals));
			Assert.Empty(await IasMaterialResolver.ReadPreviewAsync([..entries,..entries],[1],game,default,originals));
			await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
				IasMaterialResolver.ReadPreviewAsync(entries,[1],game,new CancellationToken(true),originals));
		}
		finally { dir.Delete(true); }
	}

	private sealed class SplitGame(byte[] data, byte[]? gpu = null) : IGameDataPackageResolver
	{
		public ValueTask<IReadOnlyList<string>> GetPackageNamesAsync(CancellationToken cancellationToken = default) =>
			ValueTask.FromResult<IReadOnlyList<string>>(["0000000000000001"]);
		public ValueTask<GameDataPackageToc?> GetPackageTocAsync(string packageName, CancellationToken cancellationToken = default) =>
			ValueTask.FromResult<GameDataPackageToc?>(new(data, false));
		public ValueTask<byte[]?> GetPackageResourceAsync(string packageName, ulong resourceOffset, uint resourceSize,
			CancellationToken cancellationToken = default) =>
			ValueTask.FromResult<byte[]?>((packageName.EndsWith(".gpu_resources", StringComparison.Ordinal) ? gpu! : data)
				.AsSpan((int)resourceOffset, (int)resourceSize).ToArray());
	}

	private static byte[] Material(ulong parent, params (uint Slot, ulong Texture)[] slots)
	{
		const int keysOffset = 136;
		var valuesOffset = keysOffset + slots.Length * sizeof(uint);
		var bytes = new byte[valuesOffset + slots.Length * sizeof(ulong)];
		BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24), parent);
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(64), slots.Length);
		for (var index = 0; index < slots.Length; index++)
		{
			BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(keysOffset + index * sizeof(uint)), slots[index].Slot);
			BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(valuesOffset + index * sizeof(ulong)), slots[index].Texture);
		}
		return bytes;
	}
}
