using System.Text;

namespace HD2SourceModel;

/// <summary>Read-only access to the embedded files of a raw Garry's Mod GMAD v3 archive.</summary>
public sealed class GmaArchive : ISourceAssetArchive
{
	private const uint Magic = 0x44414D47;
	private const byte Version = 3;
	private const int FooterSize = sizeof(uint);
	private const int EntryFieldsSize = sizeof(long) + sizeof(uint);
	private const int MaxStringBytes = 1024 * 1024;
	private static readonly UTF8Encoding StrictUtf8 = new(false, true);
	private static readonly uint[] CrcTable = CreateCrcTable();

	private readonly FileStream _stream;
	private readonly Dictionary<string, ISourceAssetEntry> _entries;
	private readonly long _payloadStart;
	private readonly object _streamLock = new();
	private volatile bool _disposed;

	private sealed record Entry(
		string Path, string Extension, string Directory, string FileName,
		long TotalLength, long Offset, uint Crc) : ISourceAssetEntry;

	private GmaArchive(FileStream stream, Dictionary<string, ISourceAssetEntry> entries)
	{
		_stream = stream;
		_entries = entries;
		_payloadStart = stream.Position;
	}

	public IReadOnlyCollection<ISourceAssetEntry> Entries => _entries.Values;

	public static GmaArchive Open(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		var stream = File.OpenRead(path);
		try
		{
			using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
			return new GmaArchive(stream, ReadDirectory(reader));
		}
		catch (Exception ex)
		{
			stream.Dispose();
			if (ex is EndOfStreamException or DecoderFallbackException)
				throw new InvalidDataException($"Invalid GMA directory: {path}", ex);
			throw;
		}
	}

	private static Dictionary<string, ISourceAssetEntry> ReadDirectory(BinaryReader reader)
	{
		var stream = reader.BaseStream;
		if (reader.ReadUInt32() != Magic || reader.ReadByte() != Version)
			throw new InvalidDataException("Expected a raw GMAD v3 archive.");

		_ = reader.ReadUInt64(); // Steam ID
		_ = reader.ReadUInt64(); // Timestamp
		var payloadEnd = stream.Length - FooterSize;
		while (ReadString(reader, payloadEnd))
		{
			// Required content names are terminated by an empty string.
		}
		_ = ReadString(reader, payloadEnd); // Title
		_ = ReadString(reader, payloadEnd); // Description
		_ = ReadString(reader, payloadEnd); // Author
		_ = reader.ReadUInt32(); // Addon version

		var entries = new Dictionary<string, ISourceAssetEntry>(StringComparer.OrdinalIgnoreCase);
		using var pathBuffer = new MemoryStream();
		long payloadLength = 0;
		uint expectedIndex = 1;
		while (true)
		{
			// Every payload is contiguous and follows the directory. Keep its declared bytes
			// (plus the footer) out of the remaining directory budget as soon as the size is known.
			var directoryLimit = payloadEnd - payloadLength;
			if (directoryLimit - stream.Position < sizeof(uint))
				throw new InvalidDataException("GMA directory or payload is truncated.");
			var index = reader.ReadUInt32();
			if (index == 0)
				break;
			if (index != expectedIndex++)
				throw new InvalidDataException("GMA entries must have sequential file numbers.");

			pathBuffer.SetLength(0);
			ReadString(reader, directoryLimit - EntryFieldsSize, pathBuffer);
			var path = StrictUtf8.GetString(pathBuffer.GetBuffer().AsSpan(0, (int)pathBuffer.Length)).Replace('\\', '/');
			if (path.Contains(':') || path.Any(char.IsControl) ||
				path.Split('/').Any(part => part is "" or "." or ".."))
				throw new InvalidDataException($"Invalid GMA entry path: {path}");
			var length = reader.ReadInt64();
			var crc = reader.ReadUInt32();
			if (length < 0 || length > directoryLimit - stream.Position)
				throw new InvalidDataException($"GMA entry size is out of bounds: {path}");

			var separator = path.LastIndexOf('/');
			var file = path[(separator + 1)..];
			var dot = file.LastIndexOf('.');
			var entry = new Entry(path, dot > 0 ? file[(dot + 1)..] : string.Empty,
				separator >= 0 ? path[..separator] : string.Empty,
				dot > 0 ? file[..dot] : file, length, payloadLength, crc);
			if (!entries.TryAdd(path, entry))
				throw new InvalidDataException($"Duplicate GMA entry path: {path}");
			payloadLength += length;
		}

		if (stream.Position != payloadEnd - payloadLength)
			throw new InvalidDataException("GMA file sizes do not match the payload area.");
		return entries;
	}

	// Return whether the string is nonempty. Header strings can be skipped without allocating.
	private static bool ReadString(BinaryReader reader, long limit, MemoryStream? bytes = null)
	{
		var start = reader.BaseStream.Position;
		var end = start + Math.Min(limit - start, MaxStringBytes);
		while (reader.BaseStream.Position < end)
		{
			var value = reader.ReadByte();
			if (value == 0)
				return reader.BaseStream.Position != start + 1;
			bytes?.WriteByte(value);
		}
		throw new InvalidDataException("GMA directory contains an oversized or unterminated string.");
	}

	public ISourceAssetEntry? Find(string path)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		return _entries.GetValueOrDefault(path.Replace('\\', '/').TrimStart('/'));
	}

	public IEnumerable<ISourceAssetEntry> WithExtension(string extension)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(extension);
		var wanted = extension.TrimStart('.');
		return _entries.Values.Where(entry => string.Equals(entry.Extension, wanted, StringComparison.OrdinalIgnoreCase));
	}

	public bool TryRead(ISourceAssetEntry entry, out byte[] data)
	{
		ArgumentNullException.ThrowIfNull(entry);
		lock (_streamLock)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			data = [];
			if (entry is not Entry owned || !ReferenceEquals(_entries.GetValueOrDefault(owned.Path), owned))
				return false;
			var offset = _payloadStart + owned.Offset;
			if (owned.TotalLength > Array.MaxLength || owned.TotalLength > _stream.Length - FooterSize - offset)
				return false;

			var payload = new byte[(int)owned.TotalLength];
			_stream.Position = offset;
			try
			{
				_stream.ReadExactly(payload);
			}
			catch (EndOfStreamException)
			{
				return false;
			}

			// gmad -nocrc writes zeroes in the per-file CRC fields.
			if (owned.Crc != 0 && ComputeCrc(payload) != owned.Crc)
				return false;
			data = payload;
			return true;
		}
	}

	public byte[] Read(ISourceAssetEntry entry) =>
		TryRead(entry, out var data)
			? data
			: throw new InvalidDataException($"Unable to read GMA entry: {entry.Path}");

	public void Dispose()
	{
		lock (_streamLock)
		{
			if (_disposed)
				return;
			_disposed = true;
			_stream.Dispose();
		}
	}

	private static uint[] CreateCrcTable()
	{
		var table = new uint[256];
		for (uint i = 0; i < table.Length; i++)
		{
			var crc = i;
			for (var bit = 0; bit < 8; bit++)
				crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
			table[i] = crc;
		}
		return table;
	}

	private static uint ComputeCrc(ReadOnlySpan<byte> data)
	{
		var crc = uint.MaxValue;
		foreach (var value in data)
			crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ value)];
		return ~crc;
	}
}
