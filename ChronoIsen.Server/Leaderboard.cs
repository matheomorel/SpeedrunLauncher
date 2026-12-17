using System.Globalization;
using System.Text;

namespace ChronoIsen.Server;

public static class ChronoFormat
{
    public static string Time(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}.{time.Milliseconds:D3}"
            : $"{time.Minutes}:{time.Seconds:D2}.{time.Milliseconds:D3}";
    }

    public static string EscapeMarkdown(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "—";
        var builder = new StringBuilder(value.Length);
        foreach (var c in value.Trim())
        {
            if ("\\`*_{}[]()#+-.!|~>".Contains(c))
                builder.Append('\\');
            builder.Append(c);
        }
        return builder.ToString();
    }

    public static string Date(DateTimeOffset? value) =>
        value is null
            ? "—"
            : value.Value.ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("fr-FR"));
}

public static class Leaderboard
{
    public sealed record Entry(
        string ParticipantId,
        string ParticipantName,
        string? DiscordUserId,
        string CategoryId,
        string CategoryName,
        long FinalTimeMilliseconds,
        string SubmissionId,
        DateTimeOffset? ValidatedAt);

    public static IReadOnlyList<Entry> Build(
        IEnumerable<Submission> submissions, string? category = null)
    {
        var normalizedCategory = string.IsNullOrWhiteSpace(category)
            ? null
            : category.Trim();

        return submissions
            .Where(s => s.Status == "submitted" &&
                        s.ValidationStatus == "validated" &&
                        (normalizedCategory is null ||
                         s.Run.CategoryId.Equals(normalizedCategory, StringComparison.OrdinalIgnoreCase) ||
                         s.Run.CategoryName.Equals(normalizedCategory, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(s => new { s.ParticipantId, Category = s.Run.CategoryId.ToLowerInvariant() })
            .Select(group => group.OrderBy(s => s.Run.FinalTimeMilliseconds).First())
            .OrderBy(s => s.Run.CategoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Run.FinalTimeMilliseconds)
            .Select(s => new Entry(
                s.ParticipantId,
                s.ParticipantName,
                s.ParticipantDiscordUserId,
                s.Run.CategoryId,
                string.IsNullOrWhiteSpace(s.Run.CategoryName) ? s.Run.CategoryId : s.Run.CategoryName,
                s.Run.FinalTimeMilliseconds,
                s.Id,
                s.ValidatedAt))
            .ToList();
    }

    public static string Render(IEnumerable<Submission> submissions, string? category = null)
    {
        var entries = Build(submissions, category);
        if (entries.Count == 0)
            return "Aucune tentative validée pour le moment.";

        var builder = new StringBuilder();
        foreach (var group in entries.GroupBy(e => e.CategoryName))
        {
            if (builder.Length > 0)
                builder.AppendLine();
            builder.AppendLine($"**{ChronoFormat.EscapeMarkdown(group.Key)}**");
            var rank = 1;
            foreach (var entry in group)
            {
                var person = string.IsNullOrWhiteSpace(entry.DiscordUserId)
                    ? ChronoFormat.EscapeMarkdown(entry.ParticipantName)
                    : $"<@{entry.DiscordUserId}>";
                builder.AppendLine(
                    $"{rank}. {person} — **{ChronoFormat.Time(entry.FinalTimeMilliseconds)}** · `{entry.SubmissionId}`");
                rank++;
            }
        }
        var text = builder.ToString().Trim();
        return text.Length <= 3900 ? text : text[..3900] + "\n…";
    }
}
