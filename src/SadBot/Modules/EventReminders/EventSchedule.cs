namespace SadBot.Modules.EventReminders;

public sealed record Occurrence(ulong Id, DateTimeOffset Start);

public sealed record DueReminder(Occurrence Occurrence, DateTimeOffset DueAt);

public static class EventSchedule
{
    private const long DiscordEpoch = 1420070400000;

    public static ulong IdOf(DateTimeOffset start) => (ulong)(start.ToUnixTimeMilliseconds() - DiscordEpoch) << 22;

    public static DateTimeOffset StartOf(ulong id) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)(id >> 22) + DiscordEpoch);

    public static Occurrence? Next(ScheduledEvent scheduled, DateTimeOffset now) =>
        Upcoming(scheduled, now, now.AddDays(366)).FirstOrDefault();

    public static IReadOnlyList<Occurrence> Upcoming(ScheduledEvent scheduled, DateTimeOffset now,
        DateTimeOffset until)
    {
        var exceptions = (scheduled.GuildScheduledEventExceptions ?? [])
            .GroupBy(exception => exception.EventExceptionId)
            .ToDictionary(group => group.Key, group => group.Last());

        var started = scheduled.Status is ScheduledEvent.Active ? IdOf(scheduled.ScheduledStartTime) : (ulong?)null;

        return PlannedStarts(scheduled, until)
            .Select(IdOf)
            .Union(exceptions.Keys)
            .Where(id => id != started && exceptions.GetValueOrDefault(id) is not { IsCanceled: true })
            .Select(id => new Occurrence(id,
                exceptions.GetValueOrDefault(id)?.ScheduledStartTime?.ToUniversalTime() ?? StartOf(id)))
            .Where(occurrence => occurrence.Start > now && occurrence.Start <= until)
            .OrderBy(occurrence => occurrence.Start)
            .ToArray();
    }

    public static IReadOnlyList<DueReminder> Due(IEnumerable<Occurrence> upcoming, IReadOnlyCollection<int> minutes,
        DateTimeOffset handledUntil, DateTimeOffset now) =>
        upcoming
            .SelectMany(occurrence => minutes
                .Select(before => new DueReminder(occurrence, occurrence.Start.AddMinutes(-before)))
                .Where(due => due.DueAt <= now)
                .OrderByDescending(due => due.DueAt)
                .Take(1))
            .Where(due => due.DueAt > handledUntil)
            .OrderBy(due => due.DueAt)
            .ToArray();

    private static IEnumerable<DateTimeOffset> PlannedStarts(ScheduledEvent scheduled, DateTimeOffset until)
    {
        var first = scheduled.ScheduledStartTime.ToUniversalTime();
        yield return first;

        if (scheduled.RecurrenceRule is not { } rule)
            yield break;

        var last = rule.End is { } end && end < until ? end : until;

        for (var day = 1; first.AddDays(day) <= last; day++)
        {
            if (Repeats(rule, first, day))
                yield return first.AddDays(day);
        }
    }

    private static bool Repeats(RecurrenceRule rule, DateTimeOffset first, int day)
    {
        var date = first.AddDays(day);
        var weekday = ((int)date.DayOfWeek + 6) % 7;

        return rule.Frequency switch
        {
            RecurrenceFrequency.Daily => rule.ByWeekday is not { Count: > 0 } days || days.Contains(weekday),
            RecurrenceFrequency.Weekly => day % (7 * Math.Max(1, rule.Interval)) == 0,
            RecurrenceFrequency.Monthly => rule.ByNWeekday?.Any(nth =>
                nth.Day == weekday && nth.N == (date.Day - 1) / 7 + 1) ?? false,
            RecurrenceFrequency.Yearly => date.Month == first.Month && date.Day == first.Day,
            _ => false
        };
    }
}
