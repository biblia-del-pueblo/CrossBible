using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CrossBible.Library;

/// <summary>Writes the runs of a book (as <see cref="ParseBibleBook"/> makes them) back as markdown.</summary>
public partial class BookText
{
    private static readonly Regex UsfmWord = new(@"^[\p{L}\p{M}]+(?: [\p{L}\p{M}]+)*$", RegexOptions.Compiled);
    private static readonly Regex UsfmNumber = new(@"^[GH][0-9]+$", RegexOptions.Compiled);

    /// <summary>
    /// The markdown of the runs of a book: the chapters (<c># 1</c>) with their titles (<c>##</c>) and verses (<c>@1 text</c>, each on a line of its own),
    /// the words in bold, italics, small caps, words of Jesus, links, footnotes and words with Strong's numbers. What the parser does not keep
    /// (comments, the line breaks inside a verse) is not written. The footnotes are written as BibleMarkdown does: a marker <c>^a^</c> stays in the text, and the
    /// body <c>^a^[note]</c> follows the paragraph (on a line of its own, more notes after it separated by a space), which ends with a blank line, a title or the chapter.
    /// </summary>
    public static string ToMarkdown(IEnumerable<Run> runs)
    {
        var sb = new StringBuilder();
        var notes = new NoteWriter();
        foreach (var run in runs) Write(sb, run, notes);
        notes.Flush(sb); // the notes of a text that ends without a chapter
        if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
        // Line ends are \n only: the text of the runs keeps the \r\n of the file it was read from, and a \n made \r\n again (here, and by the caller for a file
        // with \r\n) would make \r\r\n, and with every save one \r more, each of which shows as a line of its own. The caller gives the file its own line ends.
        return sb.ToString().Replace("\r", "");
    }

    /// <summary>The markdown of one run (and the runs in it): <c>*word*</c> for an italic run, <c>[words]{.wj}</c> for the words of Jesus, and so on; line ends are <c>\n</c>.</summary>
    public static string RunMarkdown(Run run)
    {
        var sb = new StringBuilder();
        Write(sb, run, null);
        return sb.ToString().Replace("\r", "");
    }

    /// <summary>The footnotes of the paragraph that is being written: their markers are in the text, their bodies follow the paragraph.</summary>
    private sealed class NoteWriter
    {
        private readonly List<(string Label, Run Note)> _pending = [];
        private int _count;

        public bool HasPending => _pending.Count > 0;

        /// <summary>The marker of a footnote: its label between ^ (a, b, ... z, aa, ab, ...); the labels of a chapter are all different.</summary>
        public string Add(Run note)
        {
            var label = "";
            for (int n = ++_count; n > 0; n = (n - 1) / 26) label = (char)('a' + (n - 1) % 26) + label;
            _pending.Add((label, note));
            return $"^{label}^";
        }

        public void NewChapter() => _count = 0;

        /// <summary>Writes the bodies of the notes of the paragraph that ends here, on a line after it (more notes after the first, separated by a space).</summary>
        public void Flush(StringBuilder sb)
        {
            if (_pending.Count == 0) return;
            while (sb.Length > 0 && sb[^1] is '\n' or '\r' or ' ') sb.Length--;
            sb.Append('\n');
            sb.Append(string.Join(' ', _pending.Select(p =>
            {
                var body = new StringBuilder();
                WriteChildren(body, p.Note, null);
                return $"^{p.Label}^[{body}]";
            })));
            sb.Append('\n');
            _pending.Clear();
        }
    }

    private static string Escape(string? text) =>
        string.IsNullOrEmpty(text) ? "" : Regex.Replace(text, @"([\[\]*^_\\])", @"\$1");

    private static void EnsureLineStart(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
    }

    private static void WriteChildren(StringBuilder sb, Run run, NoteWriter? notes)
    {
        if (run.Runs?.Any() == true) foreach (var child in run.Runs) Write(sb, child, notes);
        else sb.Append(Escape(run.Text));
    }

