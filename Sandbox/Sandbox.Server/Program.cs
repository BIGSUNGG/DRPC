using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Communication.Network.RUDP;   // RudpTlsOptions — certificate fingerprint output
using DRPC.Shared.Network;
using Sandbox.Contracts;
using Sandbox.Server;

const string ConnectionKey = "sandbox-key";

// --tls: create a self-signed certificate and encrypt packets with DTLS 1.2. Clients pin-verify the server using the printed fingerprint.
bool tls = args.Contains("--tls");

// --port <n>: the listener port. Default 9050. Sandbox/mixed-version-check.sh passes a free port so two cases can run
// back to back without waiting for a fixed socket to be released.
int port = PortArgument(args);

var serverOptions = new RpcEndpointOptions { ConnectionKey = ConnectionKey };
if (tls)
{
    X509Certificate2 certificate = CreateSelfSignedCertificate();
    serverOptions.ServerCertificate = certificate;
    Console.WriteLine($"[server] DTLS 1.2 ON — certificate fingerprint (SHA-256): {RudpTlsOptions.GetSha256Fingerprint(certificate.Export(X509ContentType.Cert))}");
    Console.WriteLine("[server] Run the client: dotnet run --project Sandbox/Sandbox.Client -- --tls <fingerprint>");
}

await using var handle = await GameServerHub.ListenAsync(port, serverOptions, async hub =>
{
    Console.WriteLine("[server] client connected — server starts calling back into the client");

    var step = "EchoSum";
    try
    {
        // Outgoing stubs of the client contract (IGameClientProcedures): simply await them.
        float sum = await hub.EchoSumAsync(new List<float> { 1.5f, 2.25f, 4f });
        Console.WriteLine($"[server] EchoSum -> {sum}");

        step = "CountConfig";
        int count = await hub.CountConfigAsync("arena", new[] { 1, 2, 3 });
        Console.WriteLine($"[server] CountConfig -> {count}");

        // OneWay is sent without waiting for a response.
        step = "NotifyScore";
        await hub.NotifyScoreAsync(new ScoreBoard
        {
            Map = "arena",
            Lines = { new ScoreLine { PlayerId = 7, Score = 42 } },
        });
        Console.WriteLine("[server] NotifyScore(one-way) sent");
    }
    catch (Exception exception)
    {
        // A reverse call that fails used to leave no line at all, so the harness log could not say which call broke.
        Console.WriteLine($"[server] {step} failed: {exception.GetType().Name}: {exception.Message}");
    }
});

Console.WriteLine($"[server] RUDP listener running (127.0.0.1:{port}, key={ConnectionKey}{(tls ? ", DTLS ON" : "")})");
Console.WriteLine("[server] Press ENTER to stop.");
if (Console.IsInputRedirected)
{
    // Harness/CI launch (stdin at EOF at once): a ReadLine would stop the demo before a client can connect, and the
    // harness would need a sleep process just to hold stdin open. Stay up until the harness kills us instead.
    System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
}
else
{
    Console.ReadLine();
}

static int PortArgument(string[] args)
{
    int index = Array.IndexOf(args, "--port");
    if (index < 0)
    {
        return 9050;
    }

    int port = 0;
    if (index + 1 >= args.Length || !int.TryParse(args[index + 1], out port) || port is < 1 or > 65535)
    {
        Console.Error.WriteLine("[server] --port needs a value between 1 and 65535.");
        Environment.Exit(2);
    }

    return port;
}

static X509Certificate2 CreateSelfSignedCertificate()
{
    using RSA rsa = RSA.Create(2048);
    CertificateRequest request = new("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
        new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
    using X509Certificate2 ephemeral = request.CreateSelfSigned(
        DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
    // Re-import as PFX so the private key works regardless of the platform key store (same pattern as the tests and Communication).
    return X509CertificateLoader.LoadPkcs12(
        ephemeral.Export(X509ContentType.Pfx),
        password: null,
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
}
