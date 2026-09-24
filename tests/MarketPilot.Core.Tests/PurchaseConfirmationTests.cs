using System.Globalization;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class PurchaseConfirmationTests
{
    // Real questions from live runs (dalamud.log), markup included.
    private const string Prisms = "Purchase 20 H%I&glamour prismsIH for 4,200 gil (200 fee included)?";
    private const string Cookie = "Purchase 1 H%I&sideritis cookieIH for 105 gil (5 fee included)?";
    private const string Matter = "Purchase 10 H%I&fragments of grade 8 dark matterIH for 2,100 gil (100 fee included)?";

    [Fact]
    public void RealQuestionsPassForThePurchaseTheyState()
    {
        Assert.Null(PurchaseConfirmation.Problem(Prisms, 20, 4_200, "Glamour Prism"));
        Assert.Null(PurchaseConfirmation.Problem(Cookie, 1, 105, "Sideritis Cookie"));
        Assert.Null(PurchaseConfirmation.Problem(Matter, 10, 2_100, "Grade 8 Dark Matter"));
    }

    [Fact]
    public void AnyMismatchRefuses()
    {
        Assert.Contains("does not mention 21 units", PurchaseConfirmation.Problem(Prisms, 21, 4_200, "Glamour Prism"));
        Assert.Contains("does not name", PurchaseConfirmation.Problem(Prisms, 20, 4_200, "Palm Syrup"));
        Assert.Contains("not the expected 4,199 gil", PurchaseConfirmation.Problem(Prisms, 20, 4_199, "Glamour Prism"));
        // Text that merely contains the expected digits is not the number: the old substring check let "11,000" pass
        // for an expected 1,000.
        Assert.NotNull(PurchaseConfirmation.Problem("Purchase 20 glamour prisms for 11,000 gil (524 fee included)?",
            20, 1_000, "Glamour Prism"));
        // The total is required, not only checked when the question says "gil" (M16).
        Assert.NotNull(PurchaseConfirmation.Problem("Purchase 20 glamour prisms?", 20, 4_200, "Glamour Prism"));
    }

    [Theory]
    [InlineData("for 4,200 gil")]
    [InlineData("for 4.200 gil")]
    [InlineData("for 4 200 gil")]
    [InlineData("for 4 200 gil")]
    [InlineData("for 4200 gil")]
    public void DigitGroupingNeverMatters(string price) =>
        Assert.Contains(4_200ul, PurchaseConfirmation.Numbers($"Purchase 20 prisms {price} (200 fee included)?"));

    [Fact]
    public void TheWindowsRegionSettingsPlayNoPart()
    {
        // A-003: N0 followed the process culture, so an English client on a German Windows refused every purchase.
        var saved = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "de-DE", "fr-FR", "ja-JP", "en-US" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                Assert.Null(PurchaseConfirmation.Problem(Prisms, 20, 4_200, "Glamour Prism"));
                Assert.Null(PurchaseConfirmation.Problem("Purchase 99 cans of yak milk for 68,814 gil (3,276 fee included)?",
                    99, 68_814, "Yak Milk"));
            }
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }
}