    private static string PlainText(Run run) =>
        run.Runs?.Any() == true ? string.Concat(run.Runs.Select(PlainText)) : run.Text ?? "";

    private static void Write(StringBuilder sb, Run run, NoteWriter? notes)
    {
        switch (run.Class)
        {
            case Run.Classes.Chapter:
                notes?.Flush(sb);
                notes?.NewChapter();
                EnsureLineStart(sb);
                sb.Append("# ").Append(run.Chapter).Append('\n');
                WriteChildren(sb, run, notes);
                notes?.Flush(sb); // the chapter ends the paragraph
                EnsureLineStart(sb);
                break;
            case Run.Classes.Title:
                if (notes?.HasPending == true) { notes.Flush(sb); sb.Append('\n'); } // a title ends the paragraph: a blank line after its notes
                EnsureLineStart(sb);
                sb.Append('#', run.TitleLevel > 0 ? run.TitleLevel : 2).Append(' ');
                WriteChildren(sb, run, null);
                sb.Append('\n');
                break;
            case Run.Classes.Verse:
                EnsureLineStart(sb);
                sb.Append('@').Append(run.Position?.Verse ?? 0);
                if (run.Runs?.Any() == true)
                {
                    foreach (var child in run.Runs) Write(sb, child, notes);
                    EnsureLineStart(sb); // a verse of a chapter ends its line
                }
                break;
            case Run.Classes.Paragraph:
                notes?.Flush(sb);
                while (sb.Length > 0 && sb[^1] == (char)10) sb.Length--; // the line end of the text in front is part of the break, not one more
                sb.Append("\n\n");
                break;
            case Run.Classes.LineBreak:
                sb.Append("\\\n");
                break;
            case Run.Classes.Bold:
                sb.Append("**"); WriteChildren(sb, run, notes); sb.Append("**");
                break;
            case Run.Classes.Italic:
                sb.Append('*'); WriteChildren(sb, run, notes); sb.Append('*');
                break;
            case Run.Classes.Footnote:
                if (notes is not null) sb.Append(notes.Add(run));
                else { sb.Append("^["); WriteChildren(sb, run, null); sb.Append(']'); }
                break;
            case Run.Classes.SmallCaps:
                sb.Append('['); WriteChildren(sb, run, notes); sb.Append("]{.smallcaps}");
                break;
            case Run.Classes.WordsOfJesus:
                sb.Append('['); WriteChildren(sb, run, notes); sb.Append("]{.wj}");
                break;
            case Run.Classes.Link:
                sb.Append('['); WriteChildren(sb, run, notes); sb.Append("](").Append(run.Url).Append(')');
                break;
            case Run.Classes.WordWithStrong:
                WriteStrongsWord(sb, run);
                break;
            default:
                WriteChildren(sb, run, notes);
                break;
        }
    }

    private static void WriteStrongsWord(StringBuilder sb, Run run)
    {
        var numbers = string.Join(' ', (run.StrongNumber ?? "").Split([' ', ',', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        if (numbers.Length == 0) { WriteChildren(sb, run, null); return; } // the numbers were taken away: a plain word
        var word = PlainText(run);
        if (run.Lemma is null && run.Morph is null && UsfmWord.IsMatch(word) && UsfmNumber.IsMatch(numbers))
        {
            sb.Append(word.Replace(' ', '_')).Append('_').Append(numbers); // the USFM style: word_G1234
            return;
        }
        sb.Append('['); WriteChildren(sb, run, null); sb.Append("]{strong=\"").Append(numbers).Append('"');
        if (run.Lemma is not null) sb.Append(" lemma=\"").Append(run.Lemma).Append('"');
        if (run.Morph is not null) sb.Append(" x-morph=\"").Append(run.Morph).Append('"');
        sb.Append('}');
    }
}
