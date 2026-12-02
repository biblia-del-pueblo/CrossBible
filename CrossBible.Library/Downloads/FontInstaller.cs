using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace CrossBible.Library;

/// <summary>
/// Installs the fonts of the assets of this program (<c>Assets/*.ttf</c>: Cardo, Frank Ruehl CLM, Bible Roman, SIL Ezra...) into the operating system, for the current user only (no
/// administrator rights), so that XeTeX (fontspec in <c>preamble.tex</c>) finds them by their names. A font that is already installed is not written again.
/// </summary>
public static class FontInstaller
{
    private static bool _done;

    /// <summary>Installs the fonts once per run of the program; returns the names of the files that were newly installed (none when everything was there, or on a system without fonts folders).</summary>
    public static IReadOnlyList<string> EnsureInstalled()
    {
        if (_done) return [];
        _done = true;
        var installed = new List<string>();
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsBrowser()) return installed;
        try
        {
            var folder = FontsFolder();
            if (folder is null) return installed;
            var fonts = Avalonia.Platform.AssetLoader.GetAssets(new Uri("avares://CrossBible.Library/Assets"), null)
                .Where(u => Path.GetExtension(u.AbsolutePath) is { } e && (e.Equals(".ttf", StringComparison.OrdinalIgnoreCase) || e.Equals(".otf", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(u => u.AbsolutePath, StringComparer.Ordinal).ToList();
            // what the settings remember: the names and sizes of the fonts, so that a font that a new version adds is installed too
            var signature = string.Join(";", fonts.Select(u =>
            {
                using var s = Avalonia.Platform.AssetLoader.Open(u);
                return Path.GetFileName(Uri.UnescapeDataString(u.AbsolutePath)) + ":" + s.Length;
            }));
            if (Settings.Current.InstalledFonts == signature) return installed;
            Directory.CreateDirectory(folder);
            foreach (var uri in fonts)
            {
                var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
                var target = Path.Combine(folder, name);
                using var asset = Avalonia.Platform.AssetLoader.Open(uri);
                if (File.Exists(target) && new FileInfo(target).Length == asset.Length) continue; // already installed
                try
                {
                    using (var file = File.Create(target)) asset.CopyTo(file);
                    Register(target);
                    installed.Add(name);
                }
                catch (IOException)
                {
                    // the font is in use (loaded by a running program): it is installed already, an older copy of it
                }
            }
            if (installed.Count > 0 && OperatingSystem.IsLinux()) Run("fc-cache", $"-f \"{folder}\"");
            Settings.Current.InstalledFonts = signature;
            Settings.Current.Save();
        }
        catch (Exception)
        {
            // fonts that cannot be installed: XeTeX then reports the ones it does not find
        }
        return installed;
    }

    /// <summary>The folder of the fonts of the current user; null where there is none.</summary>
    private static string? FontsFolder()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Fonts");
        if (OperatingSystem.IsLinux())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "fonts", "CrossBible");
        return null;
    }

    /// <summary>Windows: the registry entry that makes a font of the user's folder an installed one (it stays after a restart), and loads it for the programs that run now.</summary>
    private static void Register(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts");
        var name = Path.GetFileNameWithoutExtension(path) + (Path.GetExtension(path).Equals(".otf", StringComparison.OrdinalIgnoreCase) ? " (OpenType)" : " (TrueType)");
        key.SetValue(name, path, Microsoft.Win32.RegistryValueKind.String);
        AddFontResourceW(path);
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int AddFontResourceW(string path);

    private static void Run(string program, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(program, arguments) { CreateNoWindow = true, UseShellExecute = false });
            p?.WaitForExit(30000);
        }
        catch (Exception)
        {
            // no fc-cache: the fonts are found when the cache is made next
        }
    }
}
