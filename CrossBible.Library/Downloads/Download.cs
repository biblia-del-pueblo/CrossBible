using Svg;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CrossBible.Library;

public class Download
{
    public static CancellationTokenSource Cancel { get; set; } = new CancellationTokenSource();
    // In the browser the handler is built on fetch, which has no proxy setting: setting UseProxy throws there.
    public static HttpClientHandler Proxy { get; set; } = OperatingSystem.IsBrowser() ? new HttpClientHandler() : new HttpClientHandler { UseProxy = false };
    public static HttpClient Client
    {
        get => field ??= new HttpClient(new CorsProxyHandler(Proxy), true);
        set => field = value;
    }

    /// <summary>
    /// Base address of the CORS proxy (see <c>cors-proxy/worker.js</c>), e.g. "https://crossbible-proxy.example.workers.dev/".
    /// Only used in the browser (WebAssembly), where crosswire.org and ebible.org are blocked by CORS; empty means no proxy.
    /// </summary>
    public static string CorsProxyUrl { get; set; } = "https://crossbible-proxy.crossbible.workers.dev/";

    /// <summary>Hosts that send no CORS headers and therefore go through <see cref="CorsProxyUrl"/> in the browser.</summary>
    private static readonly string[] ProxiedHosts = ["crosswire.org", "ebible.org"];

