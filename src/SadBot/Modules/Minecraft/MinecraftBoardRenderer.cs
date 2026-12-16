using Crovus.Factory;
using Crovus.Models;

namespace SadBot.Modules.Minecraft;

public static class MinecraftBoardRenderer
{
    public const int OnlineColor = 0x57F287;
    public const int OfflineColor = 0xED4245;
    public const int RankingSize = 10;
    public const int ShownPlayers = 12;
    public const int NameLength = 32;

    public static DiscordEmbed Render(MinecraftSnapshot snapshot, MinecraftOptions options, DateTimeOffset updatedAt) =>
        EmbedFactory.Create()
            .WithTitle($"⛏️ {options.ModpackName}")
            .WithUrl(options.ModpackUrl)
            .WithDescription(snapshot.Online ? "🟢 **Online**" : "🔴 **Offline**")
            .WithColor(snapshot.Online ? OnlineColor : OfflineColor)
            .AddField("Server IP", $"`{options.Address}`", true)
            .AddField("Modpack", $"[{FormatVersion(snapshot.Status)}Get it on CurseForge]({options.ModpackUrl})", true)
            .AddField("Players", snapshot is { Online: true, Status: { } status } ? FormatPlayers(status) : "–")
            .AddField("⏱️ Most playtime", FormatRanking(snapshot.Playtime), true)
            .AddField("💀 Most deaths", FormatRanking(snapshot.Deaths), true)
            .WithFooter("Updates automatically")
            .WithTimestamp(updatedAt)
            .Build();

    private static string FormatVersion(MinecraftStatus? status) =>
        string.IsNullOrWhiteSpace(status?.PackVersion) ? string.Empty : $"{status.PackVersion} · ";

    private static string FormatPlayers(MinecraftStatus status)
    {
        var count = $"**{status.Online}/{status.Max}**";
        var names = status.PlayerNames.Take(ShownPlayers).Select(EscapeName).ToList();

        if (names.Count == 0)
            return count;

        if (status.Online > names.Count)
            names.Add($"+{status.Online - names.Count} more");

        return $"{count} · {string.Join(", ", names)}";
    }

    private static string FormatRanking(IReadOnlyList<LeaderboardEntry>? entries) =>
        entries is not { Count: > 0 }
            ? "No data yet"
            : string.Join('\n', entries.Take(RankingSize)
                .Select((entry, index) => $"{FormatRank(index + 1)} {EscapeName(entry.Name)} · **{entry.Value}**"));

    private static string FormatRank(int rank) => rank switch
    {
        1 => "🥇",
        2 => "🥈",
        3 => "🥉",
        _ => $"`{rank,2}.`"
    };

    private static string EscapeName(string name) =>
        (name.Length > NameLength ? name[..NameLength] : name).Replace("_", "\\_").Replace("*", "\\*");
}
