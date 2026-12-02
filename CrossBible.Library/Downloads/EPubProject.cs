using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CrossBible.Library;

/// <summary>
/// What pandoc needs to make an EPUB of a translation, as <c>makeepub.bat</c> (the asset <c>epub/makeepub.bat</c>) does it from the markdown files that bibmark wrote into
/// <c>out/pandoc/epub</c>: a table of contents (<c>00.0-Contents.md</c>, made like the asset <c>epub/00.0-Inhaltsverzeichnis.md</c>: a link for each book to the chapter file of
/// pandoc), the <c>style.css</c> (the one in the folder of the translation, else the asset) and the fonts <c>BibleRoman</c> that the style names. The EPUB is written to <c>out/epub</c>.
/// </summary>
public static class EPubProject
{
    public const string ContentsFile = "00.0-Contents.md";

    /// <summary>The folder of the markdown files of bibmark for the EPUB.</summary>
    public static string SourceFolder(BookTranslation translation) => Path.Combine(translation.ConfigPath, "out", "pandoc", "epub");

    /// <summary>The folder that the EPUB is written to.</summary>
    public static string OutFolder(BookTranslation translation) => Path.Combine(translation.ConfigPath, "out", "epub");

    /// <summary>
    /// The table of contents: a div with a link for each of the books (<c>NN-Name.md</c>) to the chapter file that pandoc makes of it. Pandoc names the chapter files
    /// <c>ch001.xhtml</c>... by the position in the list of the input files (the table of contents itself is the first).
    /// </summary>
    public static string ContentsText(IReadOnlyList<string> files)
    {
        var sb = new StringBuilder("<div id=\"table-of-contents\" class=\"tableofcontents\">\n\n");
        for (int i = 0; i < files.Count; i++)
        {
            var m = Regex.Match(Path.GetFileName(files[i]), @"^[0-9]+-(?<name>.+)\.md$"); // front matter (00.1-Impressum.md) is not a book
            if (m.Success) sb.Append($"[{m.Groups["name"].Value}](ch{i + 1:D3}.xhtml)\n");
        }
        return sb.Append("\n</div>").ToString();
    }

    /// <summary>
    /// Writes the table of contents, the style and the fonts, and returns the folder to run pandoc in, its arguments and the EPUB file that it writes.
    /// Throws a <see cref="FileNotFoundException"/> when bibmark has not written the files yet.
    /// </summary>
    public static (string WorkingDirectory, string Arguments, string EPubFile) Prepare(BookTranslation translation)
    {
        var source = SourceFolder(translation);
        var books = Directory.Exists(source)
            ? Directory.EnumerateFiles(source, "*.md").Where(f => !Path.GetFileName(f).StartsWith("00.0-", StringComparison.Ordinal))
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList()
            : new List<string>();
        if (books.Count == 0) throw new FileNotFoundException(source);

        var out_ = OutFolder(translation);
        Directory.CreateDirectory(out_);
        var files = new List<string> { Path.Combine(source, ContentsFile) };
        // front matter (00.1-Impressum, 00.2-Vorwort) comes after the contents and before the books, as the order of the names is
        files.AddRange(books);
        File.WriteAllText(files[0], ContentsText(files), new UTF8Encoding(false));

        var css = Path.Combine(translation.ConfigPath, "style.css");
        if (!File.Exists(css))
        {
            css = Path.Combine(out_, "style.css");
            File.WriteAllBytes(css, AssetBytes("epub/style.css"));
        }
        var fonts = new List<string>();
        foreach (var font in new[] { "BibleRoman", "BibleRomanBold", "BibleRomanItalic" })
        {
            // in the temporary folder, not in the translation: a font file in its folder (which may be in OneDrive) is one more thing that can keep the folder from being deleted
            var path = Path.Combine(Path.GetTempPath(), "CrossBible", "epub-fonts", font + ".ttf");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = AssetBytes(font + ".ttf");
            if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length) File.WriteAllBytes(path, bytes);
            fonts.Add(path);
        }

        var name = string.IsNullOrWhiteSpace(translation.Name) ? Path.GetFileName(translation.ConfigPath.TrimEnd('\\', '/')) : translation.Name;
        var epub = Path.Combine(out_, Regex.Replace(name, @"[\\/:*?""<>|]", "_") + ".epub");
        var args = new StringBuilder($"-o {Quote(epub)} --metadata title={Quote(name)}");
        if (!string.IsNullOrWhiteSpace(translation.LanguageCode)) args.Append($" --metadata lang={Quote(translation.LanguageCode)}");
        foreach (var font in fonts) args.Append($" --epub-embed-font {Quote(font)}");
        args.Append($" --css={Quote(css)}");
        foreach (var file in files) args.Append(' ').Append(Quote(Path.GetFileName(file)));
        return (source, args.ToString(), epub);
    }

    private static string Quote(string text) => "\"" + text.Replace("\"", "\\\"") + "\"";

    private static byte[] AssetBytes(string name)
    {
        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri("avares://CrossBible.Library/Assets/" + name));
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
