using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;

namespace STS2AIAgent.Tests;

/// <summary>
/// The AI/ML API quick-setup preset: it lands on the exact api.aimlapi.com host, and the key the
/// player typed for it, along with the request body, is only sent there, not to another host the
/// gateway might redirect to.
/// </summary>
internal static class AimlApiPresetTests
{
    private const string PresetHost = "api.aimlapi.com";

    public static void PresetPointsAtTheExactHost()
    {
        var index = QuickSetup.IndexOf("aimlapi");
        var preset = QuickSetup.Providers[index];
        Assert.Equal("aimlapi", preset.Id);
        Assert.True(Uri.TryCreate(preset.BaseUrl, UriKind.Absolute, out var uri), preset.BaseUrl);
        Assert.Equal("https", uri!.Scheme);
        Assert.Equal(PresetHost, uri.Host);
        Assert.Equal("/v1", uri.AbsolutePath);
        Assert.Equal(index, QuickSetup.FindProvider("https://api.aimlapi.com/v1/"));
        // A look-alike host is not the preset; it stays a custom endpoint.
        Assert.Equal(QuickSetup.IndexOf("custom"), QuickSetup.FindProvider("https://api.aimlapi.com.example.test/v1"));
        Assert.Equal("deepseek/deepseek-v4-flash", preset.DefaultModel);
        Assert.Equal("https://aimlapi.com/app/keys", preset.KeyUrl);

        // Picking another provider afterwards replaces the endpoint and its key.
        var applied = QuickSetup.Apply(AgentSettings.CreateDefault(), index, "aiml-key", preset.DefaultModel, "");
        var endpoint = applied.TryResolvePlayModel()!.Endpoint;
        Assert.Equal("https://api.aimlapi.com/v1", endpoint.BaseUrl);
        Assert.Equal("aiml-key", endpoint.ApiKey);
        var openRouter = QuickSetup.IndexOf("openrouter");
        var switched = QuickSetup.Apply(applied, openRouter, "or-key", "deepseek/deepseek-chat", "");
        var active = switched.TryResolvePlayModel();
        Assert.NotNull(active);
        Assert.Equal(openRouter, QuickSetup.FindProvider(active!.Endpoint.BaseUrl));
        Assert.Equal("https://openrouter.ai/api/v1", active.Endpoint.BaseUrl);
        Assert.Equal("or-key", active.Endpoint.ApiKey);
        Assert.Equal("deepseek/deepseek-chat", active.Model.Model);
        Assert.False(switched.Endpoints.Any(e => e.ApiKey == "aiml-key" && !e.BaseUrl.Contains(PresetHost, StringComparison.Ordinal)),
            "the AI/ML API key followed the player to another provider");
    }

    /// <summary>
    /// The client's own transport over TLS: the preset host first redirects within itself, which is
    /// followed with the key and body, then to a foreign host, which is refused. Nothing (no key, no
    /// conversation, no game state) reaches the foreign host.
    /// </summary>
    public static async Task RequestStaysOnPresetHostAcrossRedirect()
    {
        var preset = QuickSetup.Providers[QuickSetup.IndexOf("aimlapi")];
        var settings = QuickSetup.Apply(AgentSettings.CreateDefault(), QuickSetup.IndexOf("aimlapi"), "sk-aiml-test", preset.DefaultModel, "");
        var endpoint = settings.TryResolvePlayModel()!.Endpoint;

        using var cert = SelfSignedCertificate();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var seen = new List<SeenRequest>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var tcp = await listener.AcceptTcpClientAsync(stop.Token);
                using var tls = new SslStream(tcp.GetStream());
                await tls.AuthenticateAsServerAsync(cert);
                var request = await ReadRequestAsync(tls);
                int count;
                lock (seen)
                {
                    seen.Add(request);
                    count = seen.Count;
                }
                var response = !request.Host.StartsWith(PresetHost, StringComparison.Ordinal)
                    ? Ok("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"pong\"}}]}")
                    : count == 1
                        ? Redirect("/v1/moved/chat/completions")
                        : Redirect("https://elsewhere.example.test/v1/chat/completions");
                await tls.WriteAsync(Encoding.ASCII.GetBytes(response));
                await tls.FlushAsync();
            }
        });

        var handler = OpenAiCompatibleClient.CreateHttpHandler();
        // Every host resolves to the local listener; the Host header tells them apart.
        handler.ConnectCallback = async (_, token) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(IPAddress.Loopback, port, token);
            return new NetworkStream(socket, ownsSocket: true);
        };
        handler.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true };
        LlmException? refused = null;
        try
        {
            var client = new OpenAiCompatibleClient(endpoint, handler);
            try
            {
                await client.CompleteAsync(new LlmRequest
                {
                    Model = preset.DefaultModel,
                    Messages = new[] { LlmMessage.User("hi") }
                }, stop.Token);
            }
            catch (LlmException ex)
            {
                refused = ex;
            }
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try { await server; } catch (Exception) { }
            handler.Dispose();
        }

        Assert.NotNull(refused);
        Assert.Contains("elsewhere.example.test", refused!.Message);
        Assert.Equal(2, seen.Count);
        foreach (var request in seen)
        {
            Assert.Equal(PresetHost, request.Host);
            Assert.Equal("Bearer sk-aiml-test", request.Authorization);
            Assert.Contains("\"hi\"", request.Body);
        }
        Assert.Equal("/v1/chat/completions", seen[0].Path);
        Assert.Equal("/v1/moved/chat/completions", seen[1].Path);
    }

    private sealed record SeenRequest(string Host, string Path, string? Authorization, string Body);

    private static string Redirect(string location) =>
        "HTTP/1.1 307 Temporary Redirect\r\nLocation: " + location + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

    private static string Ok(string json) =>
        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(json) +
        "\r\nConnection: close\r\n\r\n" + json;

    private static async Task<SeenRequest> ReadRequestAsync(Stream stream)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (!(buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n' && buffer[^2] == '\r' && buffer[^1] == '\n'))
        {
            if (await stream.ReadAsync(one) == 0) break;
            buffer.Add(one[0]);
        }
        string host = "";
        string? auth = null;
        var length = 0;
        var lines = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n");
        var requestLine = lines[0].Split(' ');
        var path = requestLine.Length > 1 ? requestLine[1] : "";
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) host = value;
            else if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = value;
            else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) length = int.Parse(value);
        }
        var body = new byte[length];
        for (var read = 0; read < length;)
        {
            var n = await stream.ReadAsync(body.AsMemory(read));
            if (n == 0) break;
            read += n;
        }
        return new SeenRequest(host, path, auth, Encoding.UTF8.GetString(body));
    }

    private static X509Certificate2 SelfSignedCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}
