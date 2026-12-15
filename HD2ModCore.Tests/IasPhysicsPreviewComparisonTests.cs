#if WINDOWS
using HD2ModManager.Views;
using HD2SourceMigration.IasConversion;

namespace HD2ModCore.Tests;

public sealed class IasPhysicsPreviewComparisonTests
{
    [Fact]
    public void FailedMotionRecheckReportsRejectionAndClearsCandidateForNextMotion()
    {
        var mesh = IasFitModel.Create("part", [new([new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], [0, 1, 2])]);
        IasPreviewPart part = new(new("", null!, []));
        var clip = new IasPhysicsClip(mesh, [], new([new()], 1d / 30, 1, 1, 0, new(0, 0, 0, 0, 0, 0)));
        IasPhysicsScene Scene(int motion, bool hasCandidate) =>
            new([new(part, mesh, clip, hasCandidate ? clip : null, hasCandidate ? "return {}" : null, null)])
            { Subject = part, Motion = motion };

        var optimized = IasPhysicsPreviewDialog.UpdateComparison(Scene(1, true), null, optimize: true);
        Assert.NotNull(optimized.Comparison);

        var passedRecheck = IasPhysicsPreviewDialog.UpdateComparison(Scene(2, true), optimized.Comparison, optimize: false);
        Assert.Same(optimized.Comparison, passedRecheck.Comparison);

        var failedRecheck = IasPhysicsPreviewDialog.UpdateComparison(Scene(3, false), passedRecheck.Comparison, optimize: false);
        Assert.True(failedRecheck.Attempted);
        Assert.Null(failedRecheck.Comparison);

        var nextMotion = IasPhysicsPreviewDialog.UpdateComparison(Scene(0, false), failedRecheck.Comparison, optimize: false);
        Assert.False(nextMotion.Attempted);
        Assert.Null(nextMotion.Comparison);
    }
}
#endif
