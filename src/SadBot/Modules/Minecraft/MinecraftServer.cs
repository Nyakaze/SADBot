using Microsoft.Extensions.Options;

namespace SadBot.Modules.Minecraft;

public sealed record MinecraftSnapshot(
    bool Online,
    MinecraftStatus? Status,
    IReadOnlyList<LeaderboardEntry>? Playtime,
    IReadOnlyList<LeaderboardEntry>? Deaths)
{
    public static readonly MinecraftSnapshot Empty = new(false, null, null, null);
}

public sealed class MinecraftServer(
    IOptions<MinecraftOptions> options,
    TimeProvider time,
    ILogger<MinecraftServer> logger)
{
    public static readonly TimeSpan RankingInterval = TimeSpan.FromMinutes(10);

    private static readonly string[] RankingCommands = ["leaderboard time_played", "leaderboard deaths"];

    private readonly SemaphoreSlim _gate = new(1, 1);

    private MinecraftSnapshot _snapshot = MinecraftSnapshot.Empty;
    private DateTimeOffset _nextRankings = DateTimeOffset.MinValue;

    public async Task<MinecraftSnapshot> RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            var status = await TryQueryAsync(cancellationToken);

            _snapshot = _snapshot with { Online = status is not null, Status = status ?? _snapshot.Status };

            if (status is not null && options.Value.HasRcon && time.GetUtcNow() >= _nextRankings)
            {
                _nextRankings = time.GetUtcNow() + RankingInterval;
                await TryUpdateRankingsAsync(cancellationToken);
            }

            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<MinecraftStatus?> TryQueryAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ServerListPing.QueryAsync(options.Value.Address, options.Value.Port, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (_snapshot.Online)
                logger.LogWarning(exception, "The Minecraft server stopped answering");

            return null;
        }
    }

    private async Task TryUpdateRankingsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var replies = await RconClient.ExecuteAsync(options.Value.Address, options.Value.RconPort,
                options.Value.RconPassword!, RankingCommands, cancellationToken);

            var playtime = LeaderboardParser.Parse(replies[0]);
            var deaths = LeaderboardParser.Parse(replies[1]);

            if (playtime is null || deaths is null)
                logger.LogWarning("The Minecraft server did not answer the leaderboard commands with a leaderboard");

            _snapshot = _snapshot with
            {
                Playtime = playtime ?? _snapshot.Playtime,
                Deaths = deaths ?? _snapshot.Deaths
            };
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not load the Minecraft rankings, retrying in {RetryMinutes} minutes",
                RankingInterval.TotalMinutes);
        }
    }
}
