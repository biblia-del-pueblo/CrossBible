using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace CrossBible.Library.UI;

/// <summary>
/// The settings page: shown instead of the text while the toolbar menu's "Settings…" is chosen. Changes are applied
/// at once and saved to <see cref="Settings.Current"/>. The layout is in SettingsView.axaml.
/// </summary>
public partial class SettingsView : UserControl
{
    /// <summary>The name of the font that is embedded in this assembly (see <see cref="FamilyOf"/>).</summary>
    public const string EmbeddedFont = "Bible Roman";
    /// <summary>Inter comes with the Avalonia.Fonts.Inter package, which every platform head registers (<c>WithInterFont</c>).</summary>
    public const string InterFont = "Inter";
    /// <summary>All the fonts in this assembly's Assets folder (by family name); Bible Roman is the default.</summary>
    private static readonly string[] AssetFonts = { EmbeddedFont, "Cardo", "Frank Ruehl CLM", HebrewDefaultFont };
    /// <summary>The font of Hebrew words until the reader chooses one: Ezra SIL (SILEOT.ttf in the Assets folder).</summary>
    public const string HebrewDefaultFont = "Ezra SIL";
    /// <summary>The size of the reading text until the reader chooses one: 18, larger when the system has set a larger font size.</summary>
    public static double DefaultFontSize => Math.Clamp(Math.Round(18 * UiScale.Factor), 12, 40);

    private bool _loading;

    private const double WideWidth = 500;

    /// <summary>True while the page is wider than <see cref="WideWidth"/> (as the toolbar's); the names of the rows wrap when it is not and they are too long.</summary>
    public static readonly StyledProperty<bool> IsWideProperty = AvaloniaProperty.Register<SettingsView, bool>(nameof(IsWide), true);

    public bool IsWide { get => GetValue(IsWideProperty); private set => SetValue(IsWideProperty, value); }

