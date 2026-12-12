using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

// Valve's goal matrix columns are left, up, forward. Rebuild the orthogonal
// frame after stance fitting, which can introduce nonuniform scale.
internal readonly record struct SourceJiggleFrame(Vec3 Left, Vec3 Up, Vec3 Forward)
{
	internal static SourceJiggleFrame? TryCreate(Mat4 bind, Mat3 posedAxes)
	{
		var forward = posedAxes.Transform(new(bind.M13, bind.M23, bind.M33)).Normalized();
		var left = posedAxes.Transform(new(bind.M11, bind.M21, bind.M31)).Normalized();
		var up = Vec3.Cross(forward, left);
		if (!(up.Length > 1e-6)) return null;
		up = up.Normalized();
		var authoredUp = posedAxes.Transform(new(bind.M12, bind.M22, bind.M32)).Normalized();
		if (!(Vec3.Dot(up, authoredUp) > 1e-6)) return null;
		return new(Vec3.Cross(up, forward).Normalized(), up, forward);
	}
}
