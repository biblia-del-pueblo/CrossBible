using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace CrossBible.Library.UI;

/// <summary>
/// The Strong's numbers in edit mode: the numbers of a word (<see cref="BookText.Run.StrongNumber"/>) are shown very small and blue below its end
/// (see FlatText), and a right click on the word opens a popup to change them.
/// </summary>
public partial class BibleTextBlock
{
    private Popup? _strongPopup;

    private bool FromStrongPopup(Avalonia.Interactivity.RoutedEventArgs e) =>
        _strongPopup is { IsOpen: true, Child: Visual child } && e.Source is Visual source
        && (ReferenceEquals(source, child) || Avalonia.VisualTree.VisualExtensions.GetVisualAncestors(source).Contains(child));

    /// <summary>A right click while editing: the numbers of the word under the pointer can be changed. True when the click was handled (it was on such a word).</summary>
    /// <summary>
    /// The height of a line while a text with Strong's numbers is edited (0: as tall as its letters): the numbers of the words are drawn below them
    /// (see <see cref="DrawStrongNumbers"/>), in the room that the lines have extra.
    /// </summary>
    /// <summary>How far below the baseline of the text (in text sizes) the digits of the Strong's numbers start.</summary>
    private const double StrongsGap = 0.2;

    private double EditLineHeight => IsEditing && BookText?.HasStrongs == true ? FontSize * 1.8 : 0;

    /// <summary>The Strong's numbers of the editable words, very small and blue below each word. They are only drawn: they are not in the text, so they have no caret and cannot be selected or edited.</summary>
    private void DrawStrongNumbers(DrawingContext context)
    {
        if (!IsEditing || _flat is not { } window || window.StrongWords.Count == 0) return;
        double size = FontSize * 0.7;
        var typeface = new Typeface(FontFamily);
        foreach (var pl in _lines)
        {
            if (!IsInView(pl)) continue;
            int first = pl.Start, last = first + pl.Line.Length - pl.Line.NewLineLength;
            foreach (var word in window.StrongWords)
            {
                // below the end of the word: on the line that it ends on
                if (word.End <= word.Start || word.End - 1 < first || word.End - 1 >= last) continue;
                var numbers = string.Join(' ', (word.Run.StrongNumber ?? "").Split(new[] { ' ', ',', '\t', (char)160 }, StringSplitOptions.RemoveEmptyEntries));
                if (numbers.Length == 0) continue;
                int from = Math.Max(word.Start, first);
                var boxes = pl.Bounds(from, word.End - from);
                if (boxes.Count == 0) continue;
                double left = boxes.Min(b => b.Rectangle.Left), right = boxes.Max(b => b.Rectangle.Right);
                var text = new FormattedText(numbers, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, LinkBrush);
                double x = pl.Origin.X + (left + right - text.Width) / 2;
                // The top of the digits is a fixed gap below the baseline of the line (clear of the letters and their descenders), wherever the line ends.
                double y = pl.Origin.Y + pl.Line.Baseline + FontSize * StrongsGap - (text.Baseline - size * 0.72);
                context.DrawText(text, new Point(x, y));
            }
        }
    }

