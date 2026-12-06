using Floo.Core.Net;

namespace Floo.Tests;

/// <summary>
/// When Floo's service starts Tailscale's service again. Only the decision is tested here;
/// nothing touches a real service.
/// </summary>
public class TailscaleKeeperTests
{
    private static readonly DateTime Start = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    private static DateTime At(double seconds) => Start.AddSeconds(seconds);

    [Fact]
    public void Running_IsNeverStarted()
    {
        var keeper = new TailscaleKeeper();

        Assert.False(keeper.ShouldStart(TailscaleServiceState.Running, installerBusy: false, At(0)));
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Running, installerBusy: false, At(3600)));
    }

    [Fact]
    public void Stopped_IsStarted_OnlyAfterAMinute()
    {
        var keeper = new TailscaleKeeper();

        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(0)));
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(45)));
        Assert.True(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(60)));
    }

    [Theory]
    [InlineData(TailscaleServiceState.Disabled)]
    [InlineData(TailscaleServiceState.Missing)]
    [InlineData(TailscaleServiceState.Changing)]
    public void DisabledMissingOrChanging_IsNeverStarted(TailscaleServiceState state)
    {
        var keeper = new TailscaleKeeper();

        for (var second = 0; second <= 3600; second += 15)
        {
            Assert.False(keeper.ShouldStart(state, installerBusy: false, At(second)));
        }
    }

    [Fact]
    public void WhileAnInstallerRuns_ItIsLeftAlone_AndTheMinuteStartsAgainAfter()
    {
        var keeper = new TailscaleKeeper();

        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(0)));
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: true, At(30)));
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: true, At(300)));

        // The installer finished and left it stopped: a fresh minute, counted from now.
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(315)));
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(360)));
        Assert.True(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(375)));
    }

    [Fact]
    public void AStopThatComesBackOnItsOwn_IsNotStarted()
    {
        var keeper = new TailscaleKeeper();

        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(0)));
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Changing, installerBusy: false, At(30)));
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Running, installerBusy: false, At(45)));

        // Stopped again later: the minute counts from this stop, not the first one.
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(90)));
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(120)));
        Assert.True(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(150)));
    }

    [Fact]
    public void FailedStarts_WaitLongerEachTime_UpToTenMinutes()
    {
        var keeper = new TailscaleKeeper();
        var now = At(0);
        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, now));
        now = now.AddMinutes(1);

        var waits = new List<double>();
        for (var attempt = 0; attempt < 6; attempt++)
        {
            Assert.True(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, now));
            keeper.Failed(now);
            waits.Add(keeper.RetryIn.TotalMinutes);

            Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, now + keeper.RetryIn - TimeSpan.FromSeconds(1)));
            now += keeper.RetryIn;
        }

        Assert.Equal(new double[] { 1, 2, 4, 8, 10, 10 }, waits);
    }

    [Fact]
    public void OnceItRunsAgain_TheWaitsStartOver()
    {
        var keeper = new TailscaleKeeper();
        keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(0));
        Assert.True(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(60)));
        keeper.Failed(At(60));
        Assert.True(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(120)));
        keeper.Failed(At(120));
        Assert.Equal(TimeSpan.FromMinutes(2), keeper.RetryIn);

        Assert.False(keeper.ShouldStart(TailscaleServiceState.Running, installerBusy: false, At(200)));

        Assert.False(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(1000)));
        Assert.True(keeper.ShouldStart(TailscaleServiceState.Stopped, installerBusy: false, At(1060)));
        keeper.Failed(At(1060));
        Assert.Equal(TimeSpan.FromMinutes(1), keeper.RetryIn);
    }
}
