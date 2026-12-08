using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using TVHeadEnd.Configuration;
using Xunit;

namespace TVHeadEnd.Tests;

public sealed class ImageCacheTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private static readonly byte[] OtherPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 4, 5, 6];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tvh-image-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    [Fact]
    public async Task DownloadsWithDigestAuthentication()
    {
        using var server = new DigestServer("user", "secret", Png);
        using var cache = new ImageCache(NullLogger<ImageCache>.Instance, _directory, new SocketsHttpHandler());

        var path = await cache.GetLocalPathAsync(new Uri($"http://127.0.0.1:{server.Port}/imagecache/5"), new NetworkCredential("user", "secret"), CancellationToken.None);

        Assert.NotNull(path);
        Assert.EndsWith(".png", path, StringComparison.Ordinal);
        Assert.Equal(Png, await File.ReadAllBytesAsync(path));
        Assert.True(server.Authenticated);
    }

    [Fact]
    public async Task WrongPasswordYieldsNoImage()
    {
        using var server = new DigestServer("user", "secret", Png);
        using var cache = new ImageCache(NullLogger<ImageCache>.Instance, _directory, new SocketsHttpHandler());

        var path = await cache.GetLocalPathAsync(new Uri($"http://127.0.0.1:{server.Port}/imagecache/5"), new NetworkCredential("user", "wrong"), CancellationToken.None);

        Assert.Null(path);
        Assert.False(Directory.Exists(_directory) && Directory.EnumerateFiles(_directory).Any());
    }

    [Fact]
    public async Task AnswersBasicChallenge()
    {
        var handler = new StubHandler(Png, "image/png") { BasicCredentials = "user:secret" };
        using var cache = new ImageCache(NullLogger<ImageCache>.Instance, _directory, handler);

        var path = await cache.GetLocalPathAsync(new Uri("http://tvh:9981/imagecache/1"), new NetworkCredential("user", "secret"), CancellationToken.None);

        Assert.NotNull(path);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task ChangedContentGetsNewPathAndOldFileIsRemoved()
    {
        var handler = new StubHandler(Png, "image/png");
        using var cache = new ImageCache(NullLogger<ImageCache>.Instance, _directory, handler);
        var uri = new Uri("http://tvh:9981/imagecache/1");
        var first = await cache.GetLocalPathAsync(uri, new NetworkCredential("u", "p"), CancellationToken.None);

        handler.Body = OtherPng;
        var second = await cache.GetLocalPathAsync(uri, new NetworkCredential("u", "p"), CancellationToken.None);

        Assert.NotEqual(first, second);
        Assert.False(File.Exists(first));
        Assert.Equal(OtherPng, await File.ReadAllBytesAsync(second!));
    }

    [Fact]
    public async Task StaleCopyIsKeptWhenServerFails()
    {
        var handler = new StubHandler(Png, "image/png");
        using var cache = new ImageCache(NullLogger<ImageCache>.Instance, _directory, handler);
        var uri = new Uri("http://tvh:9981/imagecache/1");
        var first = await cache.GetLocalPathAsync(uri, new NetworkCredential("u", "p"), CancellationToken.None);

        handler.Status = HttpStatusCode.ServiceUnavailable;
        var second = await cache.GetLocalPathAsync(uri, new NetworkCredential("u", "p"), CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task ImageTypeIsSniffedWhenContentTypeIsGeneric()
    {
        using var cache = new ImageCache(NullLogger<ImageCache>.Instance, _directory, new StubHandler(Png, "application/octet-stream"));
        var path = await cache.GetLocalPathAsync(new Uri("http://tvh:9981/imagecache/1"), new NetworkCredential("u", "p"), CancellationToken.None);
        Assert.EndsWith(".png", path, StringComparison.Ordinal);

        using var svg = new ImageCache(NullLogger<ImageCache>.Instance, _directory, new StubHandler("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray(), "image/svg+xml"));
        Assert.Null(await svg.GetLocalPathAsync(new Uri("http://tvh:9981/imagecache/3"), new NetworkCredential("u", "p"), CancellationToken.None));

        using var mislabelled = new ImageCache(NullLogger<ImageCache>.Instance, _directory, new StubHandler("<html>"u8.ToArray(), "image/png"));
        Assert.Null(await mislabelled.GetLocalPathAsync(new Uri("http://tvh:9981/imagecache/4"), new NetworkCredential("u", "p"), CancellationToken.None));

        using var html = new ImageCache(NullLogger<ImageCache>.Instance, _directory, new StubHandler("<html>"u8.ToArray(), "text/html"));
        Assert.Null(await html.GetLocalPathAsync(new Uri("http://tvh:9981/imagecache/2"), new NetworkCredential("u", "p"), CancellationToken.None));
    }

    [Theory]
    [InlineData("imagecache/67", "http://tvh.local:9981/tvh/imagecache/67")]
    [InlineData("/imagecache/67", "http://tvh.local:9981/tvh/imagecache/67")]
    [InlineData("http://user:pass@tvh.local:9981/tvh/imagecache/67", "http://tvh.local:9981/tvh/imagecache/67")]
    public void ServerImagesResolveToTheServerWithoutCredentials(string image, string expected)
    {
        using var handler = ConfiguredHandler();
        Assert.True(handler.TryGetServerImageUri(image, out var uri));
        Assert.Equal(expected, uri!.AbsoluteUri);
        Assert.Equal(string.Empty, uri.UserInfo);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://logos.example.com/ct1.png")]
    [InlineData("http://tvh.local:8080/imagecache/67")]
    [InlineData("api/dvr/entry/remove?uuid=1")]
    [InlineData("/api/serverinfo")]
    [InlineData("imagecache/67?x=1")]
    [InlineData("imagecache/../api/serverinfo")]
    [InlineData("http://tvh.local:9981/api/serverinfo")]
    [InlineData("http://tvh.local:9981/tvh/imagecache/abc")]
    public void OtherImagesAreNotServerImages(string? image)
    {
        using var handler = ConfiguredHandler();
        Assert.False(handler.TryGetServerImageUri(image, out _));
    }

    private static HTSConnectionHandler ConfiguredHandler()
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        // HTSP on a closed port: these tests only need the configuration.
        var config = new PluginConfiguration { TVH_ServerName = "tvh.local", HTTP_Port = 9981, HTSP_Port = 1, Username = "user", Password = "password" };
        for (Type? type = typeof(Plugin); type != null; type = type.BaseType)
        {
            foreach (var field in type.GetFields(Fields | BindingFlags.DeclaredOnly))
            {
                if (field.FieldType == typeof(PluginConfiguration))
                {
                    field.SetValue(plugin, config);
                }
            }
        }

        typeof(Plugin).GetField("<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, plugin);
        var handler = new HTSConnectionHandler(NullLoggerFactory.Instance);
        handler.GetType().GetField("_webRoot", Fields)!.SetValue(handler, "/tvh");
        handler.GetType().GetField("_configured", Fields)!.SetValue(handler, true);
        handler.GetType().GetField("_tvhServerName", Fields)!.SetValue(handler, "tvh.local");
        handler.GetType().GetField("_httpPort", Fields)!.SetValue(handler, 9981);
        return handler;
    }

    private sealed class StubHandler(byte[] body, string type) : HttpMessageHandler
    {
        public byte[] Body { get; set; } = body;

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public int Requests { get; private set; }

        public string? BasicCredentials { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (BasicCredentials != null && request.Headers.Authorization?.Parameter != Convert.ToBase64String(Encoding.UTF8.GetBytes(BasicCredentials)))
            {
                var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                challenge.Headers.WwwAuthenticate.ParseAdd("Basic realm=\"tvheadend\"");
                return Task.FromResult(challenge);
            }

            var response = new HttpResponseMessage(Status) { Content = new ByteArrayContent(Body) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// A minimal HTTP server that, like TVHeadend in Digest mode, answers 401 with a Digest
    /// challenge and serves the image only for a correct Digest response. The challenge is
    /// formatted the way TVHeadend 4.3 sends it: qop is not quoted, which .NET's own Digest
    /// support rejects.
    /// </summary>
    private sealed class DigestServer : IDisposable
    {
        private const string Realm = "tvheadend";
        private const string Nonce = "jEsHpf1Fwh+P2H/MiPl2oxS6y+wfCoVzdHM3fRrItKg=";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _user;
        private readonly string _password;
        private readonly byte[] _body;

        public DigestServer(string user, string password, byte[] body)
        {
            _user = user;
            _password = password;
            _body = body;
            _listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public bool Authenticated { get; private set; }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }

        private static string Md5(string value) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(() => Serve(client));
            }
        }

        private async Task Serve(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII);
                while (true)
                {
                    var requestLine = await reader.ReadLineAsync();
                    if (string.IsNullOrEmpty(requestLine))
                    {
                        return;
                    }

                    var method = requestLine.Split(' ')[0];
                    var path = requestLine.Split(' ')[1];
                    string? authorization = null;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                        {
                            authorization = line["Authorization:".Length..].Trim();
                        }
                    }

                    byte[] response;
                    if (authorization != null && Valid(authorization, method, path))
                    {
                        Authenticated = true;
                        response = [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {_body.Length}\r\n\r\n"), .. _body];
                    }
                    else
                    {
                        response = Encoding.ASCII.GetBytes($"HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Digest realm=\"{Realm}\", qop=auth, nonce=\"{Nonce}\", opaque=\"onwOrKR3+EPA3D0V=\"\r\nContent-Length: 0\r\n\r\n");
                    }

                    await stream.WriteAsync(response);
                }
            }
        }

        private bool Valid(string authorization, string method, string path)
        {
            if (!authorization.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var fields = Regex.Matches(authorization, "(\\w+)=(?:\"([^\"]*)\"|([^,\\s]*))")
                .ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => m.Groups[2].Success && m.Groups[2].Length > 0 ? m.Groups[2].Value : m.Groups[3].Value);
            if (fields.GetValueOrDefault("username") != _user || fields.GetValueOrDefault("uri") != path)
            {
                return false;
            }

            var ha1 = Md5($"{_user}:{Realm}:{_password}");
            var ha2 = Md5($"{method}:{path}");
            var expected = Md5($"{ha1}:{Nonce}:{fields.GetValueOrDefault("nc")}:{fields.GetValueOrDefault("cnonce")}:auth:{ha2}");
            return fields.GetValueOrDefault("response") == expected;
        }
    }
}
