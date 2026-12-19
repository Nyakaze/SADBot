using System.Globalization;
using System.Text.RegularExpressions;
using Crovus.Factory;
using Crovus.Models;

namespace SadBot.Modules.EventReminders;

public static partial class ReminderMessage
{
    public const int MaxTemplateLength = 1000;

    private const string People = "{people}";
    private const string Time = "{time}";
    private const int MentionLength = 24;

    public static IReadOnlyList<MessageCreateRequest> Build(string template, IReadOnlyList<ulong> people, int minutes)
    {
        var (before, after) = Split(template, minutes);
        var perMessage = Math.Clamp((DiscordLimits.MessageContent - before.Length - after.Length) / MentionLength, 1,
            DiscordAllowedMentions.MaxIds);

        return people.Chunk(perMessage)
            .Select(chunk => new MessageCreateRequest(
                before + string.Join(' ', chunk.Select(id => $"<@{id}>")) + after,
                AllowedMentions: DiscordAllowedMentions.OnlyUsers([.. chunk.Select(id => new Snowflake(id))])))
            .ToArray();
    }

    public static string Preview(string template, int minutes)
    {
        var (before, after) = Split(template, minutes);

        return $"{before}@people{after}";
    }

    private static (string Before, string After) Split(string template, int minutes)
    {
        var text = LineBreakPattern().Replace(template.Trim(), "\n")
            .Replace(Time, minutes.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
        var index = text.IndexOf(People, StringComparison.OrdinalIgnoreCase);

        return index < 0 ? (string.Empty, $" {text}") : (text[..index], text[(index + People.Length)..]);
    }

    [GeneratedRegex(@" *\\n *")]
    private static partial Regex LineBreakPattern();
}
