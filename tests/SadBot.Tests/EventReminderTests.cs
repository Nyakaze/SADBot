using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Crovus.Client;
using Crovus.Gateway;
using Crovus.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SadBot.Data;
using SadBot.Modules.EventReminders;

namespace SadBot.Tests;

public sealed class EventScheduleTests
{
    private static readonly DateTimeOffset Start = At("2026-12-21 20:00");

    [Fact]
    public void IdsMatchTheDocumentedExample()
    {
        Assert.Equal(At("2030-12-31 23:00"), EventSchedule.StartOf(2117779587072000000));
        Assert.Equal(2117779587072000000UL, EventSchedule.IdOf(At("2030-12-31 23:00")));
    }

    [Fact]
    public void SingleEventHasOneDateUntilItStarts()
    {
        Assert.Equal([Start], Starts(Event(), Start.AddHours(-1)));
        Assert.Empty(Starts(Event(), Start));
    }

    [Fact]
    public void WeeklyEventContinuesWhenTheStartTimeStaysInThePast() =>
        Assert.Equal([Start.AddDays(21), Start.AddDays(28)],
            Starts(Event(new RecurrenceRule(RecurrenceFrequency.Weekly, ByWeekday: [0])), Start.AddDays(15)));

    [Fact]
    public void EveryOtherWeekSkipsAWeek() =>
        Assert.Equal([Start.AddDays(14)],
            Starts(Event(new RecurrenceRule(RecurrenceFrequency.Weekly, 2, [0])), Start.AddDays(1)));

    [Fact]
    public void WeekdaysSkipTheWeekend() =>
        Assert.Equal(
            [At("2026-12-25 20:00"), At("2026-12-28 20:00")],
            Starts(Event(new RecurrenceRule(RecurrenceFrequency.Daily, ByWeekday: [0, 1, 2, 3, 4])),
                At("2026-12-25 10:00"), 4));

    [Fact]
    public void MonthlyEventUsesTheNthWeekday() =>
        Assert.Equal([At("2027-01-18 20:00")],
            Starts(Event(new RecurrenceRule(RecurrenceFrequency.Monthly, ByNWeekday: [new NthWeekday(3, 0)])),
                At("2027-01-01 00:00"), 31));

    [Fact]
    public void YearlyEventRepeatsOnTheSameDay() =>
        Assert.Equal(At("2027-12-21 20:00"),
            EventSchedule.Next(Event(new RecurrenceRule(RecurrenceFrequency.Yearly)), Start)!.Start);

    [Fact]
    public void SeriesStopsAtItsEnd() =>
        Assert.Equal([Start.AddDays(7)],
            Starts(Event(new RecurrenceRule(RecurrenceFrequency.Weekly, End: Start.AddDays(8))), Start));

    [Fact]
    public void CancelledDatesAreSkippedAndMovedDatesMove()
    {
        var scheduled = Event(new RecurrenceRule(RecurrenceFrequency.Weekly)) with
        {
            GuildScheduledEventExceptions =
            [
                new EventException(EventSchedule.IdOf(Start), IsCanceled: true),
                new EventException(EventSchedule.IdOf(Start.AddDays(7)), ScheduledStartTime: Start.AddDays(8).ToOffset(TimeSpan.FromHours(1)))
            ]
        };

        var upcoming = EventSchedule.Upcoming(scheduled, Start.AddHours(-1), Start.AddDays(13));

        Assert.Equal([new Occurrence(EventSchedule.IdOf(Start.AddDays(7)), Start.AddDays(8))], upcoming);
        Assert.Equal(TimeSpan.Zero, upcoming[0].Start.Offset);
    }

    [Fact]
    public void ADateThatStartedEarlyIsSkipped() =>
        Assert.Equal([Start.AddDays(7)],
            Starts(Event(new RecurrenceRule(RecurrenceFrequency.Weekly)) with { Status = ScheduledEvent.Active },
                Start.AddHours(-1), 8));

