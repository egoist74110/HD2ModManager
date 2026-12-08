using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HD2SourceModel;

public sealed partial class PmxAssetArchive
{
	private static readonly Encoding Gbk;
	private static readonly Encoding ShiftJis;

	static PmxAssetArchive()
	{
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		Gbk = Encoding.GetEncoding(936);
		ShiftJis = Encoding.GetEncoding(932);
	}

	private sealed record ZipItem(ZipArchiveEntry Entry, string Path, int Index);

	private sealed class ZipContents(IReadOnlyList<ZipItem> items, ZipItem model)
	{
		public string ModelPath { get; } = NormalizePath(model.Path);
		private readonly ILookup<string, ZipItem> paths = items
			.Where(e => IsFile(e.Path) && !e.Path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
			.ToLookup(e => NormalizePath(e.Path), StringComparer.OrdinalIgnoreCase);

		private string Folder => ModelPath[..(ModelPath.LastIndexOf('/') + 1)];
		public string ReferencePath(string reference) => NormalizePath(Folder + reference);

		public IEnumerable<ZipItem> FindTexture(string reference, out int rank)
		{
			var path = ReferencePath(reference);
			var samePath = paths[path];
			var exact = samePath.Where(e => NormalizePath(e.Path) == path).ToArray();
			rank = 4;
			if (exact.Length > 0) return exact;
			rank = 3;
			if (samePath.Any()) return samePath;

			// Windows exporters can leave trailing spaces on PMX texture references.
			var filename = Path.GetFileName(path).TrimEnd();
			var candidates = paths.Where(g => Path.GetFileName(g.Key).TrimEnd().Equals(filename, StringComparison.OrdinalIgnoreCase));
			var local = candidates.Where(g => g.Key.StartsWith(Folder, StringComparison.OrdinalIgnoreCase))
				.SelectMany(g => g).ToArray();
			rank = 2;
			if (local.Length > 0) return local;
			rank = 1;
			return candidates.SelectMany(g => g);
		}

		public (int Total, int Exact, int CaseInsensitive, int Local) ReferenceMatches(IEnumerable<string> references)
		{
			var matches = new int[5];
			foreach (var reference in references)
			{
				var entries = FindTexture(reference, out int rank).Take(2);
				if (entries.Count() == 1) matches[rank]++;
			}
			return (matches.Sum(), matches[4], matches[3], matches[2]);
		}
	}

