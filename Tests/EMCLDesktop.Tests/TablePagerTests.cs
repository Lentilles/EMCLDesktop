using EMCLDesktop.Views.Controls;
using Xunit;

namespace EMCLDesktop.Tests;

public class TablePagerTests
{
    [Theory]
    [InlineData("1", 1, 1)]
    [InlineData(" 247 ", 500, 247)]
    [InlineData("500", 500, 500)]
    public void TryParsePage_AcceptsPagesInRange(string input, int count, int expected)
    {
        Assert.True(TablePager.TryParsePage(input, count, out int page));
        Assert.Equal(expected, page);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("501")]
    [InlineData("2147483648")]
    public void TryParsePage_RejectsInvalidInput(string? input) =>
        Assert.False(TablePager.TryParsePage(input, 500, out _));
}
