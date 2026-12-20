namespace HD2SourceModel;

/// <summary>Relative adjustments in linear RGB. Identity leaves the source pixels untouched.</summary>
public sealed record MaterialColor(float Temperature = 0, float Tint = 0, float Saturation = 1, float Brightness = 1)
{
    public static MaterialColor Neutral { get; } = new();

    public (double Red, double Green, double Blue) Gains()
    {
        if (Temperature is not (>= -1 and <= 1) || Tint is not (>= -1 and <= 1) ||
            Saturation is not (>= 0 and <= 2) || Brightness is not (>= 0 and <= 2))
            throw new InvalidDataException("材质调色参数超出范围。");
        return (Brightness * Math.Pow(2, Temperature + Tint / 2),
            Brightness * Math.Pow(2, -Tint), Brightness * Math.Pow(2, -Temperature + Tint / 2));
    }
}
