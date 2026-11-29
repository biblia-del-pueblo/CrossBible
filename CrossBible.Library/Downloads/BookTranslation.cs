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
    public static IEnumerable<BookTranslation> Translations => Directory.EnumerateDirectories(RootPath, "*.*", SearchOption.TopDirectoryOnly)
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
    public void CreateFrom(InstallableBook source)
    {
        foreach (var file in Directory.EnumerateFiles(source.ConfigPath, "*.*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(ConfigPath, Path.GetRelativePath(source.ConfigPath, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            File.Copy(file, dest, true);
        }
    }

    public override string Origin => "Translation";
    public override async Task Install() { }
    public override async Task Uninstall() { }
}
