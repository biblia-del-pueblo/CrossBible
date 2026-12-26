using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Threading;

namespace CrossBible.Library.UI;

/// <summary>
/// Edit mode: while <see cref="IsEditing"/> is set, the text is made from the same runs as the reading text (see FlatText), and the runs that have
/// <see cref="BookText.Run.IsEditable"/> can be edited in place: typing, deleting, the arrow keys, selecting with the mouse, copying, cutting, pasting
/// and undo. What is typed changes the <c>Text</c> of the run it is in; leaving the mode writes the books that were changed back as markdown
/// (see <see cref="BookText.ToMarkdown(IEnumerable{BookText.Run})"/>), and shows the reading text again where the reader was.
/// </summary>
public partial class BibleTextBlock
{
    /// <summary>True while the editable runs are edited. Set by the pen button of <see cref="BibleToolbar"/>.</summary>
    public static readonly StyledProperty<bool> IsEditingProperty =
        AvaloniaProperty.Register<BibleTextBlock, bool>(nameof(IsEditing));

    public bool IsEditing { get => GetValue(IsEditingProperty); set => SetValue(IsEditingProperty, value); }

    /// <summary>What a run was before a step: its text, or (for a word with Strong's numbers) its numbers.</summary>
    private readonly record struct RunState(BookText.Run Run, string? Text, string? Strong, bool IsStrong);

    private readonly List<(List<RunState> Changes, int Caret, List<Action> Reverts)> _undo = new(); // Reverts: what puts back the runs that were removed or replaced
    private const int UndoLimit = 100;
    private readonly HashSet<BookText.Book> _dirtyBooks = new(); // the books with a run that was edited
    private bool _caretActive;                                    // the reader clicked or typed: the caret is shown (before that it is nowhere)

    /// <summary>Whether the text at <see cref="Position"/> has anything to edit (<see cref="BookText.HasEditableText"/>: in a text of several Bibles read together, the verses of the editable ones can be edited).</summary>
    public bool CanEdit => Position?.Book?.BookText is { HasEditableText: true };

    private void OnIsEditingChanged(bool editing)
    {
        if (editing) BeginEdit();
        else _ = EndEditAsync();
    }

    private void BeginEdit()
    {
        if (!CanEdit)
        {
            SetCurrentValue(IsEditingProperty, false);
            return;
        }
        _dirtyBooks.Clear();
        _undo.Clear();
        _caretActive = false;
        _anchor = _caret = 0;
        _ = RebuildAsync(); // the text is made again for editing (the editable runs as they are, no hyphens), where the reader is
        Focus();
    }

    private async Task EndEditAsync()
    {
        if (_strongPopup is not null) _strongPopup.IsOpen = false;
        var dirty = _dirtyBooks.ToList();
        _dirtyBooks.Clear();
        _undo.Clear();
        _caretActive = false;
        _anchor = _caret = 0;

        foreach (var book in dirty)
        {
            string original = book.Markdown;
            try
            {
                var markdown = BookText.ToMarkdown(book.Runs);
                if (original.Contains("\r\n")) markdown = markdown.Replace("\n", "\r\n"); // ToMarkdown writes \n only
                book.Markdown = markdown;
                // Parsing again (to be sure that the markdown makes the text that was edited) and writing the file are work for a worker thread.
                var runs = await Task.Run(() =>
                {
                    var parsed = BookText.ParseBibleBook(book).ToList();
                    if (!string.IsNullOrEmpty(book.File))
                    {
                        // The markdown is made from the runs: what the runs do not keep is lost, so the file as it was is kept once.
                        try { if (!System.IO.File.Exists(book.File + ".bak")) System.IO.File.Copy(book.File, book.File + ".bak"); }
                        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Could not back up {book.File}: {ex}"); }
                        System.IO.File.WriteAllText(book.File, markdown, new System.Text.UTF8Encoding(false));
                    }
                    return parsed;
                });
                book.Runs = runs;
            }
            catch (Exception ex)
            {
                book.Markdown = original;
                System.Diagnostics.Debug.WriteLine($"Could not save {book.File}: {ex}");
            }
        }
        // The books of a combined text copy the runs that were replaced: they are made again from the new ones (so that the next edit changes the runs that are written).
        if (BookText?.Sources is { Count: > 0 })
            foreach (var combined in BookText.Books.Where(b => dirty.Any(d => d.Index == b.Index))) combined.ResetRuns();
        if (dirty.Count > 0) lock (_pieceCache) _pieceCache.Clear(); // the pieces were made from the runs that are replaced
        // The reading text again, where the reader was.
        _inlinesVersion++;
        await RebuildAsync();
    }

    /// <summary>
    /// Search and replace in the editable Bibles of the text (the verses of all their books, not the footnotes or titles): what the edits so far changed is written first, then every
    /// match of <paramref name="pattern"/> is replaced (<paramref name="replacement"/> may use $1 and so on) and the books are written (each once kept as <c>.bak</c>) and parsed again.
    /// With <paramref name="only"/> (one of the Bibles of the text), <paramref name="bookIndex"/>, <paramref name="chapter"/> and <paramref name="verse"/> only that verse is changed.
    /// Returns the number of replacements. The undo steps of the edit mode are gone after it.
    /// </summary>
    public async Task<int> ReplaceAllAsync(System.Text.RegularExpressions.Regex pattern, string replacement, BookText? only = null, int bookIndex = 0, int chapter = 0, int verse = 0)
    {
        if (BookText is not { } text) return 0;
        if (IsEditing) await EndEditAsync(); // the edits so far are in the runs: they are written before the files are changed (the mode stays on)
        var editable = (text.Sources is { Count: > 0 } sources ? sources.ToList() : new List<BookText> { text }).Where(t => t.IsEditable && (only is null || ReferenceEquals(t, only))).ToList();
        int total = 0;
        var changedIndexes = new HashSet<int>();
        await Task.Run(() =>
        {
            foreach (var source in editable)
                foreach (var book in source.Books.Where(b => b.IsBible && !string.IsNullOrEmpty(b.File) && (only is null || b.Index == bookIndex)))
                {
                    var original = book.Markdown;
                    var changed = only is null ? BibleMarkdown.WordIndex.ReplaceInVerses(original, pattern, replacement, out int count)
                        : BibleMarkdown.WordIndex.ReplaceInVerses(original, pattern, replacement, (chapter, verse), out count);
                    if (count == 0 || changed == original) continue;
                    try
                    {
                        book.Markdown = changed;
                        var runs = BookText.ParseBibleBook(book).ToList(); // first: a text that does not parse is not written
                        try { if (!System.IO.File.Exists(book.File + ".bak")) System.IO.File.Copy(book.File, book.File + ".bak"); }
                        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Could not back up {book.File}: {ex}"); }
                        System.IO.File.WriteAllText(book.File, changed, new System.Text.UTF8Encoding(false));
                        book.Runs = runs;
                        total += count;
                        changedIndexes.Add(book.Index);
                    }
                    catch (Exception ex)
                    {
                        book.Markdown = original;
                        System.Diagnostics.Debug.WriteLine($"Could not save {book.File}: {ex}");
                    }
                }
        });
        if (total > 0)
        {
            if (text.Sources is { Count: > 0 }) foreach (var combined in text.Books.Where(b => changedIndexes.Contains(b.Index))) combined.ResetRuns();
            lock (_pieceCache) _pieceCache.Clear();
            _inlinesVersion++;
            await RebuildAsync();
        }
        return total;
    }

    /// <summary>Writes what was edited so far to the files (the mode stays on). Done before something reads the files, such as running bibmark on the folder.</summary>
    public async Task SaveEditsAsync()
    {
        if (IsEditing && _dirtyBooks.Count > 0) await EndEditAsync();
    }

    /// <summary>The runs of a book were replaced (its source was saved): the text that was made from the old ones is forgotten and made again, where the reader is.</summary>
    public async Task ReloadAfterSourceChangedAsync()
    {
        lock (_pieceCache) _pieceCache.Clear();
        _inlinesVersion++;
        await RebuildAsync();
    }

    // ---- The caret, as a place in a run (the window of chapters changes under it) ----------------------

    private (BookText.Run Run, int Offset)? CaretRun()
    {
        if (!IsEditing || !_caretActive || _flat is not { } window) return null;
        foreach (var r in window.Edits)
            if (r.Start <= _caret && _caret <= r.End) return (r.Run, _caret - r.Start);
        return null;
    }

    private void RestoreCaret((BookText.Run Run, int Offset)? place)
    {
        if (place is not { } p || _flat is not { } window) return;
        foreach (var r in window.Edits)
            if (ReferenceEquals(r.Run, p.Run)) { _anchor = _caret = Math.Min(r.Start + p.Offset, r.End); return; }
        _caretActive = false;
    }

    // ---- Changing the runs ----------------------------------------------------------------------------

    /// <summary>
    /// The text of the books of the window changed (the runs in <paramref name="runs"/>): the books are marked as changed, and the chapters that the runs are in
    /// are made again (the others come from the cache) and flowed again; the lines of the other chapters are kept.
    /// </summary>
    private void RefreshEdited(IReadOnlyCollection<BookText.Run> runs)
    {
        foreach (var run in runs)
        {
            // A run of a combined text is a copy: the run it was copied from is what is written, so it gets the change, and its book is the one that changed.
            if (run.Source is { } source)
            {
                source.Text = run.Text;
                source.StrongNumber = run.StrongNumber;
            }
            if ((run.Source ?? run).Position?.Book is { } book) _dirtyBooks.Add(book);
        }
        if (_flat is not { } window || Books is not { } books) return;
        lock (_pieceCache)
            foreach (var run in runs)
            {
                if (run.Position?.Book is not { } b || books.FirstOrDefault(x => SameBook(x, b)) is not { } book) continue;
                int i = ChaptersOf(book).FindIndex(c => c.Chapter == run.Position.Chapter);
                if (i >= 0) _pieceCache.Remove((book, i));
            }
        var rebuilt = BuildWindow(MakeFlatContext(), window.Books, window.FirstBook, window.First, window.LastBook, window.Last);
        _flat = rebuilt;
        AttachFloats(rebuilt);
        _inlinesVersion++;
        MarkDirty();
        _layer.InvalidateVisual();
    }

    private List<Action> PushUndo(IEnumerable<RunState> changes)
    {
        var reverts = new List<Action>();
        _undo.Add((changes.ToList(), _caret, reverts));
        if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
        return reverts;
    }

    // ---- The structure of the runs: empty runs go, typed markdown is parsed -------------------------------

