using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using Xunit;

namespace HD2ModCore.Tests;

public sealed class IasBootstrapLayoutTests
{
	private const string Starter = "-- HD2-Addon: mods/ias_patch/legacy_start\nreturn true";

	[Theory]
	[InlineData("")]
	[InlineData("Payload/")]
	[InlineData("新目录/")]
	public async Task MatchesOnlyUniqueMdlBytesAndKeepsSharedResources(string prefix)
	{
		using var data = new MemoryStream();
		using var zip = new ZipArchive(data, ZipArchiveMode.Update);
		if (prefix != "")
			Write(zip, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(new
			{
				Options = new[] { new { Default = true, Include = new[] { prefix[..^1] } } }
			}));
		Write(zip, prefix + "a.patch_3", StarterPatch());
		Write(zip, prefix + "a.patch_3.stream", [4]);
		Write(zip, prefix + "b.patch_0", [5]);
		Write(zip, "MDL/" + prefix + "a.patch_3", [1, 2]);
		using var archive = OpenSnapshot(zip);
		var layout = IasBootstrapLayout.Read(archive);
		Assert.Equal(3, layout.Select(true).Count);
		Assert.Same(layout.Native["a.patch_3.stream"], layout.Select(true)["a.patch_3.stream"]);
		Assert.Same(layout.Mdl["a.patch_3"], layout.Select(true)["a.patch_3"]);
		Assert.Equal(Starter, await IasBootSource.ReadMatchingStarterAsync(archive, [1, 2], new(), default));
		Assert.Null(await IasBootSource.ReadMatchingStarterAsync(archive, [2, 1], new(), default));
		using var exportData = new MemoryStream();
		using var export = new ZipArchive(exportData, ZipArchiveMode.Update);
		Write(export, "a.patch_3", [8, 9]);
		Write(export, "b.patch_0", [7]);
		using var skinned = OpenSnapshot(export);
		Assert.Equal(Starter, await IasBootSource.ReadMatchingStarterAsync(archive, [8, 9], new(), default, skinned));
		Assert.Null(await IasBootSource.ReadMatchingStarterAsync(archive, [7], new(), default, skinned));
		Assert.Null(await IasBootSource.ReadMatchingStarterAsync(archive, [8, 0], new(), default, skinned));
		Write(zip, "MDL/" + prefix + "b.patch_0", [1, 2]);
		using var ambiguous = OpenSnapshot(zip);
		Assert.Null(await IasBootSource.ReadMatchingStarterAsync(ambiguous, [1, 2], new(), default));
	}

	private static ZipArchive OpenSnapshot(ZipArchive source)
	{
		var data = new MemoryStream();
		using (var output = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
		{
			foreach (var entry in source.Entries)
			{
				using var input = entry.Open();
				using var target = output.CreateEntry(entry.FullName).Open();
				input.CopyTo(target);
			}
		}
		data.Position = 0;
		return new ZipArchive(data, ZipArchiveMode.Read);
	}

	[Theory]
	[InlineData("../a.patch_0")]
	[InlineData("Elsewhere/b.patch_0")]
	[InlineData("MDL/b.patch_0")]
	[InlineData("A.patch_0")]
	[InlineData("CON.patch_0")]
	public void RejectsUnsafeOrAmbiguousResources(string path)
	{
		using var data = new MemoryStream();
		using var zip = new ZipArchive(data, ZipArchiveMode.Update);
		Write(zip, "a.patch_0", [1]);
		Write(zip, path, [2]);
		Assert.Throws<InvalidDataException>(() => IasBootstrapLayout.Read(zip));
	}

	private static void Write(ZipArchive zip, string path, byte[] bytes)
	{
		using var stream = zip.CreateEntry(path).Open();
		stream.Write(bytes);
	}

	private static byte[] StarterPatch()
	{
		var source = Encoding.UTF8.GetBytes(Starter);
		var patch = new byte[192 + source.Length];
		void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(patch.AsSpan(offset), value);
		void U64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(patch.AsSpan(offset), value);
		U32(0, 0xf0000011);
		U32(4, 1);
		U32(8, 1);
		U64(80, LuaAssetKeys.LuaTypeId);
		U64(88, 1);
		U64(96, 0x00000040_00000010);
		U64(104, IasBootSource.StarterId);
		U64(112, LuaAssetKeys.LuaTypeId);
		U64(120, 184);
		U32(160, (uint)source.Length + 8);
		U32(180, 1);
		U32(184, (uint)source.Length);
		U32(188, LuaResourceFormat.LegacySourceVersion);
		source.CopyTo(patch, 192);
		return patch;
	}
}
