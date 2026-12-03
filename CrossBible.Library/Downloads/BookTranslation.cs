using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace CrossBible.Library;

public class BookTranslation: InstallableBook
{
    public static string RootPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Bible-Translations");
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string FolderName { get; set; }
    public override string ConfigPath => Path.Combine(RootPath, FolderName);

    /// <summary>
    /// The LaTeX file of the translation (in its info.json): its name in the folder of the translation, or a full path. XeTeX is run on it (see "Run XeTeX" in the menu of the
    /// edit button). Null (not in the info.json) when the translation has none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LaTeXFile { get; set; }

    /// <summary>The full path of <see cref="LaTeXFile"/> (read from the info.json when it is not set here); null when the translation has none.</summary>
    [JsonIgnore]
    public string? LaTeXFilePath
    {
        get
        {
            var file = !string.IsNullOrWhiteSpace(LaTeXFile) ? LaTeXFile : ReadLaTeXFile(ConfigPath);
            return string.IsNullOrWhiteSpace(file) ? null : Path.IsPathRooted(file) ? file : Path.Combine(ConfigPath, file);
        }
    }

    /// <summary>The <c>LaTeXFile</c> that the info.json in <paramref name="folder"/> has, null when there is none (or no readable info.json).</summary>
    public static string? ReadLaTeXFile(string folder)
    {
        try
        {
            var infofile = Path.Combine(folder, "info.json");
            if (!File.Exists(infofile)) return null;
            var options = new System.Text.Json.JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(infofile, Encoding.UTF8), documentOptions: options) is not System.Text.Json.Nodes.JsonObject info) return null;
            var key = info.Select(pair => pair.Key).FirstOrDefault(name => string.Equals(name, nameof(LaTeXFile), StringComparison.OrdinalIgnoreCase));
            return key is not null && info[key] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var file) ? file : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
    public override bool IsEditable => true;
    // The folder does not exist before the first translation is created (e.g. on a fresh Android install), so there are no translations then.
    public static IEnumerable<BookTranslation> Translations => !Directory.Exists(RootPath) ? [] : Directory.EnumerateDirectories(RootPath, "*.*", SearchOption.TopDirectoryOnly)
        .Select(dir =>
        {
            var folder = Path.GetFileName(dir);
            var infofile = Path.Combine(dir, "info.json");
            if (File.Exists(infofile))
            {
                var book = JsonSerializer.Deserialize<BookTranslation>(File.ReadAllText(infofile), JsonContext.Indented.BookTranslation);
                book.FolderName = folder;
                return book;
            }
            else return new BookTranslation() { FolderName = Path.GetFileName(dir) };
        });
    /// <summary>Copies the files of a Bible into this translation; with <paramref name="stripStrongs"/> the Strong's numbers (and lemma and morphology) are taken out of its markdown files.</summary>
    public void CreateFrom(InstallableBook source, bool stripStrongs = false)
    {
        foreach (var file in Directory.EnumerateFiles(source.ConfigPath, "*.*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(ConfigPath, Path.GetRelativePath(source.ConfigPath, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            if (stripStrongs && file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                File.WriteAllText(dest, StripStrongs(File.ReadAllText(file)), new UTF8Encoding(false));
            else File.Copy(file, dest, true);
        }
    }

    // [word]{strong="G1" lemma="..." x-morph="..."}: the word is kept, the braces go
    private static readonly System.Text.RegularExpressions.Regex StrongsSpan =
        new(@"\[(?<content>[^\[\]]+)\]\{\s*(?:(?:z-|x-)?(?:strongs?|morph|lemma)\s*=\s*""[^""]*""\s*)+\}", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The markdown of a Bible without Strong's information: <c>word_G1234</c> and <c>word_G1_%morph</c> become <c>word</c>, a word of several words (<c>in_the_beginning_H7225</c>)
    /// gets its spaces back, and <c>[word]{strong="H7225" ...}</c> becomes <c>word</c>.
    /// </summary>
    public static string StripStrongs(string text)
    {
        text = StrongsSpan.Replace(text, "${content}");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<=[\p{L}\p{M}])(?:_(?:[GH][0-9]+|%[0-9A-Za-z-]+))+", "");
        // what is left of the underscores between letters were the spaces of a word with a number
        return System.Text.RegularExpressions.Regex.Replace(text, @"(?<=[\p{L}\p{M}])_(?=[\p{L}\p{M}])", " ");
    }

    public override string Origin => "Translation";
    public override async Task Install() { }
    public override async Task Uninstall() { }
}