    [Theory]
    [InlineData(-31, -60, null)]
    [InlineData(-30, -60, -30)]
    [InlineData(-29, -30, null)]
    [InlineData(-5, -30, -5)]
    [InlineData(-3, -60, -5)]
    [InlineData(-3, -5, null)]
    [InlineData(-20, -25, null)]
    public void OnlyTheLatestUnhandledTimeIsDue(int now, int handledUntil, int? expected)
    {
        var due = EventSchedule.Due([new Occurrence(1, Start)], [30, 5], Start.AddMinutes(handledUntil),
            Start.AddMinutes(now));

        Assert.Equal(expected is { } minutes ? [Start.AddMinutes(minutes)] : [], due.Select(entry => entry.DueAt));
    }

    [Theory]
    [InlineData("2026-12-21 19:30:00.5", 0.5)]
    [InlineData("2026-12-21 19:30:01", 60)]
    [InlineData("2026-12-21 19:30:31", 30)]
    public void TicksRightAfterEveryFullMinute(string now, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), EventReminderScheduler.UntilNextTick(At(now)));

    private static ScheduledEvent Event(RecurrenceRule? rule = null) => new(1, 2, "Event", Start, RecurrenceRule: rule);

    private static DateTimeOffset[] Starts(ScheduledEvent scheduled, DateTimeOffset now, int days = 14) =>
        EventSchedule.Upcoming(scheduled, now, now.AddDays(days)).Select(occurrence => occurrence.Start).ToArray();

    private static DateTimeOffset At(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}

public sealed class ReminderMessageTests
{
    [Theory]
    [InlineData("{people} Gold Saucer Walk in {time}mins!", "<@1> <@2> Gold Saucer Walk in 30mins!")]
    [InlineData("Walk in {time}, {people}!", "Walk in 30, <@1> <@2>!")]
    [InlineData("Walk soon", "<@1> <@2> Walk soon")]
    [InlineData(@"{people}\n{time} Minutes!", "<@1> <@2>\n30 Minutes!")]
    [InlineData(@"{people} \n\n {time} Minutes!", "<@1> <@2>\n\n30 Minutes!")]
    public void FillsInPeopleAndTime(string template, string expected) =>
        Assert.Equal(expected, Assert.Single(ReminderMessage.Build(template, [1, 2], 30)).Content);

    [Fact]
    public void ManyPeopleAreSplitAndPingedOnce()
    {
        var people = Enumerable.Range(0, 150).Select(index => ulong.MaxValue - (ulong)index).ToArray();
        var messages = ReminderMessage.Build("{people} " + new string('x', 900), people, 5);

        Assert.All(messages, message => Assert.InRange(message.Content!.Length, 1, 2000));
        Assert.All(messages, message => message.AllowedMentions!.Validate());
        Assert.Equal(people, messages.SelectMany(message => message.AllowedMentions!.Users).Select(id => id.Value));
    }

    [Fact]
    public void EveryoneIsNeverPinged()
    {
        var message = Assert.Single(ReminderMessage.Build("@everyone {people}", [1], 5));

        Assert.Equal(MentionTypes.None, message.AllowedMentions!.Parse);
        Assert.Equal([new Snowflake(1)], message.AllowedMentions.Users);
    }

    [Fact]
    public void NobodySignedUpMeansNoMessage() => Assert.Empty(ReminderMessage.Build("{people} hi", [], 5));
}

