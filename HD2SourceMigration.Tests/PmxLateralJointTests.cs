using HD2SourceMigration.IasPackaging;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class PmxLateralJointTests
{
	[Theory]
	[InlineData(0, .8, 0, 0, true)] // Slides along the strip only.
	[InlineData(.8, 0, 0, 0, false)] // Free to open across the gap.
	[InlineData(0, .8, 0, Math.PI / 2, false)] // The joint frame turns the slide across.
	[InlineData(.3, .8, .3, 0, true)]
	[InlineData(-1, 0, 0, 0, false)] // Reversed bounds are unlimited in Bullet.
	public void OnlyPlayAcrossTheGapPartsTwoColumns(double x, double y, double z, double roll, bool holds)
	{
		var gap = .46 * PmxReaderInches;
		var half = new Vec3((float)x, (float)y, (float)z);
		var joint = new PmxRigidJoint(0, 0, 1, new(0, 0, (float)roll), default, default, default)
			{ TranslationMinimum = default(Vec3) - half, TranslationMaximum = half };
		PmxRigidBody Body(double at) => new(0, 1, 0, 0, 0, default, new((float)at, 0, 0), default, 0);
		Assert.Equal(holds, PmxPhysicsAuthoring.HoldsTogether(new([Body(0), Body(gap)], [joint]), joint));
	}

	private static readonly double PmxReaderInches =
		new PmxRigidJoint(0, 0, 1, default, default, default, default) { TranslationMaximum = new(1, 0, 0) }.TranslationRange.X;
}
