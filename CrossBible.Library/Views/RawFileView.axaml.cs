using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;

namespace CrossBible.Library.UI;

/// <summary>
/// The markdown source of a book (<see cref="BookText.Book.Markdown"/>) in a text box, which can be edited and saved when the Bible is editable
/// (<see cref="BookText.IsEditable"/>); it replaces the text while "Show raw file" in the menu of the pen button is chosen (see <see cref="BibleToolbar.ShowRawFile"/>).
/// The text is read when the view is shown, and when the book changes while it is.
/// </summary>
public partial class RawFileView : UserControl
{
    /// <summary>The book whose source is shown (bound to the book of the position of the toolbar).</summary>
    public static readonly StyledProperty<BookText.Book?> BookProperty =
        AvaloniaProperty.Register<RawFileView, BookText.Book?>(nameof(Book));

    public BookText.Book? Book { get => GetValue(BookProperty); set => SetValue(BookProperty, value); }

    /// <summary>Raised when the close button is clicked, so the host can show the text again.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Raised after the book was saved (its file written, its text parsed again), so the host can show the new text.</summary>
    public event EventHandler? Saved;

    private string _loaded = ""; // the text as it was read or saved: what the text box is compared with
    private bool _loading, _saving;

    public RawFileView()
    {
        InitializeComponent();
        FlowDirection = Localizer.FlowDirection; // mirrored for Arabic and Hebrew
        RawBox.FlowDirection = Avalonia.Media.FlowDirection.LeftToRight; // the markup is read from the left
        PropertyChanged += (_, e) =>
        {
            if ((e.Property == IsVisibleProperty || e.Property == BookProperty) && IsVisible) Load();
            else if (e.Property == IsVisibleProperty)
            {
                _loading = true;
                RawBox.Text = null; // the text of a book is large: not kept while the view is away
                _loading = false;
            }
        };
    }

    private void SetStatus(string? text)
    {
        StatusText.Text = text;
        StatusText.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void UpdateSave() =>
        SaveButton.IsEnabled = !_saving && !_loading && Book?.BookText?.IsEditable == true && !string.Equals(RawBox.Text ?? "", _loaded, StringComparison.Ordinal);

    private void Load()
    {
        var book = Book;
        TitleText.Text = book?.Name;
        FileText.Text = book?.File;
        SetStatus(null);
        RawBox.FontFamily = SettingsView.TextFamilyWithFallbacks(); // the font of the text, the Greek and Hebrew fonts behind it
        _loading = true;
        try
        {
            _loaded = book?.Markdown ?? "";
            RawBox.Text = _loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _loaded = "";
            RawBox.Text = ex.Message;
        }
        finally { _loading = false; }
        RawBox.IsReadOnly = book?.BookText?.IsEditable != true; // only the source of an editable Bible is edited
        RawBox.CaretIndex = 0;
        UpdateSave();
    }

    /// <summary>
    /// Search and replace in the verses of the source that is shown (the text box, with what was typed in it and not saved yet; the file is not touched until it is saved):
    /// every match of <paramref name="pattern"/> is replaced, or only those of one verse. Returns the number of replacements; nothing is replaced in a source that is read only.
    /// </summary>
    public int Replace(System.Text.RegularExpressions.Regex pattern, string replacement, (int Chapter, int Verse)? verse = null)
    {
        if (RawBox.IsReadOnly) return 0;
        var text = RawBox.Text ?? "";
        var changed = verse is { } v
            ? BibleMarkdown.WordIndex.ReplaceInVerses(text, pattern, replacement, v, out int count)
            : BibleMarkdown.WordIndex.ReplaceInVerses(text, pattern, replacement, out count);
        if (count > 0 && changed != text) RawBox.Text = changed;
        else count = 0;
        return count;
    }

    /// <summary>Whether the text box has changes that are not saved (a book that replaces this one would lose them).</summary>
    public bool HasUnsavedChanges => !string.Equals(RawBox.Text ?? "", _loaded, StringComparison.Ordinal);

    /// <summary>
    /// Goes to a verse of the source that is shown: the caret is put on its <c>@number</c> and the text scrolls to it (the verse is the first line). Verse 0 is the heading of
    /// the chapter, chapter 0 the start of the book. A chapter or verse that is not there leaves the text where it is.
    /// </summary>
    public void GoToVerse(int chapter, int verse)
    {
        var text = RawBox.Text ?? "";
        int start = 0, length = 0;
        if (chapter > 0)
        {
            var heading = System.Text.RegularExpressions.Regex.Match(text, @"(?:^|\n)(?<h>#[ \t]+" + chapter + @")[ \t]*\r?\n");
            if (!heading.Success) return;
            start = heading.Groups["h"].Index;
            length = heading.Groups["h"].Length;
            if (verse > 0)
            {
                int from = heading.Index + heading.Length;
                var next = System.Text.RegularExpressions.Regex.Match(text, @"\n#[ \t]+[0-9]+[ \t]*\r?\n", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(2));
                while (next.Success && next.Index < from) next = next.NextMatch(); // the next chapter ends the search
                int end = next.Success ? next.Index : text.Length;
                var at = new System.Text.RegularExpressions.Regex(@"@" + verse + @"(?=\s)").Match(text, from);
                if (!at.Success || at.Index >= end) return;
                start = at.Index;
                length = at.Length;
            }
        }
        RawBox.Focus();
        RawBox.SelectionStart = start;
        RawBox.SelectionEnd = start + length;
        RawBox.CaretIndex = start + length;
        // After the layout (the text may have been set just now): the verse at the top of the box, not only somewhere in view.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var presenter = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(RawBox).OfType<Avalonia.Controls.Presenters.TextPresenter>().FirstOrDefault();
            var scroller = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(RawBox).OfType<ScrollViewer>().FirstOrDefault();
            if (presenter?.TextLayout is { } layout && scroller is not null)
                scroller.Offset = new Vector(scroller.Offset.X, Math.Max(0, layout.HitTestTextPosition(start).Top));
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void OnTextChanged(object? sender, TextChangedEventArgs e) => UpdateSave();

    private void OnCloseClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Writes the text to the file of the book (the file as it was is kept once, as <c>.bak</c>), parses the book again, and tells the host. If the text does not
    /// parse, the file is not written.
    /// </summary>
    private async void OnSaveClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Book is not { } book || book.BookText?.IsEditable != true) return;
        var text = RawBox.Text ?? "";
        var original = book.Markdown;
        _saving = true;
        UpdateSave();
        try
        {
            book.Markdown = text;
            var runs = await Task.Run(() =>
            {
                var parsed = BookText.ParseBibleBook(book).ToList(); // first: a text that does not parse is not written
                if (!string.IsNullOrEmpty(book.File))
                {
                    try { if (!File.Exists(book.File + ".bak")) File.Copy(book.File, book.File + ".bak"); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Could not back up {book.File}: {ex}"); }
                    File.WriteAllText(book.File, text, new System.Text.UTF8Encoding(false));
                }
                return parsed;
            });
            book.Runs = runs;
            _loaded = text;
            SetStatus(Localizer.Get("TrSaved"));
            Saved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            book.Markdown = original;
            SetStatus(ex.Message);
        }
        finally
        {
            _saving = false;
            UpdateSave();
        }
    }
}
