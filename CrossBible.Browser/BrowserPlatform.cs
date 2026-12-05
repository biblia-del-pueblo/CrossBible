using System;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using CrossBible.Library;

namespace CrossBible.Browser;

/// <summary>
/// Tells the library what the browser says about the device (see <see cref="LocalApp"/>): only this project can call the JavaScript of the page
/// (<c>globalThis.bibleBrowser</c> in main.js).
/// </summary>
internal static partial class BrowserPlatform
{
    [JSImport("globalThis.bibleBrowser.info")]
    private static partial Task<string> Info();

    public static void Register() => LocalApp.GetBrowserInfo = async () =>
    {
        var parts = (await Info()).Split('\n');
        return parts.Length < 4 ? null : new LocalApp.BrowserInfo(parts[0], parts[1], parts[2], parts[3]);
    };
}
