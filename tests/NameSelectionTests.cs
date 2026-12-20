using ModelContextProtocol;
using Xunit;

namespace CsiMcp.Tests;

public class NameSelectionTests
{
    private static readonly string[] Names = ["Dead", "EQX", "EQY", "eqz-drift", "1.2D+1.6L", "1x2D+1.6L", "A*"];

    [Theory]
    [InlineData("EQX", "EQX")]
    [InlineData("dead", "Dead")]
    [InlineData("eq*", "EQX,EQY,eqz-drift")]
    [InlineData("*", "Dead,EQX,EQY,eqz-drift,1.2D+1.6L,1x2D+1.6L,A*")]
    [InlineData("*drift", "eqz-drift")]
    // Names are literal text, not regular expressions.
    [InlineData("1.2D+1.6L", "1.2D+1.6L")]
    [InlineData("1.2D+*", "1.2D+1.6L")]
    // A name that contains * is taken exactly before it is read as a pattern.
    [InlineData("A*", "A*")]
    public void ExactNamesAndWildcards(string entry, string expected) =>
        Assert.Equal(expected.Split(','), NameSelection.Resolve([entry], Names, "case"));

    [Fact]
    public void ResultIsDistinctAndInModelOrder() =>
        Assert.Equal(new[] { "Dead", "EQX", "EQY", "eqz-drift" }, NameSelection.Resolve(["EQ*", "EQX", "Dead"], Names, "case"));

    [Theory]
    [InlineData("Wind")]
    [InlineData("Wind*")]
    [InlineData(" ")]
    public void EntryThatMatchesNothingIsRejected(string entry) =>
        Assert.Throws<McpException>(() => NameSelection.Resolve(["Dead", entry], Names, "case"));
}
