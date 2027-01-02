namespace HD2SourceMigration.VpkConversion;

/// <summary>Detect a faint black edge fade that would turn into a visible screen of dots.</summary>
internal static class OpacityEdgeFade
{
    // Both RGBA and BGRA have alpha last. Require whole rows, a gradual rise
    // from clear and a solid boundary. Leave mixed antialiasing rows intact.
    internal static int Rows(ReadOnlySpan<byte> pixels, int width, int height, bool bottom, bool reduced, int edgeRows = 1)
    {
        if (width < 32 || height < 16) return 0;
        int previous = 0, rising = 0, first = -1;
        for (int n = 0; n < height; n++)
        {
            int y = bottom ? height - 1 - n : n;
            var row = pixels.Slice(y * width * 4, width * 4);
            int sum = 0;
            bool faint = true;
            for (int i = 0; i < row.Length; i += 4)
            {
                if (row[i] > 8 || row[i+1] > 8 || row[i+2] > 8 || row[i+3] > (reduced ? 64 : 32))
                {
                    faint = false;
                    break;
                }
                sum += row[i+3];
            }
            if (!faint || sum > width * 32)
            {
                if (first < 1 || n - first < 8 || rising < 5 || previous < 12 * width) return 0;
                for (int k = n; k <= n + edgeRows && k < height; k++)
                {
                    int start = (bottom ? height - 1 - k : k) * width * 4;
                    int solid = 0;
                    for (int x = 0; x < width; x++)
                        if (pixels[start + x*4 + 3] >= 240) solid++;
                    if (solid * 10 >= width * 9) return n;
                }
                return 0;
            }
            if (sum + width < previous) return 0;
            if (sum > 0 && first < 0) first = n;
            if (sum > previous) rising++;
            previous = sum;
        }
        return 0;
    }

    internal static void CleanPreview(byte[] bgra, int width, int height, int maskHeight = 0)
    {
        // A mixed mask row can span several rows of the higher-resolution color map.
        int edgeRows = maskHeight > 0 ? Math.Clamp((height+maskHeight-1)/maskHeight,1,4) : 1;
        int top = Rows(bgra,width,height,false,true,edgeRows);
        int bottom = Rows(bgra,width,height,true,true,edgeRows);
        for (int i = 3; i < top * width * 4; i += 4) bgra[i] = 0;
        for (int i = (height-bottom)*width*4+3; i < bgra.Length; i += 4) bgra[i] = 0;
    }
}
