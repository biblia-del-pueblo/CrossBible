using System.Threading.Tasks;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using System.Linq;

using CrossBible.Browser;

internal sealed partial class Program
{
    private static async Task Main(string[] args)
    {
        // Before the app starts: the files that were saved in the browser are put back, and ConfigPath points at them.
        try
        {
            BrowserPlatform.Register();
            System.Console.WriteLine("Main: restoring files (build 3)");
            await BrowserStorage.RestoreAsync();
            System.Console.WriteLine("Main: files restored, starting Avalonia");
            await BuildAvaloniaApp()
                .WithInterFont()
                .ConfigureFonts(fonts => fonts.AddFontCollection(new EmbeddedFontCollection(
                    new System.Uri("fonts:Noto"), new System.Uri("avares://CrossBible.Browser/Fonts"))))
                .With(new FontManagerOptions { FontFallbacks = Fallbacks })
                .StartBrowserAppAsync("out");
            System.Console.WriteLine("Main: Avalonia started");
        }
        catch (System.Exception ex)
        {
            System.Console.Error.WriteLine(ex); // the page shows it on the splash screen (see main.js)
            throw;
        }
    }

    /// <summary>WebAssembly has no system fonts: the characters that the chosen font lacks come from the Noto fonts in the Fonts folder.</summary>
    private static readonly FontFallback[] Fallbacks = new[]
    {
        "Noto Sans", "Noto Sans Hebrew", "Noto Sans Arabic", "Noto Sans Devanagari", "Noto Sans Bengali", "Noto Sans Tamil", "Noto Sans Thai",
        "Noto Sans Armenian", "Noto Sans Georgian", "Noto Sans Ethiopic", "Noto Sans Telugu", "Noto Sans Kannada", "Noto Sans Malayalam",
        "Noto Sans Gujarati", "Noto Sans Gurmukhi", "Noto Sans Oriya", "Noto Sans Khmer", "Noto Sans Sinhala", "Noto Sans Lao", "Noto Sans Myanmar", "Noto Sans SC", "Noto Sans JP", "Noto Sans KR",
        "Noto Sans Symbols", "Noto Sans Symbols 2", "Noto Sans Math",
    }.Select(name => new FontFallback { FontFamily = new FontFamily("fonts:Noto#" + name) }).ToArray();

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>();
}
