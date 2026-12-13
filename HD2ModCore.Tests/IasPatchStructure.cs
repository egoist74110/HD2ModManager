using HD2ModAdaptation.PatchReconstruction;

namespace HD2ModCore.Tests;

internal static class IasPatchStructure
{
    public static void Validate(string path, IReadOnlyList<PatchTocEntry> entries)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (reader.ReadUInt32() != 4026531857) throw new InvalidDataException($"{path}: invalid magic");
        int types = checked((int)reader.ReadUInt32());
        if (reader.ReadUInt32() != entries.Count || entries.Count == 0)
            throw new InvalidDataException($"{path}: invalid entry count");

        // Read the two supported layouts independently of the scanner's score heuristic.
        var counts = entries.GroupBy(e => e.AssetKey.TypeId).ToDictionary(g => g.Key, g => (ulong)g.Count());
        var layouts = new[] { 60, 72 }.Where(Matches).ToArray();
        if (layouts.Length != 1) throw new InvalidDataException($"{path}: inconsistent type table or entry count");
        var start = (ulong)(layouts[0] + 32L * types + 80L * entries.Count);
        CheckRanges("TOC", start, (ulong)file.Length, entries.Select(e => (e.TocDataOffset, e.TocDataSize)));
        CheckRanges("GPU", 0, Length(".gpu_resources"), entries.Select(e => (e.GpuResourceOffset, e.GpuResourceSize)));
        CheckRanges("stream", 0, Length(".stream"), entries.Select(e => (e.StreamOffset, Math.Max(e.StreamSize, e.DeclaredStreamSize))));

        ulong Length(string suffix) => File.Exists(path + suffix) ? (ulong)new FileInfo(path + suffix).Length : 0;

        bool Matches(int header)
        {
            if (header + types * 32L + entries.Count * 80L > file.Length) return false;
            var seen = new HashSet<ulong>();
            for (int i = 0; i < types; i++)
            {
                file.Position = header + 32L * i + 8;
                var id = reader.ReadUInt64();
                if (!seen.Add(id) || reader.ReadUInt64() != counts.GetValueOrDefault(id)) return false;
            }
            return seen.IsSupersetOf(counts.Keys);
        }

        void CheckRanges(string kind, ulong minimum, ulong length, IEnumerable<(ulong Offset, uint Size)> ranges)
        {
            // Identical ranges can legitimately share one deduplicated payload.
            foreach (var (offset, size) in ranges.Where(r => r.Size > 0).Distinct().OrderBy(r => r.Offset))
            {
                if (offset < minimum || offset > length || size > length - offset || (kind == "GPU" && offset % 64 != 0))
                    throw new InvalidDataException($"{path}: invalid {kind} range {offset}+{size}, minimum {minimum}, length {length}");
                minimum = offset + size;
            }
        }
    }
}
