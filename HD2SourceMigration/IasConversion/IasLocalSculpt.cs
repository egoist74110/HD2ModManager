using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

// Bind-space field. Sampling the same field on nearby layers preserves seams
// and lets the writer evaluate lower LODs without matching vertex indices.
public sealed record IasLocalSculpt(Vec3 Center, double Radius, double Strength, bool Mirror, string[]? Units)
{
    internal bool Valid => double.IsFinite(Center.Length) && Radius is >= .005 and <= 1 &&
        Strength is >= -1 and <= 1 && Units is not { Length: 0 };

    public bool Includes(string unit) => Units is null || Array.IndexOf(Units, unit) >= 0;

    private double Weight(Vec3 delta)
    {
        var t = Math.Max(0, 1 - Vec3.Dot(delta, delta)/(Radius*Radius));
        return t*t;
    }

    public Vec3 Offset(Vec3 point, out double coverage)
    {
        var a = point-Center;
        var wa = Weight(a);
        var b = a with { X = point.X+Center.X };
        var wb = Mirror ? Weight(b) : 0;
        // Blend overlapping mirror regions so the centre line stays fixed in X.
        coverage = wa+wb-wa*wb;
        if (coverage == 0 || Strength == 0) return default;
        return (a*wa+b*wb)*(.75*Strength*coverage/(wa+wb));
    }
}
