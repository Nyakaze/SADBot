using System.Net;
using Crovus.Client;
using Crovus.Rest;
using Microsoft.EntityFrameworkCore;
using SadBot.Data;

namespace SadBot.Modules.EventReminders;

public sealed class EventReminderScheduler(
    IDbContextFactory<SadBotDbContext> contexts,
    CrovusClient client,
    DiscordEvents events,
    TimeProvider time,
    ILogger<EventReminderScheduler> logger) : BackgroundService
{
    public const int MaxMinutesBefore = 7 * 24 * 60;

    private static readonly TimeSpan SecondsPastTheMinute = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "The event reminder tick failed");
            }

            await Task.Delay(UntilNextTick(time.GetUtcNow()), time, stoppingToken);
        }
    }

    public static TimeSpan UntilNextTick(DateTimeOffset now) =>
        TimeSpan.FromMinutes(1) - TimeSpan.FromTicks((now - SecondsPastTheMinute).Ticks % TimeSpan.TicksPerMinute);

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);

        var reminders = await db.EventReminders.AsNoTracking().ToListAsync(cancellationToken);

        foreach (var guild in reminders.GroupBy(reminder => reminder.GuildId))
        {
            try
            {
                var scheduled = (await events.ListAsync(guild.Key, cancellationToken)).ToDictionary(entry => entry.Id);

                foreach (var reminder in guild)
                {
                    if (scheduled.TryGetValue(reminder.EventId, out var match))
                        await TryRemindAsync(db, reminder, match, cancellationToken);
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not read the events of guild {GuildId}, will retry", guild.Key);
            }
        }
    }

    private async Task TryRemindAsync(SadBotDbContext db, EventReminder reminder, ScheduledEvent scheduled,
        CancellationToken cancellationToken)
    {
        try
        {
            var now = time.GetUtcNow();
            var upcoming = EventSchedule.Upcoming(scheduled, now, now.AddMinutes(MaxMinutesBefore));

            foreach (var due in EventSchedule.Due(upcoming, reminder.MinutesBefore, reminder.HandledUntil, now))
                await RemindAsync(db, reminder, scheduled, due, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Event reminder {ReminderId} in guild {GuildId} failed", reminder.Id,
                reminder.GuildId);
        }
    }

    private async Task RemindAsync(SadBotDbContext db, EventReminder reminder, ScheduledEvent scheduled,
        DueReminder due, CancellationToken cancellationToken)
    {
        var people = await events.SignUpsAsync(scheduled, due.Occurrence, cancellationToken);
        var minutes = (int)Math.Ceiling((due.Occurrence.Start - time.GetUtcNow()).TotalMinutes);

        if (minutes < 1)
            return;

        var messages = ReminderMessage.Build(reminder.Message, people, minutes);

        try
        {
            if (messages.Count > 0)
                await client.Messages.SendAsync(reminder.ChannelId, messages[0], cancellationToken);
        }
        catch (DiscordRestException exception) when (exception.StatusCode is HttpStatusCode.Forbidden
                                                         or HttpStatusCode.NotFound)
        {
            logger.LogWarning("Cannot post event reminder {ReminderId} in channel {ChannelId}: {Status}", reminder.Id,
                reminder.ChannelId, exception.StatusCode);
            messages = [];
        }

        await db.EventReminders.Where(entry => entry.Id == reminder.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(entry => entry.HandledUntil, due.DueAt),
                cancellationToken);

        foreach (var message in messages.Skip(1))
            await client.Messages.SendAsync(reminder.ChannelId, message, cancellationToken);

        logger.LogInformation("Event reminder {ReminderId} in guild {GuildId} handled for {PeopleCount} sign-ups",
            reminder.Id, reminder.GuildId, people.Count);
    }
}
