using System.Buffers.Binary;

namespace HD2SourceModel;

public sealed record SourceBaseImage(string Name, int Width, int Height, byte[] Rgba)
{
	public float AlphaFactor { get; init; } = 1;
}

public abstract class EmbeddedCharacterArchive : ISourceAssetArchive
{
	private readonly Dictionary<string, MaterialEntry> _entries;
	private readonly IReadOnlyCollection<ISourceAssetEntry> _entryView;
	protected volatile bool Disposed;
	public IReadOnlyCollection<ISourceAssetEntry> Entries => _entryView;

	protected sealed record MaterialEntry(string Path, string FileName, string Extension, byte[] Data) : ISourceAssetEntry
	{
		public string Directory => "materials";
		public long TotalLength => Data.LongLength;
	}

	protected EmbeddedCharacterArchive(Dictionary<string, MaterialEntry> entries)
	{
		_entries = entries;
		_entryView = Array.AsReadOnly(entries.Values.Cast<ISourceAssetEntry>().ToArray());
	}
	protected static byte[] CreateRgbaVtf(int width, int height)
	{
		const int headerSize = 64;
		var vtf = new byte[headerSize + width * height * 4];
		"VTF\0"u8.CopyTo(vtf);
		BinaryPrimitives.WriteUInt32LittleEndian(vtf.AsSpan(4), 7);
		BinaryPrimitives.WriteUInt32LittleEndian(vtf.AsSpan(8), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(vtf.AsSpan(12), headerSize);
		BinaryPrimitives.WriteUInt16LittleEndian(vtf.AsSpan(16), (ushort)width);
		BinaryPrimitives.WriteUInt16LittleEndian(vtf.AsSpan(18), (ushort)height);
		BinaryPrimitives.WriteUInt16LittleEndian(vtf.AsSpan(24), 1);
		// Format 0 is RGBA8888. This single-mip VTF 7.1 has no low-resolution thumbnail.
		BinaryPrimitives.WriteSingleLittleEndian(vtf.AsSpan(48), 1);
		vtf[56] = 1;
		BinaryPrimitives.WriteUInt32LittleEndian(vtf.AsSpan(57), uint.MaxValue);
		return vtf;
	}

	public abstract SourceCharacter Character { get; }

	/// <summary>Original pixels before material factors, alpha treatment, or texture resizing.</summary>
	public virtual SourceBaseImage? ReadOriginalBaseImage(string textureStem) => null;
	public ISourceAssetEntry? Find(string path)
	{
		ObjectDisposedException.ThrowIf(Disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		return _entries.GetValueOrDefault(path.Replace('\\', '/').TrimStart('/'));
	}

	public IEnumerable<ISourceAssetEntry> WithExtension(string extension)
	{
		ObjectDisposedException.ThrowIf(Disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(extension);
		var wanted = extension.TrimStart('.');
		return _entryView.Where(entry => string.Equals(entry.Extension, wanted, StringComparison.OrdinalIgnoreCase));
	}

	public bool TryRead(ISourceAssetEntry entry, out byte[] data)
	{
		ObjectDisposedException.ThrowIf(Disposed, this);
		ArgumentNullException.ThrowIfNull(entry);
		if (entry is MaterialEntry owned && ReferenceEquals(_entries.GetValueOrDefault(owned.Path), owned))
		{
			data = (byte[])owned.Data.Clone();
			return true;
		}
		data = [];
		return false;
	}

	public byte[] Read(ISourceAssetEntry entry) =>
		TryRead(entry, out var bytes) ? bytes : throw new InvalidDataException("材质条目不属于此模型包。");

	public void Dispose() => Disposed = true;

}
