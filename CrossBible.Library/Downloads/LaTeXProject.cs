using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CrossBible.Library;

/// <summary>
/// The files that XeTeX needs to set a translation as a book, made from the LaTeX files of the books that bibmark writes into the folder <c>out/tex</c> of the translation:
/// <c>preamble.tex</c> (from the asset of this program), <c>bible.tex</c> (a chapter for each book, set in two columns) and <c>Bible11ptB5.tex</c> (the document, which
/// <see cref="BookTranslation.LaTeXFile"/> is then set to).
/// </summary>
public static class LaTeXProject
{
    public const string PreambleFile = "preamble.tex", BibleFile = "bible.tex", DocumentFile = "Bible11ptB5.tex";

    /// <summary>The folder of the LaTeX files of the books of a translation.</summary>
    public static string TexFolder(BookTranslation translation) => Path.Combine(translation.ConfigPath, "out", "tex");

    /// <summary>Whether the translation has a LaTeX file that exists.</summary>
    public static bool HasLaTeXFile(BookTranslation translation) => translation.LaTeXFilePath is { } path && File.Exists(path);

    // The language of the document for babel: from the language code of the translation (the names that babel knows).
    private static readonly Dictionary<string, string> Babel = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "english", ["es"] = "spanish", ["de"] = "ngerman", ["fr"] = "french", ["it"] = "italian", ["pt"] = "portuguese", ["nl"] = "dutch",
        ["sv"] = "swedish", ["da"] = "danish", ["nb"] = "norwegian", ["no"] = "norwegian", ["fi"] = "finnish", ["pl"] = "polish", ["cs"] = "czech",
        ["sk"] = "slovak", ["hu"] = "hungarian", ["ro"] = "romanian", ["hr"] = "croatian", ["ru"] = "russian", ["bg"] = "bulgarian", ["tr"] = "turkish",
        ["el"] = "greek", ["la"] = "latin", ["ca"] = "catalan", ["sl"] = "slovene", ["sr"] = "serbian", ["uk"] = "ukrainian", ["id"] = "indonesian",
    };

    private static string BabelLanguage(BookTranslation translation)
    {
        var code = (translation.LanguageCode ?? "").Split('-', '_')[0];
        return Babel.TryGetValue(code, out var name) ? name : "english";
    }

    /// <summary>A text for a LaTeX argument: the characters that LaTeX takes for commands are written as text.</summary>
    private static string Escape(string text) => Regex.Replace(text, @"([&%$#_{}])", @"\$1").Replace("~", @"\textasciitilde{}").Replace("^", @"\textasciicircum{}");

    /// <summary>The text of the asset <c>preamble.tex</c> of this program.</summary>
    private static string PreambleText()
    {
        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri("avares://CrossBible.Library/Assets/preamble.tex"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// The text of <c>bible.tex</c>: the table of contents, and for each of the files <c>NN-Name.tex</c> a chapter (the name) with the file in two columns. The new testament (the books
    /// from number 40 on) starts on a new page.
    /// </summary>
    public static string BibleText(IEnumerable<string> bookFiles)
    {
        var sb = new StringBuilder();
        sb.Append("\\tableofcontents\n\\newpage\n\n\\pagestyle{bible}\n\n\\renewcommand{\\cleardoublepage}{\\clearpage}\n%\\renewcommand{\\clearpage}{}\n\n");
        bool any = false, newTestament = false;
        foreach (var file in bookFiles)
        {
            var m = Regex.Match(Path.GetFileName(file), @"^(?<n>[0-9]+)-(?<name>.+)\.tex$");
            if (!m.Success) continue;
            if (!newTestament && int.Parse(m.Groups["n"].Value) >= 40)
            {
                newTestament = true;
                if (any) sb.Append("\\newpage\n\n\\pagestyle{bible}\n\n");
            }
            any = true;
            sb.Append($"\\chapter{{{Escape(m.Groups["name"].Value)}}}\n\\begin{{multicols}}{{2}}\n  \\raggedcolumns\n  \\parskip=0pt \\relax\n  \\input{{{Path.GetFileName(file)}}}\n\\end{{multicols}}\n\n");
        }
        sb.Append("\\newpage\n\n\\end{document}\n");
        return sb.ToString();
    }

    /// <summary>The text of <c>Bible11ptB5.tex</c>: the document class and the page, the language, the preamble and the Bible.</summary>
    public static string DocumentText(string babelLanguage) =>
        "\\documentclass[11pt, b5paper, twoside]{extbook}\n" +
        $"\\usepackage[{babelLanguage}]{{babel}}\n" +
        "\\usepackage[twoside, bindingoffset=10mm, verbose, marginratio={4:3,5:3},\n  textwidth=143.3mm, height=218.6mm, nofoot]{geometry}\n\n" +
        "\\input{preamble.tex}\n\n\\begin{document}\n\n\\input{bible.tex}\n";

    /// <summary>
    /// Makes the files in <see cref="TexFolder"/> (one that exists already is left as it is: it may be the reader's), and sets <see cref="BookTranslation.LaTeXFile"/> to the
    /// document, here and in the info.json of the translation. Returns what was done, for the reader to see (a line for each file).
    /// </summary>
    public static List<string> Create(BookTranslation translation)
    {
        var lines = new List<string>();
        var folder = TexFolder(translation);
        if (!Directory.Exists(folder)) return [$"There is no folder {folder}: bibmark makes it."];
        var documentFile = translation.Name + ".11ptB5.tex";
        var books = Directory.EnumerateFiles(folder, "*.tex")
            .Where(f => !new[] { PreambleFile, BibleFile, documentFile }.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();
        if (books.Count == 0) return [$"There are no LaTeX files of books in {folder}."];

        void Write(string name, Func<string> text)
        {
            var path = Path.Combine(folder, name);
            var listname = Path.Combine("out", "tex", name);
            if (File.Exists(path)) { lines.Add($"{listname} exists already: not changed."); return; }
            File.WriteAllText(path, text(), new UTF8Encoding(false));
            lines.Add($"Created {listname}");
        }
        Write(PreambleFile, PreambleText);
        Write(BibleFile, () => BibleText(books));
        Write(documentFile, () => DocumentText(BabelLanguage(translation)));

        var document = Path.Combine(folder, documentFile);
        if (File.Exists(document))
        {
            var relative = Path.Combine("out", "tex", documentFile); // from the folder of the translation
            translation.LaTeXFile = relative;
            try
            {
                BibleMarkdown.Importer.WriteInfoValues(translation.ConfigPath, [(nameof(BookTranslation.LaTeXFile), relative)], onlyMissing: false);
                lines.Add($"LaTeXFile is {relative}");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                lines.Add($"The info.json could not be written: {ex.Message}");
            }
        }
        return lines;
    }
}