public sealed class EventReminderCommandTests
{
    [Theory]
    [InlineData("1530303445532409996")]
    [InlineData("https://discord.com/events/1510942290011754546/1530303445532409996")]
    [InlineData("https://discord.com/events/1510942290011754546/1530303445532409996/1530303445532409000")]
    [InlineData("https://discord.gg/abc?event=1530303445532409996")]
    public void ParsesEventLinks(string input)
    {
        Assert.True(EventReminderCommands.TryParseEventId(input, out var id));
        Assert.Equal(1530303445532409996UL, id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Gold Saucer")]
    [InlineData("https://discord.com/events/1510942290011754546")]
    public void RejectsOtherEventInput(string? input) =>
        Assert.False(EventReminderCommands.TryParseEventId(input, out _));

    [Theory]
    [InlineData("30, 5", new[] { 30, 5 })]
    [InlineData("5 30;30", new[] { 30, 5 })]
    [InlineData("10080", new[] { 10080 })]
    public void ParsesMinutes(string input, int[] expected)
    {
        Assert.True(EventReminderCommands.TryParseMinutes(input, out var minutes));
        Assert.Equal(expected, minutes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" , ")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1h")]
    [InlineData("10081")]
    [InlineData("1,2,3,4,5,6")]
    public void RejectsInvalidMinutes(string? input) =>
        Assert.False(EventReminderCommands.TryParseMinutes(input, out _));

    [Fact]
    public void PreviewShowsTheRealMessageWithoutPinging()
    {
        var preview = EventReminderCommands.BuildPreview(Reminder(), Next, [1, 2]);

        Assert.Equal("<@1> <@2> 30 Minutes until our weekly Gold Saucer Walk!", preview.Content);
        Assert.Equal(DiscordAllowedMentions.None, preview.AllowedMentions);
        Assert.Equal("<t:1797881100:F> (30 min before)\n<t:1797882600:F> (5 min before)",
            preview.Embeds![0].Fields[0].Value);
    }

    [Fact]
    public void PreviewWorksWithoutSignUps() =>
        Assert.Equal("@people 30 Minutes until our weekly Gold Saucer Walk!",
            EventReminderCommands.BuildPreview(Reminder(), Next, []).Content);

    private static Occurrence Next { get; } = new(1, DateTimeOffset.FromUnixTimeSeconds(1797882900));

    private static EventReminder Reminder() => new()
    {
        Id = 1, EventName = "Gold Saucer Walk", ChannelId = 3, MinutesBefore = [30, 5],
        Message = "{people} {time} Minutes until our weekly Gold Saucer Walk!"
    };

    [Fact]
    public void CommandDefinitionPassesCrovusValidation() =>
        Assert.Equal("event-reminder",
            new EventReminderCommands(null!, null!, null!, TimeProvider.System).Command.Build().Name);
}

public sealed class EventReminderSchedulerTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 21, 20, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeDiscord _discord = new();
    private readonly Clock _clock = new() { Now = Start.AddMinutes(-60) };
    private ContextFactory _contexts = null!;
    private CrovusClient _client = null!;
    private EventReminderScheduler _scheduler = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _contexts = new ContextFactory(new DbContextOptionsBuilder<SadBotDbContext>().UseSqlite(_connection).Options);

        await using var db = _contexts.CreateDbContext();
        await db.Database.EnsureCreatedAsync();

        db.EventReminders.Add(new EventReminder
        {
            GuildId = 1, EventId = 2, EventName = "Event", ChannelId = 3, MinutesBefore = [30, 5],
            Message = "{people} Gold Saucer Walk in {time}mins!", HandledUntil = _clock.Now
        });
        await db.SaveChangesAsync();

        var http = new HttpClient(_discord) { BaseAddress = new Uri("https://discord.test/api/v10/") };

        _client = new CrovusClient(CrovusClientOptions.For("token", GatewayIntents.Guilds), httpClient: http);
        _scheduler = NewScheduler(http);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task PostsOnceAtEveryTime()
    {
        _discord.SeriesSignUps = [User(10), User(11)];

        foreach (var minute in new[] { -31, -30, -29, -6, -5, -4, 0, 1 })
            await TickAsync(minute);

        Assert.Equal(["<@10> <@11> Gold Saucer Walk in 30mins!", "<@10> <@11> Gold Saucer Walk in 5mins!"],
            _discord.Posts);
    }

    [Fact]
    public async Task RepeatsForTheNextDateWithThePeopleOfThatDate()
    {
        _discord.Rule = """{"frequency":2,"interval":1,"by_weekday":[0],"by_n_weekday":null,"end":null}""";
        _discord.SeriesSignUps = [User(10), User(11)];

        var nextWeek = EventSchedule.IdOf(Start.AddDays(7));
        _discord.DateSignUps[nextWeek] = [User(11, nextWeek, 0), User(12, nextWeek, 1)];

        await TickAsync(-30);
        await TickAsync(7 * 24 * 60 - 30);

        Assert.Equal(["<@10> <@11> Gold Saucer Walk in 30mins!", "<@10> <@12> Gold Saucer Walk in 30mins!"],
            _discord.Posts);
    }

    [Fact]
    public async Task UsesTheSeriesWhenDiscordRefusesSingleDates()
    {
        _discord.Rule = """{"frequency":2,"interval":1}""";
        _discord.SeriesSignUps = [User(10)];

        await TickAsync(-30);

        Assert.Equal(["<@10> Gold Saucer Walk in 30mins!"], _discord.Posts);
    }

    [Fact]
    public async Task CatchesUpOnceAfterDowntime()
    {
        _discord.SeriesSignUps = [User(10)];

        await TickAsync(-3);
        await TickAsync(-2);

        Assert.Equal(["<@10> Gold Saucer Walk in 3mins!"], _discord.Posts);
    }

    [Fact]
    public async Task RetriesWhenDiscordFails()
    {
        _discord.SeriesSignUps = [User(10)];
        _discord.Failing = true;
        await TickAsync(-30);
        _discord.Failing = false;
        await TickAsync(-29);

        Assert.Equal(["<@10> Gold Saucer Walk in 29mins!"], _discord.Posts);
    }

    [Fact]
    public async Task ReadsEveryPageOfSignUps()
    {
        _discord.SeriesSignUps = Enumerable.Range(100, 150).Select(id => User((ulong)id)).ToArray();

        await TickAsync(-30);

        Assert.Equal(150, _discord.Posts.Sum(post => post.Split("<@").Length - 1));
    }

    private Task TickAsync(int minutesFromStart)
    {
        _clock.Now = Start.AddMinutes(minutesFromStart).AddSeconds(1);

        return _scheduler.RunOnceAsync(CancellationToken.None);
    }

    private EventReminderScheduler NewScheduler(HttpClient http) =>
        new(_contexts, _client, new DiscordEvents(http, NullLogger<DiscordEvents>.Instance), _clock,
            NullLogger<EventReminderScheduler>.Instance);

    private static (ulong Id, string Json) User(ulong id, ulong? date = null, int response = 1) =>
        (id, $$"""
               {"guild_scheduled_event_id":"2","user":{"id":"{{id}}","username":"u"},"response":{{response}}
               {{(date is null ? "" : $",\"guild_scheduled_event_exception_id\":\"{date}\"")}}}
               """);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ContextFactory(DbContextOptions<SadBotDbContext> options) : IDbContextFactory<SadBotDbContext>
    {
        public SadBotDbContext CreateDbContext() => new(options);
    }

    private sealed class FakeDiscord : HttpMessageHandler
    {
        public string Rule { get; set; } = "null";

        public bool Failing { get; set; }

        public (ulong Id, string Json)[] SeriesSignUps { get; set; } = [];

        public Dictionary<ulong, (ulong Id, string Json)[]> DateSignUps { get; } = [];

        public List<string> Posts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath["/api/v10/".Length..];

            if (path is "channels/3/messages")
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                Posts.Add(JsonDocument.Parse(body).RootElement.GetProperty("content").GetString()!);

                return Respond("""
                               {"id":"9","channel_id":"3","content":"","timestamp":"2026-12-16T12:00:00+00:00",
                                "author":{"id":"5","username":"bot","discriminator":"0"},"embeds":[],
                                "attachments":[],"mentions":[]}
                               """);
            }

            if (path is "guilds/1/scheduled-events")
                return Respond($$"""
                                 [{"id":"2","guild_id":"1","name":"Event","status":1,"entity_type":3,
                                   "scheduled_start_time":"{{Start:O}}","recurrence_rule":{{Rule}}}]
                                 """);

            if (Failing)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            if (path is "guilds/1/scheduled-events/2/users")
                return Page(request, SeriesSignUps);

            return DateSignUps.TryGetValue(ulong.Parse(path.Split('/')[4]), out var users)
                ? Page(request, users)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Page(HttpRequestMessage request, (ulong Id, string Json)[] users)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var after = ulong.Parse(query["after"] ?? "0");

            return Respond($"[{string.Join(',', users.Where(user => user.Id > after)
                .Take(int.Parse(query["limit"]!)).Select(user => user.Json))}]");
        }

        private static HttpResponseMessage Respond(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
