using System.Text.RegularExpressions;

namespace WitchDrawer.Core.Services;

/// <summary>
/// Turns the Markdown body of a GitHub release into short plain text for the update prompt.
/// </summary>
internal static partial class ReleaseNotesFormatter
{
    internal const int MaxLength = 8000;

    /// <param name="releases">Releases to show, newest first.</param>
    internal static string Format(IReadOnlyList<(Version Version, string? Body)> releases)
    {
        var sections = releases
            .Select(release => (release.Version, Text: ToPlainText(release.Body)))
            .Where(section => section.Text.Length > 0)
            .ToList();

        // The prompt already names the latest version, so a single release needs no heading.
        var text = releases.Count == 1
            ? string.Concat(sections.Select(section => section.Text))
            : string.Join("\n\n", sections.Select(section => $"v{section.Version}\n{section.Text}"));

        return text.Length <= MaxLength ? text : text[..MaxLength].TrimEnd() + "...";
    }

    internal static string ToPlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var lines = new List<string>();
        var skippedLevel = 0;
        foreach (var rawLine in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = rawLine.TrimEnd();
            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                var level = heading.Groups[1].Length;
                if (skippedLevel > 0 && level > skippedLevel)
                {
                    continue;
                }

                // Download tables and the page title only make sense on the release page.
                line = heading.Groups[2].Value;
                skippedLevel = IsDownloadHeading(line) ? level : 0;
                if (skippedLevel > 0 || level == 1)
                {
                    continue;
                }
            }
            else if (skippedLevel > 0)
            {
                continue;
            }

            line = ImageRegex().Replace(line, string.Empty);
            line = LinkRegex().Replace(line, "$1");
            line = line.Replace("**", string.Empty, StringComparison.Ordinal)
                .Replace("`", string.Empty, StringComparison.Ordinal);
            lines.Add(BulletRegex().Replace(line, "$1• "));
        }

        return BlankLinesRegex().Replace(string.Join('\n', lines), "\n\n").Trim();
    }

    private static bool IsDownloadHeading(string heading) =>
        heading is "下载"
        || heading.Equals("Download", StringComparison.OrdinalIgnoreCase)
        || heading.Equals("Downloads", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")]
    private static partial Regex ImageRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"^(\s*)[-*+]\s+")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLinesRegex();
}
