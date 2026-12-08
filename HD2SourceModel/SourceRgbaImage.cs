namespace HD2SourceModel;

internal sealed record SourceRgbaImage(int Width, int Height, byte[] Pixels)
{
	public const int MaxSide = 4096;
	private const long MaxPixels = (1L << 30) / 4;

	public static void ValidateSize(int width, int height, string name)
	{
		if (width <= 0 || height <= 0)
			throw new InvalidDataException($"{name} 的图像尺寸无效：{width}×{height}。");
		if ((long)width * height > MaxPixels)
			throw new InvalidDataException($"{name} 为 {width}×{height}，解码后的 RGBA 超出单张 1 GiB 预算。");
	}

	public SourceRgbaImage HalfSize()
	{
		int width = (Width + 1) / 2, height = (Height + 1) / 2;
		var dst = new byte[width * height * 4];
		for (int y = 0; y < height; y++)
		for (int x = 0; x < width; x++)
		{
			int r = 0, g = 0, b = 0, alpha = 0, count = 0;
			for (int sy = y * 2; sy < Math.Min(y * 2 + 2, Height); sy++)
			for (int sx = x * 2; sx < Math.Min(x * 2 + 2, Width); sx++)
			{
				int i = (sy * Width + sx) * 4, a = Pixels[i + 3];
				r += Pixels[i] * a;
				g += Pixels[i + 1] * a;
				b += Pixels[i + 2] * a;
				alpha += a;
				count++;
			}
			int at = (y * width + x) * 4;
			if (alpha > 0)
			{
				dst[at] = (byte)((r + alpha / 2) / alpha);
				dst[at + 1] = (byte)((g + alpha / 2) / alpha);
				dst[at + 2] = (byte)((b + alpha / 2) / alpha);
			}
			dst[at + 3] = (byte)((alpha + count / 2) / count);
		}
		return new(width, height, dst);
	}
}
