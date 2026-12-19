using System.Globalization;
using System.Text.RegularExpressions;
using Crovus.Client;
using Crovus.Factory;
using Crovus.Models;
using Microsoft.EntityFrameworkCore;
using SadBot.Data;
using SadBot.Discord;
using SadBot.Modules.Birthdays;

namespace SadBot.Modules.EventReminders;

public sealed partial class EventReminderCommands(
    CrovusClient client,
    DiscordEvents events,
    IDbContextFactory<SadBotDbContext> contexts,
    TimeProvider time) : ICommandModule
{
    public const int MaxReminders = 25;
    public const int MaxTimes = 5;

    private const int Color = 0x5865F2;
    private const string Event = "event";
    private const string Channel = "channel";
    private const string Before = "before";
    private const string Message = "message";
    private const string Reminder = "reminder";
    private const string UnknownReminder = "I don't know that reminder. Pick one from the suggestions.";

    public SlashCommandFactory Command { get; } = SlashCommandFactory.Slash("event-reminder",
            "Ping everyone signed up for an event before it starts")
        .GuildOnly()
        .RequiringPermissions(DiscordPermissions.ManageGuild)
        .AddSubCommand("add", "Add a reminder for an event", sub => sub
            .AddOption(CommandOptionFactory.Text(Event, "Pick an event or paste its link").AsRequired()
                .WithAutocomplete())
            .AddOption(CommandOptionFactory.Channel(Channel, "Where the reminder is posted").AsRequired()
                .WithChannelTypes(ChannelType.GuildText, ChannelType.GuildAnnouncement))
            .AddOption(CommandOptionFactory.Text(Before, "Minutes before the start, e.g. 30, 5").AsRequired()
                .WithLength(1, 50))
            .AddOption(CommandOptionFactory.Text(Message, "e.g. {people} Gold Saucer Walk in {time}mins!").AsRequired()
                .WithLength(1, ReminderMessage.MaxTemplateLength)))
        .AddSubCommand("list", "Show every event reminder")
        .AddSubCommand("preview", "See how a reminder will look (only visible to you)", sub => sub
            .AddOption(CommandOptionFactory.Text(Reminder, "The reminder to preview").AsRequired()
                .WithAutocomplete()))
        .AddSubCommand("remove", "Remove an event reminder", sub => sub
            .AddOption(CommandOptionFactory.Text(Reminder, "The reminder to remove").AsRequired()
                .WithAutocomplete()));

    public Task ExecuteAsync(DiscordInteraction interaction, CancellationToken cancellationToken)
    {
        if (interaction.GuildId is not { } guildId)
            return client.ReplyAsync(interaction, "This command only works on a server.", cancellationToken);

        if (!BirthdayAdminCommands.IsAdmin(interaction))
            return client.ReplyAsync(interaction, "You need the **Manage Server** permission for this.",
                cancellationToken);

        return interaction.SubCommand switch
        {
            "add" => AddAsync(interaction, guildId, cancellationToken),
            "list" => ListAsync(interaction, guildId, cancellationToken),
            "preview" => PreviewAsync(interaction, guildId, cancellationToken),
            "remove" => RemoveAsync(interaction, guildId, cancellationToken),
            _ => client.ReplyAsync(interaction, "Unknown command.", cancellationToken)
        };
    }

    public async Task AutocompleteAsync(DiscordInteraction interaction, CancellationToken cancellationToken)
    {
        if (interaction.GuildId is not { } guildId || !BirthdayAdminCommands.IsAdmin(interaction))
            return;

        var choices = interaction.FocusedOption switch
        {
            { Name: Event } focused => await SuggestEventsAsync(guildId, focused.AsString, cancellationToken),
            { Name: Reminder } focused => await SuggestRemindersAsync(guildId, focused.AsString, cancellationToken),
            _ => []
        };

        await client.Interactions.AutocompleteAsync(interaction, choices, cancellationToken);
    }

    public static bool TryParseEventId(string? input, out ulong eventId)
    {
        eventId = 0;
        var match = EventIdPattern().Match(input?.Trim() ?? string.Empty);

        return match.Success && ulong.TryParse(match.Groups["id"].Value, out eventId);
    }

    public static bool TryParseMinutes(string? input, out List<int> minutes)
    {
        minutes = [];

        foreach (var part in (input ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value is < 1 or > EventReminderScheduler.MaxMinutesBefore)
                return false;

            minutes.Add(value);
        }

        minutes = minutes.Distinct().OrderDescending().ToList();

        return minutes.Count is > 0 and <= MaxTimes;
    }

    public static InteractionMessageRequest BuildPreview(EventReminder reminder, Occurrence next,
        IReadOnlyList<ulong> people)
    {
        var minutes = reminder.MinutesBefore.Max();
        var messages = ReminderMessage.Build(reminder.Message, people, minutes);

        var description = messages.Count switch
        {
            0 => "Nobody is signed up for the next date yet, so nothing would be posted.",
            1 => "Nobody was pinged.",
            _ => $"Nobody was pinged. This is the first of {messages.Count} messages, one can't hold everyone."
        };

        var embed = EmbedFactory.Create()
            .WithTitle($"👀 Preview of reminder #{reminder.Id}")
            .WithColor(Color)
            .WithDescription(description)
            .AddField("Next posts", string.Join('\n', reminder.MinutesBefore.OrderDescending().Select(before =>
                $"<t:{next.Start.AddMinutes(-before).ToUnixTimeSeconds()}:F> ({before} min before)")))
            .AddField("Channel", $"<#{reminder.ChannelId}>", true)
            .AddField("Signed up now", people.Count.ToString(CultureInfo.InvariantCulture), true)
            .Build();

        return new InteractionMessageRequest(
            messages.Count > 0 ? messages[0].Content : ReminderMessage.Preview(reminder.Message, minutes),
            [embed], AllowedMentions: DiscordAllowedMentions.None);
    }

    private async Task AddAsync(DiscordInteraction interaction, ulong guildId, CancellationToken cancellationToken)
    {
        if (!TryParseMinutes(interaction.GetString(Before), out var minutes))
        {
            await client.ReplyAsync(interaction,
                $"Write `before` as up to {MaxTimes} whole minutes between 1 and " +
                $"{EventReminderScheduler.MaxMinutesBefore}, e.g. `30, 5`.", cancellationToken);
            return;
        }

        if (!TryParseEventId(interaction.GetString(Event), out var eventId))
        {
            await client.ReplyAsync(interaction, "Pick an event from the suggestions or paste its link.",
                cancellationToken);
            return;
        }

        await client.Interactions.DeferAsync(interaction, ephemeral: true, cancellationToken);

        var scheduled = (await events.ListAsync(guildId, cancellationToken)).FirstOrDefault(entry => entry.Id == eventId);

        if (scheduled is null)
        {
            await client.EditReplyAsync(interaction,
                "I can't find that event on this server. If it is in a voice or stage channel, I need " +
                "**View Channel** there.", cancellationToken);
            return;
        }

        var now = time.GetUtcNow();

        if (EventSchedule.Next(scheduled, now) is not { } next)
        {
            await client.EditReplyAsync(interaction, "That event has already started and has no later date.",
                cancellationToken);
            return;
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);

        if (await db.EventReminders.CountAsync(entry => entry.GuildId == guildId, cancellationToken) >= MaxReminders)
        {
            await client.EditReplyAsync(interaction,
                $"This server already has {MaxReminders} reminders. Remove one with `/event-reminder remove` first.",
                cancellationToken);
            return;
        }

        var signUps = await events.SignUpsAsync(scheduled, next, cancellationToken);

        var reminder = new EventReminder
        {
            GuildId = guildId,
            EventId = eventId,
            EventName = scheduled.Name,
            ChannelId = interaction.GetSnowflake(Channel)!.Value.Value,
            Message = interaction.GetString(Message)!.Trim(),
            MinutesBefore = minutes,
            HandledUntil = now
        };

        db.EventReminders.Add(reminder);
        await db.SaveChangesAsync(cancellationToken);

        var embed = EmbedFactory.Create()
            .WithTitle($"⏰ Reminder #{reminder.Id} added")
            .WithColor(Color)
            .WithDescription(ReminderMessage.Preview(reminder.Message, minutes[0]))
            .AddField("Event", scheduled.Name)
            .AddField("Next date", $"<t:{next.Start.ToUnixTimeSeconds()}:F>")
            .AddField("Minutes before", string.Join(", ", minutes), true)
            .AddField("Channel", $"<#{reminder.ChannelId}>", true)
            .AddField("Signed up now", signUps.Count.ToString(CultureInfo.InvariantCulture), true)
            .Build();

        await client.Interactions.EditResponseAsync(interaction,
            new InteractionMessageRequest(Embeds: [embed], AllowedMentions: DiscordAllowedMentions.None),
            cancellationToken);
    }

    private async Task ListAsync(DiscordInteraction interaction, ulong guildId, CancellationToken cancellationToken)
    {
        var reminders = await LoadAsync(guildId, cancellationToken);

        if (reminders.Count == 0)
        {
            await client.ReplyAsync(interaction, "There are no event reminders. Add one with `/event-reminder add`.",
                cancellationToken);
            return;
        }

        var embed = EmbedFactory.Create().WithTitle("⏰ Event reminders").WithColor(Color);

        foreach (var reminder in reminders)
            embed.AddField($"#{reminder.Id} {Shorten(reminder.EventName, 50)}",
                $"<#{reminder.ChannelId}>, {string.Join(", ", reminder.MinutesBefore)} min before\n" +
                Shorten(reminder.Message, 80));

        await client.ReplyAsync(interaction, [embed.Build()], cancellationToken);
    }

    private async Task PreviewAsync(DiscordInteraction interaction, ulong guildId, CancellationToken cancellationToken)
    {
        await client.Interactions.DeferAsync(interaction, ephemeral: true, cancellationToken);

        var reminder = TryGetReminderId(interaction, out var id)
            ? (await LoadAsync(guildId, cancellationToken)).Find(entry => entry.Id == id)
            : null;

        if (reminder is null)
        {
            await client.EditReplyAsync(interaction, UnknownReminder, cancellationToken);
            return;
        }

        var scheduled = (await events.ListAsync(guildId, cancellationToken))
            .FirstOrDefault(entry => entry.Id == reminder.EventId);

        if (scheduled is null || EventSchedule.Next(scheduled, time.GetUtcNow()) is not { } next)
        {
            await client.EditReplyAsync(interaction,
                "That event has no later date, or I can't see it anymore, so nothing will be posted.",
                cancellationToken);
            return;
        }

        var people = await events.SignUpsAsync(scheduled, next, cancellationToken);

        await client.Interactions.EditResponseAsync(interaction, BuildPreview(reminder, next, people),
            cancellationToken);
    }

    private async Task RemoveAsync(DiscordInteraction interaction, ulong guildId, CancellationToken cancellationToken)
    {
        var removed = 0;

        if (TryGetReminderId(interaction, out var id))
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);

            removed = await db.EventReminders.Where(entry => entry.GuildId == guildId && entry.Id == id)
                .ExecuteDeleteAsync(cancellationToken);
        }

        await client.ReplyAsync(interaction,
            removed > 0 ? $"Removed reminder #{id}." : UnknownReminder, cancellationToken);
    }

    private static bool TryGetReminderId(DiscordInteraction interaction, out int id) =>
        int.TryParse(interaction.GetString(Reminder)?.Trim().TrimStart('#'), out id);

    private async Task<DiscordApplicationCommandChoice[]> SuggestEventsAsync(ulong guildId, string query,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var hasId = TryParseEventId(query, out var eventId);

        return (await events.ListAsync(guildId, cancellationToken))
            .Where(scheduled => hasId
                ? scheduled.Id == eventId
                : scheduled.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(scheduled => (Scheduled: scheduled, EventSchedule.Next(scheduled, now)?.Start))
            .Where(entry => entry.Start is not null)
            .OrderBy(entry => entry.Start)
            .Take(DiscordLimits.CommandChoices)
            .Select(entry => DiscordApplicationCommandChoice.Text(
                string.Create(CultureInfo.InvariantCulture,
                    $"{Shorten(entry.Scheduled.Name, 70)} ({entry.Start:d MMM HH:mm} UTC)"),
                entry.Scheduled.Id.ToString(CultureInfo.InvariantCulture)))
            .ToArray();
    }

    private async Task<DiscordApplicationCommandChoice[]> SuggestRemindersAsync(ulong guildId, string query,
        CancellationToken cancellationToken) =>
        (await LoadAsync(guildId, cancellationToken))
        .Select(reminder => DiscordApplicationCommandChoice.Text(
            $"#{reminder.Id} {Shorten(reminder.EventName, 40)} ({string.Join(", ", reminder.MinutesBefore)} min)",
            reminder.Id.ToString(CultureInfo.InvariantCulture)))
        .Where(choice => choice.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
        .Take(DiscordLimits.CommandChoices)
        .ToArray();

    private async Task<List<EventReminder>> LoadAsync(ulong guildId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);

        return await db.EventReminders.AsNoTracking()
            .Where(entry => entry.GuildId == guildId)
            .OrderBy(entry => entry.Id)
            .Take(MaxReminders)
            .ToListAsync(cancellationToken);
    }

    private static string Shorten(string text, int length) => text.Length <= length ? text : $"{text[..(length - 1)]}…";

    [GeneratedRegex(@"(?:^|/events/\d+/|[?&]event=)(?<id>\d{15,21})(?=$|[/?#&])")]
    private static partial Regex EventIdPattern();
}
