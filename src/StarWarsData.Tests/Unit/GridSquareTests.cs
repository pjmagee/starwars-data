using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class GridSquareTests
{
    [TestMethod]
    [DataRow("A-1", 0, 0)]
    [DataRow("L-9", 11, 8)]
    [DataRow("z-20", 25, 19)]
    [DataRow(" M - 10 ", 12, 9)]
    public void TryParse_Valid(string input, int expectedCol, int expectedRow)
    {
        Assert.IsTrue(GridSquare.TryParse(input, out var col, out var row));
        Assert.AreEqual(expectedCol, col);
        Assert.AreEqual(expectedRow, row);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("L9")]
    [DataRow("LL-9")]
    [DataRow("1-9")]
    [DataRow("L-0")]
    [DataRow("L-21")]
    [DataRow("L-x")]
    public void TryParse_Invalid(string? input)
    {
        Assert.IsFalse(GridSquare.TryParse(input, out var col, out var row));
        Assert.AreEqual(0, col);
        Assert.AreEqual(0, row);
    }
}