    /// <summary>The address that is really requested: the url itself, or the proxy address that forwards to it.</summary>
    public static Uri ProxyUri(Uri uri)
    {
        if (!OperatingSystem.IsBrowser() || string.IsNullOrEmpty(CorsProxyUrl) || uri == null || !uri.IsAbsoluteUri) return uri;
        var host = uri.Host;
        if (!ProxiedHosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))) return uri;
        var separator = CorsProxyUrl.Contains('?') ? "&" : "?";
        return new Uri(CorsProxyUrl + separator + "url=" + Uri.EscapeDataString(uri.AbsoluteUri));
    }

    /// <summary>Rewrites every request to a host without CORS headers so that it goes through the proxy.</summary>
    private sealed class CorsProxyHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = ProxyUri(request.RequestUri);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /*public HttpClientHandler ProxyHandler()
    {
        if (Installer.Current.Settings.Installer.Proxy != null && !string.IsNullOrEmpty(Installer.Current.Settings.Installer.Proxy.Address))
        {
            var settings = Installer.Current.Settings.Installer.Proxy;
            var proxy = new WebProxy(settings.Address, false);  // proxy address + port
            if (!string.IsNullOrEmpty(settings.Username) && !string.IsNullOrEmpty(settings.Password))
            {
                proxy.Credentials = new NetworkCredential(settings.Username, settings.Password); // if proxy needs auth
            }

            // Attach proxy to handler
            return new HttpClientHandler
            {
                Proxy = proxy,
                UseProxy = true
            };
        }
        return null;
    }*/

    /// <summary>
    /// What a long import calls between its steps so that the page stays alive: in the browser everything runs on the one thread of the page, and
    /// only a timer gives control back to it (a completed task or Task.Yield may be continued before the page is painted). Null elsewhere, where
    /// the import runs on its own thread.
    /// </summary>
    public static Func<Task> Pause { get; } = OperatingSystem.IsBrowser() ? () => Task.Delay(1) : null;

    /// <summary>
    /// Whether the internet may be used: only when the user said that there is no persecution of Christians in their country
    /// (<see cref="Settings.InMyCountryThereIsNoPersecution"/> is true; null means the question was not answered yet).
    /// </summary>
    public static bool IsAllowed => Settings.Current.InMyCountryThereIsNoPersecution == true;

    /// <summary>Every method that uses the internet starts with it, before it changes anything on the disk.</summary>
    private static void EnsureAllowed()
    {
        if (!IsAllowed)
            throw new InvalidOperationException("The internet is not used until the user confirms that there is no persecution in their country (Settings.InMyCountryThereIsNoPersecution).");
    }

    public static async Task DownloadFileAndUnzipAsync(string url, string destinationFile, string destinationPath = null, Func<string, bool> filter = null,
        Action<long, long> progress = null)
    {
        EnsureAllowed();
        if (string.IsNullOrEmpty(destinationPath)) destinationPath = Path.GetDirectoryName(destinationFile);
        if (!Directory.Exists(destinationPath)) Directory.CreateDirectory(destinationPath);

        if (url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var singleFile = url.EndsWith(".dll.zip", StringComparison.OrdinalIgnoreCase);
            if (OperatingSystem.IsBrowser())
            {
                // The browser has one thread: SeekableDownloadStream blocks on tasks while ZipArchive reads, which throws there
                // (PlatformNotSupportedException). So the archive is downloaded to memory first, and then unzipped from it.
                using var memory = await DownloadToMemoryAsync(url, singleFile ? progress : null);
                Zip.UnzipZipFile(destinationFile, destinationPath, filter, memory, singleFile ? null : progress);
                return;
            }
            using (var stream = new SeekableDownloadStream(url, destinationFile + ".tmp", true, singleFile ? progress : null))
            {
                // Pick the extractor from the url, not destinationFile: callers may pass a name without extension
                await Task.Run(() => Zip.UnzipZipFile(destinationFile, destinationPath, filter, stream, singleFile ? null : progress));
            }
        }
        else throw new NotSupportedException("Url must be a 7z or zip archive");
    }
    /// <summary>Downloads a file completely into memory without ever blocking a thread (for the browser, see <see cref="DownloadFileAndUnzipAsync"/>).</summary>
    public static async Task<MemoryStream> DownloadToMemoryAsync(string url, Action<long, long> progress = null)
    {
        EnsureAllowed();
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, Cancel.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var size = response.Content.Headers.ContentLength ?? -1;
        var memory = new MemoryStream(size > 0 && size < int.MaxValue ? (int)size : 0);
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(Cancel.Token).ConfigureAwait(false);
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, Cancel.Token).ConfigureAwait(false)) > 0)
            {
                memory.Write(buffer, 0, read);
                if (size > 0) progress?.Invoke(Math.Min(memory.Length, size), size);
            }
            memory.Position = 0;
            return memory;
        }
        catch
        {
            memory.Dispose();
            throw;
        }
    }

    public static async Task<long> GetFileSizeAsync(string url)
    {
        EnsureAllowed();
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await Download.Client.SendAsync(request, Cancel.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return response.Content.Headers.ContentLength ?? -1;
    }

    public static async Task<bool> FileExistsAsync(string url)
    {
        EnsureAllowed();
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await Client.SendAsync(request, Cancel.Token).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }
    public static async Task<long> DownloadFileChunkAsync(string url, long offset, long length, byte[] buffer)
    {
        if (length <= 0) return 0;
        EnsureAllowed();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, offset + length - 1);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.PartialContent) throw new InvalidDataException("Request did not return a PartialContent status code.");
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        var size = response.Content.Headers.ContentLength ?? 0;
        int totalRead = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, totalRead, (int)size - totalRead, Cancel.Token).ConfigureAwait(false)) > 0)
        {
            totalRead += read;
        }
        return size;
    }
    public static async Task<long> DownloadFileChunkAsync(string url, long offset, long length, Stream stream)
    {
        if (length <= 0) return 0;
        EnsureAllowed();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, offset + length - 1);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.PartialContent) throw new InvalidDataException("Request did not return a PartialContent status code.");
        await response.Content.CopyToAsync(stream).ConfigureAwait(false);
        return response.Content.Headers.ContentLength ?? 0;
    }

    public static async Task DownloadAndUnzip(string url, string destination)
    {
        EnsureAllowed(); // before the folder of the destination is deleted
        if (Directory.Exists(destination)) Directory.Delete(destination, true);
        await DownloadFileAndUnzipAsync(url, Path.GetTempFileName() + Path.GetExtension(url), destination);
    }

    public static async Task<string> DownloadStringAsync(string url)
    {
        EnsureAllowed();
        using var response = await Client.GetAsync(url, Cancel.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }
}
