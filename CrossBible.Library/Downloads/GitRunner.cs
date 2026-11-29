using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace CrossBible.Library;

/// <summary>
/// git for the folder of a translation, run by a <see cref="global::CrossBible.Shell"/>: <see cref="CommitAsync"/> and <see cref="SyncAsync"/>. What git writes goes to a function, line by
/// line, as it comes.
/// </summary>
public static class GitRunner
{
    /// <summary>Whether the program git is in the PATH (never on a phone or in the browser, where there is no shell to run it).</summary>
    public static bool IsInstalled()
    {
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsBrowser()) return false;
        try { return global::CrossBible.Shell.Standard.Find("git") is not null; }
        catch (Exception) { return false; } // a PATH that cannot be read: as if git were not there
    }

    /// <summary>Runs <c>git</c> with the arguments in the folder; the exit code (-500 when git cannot be started). <paramref name="log"/> null: what git writes is dropped.</summary>
    private static async Task<int> RunAsync(string folder, string arguments, Action<string>? log)
    {
        log?.Invoke("> git " + arguments);
        return await Task.Run(async () =>
        {
            var shell = new global::CrossBible.StandardShell { WorkingDirectory = folder, Encoding = Encoding.UTF8 };
            shell.Log += text =>
            {
                var line = text.TrimEnd('\r', '\n');
                if (line.Length > 0) log?.Invoke(line);
            };
            return await shell.ExecAsync("git " + arguments).ExitCode();
        });
    }

    /// <summary>
    /// Commits what has changed in the folder (and below it: <c>git add -A .</c>, so not the rest of a repository that is bigger than the folder): the repository is made first
    /// when there is none. Returns the exit code of the last command (1 when there was nothing to commit).
    /// </summary>
    public static async Task<int> CommitAsync(string folder, string message, Action<string>? log)
    {
        if (await RunAsync(folder, "rev-parse --is-inside-work-tree", null) != 0)
        {
            log?.Invoke("This folder is not in a git repository.");
            int init = await RunAsync(folder, "init", log);
            if (init != 0) return init;
            WriteGitIgnore(folder, log);
        }
        int added = await RunAsync(folder, "add -A .", log);
        if (added != 0) return added;
        var file = Path.GetTempFileName(); // the message in a file: no quotes to get right in a command line
        try
        {
            await File.WriteAllTextAsync(file, string.IsNullOrWhiteSpace(message) ? "Update" : message.Trim(), new UTF8Encoding(false));
            return await RunAsync(folder, $"commit -F \"{file}\"", log);
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    /// <summary>The most lines of a diff that are passed on: a book that was changed all over is thousands of them, more than anyone reads.</summary>
    public const int MaxDiffLines = 5000;

    /// <summary>
    /// Shows what has changed in the folder (and below it) since the last commit: <c>git status --short</c> (which lists the new files too, which a diff does not) and
    /// <c>git diff HEAD</c> (the changes that are committed to be and the ones that are not). Before the first commit there is no HEAD: the diff is of what is staged and of what is not.
    /// After <see cref="MaxDiffLines"/> lines the rest is left out. Returns the exit code of the last command (128 when the folder is not in a repository).
    /// </summary>
    public static async Task<int> DiffAsync(string folder, Action<string>? log)
    {
        if (await RunAsync(folder, "rev-parse --is-inside-work-tree", null) != 0)
        {
            log?.Invoke("This folder is not in a git repository: there is nothing to compare with.");
            return 128;
        }
        int shown = 0;
        bool cut = false;
        void Limited(string line)
        {
            if (shown++ < MaxDiffLines) log?.Invoke(line);
            else if (!cut) { cut = true; log?.Invoke($"… more than {MaxDiffLines} lines: the rest is left out."); }
        }
        int status = await RunAsync(folder, "status --short -- .", Limited);
        if (status != 0) return status;
        if (await RunAsync(folder, "rev-parse --verify --quiet HEAD", null) == 0)
        {
            int stat = await RunAsync(folder, "diff HEAD --stat -- .", Limited); // an overview of the files, then the changes themselves
            if (stat != 0) return stat;
            Limited("");
            return await RunAsync(folder, "diff HEAD -- .", Limited);
        }
        int staged = await RunAsync(folder, "diff --cached -- .", Limited);
        return staged != 0 ? staged : await RunAsync(folder, "diff -- .", Limited);
    }

    /// <summary>What a new repository of a translation does not keep: everything that bibmark makes in <c>out</c> except the USFM files (the rest can be made again).</summary>
    public static readonly string GitIgnoreText = "out/*" + (char)10 + "!out/usfm/" + (char)10;

    /// <summary>Makes <c>.gitignore</c> in the folder of a repository that was just made (one that is there is left as it is).</summary>
    private static void WriteGitIgnore(string folder, Action<string>? log)
    {
        var file = Path.Combine(folder, ".gitignore");
        try
        {
            if (File.Exists(file)) { log?.Invoke(".gitignore exists already: not changed."); return; }
            File.WriteAllText(file, GitIgnoreText, new UTF8Encoding(false));
            log?.Invoke("Created .gitignore: the files in out are not kept, except out/usfm.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($".gitignore could not be written: {ex.Message}");
        }
    }

    /// <summary>
    /// Brings the commits of the other side in and sends the own ones: <c>git pull --rebase --autostash</c>, then <c>git push</c>. It stops at the first that fails. Returns the exit
    /// code of the last command.
    /// </summary>
    public static async Task<int> SyncAsync(string folder, Action<string>? log)
    {
        int pulled = await RunAsync(folder, "pull --rebase --autostash", log);
        if (pulled != 0) return pulled;
        return await RunAsync(folder, "push", log);
    }
}
