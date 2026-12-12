using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class SourceJiggleFrameTests
{
	[Fact]
	public void SourceTipUsesThirdColumnInPosedSpaceAndIgnoresTranslation()
	{
		var bind = new Mat4(0, 0, 1, 12, 1, 0, 0, -4, 0, 1, 0, 25, 0, 0, 0, 1);
		var stance = new Mat3(0, -2, 0, 3, 0, 0, 0, 0, 1);
		var frame = SourceJiggleFrame.TryCreate(bind, stance);
		Assert.NotNull(frame);
		Assert.Equal(new Vec3(0, 1, 0), frame.Value.Forward);
		Assert.Equal(new Vec3(-1, 0, 0), frame.Value.Left);
		Assert.Equal(new Vec3(0, 0, 1), frame.Value.Up);
	}

	[Fact]
	public void DegenerateBindDoesNotInventAnAxis()
	{
		Assert.Null(SourceJiggleFrame.TryCreate(default, Mat3.Identity));
		Assert.Null(SourceJiggleFrame.TryCreate(Mat4.Identity, default));
	}
}
