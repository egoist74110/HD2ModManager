namespace HD2SourceMigration.VpkConversion;

// Keep validated DDS data private. Callers may mutate their own byte arrays.
internal sealed class EncodedTextureCache(int capacity)
{
	private readonly LinkedList<string> order = new();
	private readonly Dictionary<string, (LinkedListNode<string> Node, byte[] Bytes)> entries = new();
	private int size;

	public byte[]? Read(string key)
	{
		byte[] bytes;
		lock (entries)
		{
			if (!entries.TryGetValue(key, out var entry)) return null;
			order.Remove(entry.Node);
			order.AddLast(entry.Node);
			bytes = entry.Bytes;
		}
		return (byte[])bytes.Clone();
	}

	public void Store(string key, byte[] bytes)
	{
		if (bytes.Length > capacity) return;
		lock (entries)
		{
			if (entries.ContainsKey(key)) return;
			while (size + bytes.Length > capacity || entries.Count >= 1024)
			{
				var oldest = order.First!.Value;
				order.RemoveFirst();
				size -= entries[oldest].Bytes.Length;
				entries.Remove(oldest);
			}
			entries.Add(key, (order.AddLast(key), (byte[])bytes.Clone()));
			size += bytes.Length;
		}
	}
}