	private static ZipItem? SelectModel(IReadOnlyList<ZipItem> models, string requested)
	{
		var path = NormalizePath(requested);
		var exact = models.Where(e => NormalizePath(e.Path) == path).ToArray();
		if (exact.Length == 1) return exact[0];
		var matches = models.Where(e => NormalizePath(e.Path).Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
		return matches.Length == 1 ? matches[0] : null;
	}

	private static ZipItem? ResolveTexture(ZipContents contents, string reference)
	{
		var candidates = contents.FindTexture(reference, out int rank)
			.OrderBy(e => NormalizePath(e.Path).Count(c => c == '/'))
			.ThenBy(e => e.Path, StringComparer.Ordinal).ToArray();
		if (candidates.Length < 2) return candidates.FirstOrDefault();

		// A copied asset is interchangeable only after verifying its full content.
		// Exact/case-insensitive path collisions still indicate duplicate archive entries.
		if (rank <= 2 && candidates[0].Entry.Length <= MaxEncodedTextureBytes &&
			candidates.All(e => e.Entry.Length == candidates[0].Entry.Length))
		{
			static byte[] Digest(ZipArchiveEntry entry)
			{
				using var stream = entry.Open();
				return SHA256.HashData(stream);
			}
			var digest = Digest(candidates[0].Entry);
			if (candidates.Skip(1).All(e => Digest(e.Entry).AsSpan().SequenceEqual(digest)))
				return candidates[0];
		}

		throw new InvalidDataException($"PMX 底色贴图路径有歧义：{contents.ReferencePath(reference)}；候选："
			+ string.Join("、", candidates.Select(e => e.Path)));
	}

	private static bool IsFile(string path) => path.Length > 0 && path[^1] is not ('/' or '\\');

	// On .NET 7/8 the supplied ZipArchive encoding overrides the UTF-8 flag.
	// Read names from the central directory and leave data extraction to ZipArchive.
	private static (ZipItem[] Gbk, ZipItem[] ShiftJis) ReadZipItems(string path, ZipArchive zip)
	{
		using var stream = File.OpenRead(path);
		stream.Position = CentralDirectoryOffset(stream);
		var entries = zip.Entries;
		var gbk = new ZipItem[entries.Count];
		var shiftJis = new ZipItem[entries.Count];
		Span<byte> header = stackalloc byte[46];
		for (int i = 0; i < entries.Count; i++)
		{
			stream.ReadExactly(header);
			if (ReadUInt32LittleEndian(header) != 0x02014b50)
				throw new InvalidDataException("PMX ZIP 中央目录条目无效。");
			bool utf8 = (ReadUInt16LittleEndian(header[8..]) & (1 << 11)) != 0;
			var name = new byte[ReadUInt16LittleEndian(header[28..])];
			stream.ReadExactly(name);
			stream.Position += ReadUInt16LittleEndian(header[30..]) + ReadUInt16LittleEndian(header[32..]);
			var gbkPath = (utf8 ? Encoding.UTF8 : Gbk).GetString(name);
			gbk[i] = new(entries[i], gbkPath, i);
			shiftJis[i] = utf8 ? gbk[i] : new(entries[i], ShiftJis.GetString(name), i);
		}
		return (gbk, shiftJis);
	}

	private static long CentralDirectoryOffset(Stream stream)
	{
		const int endRecordSize = 22;
		var tail = new byte[Math.Min(ushort.MaxValue + endRecordSize, stream.Length)];
		var tailOffset = stream.Length - tail.Length;
		stream.Position = tailOffset;
		stream.ReadExactly(tail);
		Span<byte> locator = stackalloc byte[20];
		Span<byte> end64 = stackalloc byte[56];
		for (int i = tail.Length - endRecordSize; i >= 0; i--)
		{
			var end = tail.AsSpan(i);
			if (ReadUInt32LittleEndian(end) != 0x06054b50 ||
				end.Length != endRecordSize + ReadUInt16LittleEndian(end[20..])) continue;
			var offset = ReadUInt32LittleEndian(end[16..]);
			if (offset != uint.MaxValue && ReadUInt32LittleEndian(end[12..]) != uint.MaxValue &&
				ReadUInt16LittleEndian(end[10..]) != ushort.MaxValue)
				return offset;

			// ZIP64 keeps the central directory offset in its extended end record.
			var locatorOffset = tailOffset + i - 20;
			if (locatorOffset < 0) break;
			stream.Position = locatorOffset;
			stream.ReadExactly(locator);
			if (ReadUInt32LittleEndian(locator) != 0x07064b50) return offset;
			long end64Offset = ReadInt64LittleEndian(locator[8..]);
			if (end64Offset < 0 || end64Offset > locatorOffset - 56) break;
			stream.Position = end64Offset;
			stream.ReadExactly(end64);
			long directory = ReadInt64LittleEndian(end64[48..]);
			if (ReadUInt32LittleEndian(end64) == 0x06064b50 && directory >= 0 && directory <= end64Offset)
				return directory;
			break;
		}
		throw new InvalidDataException("PMX ZIP 中央目录结束记录无效。");
	}

	/// <summary>Stage the chosen PMX and its companion files for callers that import a single-model ZIP.</summary>
	public void CopySelectedModel(string destination)
	{
		ObjectDisposedException.ThrowIf(Disposed, this);
		using var source = ZipFile.OpenRead(archivePath);
		var (gbk, shiftJis) = ReadZipItems(archivePath, source);
		using var target = ZipFile.Open(destination, ZipArchiveMode.Create, Encoding.UTF8);
		foreach (var item in useShiftJis ? shiftJis : gbk)
		{
			if (!IsFile(item.Path) || (IsModel(item.Path) && NormalizePath(item.Path) != ModelPath)) continue;
			using var input = item.Entry.Open();
			using var output = target.CreateEntry(item.Path).Open();
			input.CopyTo(output);
		}
	}
}
