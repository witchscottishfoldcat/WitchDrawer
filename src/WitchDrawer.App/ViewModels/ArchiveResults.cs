using WitchDrawer.Core.Localization;

namespace WitchDrawer.App.ViewModels;

public sealed record ArchiveRow(ArchivedTodoItemViewModel Item, string? Heading, int DayCount)
{
    public string? DayCountLabel => DayCount switch
    {
        0 => null,
        1 => Strings.Get("ArchiveOneItem"),
        _ => Strings.Format("Items4", DayCount)
    };
}
public sealed record ArchiveDateOption(int Value, string Label, int Count);

// Zero means all dates at that level. A month belongs to one year, a day to one month.
internal readonly record struct ArchivePeriod(int Year, int Month = 0, int Day = 0);

public sealed record ArchiveResults(
    IReadOnlyList<ArchiveRow> Rows,
    IReadOnlyList<ArchiveDateOption> Years,
    IReadOnlyList<ArchiveDateOption> Months,
    IReadOnlyList<ArchiveDateOption> Days,
    int ActiveDays, int BoxCount, int DailyPeak)
{
    public string Summary => Strings.Format("ArchiveSummary", Rows.Count, ActiveDays, BoxCount, DailyPeak);

    internal static ArchiveResults Build(
        IReadOnlyList<ArchivedTodoItemViewModel> items, Guid? source, string query,
        ArchivePeriod period, DateTime today, CancellationToken token)
    {
        var years = new Dictionary<int, int>();
        var months = new Dictionary<int, int>();
        var days = new Dictionary<int, int>();
        var boxes = new HashSet<Guid>();
        var rows = new List<ArchiveRow>();
        var activeDays = 0;
        var peak = 0;
        var groupStart = 0;
        DateTime? previous = null;

        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (source is Guid id && item.Model.BoxId != id) continue;
            if (!item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;

            // Count each level before applying its own filter so siblings stay reachable.
            var date = item.LocalTime.Date;
            years[date.Year] = years.GetValueOrDefault(date.Year) + 1;
            if (period.Year != 0)
            {
                if (date.Year != period.Year) continue;
                months[date.Month] = months.GetValueOrDefault(date.Month) + 1;
                if (period.Month != 0)
                {
                    if (date.Month != period.Month) continue;
                    days[date.Day] = days.GetValueOrDefault(date.Day) + 1;
                    if (period.Day != 0 && period.Day != date.Day) continue;
                }
            }

            boxes.Add(item.Model.BoxId);
            if (date != previous)
            {
                FinishDay();
                previous = date;
                groupStart = rows.Count;
                activeDays++;
            }
            rows.Add(new ArchiveRow(item, null, 0));
        }
        FinishDay();

        return new ArchiveResults(rows,
            Options(years, period.Year, "ArchiveAllYears", year => Strings.Format("ArchiveYear", year)),
            Options(months, period.Month, "ArchiveAllMonths", month => Strings.Culture.DateTimeFormat.GetAbbreviatedMonthName(month)),
            Options(days, period.Day, "ArchiveAllDays", day => Strings.Format("ArchiveDay", day)),
            activeDays, boxes.Count, peak);

        // Only the first visible row carries a header, keeping the list flat and virtualized.
        void FinishDay()
        {
            if (previous is not DateTime day) return;
            var count = rows.Count - groupStart;
            peak = Math.Max(peak, count);
            var label = Strings.Format("ArchiveFullDate", day);
            if (day == today) label = $"{Strings.Get("ArchiveToday")} · {label}";
            else if (day == today.AddDays(-1)) label = $"{Strings.Get("ArchiveYesterday")} · {label}";
            rows[groupStart] = rows[groupStart] with { Heading = label, DayCount = count };
        }
    }

    private static IReadOnlyList<ArchiveDateOption> Options(
        Dictionary<int, int> counts, int selected, string allKey, Func<int, string> label)
    {
        // A search or deletion can temporarily empty the selected period. Keep it for undo.
        if (selected != 0) counts.TryAdd(selected, 0);
        return [
            new(0, Strings.Get(allKey), counts.Values.Sum()),
            .. counts.OrderByDescending(pair => pair.Key)
                .Select(pair => new ArchiveDateOption(pair.Key, label(pair.Key), pair.Value))
        ];
    }
}
