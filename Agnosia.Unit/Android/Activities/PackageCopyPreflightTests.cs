using Agnosia.Android.Activities;
using Xunit;

namespace Agnosia.Unit.Android.Activities;

public sealed class PackageCopyPreflightTests
{
    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(null, false, false, false)]
    [InlineData(true, null, false, false)]
    [InlineData(true, false, null, false)]
    public void Only_an_existing_visible_copy_without_pending_freeze_keeps_manual_visibility(
        bool? installed, bool? hidden, bool? awaitingHide, bool expected)
    {
        Assert.Equal(expected, PackageCopyPreflight.WasManuallyVisible(installed, hidden, awaitingHide));
    }

    [Theory]
    [InlineData(true, true, true, 2L, 2L, true)]
    [InlineData(true, true, true, 2L, 3L, true)]
    [InlineData(true, true, true, 3L, 2L, false)]
    [InlineData(true, true, true, 0L, 0L, true)]
    [InlineData(true, true, true, null, 2L, false)]
    [InlineData(true, true, true, 2L, null, false)]
    [InlineData(true, true, true, -1L, 2L, false)]
    [InlineData(true, true, true, 2L, -1L, false)]
    [InlineData(false, true, true, 2L, 2L, false)]
    [InlineData(true, false, true, 2L, 2L, false)]
    [InlineData(true, true, false, 2L, 2L, false)]
    [InlineData(true, true, null, 2L, 2L, false)]
    public void Existing_work_copy_is_reused_only_when_it_is_not_older(
        bool requested, bool owner, bool? installed, long? sourceVersionCode,
        long? workVersionCode, bool expected)
    {
        Assert.Equal(expected, PackageCopyPreflight.CanReuseExistingPackage(
            requested, owner, installed, sourceVersionCode, workVersionCode));
    }
}