    /// <summary>
    /// The names of the rows (the controls with the class "label"): on one line when the page is wide; when it is not they wrap, at no more than about a third of
    /// the width, so that a long name (in another language) does not take the room of the control next to it. The column of the names has the same width in
    /// all the rows (shared size), so one long name sets it for all of them: it wraps at that width.
    /// </summary>
    private void UpdateLabels()
    {
        double narrowMax = Math.Max(90, Bounds.Width * 0.34);
        foreach (var label in this.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("label")))
        {
            label.TextWrapping = IsWide ? TextWrapping.NoWrap : TextWrapping.Wrap;
            label.MaxWidth = IsWide ? double.PositiveInfinity : narrowMax;
        }
    }

    /// <summary>Raised after the font size, the font or the words of Jesus setting changed, so the text can follow.</summary>
    public event EventHandler? AppearanceChanged;

    /// <summary>Raised when the close button is clicked, so the host can show the text again.</summary>
    public event EventHandler? CloseRequested;

    public SettingsView()
    {
        InitializeComponent();
        FlowDirection = Localizer.FlowDirection; // mirrored for Arabic and Hebrew
        var version = new AppVersion().Version;
        VersionText.Text = "Cross Bible, " + string.Format(Localizer.Get("Version"),
            version.Revision > 0 ? version.ToString() : version.ToString(version.Build >= 0 ? 3 : 2)); // "0.8.0", not "0.8.0.0"
        SizeChanged += (_, e) =>
        {
            IsWide = e.NewSize.Width > WideWidth;
            UpdateLabels();
        };
        IsWideProperty.Changed.AddClassHandler<SettingsView>((view, _) => view.UpdateLabels());
        // The fonts that ship with the app first, then the ones installed on the system.
        FillFonts();
        UiSizeSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnUiSizeChanged(); };
        FontSizeSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnFontSizeChanged(); };
        TextOpacitySlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnTextOpacityChanged(); };
        // The colour of the text is black or white with the theme, and the default opacity of the two themes differs: the slider and the sample follow.
        ActualThemeVariantChanged += (_, _) => Reload();
        AttachedToVisualTree += (_, _) => { Reload(); UpdateLabels(); };
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && IsVisible) Reload(); };
    }

    private void OnCloseClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// The font family for a saved name. Bible Roman lives in this assembly's Assets folder and Inter in the
    /// Avalonia.Fonts.Inter package; both need their own URI. Anything else is a system font, by name.
    /// </summary>
    public static FontFamily FamilyOf(string? name) => name switch
    {
        null or "" or EmbeddedFont => new FontFamily("avares://CrossBible.Library/Assets#" + EmbeddedFont),
        InterFont => new FontFamily("fonts:Inter#Inter"),
        _ when string.IsNullOrWhiteSpace(name) => new FontFamily("avares://CrossBible.Library/Assets#" + EmbeddedFont),
        _ when AssetFonts.Contains(name) => new FontFamily("avares://CrossBible.Library/Assets#" + name),
        _ when UserFonts.Contains(name) => UserFonts.FamilyOf(name),
        _ => new FontFamily(name),
    };

    /// <summary>
    /// The font of the text as chosen in the settings, with the Greek and Hebrew fonts behind it as fallbacks: for a control that has one font for all of its text (a text box), where
    /// the characters that the first font lacks come from the next.
    /// </summary>
    public static FontFamily TextFamilyWithFallbacks()
    {
        var families = new[] { FamilyOf(Settings.Current.FontFamily), GreekFamily, HebrewFamily };
        return FontFamily.Parse(string.Join(", ", families.Select(f => f.Key is { } key ? $"{key.Source.OriginalString}#{f.Name}" : f.Name)));
    }

    /// <summary>The font of Greek words, as chosen in the settings (Cardo until then).</summary>
    public static FontFamily GreekFamily => FamilyOf(string.IsNullOrWhiteSpace(Settings.Current.GreekFontFamily) ? "Cardo" : Settings.Current.GreekFontFamily);

    /// <summary>The font of Hebrew words, as chosen in the settings (Ezra SIL until then).</summary>
    public static FontFamily HebrewFamily => FamilyOf(string.IsNullOrWhiteSpace(Settings.Current.HebrewFontFamily) ? HebrewDefaultFont : Settings.Current.HebrewFontFamily);

    /// <summary>Lists the fonts: the ones that ship with the app, the installed ones and the system's.</summary>
    private void FillFonts()
    {
        var fonts = AssetFonts.Append(InterFont)
            .Concat(UserFonts.Families)
            .Concat(FontManager.Current.SystemFonts.Select(f => f.Name))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct()
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        // Each box gets a list of its own, and keeps its selection when the list is filled again.
        foreach (var (box, samples) in new[] { (FontBox, CjkSet), (GreekFontBox, GreekSet), (HebrewFontBox, HebrewSet) })
        {
            var selected = box.SelectedItem;
            box.ItemTemplate = FontTemplate(samples);
            box.ItemsSource = fonts.ToList();
            if (selected is not null) box.SelectedItem = selected;
        }
    }

    /// <summary>
    /// The samples that a list of fonts shows after the names, in the font: the ones the font has all the characters of. Key names the list (for the cache). FirstOnly: only the
    /// first sample that the font has (the samples are better the earlier they are), else all of them.
    /// </summary>
    private sealed record SampleSet(string Key, string[] Samples, bool FirstOnly);

    /// <summary>Font: the scripts of Chinese, Japanese and Korean (Han characters, kana, Hangul), whose fonts have a Latin name that says little about them.</summary>
    private static readonly SampleSet CjkSet = new("cjk", new[] { "漢字", "かな", "한글" }, false);
    /// <summary>Greek font: the Greek text with its breathings and accents (the New Testament has them), else plain letters.</summary>
    private static readonly SampleSet GreekSet = new("greek", new[] { "Ἐν ἀρχῇ ἦν", "αβγ" }, true);
    /// <summary>Hebrew font: Hebrew with its points (the Old Testament has them), else plain letters.</summary>
    private static readonly SampleSet HebrewSet = new("hebrew", new[] { "בְּרֵאשִׁית", "אבג" }, true);

    private static readonly Dictionary<string, string> _samples = new(StringComparer.Ordinal);

    /// <summary>The sample for a font, or "" when it has none of the characters. The list asks again for every name that scrolls into view, so the answer is kept.</summary>
    private static string SampleOf(string name, SampleSet set)
    {
        var key = set.Key + "|" + name;
        if (_samples.TryGetValue(key, out var known)) return known;
        var sample = "";
        try
        {
            if (FontManager.Current.TryGetGlyphTypeface(new Typeface(FamilyOf(name)), out var glyphs))
            {
                var map = glyphs.CharacterToGlyphMap;
                var covered = set.Samples.Where(s => s.EnumerateRunes().All(r => System.Text.Rune.IsWhiteSpace(r) || map.ContainsGlyph(r.Value)));
                sample = string.Join(" ", set.FirstOnly ? covered.Take(1) : covered);
            }
        }
        catch (Exception) { }
        return _samples[key] = sample;
    }

    private static readonly Dictionary<string, string?> _nativeNames = new(StringComparer.Ordinal);

    /// <summary>
    /// The name of the font in its own language ("ＭＳ 明朝" for MS Mincho), from the names that the font file has for each language: the one in Chinese, Japanese or Korean
    /// (the language of the interface first when it is one of them), else the one in the language of the interface. Null when the font has no other name than the one it is
    /// listed with. The list asks again for every name that scrolls into view, so the answer is kept.
    /// </summary>
    private static string? NativeNameOf(string name)
    {
        if (_nativeNames.TryGetValue(name, out var known)) return known;
        string? native = null;
        try
        {
            if (FontManager.Current.TryGetGlyphTypeface(new Typeface(FamilyOf(name)), out var glyphs))
            {
                var ui = Localizer.Culture.TwoLetterISOLanguageName;
                var others = glyphs.FamilyNames
                    .Where(p => p.Key.Name.Length > 0 && !string.IsNullOrWhiteSpace(p.Value) && !string.Equals(p.Value, name, StringComparison.OrdinalIgnoreCase))
                    .Select(p => (Language: p.Key.TwoLetterISOLanguageName, p.Value))
                    .ToList();
                static bool IsCjk(string language) => language is "zh" or "ja" or "ko";
                native = (others.FirstOrDefault(o => IsCjk(o.Language) && o.Language == ui).Value
                    ?? others.FirstOrDefault(o => IsCjk(o.Language)).Value
                    ?? others.FirstOrDefault(o => o.Language == ui).Value);
            }
        }
        catch (Exception) { }
        return _nativeNames[name] = native;
    }

    /// <summary>
    /// How a font is shown in a list (the list is virtualised, so only the names in view are made): its name in its own font, with the name in its own language first when it
    /// has one ("ＭＳ 明朝 (MS Mincho)"), and a sample of what it can write after it (not the CJK sample when the native name already shows the characters).
    /// </summary>
    private static Avalonia.Controls.Templates.FuncDataTemplate<string> FontTemplate(SampleSet set) => new((name, _) =>
    {
        if (name is null) return null; // a row that left the view is cleared: its content is null for a moment
        var family = FamilyOf(name);
        var text = new TextBlock { FontFamily = family };
        var native = NativeNameOf(name);
        text.Inlines!.Add(new Avalonia.Controls.Documents.Run(native is null ? name : $"{native} ({name})"));
        if ((native is null || set != CjkSet) && SampleOf(name, set) is { Length: > 0 } sample)
            text.Inlines.Add(new Avalonia.Controls.Documents.Run("   " + sample) { FontFamily = family });
        return text;
        // No recycling: the control is made from the name, it is not bound, so a recycled one (the box that shows the selected font) would keep the first name and font.
    }, false);

    /// <summary>Picks a font file or a zip of fonts and installs it into <see cref="UserFonts.Folder"/>.</summary>
    private async void OnInstallFontClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        InstallFontButton.IsEnabled = false;
        try
        {
            var files = await storage.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = Localizer.Get("InstallFonts"),
                AllowMultiple = true,
                FileTypeFilter = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType(Localizer.Get("FontFiles")) { Patterns = UserFonts.PickerPatterns },
                },
            });
            if (files.Count == 0) return;
            var installed = new List<string>();
            var skipped = new List<string>();
            foreach (var file in files)
            {
                List<string> families;
                await using (var stream = await file.OpenReadAsync())
                    families = await System.Threading.Tasks.Task.Run(() => UserFonts.Install(file.Name, stream));
                if (families.Count == 0) skipped.Add(file.Name);
                installed.AddRange(families.Where(f => !installed.Contains(f)));
            }
            if (installed.Count == 0)
            {
                FontStatus.Text = Localizer.Format("NoUsableFont", string.Join(", ", skipped));
                return;
            }
            FontStatus.Text = Localizer.Format("FontsInstalled", string.Join(", ", installed))
                + (skipped.Count > 0 ? Localizer.Format("NoUsableFontIn", string.Join(", ", skipped)) : "");
            FillFonts();
            FontBox.SelectedItem = installed[0]; // uses it at once (OnFontChanged saves and applies it)
        }
        catch (Exception ex)
        {
            FontStatus.Text = Localizer.Format("CouldNotInstallFont", ex.Message);
        }
        finally { InstallFontButton.IsEnabled = true; }
    }

    /// <summary>Shows the current values (also when the page is shown again).</summary>
    private void Reload()
    {
        _loading = true;
        try
        {
            var settings = Settings.Current;
            ThemeBox.SelectedIndex = settings.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
            UiSizeSlider.Value = Math.Round((settings.UiSize ?? UiScale.Factor) * 100 / 5) * 5; // the size in use: the chosen one, or the system's
            UiSizeText.Text = $"{UiSizeSlider.Value:0}%";
            LanguageBox.SelectedItem = LanguageBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == (settings.Language ?? "System"))
                ?? LanguageBox.Items.OfType<ComboBoxItem>().First();
            double size = settings.FontSize ?? DefaultFontSize;
            FontSizeSlider.Value = size;
            FontSizeText.Text = size.ToString("0");
            TextOpacitySlider.Value = TextColor.Opacity(settings);
            TextOpacityText.Text = $"{TextOpacitySlider.Value:0}%";
            FontBox.SelectedItem = string.IsNullOrWhiteSpace(settings.FontFamily) ? EmbeddedFont : settings.FontFamily;
            GreekFontBox.SelectedItem = string.IsNullOrWhiteSpace(settings.GreekFontFamily) ? "Cardo" : settings.GreekFontFamily;
            HebrewFontBox.SelectedItem = string.IsNullOrWhiteSpace(settings.HebrewFontFamily) ? HebrewDefaultFont : settings.HebrewFontFamily;
            JesusBox.IsChecked = settings.ShowWordsOfJesus ?? true;
            GreenVerseBox.IsChecked = settings.ShowVerseNumbersInGreen ?? false;
            HyphenateBox.IsChecked = settings.Hyphenate ?? true;
            NoPersecutionBox.IsChecked = settings.InMyCountryThereIsNoPersecution == true; // unanswered (null) shows as not checked
            UpdateSample();
            PathText.Text = settings.ConfigPath;
            int count = settings.BooksAndTranslations?.Count ?? 0;
            BiblesText.Text = count == 1 ? Localizer.Get("OneBibleInstalled") : Localizer.Format("BiblesInstalled", count);
        }
        finally { _loading = false; }
    }

    private Avalonia.Threading.DispatcherTimer? _uiSizeTimer;

    /// <summary>
    /// The slider of the interface size moved. The size is saved at once, but taken (and the main window made again) a
    /// moment after the last move: a slider changes with every step of a drag.
    /// </summary>
    private void OnUiSizeChanged()
    {
        if (_loading) return;
        double percent = Math.Round(UiSizeSlider.Value);
        UiSizeText.Text = $"{percent:0}%";
        Settings.Current.UiSize = percent / 100;
        Save();
        _uiSizeTimer ??= new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _uiSizeTimer.Tick -= OnUiSizeTimer;
        _uiSizeTimer.Tick += OnUiSizeTimer;
        _uiSizeTimer.Stop();
        _uiSizeTimer.Start();
    }

    private void OnUiSizeTimer(object? sender, EventArgs e) => TakeUiSize();

    private void OnUiSizeResetClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _uiSizeTimer?.Stop();
        Settings.Current.UiSize = null; // the size of the system
        Save();
        UiSizeSlider.Value = 100;
        TakeUiSize();
    }

    private void TakeUiSize()
    {
        _uiSizeTimer?.Stop();
        BibleToolbar.ReturnToSettings = true; // the new window shows this page again
        if (!UiScale.Change()) BibleToolbar.ReturnToSettings = false; // nobody opens it again: the next start
    }

    /// <summary>The reader chose a language: it is saved and taken, and the app opens its main window again in it.</summary>
    private void OnLanguageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var language = tag == "System" ? null : tag;
        if (Settings.Current.Language == language) return;
        Settings.Current.Language = language;
        Save();
        // The head of the app opens its main window again in the new language; this page is then shown again.
        BibleToolbar.ReturnToSettings = true;
        if (!Localizer.Change(language))
        {
            BibleToolbar.ReturnToSettings = false;
            LanguageHint.Text = Localizer.Get("RestartForLanguage"); // nobody opens the window again: it is the next start
            LanguageHint.IsVisible = true;
        }
    }

    private void OnThemeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeBox.SelectedItem is not ComboBoxItem { Tag: string theme }) return;
        Settings.Current.Theme = theme;
        ApplyTheme(theme);
        Save();
    }

    private void OnFontSizeChanged()
    {
        if (_loading) return;
        double size = Math.Round(FontSizeSlider.Value);
        FontSizeText.Text = size.ToString("0");
        if (Settings.Current.FontSize == size) return;
        Settings.Current.FontSize = size;
        UpdateSample();
        Save();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnTextOpacityChanged()
    {
        if (_loading) return;
        double percent = Math.Round(TextOpacitySlider.Value);
        TextOpacityText.Text = $"{percent:0}%";
        if (Settings.Current.TextOpacity == percent) return;
        Settings.Current.TextOpacity = percent;
        UpdateSample();
        Save();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnFontChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || FontBox.SelectedItem is not string name || Settings.Current.FontFamily == name) return;
        Settings.Current.FontFamily = name;
        UpdateSample();
        Save();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnGreekFontChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || GreekFontBox.SelectedItem is not string name || Settings.Current.GreekFontFamily == name) return;
        Settings.Current.GreekFontFamily = name;
        Save();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnHebrewFontChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || HebrewFontBox.SelectedItem is not string name || Settings.Current.HebrewFontFamily == name) return;
        Settings.Current.HebrewFontFamily = name;
        Save();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnJesusChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_loading) return;
        Settings.Current.ShowWordsOfJesus = JesusBox.IsChecked == true;
        UpdateSample();
        Save();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnNoPersecutionChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_loading) return;
        Settings.Current.InMyCountryThereIsNoPersecution = NoPersecutionBox.IsChecked == true;
        Save();
    }

    private void OnHyphenateChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_loading) return;
        Settings.Current.Hyphenate = HyphenateBox.IsChecked == true;
        Save();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnGreenVerseChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_loading) return;
        Settings.Current.ShowVerseNumbersInGreen = GreenVerseBox.IsChecked == true;
        UpdateSample();
        Save();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Shows the example text in the chosen font and size: a normal sentence followed by words of Jesus, which are
    /// red unless that setting is off.
    /// </summary>
    private void UpdateSample()
    {
        var settings = Settings.Current;
        SampleText.FontFamily = FamilyOf(settings.FontFamily);
        SampleText.FontSize = settings.FontSize ?? DefaultFontSize;
        SampleText.Foreground = TextColor.Brush(settings);
        SetColor(VerseNumberRun, settings.ShowVerseNumbersInGreen ?? false ? Color.Parse("#2E8B57") : null);
        SetColor(JesusRun, settings.ShowWordsOfJesus ?? true ? Color.Parse("#B22222") : null);
    }

    /// <summary>
    /// Colours a run, or hands it back to the theme. Assigning <c>Foreground = null</c> would be a local value that
    /// stops the inheritance from the text block (and so renders black in dark mode); clearing it restores it.
    /// </summary>
    private static void SetColor(Avalonia.Controls.Documents.Run run, Color? color)
    {
        if (color is { } c) run.Foreground = new SolidColorBrush(c);
        else run.ClearValue(Avalonia.Controls.Documents.TextElement.ForegroundProperty);
    }

    private static void Save()
    {
        try { Settings.Current.Save(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Could not save the settings: {ex}"); }
    }

    /// <summary>Applies a saved theme name ("Light", "Dark"; anything else follows the system).</summary>
    public static void ApplyTheme(string? theme)
    {
        if (Application.Current is { } app)
            app.RequestedThemeVariant = theme switch
            {
                "Light" => ThemeVariant.Light,
                "Dark" => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
    }
}
