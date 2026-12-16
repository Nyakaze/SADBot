using System.Globalization;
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

    private const string Blank = "​";

    private static readonly string Divider = new('━', 22);

    public static DiscordEmbed Render(MinecraftSnapshot snapshot, MinecraftOptions options, DateTimeOffset updatedAt) =>
        EmbedFactory.Create()
            .WithTitle(options.ModpackName)
            .WithUrl(options.ModpackUrl)
            .WithThumbnail(string.IsNullOrWhiteSpace(options.ModpackLogoUrl) ? null : options.ModpackLogoUrl)
            .WithDescription(FormatStatus(snapshot))
            .WithColor(snapshot.Online ? OnlineColor : OfflineColor)
            .AddField(Blank, $"{Divider}\n{Blank}")
            .AddField("Server IP", $"`{options.Address}`", true)
            .AddField("Modpack version", FormatVersion(snapshot.Status, options.ModpackUrl), true)
            .AddField(Blank, $"{Divider}\n{Blank}")
            .AddField("⏱️ Most playtime", FormatRanking(snapshot.Playtime, FormatHours), true)
            .AddField("💀 Most deaths", FormatRanking(snapshot.Deaths, value => value), true)
            .AddField(Blank, Divider)
            .WithFooter("Last updated")
            .WithTimestamp(updatedAt)
            .Build();

    public static string FormatHours(string value)
    {
        if (value.Split(' ') is not [var amount, var unit] ||
            !decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
            return value;

        decimal? hours = unit switch
        {
            "y" => number * 365 * 24,
            "d" => number * 24,
            "h" => number,
            "m" => number / 60,
            "s" => number / 3600,
            _ => null
        };

        return hours switch
        {
            null => value,
            < 0.05m => "<0.1 h",
            _ => string.Create(CultureInfo.InvariantCulture, $"{hours:#,0.0} h")
        };
    }

    private static string FormatStatus(MinecraftSnapshot snapshot) =>
        snapshot is { Online: true, Status: { } status }
            ? $"🟢 **Online**\n{FormatPlayers(status)}"
            : "🔴 **Offline**";

    private static string FormatVersion(MinecraftStatus? status, string url) =>
        string.IsNullOrWhiteSpace(status?.PackVersion)
            ? $"[CurseForge]({url})"
            : $"[{status.PackVersion} - CurseForge]({url})";

    private static string FormatPlayers(MinecraftStatus status)
    {
        var count = $"{status.Online}/{status.Max}";
        var names = status.PlayerNames.Take(ShownPlayers).Select(EscapeName).ToList();

        if (names.Count == 0)
            return count;

        if (status.Online > names.Count)
            names.Add($"+{status.Online - names.Count} more");

        return $"{count} - {string.Join(", ", names)}";
    }

    private static string FormatRanking(IReadOnlyList<LeaderboardEntry>? entries, Func<string, string> formatValue)
    {
        var rows = entries is { Count: > 0 }
            ? entries.Take(RankingSize).Select((entry, index) =>
                $"{FormatRank(index + 1)} {EscapeName(entry.Name)} - **{formatValue(entry.Value)}**")
            : ["No data yet"];

        return $"{Blank}\n{string.Join("\n\n", rows)}";
    }

    private static string FormatRank(int rank) => rank switch
    {
        1 => "🥇",
        2 => "🥈",
        3 => "🥉",
        _ => $@"{rank}\."
    };

    private static string EscapeName(string name) =>
        (name.Length > NameLength ? name[..NameLength] : name).Replace("_", "\\_").Replace("*", "\\*");
}
