using Floo.Core.Net;
using Floo.Core.Security;

namespace Floo.Tests;

/// <summary>The person's own captions for PCs in the address book.</summary>
public class CaptionTests
{
    [Fact]
    public void Captions_AreKeptAcrossOpenings()
    {
        using var temp = new TempDirectory();
        var captions = PcCaptions.Open(temp.Path);
        captions.Set("nLAPTOP", "Mum's study");
        captions.Set("nSPARE", "Garage");

        var again = PcCaptions.Open(temp.Path);

        Assert.Equal("Mum's study", again.Get("nLAPTOP"));
        Assert.Equal("Garage", again.Get("nSPARE"));
        Assert.Null(again.Get("nFRONT"));
        Assert.Equal(2, again.All.Count);
    }

    [Fact]
    public void Captions_EmptyOrBlankRemovesIt()
    {
        using var temp = new TempDirectory();
        var captions = PcCaptions.Open(temp.Path);
        captions.Set("nLAPTOP", "Mum's study");
        captions.Set("nSPARE", "Garage");

        captions.Set("nLAPTOP", "   ");
        captions.Set("nSPARE", null);

        Assert.Empty(PcCaptions.Open(temp.Path).All);
    }

    [Theory]
    [InlineData("  Front desk  ", "Front desk")]
    [InlineData("Front\r\ndesk\t PC", "Front desk PC")]
    [InlineData("", null)]
    [InlineData(" \n ", null)]
    [InlineData(null, null)]
    public void Captions_AreTidiedToOneLine(string? typed, string? kept)
    {
        Assert.Equal(kept, PcCaptions.Tidy(typed));
    }

    [Fact]
    public void Captions_AreCutToTheLongestAllowed()
    {
        var tidy = PcCaptions.Tidy(new string('x', PcCaptions.MaxLength + 20));

        Assert.Equal(PcCaptions.MaxLength, tidy?.Length);
    }

    [Fact]
    public void Captions_ADamagedFileReadsAsNone()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "captions.json"), "{ not json");

        var captions = PcCaptions.Open(temp.Path);
        Assert.Empty(captions.All);

        // Saving again replaces the damaged file.
        captions.Set("nLAPTOP", "Study");
        Assert.Equal("Study", PcCaptions.Open(temp.Path).Get("nLAPTOP"));
    }

    [Fact]
    public void AddressBook_ShowsEachPcsCaption_WithoutChangingTheOrder()
    {
        var captions = new Dictionary<string, string> { ["nSPARE"] = "Garage", ["nLAPTOP"] = "Zebra room" };

        var view = AddressBook.Build(Tailnet.Parse(AddressBookTests.Status), new AccessSettings(), captions: captions);

        Assert.Equal(["LAPTOP-2", "RECEPTION", "Front-Desk", "SPARE"], view.Pcs.Select(e => e.Name));
        Assert.Equal(["Zebra room", null, null, "Garage"], view.Pcs.Select(e => e.Caption));
    }
}
