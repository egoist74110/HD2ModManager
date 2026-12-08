using System.Text;
using static HD2SourceModel.Tests.SourceFormatFixtures;

namespace HD2SourceModel.Tests;

public sealed class GmaArchiveTests
{
	[Fact]
	public void Open_ListsEntriesAndReadsOnlyTheRequestedPayload()
	{
		var bytes = BuildGma(
			new("Models\\Miku.mdl", [1, 2, 3], Crc: 0x55BC801D),
			new("Models/Miku.dx90.vtx", [4, 5]),
			new("README", []));
		WithFile(bytes, path =>
		{
			using var archive = GmaArchive.Open(path);
			Assert.Equal(3, archive.Entries.Count);
			var model = Assert.Single(archive.WithExtension(".MDL"));
			Assert.Same(model, archive.Find("/models/miku.mdl"));
			Assert.Equal("Models/Miku.mdl", model.Path);
			Assert.Equal("Models", model.Directory);
			Assert.Equal("Miku", model.FileName);
			Assert.Equal("mdl", model.Extension);
			Assert.Equal(3L, model.TotalLength);
			var sidecar = Assert.Single(archive.WithExtension("vtx"));
			Assert.Equal("Miku.dx90", sidecar.FileName);
			Assert.Equal(new byte[] { 4, 5 }, archive.Read(sidecar));
			Assert.True(archive.TryRead(model, out var payload));
			Assert.Equal(new byte[] { 1, 2, 3 }, payload);
			var root = Assert.Single(archive.WithExtension("."));
			Assert.Equal(string.Empty, root.Directory);
			Assert.Empty(archive.Read(root));
		});
	}

	[Fact]
	public void TryRead_RejectsCorruptPayloadAndForeignEntries()
	{
		var bytes = BuildGma(new("bad.bin", [1, 2, 4], Crc: 0x55BC801D), new("good.bin", [5, 6]));
		WithFile(bytes, path =>
		{
			using var archive = GmaArchive.Open(path);
			using var other = GmaArchive.Open(path);
			var corrupt = archive.Find("bad.bin")!;
			Assert.False(archive.TryRead(corrupt, out var data));
			Assert.Empty(data);
			Assert.Throws<InvalidDataException>(() => archive.Read(corrupt));
			Assert.False(archive.TryRead(other.Find("good.bin")!, out _));
			Assert.Equal(new byte[] { 5, 6 }, archive.Read(archive.Find("good.bin")!));
		});
	}

	[Fact]
	public void Read_CanReadDifferentOffsetsConcurrently()
	{
		WithFile(BuildGma(new("first.bin", [1]), new("second.bin", [2, 3, 4])), path =>
		{
			using var archive = GmaArchive.Open(path);
			var first = archive.Find("first.bin")!;
			var second = archive.Find("second.bin")!;
			Parallel.For(0, 50, _ =>
			{
				Assert.Equal(new byte[] { 1 }, archive.Read(first));
				Assert.Equal(new byte[] { 2, 3, 4 }, archive.Read(second));
			});
		});
	}

	[Fact]
	public void Dispose_PreventsReadsAndReleasesTheFile()
	{
		WithFile(BuildGma(new FileSpec("file.bin", [1])), path =>
		{
			using var archive = GmaArchive.Open(path);
			var entry = archive.Find("file.bin")!;
			archive.Dispose();
			Assert.Throws<ObjectDisposedException>(() => archive.Read(entry));
			Assert.Throws<ObjectDisposedException>(() => archive.Find(entry.Path));
			using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			Assert.True(exclusive.CanWrite);
		});
	}

	[Theory]
	[InlineData(-1L)]
	[InlineData(0L)]
	[InlineData(10L)]
	[InlineData(long.MaxValue)]
	public void Open_RejectsSizesOutsideThePayload(long declaredLength)
	{
		AssertInvalid(BuildGma(new FileSpec("file.bin", [1, 2, 3], DeclaredLength: declaredLength)));
	}

	[Theory]
	[InlineData("../file.bin")]
	[InlineData("models/../file.bin")]
	[InlineData("/file.bin")]
	[InlineData("models//file.bin")]
	[InlineData("C:\\file.bin")]
	public void Open_RejectsNonRelativeOrAmbiguousPaths(string path)
	{
		AssertInvalid(BuildGma(new FileSpec(path, [1])));
	}

	[Fact]
	public void Open_RejectsDuplicatePaths()
	{
		AssertInvalid(BuildGma(new("Models\\file.bin", [1]), new("models/file.bin", [2])));
	}

	[Fact]
	public void Open_RejectsWrongMagicVersionAndTruncation()
	{
		var bytes = BuildGma(new FileSpec("file.bin", [1]));
		for (var length = 0; length < bytes.Length; length++)
			AssertInvalid(bytes[..length]);
		var badMagic = (byte[])bytes.Clone();
		badMagic[0] = 0;
		AssertInvalid(badMagic);
		bytes[4] = 2;
		AssertInvalid(bytes);
	}

	private static void AssertInvalid(byte[] bytes)
	{
		WithFile(bytes, path =>
		{
			Assert.Throws<InvalidDataException>(() => GmaArchive.Open(path));
			using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			Assert.True(exclusive.CanWrite);
		});
	}

	internal static byte[] BuildGma(params FileSpec[] files)
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		void CString(string value)
		{
			writer.Write(Encoding.UTF8.GetBytes(value));
			writer.Write((byte)0);
		}

		writer.Write("GMAD"u8);
		writer.Write((byte)3);
		writer.Write(0UL);
		writer.Write(0UL);
		CString("required-a");
		CString("required-b");
		CString("");
		CString("Test addon");
		CString("{}");
		CString("Test author");
		writer.Write(1u);
		for (var i = 0; i < files.Length; i++)
		{
			var file = files[i];
			writer.Write((uint)(i + 1));
			CString(file.Path);
			writer.Write(file.DeclaredLength ?? file.Data.LongLength);
			writer.Write(file.Crc);
		}
		writer.Write(0u);
		foreach (var file in files)
			writer.Write(file.Data);
		writer.Write(0u);
		return stream.ToArray();
	}

	internal static void WithFile(byte[] bytes, Action<string> action)
	{
		var path = WriteTempFile(".gma", bytes);
		try
		{
			action(path);
		}
		finally
		{
			File.Delete(path);
		}
	}

	internal sealed record FileSpec(string Path, byte[] Data, uint Crc = 0, long? DeclaredLength = null);
}
