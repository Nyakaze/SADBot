using System.Net;
using System.Text.Json;

namespace SadBot.Modules.EventReminders;

public enum RecurrenceFrequency
{
    Yearly = 0,
    Monthly = 1,
    Weekly = 2,
    Daily = 3
}

public sealed record NthWeekday(int N, int Day);

public sealed record RecurrenceRule(RecurrenceFrequency Frequency, int Interval = 1,
    IReadOnlyList<int>? ByWeekday = null, IReadOnlyList<NthWeekday>? ByNWeekday = null, DateTimeOffset? End = null);

public sealed record EventException(ulong EventExceptionId, bool IsCanceled = false,
    DateTimeOffset? ScheduledStartTime = null);

public sealed record ScheduledEvent(ulong Id, ulong GuildId, string Name, DateTimeOffset ScheduledStartTime,
    int Status = ScheduledEvent.Scheduled, RecurrenceRule? RecurrenceRule = null,
    IReadOnlyList<EventException>? GuildScheduledEventExceptions = null)
{
    public const int Scheduled = 1;
    public const int Active = 2;
}

public sealed class DiscordEvents(HttpClient http, ILogger<DiscordEvents> logger)
{
    private const int PageSize = 100;
    private const int Uninterested = 0;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<IReadOnlyList<ScheduledEvent>> ListAsync(ulong guildId, CancellationToken cancellationToken) =>
        await http.GetFromJsonAsync<ScheduledEvent[]>($"guilds/{guildId}/scheduled-events", Json, cancellationToken)
        ?? [];

    public async Task<IReadOnlyList<ulong>> SignUpsAsync(ScheduledEvent scheduled, Occurrence occurrence,
        CancellationToken cancellationToken)
    {
        var path = $"guilds/{scheduled.GuildId}/scheduled-events/{scheduled.Id}";
        var signUps = await ReadSignUpsAsync($"{path}/users", cancellationToken);

        if (scheduled.RecurrenceRule is not null)
        {
            try
            {
                signUps.AddRange(await ReadSignUpsAsync($"{path}/{occurrence.Id}/users", cancellationToken));
            }
            catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.BadRequest
                                                             or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                                                             or HttpStatusCode.MethodNotAllowed)
            {
                logger.LogWarning("Discord returned {Status} for the sign-ups of one date of event {EventId}, " +
                                  "using the sign-ups of the whole series", exception.StatusCode, scheduled.Id);
            }
        }

        var people = new HashSet<ulong>();

        foreach (var signUp in signUps
                     .Where(entry => entry.GuildScheduledEventExceptionId is not { } id || id == occurrence.Id)
                     .OrderBy(entry => entry.GuildScheduledEventExceptionId is not null))
        {
            if (signUp.Response is Uninterested)
                people.Remove(signUp.User.Id);
            else
                people.Add(signUp.User.Id);
        }

        return people.Order().ToArray();
    }

    private async Task<List<SignUp>> ReadSignUpsAsync(string path, CancellationToken cancellationToken)
    {
        var signUps = new List<SignUp>();
        SignUp[] page;

        do
        {
            var after = signUps.Count == 0 ? string.Empty : $"&after={signUps.Max(entry => entry.User.Id)}";

            page = await http.GetFromJsonAsync<SignUp[]>($"{path}?limit={PageSize}{after}", Json, cancellationToken)
                   ?? [];
            signUps.AddRange(page);
        } while (page.Length == PageSize);

        return signUps;
    }

    private sealed record SignUp(SignUpUser User, ulong? GuildScheduledEventExceptionId = null, int? Response = null);

    private sealed record SignUpUser(ulong Id);
}
