using System.Buffers.Binary;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.IasPackaging;
using static HD2SourceMigration.IasPackaging.PatchExtractor;

namespace HD2SourceMigration.Tests;

public sealed class IasPatchTextureTests
{
	private sealed class Game(bool contains) : IGameDataPackageResolver
	{
		public ValueTask<IReadOnlyList<string>> GetPackageNamesAsync(CancellationToken cancellationToken = default)
			=> ValueTask.FromResult<IReadOnlyList<string>>(["0123456789abcdef"]);

		public ValueTask<GameDataPackageToc?> GetPackageTocAsync(string packageName, CancellationToken cancellationToken = default)
		{
			using var stream = new MemoryStream();
			using var writer = new BinaryWriter(stream);
			writer.Write(4026531857u);
			writer.Write(1);
			writer.Write(1);
			stream.Position = 72;
			writer.Write(0UL);
			writer.Write(MaterialDependencyResolver.TextureTypeId);
			writer.Write(1UL);
			writer.Write(0x4000000010UL);
			writer.Write(contains ? 99UL : 76UL);
			writer.Write(MaterialDependencyResolver.TextureTypeId);
			writer.Write(new byte[40]);
			writer.Write(1u);
			writer.Write(new byte[20]);
			return ValueTask.FromResult<GameDataPackageToc?>(new(stream.ToArray(), false));
		}

		public ValueTask<byte[]?> GetPackageResourceAsync(string packageName, ulong offset, uint size,
			CancellationToken cancellationToken = default) => throw new NotSupportedException();
	}

	private static RawPatchEntry Material(ulong id, ulong lut, ulong parent = 1, uint slot = MaterialLutSlot)
	{
		var toc = new byte[148];
		BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(24), parent);
		BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(64), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(136), slot);
		BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(140), lut);
		return new(MaterialDependencyResolver.MaterialTypeId, id, "", toc, [], []);
	}

	private static RawPatchEntry Texture(ulong id) => new(MaterialDependencyResolver.TextureTypeId, id, "", [1], [2], []);

	[Theory]
	[InlineData(3, false)]
	[InlineData(60, false)]
	[InlineData(3, true)]
	public async Task OnlyAbsentLutUsesUnanimousExportedPeers(int start, bool inGame)
	{
		var id = (ulong)start;
		var input = Material(id, 99);
		RawPatchEntry[] entries = [input, Material(id+1, 12), Material(id+2, 12), Material(id+3, 13), Texture(12), Texture(13)];
		var warnings = new List<string>();
		await CheckPatchTexturesAsync(entries, [id, id+1, id+2], new Game(inGame), warnings, default);
		Assert.Equal(Material(id, inGame ? 99UL : 12UL).TocData, entries[0].TocData);
		Assert.Equal(Material(id, 99).TocData, input.TocData);
		Assert.Equal(inGame ? 0 : 1, warnings.Count);
	}

	[Theory]
	[InlineData(13, 1, MaterialLutSlot)]
	[InlineData(12, 2, MaterialLutSlot)]
	[InlineData(12, 1, 123u)]
	public async Task AmbiguousOrUnrelatedTexturesAreNeverGuessed(int other, int parent, uint slot)
	{
		RawPatchEntry[] entries = [Material(1, 99, 1, slot), Material(2, 12, 1, slot),
			Material(3, (ulong)other, (ulong)parent, slot), Texture(12), Texture(13)];
		await Assert.ThrowsAsync<InvalidDataException>(() =>
			CheckPatchTexturesAsync(entries, [1,2,3], new Game(false), [], default));
	}
}
