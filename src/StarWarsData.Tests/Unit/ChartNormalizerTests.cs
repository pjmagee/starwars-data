using StarWarsData.Models.Queries;
using StarWarsData.Services;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Spec 046 Track D: <c>render_chart</c> repairs the argument shapes the model gets almost
/// right, and rejects — with the exact fix — what it cannot draw. Before this, a bar chart sent
/// with <c>labels</c> rendered with a blank axis, and 50 categories rendered unreadably.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ChartNormalizerTests
{
    static ChartSeries Series(params double[] data) => new() { Name = "Count", Data = [.. data] };

    static ChartDescriptor Chart(AskChartType type, List<string>? xAxisLabels = null, List<string>? labels = null, params ChartSeries[] series) =>
        new()
        {
            Title = "t",
            ChartType = type,
            XAxisLabels = xAxisLabels,
            Labels = labels,
            Series = [.. series],
        };

    [TestMethod]
    public void WellFormedChart_IsLeftAlone()
    {
        var chart = Chart(AskChartType.Bar, xAxisLabels: ["A", "B"], series: Series(1, 2));

        Assert.AreEqual(0, ChartNormalizer.Normalize(chart).Count);
        CollectionAssert.AreEqual(new[] { "A", "B" }, chart.XAxisLabels);
        Assert.IsNull(chart.Labels);
    }

    [TestMethod]
    [DataRow(AskChartType.Bar)]
    [DataRow(AskChartType.Line)]
    [DataRow(AskChartType.StackedBar)]
    [DataRow(AskChartType.Radar)]
    public void AxisChart_WithLabelsInsteadOfXAxisLabels_GetsItsAxis(AskChartType type)
    {
        var chart = Chart(type, labels: ["Imperial victory", "Rebel victory"], series: Series(301, 71));

        var notes = ChartNormalizer.Normalize(chart);

        CollectionAssert.AreEqual(new[] { "Imperial victory", "Rebel victory" }, chart.XAxisLabels, "AskChartView reads xAxisLabels for this chart type; without the move the axis is blank");
        Assert.IsNull(chart.Labels);
        StringAssert.Contains(notes.Single(), "`xAxisLabels`");
    }

    [TestMethod]
    [DataRow(AskChartType.Pie)]
    [DataRow(AskChartType.Donut)]
    [DataRow(AskChartType.Rose)]
    public void PieChart_WithXAxisLabelsInsteadOfLabels_GetsItsSlices(AskChartType type)
    {
        var chart = Chart(type, xAxisLabels: ["Human", "Twi'lek"], series: Series(10, 3));

        ChartNormalizer.Normalize(chart);

        CollectionAssert.AreEqual(new[] { "Human", "Twi'lek" }, chart.Labels);
        Assert.IsNull(chart.XAxisLabels);
    }

    [TestMethod]
    public void BothGiven_TheRightOneWins()
    {
        var chart = Chart(AskChartType.Bar, xAxisLabels: ["A", "B"], labels: ["x", "y"], series: Series(1, 2));

        ChartNormalizer.Normalize(chart);

        CollectionAssert.AreEqual(new[] { "A", "B" }, chart.XAxisLabels);
    }

    [TestMethod]
    public void NoCategoryNames_IsRejected_WithTheParameterToPass()
    {
        var bar = Assert.ThrowsExactly<RenderArgumentException>(() => ChartNormalizer.Normalize(Chart(AskChartType.Bar, series: Series(1, 2, 3))));
        StringAssert.Contains(bar.Message, "`xAxisLabels`");
        StringAssert.Contains(bar.Message, "3 values");

        var pie = Assert.ThrowsExactly<RenderArgumentException>(() => ChartNormalizer.Normalize(Chart(AskChartType.Pie, series: Series(1, 2))));
        StringAssert.Contains(pie.Message, "`labels`");
    }

    [TestMethod]
    public void NoData_IsRejected()
    {
        StringAssert.Contains(Assert.ThrowsExactly<RenderArgumentException>(() => ChartNormalizer.Normalize(Chart(AskChartType.Bar, xAxisLabels: ["A"]))).Message, "`series` is empty");
        StringAssert.Contains(
            Assert.ThrowsExactly<RenderArgumentException>(() => ChartNormalizer.Normalize(new ChartDescriptor { Title = "t", ChartType = AskChartType.TimeSeries })).Message,
            "`timeSeries`"
        );
    }

    [TestMethod]
    public void TimeSeries_WithData_IsLeftAlone()
    {
        var chart = new ChartDescriptor
        {
            Title = "t",
            ChartType = AskChartType.TimeSeries,
            TimeSeries = [new TimeSeriesChartSeries { Name = "s", Data = [new TimeSeriesDataPoint { X = new DateTime(1977, 5, 25), Y = 1 }] }],
        };

        Assert.AreEqual(0, ChartNormalizer.Normalize(chart).Count);
    }

    [TestMethod]
    public void MoreThanFifteenCategories_AreReducedToTheLargestPlusOther_AndTheTotalIsKept()
    {
        // 30 categories "C01".."C30"?  No digits: an unordered set. Values 1..30.
        var names = Enumerable.Range(1, 30).Select(i => "Cat" + (char)('A' + i % 26) + (char)('a' + i / 26)).ToList();
        var values = Enumerable.Range(1, 30).Select(i => (double)i).ToArray();
        var chart = Chart(AskChartType.Bar, xAxisLabels: names, series: Series(values));

        var notes = ChartNormalizer.Normalize(chart);

        Assert.AreEqual(ChartNormalizer.MaxCategories, chart.XAxisLabels!.Count);
        Assert.AreEqual("Other (16 more)", chart.XAxisLabels[^1]);
        var data = chart.Series!.Single().Data;
        CollectionAssert.AreEqual(Enumerable.Range(17, 14).Select(i => (double)i).ToList(), data.Take(14).ToList(), "the 14 largest, in their original order");
        Assert.AreEqual(Enumerable.Range(1, 16).Sum(), data[^1], "Other is the sum of what was folded away");
        Assert.AreEqual(values.Sum(), data.Sum(), "the chart's total is unchanged");
        StringAssert.Contains(notes.Single(), "30 categories were reduced to the 14 largest plus \"Other\"");
    }

    [TestMethod]
    public void Reduction_KeepsSeriesAligned_ForStackedBars()
    {
        var names = Enumerable.Range(0, 20).Select(i => "Faction " + (char)('A' + i)).ToList();
        var canon = new ChartSeries { Name = "Battles", Data = [.. Enumerable.Range(0, 20).Select(i => (double)(20 - i))] };
        var wins = new ChartSeries { Name = "Wins", Data = [.. Enumerable.Range(0, 20).Select(i => (double)i)] };
        var chart = Chart(AskChartType.StackedBar, xAxisLabels: names, series: [canon, wins]);

        ChartNormalizer.Normalize(chart);

        Assert.AreEqual(15, chart.XAxisLabels!.Count);
        Assert.IsTrue(chart.Series!.All(s => s.Data.Count == 15), "every series is cut on the same categories");
        Assert.AreEqual(210, chart.Series![0].Data.Sum());
        Assert.AreEqual(190, chart.Series![1].Data.Sum());
    }

    [TestMethod]
    [DataRow(AskChartType.Bar, DisplayName = "bar chart of year buckets")]
    [DataRow(AskChartType.Line, DisplayName = "line chart")]
    public void OrderedAxes_AreNeverReduced(AskChartType type)
    {
        // 40 years of battles: folding the quiet years into "Other" would break the time axis.
        var years = Enumerable.Range(0, 40).Select(i => $"{40 - i} BBY").ToList();
        var chart = Chart(type, xAxisLabels: years, series: Series([.. Enumerable.Range(0, 40).Select(i => (double)i)]));

        Assert.AreEqual(0, ChartNormalizer.Normalize(chart).Count);
        Assert.AreEqual(40, chart.XAxisLabels!.Count);
    }

    [TestMethod]
    public void Line_WithNamedCategories_IsNotReducedEither()
    {
        var names = Enumerable.Range(0, 20).Select(i => "Era " + (char)('A' + i)).ToList();
        var chart = Chart(AskChartType.Line, xAxisLabels: names, series: Series([.. Enumerable.Range(0, 20).Select(i => (double)i)]));

        ChartNormalizer.Normalize(chart);

        Assert.AreEqual(20, chart.XAxisLabels!.Count, "a line is a sequence; only unordered sets (bars, slices) are folded");
    }

    [TestMethod]
    public void IsOrderedAxis_NeedsADigitInEveryLabel()
    {
        Assert.IsTrue(ChartNormalizer.IsOrderedAxis(["22 BBY", "21 BBY", "19 BBY"]));
        Assert.IsTrue(ChartNormalizer.IsOrderedAxis(["5000 BBY – 1 BBY", "0 – 50 ABY"]));
        Assert.IsFalse(ChartNormalizer.IsOrderedAxis(["Human", "Unknown", "R2 unit"]));
        Assert.IsFalse(ChartNormalizer.IsOrderedAxis([]));
    }

    [TestMethod]
    public void RenderChart_ReportsWhatItChanged_InTheDescriptorNote()
    {
        var chart = new ComponentToolkit().RenderChart("Bar", "Outcomes", labels: ["Imperial victory", "Rebel victory"], series: [Series(301, 71)]);

        CollectionAssert.AreEqual(new[] { "Imperial victory", "Rebel victory" }, chart.XAxisLabels);
        StringAssert.Contains(chart.Note, "were moved");
        Assert.IsNull(new ComponentToolkit().RenderChart("Bar", "Outcomes", xAxisLabels: ["A"], series: [Series(1)]).Note);
    }

    [TestMethod]
    public void RenderGraph_WithoutLabels_IsRejected_WithWhereToFindThem()
    {
        var ex = Assert.ThrowsExactly<RenderArgumentException>(() => new ComponentToolkit().RenderGraph(524426, "Skywalker family", "t", []));

        StringAssert.Contains(ex.Message, "relationshipCounts");
        Assert.AreEqual(524426, new ComponentToolkit().RenderGraph(524426, "Skywalker family", "t", [" family ", "family"]).RootEntityId, "a Family (any type) is a valid graph root");
        CollectionAssert.AreEqual(new[] { "family" }, new ComponentToolkit().RenderGraph(524426, "Skywalker family", "t", [" family ", "family"]).Labels);
    }
}