    private static readonly System.Text.RegularExpressions.Regex MarkdownTrigger = new(@"[*\\\[\]^_}]", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The runs that are a span around other runs, or around a text of their own: when nothing is left in them they are removed too.</summary>
    private static bool IsSpan(BookText.Run.Classes c) => c is BookText.Run.Classes.Text or BookText.Run.Classes.Italic or BookText.Run.Classes.Bold
        or BookText.Run.Classes.SmallCaps or BookText.Run.Classes.WordWithStrong or BookText.Run.Classes.WordsOfJesus or BookText.Run.Classes.Greek
        or BookText.Run.Classes.Hebrew or BookText.Run.Classes.Arabic or BookText.Run.Classes.Link;

    /// <summary>The trees of runs that hold a run: the one it is in, and for a run of a combined text the one of the text it is a copy of (with that run).</summary>
    private static IEnumerable<(IEnumerable<BookText.Run>? Roots, BookText.Run Run)> Trees(BookText.Run run)
    {
        yield return (run.Position?.Book?.Runs, run);
        if (run.Source is { } source) yield return (source.Position?.Book?.Runs, source);
    }

    /// <summary>The list that holds <paramref name="target"/> and its place in it (null when it is not in the lists of <paramref name="runs"/>).</summary>
    private static (List<BookText.Run> List, int Index)? Find(IEnumerable<BookText.Run>? runs, BookText.Run target)
    {
        if (runs is not List<BookText.Run> list) return null;
        int i = list.FindIndex(r => ReferenceEquals(r, target));
        if (i >= 0) return (list, i);
        foreach (var r in list)
            if (Find(r.Runs, target) is { } found) return found;
        return null;
    }

    private static BookText.Run? FindParent(IEnumerable<BookText.Run>? runs, List<BookText.Run> child)
    {
        if (runs is not List<BookText.Run> list) return null;
        foreach (var r in list)
        {
            if (ReferenceEquals(r.Runs, child)) return r;
            if (FindParent(r.Runs, child) is { } found) return found;
        }
        return null;
    }

    /// <summary>Removes a run that has no text left, and the spans around it that have nothing else in them. Undo puts them back.</summary>
    private static void RemoveEmpty(BookText.Run run, List<Action> reverts)
    {
        foreach (var (roots, node) in Trees(run))
        {
            var current = node;
            while (Find(roots, current) is { } place)
            {
                var (list, index) = place;
                list.RemoveAt(index);
                var (l, i, removed) = (list, index, current);
                reverts.Add(() => l.Insert(Math.Min(i, l.Count), removed));
                var parent = FindParent(roots, list); // the span around it goes too when it has nothing else
                if (parent is null || !(IsSpan(parent.Class) || parent.Class == BookText.Run.Classes.Title) || list.Count > 0) break; // a title with no text is gone too
                current = parent;
            }
        }
    }

    private static int PlainLength(IEnumerable<BookText.Run>? runs) =>
        runs?.Sum(r => r.Class == BookText.Run.Classes.Footnote ? 1 : r.Runs?.Any() == true ? PlainLength(r.Runs) : r.Text?.Length ?? 0) ?? 0; // a footnote is its marker

    private static void LinkSources(IReadOnlyList<BookText.Run> copies, IReadOnlyList<BookText.Run> sources)
    {
        for (int i = 0; i < Math.Min(copies.Count, sources.Count); i++)
        {
            copies[i].Source = sources[i];
            if (copies[i].Runs is List<BookText.Run> c && sources[i].Runs is List<BookText.Run> s) LinkSources(c, s);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex TypedVerseMarker = new(@"(?<![^ \n])@(?<n>[0-9]+)(?=[ \t])", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The verse marker (<c>@12</c> followed by a space) that the caret, at <paramref name="caret"/> in <paramref name="text"/>, has just completed (typed behind or in it); null when none.</summary>
    private static System.Text.RegularExpressions.Match? VerseMarkerAt(string? text, int caret)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('@')) return null;
        foreach (System.Text.RegularExpressions.Match m in TypedVerseMarker.Matches(text))
            if (caret > m.Index && caret <= m.Index + m.Length + 1) return m;
        return null;
    }

    /// <summary>Whether a span has nothing in it (what <c>**</c> makes of an italic that has no end yet).</summary>
    private static bool HasEmptySpan(IEnumerable<BookText.Run> runs) =>
        runs.Any(r => r.Class is BookText.Run.Classes.Italic or BookText.Run.Classes.Bold or BookText.Run.Classes.SmallCaps or BookText.Run.Classes.WordsOfJesus or BookText.Run.Classes.Link
            && PlainLength(r.Runs) == 0 || r.Runs?.Any() == true && HasEmptySpan(r.Runs));

    /// <summary>
    /// A typed or pasted text that has markdown in it (<c>**bold**</c>, <c>*italic*</c>, <c>^[footnote]</c>, <c>word_G1234</c>, an escaped <c>\*</c>) is parsed
    /// (<see cref="BookText.ParseText"/>): the plain run that holds it is replaced by the runs it makes. A verse marker (<c>@12 </c>) starts a new verse there: the rest of the
    /// verse becomes the verse. Returns how many characters of the text of the run the markdown took away (the caret moves back by that much), or the place of the caret
    /// when it is not just behind the typed text any more.
    /// </summary>
    private static (int Taken, (BookText.Run Run, int Offset)? Caret) ParseTypedMarkdown(BookText.Run run, int caretInRun, List<Action> reverts)
    {
        if (run.Class != BookText.Run.Classes.Text || run.Runs?.Any() == true || run.Position is null) return (0, null);
        var text = run.Text ?? "";
        if (VerseMarkerAt(text, caretInRun) is { } marker && SplitVerse(run, marker, reverts) is { } caret) return (0, caret);

        if (StrongWordAtCaret(run, caretInRun, reverts) is { } strongTaken) return (strongTaken, null);
        if (ConstructAtCaret(run, caretInRun, reverts) is { } constructTaken) return (constructTaken, null);
        if (EmbraceAcrossRuns(run, caretInRun, reverts) is { } embraceTaken) return (embraceTaken, null);
        if (ConstructFromCaret(run, caretInRun, reverts) is { } fromTaken) return (fromTaken, null);
        if (EmbraceForward(run, caretInRun, reverts) is { } forwardTaken) return (forwardTaken, null);
        if (EmbraceBracketAcrossRuns(run, caretInRun, reverts) is { } bracketTaken) return (bracketTaken, null);
        if (BracketFromCaret(run, caretInRun, reverts) is { } bracketFromTaken) return (bracketFromTaken, null);
        if (EmbraceBracketForward(run, caretInRun, reverts) is { } bracketForwardTaken) return (bracketForwardTaken, null);

        var parsed = BookText.ParseText(text, run.Position).ToList();
        if (parsed.Any(r => r.Class is BookText.Run.Classes.Verse or BookText.Run.Classes.Title or BookText.Run.Classes.Chapter or BookText.Run.Classes.Paragraph or BookText.Run.Classes.LineBreak)) return (0, null);
        if (HasEmptySpan(parsed) || parsed.Any(IsHalfBold)) return (0, null); // ** is not yet a bold: the second * is typed first, the text goes on
        bool plain = parsed.All(r => r.Class == BookText.Run.Classes.Text && r.Runs?.Any() != true);
        int removedChars = text.Length - PlainLength(parsed);
        if (plain)
        {
            if (removedChars == 0) return (0, null);
            run.Text = string.Concat(parsed.Select(r => r.Text)); // only escapes were taken away (an escaped * is a *)
            return (removedChars, null);
        }
        foreach (var (roots, node) in Trees(run))
        {
            if (Find(roots, node) is not { } place) continue;
            var (list, index) = place;
            // The tree of the source text gets its own runs, parsed from the text that its run has now (the typed text is in the copy only so far), and the copies know their source.
            List<BookText.Run> made;
            if (ReferenceEquals(node, run)) made = parsed;
            else
            {
                node.Text = text;
                made = BookText.ParseText(node.Text ?? "", node.Position).ToList();
                LinkSources(parsed, made);
            }
            list.RemoveAt(index);
            list.InsertRange(index, made);
            var (l, i, old, added) = (list, index, node, made);
            reverts.Add(() =>
            {
                foreach (var r in added) l.Remove(r);
                l.Insert(Math.Min(i, l.Count), old);
            });
        }
        return (removedChars, null);
    }

    /// <summary>
    /// A verse marker typed in a plain run of a verse starts a new verse: the text in front of it stays in the verse, the rest of the verse (the text behind the number and
    /// the runs that come after) becomes the verse with that number, behind it. Returns the place for the caret (in the new verse, behind the number), null when the run is not
    /// directly in a verse (then nothing is changed).
    /// </summary>
    private static (BookText.Run Run, int Offset)? SplitVerse(BookText.Run run, System.Text.RegularExpressions.Match marker, List<Action> reverts)
    {
        var text = run.Text ?? "";
        int number = int.Parse(marker.Groups["n"].Value);
        string before = text[..marker.Index], after = text[(marker.Index + marker.Length)..];
        (BookText.Run After, BookText.Run Verse)? shown = null;
        BookText.Run? sourceAfter = null, sourceVerse = null;
        foreach (var (roots, node) in Trees(run))
        {
            if (Find(roots, node) is not { } place) return shown is null ? null : (shown.Value.After, Math.Min(1, after.Length));
            var (list, index) = place;
            if (FindParent(roots, list) is not { Class: BookText.Run.Classes.Verse } verse || Find(roots, verse) is not { } versePlace) return null;
            if (!ReferenceEquals(node, run)) node.Text = text; // the typed text is in the copy only so far
            var position = new BookText.VersePosition { Book = verse.Position.Book, Chapter = verse.Position.Chapter, Verse = number };
            var afterRun = new BookText.Run { Class = BookText.Run.Classes.Text, Text = after, Position = position, Runs = Enumerable.Empty<BookText.Run>() };
            var moved = list.Skip(index + 1).ToList();
            // the space that was typed behind the number and the one that follows it: once
            BookText.Run? trimmed = null;
            string? trimmedText = null;
            if (after.EndsWith(' ') && moved.FirstOrDefault() is { Class: BookText.Run.Classes.Text } firstMoved && (firstMoved.Text ?? "").StartsWith(' '))
            {
                (trimmed, trimmedText) = (firstMoved, firstMoved.Text);
                firstMoved.Text = firstMoved.Text![1..];
            }
            var tail = new List<BookText.Run> { afterRun };
            tail.AddRange(moved);
            var newVerse = new BookText.Run { Class = BookText.Run.Classes.Verse, Text = "", Position = position, Runs = tail };
            var oldPositions = moved.SelectMany(AllRuns).Select(r => (r, r.Position)).ToList();
            foreach (var r in moved.SelectMany(AllRuns)) r.Position = position; // the runs that moved belong to the new verse
            string originalText = node.Text ?? "";
            bool dropFirst = before.Length == 0;
            list.RemoveRange(index + 1, list.Count - index - 1);
            if (dropFirst) list.RemoveAt(index); else node.Text = before;
            var (chapterList, verseIndex) = versePlace;
            chapterList.Insert(verseIndex + 1, newVerse);
            var (l, i, n, cl, vi, nv) = (list, index, node, chapterList, verseIndex, newVerse);
            reverts.Add(() =>
            {
                cl.Remove(nv);
                if (dropFirst) l.Insert(Math.Min(i, l.Count), n); else n.Text = originalText;
                l.AddRange(moved);
                if (trimmed is not null) trimmed.Text = trimmedText;
                foreach (var (r, pos) in oldPositions) r.Position = pos;
            });
            if (ReferenceEquals(node, run)) shown = (afterRun, newVerse); else (sourceAfter, sourceVerse) = (afterRun, newVerse);
        }
        if (shown is { } s && sourceAfter is not null) { s.After.Source = sourceAfter; s.Verse.Source = sourceVerse; }
        return shown is null ? null : (shown.Value.After, Math.Min(1, after.Length));
    }

    private static bool SameText(BookText.Run a, BookText.Run b) =>
        ReferenceEquals((a.Source ?? a).Position?.Book?.BookText, (b.Source ?? b).Position?.Book?.BookText);

    /// <summary>The verse (a run of a chapter) that holds <paramref name="run"/>, anywhere in it.</summary>
    private static BookText.Run? VerseOf(IEnumerable<BookText.Run>? roots, BookText.Run run)
    {
        if (roots is not List<BookText.Run> chapters) return null;
        foreach (var chapter in chapters)
            if (chapter.Runs != null)
                foreach (var child in chapter.Runs)
                    if (child.Class == BookText.Run.Classes.Verse && AllRuns(child).Any(r => ReferenceEquals(r, run))) return child;
        return null;
    }

    /// <summary>The verse of the same text that comes before (<paramref name="step"/> -1) or after (1) <paramref name="verse"/> in its chapter, null when there is none.</summary>
    private static BookText.Run? NeighbourVerse(IEnumerable<BookText.Run>? roots, BookText.Run verse, int step)
    {
        if (Find(roots, verse) is not { } place) return null;
        for (int i = place.Index + step; i >= 0 && i < place.List.Count; i += step)
            if (place.List[i].Class == BookText.Run.Classes.Verse && SameText(place.List[i], verse)) return place.List[i];
        return null;
    }

    /// <summary>
    /// Takes away the number of <paramref name="later"/>: its text goes on in <paramref name="earlier"/> (the verse before it in the same chapter), and the verse is gone.
    /// Done in the runs that are shown and in the runs of the text they are copies of. A space that would be there twice at the join is kept once. Undo puts the verse back.
    /// Returns the place for the caret (the join), null when nothing was done.
    /// </summary>
    private static (BookText.Run Run, int Offset)? MergeVerses(BookText.Run earlier, BookText.Run later, List<Action> reverts)
    {
        var pairs = new List<(IEnumerable<BookText.Run>? Roots, BookText.Run Earlier, BookText.Run Later)> { (earlier.Position?.Book?.Runs, earlier, later) };
        if (earlier.Source is { } es && later.Source is { } ls) pairs.Add((es.Position?.Book?.Runs, es, ls));
        foreach (var (roots, e, l) in pairs) // all or nothing
            if (Find(roots, l) is not { } lp || Find(roots, e) is not { } ep || !ReferenceEquals(lp.List, ep.List)) return null;

        (BookText.Run Run, int Offset)? caret = null;
        foreach (var (roots, e, l) in pairs)
        {
            var (chapterList, laterIndex) = Find(roots, l)!.Value;
            var moved = (l.Runs ?? Enumerable.Empty<BookText.Run>()).ToList();
            var oldEarlierRuns = e.Runs;
            var merged = new List<BookText.Run>(e.Runs ?? Enumerable.Empty<BookText.Run>());
            // a space that ends the verse and one that starts the next: once
            var endRun = AllRuns(e).LastOrDefault(r => r.Runs?.Any() != true && !string.IsNullOrEmpty(r.Text));
            var startRun = moved.SelectMany(AllRuns).FirstOrDefault(r => r.Runs?.Any() != true && !string.IsNullOrEmpty(r.Text));
            string? startText = startRun?.Text, endText = endRun?.Text;
            if (endRun?.Text is { } e0 && e0.EndsWith((char)10)) endRun.Text = e0.TrimEnd((char)13, (char)10); // the line end of the verse before is not kept at the join
            if (startRun is { Text: { } t } && t.StartsWith(' ') && endRun?.Text is { } et && et.EndsWith(' ')) startRun.Text = t[1..];
            merged.AddRange(moved);
            e.Runs = merged;
            chapterList.RemoveAt(laterIndex);
            var oldPositions = moved.SelectMany(AllRuns).Select(r => (r, r.Position)).ToList();
            foreach (var r in moved.SelectMany(AllRuns)) r.Position = e.Position;
            var (cl, li, ll, er, oer, sr, st, enr, ent) = (chapterList, laterIndex, l, e, oldEarlierRuns, startRun, startText, endRun, endText);
            reverts.Add(() =>
            {
                er.Runs = oer!;
                cl.Insert(Math.Min(li, cl.Count), ll);
                if (sr is not null) sr.Text = st;
                if (enr is not null) enr.Text = ent;
                foreach (var (r, pos) in oldPositions) r.Position = pos;
            });
            if (caret is null)
            {
                if (startRun is { Text.Length: > 0 }) caret = (startRun, 0);
                else if (endRun is not null) caret = (endRun, endRun.Text?.Length ?? 0);
            }
        }
        return caret;
    }

    /// <summary>The verse numbers inside a deletion go: the verses whose text was reached are one verse (the first of them) when the selected text is gone.</summary>
    private static void MergeAffectedVerses(IReadOnlyList<BookText.Run> affected, List<Action> reverts)
    {
        BookText.Run? previous = null;
        foreach (var run in affected)
        {
            var verse = VerseOf(run.Position?.Book?.Runs, run);
            if (verse is null) continue;
            if (previous is not null && !ReferenceEquals(previous, verse) && SameText(previous, verse)) MergeVerses(previous, verse, reverts);
            else previous = verse;
        }
    }

    /// <summary>
    /// Backspace right behind a verse number (at the start of the verse) or Delete at the end of the verse before it takes the number away: the two verses become one.
    /// True when that was what the key did.
    /// </summary>
    private bool DeleteVerseNumber(bool backwards)
    {
        if (_flat is not { } window) return false;
        RunRange? edit = null;
        foreach (var r in window.Edits)
        {
            var text = r.Run.Text ?? "";
            // behind the number: at the start of the text of the verse (its first space belongs to the number: "5 text")
            bool atStart = backwards && (_caret == r.Start || (_caret == r.Start + 1 && text.StartsWith(' ')));
            bool atEnd = !backwards && _caret == r.End;
            if (atStart || atEnd) { edit = r; break; }
        }
        if (edit is null)
        {
            // The caret is on the number of a verse (in front of it, or behind it): the text of that verse comes next, as if the caret were at the start of it.
            foreach (var r in window.Edits)
            {
                if (r.Start <= _caret || r.Start - _caret > 12) continue;
                var gap = window.Text[_caret..r.Start];
                if (gap.All(c => char.IsDigit(c) || c == ' ' || c == (char)160)) { edit = r; backwards = true; break; }
            }
        }
        if (edit is not { } found) return false;
        var run = found.Run;
        var roots = run.Position?.Book?.Runs;
        if (VerseOf(roots, run) is not { } verse) return false;
        BookText.Run? earlier, later;
        if (backwards)
        {
            if (!ReferenceEquals(FirstLeaf(verse), run)) return false; // not the first text of the verse
            (earlier, later) = (NeighbourVerse(roots, verse, -1), verse);
        }
        else
        {
            if (!ReferenceEquals(LastLeaf(verse), run)) return false; // not the last text of the verse (a paragraph break or a footnote may follow it)
            (earlier, later) = (verse, NeighbourVerse(roots, verse, 1));
        }
        if (earlier is null || later is null || !later.IsEditable || !earlier.IsEditable) return false;
        if (HasParagraphAfter(earlier) || (Find(roots, earlier) is { } ep && ep.List.Skip(ep.Index + 1).TakeWhile(r => !(r.Class == BookText.Run.Classes.Verse && SameText(r, earlier))).Any(r => r.Class == BookText.Run.Classes.Paragraph)))
        {
            // a paragraph ends the verse before: the key takes that away, the verses are two still
            var removeReverts = PushUndo(Array.Empty<RunState>());
            if (RemoveParagraphAfter(earlier, removeReverts))
            {
                RefreshEdited([run]);
                return true;
            }
            _undo.RemoveAt(_undo.Count - 1);
        }

        var startRun = (later.Runs ?? Enumerable.Empty<BookText.Run>()).SelectMany(AllRuns).FirstOrDefault(r => r.Runs?.Any() != true && !string.IsNullOrEmpty(r.Text));
        var changed = new List<BookText.Run>();
        if (startRun is not null) changed.Add(startRun);
        changed.Add(run);
        var reverts = PushUndo(changed.Distinct().Select(r => new RunState(r, r.Text, null, false)));
        if (MergeVerses(earlier, later, reverts) is not { } caret)
        {
            _undo.RemoveAt(_undo.Count - 1);
            return false;
        }
        RefreshEdited(changed.Distinct().ToList());
        RestoreCaret(caret);
        return true;
    }

    /// <summary>The spans whose markers can be shown again: bold, italic, words of Jesus, small caps and links.</summary>
    private static bool IsMarkdownSpan(BookText.Run.Classes c) => c is BookText.Run.Classes.Bold or BookText.Run.Classes.Italic or BookText.Run.Classes.WordsOfJesus
        or BookText.Run.Classes.SmallCaps or BookText.Run.Classes.Link;

    /// <summary>
    /// Backspace at the end of a bold, italic, words of Jesus, small caps or link span (the caret is at the end of its last text), or Delete at its start, shows the markers of the span again as text
    /// (<c>*word*</c>), the next Backspace deletes the one behind the caret as any character. The words in the span stay what they are (a word with Strong's numbers keeps them).
    /// Undo puts the span back.
    /// True when that was what the key did.
    /// </summary>
    private bool ShowSpanMarkdown(bool atEnd = true)
    {
        if (_flat is not { } window) return false;
        var leaf = window.Edits.Where(r => (atEnd ? r.End == _caret : r.Start == _caret) && r.End > r.Start).Select(r => r.Run).FirstOrDefault();
        if (leaf is null || !leaf.IsEditable) return false;
        var roots = leaf.Position?.Book?.Runs;
        // The innermost span that ends where the caret is: the leaf is the last in every list on the way up to it.
        BookText.Run? span = null;
        var current = leaf;
        while (Find(roots, current) is { } place)
        {
            if ((atEnd ? place.Index != place.List.Count - 1 : place.Index != 0) || FindParent(roots, place.List) is not { } parent) break;
            if (IsMarkdownSpan(parent.Class)) { span = parent; break; }
            current = parent;
            if (parent.Class is BookText.Run.Classes.Verse or BookText.Run.Classes.Chapter or BookText.Run.Classes.Title) break;
        }
        if (span is null) return false;

        var reverts = PushUndo(Array.Empty<RunState>());
        (BookText.Run Run, int Offset)? caret = null;
        List<BookText.Run>? shown = null;
        foreach (var (treeRoots, node) in Trees(span))
        {
            if (Find(treeRoots, node) is not { } place) continue;
            var (list, index) = place;
            // The markers come back as text in front of and behind the runs that were in the span: those stay as they are, so a word with Strong's numbers keeps them (and is
            // never written out as word_G1234 in the text).
            var (open, close) = MarkersOf(node);
            BookText.Run Marker(string t) => new() { Class = BookText.Run.Classes.Text, Text = t, Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
            var opening = Marker(open);
            var made = new List<BookText.Run> { opening };
            made.AddRange(node.Runs ?? Enumerable.Empty<BookText.Run>());
            var closing = Marker(close);
            made.Add(closing);
            if (ReferenceEquals(node, span))
            {
                shown = made;
                caret = atEnd ? (closing, close.Length) : (opening, 0);
            }
            else if (shown is not null) LinkSources(shown, made);
            list.RemoveAt(index);
            list.InsertRange(index, made);
            var (l, i, old, added) = (list, index, node, made);
            reverts.Add(() => { foreach (var r in added) l.Remove(r); l.Insert(Math.Min(i, l.Count), old); });
        }
        if (shown is null) { _undo.RemoveAt(_undo.Count - 1); return false; }
        RefreshEdited([span]);
        RestoreCaret(caret!.Value);
        return true;
    }

    /// <summary>The markdown that stands in front of and behind the text of a span: <c>*</c> and <c>*</c> for an italic, <c>[</c> and <c>]{.wj}</c> for the words of Jesus, and so on.</summary>
    private static (string Open, string Close) MarkersOf(BookText.Run span) => span.Class switch
    {
        BookText.Run.Classes.Bold => ("**", "**"),
        BookText.Run.Classes.Italic => ("*", "*"),
        BookText.Run.Classes.WordsOfJesus => ("[", "]{.wj}"),
        BookText.Run.Classes.SmallCaps => ("[", "]{.smallcaps}"),
        BookText.Run.Classes.Link => ("[", "](" + span.Url + ")"),
        _ => ("", ""),
    };

    /// <summary>
    /// A footnote shows its markdown (<c>^[the note]</c>, as a plain text that can be edited and deleted like any text) with Backspace right behind its marker, or Delete right in front
    /// of it. Typing the closing <c>]</c> again makes the footnote of it. True when that was what the key did.
    /// </summary>
    private bool DeleteFootnote(bool backwards)
    {
        if (_flat is not { } window) return false;
        foreach (var note in window.Notes)
        {
            if (note.Source is not { } run || !run.IsEditable || !(backwards ? _caret == note.End : _caret == note.Start)) continue;
            var reverts = PushUndo(Array.Empty<RunState>());
            BookText.Run? shown = null;
            ReplaceRun(run, node =>
            {
                var plain = new BookText.Run { Class = BookText.Run.Classes.Text, Text = BookText.RunMarkdown(node), Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
                if (ReferenceEquals(node, run)) shown = plain;
                return [plain];
            }, reverts);
            if (shown is null) { _undo.RemoveAt(_undo.Count - 1); return false; }
            RefreshEdited([run]);
            RestoreCaret((shown, backwards ? shown.Text!.Length : 0));
            return true;
        }
        return false;
    }

    /// <summary>
    /// A text typed behind a word with Strong's numbers that is not a letter (a space, a comma) is not part of the word: it is a plain run of its own, behind the word, so the
    /// numbers stay on the word alone. Done in the runs that are shown and in the runs of the text they are copies of; undo takes it away.
    /// </summary>
    /// <summary>The word with Strong's numbers that holds <paramref name="leaf"/> as the end of its text (the word is a run, with the text as a run in it), null when it is not in one.</summary>
    private static BookText.Run? StrongOwner(BookText.Run leaf)
    {
        if (leaf.Class == BookText.Run.Classes.WordWithStrong && leaf.Runs?.Any() != true) return leaf;
        var roots = leaf.Position?.Book?.Runs;
        if (Find(roots, leaf) is not { } place || place.Index != place.List.Count - 1) return null;
        return FindParent(roots, place.List) is { Class: BookText.Run.Classes.WordWithStrong } parent ? parent : null;
    }

    /// <summary>Whether <paramref name="leaf"/> is (part of) the text of a word with Strong's numbers.</summary>
    private static bool InStrongWord(BookText.Run leaf)
    {
        var roots = leaf.Position?.Book?.Runs;
        return Find(roots, leaf) is { } place && FindParent(roots, place.List) is { Class: BookText.Run.Classes.WordWithStrong };
    }

    private static BookText.Run? InsertAfter(BookText.Run run, string text, List<Action> reverts)
    {
        BookText.Run? shown = null, original = null;
        foreach (var (roots, node) in Trees(run))
        {
            if (Find(roots, node) is not { } place) continue;
            var (list, index) = place;
            var added = new BookText.Run { Class = BookText.Run.Classes.Text, Text = text, Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
            list.Insert(index + 1, added);
            var (l, a) = (list, added);
            reverts.Add(() => l.Remove(a));
            if (ReferenceEquals(node, run)) shown = added; else original = added;
        }
        if (shown is not null && original is not null) shown.Source = original;
        return shown;
    }

    /// <summary>Replaces <paramref name="run"/> in the runs that are shown and in those of the text they are copies of, by what <paramref name="make"/> makes from the run of each; undo puts it back.</summary>
    private static void ReplaceRun(BookText.Run run, Func<BookText.Run, List<BookText.Run>> make, List<Action> reverts)
    {
        List<BookText.Run>? shown = null;
        var typedText = run.Text; // before the first tree changes anything: the runs of the other tree are made from it
        foreach (var (roots, node) in Trees(run))
        {
            if (Find(roots, node) is not { } place) continue;
            var (list, index) = place;
            if (!ReferenceEquals(node, run)) node.Text = typedText; // the typed text is in the copy only so far
            var made = make(node);
            if (ReferenceEquals(node, run)) shown = made; else if (shown is not null) LinkSources(shown, made);
            list.RemoveAt(index);
            list.InsertRange(index, made);
            var (l, i, old, added) = (list, index, node, made);
            reverts.Add(() =>
            {
                foreach (var r in added) l.Remove(r);
                l.Insert(Math.Min(i, l.Count), old);
            });
        }
    }

    /// <summary>An italic that has a * at its start or end (what <c>**word*</c> makes: a bold that is not closed yet) is not an italic.</summary>
    private static bool IsHalfBold(BookText.Run r) =>
        r.Class == BookText.Run.Classes.Italic && (r.Text ?? "") is var t && (t.StartsWith('*') || t.EndsWith('*') || t.StartsWith('_') || t.EndsWith('_'));

    private static bool IsConstruct(BookText.Run r) =>
        r.Class == BookText.Run.Classes.Footnote || (IsMarkdownSpan(r.Class) && PlainLength(r.Runs) > 0 && !IsHalfBold(r));

    /// <summary>
    /// The markdown that ends at the caret (the character that was just typed completes it: <c>*word*</c>, <c>**word**</c>, <c>[words]{.wj}</c>, <c>^[note]</c>) becomes its runs, whatever else
    /// is in the same text (a marker that has no end yet stays text). Returns how many characters of the flat text it took away, null when no markdown ends there.
    /// </summary>
    private static int? ConstructAtCaret(BookText.Run run, int caret, List<Action> reverts)
    {
        var text = run.Text ?? "";
        for (int k = caret - 2; k >= 0; k--)
        {
            if (text[k] is not ('*' or '_' or '[' or '^')) continue;
            if (text[k] is '*' or '_' && k > 0 && text[k - 1] == text[k] && !(k + 1 < caret && text[k + 1] == text[k])) continue; // the second * (or _) of a ** (or __) is not an italic
            if (text[k] == '_' && (InWordChar(text, k - 1) || (text[caret - 1] == '_' && InWordChar(text, caret)))) continue; // the text in front of and behind decides: a _ in a word is no emphasis
            var parsed = BookText.ParseText(text[k..caret], run.Position).ToList();
            if (parsed.Count != 1 || !IsConstruct(parsed[0])) continue;
            int taken = (caret - k) - PlainLength(parsed);
            ReplaceRun(run, node =>
            {
                var t = node.Text ?? "";
                var made = new List<BookText.Run>();
                if (k > 0) made.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = t[..k], Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() });
                made.AddRange(ReferenceEquals(node, run) ? parsed : BookText.ParseText(t[k..caret], node.Position));
                if (caret < t.Length) made.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = t[caret..], Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() });
                return made;
            }, reverts);
            return taken;
        }
        return null;
    }

    private static int LastMarker(string text, int length, char mark)
    {
        for (int i = text.Length - length; i >= 0; i--)
            if (MarkerAt(text, i, length, mark)) return i;
        return -1;
    }

    /// <summary>Whether a character is part of a word: an underscore next to it does not open or close an emphasis (<c>word_G1234</c>).</summary>
    private static bool InWordChar(string text, int at) => at >= 0 && at < text.Length && char.IsLetterOrDigit(text[at]);

    /// <summary>
    /// A <c>*</c> or <c>**</c> typed behind a word closes the italic or bold that was opened in a text before: the words between (a word with Strong's numbers is a run of its own)
    /// are in it, as runs. Returns how many characters of the flat text it took away (the two markers), null when nothing was opened.
    /// </summary>
    private static int? EmbraceAcrossRuns(BookText.Run run, int caret, List<Action> reverts)
    {
        var text = run.Text ?? "";
        var typed = text[..Math.Min(caret, text.Length)];
        char mark = typed.Length > 0 ? typed[^1] : ' ';
        if (mark is not ('*' or '_')) return null;
        int length = typed.Length >= 2 && typed[^2] == mark ? 2 : 1;
        if (typed[..^length].Contains(mark)) return null; // an earlier marker in this text: not this way
        if (mark == '_' && text.Length > typed.Length && char.IsLetterOrDigit(text[typed.Length])) return null; // a closing _ is not in a word
        (BookText.Run Node, int Index, int Opener, int Offset)? Plan(BookText.Run node)
        {
            if (Find(node.Position?.Book?.Runs, node) is not { } place) return null;
            var (list, index) = place;
            for (int j = index - 1; j >= 0; j--)
            {
                var r = list[j];
                if (r.Class is BookText.Run.Classes.Verse or BookText.Run.Classes.Title or BookText.Run.Classes.Chapter or BookText.Run.Classes.Paragraph or BookText.Run.Classes.LineBreak) return null; // a footnote or a word with Strong's numbers between the markers is in the span
                if (r.Class != BookText.Run.Classes.Text || r.Runs?.Any() == true) continue; // inside the span: a word with numbers, another span
                int at = LastMarker(r.Text ?? "", length, mark);
                if (at >= 0 && !(mark == '_' && InWordChar(r.Text ?? "", at - 1))) return (node, index, j, at); // an opening _ is not in a word
            }
            return null;
        }
        var plans = Trees(run).Select(t => Plan(t.Run)).ToList();
        if (plans.Count == 0 || plans.Any(p => p is null)) return null;

        List<BookText.Run>? shown = null;
        foreach (var plan in plans)
        {
            var (node, index, opener, offset) = plan!.Value;
            if (!ReferenceEquals(node, run)) node.Text = text; // the typed text is in the copy only so far
            var list = Find(node.Position?.Book?.Runs, node)!.Value.List;
            var snapshot = list.ToList();
            var first = list[opener];
            string firstText = first.Text ?? "", nodeText = node.Text ?? "";
            string pre = firstText[..offset], post = firstText[(offset + length)..];
            string inner = nodeText[..(typed.Length - length)], tail = nodeText[typed.Length..];
            var children = new List<BookText.Run>();
            BookText.Run NewText(string t) => new() { Class = BookText.Run.Classes.Text, Text = t, Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
            if (post.Length > 0) children.Add(NewText(post));
            children.AddRange(list.Skip(opener + 1).Take(index - opener - 1));
            if (inner.Length > 0) children.Add(NewText(inner));
            if (PlainLength(children) == 0) return null;
            var span = new BookText.Run { Class = length == 2 ? BookText.Run.Classes.Bold : BookText.Run.Classes.Italic, Text = "", Position = node.Position, Runs = children };
            var replacement = new List<BookText.Run>();
            if (pre.Length > 0) { first.Text = pre; replacement.Add(first); }
            replacement.Add(span);
            if (tail.Length > 0) { node.Text = tail; replacement.Add(node); }
            list.RemoveRange(opener, index - opener + 1);
            list.InsertRange(opener, replacement);
            var (l, snap, f, ft, n, nt) = (list, snapshot, first, firstText, node, nodeText);
            reverts.Add(() => { l.Clear(); l.AddRange(snap); f.Text = ft; n.Text = nt; });
            if (shown is null) shown = replacement;
            else LinkSources(shown, replacement);
        }
        return 2 * length;
    }

    /// <summary>A marker of <paramref name="length"/> (1 or 2) times <paramref name="mark"/> (<c>*</c> or <c>_</c>) at <paramref name="at"/>, and not part of a longer row of them.</summary>
    private static bool MarkerAt(string text, int at, int length, char mark)
    {
        if (at < 0 || at + length > text.Length) return false;
        for (int i = 0; i < length; i++) if (text[at + i] != mark) return false;
        return (at == 0 || text[at - 1] != mark) && (at + length >= text.Length || text[at + length] != mark);
    }

    private static int FirstMarker(string text, int length, char mark)
    {
        for (int i = 0; i < text.Length; i++)
            if (MarkerAt(text, i, length, mark)) return i;
        return -1;
    }

    /// <summary>
    /// A <c>*</c> or <c>**</c> typed last, in front of a word that already has its closing marker behind it in the same text (<c>word*</c> becomes <c>*word*</c>): the markdown that
    /// starts at the typed marker is converted, as one that ends at the caret is. Returns how many characters in front of the caret it took away (the opening marker), null when none.
    /// </summary>
    private static int? ConstructFromCaret(BookText.Run run, int caret, List<Action> reverts)
    {
        var text = run.Text ?? "";
        caret = Math.Min(caret, text.Length);
        char mark = caret > 0 ? text[caret - 1] : ' ';
        if (mark is not ('*' or '_')) return null;
        int length = caret >= 2 && text[caret - 2] == mark ? 2 : 1;
        int start = caret - length;
        if (mark == '_' && InWordChar(text, start - 1)) return null; // an opening _ is not in a word
        for (int e = caret; e + length <= text.Length; e++)
        {
            if (!MarkerAt(text, e, length, mark)) continue;
            int end = e + length;
            if (mark == '_' && InWordChar(text, end)) continue; // a closing _ is not followed by a word
            var parsed = BookText.ParseText(text[start..end], run.Position).ToList();
            if (parsed.Count != 1 || !IsConstruct(parsed[0])) continue;
            ReplaceRun(run, node =>
            {
                var t = node.Text ?? "";
                var made = new List<BookText.Run>();
                if (start > 0) made.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = t[..start], Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() });
                made.AddRange(ReferenceEquals(node, run) ? parsed : BookText.ParseText(t[start..end], node.Position));
                if (end < t.Length) made.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = t[end..], Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() });
                return made;
            }, reverts);
            return length; // the opening marker was in front of the caret, the closing one behind it
        }
        return null;
    }

    /// <summary>
    /// The same across runs: the opening <c>*</c> or <c>**</c> is typed last, and the closing one is in a text after it (the words between, such as words with Strong's numbers, are runs of
    /// their own). Returns how many characters in front of the caret it took away, null when no closing marker follows.
    /// </summary>
    private static int? EmbraceForward(BookText.Run run, int caret, List<Action> reverts)
    {
        var text = run.Text ?? "";
        caret = Math.Min(caret, text.Length);
        char mark = caret > 0 ? text[caret - 1] : ' ';
        if (mark is not ('*' or '_')) return null;
        int length = caret >= 2 && text[caret - 2] == mark ? 2 : 1;
        if (text[caret..].Contains(mark) || (mark == '_' && InWordChar(text, caret - length - 1))) return null; // an opening _ is not in a word
        (BookText.Run Node, int Index, int Closer, int Offset)? Plan(BookText.Run node)
        {
            if (Find(node.Position?.Book?.Runs, node) is not { } place) return null;
            var (list, index) = place;
            for (int j = index + 1; j < list.Count; j++)
            {
                var r = list[j];
                if (r.Class is BookText.Run.Classes.Verse or BookText.Run.Classes.Title or BookText.Run.Classes.Chapter or BookText.Run.Classes.Paragraph or BookText.Run.Classes.LineBreak) return null; // a footnote or a word with Strong's numbers between the markers is in the span
                if (r.Class != BookText.Run.Classes.Text || r.Runs?.Any() == true) continue;
                int at = FirstMarker(r.Text ?? "", length, mark);
                if (at >= 0 && !(mark == '_' && InWordChar(r.Text ?? "", at + length))) return (node, index, j, at); // a closing _ is not in a word
            }
            return null;
        }
        var plans = Trees(run).Select(t => Plan(t.Run)).ToList();
        if (plans.Count == 0 || plans.Any(p => p is null)) return null;

        List<BookText.Run>? shown = null;
        foreach (var plan in plans)
        {
            var (node, index, closer, offset) = plan!.Value;
            if (!ReferenceEquals(node, run)) node.Text = text; // the typed text is in the copy only so far
            var list = Find(node.Position?.Book?.Runs, node)!.Value.List;
            var snapshot = list.ToList();
            var last = list[closer];
            string nodeText = node.Text ?? "", lastText = last.Text ?? "";
            string pre = nodeText[..(caret - length)], inner = nodeText[caret..], before = lastText[..offset], tail = lastText[(offset + length)..];
            BookText.Run NewText(string t) => new() { Class = BookText.Run.Classes.Text, Text = t, Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
            var children = new List<BookText.Run>();
            if (inner.Length > 0) children.Add(NewText(inner));
            children.AddRange(list.Skip(index + 1).Take(closer - index - 1));
            if (before.Length > 0) children.Add(NewText(before));
            if (PlainLength(children) == 0) return null;
            var span = new BookText.Run { Class = length == 2 ? BookText.Run.Classes.Bold : BookText.Run.Classes.Italic, Text = "", Position = node.Position, Runs = children };
            var replacement = new List<BookText.Run>();
            if (pre.Length > 0) { node.Text = pre; replacement.Add(node); }
            replacement.Add(span);
            if (tail.Length > 0) { last.Text = tail; replacement.Add(last); }
            list.RemoveRange(index, closer - index + 1);
            list.InsertRange(index, replacement);
            var (l, snap, n, nt, f, ft) = (list, snapshot, node, nodeText, last, lastText);
            reverts.Add(() => { l.Clear(); l.AddRange(snap); n.Text = nt; f.Text = ft; });
            if (shown is null) shown = replacement;
            else LinkSources(shown, replacement);
        }
        return length;
    }

    // A word with Strong's numbers as it is written in the markdown: words joined by _ (the _ are spaces), then _G or _H and the number: in_the_beginning_H7225. It is complete when a
    // character that is not part of a word comes behind the number.
    private static readonly System.Text.RegularExpressions.Regex StrongToken =
        new(@"(?<![\p{L}\p{M}_])[\p{L}\p{M}]+(?:_[\p{L}\p{M}]+)*_[GH][0-9]+(?=[^\p{L}\p{N}_])", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The complete Strong's word (<c>word_G1234</c>) that the caret at <paramref name="caret"/> has just completed (typed in it, or the character behind it); null when none.</summary>
    private static System.Text.RegularExpressions.Match? StrongTokenAt(string? text, int caret)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('_')) return null;
        foreach (System.Text.RegularExpressions.Match m in StrongToken.Matches(text))
            if (caret > m.Index && caret <= m.Index + m.Length + 1) return m;
        return null;
    }

    /// <summary>
    /// <c>word_G1234</c> typed in a plain text becomes a word with Strong's numbers (a run of its own, the number on the word) as soon as it is complete. Returns how many characters in
    /// front of the caret that took away (the _ and the number), null when there is no such word.
    /// </summary>
    private static int? StrongWordAtCaret(BookText.Run run, int caret, List<Action> reverts)
    {
        var text = run.Text ?? "";
        if (StrongTokenAt(text, caret) is not { } m) return null;
        int start = m.Index, end = m.Index + m.Length;
        var parsed = BookText.ParseText(m.Value, run.Position).ToList();
        if (parsed.Count != 1 || parsed[0].Class != BookText.Run.Classes.WordWithStrong) return null;
        int wordLength = PlainLength(parsed);
        ReplaceRun(run, node =>
        {
            var t = node.Text ?? "";
            var made = new List<BookText.Run>();
            if (start > 0) made.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = t[..start], Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() });
            made.AddRange(ReferenceEquals(node, run) ? parsed : BookText.ParseText(t[start..end], node.Position));
            if (end < t.Length) made.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = t[end..], Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() });
            return made;
        }, reverts);
        return Math.Max(0, Math.Min(caret, end) - (start + wordLength));
    }

    private static readonly System.Text.RegularExpressions.Regex StrongNumberToken = new(@"^_(?<n>[GH][0-9]+)", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private BookText.Run? _strongTail; // the word whose number was just set by typing _G12: digits typed right behind it go on with the number
    private int _strongTailCaret = -1;

    /// <summary>
    /// <c>_G1234</c> or <c>_H7225</c> typed in a plain run right behind a word with Strong's numbers is the number of that word: the word gets it (in place of the ones it had) and the
    /// typed text is gone. It is applied when it is complete (a character that is no letter or digit follows it). Returns how many characters in front of the caret that took
    /// away and the word, null when it is not that.
    /// </summary>
    private static (int Taken, BookText.Run Word)? TypedStrongNumber(BookText.Run run, int caret, List<Action> reverts)
    {
        if (run.Class != BookText.Run.Classes.Text || run.Runs?.Any() == true) return null;
        var text = run.Text ?? "";
        var m = StrongNumberToken.Match(text);
        if (!m.Success || caret < 2 || caret > m.Length + 1) return null;
        if (m.Length < text.Length && char.IsLetterOrDigit(text[m.Length])) return null; // the number goes on
        string number = m.Groups["n"].Value.ToUpperInvariant();

        (BookText.Run Node, List<BookText.Run> List, int Index, BookText.Run Word)? Plan(BookText.Run node)
        {
            if (Find(node.Position?.Book?.Runs, node) is not { } place || place.Index == 0) return null;
            var word = place.List[place.Index - 1];
            if (word.Class != BookText.Run.Classes.WordWithStrong) return null;
            if (m.Length == text.Length && place.Index + 1 < place.List.Count
                && place.List[place.Index + 1] is { Class: BookText.Run.Classes.Text, Text: { Length: > 0 } nextText } && char.IsLetterOrDigit(nextText[0])) return null; // the number may go on in the next text
            return (node, place.List, place.Index, word);
        }
        var plans = Trees(run).Select(t => Plan(t.Run)).ToList();
        if (plans.Count == 0 || plans.Any(p => p is null)) return null;

        BookText.Run? shownWord = null;
        foreach (var plan in plans)
        {
            var (node, list, index, word) = plan!.Value;
            if (!ReferenceEquals(node, run)) node.Text = text; // the typed text is in the copy only so far
            string oldNumber = word.StrongNumber ?? "", oldText = node.Text ?? "";
            word.StrongNumber = number;
            string rest = text[m.Length..];
            bool removed = rest.Length == 0;
            if (removed) list.RemoveAt(index); else node.Text = rest;
            var (l, i, n, w, on, ot, rm) = (list, index, node, word, oldNumber, oldText, removed);
            reverts.Add(() =>
            {
                w.StrongNumber = on;
                if (rm) l.Insert(Math.Min(i, l.Count), n);
                n.Text = ot;
            });
            shownWord ??= word;
        }
        return (Math.Min(caret, m.Length), shownWord!);
    }

    private static readonly System.Text.RegularExpressions.Regex TypedTitleStart = new(@"^(?<pre>\s*)## $", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// <c>## </c> typed at the start of the text of a verse (in the first plain text of the verse, with nothing but spaces in front of it) makes a title in front of the verse: a title run,
    /// with a placeholder text for the reader to type over. The typed characters are taken away. Returns the text of the new title (to be selected), null when it is not that.
    /// </summary>
    private static BookText.Run? TypedTitle(BookText.Run run, int caret, List<Action> reverts)
    {
        if (run.Class != BookText.Run.Classes.Text || run.Runs?.Any() == true) return null;
        var text = run.Text ?? "";
        var m = TypedTitleStart.Match(text[..Math.Min(caret, text.Length)]);
        if (!m.Success) return null;
        int cutAt = m.Groups["pre"].Length;

        (BookText.Run Node, List<BookText.Run> ChapterList, int VerseIndex, BookText.Run Verse)? Plan(BookText.Run node)
        {
            if (Find(node.Position?.Book?.Runs, node) is not { } place || place.Index != 0) return null; // the first text of the verse
            var roots = node.Position?.Book?.Runs;
            if (FindParent(roots, place.List) is not { Class: BookText.Run.Classes.Verse } verse || Find(roots, verse) is not { } versePlace) return null;
            return (node, versePlace.List, versePlace.Index, verse);
        }
        var plans = Trees(run).Select(t => Plan(t.Run)).ToList();
        if (plans.Count == 0 || plans.Any(p => p is null)) return null;

        string placeholder = Localizer.Get("NewTitle");
        BookText.Run? shownLeaf = null;
        BookText.Run? shownTitle = null;
        foreach (var plan in plans)
        {
            var (node, chapterList, verseIndex, verse) = plan!.Value;
            if (!ReferenceEquals(node, run)) node.Text = text; // the typed text is in the copy only so far
            var position = new BookText.VersePosition { Book = verse.Position.Book, Chapter = verse.Position.Chapter, Verse = 0 };
            var leaf = new BookText.Run { Class = BookText.Run.Classes.Text, Text = placeholder, Position = position, Runs = Enumerable.Empty<BookText.Run>() };
            var title = new BookText.Run
            {
                Class = BookText.Run.Classes.Title, Text = placeholder, TitleLevel = 2, Position = position, Runs = new List<BookText.Run> { leaf },
                First = verseIndex > 0 && chapterList[verseIndex - 1].Class == BookText.Run.Classes.Title,
            };
            string originalText = node.Text ?? "";
            node.Text = originalText.Remove(cutAt, 3); // "## " is gone
            chapterList.Insert(verseIndex, title);
            var (cl, t, n, ot) = (chapterList, title, node, originalText);
            reverts.Add(() => { cl.Remove(t); n.Text = ot; });
            if (shownTitle is null) { shownTitle = title; shownLeaf = leaf; }
            else LinkSources([shownTitle], [title]);
        }
        return shownLeaf;
    }

    /// <summary>Selects the whole text of a run (the placeholder of a new title: what is typed next replaces it).</summary>
    private void SelectRun(BookText.Run run)
    {
        if (_flat is not { } window) return;
        foreach (var r in window.Edits)
            if (ReferenceEquals(r.Run, run)) { _caretActive = true; SetSelection(r.Start, r.End); return; }
    }

    /// <summary>The first text of a run that has text (not the text of a footnote), null when there is none.</summary>
    private static BookText.Run? FirstLeaf(BookText.Run run)
    {
        if (run.Runs?.Any() != true) return string.IsNullOrEmpty(run.Text) ? null : run;
        foreach (var child in run.Runs)
        {
            if (child.Class == BookText.Run.Classes.Footnote) continue;
            if (FirstLeaf(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>The last text of a run that has text (not the text of a footnote), null when there is none.</summary>
    private static BookText.Run? LastLeaf(BookText.Run run)
    {
        if (run.Runs?.Any() != true) return string.IsNullOrEmpty(run.Text) ? null : run;
        foreach (var child in run.Runs.Reverse())
        {
            if (child.Class == BookText.Run.Classes.Footnote) continue;
            if (LastLeaf(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>
    /// Enter at the end of a verse (the caret is at the end of its last text) ends the paragraph there: a paragraph break at the end of the verse. The caret goes on to the start of the
    /// next verse. True when that was what the key did (a verse that has one already is left as it is).
    /// </summary>
    private bool InsertParagraph()
    {
        if (_flat is not { } window) return false;
        foreach (var edit in window.Edits.Where(r => r.End == _caret && r.End > r.Start))
        {
            var leaf = edit.Run;
            if (!leaf.IsEditable || VerseOf(leaf.Position?.Book?.Runs, leaf) is not { } verse || !ReferenceEquals(LastLeaf(verse), leaf)) continue;
            if (Trees(verse).Any(t => t.Run.Runs is not List<BookText.Run>)) continue;
            if (HasParagraphAfter(verse)) return true; // one is there already

            var reverts = PushUndo(Array.Empty<RunState>());
            BookText.Run? shown = null;
            foreach (var (roots, node) in Trees(verse))
            {
                var list = (List<BookText.Run>)node.Runs;
                var paragraph = new BookText.Run { Class = BookText.Run.Classes.Paragraph, Text = "", Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
                list.Add(paragraph);
                reverts.Add(() => list.Remove(paragraph));
                if (shown is null) shown = paragraph; else shown.Source = paragraph;
            }
            RefreshEdited([leaf]);
            // on to the next verse that can be edited: behind its number, where its text starts
            int before = _caret;
            if (_flat is { } rebuilt && rebuilt.Edits.FirstOrDefault(r => r.Start > before) is { Run: { } next } following)
                _anchor = _caret = following.Start + ((next.Text ?? "").StartsWith(' ') ? 1 : 0);
            EnsureCaretVisible();
            return true;
        }
        return SplitParagraph();
    }

    /// <summary>
    /// Enter inside the text of a verse: the text of the run that holds the caret is split there, and a paragraph break goes in between (a space at the split is the break). The caret goes
    /// to the start of the second part. Only for plain text runs (not a word with Strong's numbers). True when that was what the key did.
    /// </summary>
    private bool SplitParagraph()
    {
        if (_flat is not { } window) return false;
        if (window.Edits.Cast<RunRange?>().FirstOrDefault(r => r!.Value.Start <= _caret && _caret < r.Value.End) is not { } edit) return false;
        var leaf = edit.Run;
        if (!leaf.IsEditable || leaf.Class != BookText.Run.Classes.Text || !string.IsNullOrEmpty(leaf.StrongNumber)) return false;
        string text = leaf.Text ?? "";
        int at = _caret - edit.Start;
        if (at <= 0 || at >= text.Length) return false;
        if (Trees(leaf).Any(t => Find(t.Roots, t.Run) is not { } p || p.List is not { } l || FindParent(t.Roots, l) is null)) return false;

        string head = text[..at], tail = text[at..];
        if (tail.StartsWith(' ')) tail = tail[1..]; // the break takes the place of the space
        var reverts = PushUndo(Array.Empty<RunState>());
        BookText.Run? shownTail = null, shownParagraph = null;
        foreach (var (roots, node) in Trees(leaf))
        {
            var (list, index) = Find(roots, node)!.Value;
            var oldText = node.Text;
            var second = new BookText.Run { Class = BookText.Run.Classes.Text, Text = tail, Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
            var paragraph = new BookText.Run { Class = BookText.Run.Classes.Paragraph, Text = "", Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
            node.Text = head;
            list.Insert(index + 1, paragraph);
            list.Insert(index + 2, second);
            reverts.Add(() => { list.Remove(second); list.Remove(paragraph); node.Text = oldText; });
            if (shownTail is null) { shownTail = second; shownParagraph = paragraph; }
            else { shownTail.Source = second; shownParagraph!.Source = paragraph; }
        }
        RefreshEdited([leaf, shownTail!]);
        if (_flat is { } rebuilt && rebuilt.Edits.FirstOrDefault(r => ReferenceEquals(r.Run, shownTail)) is { } start)
            _anchor = _caret = start.Start;
        EnsureCaretVisible();
        return true;
    }

    /// <summary>
    /// Backspace at the end of the text of a paragraph (the caret is at the end of a run that a paragraph break follows), or at the start of the text behind a break inside a verse, takes
    /// that paragraph break away. Undo puts it back. True when that was what the key did.
    /// </summary>
    private bool DeleteParagraph()
    {
        if (_flat is not { } window) return false;
        foreach (var edit in window.Edits.Where(r => r.Run.IsEditable && (r.End == _caret && r.End > r.Start || r.Start == _caret)))
        {
            var leaf = edit.Run;
            bool atEnd = edit.End == _caret && edit.End > edit.Start;
            bool Is(List<BookText.Run> l, int i) => i >= 0 && i < l.Count && l[i].Class == BookText.Run.Classes.Paragraph;
            var trees = Trees(leaf).Select(t => (t.Run, Place: Find(t.Roots, t.Run))).ToList();
            if (trees.Any(t => t.Place is null)) continue;
            if (atEnd && trees.All(t => Is(t.Place!.Value.List, t.Place.Value.Index + 1)) || !atEnd && trees.All(t => Is(t.Place!.Value.List, t.Place.Value.Index - 1)))
            {
                var reverts = PushUndo(Array.Empty<RunState>());
                bool space = false;
                foreach (var (node, place) in trees)
                {
                    var (list, index) = place!.Value;
                    int at = atEnd ? index + 1 : index - 1;
                    var (paragraph, oldText) = (list[at], node.Text);
                    list.RemoveAt(at);
                    var (l, i) = (list, at);
                    reverts.Add(() => { l.Insert(Math.Min(i, l.Count), paragraph); node.Text = oldText; });
                    // behind a break that was inside a verse: the words are not joined by it any more, a space does that
                    if (!atEnd && index >= 2 && list[index - 2].Class == BookText.Run.Classes.Text && !(list[index - 2].Text ?? "").EndsWith(' ') && !(node.Text ?? "").StartsWith(' '))
                    {
                        node.Text = " " + node.Text;
                        space = true;
                    }
                }
                RefreshEdited([leaf]);
                if (!atEnd && _flat is { } rebuilt && rebuilt.Edits.FirstOrDefault(r => ReferenceEquals(r.Run, leaf)) is { } now)
                    _anchor = _caret = now.Start + (space ? 1 : 0);
                else if (atEnd) _anchor = _caret = Math.Min(_caret, _flat?.Text.Length ?? 0);
                EnsureCaretVisible();
                return true;
            }
            if (atEnd && ReferenceEquals(LastLeaf(VerseOf(leaf.Position?.Book?.Runs, leaf) ?? leaf), leaf) && VerseOf(leaf.Position?.Book?.Runs, leaf) is { } verse)
            {
                var reverts = PushUndo(Array.Empty<RunState>());
                if (RemoveParagraphAfter(verse, reverts))
                {
                    RefreshEdited([leaf]);
                    _anchor = _caret = Math.Min(_caret, _flat?.Text.Length ?? 0);
                    return true;
                }
                _undo.RemoveAt(_undo.Count - 1);
            }
        }
        return false;
    }

    // ---- Enter: the end of a title, a typed title or chapter number ----------------------------------------

    /// <summary>The title run that holds <paramref name="run"/> (the text of a title), null when it is not in one.</summary>
    private static BookText.Run? TitleOf(BookText.Run run)
    {
        var roots = run.Position?.Book?.Runs;
        var current = run;
        while (Find(roots, current) is { } place && FindParent(roots, place.List) is { } parent)
        {
            if (parent.Class == BookText.Run.Classes.Title) return parent;
            current = parent;
        }
        return null;
    }

    /// <summary>The caret goes to the start of the first text behind the text of <paramref name="after"/> that is not in the same title (the text of the verse that follows it).</summary>
    private void CaretToNextText(BookText.Run after)
    {
        if (_flat is not { } window) return;
        var title = TitleOf(after);
        bool seen = false;
        foreach (var r in window.Edits)
        {
            if (!seen) { seen = ReferenceEquals(r.Run, after); continue; }
            if (title is not null && ReferenceEquals(TitleOf(r.Run), title)) continue;
            _anchor = _caret = r.Start + ((r.Run.Text ?? "").StartsWith(' ') ? 1 : 0);
            EnsureCaretVisible();
            return;
        }
    }

    /// <summary>Enter in the text of a title ends the title: no paragraph, the caret goes on to the text that follows. True when the caret was in a title.</summary>
    private bool EnterInTitle()
    {
        if (_flat is not { } window) return false;
        foreach (var r in window.Edits)
            if (r.Start <= _caret && _caret <= r.End && TitleOf(r.Run) is not null)
            {
                CaretToNextText(r.Run);
                return true;
            }
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex TypedChapterEnd = new(@"(?:^|\s)#[ \t]*(?<n>[0-9]+)[ \t]*$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex TypedTitleEnd = new(@"(?:^|\s)(?<h>#{1,3})[ \t]+(?<t>[^#]*[^#\s])[ \t]*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Enter behind <c>## Title</c> (or <c># Title</c>) typed in the text of a verse makes the title (it comes before the verse: a title is not in a verse, the format ends the verse at it)
    /// instead of a paragraph (typed at the very end of the verse, right before the mark of the next one, it comes before that verse); behind <c># 5</c> it makes chapter 5 of it (the verses after the verse are in it). The typed characters are taken away, the text of the verse around them
    /// is joined (the caret stays where they were). True when that was what the key did.
    /// </summary>
    private bool TypedHeading()
    {
        if (_flat is not { } window) return false;
        foreach (var edit in window.Edits.Where(r => r.Start < _caret && _caret <= r.End))
        {
            var leaf = edit.Run;
            if (!leaf.IsEditable || leaf.Class != BookText.Run.Classes.Text || !string.IsNullOrEmpty(leaf.StrongNumber)) continue;
            if (VerseOf(leaf.Position?.Book?.Runs, leaf) is not { } verse) continue;
            if (Trees(verse).Any(t => t.Run.Runs is not List<BookText.Run>)) continue;
            var text = leaf.Text ?? "";
            int at = Math.Clamp(_caret - edit.Start, 0, text.Length);
            string before = text[..at], after = text[at..];
            var chapter = TypedChapterEnd.Match(before);
            var title = chapter.Success ? System.Text.RegularExpressions.Match.Empty : TypedTitleEnd.Match(before);
            if (!chapter.Success && !title.Success) continue;
            string front = before[..(chapter.Success ? chapter.Index : title.Index)];
            // The text around what was typed is joined: with a space between the words, none in front of a punctuation mark.
            string rest = after.TrimStart();
            string head = rest.Length == 0 ? front : front.TrimEnd() + (char.IsPunctuation(rest[0]) ? "" : " ") + rest;
            if (head.Trim().Length == 0) continue; // the verse would have no text
            bool atEnd = rest.Length == 0 && ReferenceEquals(LastLeaf(verse), leaf);
            int inLeaf = rest.Length == 0 ? front.Length : front.TrimEnd().Length; // where the caret is in the text of the leaf once the heading is gone
            if (chapter.Success ? InsertChapter(leaf, head, int.Parse(chapter.Groups["n"].Value), atEnd ? null : edit.Start + inLeaf) : InsertTitle(leaf, head, title.Groups["h"].Length, title.Groups["t"].Value, inLeaf, atEnd)) return true;
        }
        return false;
    }

    private bool InsertTitle(BookText.Run leaf, string head, int level, string titleText, int caretInLeaf, bool beforeNextVerse)
    {
        var plans = Trees(leaf).Select(t => (t.Roots, Node: t.Run, Verse: VerseOf(t.Roots, t.Run))).ToList();
        if (plans.Any(p => p.Verse is null || Find(p.Roots, p.Verse) is null)) return false;
        var reverts = PushUndo([new RunState(leaf, leaf.Text, null, false)]);
        BookText.Run? shownTitle = null, shownLeaf = null;
        foreach (var (roots, node, verse) in plans)
        {
            var (list, index) = Find(roots, verse!)!.Value;
            int at = index; // in front of the verse
            if (beforeNextVerse)
            {
                at = index + 1; // typed right before the mark of the next verse: in front of that one
                if (at < list.Count && list[at].Class == BookText.Run.Classes.Paragraph) at++; // behind the paragraph break that ends the verse
            }
            var position = new BookText.VersePosition { Book = verse!.Position.Book, Chapter = verse.Position.Chapter, Verse = 0 };
            var textRun = new BookText.Run { Class = BookText.Run.Classes.Text, Text = titleText, Position = position, Runs = Enumerable.Empty<BookText.Run>() };
            var title = new BookText.Run
            {
                Class = BookText.Run.Classes.Title, Text = titleText, TitleLevel = level, Position = position, Runs = new List<BookText.Run> { textRun },
                First = at > 0 && list[at - 1].Class == BookText.Run.Classes.Title,
            };
            string old = node.Text ?? "";
            node.Text = head;
            list.Insert(at, title);
            reverts.Add(() => { list.Remove(title); node.Text = old; });
            if (shownTitle is null) { shownTitle = title; shownLeaf = textRun; }
            else LinkSources([shownTitle], [title]);
        }
        RefreshEdited([leaf]);
        // the text of the verse has moved on by the title: the caret is where it was in it
        if (_flat is { } rebuilt && rebuilt.Edits.Cast<RunRange?>().FirstOrDefault(r => ReferenceEquals(r!.Value.Run, leaf)) is { } now)
        {
            _anchor = _caret = Math.Min(now.Start + caretInLeaf, rebuilt.Text.Length);
            EnsureCaretVisible();
        }
        return true;
    }

    private bool InsertChapter(BookText.Run leaf, string head, int number, int? caretAt)
    {
        List<Action>? reverts = null;
        List<Action> StartUndo() => reverts = PushUndo([new RunState(leaf, leaf.Text, null, false)]);
        if (leaf.Source is null)
        {
            if (!SplitChapter(leaf, head, number, StartUndo, out var book, out int slot, out _)) return false;
            RefreshAfterChapterChange(book, slot, 1);
            if (caretAt is { } where) { _anchor = _caret = Math.Min(where, _flat?.Text.Length ?? 0); EnsureCaretVisible(); }
            else CaretToNextText(leaf);
            return true;
        }

        // The text of several Bibles: the chapter is made in the Bible that was edited (the run the shown one is a copy of); the combined text is made again from the Bibles, and shows it.
        if (leaf.Position?.Book is not { } combined || _flat is not { } window || window.Edits.Cast<RunRange?>().FirstOrDefault(r => ReferenceEquals(r!.Value.Run, leaf)) is not { } shown) return false;
        int relative = caretAt is { } c ? c - shown.Start : 0;
        int bookIndex = -1;
        for (int i = 0; i < window.Books.Count; i++) if (SameBook(window.Books[i], combined)) { bookIndex = i; break; }
        var before = ChaptersOf(combined);
        int? firstNumber = bookIndex == window.FirstBook && window.First < before.Count ? before[window.First].Chapter : null;
        int? lastNumber = bookIndex == window.LastBook && window.Last < before.Count ? before[window.Last].Chapter : null;

        var original = leaf.Source;
        if (!SplitChapter(original, head, number, StartUndo, out var sourceBook, out _, out int splitNumber)) return false;
        reverts!.Add(() => { combined.ResetRuns(); ClearPieces(combined); });
        _dirtyBooks.Add(sourceBook);
        combined.ResetRuns();
        ClearPieces(combined);

        var after = ChaptersOf(combined);
        int IndexOf(int chapterNumber, int fallback) { int k = after.FindIndex(ch => ch.Chapter == chapterNumber); return k >= 0 ? k : Math.Min(fallback, Math.Max(0, after.Count - 1)); }
        int first = firstNumber is { } fn ? IndexOf(fn, window.First) : window.First;
        int last = lastNumber is { } ln ? IndexOf(ln, window.Last) : window.Last;
        if (lastNumber == splitNumber) last = Math.Max(last, IndexOf(number, last)); // the chapter that was split ended the text: the new one is in it
        var rebuilt = BuildWindow(MakeFlatContext(), window.Books, window.FirstBook, bookIndex == window.FirstBook ? first : window.First, window.LastBook, bookIndex == window.LastBook ? last : window.Last);
        _flat = rebuilt;
        AttachFloats(rebuilt);
        _inlinesVersion++;
        MarkDirty();
        _layer.InvalidateVisual();

        if (rebuilt.Edits.Cast<RunRange?>().FirstOrDefault(r => ReferenceEquals(r!.Value.Run.Source, original)) is { } again)
        {
            if (caretAt is not null) { _anchor = _caret = Math.Min(again.Start + relative, rebuilt.Text.Length); EnsureCaretVisible(); }
            else CaretToNextText(again.Run);
        }
        return true;
    }

    /// <summary>
    /// Makes chapter <paramref name="number"/> from what follows the verse that <paramref name="leaf"/> is in (in the runs of its own book); the text of the leaf becomes <paramref name="head"/>.
    /// <paramref name="startUndo"/> is called once nothing can fail any more, and gives the list that gets what undoes it. Returns false, changing nothing, when there is no chapter around the verse.
    /// </summary>
    private bool SplitChapter(BookText.Run leaf, string head, int number, Func<List<Action>> startUndo, out BookText.Book book, out int slot, out int splitNumber)
    {
        (book, slot, splitNumber) = (null!, -1, 0);
        if (leaf.Position?.Book is not { } owner || owner.Runs is not List<BookText.Run> bookList) return false;
        if (VerseOf(bookList, leaf) is not { } verse || Find(bookList, verse) is not { } place) return false;
        var (list, index) = place;
        if (FindParent(bookList, list) is not { Class: BookText.Run.Classes.Chapter } current) return false;
        int chapterAt = bookList.IndexOf(current), at = owner.Chapters.IndexOf(current);
        if (chapterAt < 0 || at < 0) return false;
        (book, slot, splitNumber) = (owner, at, current.Chapter);

        int from = index + 1;
        if (from < list.Count && list[from].Class == BookText.Run.Classes.Paragraph) from++; // the paragraph break that ends the verse stays with it
        var moved = list.GetRange(from, list.Count - from);
        var oldPositions = new List<(BookText.Run Run, BookText.VersePosition? Position)>();
        void SetChapter(BookText.Run run)
        {
            oldPositions.Add((run, run.Position));
            if (run.Position is { } p) run.Position = new BookText.VersePosition { Book = p.Book, Chapter = number, Title = p.Title, TitleIndex = p.TitleIndex, Verse = p.Verse };
            if (run.Runs is not null) foreach (var child in run.Runs) SetChapter(child);
        }
        foreach (var run in moved) SetChapter(run);

        var reverts = startUndo();
        var made = new BookText.Run
        {
            Class = BookText.Run.Classes.Chapter, Chapter = number, Text = "",
            Position = new BookText.VersePosition { Book = owner, Chapter = number, Verse = 0 }, Runs = moved,
        };
        string old = leaf.Text ?? "";
        leaf.Text = head;
        list.RemoveRange(from, moved.Count);
        bookList.Insert(chapterAt + 1, made);
        owner.Runs = bookList; // forgets the list of the chapters
        reverts.Add(() =>
        {
            foreach (var (run, position) in oldPositions) run.Position = position!;
            bookList.Remove(made);
            list.InsertRange(Math.Min(from, list.Count), moved);
            leaf.Text = old;
            owner.Runs = bookList;
            ClearPieces(owner);
        });
        return true;
    }

    /// <summary>
    /// Backspace in front of the first text of a chapter (right behind its number) takes the chapter away: what is in it goes to the end of the chapter before. Undo puts the chapter back.
    /// True when that was what the key did (not for the first chapter of a book, nor behind a verse number that is not the first of its chapter).
    /// </summary>
    private bool DeleteChapter()
    {
        if (_flat is not { } window) return false;
        RunRange? found = null;
        foreach (var r in window.Edits)
        {
            var text = r.Run.Text ?? "";
            if (_caret == r.Start || (_caret == r.Start + 1 && text.StartsWith(' '))) { found = r; break; }
        }
        if (found is null)
            foreach (var r in window.Edits)
            {
                if (r.Start <= _caret || r.Start - _caret > 12) continue;
                if (window.Text[_caret..r.Start].All(c => char.IsDigit(c) || c == ' ' || c == (char)160)) { found = r; break; } // on the number of the verse
            }
        if (found is not { } edit || !edit.Run.IsEditable) return false;
        var leaf = edit.Run;
        int relative = Math.Max(0, _caret - edit.Start);

        List<Action>? reverts = null;
        List<Action> StartUndo() => reverts = PushUndo([new RunState(leaf, leaf.Text, null, false)]);
        if (leaf.Source is null)
        {
            if (!MergeChapter(leaf, StartUndo, out var book, out int slot, out _, out _)) return false;
            RefreshAfterChapterChange(book, slot, -1);
            if (_flat is { } rebuilt && rebuilt.Edits.Cast<RunRange?>().FirstOrDefault(r => ReferenceEquals(r!.Value.Run, leaf)) is { } now)
                _anchor = _caret = Math.Min(now.Start + relative, rebuilt.Text.Length);
            EnsureCaretVisible();
            return true;
        }

        // The text of several Bibles: the chapter goes in the Bible that was edited, and the combined text is made again from the Bibles.
        if (leaf.Position?.Book is not { } combined) return false;
        int bookIndex = -1;
        for (int i = 0; i < window.Books.Count; i++) if (SameBook(window.Books[i], combined)) { bookIndex = i; break; }
        var before = ChaptersOf(combined);
        int? firstNumber = bookIndex == window.FirstBook && window.First < before.Count ? before[window.First].Chapter : null;
        int? lastNumber = bookIndex == window.LastBook && window.Last < before.Count ? before[window.Last].Chapter : null;
        var original = leaf.Source;
        if (!MergeChapter(original, StartUndo, out var sourceBook, out _, out int removed, out int into)) return false;
        reverts!.Add(() => { combined.ResetRuns(); ClearPieces(combined); });
        _dirtyBooks.Add(sourceBook);
        combined.ResetRuns();
        ClearPieces(combined);
        var after = ChaptersOf(combined);
        int IndexOf(int number, int fallback) { int k = after.FindIndex(ch => ch.Chapter == number); return k >= 0 ? k : Math.Min(fallback, Math.Max(0, after.Count - 1)); }
        int first = firstNumber is { } fn ? IndexOf(fn == removed ? into : fn, window.First) : window.First;
        int last = lastNumber is { } ln ? IndexOf(ln == removed ? into : ln, window.Last) : window.Last;
        var made = BuildWindow(MakeFlatContext(), window.Books, window.FirstBook, bookIndex == window.FirstBook ? first : window.First, window.LastBook, bookIndex == window.LastBook ? last : window.Last);
        _flat = made;
        AttachFloats(made);
        _inlinesVersion++;
        MarkDirty();
        _layer.InvalidateVisual();
        if (made.Edits.Cast<RunRange?>().FirstOrDefault(r => ReferenceEquals(r!.Value.Run.Source, original)) is { } again)
            _anchor = _caret = Math.Min(again.Start + relative, made.Text.Length);
        EnsureCaretVisible();
        return true;
    }

    /// <summary>
    /// Takes away the chapter that <paramref name="leaf"/> starts (it is the first text of the first verse of the chapter, in the runs of its own book): the runs of the chapter go to the end of the
    /// chapter before. <paramref name="startUndo"/> is called once nothing can fail any more, and gives the list that gets what undoes it. False, changing nothing, when it is not that.
    /// </summary>
    private bool MergeChapter(BookText.Run leaf, Func<List<Action>> startUndo, out BookText.Book book, out int slot, out int removedNumber, out int intoNumber)
    {
        (book, slot, removedNumber, intoNumber) = (null!, -1, 0, 0);
        if (leaf.Position?.Book is not { } owner || owner.Runs is not List<BookText.Run> bookList) return false;
        if (VerseOf(bookList, leaf) is not { } verse || !ReferenceEquals(FirstLeaf(verse), leaf) || Find(bookList, verse) is not { } place) return false;
        var (list, index) = place;
        if (list.Take(index).Any(r => r.Class == BookText.Run.Classes.Verse)) return false; // not the first verse of the chapter
        if (FindParent(bookList, list) is not { Class: BookText.Run.Classes.Chapter } chapter) return false;
        int chapterAt = bookList.IndexOf(chapter);
        int previousAt = chapterAt - 1;
        while (previousAt >= 0 && bookList[previousAt].Class != BookText.Run.Classes.Chapter) previousAt--;
        if (previousAt < 0 || bookList[previousAt].Runs is not List<BookText.Run> previousList) return false; // the first chapter of the book stays
        var previous = bookList[previousAt];
        (book, slot, removedNumber, intoNumber) = (owner, owner.Chapters.IndexOf(chapter), chapter.Chapter, previous.Chapter);

        var moved = list.ToList();
        var oldPositions = new List<(BookText.Run Run, BookText.VersePosition? Position)>();
        void SetChapter(BookText.Run run)
        {
            oldPositions.Add((run, run.Position));
            if (run.Position is { } p) run.Position = new BookText.VersePosition { Book = p.Book, Chapter = previous.Chapter, Title = p.Title, TitleIndex = p.TitleIndex, Verse = p.Verse };
            if (run.Runs is not null) foreach (var child in run.Runs) SetChapter(child);
        }
        foreach (var run in moved) SetChapter(run);

        var reverts = startUndo();
        int at = previousList.Count;
        previousList.AddRange(moved);
        bookList.RemoveAt(chapterAt);
        owner.Runs = bookList; // forgets the list of the chapters
        reverts.Add(() =>
        {
            foreach (var (run, position) in oldPositions) run.Position = position!;
            previousList.RemoveRange(at, Math.Min(moved.Count, previousList.Count - at));
            bookList.Insert(Math.Min(chapterAt, bookList.Count), chapter);
            owner.Runs = bookList;
            ClearPieces(owner);
        });
        return true;
    }

    private void ClearPieces(BookText.Book book)
    {
        lock (_pieceCache)
            foreach (var key in _pieceCache.Keys.Where(k => ReferenceEquals(k.Item1, book)).ToList()) _pieceCache.Remove(key);
    }

    /// <summary>The chapters of a book changed (one came in after the chapter <paramref name="slot"/>): the window is built again, with that chapter in it when it ended there.</summary>
    private void RefreshAfterChapterChange(BookText.Book book, int slot, int delta)
    {
        _dirtyBooks.Add(book);
        if (_flat is not { } window) return;
        ClearPieces(book);
        int bookIndex = -1;
        for (int i = 0; i < window.Books.Count; i++) if (SameBook(window.Books[i], book)) { bookIndex = i; break; }
        int last = bookIndex == window.LastBook && window.Last >= slot ? window.Last + delta : window.Last;
        int first = bookIndex == window.FirstBook && window.First > slot ? window.First + delta : window.First;
        var rebuilt = BuildWindow(MakeFlatContext(), window.Books, window.FirstBook, Math.Max(0, first), window.LastBook, Math.Max(0, last));
        _flat = rebuilt;
        AttachFloats(rebuilt);
        _inlinesVersion++;
        MarkDirty();
        _layer.InvalidateVisual();
    }

    /// <summary>Whether the verse (or the verse that it is a copy of) ends with a paragraph break.</summary>
    private static bool HasParagraphAfter(BookText.Run verse) =>
        Trees(verse).Any(t => t.Run.Runs?.LastOrDefault() is { Class: BookText.Run.Classes.Paragraph });

    /// <summary>
    /// Takes the paragraph break away that ends <paramref name="verse"/>: the one in its runs and, in a text of several Bibles read together (which keeps the break once, behind all the
    /// verses of a group), the one behind the verse that is shown. Undo puts it back. True when there was one.
    /// </summary>
    private static bool RemoveParagraphAfter(BookText.Run verse, List<Action> reverts)
    {
        bool removed = false;
        foreach (var (roots, node) in Trees(verse))
        {
            if (node.Runs is List<BookText.Run> list && list.Count > 0 && list[^1] is { Class: BookText.Run.Classes.Paragraph } last)
            {
                list.RemoveAt(list.Count - 1);
                reverts.Add(() => list.Add(last));
                removed = true;
            }
            else if (ReferenceEquals(node, verse) && Find(roots, node) is { } place)
            {
                // behind the verse in the chapter: the next paragraph break before another verse of the same text
                for (int i = place.Index + 1; i < place.List.Count; i++)
                {
                    var r = place.List[i];
                    if (r.Class == BookText.Run.Classes.Verse && SameText(r, verse)) break;
                    if (r.Class != BookText.Run.Classes.Paragraph) continue;
                    var (l, at, paragraph) = (place.List, i, r);
                    l.RemoveAt(i);
                    reverts.Add(() => l.Insert(Math.Min(at, l.Count), paragraph));
                    removed = true;
                    break;
                }
            }
        }
        return removed;
    }

    // The ends of the spans that are written in brackets: [the words]{.wj} (words of Jesus) and [the words]{.smallcaps}.
    private static readonly (string Close, BookText.Run.Classes Class)[] BracketCloses =
        [("]{.wj}", BookText.Run.Classes.WordsOfJesus), ("]{.smallcaps}", BookText.Run.Classes.SmallCaps)];

    /// <summary>The place of a <c>[</c> that opens a span, the last one in <paramref name="text"/> (not the one of a footnote: <c>^[</c>); -1 when there is none.</summary>
    private static int LastBracketOpen(string text)
    {
        for (int i = text.Length - 1; i >= 0; i--)
            if (text[i] == '[' && (i == 0 || text[i - 1] != '^')) return i;
        return -1;
    }

    private static bool IsStructure(BookText.Run r) =>
        r.Class is BookText.Run.Classes.Verse or BookText.Run.Classes.Title or BookText.Run.Classes.Chapter or BookText.Run.Classes.Paragraph or BookText.Run.Classes.LineBreak;

    /// <summary>
    /// The closing <c>]{.wj}</c> or <c>]{.smallcaps}</c> typed behind words that were opened with a <c>[</c> in a text before (the words in between, such as words with Strong's
    /// numbers, are runs of their own): they become the words of Jesus, or the small caps. Returns how many characters in front of the caret that took away, null when nothing was opened.
    /// </summary>
    private static int? EmbraceBracketAcrossRuns(BookText.Run run, int caret, List<Action> reverts)
    {
        var text = run.Text ?? "";
        var typed = text[..Math.Min(caret, text.Length)];
        var close = BracketCloses.FirstOrDefault(c => typed.EndsWith(c.Close, StringComparison.Ordinal));
        if (close.Close is null || LastBracketOpen(typed[..^close.Close.Length]) >= 0) return null; // an opening [ in this text: not this way
        (BookText.Run Node, int Index, int Opener, int Offset)? Plan(BookText.Run node)
        {
            if (Find(node.Position?.Book?.Runs, node) is not { } place) return null;
            var (list, index) = place;
            for (int j = index - 1; j >= 0; j--)
            {
                var r = list[j];
                if (IsStructure(r)) return null;
                if (r.Class != BookText.Run.Classes.Text || r.Runs?.Any() == true) continue; // inside the span: a word with numbers, another span, a footnote
                int at = LastBracketOpen(r.Text ?? "");
                if (at >= 0) return (node, index, j, at);
            }
            return null;
        }
        var plans = Trees(run).Select(t => Plan(t.Run)).ToList();
        if (plans.Count == 0 || plans.Any(p => p is null)) return null;

        List<BookText.Run>? shown = null;
        foreach (var plan in plans)
        {
            var (node, index, opener, offset) = plan!.Value;
            if (!ReferenceEquals(node, run)) node.Text = text; // the typed text is in the copy only so far
            var list = Find(node.Position?.Book?.Runs, node)!.Value.List;
            var snapshot = list.ToList();
            var first = list[opener];
            string firstText = first.Text ?? "", nodeText = node.Text ?? "";
            string pre = firstText[..offset], post = firstText[(offset + 1)..];
            string inner = nodeText[..(typed.Length - close.Close.Length)], tail = nodeText[typed.Length..];
            BookText.Run NewText(string t) => new() { Class = BookText.Run.Classes.Text, Text = t, Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
            var children = new List<BookText.Run>();
            if (post.Length > 0) children.Add(NewText(post));
            children.AddRange(list.Skip(opener + 1).Take(index - opener - 1));
            if (inner.Length > 0) children.Add(NewText(inner));
            if (PlainLength(children) == 0) return null;
            var span = new BookText.Run { Class = close.Class, Text = "", Position = node.Position, Runs = children };
            var replacement = new List<BookText.Run>();
            if (pre.Length > 0) { first.Text = pre; replacement.Add(first); }
            replacement.Add(span);
            if (tail.Length > 0) { node.Text = tail; replacement.Add(node); }
            list.RemoveRange(opener, index - opener + 1);
            list.InsertRange(opener, replacement);
            var (l, snap, f, ft, n, nt) = (list, snapshot, first, firstText, node, nodeText);
            reverts.Add(() => { l.Clear(); l.AddRange(snap); f.Text = ft; n.Text = nt; });
            if (shown is null) shown = replacement;
            else LinkSources(shown, replacement);
        }
        return 1 + close.Close.Length; // the [ in front of the caret, and the end that was typed
    }

    /// <summary>
    /// A <c>[</c> typed last, in front of words that already have their <c>]{.wj}</c> (or <c>]{.smallcaps}</c>) behind them in the same text. Returns how many characters in front
    /// of the caret that took away (the <c>[</c>), null when no such end follows.
    /// </summary>
    private static int? BracketFromCaret(BookText.Run run, int caret, List<Action> reverts)
    {
        var text = run.Text ?? "";
        caret = Math.Min(caret, text.Length);
        if (caret < 1 || text[caret - 1] != '[' || (caret >= 2 && text[caret - 2] == '^')) return null;
        int start = caret - 1;
        var ends = BracketCloses.Select(c => (c.Close, c.Class, At: text.IndexOf(c.Close, caret, StringComparison.Ordinal))).Where(c => c.At >= 0).OrderBy(c => c.At);
        foreach (var (close, _, at) in ends)
        {
            int end = at + close.Length;
            var parsed = BookText.ParseText(text[start..end], run.Position).ToList();
            if (parsed.Count != 1 || !IsConstruct(parsed[0])) continue;
            ReplaceRun(run, node =>
            {
                var t = node.Text ?? "";
                var made = new List<BookText.Run>();
                if (start > 0) made.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = t[..start], Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() });
                made.AddRange(ReferenceEquals(node, run) ? parsed : BookText.ParseText(t[start..end], node.Position));
                if (end < t.Length) made.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = t[end..], Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() });
                return made;
            }, reverts);
            return 1;
        }
        return null;
    }

    /// <summary>The same across runs: the <c>[</c> is typed last and the <c>]{.wj}</c> (or <c>]{.smallcaps}</c>) is in a text after it. Returns 1 (the <c>[</c> in front of the caret), null when none follows.</summary>
    private static int? EmbraceBracketForward(BookText.Run run, int caret, List<Action> reverts)
    {
        var text = run.Text ?? "";
        caret = Math.Min(caret, text.Length);
        if (caret < 1 || text[caret - 1] != '[' || (caret >= 2 && text[caret - 2] == '^') || BracketCloses.Any(c => text.IndexOf(c.Close, caret, StringComparison.Ordinal) >= 0)) return null;
        (BookText.Run Node, int Index, int Closer, int Offset, string Close, BookText.Run.Classes Class)? Plan(BookText.Run node)
        {
            if (Find(node.Position?.Book?.Runs, node) is not { } place) return null;
            var (list, index) = place;
            for (int j = index + 1; j < list.Count; j++)
            {
                var r = list[j];
                if (IsStructure(r)) return null;
                if (r.Class != BookText.Run.Classes.Text || r.Runs?.Any() == true) continue;
                var ends = BracketCloses.Select(c => (c.Close, c.Class, At: (r.Text ?? "").IndexOf(c.Close, StringComparison.Ordinal))).Where(c => c.At >= 0).OrderBy(c => c.At).ToList();
                if (ends.Count > 0) return (node, index, j, ends[0].At, ends[0].Close, ends[0].Class);
            }
            return null;
        }
        var plans = Trees(run).Select(t => Plan(t.Run)).ToList();
        if (plans.Count == 0 || plans.Any(p => p is null)) return null;

        List<BookText.Run>? shown = null;
        foreach (var plan in plans)
        {
            var (node, index, closer, offset, close, cls) = plan!.Value;
            if (!ReferenceEquals(node, run)) node.Text = text; // the typed text is in the copy only so far
            var list = Find(node.Position?.Book?.Runs, node)!.Value.List;
            var snapshot = list.ToList();
            var last = list[closer];
            string nodeText = node.Text ?? "", lastText = last.Text ?? "";
            string pre = nodeText[..(caret - 1)], inner = nodeText[caret..], before = lastText[..offset], tail = lastText[(offset + close.Length)..];
            BookText.Run NewText(string t) => new() { Class = BookText.Run.Classes.Text, Text = t, Position = node.Position, Runs = Enumerable.Empty<BookText.Run>() };
            var children = new List<BookText.Run>();
            if (inner.Length > 0) children.Add(NewText(inner));
            children.AddRange(list.Skip(index + 1).Take(closer - index - 1));
            if (before.Length > 0) children.Add(NewText(before));
            if (PlainLength(children) == 0) return null;
            var span = new BookText.Run { Class = cls, Text = "", Position = node.Position, Runs = children };
            var replacement = new List<BookText.Run>();
            if (pre.Length > 0) { node.Text = pre; replacement.Add(node); }
            replacement.Add(span);
            if (tail.Length > 0) { last.Text = tail; replacement.Add(last); }
            list.RemoveRange(index, closer - index + 1);
            list.InsertRange(index, replacement);
            var (l, snap, n, nt, f, ft) = (list, snapshot, node, nodeText, last, lastText);
            reverts.Add(() => { l.Clear(); l.AddRange(snap); n.Text = nt; f.Text = ft; });
            if (shown is null) shown = replacement;
            else LinkSources(shown, replacement);
        }
        return 1;
    }

    private static IEnumerable<BookText.Run> AllRuns(BookText.Run run)
    {
        yield return run;
        if (run.Runs != null) foreach (var child in run.Runs) foreach (var r in AllRuns(child)) yield return r;
    }

    /// <summary>
    /// Replaces <c>[start, end)</c> of the text by <paramref name="insert"/>, with the caret behind it. Only the editable runs change: the part of the range that is in
    /// an editable run is deleted, the new text goes into the run that holds <c>start</c> (nothing happens where there is none).
    /// </summary>
    private void Replace(int start, int end, string insert)
    {
        if (_flat is not { } window) return;
        insert = insert.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' '); // a verse is one line of the text: a line break is a space
        start = Math.Clamp(start, 0, window.Text.Length);
        end = Math.Clamp(end, start, window.Text.Length);
        if (_strongTail is { StrongNumber: { Length: > 0 } tailNumber } tailWord && start == end && start == _strongTailCaret && insert.Length > 0 && insert.All(char.IsAsciiDigit))
        {
            PushUndo([new RunState(tailWord, null, tailNumber, true)]);
            tailWord.StrongNumber = tailNumber + insert; // _G9 and then 9: G99
            _anchor = _caret = start;
            RefreshEdited([tailWord]);
            return;
        }
        _strongTail = null;

        // The run that takes the new text: the one that holds the start (at the end of a run, that run).
        RunRange? target = null;
        foreach (var r in window.Edits)
            if (r.Start <= start && start <= r.End && (end == start || r.End > start)) { target = r; break; }
        var affected = end > start ? window.Edits.Where(r => r.End > start && r.Start < end).ToList() : new List<RunRange>();
        if (affected.Count == 0 && (target is null || insert.Length == 0)) return;

        var touched = affected.Select(r => r.Run).Concat(target is { } t0 ? [t0.Run] : []).Distinct().ToList();
        var reverts = PushUndo(touched.Select(run => new RunState(run, run.Text, null, false)));

        int insertAt = target is { } t1 ? start - t1.Start : 0;
        foreach (var r in affected)
        {
            var text = r.Run.Text ?? "";
            int cutEnd = Math.Min(Math.Min(end, r.End) - r.Start, text.Length), cutStart = Math.Min(Math.Max(start, r.Start) - r.Start, cutEnd);
            r.Run.Text = text.Remove(cutStart, cutEnd - cutStart);
            if (target is { } t2 && ReferenceEquals(t2.Run, r.Run))
                insertAt = insertAt > cutEnd ? insertAt - (cutEnd - cutStart) : Math.Min(insertAt, cutStart);
        }
        if (target is { } tw && affected.Count == 0 && insert.Length > 0 && !char.IsLetterOrDigit(insert[0]) && insertAt >= (tw.Run.Text ?? "").Length
            && StrongOwner(tw.Run) is { } word)
        {
            var added = InsertAfter(word, insert, reverts); // not in the word: the numbers are the word's
            int takenAfter = 0;
            (BookText.Run Run, int Offset)? caretAfter = null;
            if (added is not null && (MarkdownTrigger.IsMatch(insert) || VerseMarkerAt(insert, insert.Length) is not null)) (takenAfter, caretAfter) = ParseTypedMarkdown(added, insert.Length, reverts);
            _anchor = _caret = Math.Max(0, start + insert.Length - takenAfter);
            RefreshEdited(touched);
            if (caretAfter is { } placeAfter) RestoreCaret(placeAfter);
            return;
        }
        if (target is { } t3 && insert.Length > 0)
        {
            var text = t3.Run.Text ?? "";
            t3.Run.Text = text.Insert(Math.Clamp(insertAt, 0, text.Length), insert);
        }
        int taken = 0;
        (BookText.Run Run, int Offset)? caretAt = null;
        if (target is { } t4 && insert.Length > 0)
        {
            int inRun = Math.Clamp(insertAt + insert.Length, 0, (t4.Run.Text ?? "").Length);
            if (insert == " " && !InStrongWord(t4.Run) && TypedTitle(t4.Run, inRun, reverts) is { } titleText)
            {
                RefreshEdited(touched);
                SelectRun(titleText); // the placeholder is selected: the title is typed over it
                return;
            }
            if (t4.Run.Text?.StartsWith('_') == true && !InStrongWord(t4.Run) && TypedStrongNumber(t4.Run, inRun, reverts) is { } typedNumber)
            {
                taken = typedNumber.Taken;
                _strongTail = typedNumber.Word; // digits typed right behind the word go on with its number
                _strongTailCaret = Math.Max(0, start + insert.Length - taken);
            }
            else if ((MarkdownTrigger.IsMatch(insert) || VerseMarkerAt(t4.Run.Text, inRun) is not null || StrongTokenAt(t4.Run.Text, inRun) is not null) && !InStrongWord(t4.Run))
                (taken, caretAt) = ParseTypedMarkdown(t4.Run, inRun, reverts);
        }
        if (end > start && window.Notes.Where(n => n.Source is { IsEditable: true } && n.Start >= start && n.End <= end).Select(n => n.Source!).ToList() is { Count: > 0 } notes)
            foreach (var note in notes) { RemoveEmpty(note, reverts); touched.Add(note); } // the footnotes inside the deletion go
        if (affected.Count > 1) MergeAffectedVerses(affected.Select(a => a.Run).ToList(), reverts); // the numbers of the verses inside the deletion go
        foreach (var run in touched.Where(r => string.IsNullOrEmpty(r.Text) && r.Runs?.Any() != true && IsSpan(r.Class) && Find(r.Position?.Book?.Runs, r) is not null))
            RemoveEmpty(run, reverts); // what was deleted leaves no empty runs
        _anchor = _caret = Math.Max(0, target is not null ? start + insert.Length - taken : start);
        RefreshEdited(touched);
        if (caretAt is { } place) RestoreCaret(place); // a new verse: the caret is behind its number
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        var (changes, caret, reverts) = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        for (int i = reverts.Count - 1; i >= 0; i--) reverts[i](); // the runs that were removed or replaced are back in their places
        foreach (var state in changes)
            if (state.IsStrong) state.Run.StrongNumber = state.Strong; else state.Run.Text = state.Text;
        _anchor = _caret = caret;
        RefreshEdited(changes.Select(c => c.Run).ToList());
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (!IsEditing || string.IsNullOrEmpty(e.Text) || FromPopup(e)) return;
        _caretActive = true;
        Replace(SelStart, SelEnd, e.Text);
        e.Handled = true;
    }

    /// <summary>Handles a key while editing; true when it was one the editor uses.</summary>
    private bool EditKey(KeyEventArgs e)
    {
        if (_flat is not { } window) return false;
        var text = window.Text;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _caretActive = true;

        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.A: SetSelection(0, text.Length); return true;
                case Key.C: Copy(); return true;
                case Key.X: Cut(); return true;
                case Key.V: _ = PasteAsync(); return true;
                case Key.Z: Undo(); return true;
            }
        }

        switch (e.Key)
        {
            case Key.Back:
                if (HasSelection) Replace(SelStart, SelEnd, "");
                else if (DeleteFootnote(true) || DeleteParagraph() || DeleteChapter() || DeleteVerseNumber(true) || ShowSpanMarkdown()) { }
                else if (_caret > 0) Replace(StepBack(text, _caret), _caret, "");
                return true;
            case Key.Delete:
                if (HasSelection) Replace(SelStart, SelEnd, "");
                else if (DeleteFootnote(false) || DeleteVerseNumber(false) || ShowSpanMarkdown(false)) { }
                else if (_caret < text.Length) Replace(_caret, StepForward(text, _caret), "");
                return true;
            case Key.Enter:
                if (!HasSelection && !EnterInTitle() && !TypedHeading()) InsertParagraph(); // a title is ended, a typed title or chapter number is made; else a paragraph ends at the end of a verse
                return true;
            case Key.Left: MoveCaret(ctrl ? WordStartBefore(text, _caret) : StepBack(text, _caret), shift); return true;
            case Key.Right: MoveCaret(ctrl ? WordEndAfter(text, _caret) : StepForward(text, _caret), shift); return true;
            case Key.Up: MoveCaret(IndexOnNeighbourLine(-1), shift); return true;
            case Key.Down: MoveCaret(IndexOnNeighbourLine(1), shift); return true;
            case Key.Home: MoveCaret(ctrl ? 0 : LineStartOf(_caret), shift); return true;
            case Key.End: MoveCaret(ctrl ? text.Length : LineEndOf(_caret), shift); return true;
        }
        return false;
    }

    private void MoveCaret(int index, bool extend)
    {
        index = Math.Clamp(index, 0, _flat?.Text.Length ?? 0);
        SetSelection(extend ? _anchor : index, index);
        EnsureCaretVisible();
    }

    private static int StepBack(string text, int index) =>
        index <= 0 ? 0 : index >= 2 && char.IsLowSurrogate(text[index - 1]) && char.IsHighSurrogate(text[index - 2]) ? index - 2 : index - 1;

    private static int StepForward(string text, int index) =>
        index >= text.Length ? text.Length : index + 1 < text.Length && char.IsHighSurrogate(text[index]) && char.IsLowSurrogate(text[index + 1]) ? index + 2 : index + 1;

    private static int WordStartBefore(string text, int index)
    {
        while (index > 0 && !InWord(text[index - 1])) index--;
        return WordStartIn(text, index);
    }

    private static int WordEndAfter(string text, int index)
    {
        while (index < text.Length && !InWord(text[index])) index++;
        return WordEndIn(text, index);
    }

    // What the last copy in edit mode put on the clipboard as plain text, and the same as markdown (with the formatting and the Strong's numbers). Other programs get the plain
    // text; a paste of that very text here gets the markdown, which is parsed as typed markdown is (see ParseTypedMarkdown).
    private (string Plain, string Markdown)? _copied;

    /// <summary>The selection as text for the clipboard; remembers its markdown when the selection has formatting or Strong's numbers (see <see cref="_copied"/>).</summary>
    private string TextToCopy(int start, int end)
    {
        var plain = (_flat?.Text ?? "")[start..end].Replace("\n", Environment.NewLine);
        var markdown = SelectionMarkdown(start, end);
        _copied = markdown is null ? null : (plain, markdown);
        return plain;
    }

    /// <summary>
    /// The markdown of the editable text in <c>[start, end)</c>: its bold, italics, small caps, words of Jesus and links, and the words with Strong's numbers that are in it
    /// whole (a word that is cut keeps its letters only). Verse numbers, footnotes and titles are not copied; verses are joined by a space. Null when there is none of that
    /// to keep, so the plain text says it all.
    /// </summary>
    private string? SelectionMarkdown(int start, int end)
    {
        if (_flat is not { } window) return null;
        var roots = new List<BookText.Run>();
        var open = new List<(BookText.Run Original, BookText.Run Clone)>();
        bool formatted = false;
        int previousEnd = -1;
        foreach (var range in window.Edits.Where(r => r.End > start && r.Start < end).OrderBy(r => r.Start))
        {
            int from = Math.Max(start, range.Start), to = Math.Min(end, range.End);
            var text = range.Run.Text ?? "";
            if (to <= from || to - range.Start > text.Length) continue;
            var slice = text.Substring(from - range.Start, to - from);

            if (previousEnd >= 0 && from > previousEnd && window.Text[previousEnd..from].Any(char.IsWhiteSpace))
            {
                open.Clear(); // between verses or around a footnote: a space, outside of the spans
                roots.Add(new BookText.Run { Class = BookText.Run.Classes.Text, Text = " ", Position = range.Run.Position, Runs = Enumerable.Empty<BookText.Run>() });
            }
            previousEnd = to;

            bool Whole(BookText.Run word) => window.StrongWords.Any(w => ReferenceEquals(w.Run, word) && w.Start >= start && w.End <= end);

            // The spans around the run, the outermost first; the run itself is a word with numbers when it has no text of its own in it.
            var chain = new List<BookText.Run>();
            var tree = Trees(range.Run).FirstOrDefault(t => Find(t.Roots, t.Run) is not null);
            if (tree.Roots is not null)
            {
                var current = range.Run;
                while (Find(tree.Roots, current) is { } place && FindParent(tree.Roots, place.List) is { } parent)
                {
                    if (parent.Class is BookText.Run.Classes.Bold or BookText.Run.Classes.Italic or BookText.Run.Classes.SmallCaps or BookText.Run.Classes.WordsOfJesus or BookText.Run.Classes.Link
                        || parent.Class == BookText.Run.Classes.WordWithStrong && !string.IsNullOrWhiteSpace(parent.StrongNumber) && Whole(parent))
                        chain.Insert(0, parent);
                    current = parent;
                }
            }
            bool leafIsWord = range.Run.Class == BookText.Run.Classes.WordWithStrong && !string.IsNullOrWhiteSpace(range.Run.StrongNumber) && Whole(range.Run);
            if (leafIsWord) chain.Add(range.Run);

            int common = 0;
            while (common < open.Count && common < chain.Count && ReferenceEquals(open[common].Original, chain[common])) common++;
            open.RemoveRange(common, open.Count - common);
            for (int i = common; i < chain.Count; i++)
            {
                var original = chain[i];
                var clone = new BookText.Run
                {
                    Class = original.Class, Text = "", Position = original.Position, Runs = new List<BookText.Run>(),
                    StrongNumber = original.StrongNumber, Lemma = original.Lemma, Morph = original.Morph, Url = original.Url,
                };
                ((List<BookText.Run>)(open.Count > 0 ? open[^1].Clone.Runs! : roots)).Add(clone);
                open.Add((original, clone));
                formatted = true;
            }
            if (leafIsWord) { open[^1].Clone.Text = slice; open[^1].Clone.Runs = Enumerable.Empty<BookText.Run>(); continue; } // the word is the text
            ((List<BookText.Run>)(open.Count > 0 ? open[^1].Clone.Runs! : roots)).Add(
                new BookText.Run { Class = BookText.Run.Classes.Text, Text = slice, Position = range.Run.Position, Runs = Enumerable.Empty<BookText.Run>() });
        }
        return formatted ? string.Concat(roots.Select(BookText.RunMarkdown)) : null;
    }

    private async void EditCopy()
    {
        if (!HasSelection || _flat is null) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(TextToCopy(SelStart, SelEnd));
    }

    private async void Cut()
    {
        if (!HasSelection || _flat is not { }) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        int start = SelStart, end = SelEnd;
        await clipboard.SetTextAsync(TextToCopy(start, end));
        Replace(start, end, "");
    }

    private async Task PasteAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        var pasted = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(pasted)) return;
        // What was copied here comes back with its formatting and Strong's numbers, as markdown; text from anywhere else is plain.
        if (_copied is { } copied && pasted == copied.Plain) pasted = copied.Markdown;
        Replace(SelStart, SelEnd, pasted);
    }

    // ---- The caret, on the lines that are laid out ---------------------------------------------------

    /// <summary>The line the caret at <paramref name="index"/> is on, and its distance from the start of the line (the lines of the layout that is shown).</summary>
    private (int Line, double X)? CaretPlace(int index)
    {
        if (_lines.Count == 0) return null;
        int found = -1;
        for (int i = 0; i < _lines.Count; i++)
            if (index < _lines[i].End) { found = i; break; }
        if (found < 0) found = _lines.Count - 1; // the end of the text
        var pl = _lines[found];
        if (index < pl.Start || index > pl.End) return null; // the layout is not of this text yet
        double x = 0;
        if (index > pl.Start)
        {
            var boxes = pl.Bounds(index - 1, 1);
            if (boxes.Count > 0) x = boxes[^1].Rectangle.Right;
        }
        return (found, x);
    }

    /// <summary>The caret one line up or down, as near as it can be to where it is across.</summary>
    private int IndexOnNeighbourLine(int step)
    {
        if (CaretPlace(_caret) is not var (line, x)) return _caret;
        int other = line + step;
        if (other < 0) return 0;
        if (other >= _lines.Count) return _flat?.Text.Length ?? _caret;
        // A line that is shorter than where the caret is (a short line, an empty one) is passed: the caret goes to the next line in that direction that reaches its column. Where none
        // does, it goes to the end of the line next to it.
        // The lines are compared by where they are on the page, not by the distance from their own start: a title that is centered or indented starts further in than the lines around it.
        double across = _lines[line].Origin.X + x;
        int reaching = other;
        while (reaching >= 0 && reaching < _lines.Count && _lines[reaching].Origin.X + _lines[reaching].Line.Width < across - 0.5) reaching += step;
        var target = _lines[reaching >= 0 && reaching < _lines.Count ? reaching : other];
        return IndexInLine(target, across - target.Origin.X);
    }

    /// <summary>The index in <paramref name="line"/> at the distance <paramref name="x"/> from its start (the end of the line when it is shorter than that).</summary>
    private int IndexInLine(PlacedLine line, double x)
    {
        var hit = HitFromDistance(line, Math.Clamp(x, 0, line.Line.WidthIncludingTrailingWhitespace));
        return Math.Clamp(hit.FirstCharacterIndex + hit.TrailingLength, line.Start, line.Start + line.Line.Length - line.Line.NewLineLength);
    }

    private int LineStartOf(int index) => CaretPlace(index) is var (line, _) ? _lines[line].Start : index;

    private int LineEndOf(int index)
    {
        if (CaretPlace(index) is not var (line, _)) return index;
        var pl = _lines[line];
        return pl.End - pl.Line.NewLineLength;
    }

    /// <summary>Scrolls to the column (or the place) that the caret is in, when it is not shown.</summary>
    private void EnsureCaretVisible()
    {
        if (!IsEditing || !_caretActive || CaretPlace(_caret) is not var (index, _)) return;
        var pl = _lines[index];
        if (Orientation == Orientation.Vertical)
        {
            if (!_vScrolling) return;
            if (pl.Origin.Y < _offsetY) SetOffsetY(pl.Origin.Y);
            else if (pl.Origin.Y + pl.Line.Height > _offsetY + _viewHeight) SetOffsetY(pl.Origin.Y + pl.Line.Height - _viewHeight);
        }
        else if (_scrolling && _pitch > 0)
        {
            int column = LogicalColumn(pl);
            if (column < _firstColumn || column >= _firstColumn + Math.Max(1, _visibleColumns)) ScrollToColumn(column);
        }
        _layer.InvalidateVisual();
    }

    // ---- The soft keyboard ----------------------------------------------------------------------------
    // A control gets the on-screen keyboard (and the input methods of the desktop) from the client that it answers TextInputMethodClientRequested with, when it has the focus. The
    // client only tells where the caret is: what is typed comes as TextInput (OnTextInput), Backspace and Enter as keys (EditKey), as with a hardware keyboard.

    /// <summary>Tells the input method where the caret is; it does not offer the text around it, so the keyboard sends characters and keys.</summary>
    private sealed class EditInputClient(BibleTextBlock owner) : TextInputMethodClient
    {
        public override Visual TextViewVisual => owner;
        public override bool SupportsPreedit => false;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override Rect CursorRectangle => owner.CaretRectangle();
        public override TextSelection Selection { get => default; set { } }
        public void CursorMoved() => RaiseCursorRectangleChanged();
        public void ShowInputPane() => RaiseInputPaneActivationRequested();
    }

    private EditInputClient? _inputClient;
    private bool _inputClientRequested; // the input method has the client (asked for when the control got the focus)

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _inputClientRequested = false; // the input method let the client go with the focus
    }

    private void OnTextInputMethodClientRequested(object? sender, TextInputMethodClientRequestedEventArgs e)
    {
        // Not before the reader has tapped or typed: switching to edit mode does not open the keyboard by itself.
        if (!IsEditing || !_caretActive) { _inputClientRequested = false; return; }
        e.Client = _inputClient ??= new EditInputClient(this);
        _inputClientRequested = true;
    }

    /// <summary>The caret in the coordinates of the control (where the keyboard looks for it, to keep it in view); empty when it is not on a line.</summary>
    private Rect CaretRectangle()
    {
        if (CaretPlace(_caret) is not var (index, x)) return default;
        var pl = _lines[index];
        return new Rect(pl.Origin.X + x - _offsetX, pl.Origin.Y - _offsetY, 1, pl.Line.Height);
    }

    /// <summary>A tap on the text in edit mode: the caret is where the finger is, and the keyboard is open.</summary>
    private void PlaceCaretByTap(int index)
    {
        _caretActive = true;
        SetSelection(index, index);
        if (_inputClientRequested && IsFocused) _inputClient?.ShowInputPane(); // the keyboard may have been put away: it comes back
        else
        {
            // The input method asks for the client when the control gets the focus: if the control has it already, the focus goes to the next control and comes back.
            if (IsFocused && TopLevel.GetTopLevel(this)?.FocusManager is { } focusManager
                && (focusManager.FindNextElement(NavigationDirection.Next) ?? focusManager.FindNextElement(NavigationDirection.Previous)) is { } other && !ReferenceEquals(other, this))
                focusManager.Focus(other);
            Focus();
        }
        _inputClient?.CursorMoved();
        EnsureCaretVisible();
    }

    private static readonly Pen CaretPen = new(Brushes.DodgerBlue, 1.5);

    /// <summary>Draws the caret (when nothing is selected) on its line.</summary>
    private void DrawCaret(DrawingContext context)
    {
        if (!IsEditing || !_caretActive || HasSelection || CaretPlace(_caret) is not var (index, x)) return;
        var pl = _lines[index];
        if (!IsInView(pl)) return;
        double px = pl.Origin.X + x;
        context.DrawLine(CaretPen, new Point(px, pl.Origin.Y), new Point(px, pl.Origin.Y + pl.Line.Height));
    }
}
