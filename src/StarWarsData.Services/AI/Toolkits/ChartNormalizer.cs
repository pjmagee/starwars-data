using StarWarsData.Models.Queries;

namespace StarWarsData.Services;

/// <summary>
/// Thrown by a render tool when its arguments cannot produce the visual at all and the model
/// can fix that itself (spec 046 Track D). <see cref="ToolCallBudgetMiddleware"/> turns it into
/// a corrective result and lets the model make ONE corrected call to the same render tool,
/// instead of ending the turn with nothing on the page.
/// </summary>
public sealed class RenderArgumentException(string message) : ArgumentException(message);

/// <summary>
/// Server-side repair of <c>render_chart</c> arguments, so that a chart the model described
/// almost correctly still renders correctly (spec 046 Track D):
/// <list type="bullet">
///   <item>Category names sent in the wrong parameter are moved: bar / line / stacked / radar
///   charts read <c>xAxisLabels</c>, pie / donut / rose read <c>labels</c>. The model mixes them
///   up, and the chart then rendered with no axis labels.</item>
///   <item>Labels and data of different lengths are cut to the shorter one — a misaligned chart
///   is a wrong chart.</item>
///   <item>More than <see cref="MaxCategories"/> categories are reduced to the largest ones plus
///   an "Other" entry holding the sum of the rest, so the chart stays readable and its total
///   stays true. Ordered axes (years, buckets) are never reduced — dropping buckets would break
///   the axis.</item>
/// </list>
/// Everything it changes is reported, and what cannot be repaired is rejected with a message
/// that says exactly what to pass.
/// </summary>
public static class ChartNormalizer
{
    /// <summary>Most categories a bar, stacked-bar, pie, donut or rose chart shows, "Other" included.</summary>
    public const int MaxCategories = 15;

    public const string OtherLabel = "Other";

    static bool IsPieFamily(AskChartType type) => type is AskChartType.Pie or AskChartType.Donut or AskChartType.Rose;

    /// <summary>
    /// Normalises <paramref name="chart"/> in place and returns what was changed (empty when
    /// nothing was). Throws <see cref="RenderArgumentException"/> when the chart cannot be drawn.
    /// </summary>
    public static List<string> Normalize(ChartDescriptor chart)
    {
        var notes = new List<string>();

        if (chart.ChartType == AskChartType.TimeSeries)
        {
            if (chart.TimeSeries is not { Count: > 0 } || chart.TimeSeries.All(s => s.Data is not { Count: > 0 }))
                throw new RenderArgumentException(
                    "render_chart was not rendered: a TimeSeries chart needs `timeSeries` = [{ name, data: [{ x: ISO date, y: number }] }]. For counts per year or per category use chartType Line or Bar with xAxisLabels + series."
                );
            return notes;
        }

        var series = (chart.Series ?? []).Where(s => s.Data is { Count: > 0 }).ToList();
        if (series.Count == 0)
            throw new RenderArgumentException("render_chart was not rendered: `series` is empty. Pass series = [{ name, data: [numbers] }] with one number per category, taken from a tool result.");

        var pie = IsPieFamily(chart.ChartType);
        var wanted = pie ? "labels" : "xAxisLabels";
        var given = pie ? chart.Labels : chart.XAxisLabels;
        var other = pie ? chart.XAxisLabels : chart.Labels;

        if (given is not { Count: > 0 } && other is { Count: > 0 })
        {
            given = other;
            notes.Add($"Category names were passed as {(pie ? "xAxisLabels" : "labels")}; a {chart.ChartType} chart reads `{wanted}`, so they were moved.");
        }
        if (given is not { Count: > 0 })
            throw new RenderArgumentException(
                $"render_chart was not rendered: a {chart.ChartType} chart needs category names in `{wanted}` — one per data value ({series[0].Data.Count} values were passed). Call render_chart again with `{wanted}`."
            );

        var categories = given.ToList();
        var length = Math.Min(categories.Count, series.Min(s => s.Data.Count));
        if (categories.Count != length || series.Any(s => s.Data.Count != length))
        {
            notes.Add($"`{wanted}` has {categories.Count} entries but a series has {series.Min(s => s.Data.Count)}–{series.Max(s => s.Data.Count)} values; cut to the first {length} of each.");
            categories = categories.Take(length).ToList();
            foreach (var s in series)
                s.Data = s.Data.Take(length).ToList();
        }

        if (Reducible(chart.ChartType) && categories.Count > MaxCategories && !IsOrderedAxis(categories))
        {
            var totals = Enumerable.Range(0, categories.Count).Select(i => (Index: i, Total: series.Sum(s => Math.Abs(s.Data[i])))).ToList();
            var keep = totals.OrderByDescending(t => t.Total).ThenBy(t => t.Index).Take(MaxCategories - 1).Select(t => t.Index).Order().ToList();
            var dropped = categories.Count - keep.Count;
            var kept = keep.ToHashSet();
            foreach (var s in series)
            {
                var rest = Enumerable.Range(0, s.Data.Count).Where(i => !kept.Contains(i)).Sum(i => s.Data[i]);
                s.Data = [.. keep.Select(i => s.Data[i]), rest];
            }
            categories = [.. keep.Select(i => categories[i]), $"{OtherLabel} ({dropped} more)"];
            notes.Add($"{dropped + keep.Count} categories were reduced to the {keep.Count} largest plus \"{OtherLabel}\" (the sum of the remaining {dropped}) to keep the chart readable.");
        }

        chart.Series = series;
        if (pie)
        {
            chart.Labels = categories;
            chart.XAxisLabels = null;
        }
        else
        {
            chart.XAxisLabels = categories;
            chart.Labels = null;
        }
        return notes;
    }

    /// <summary>Chart types whose categories are an unordered set, so the smallest can be folded into "Other".</summary>
    static bool Reducible(AskChartType type) => type is AskChartType.Bar or AskChartType.StackedBar || IsPieFamily(type);

    /// <summary>
    /// True when the categories look like an ordered axis — years, year buckets, numbered steps
    /// (every label carries a digit). Reordering or dropping entries of such an axis would
    /// misrepresent the series.
    /// </summary>
    internal static bool IsOrderedAxis(IReadOnlyCollection<string> categories) => categories.Count > 0 && categories.All(c => c.Any(char.IsDigit));
}
