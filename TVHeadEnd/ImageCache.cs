using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;
using TVHeadEnd.Helper;

namespace TVHeadEnd
{
    /// <summary>
    /// Downloads images served by TVHeadend and keeps them on local disk.
    /// </summary>
    /// <remarks>
    /// TVHeadend's imagecache needs the same credentials as the API, usually with Digest
    /// authentication. Jellyfin fetches remote images without any credentials (it ignores
    /// user:password in a URL), so the plugin downloads them itself and hands Jellyfin a local
    /// file path. The file name contains a hash of the content: a changed image gets a new path,
    /// which makes Jellyfin pick it up on the next guide refresh.
    /// </remarks>
    public sealed class ImageCache : IDisposable
    {
        private const int MaxImageBytes = 10 * 1024 * 1024;

        private static readonly TimeSpan _maxAge = TimeSpan.FromHours(20);
        private static readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(15);

        private readonly ILogger<ImageCache> _logger;
        private readonly string _directory;
        private readonly HttpMessageHandler? _testHandler;
        private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _pending = new(StringComparer.Ordinal);
        private readonly object _clientLock = new object();

        private HttpClient? _client;

        /// <summary>
        /// Initializes a new instance of the <see cref="ImageCache"/> class in Jellyfin's data folder.
        /// </summary>
        /// <param name="logger">The logger.</param>
        /// <param name="applicationPaths">Jellyfin's application paths.</param>
        public ImageCache(ILogger<ImageCache> logger, IApplicationPaths applicationPaths)
            : this(logger, Path.Combine(applicationPaths.DataPath, "tvheadend", "images"), null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ImageCache"/> class.
        /// </summary>
        /// <param name="logger">The logger.</param>
        /// <param name="directory">The folder the images are stored in.</param>
        /// <param name="handler">An HTTP handler to use instead of the default one (tests).</param>
        public ImageCache(ILogger<ImageCache> logger, string directory, HttpMessageHandler? handler)
        {
            _logger = logger;
            _directory = directory;
            _testHandler = handler;
        }

        /// <summary>
        /// Returns the local path of the image at <paramref name="uri"/>, downloading it when the
        /// cached copy is missing or older than about a day.
        /// </summary>
        /// <param name="uri">The image URL, without credentials.</param>
        /// <param name="credential">The TVHeadend credentials.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The local file path, or <c>null</c> when the image could not be fetched and no older copy exists.</returns>
        public Task<string?> GetLocalPathAsync(Uri uri, NetworkCredential credential, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(uri);
            ArgumentNullException.ThrowIfNull(credential);

            string key = Hash(Encoding.UTF8.GetBytes(uri.AbsoluteUri), 16);
            var lazy = _pending.GetOrAdd(key, k => new Lazy<Task<string?>>(() => FetchAsync(k, uri, credential, cancellationToken)));
            return lazy.Value.ContinueWith(
                t =>
                {
                    _pending.TryRemove(new System.Collections.Generic.KeyValuePair<string, Lazy<Task<string?>>>(key, lazy));
                    return t;
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default).Unwrap();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_clientLock)
            {
                _client?.Dispose();
                _client = null;
            }
        }

        private static string Hash(byte[] data, int length)
        {
            return Convert.ToHexString(SHA256.HashData(data))[..length].ToLowerInvariant();
        }

        /// <summary>
        /// Picks the file extension from the image data itself.
        /// </summary>
        /// <remarks>
        /// Only raster formats recognised by their magic bytes are accepted, whatever the server
        /// claims in Content-Type: the files are served from Jellyfin's origin, so an SVG (which can
        /// carry script) or a mislabelled HTML page must never be stored.
        /// </remarks>
        private static string ExtensionFor(byte[] data)
        {
            if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
                && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            {
                return ".png";
            }

            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            {
                return ".jpg";
            }

            if (data.Length >= 6 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8')
            {
                return ".gif";
            }

            if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
                && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
            {
                return ".webp";
            }

            if (data.Length >= 14 && data[0] == 'B' && data[1] == 'M')
            {
                return ".bmp";
            }

            return string.Empty;
        }

        private string? FindCached(string key)
        {
            if (!Directory.Exists(_directory))
            {
                return null;
            }

            return Directory.EnumerateFiles(_directory, key + "-*")
                .Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }

        private HttpClient GetClient()
        {
            lock (_clientLock)
            {
                // No Credentials on the handler: its Digest support cannot parse TVHeadend's
                // challenge, so SendAuthenticatedAsync answers 401 responses itself.
                _client ??= new HttpClient(
                    _testHandler ?? new SocketsHttpHandler
                    {
                        ConnectTimeout = TimeSpan.FromSeconds(10),
                        AllowAutoRedirect = false,
                    },
                    _testHandler is null)
                {
                    Timeout = _requestTimeout,
                    MaxResponseContentBufferSize = MaxImageBytes
                };
                return _client;
            }
        }

        private async Task<HttpResponseMessage> SendAuthenticatedAsync(Uri uri, NetworkCredential credential, CancellationToken cancellationToken)
        {
            var client = GetClient();
            var response = await client.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                return response;
            }

            var authorization = HttpAuthentication.Answer(response.Headers.WwwAuthenticate, credential, "GET", uri);
            if (authorization is null)
            {
                return response;
            }

            response.Dispose();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = authorization;
            return await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        private async Task<string?> FetchAsync(string key, Uri uri, NetworkCredential credential, CancellationToken cancellationToken)
        {
            string? cached = FindCached(key);
            if (cached != null && DateTime.UtcNow - File.GetLastWriteTimeUtc(cached) < _maxAge)
            {
                return cached;
            }

            try
            {
                using var response = await SendAuthenticatedAsync(uri, credential, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "[TVHclient] ImageCache: {Url} returned {Status}{Fallback}",
                        uri,
                        (int)response.StatusCode,
                        cached is null ? string.Empty : ", keeping the cached copy");
                    return cached;
                }

                byte[] data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                string extension = ExtensionFor(data);
                if (data.Length == 0 || extension.Length == 0)
                {
                    _logger.LogWarning(
                        "[TVHclient] ImageCache: {Url} did not return an image ({Type}, {Length} bytes)",
                        uri,
                        response.Content.Headers.ContentType?.MediaType,
                        data.Length);
                    return cached;
                }

                string path = Path.Combine(_directory, key + "-" + Hash(data, 8) + extension);
                if (string.Equals(path, cached, StringComparison.Ordinal))
                {
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                    return path;
                }

                Directory.CreateDirectory(_directory);
                string temp = path + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
                await File.WriteAllBytesAsync(temp, data, cancellationToken).ConfigureAwait(false);
                File.Move(temp, path, true);

                if (cached != null)
                {
                    // The new path reaches Jellyfin in the same refresh, so the old file is no longer used.
                    TryDelete(cached);
                }

                return path;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // A missing logo must never fail the guide refresh.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogWarning(
                    "[TVHclient] ImageCache: cannot fetch {Url}: {Message}{Fallback}",
                    uri,
                    ex.Message,
                    cached is null ? string.Empty : ", keeping the cached copy");
                return cached;
            }
        }

        private void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException ex)
            {
                _logger.LogDebug(ex, "[TVHclient] ImageCache: cannot delete {Path}", path);
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogDebug(ex, "[TVHclient] ImageCache: cannot delete {Path}", path);
            }
        }
    }
}
