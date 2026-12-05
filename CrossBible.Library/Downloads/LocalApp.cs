using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CrossBible.Library;

/// <summary>
/// The local apps of Cross Bible, which a visitor of the web version can install: the Microsoft Store on Windows, and the packages of the latest
/// GitHub release elsewhere (.dmg for macOS, .deb, .rpm, .pkg.tar.zst and Alpine .apk for Linux, .apk for Android). The names of the packages are the
/// ones that the make scripts give them (see the README of CrossBible.LinuxPackages, CrossBible.MacOS and CrossBible.Android\make.bat).
/// </summary>
public static class LocalApp
{
    public const string Repository = "biblia-del-pueblo/CrossBible";
    public const string ReleasesUrl = "https://github.com/" + Repository + "/releases/latest";
    public const string LatestReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";

    /// <summary>The product id of the app in Partner Center (Product overview > Store ID).</summary>
    public const string StoreProductId = "9MX7W4V7TJ33";

    /// <summary>The page of the app in the Microsoft Store; mode=direct opens the Store app itself instead of showing the page in the browser.</summary>
    public static string StoreUrl => $"https://apps.microsoft.com/detail/{StoreProductId}?mode=direct";

    public enum Platform { Unknown, Windows, MacOS, Linux, Android }
    public enum Cpu { Unknown, X64, Arm64, Arm }
    public enum Package { Deb, Rpm, Arch, Alpine, Dmg, AndroidApk }

    /// <summary>What the browser tells about the device: the user agent, and the client hints (empty where the browser has none, such as Firefox and Safari).</summary>
    public sealed record BrowserInfo(string UserAgent, string Architecture, string Bitness, string Platform);

    /// <summary>Reads <see cref="BrowserInfo"/>. Set by the head of the browser app, which is the only one that can reach the JavaScript of the page.</summary>
    public static Func<Task<BrowserInfo?>>? GetBrowserInfo { get; set; }

    public sealed record Target(Platform Platform, Cpu Cpu);

    /// <summary>The system and processor of the device that the web version runs on.</summary>
    public static async Task<Target> DetectAsync()
    {
        BrowserInfo? info = null;
        try { if (GetBrowserInfo is { } read) info = await read(); }
        catch (Exception ex) { Debug.WriteLine($"Could not read the browser: {ex}"); }
        return info == null ? new Target(Platform.Unknown, Cpu.Unknown) : Detect(info);
    }

    public static Target Detect(BrowserInfo info)
    {
        var ua = info.UserAgent ?? "";
        var platform =
            ua.Contains("Android", StringComparison.OrdinalIgnoreCase) ? Platform.Android :
            Regex.IsMatch(ua, "iPhone|iPad|iPod|CrOS") ? Platform.Unknown : // no local app for these
            ua.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? Platform.Windows :
            Regex.IsMatch(ua, "Macintosh|Mac OS X") ? Platform.MacOS :
            Regex.IsMatch(ua, "Linux|X11") ? Platform.Linux :
            Platform.Unknown;

        // The client hints are exact. The user agent is not for a Mac: it says Intel on Apple silicon too, so there it is not read.
        var cpu = (info.Architecture ?? "").ToLowerInvariant() switch
        {
            "arm" => info.Bitness == "32" ? Cpu.Arm : Cpu.Arm64,
            "x86" => Cpu.X64,
            _ => Cpu.Unknown,
        };
        if (cpu == Cpu.Unknown && platform != Platform.MacOS)
        {
            if (Regex.IsMatch(ua, "aarch64|arm64|armv8", RegexOptions.IgnoreCase)) cpu = Cpu.Arm64;
            else if (Regex.IsMatch(ua, @"armv7|armv6|\barm\b", RegexOptions.IgnoreCase)) cpu = Cpu.Arm;
            else if (Regex.IsMatch(ua, "x86_64|x64|amd64|Win64|WOW64", RegexOptions.IgnoreCase)) cpu = Cpu.X64;
        }
        return new Target(platform, cpu);
    }

    /// <summary>The pattern of the name of a package of the release for a processor, or null when there is no such package.</summary>
    public static string? AssetPattern(Package package, Cpu cpu)
    {
        // The name of the processor in the name of the package: every kind of package has its own.
        string? Token(string x64, string arm64, string? arm) => cpu switch { Cpu.X64 => x64, Cpu.Arm64 => arm64, Cpu.Arm => arm, _ => null };

        return package switch
        {
            Package.Deb => Token("amd64", "arm64", "armhf") is { } t ? $@"^crossbible_.+-1_{t}\.deb$" : null,
            Package.Rpm => Token("x86_64", "aarch64", "armv7hl") is { } t ? $@"^crossbible-.+-1\.{t}\.rpm$" : null,
            Package.Arch => Token("x86_64", "aarch64", "armv7h") is { } t ? $@"^crossbible-.+-1-{t}\.pkg\.tar\.zst$" : null,
            Package.Alpine => Token("x86_64", "aarch64", "armv7") is { } t ? $@"^crossbible-.+-r0-linux-{t}\.apk$" : null,
            Package.Dmg => Token("x64", "arm64", null) is { } t ? $@"^crossbible-.+-macos-{t}\.dmg$" : null,
            Package.AndroidApk => Token("x64", "arm64", "arm") is { } t ? $@"^crossbible-.+-android-{t}\.apk$" : null,
            _ => null,
        };
    }

    /// <summary>The address of the package in the latest release, or null when the release has none for this processor.</summary>
    public static async Task<string?> FindAssetUrlAsync(Package package, Cpu cpu)
    {
        if (AssetPattern(package, cpu) is not { } pattern) return null;
        var assets = JsonNode.Parse(await Download.DownloadStringAsync(LatestReleaseApi))?["assets"] as JsonArray;
        if (assets == null) return null;

        var name = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var asset in assets.OfType<JsonObject>())
            if (asset["name"]?.ToString() is { } file && name.IsMatch(file) && asset["browser_download_url"]?.ToString() is { Length: > 0 } url)
                return url;
        return null;
    }

    /// <summary>
    /// Where to send the reader for a package: the package itself, or the page of the release when it cannot be found (the internet is not used until the reader
    /// said that there is no persecution, see <see cref="Download.IsAllowed"/>, and GitHub can be down or have no such package).
    /// </summary>
    public static async Task<string> PackageUrlAsync(Package package, Cpu cpu)
    {
        if (!Download.IsAllowed) return ReleasesUrl;
        try { return await FindAssetUrlAsync(package, cpu) ?? ReleasesUrl; }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not look up the latest release: {ex}");
            return ReleasesUrl;
        }
    }
}