    private bool OpenStrongEditor(Point position)
    {
        if (_flat is not { } window || _lines.Count == 0 || IndexAt(ToContent(position)) is not { } index) return false;

        // The word whose range holds the place, the smallest when a phrase holds a word with numbers of its own.
        BookText.Run? run = null;
        int best = int.MaxValue, start = 0, end = 0;
        foreach (var r in window.StrongWords)
            if (r.Run.IsEditable && index >= r.Start && index <= r.End && r.End - r.Start < best)
                (run, best, start, end) = (r.Run, r.End - r.Start, r.Start, r.End);
        if (run is null) return false;

        string word = window.Text[start..end];
        var box = new TextBox { Text = string.Join(' ', (run.StrongNumber ?? "").Split([' ', ',', ' '], StringSplitOptions.RemoveEmptyEntries)), MinWidth = 220, Watermark = "G1234 H7225" };
        var apply = new Button { Content = Localizer.Get("StrongsApply") };
        var remove = new Button { Content = Localizer.Get("StrongsRemove") };
        var popup = _strongPopup ??= new Popup { Placement = PlacementMode.Bottom, IsLightDismissEnabled = true, PlacementTarget = this };
        if (!Children.Contains(popup)) Children.Add(popup);
        popup.IsOpen = false;
        popup.PlacementRect = new Rect(position.X, position.Y, 1, 1);

        var edited = run;
        void Apply(string numbers)
        {
            popup.IsOpen = false;
            SetStrongNumbers(edited, numbers);
            Focus();
        }
        apply.Click += (_, _) => Apply(box.Text ?? "");
        remove.Click += (_, _) => Apply("");
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Apply(box.Text ?? ""); e.Handled = true; }
            else if (e.Key == Key.Escape) { popup.IsOpen = false; Focus(); e.Handled = true; }
        };

        var panel = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = word.Replace(' ', ' '), FontWeight = FontWeight.SemiBold, MaxWidth = 300, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = Localizer.Get("StrongsNumbers"), Opacity = 0.7, FontSize = 12 },
                box,
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6, Children = { apply, remove } },
            },
        };

        // An interlinear text with a Hebrew or Greek text: its words of this verse are links; a click chooses the numbers of that word.
        var original = OriginalWords(run);
        if (original.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = Localizer.Get("StrongsOriginalWords"), Opacity = 0.7, FontSize = 12, Margin = new Thickness(0, 6, 0, 0) });
            var links = new WrapPanel { MaxWidth = 300 };
            foreach (var w in original)
            {
                var text = WordText(w).Trim();
                var numbers = w.StrongNumber!;
                var link = new Button
                {
                    Content = new TextBlock
                    {
                        Text = text,
                        Foreground = LinkBrush,
                        TextDecorations = TextDecorations.Underline,
                        FontFamily = Regex.IsMatch(text, @"\p{IsHebrew}") ? HebrewFont : GreekFont,
                        FontSize = 16,
                    },
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(4, 2),
                    Cursor = new Cursor(StandardCursorType.Hand),
                };
                ToolTip.SetTip(link, numbers);
                link.Click += (_, _) => Apply(numbers);
                links.Children.Add(link);
            }
            panel.Children.Add(links);
        }

        var card = new Border
        {
            Padding = new Thickness(10),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = panel,
        };
        card[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemControlBackgroundAltHighBrush");
        card[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemControlForegroundBaseLowBrush");
        popup.Child = card;
        popup.IsOpen = true;
        Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
        return true;
    }

    private static readonly System.Text.RegularExpressions.Regex OriginalScript =
        new(@"[\p{IsGreek}\p{IsGreekExtended}\p{IsHebrew}]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string WordText(BookText.Run run) =>
        run.Runs?.Any() == true ? string.Concat(run.Runs.Select(WordText)) : run.Text ?? "";

    private static void CollectStrongWords(BookText.Run run, List<BookText.Run> words)
    {
        if (run.Class == BookText.Run.Classes.WordWithStrong && !string.IsNullOrWhiteSpace(run.StrongNumber)) words.Add(run);
        else if (run.Runs != null) foreach (var child in run.Runs) CollectStrongWords(child, words);
    }

    /// <summary>
    /// For an interlinear text: the words of the same verse in its Hebrew or Greek texts (the texts of the combination that are not editable) that have Strong's numbers,
    /// in their order. The verse is found by the book, chapter and verse the edited word has in its own text.
    /// </summary>
    private List<BookText.Run> OriginalWords(BookText.Run edited)
    {
        var words = new List<BookText.Run>();
        var from = edited.Source ?? edited;
        if (BookText?.Sources is not { Count: > 1 } sources || from.Position?.Book is not { } book) return words;
        int chapterNumber = from.Position.Chapter, verseNumber = from.Position.Verse;
        foreach (var source in sources)
        {
            if (source.IsEditable || source.Books.FirstOrDefault(b => b.Index == book.Index) is not { IsBible: true } match) continue;
            var chapter = match.Chapters.FirstOrDefault(c => c.Chapter == chapterNumber);
            var verse = chapter?.Runs?.FirstOrDefault(r => r.Class == BookText.Run.Classes.Verse && r.Position?.Verse == verseNumber);
            if (verse is null) continue;
            var found = new List<BookText.Run>();
            CollectStrongWords(verse, found);
            words.AddRange(found.Where(w => OriginalScript.IsMatch(WordText(w))));
        }
        return words;
    }

    /// <summary>Sets the Strong's numbers of a word (separated by spaces or commas); none takes them away.</summary>
    private void SetStrongNumbers(BookText.Run run, string input)
    {
        var numbers = string.Join(' ', input.Split([' ', ',', ';', '\t', ' '], StringSplitOptions.RemoveEmptyEntries).Select(n => n.ToUpperInvariant()));
        if ((run.StrongNumber ?? "") == numbers) return;
        PushUndo([new RunState(run, null, run.StrongNumber, true)]);
        run.StrongNumber = numbers.Length == 0 ? null : numbers;
        RefreshEdited([run]);
    }
}
