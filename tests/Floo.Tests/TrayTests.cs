using Floo.Core;

namespace Floo.Tests;

/// <summary>What Floo's icon in the notification area rests on: the one-time notice, and being asked to exit.</summary>
public class TrayTests
{
    [Fact]
    public void FirstTime_IsTrueOnceForEachThing()
    {
        using var temp = new TempDirectory();

        Assert.True(FirstTime.Take(temp.Path, "tray-notice"));
        Assert.False(FirstTime.Take(temp.Path, "tray-notice"));
        Assert.True(FirstTime.Take(temp.Path, "something-else"));
    }

    [Fact]
    public void FirstTime_IsFalseWhenItCannotBeRemembered()
    {
        using var temp = new TempDirectory();

        Assert.False(FirstTime.Take(Path.Combine(temp.Path, "not-there"), "tray-notice"));
    }

    [Fact]
    public void AskToExit_ReachesTheOpenAddressBook()
    {
        // A name of its own, so that a Floo open on this PC is left alone.
        var name = $@"Local\Floo.Tests.Exit.{Guid.NewGuid():N}";
        using var exit = AddressBookSignals.CreateExit(name);

        Assert.False(exit.WaitOne(0));
        Assert.True(AddressBookSignals.AskToExit(name));
        Assert.True(exit.WaitOne(0));
    }

    [Fact]
    public void AskToExit_SaysWhenNothingListens()
    {
        Assert.False(AddressBookSignals.AskToExit($@"Local\Floo.Tests.Exit.{Guid.NewGuid():N}"));
    }
}
