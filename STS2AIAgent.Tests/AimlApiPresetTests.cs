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
/// player typed for it is only sent there, not to another host the gateway might redirect to.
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
        var switched = QuickSetup.Apply(applied, QuickSetup.IndexOf("openrouter"), "or-key", "deepseek/deepseek-chat", "");
        Assert.False(switched.Endpoints.Any(e => e.ApiKey == "aiml-key" && !e.BaseUrl.Contains(PresetHost, StringComparison.Ordinal)),
            "the AI/ML API key followed the player to another provider");
    }

    /// <summary>
    /// Real <see cref="SocketsHttpHandler"/> over TLS: the preset host answers with a redirect to a
    /// foreign host. The key reaches api.aimlapi.com and is not replayed to the redirect target.
    /// </summary>
    public static async Task KeyStaysOnPresetHostAcrossRedirect()
    {
        var preset = QuickSetup.Providers[QuickSetup.IndexOf("aimlapi")];
        var settings = QuickSetup.Apply(AgentSettings.CreateDefault(), QuickSetup.IndexOf("aimlapi"), "sk-aiml-test", preset.DefaultModel, "");
        var endpoint = settings.TryResolvePlayModel()!.Endpoint;

        using var cert = SelfSignedCertificate();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var seen = new List<(string Host, string? Authorization)>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                using var tcp = await listener.AcceptTcpClientAsync(stop.Token);
                using var tls = new SslStream(tcp.GetStream());
                await tls.AuthenticateAsServerAsync(cert);
                var (host, auth) = await ReadRequestAsync(tls);
                lock (seen) seen.Add((host, auth));
                var response = host.StartsWith(PresetHost, StringComparison.Ordinal)
                    ? "HTTP/1.1 307 Temporary Redirect\r\nLocation: https://elsewhere.example.test/v1/chat/completions\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : Ok("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"pong\"}}]}");
                await tls.WriteAsync(Encoding.ASCII.GetBytes(response));
                await tls.FlushAsync();
            }
        });

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            // Every host resolves to the local listener; the Host header tells them apart.
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(IPAddress.Loopback, port, token);
                return new NetworkStream(socket, ownsSocket: true);
            },
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true }
        };
        try
        {
            var client = new OpenAiCompatibleClient(endpoint, handler);
            await client.CompleteAsync(new LlmRequest
            {
                Model = preset.DefaultModel,
                Messages = new[] { LlmMessage.User("hi") }
            }, stop.Token);
            await server;
        }
        finally
        {
            listener.Stop();
            handler.Dispose();
        }

        Assert.Equal(2, seen.Count);
        Assert.Equal(PresetHost, seen[0].Host);
        Assert.Equal("Bearer sk-aiml-test", seen[0].Authorization);
        Assert.Equal("elsewhere.example.test", seen[1].Host);
        Assert.Null(seen[1].Authorization);
    }

    private static string Ok(string json) =>
        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(json) +
        "\r\nConnection: close\r\n\r\n" + json;

    private static async Task<(string Host, string? Authorization)> ReadRequestAsync(Stream stream)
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
        foreach (var line in Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n"))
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
        return (host, auth);
    }

    private static X509Certificate2 SelfSignedCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}
