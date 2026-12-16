using System.Text.RegularExpressions;

namespace SadBot.Modules.Minecraft;

public sealed record LeaderboardEntry(string Name, string Value);

public static partial class LeaderboardParser
{
    private const string Header = "== Leaderboard [";

    public static IReadOnlyList<LeaderboardEntry>? Parse(string reply) =>
        reply.Contains(Header, StringComparison.Ordinal)
            ? Row().Matches(reply)
                .Select(row => new LeaderboardEntry(row.Groups["name"].Value, row.Groups["value"].Value))
                .ToArray()
            : null;

    [GeneratedRegex(@"#\d{2} (?<name>\S+): (?<value>[^#]+?)\s*(?=#|$)")]
    private static partial Regex Row();
}
