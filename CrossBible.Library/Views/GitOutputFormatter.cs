using System.Text.RegularExpressions;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace CrossBible.Library.UI;

/// <summary>
/// Puts the lines that git writes into the text of the git popup, coloured the way a diff is read: what is added on green, what is removed on red, the heads of the changes (<c>@@</c>) in
/// blue, the files in bold, the markers of <c>git status</c> by what happened to the file. The colours are tints and mid tones that can be read on a light and on a dark background.
/// </summary>
public static class GitOutputFormatter
{
    /// <summary>Where the lines are in the output of git: not in a diff, in the head of the diff of a file (before its first change), or in a change.</summary>
    public enum Section { Plain, FileHead, Hunk }

    private static readonly IBrush AddedBackground = new ImmutableSolidColorBrush(Color.FromArgb(0x44, 0x28, 0xA7, 0x45));
    private static readonly IBrush RemovedBackground = new ImmutableSolidColorBrush(Color.FromArgb(0x44, 0xD7, 0x3A, 0x49));
    private static readonly IBrush Added = new ImmutableSolidColorBrush(Color.Parse("#28A745"));
    private static readonly IBrush Removed = new ImmutableSolidColorBrush(Color.Parse("#D73A49"));
    private static readonly IBrush Changed = new ImmutableSolidColorBrush(Color.Parse("#B08800"));
    private static readonly IBrush Hunk = new ImmutableSolidColorBrush(Color.Parse("#1A6FD1"));
    private static readonly IBrush Dim = new ImmutableSolidColorBrush(Color.Parse("#8A8F98"));

    // "01-Genesis.md | 12 +++++-----": the name, the bar of what was added and removed
    private static readonly Regex StatLine = new(@"^(?<name>.*\|\s+[0-9]+\s?)(?<plus>\+*)(?<minus>-*)$", RegexOptions.Compiled);
    // "git status --short": two characters of what happened (index and tree), a space, the file
    private static readonly Regex StatusLine = new(@"^(?<code>[ MADRCU?!]{2}) (?<file>\S.*)$", RegexOptions.Compiled);

    private static void Add(InlineCollection inlines, string text, IBrush? foreground = null, IBrush? background = null, FontWeight weight = FontWeight.Normal, FontStyle style = FontStyle.Normal)
    {
        if (text.Length == 0) return;
        var run = new Run(text) { FontWeight = weight, FontStyle = style };
        // A brush is only set when there is one: null would not mean "as the text around it", it would make the text invisible.
        if (foreground is not null) run.Foreground = foreground;
        if (background is not null) run.Background = background;
        inlines.Add(run);
    }

    /// <summary>Adds a line (and its end) to the text, and returns the section that the next line is in.</summary>
    public static Section AddLine(InlineCollection inlines, string line, Section section)
    {
        var next = section;
        if (line.StartsWith("> git ")) // a command that is run: what comes is not in a diff yet
        {
            next = Section.Plain;
            Add(inlines, line, Dim, style: FontStyle.Italic);
        }
        else if (line.StartsWith("diff --git"))
        {
            next = Section.FileHead;
            Add(inlines, line, weight: FontWeight.Bold);
        }
        else if (line.StartsWith("@@") && section != Section.Plain)
        {
            next = Section.Hunk;
            Add(inlines, line, Hunk, weight: FontWeight.SemiBold);
        }
        else if (section == Section.Hunk)
        {
            if (line.StartsWith('+')) Add(inlines, line, background: AddedBackground);
            else if (line.StartsWith('-')) Add(inlines, line, background: RemovedBackground);
            else if (line.StartsWith('\\')) Add(inlines, line, Dim, style: FontStyle.Italic); // "\ No newline at end of file"
            else Add(inlines, line);
        }
        else if (section == Section.FileHead) // index, ---, +++, new file mode ...
        {
            Add(inlines, line, Dim);
        }
        else if (StatLine.Match(line) is { Success: true } stat)
        {
            Add(inlines, stat.Groups["name"].Value);
            Add(inlines, stat.Groups["plus"].Value, Added, weight: FontWeight.Bold);
            Add(inlines, stat.Groups["minus"].Value, Removed, weight: FontWeight.Bold);
        }
        else if (StatusLine.Match(line) is { Success: true } status && status.Groups["code"].Value.Trim().Length > 0)
        {
            var code = status.Groups["code"].Value;
            var brush = code.Contains('?') || code.Contains('A') ? Added : code.Contains('D') ? Removed : Changed;
            Add(inlines, code, brush, weight: FontWeight.Bold);
            Add(inlines, " " + status.Groups["file"].Value);
        }
        else if (line.StartsWith("warning:") || line.StartsWith("hint:"))
        {
            Add(inlines, line, Changed, style: FontStyle.Italic); // git's remarks (line ends that will change, ...): seen, but not loud
        }
        else if (line.StartsWith("fatal:") || line.StartsWith("error:"))
        {
            Add(inlines, line, Removed, weight: FontWeight.SemiBold);
        }
        else if (line.Contains("file") && line.Contains("changed") && (line.Contains("insertion") || line.Contains("deletion")))
        {
            // " 1 file changed, 3 insertions(+), 1 deletion(-)"
            Add(inlines, line, Dim);
        }
        else Add(inlines, line);
        inlines.Add(new LineBreak());
        return next;
    }
}
