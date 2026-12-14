using System.Net;
using System.Net.Sockets;
using System.Text;
using ErpConnect.Connectors.Sdk;
using Record = ErpConnect.Connectors.Sdk.Record;

namespace ErpConnect.Connectors.Tests;

/// <summary>
/// Red team des connecteurs d'API web : réponses sans taille annoncée (transfert « chunked ») qui ne s'arrêtent pas, et valeurs
/// de chemin qui remontent l'arborescence. Serveur TCP brut : on contrôle exactement ce qui est envoyé.
/// </summary>
[Collection(MemoryMeasurementCollection.Name)]
public class RestRedTeamTests
{
    /// <summary>Serveur qui répond à chaque requête par un en-tête « chunked » puis <paramref name="prefix"/> et un motif répété jusqu'à <paramref name="total"/> octets.</summary>
    private sealed class EndlessServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public EndlessServer(string prefix, string repeated, long total)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                    {
                        return;
                    }

                    _ = Task.Run(() => ServeAsync(client, prefix, repeated, total));
                }
            });
        }

        public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        private static async Task ServeAsync(TcpClient client, string prefix, string repeated, long total)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var head = new StringBuilder();
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var n = await stream.ReadAsync(buffer);
                        if (n == 0)
                        {
                            return;
                        }

                        head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"));
                    var chunk = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(repeated, Math.Max(1, 65536 / repeated.Length))));
                    await WriteChunkAsync(stream, Encoding.UTF8.GetBytes(prefix));
                    for (long sent = 0; sent < total; sent += chunk.Length)
                    {
                        await WriteChunkAsync(stream, chunk);
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"));
                }
                catch (IOException)
                {
                    // Le client a coupé : c'est ce qu'on attend de lui.
                }
            }
        }

        private static async Task WriteChunkAsync(NetworkStream stream, byte[] data)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"{data.Length:X}\r\n"));
            await stream.WriteAsync(data);
            await stream.WriteAsync("\r\n"u8.ToArray());
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }

    [Fact]
    public async Task An_endless_page_without_content_length_is_cut_at_64_MiB()
    {
        using var server = new EndlessServer("[", "{\"id\":1,\"nom\":\"xxxxxxxxxxxxxxxxxxxx\"},", 200L * 1024 * 1024);
        var settings = new ConnectorSettings(new Dictionary<string, string?> { ["baseUrl"] = server.BaseUrl, ["allowHttp"] = "true", ["maxRetries"] = "0" });
        await using var reader = new RestConnector().CreateReader(settings, new ReadRequest("/articles", 1000, new Dictionary<string, string>()));

        var ex = await Should.ThrowAsync<ConnectorException>(async () =>
        {
            await foreach (var _ in reader.ReadAsync(null, CancellationToken.None))
            {
            }
        });
        ex.Kind.ShouldBe(ErrorKind.Permanent);
        ex.Message.ShouldContain("64 Mio");
    }

    [Fact]
    public async Task An_endless_oauth2_token_response_is_cut_at_1_MiB()
    {
        using var token = new EndlessServer("{\"access_token\":\"", "a", 50L * 1024 * 1024);
        var settings = new ConnectorSettings(
            new Dictionary<string, string?>
            {
                ["baseUrl"] = "http://127.0.0.1:9/", ["allowHttp"] = "true", ["maxRetries"] = "0", ["auth"] = "oauth2",
                ["tokenUrl"] = token.BaseUrl + "token", ["clientId"] = "client",
            },
            new Dictionary<string, string> { ["clientSecret"] = Guid.NewGuid().ToString("N") });
        await using var reader = new RestConnector().CreateReader(settings, new ReadRequest("/a", 10, new Dictionary<string, string>()));

        var ex = await Should.ThrowAsync<ConnectorException>(async () =>
        {
            await foreach (var _ in reader.ReadAsync(null, CancellationToken.None))
            {
            }
        });
        ex.Message.ShouldContain("1 Mio");
    }

    [Fact]
    public async Task The_bounded_stream_counts_every_way_of_reading()
    {
        var data = new byte[1000];
        await using (var s = new BoundedReadStream(new MemoryStream(data), 1000, "Réponse"))
        {
            (await new StreamReader(s).ReadToEndAsync()).Length.ShouldBe(1000); // exactement au plafond : accepté
        }

        using var over = new BoundedReadStream(new MemoryStream(new byte[1001]), 1000, "Réponse");
        Should.Throw<ConnectorException>(() => over.CopyTo(Stream.Null)).Message.ShouldContain("Réponse supérieure");
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    public async Task A_path_value_cannot_climb_the_url(string code)
    {
        using var server = new TestHttpServer((_, _) => (200, "{}", null));
        var settings = new ConnectorSettings(new Dictionary<string, string?> { ["baseUrl"] = server.BaseUrl + "api/", ["allowHttp"] = "true", ["maxRetries"] = "0" });
        await using var writer = new RestConnector().CreateWriter(settings, new WriteRequest("/clients/{code}/adresse", Options: new Dictionary<string, string> { ["method"] = "PUT" }));
        var record = new Record();
        record.Set("code", code);
        record.Set("ville", "Lille");

        var result = await writer.WriteBatchAsync([record], CancellationToken.None);

        result.Outcomes.Single().Success.ShouldBeFalse();
        server.RequestCount.ShouldBe(0); // rien n'est parti vers une autre ressource
    }
}
