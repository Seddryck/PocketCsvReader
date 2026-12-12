using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public class TransportSourceTests
{
    [Test]
    public async Task TcpConnectsOnReadAndReaderDisposalClosesTheConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = TcpListener.Create(0);
        listener.Start();
        var source = ReaderSource.From(From.Tcp("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port));
        await using var rows = OpenRows(source);
        Assert.That(listener.Pending(), Is.False);

        var read = rows.ReadAsync(token);
        using var peer = await listener.AcceptSocketAsync(token);
        await using var writer = new NetworkStream(peer, ownsSocket: false);
        await writer.WriteAsync("Id\n42\n"u8.ToArray(), token);
        peer.Shutdown(SocketShutdown.Send);
        Assert.That(await read, Is.True);
        Assert.That(rows["Id"], Is.EqualTo("42"));

        await rows.DisposeAsync();
        Assert.That(await peer.ReceiveAsync(new byte[1].AsMemory(), SocketFlags.None, token), Is.Zero);
    }

    [Test]
    public async Task NamedPipeConnectsOnReadAndParsesToEndOfStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var name = $"pocketcsvreader-{Guid.NewGuid():N}";
        await using var rows = OpenRows(ReaderSource.From(From.NamedPipe(name)));
        Task<bool> read;
        await using (var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous))
        {
            var connected = server.WaitForConnectionAsync(token);
            Assert.That(connected.IsCompleted, Is.False);
            read = rows.ReadAsync(token);
            await connected;
            await server.WriteAsync("Id\n7\n"u8.ToArray(), token);
        }

        Assert.That(await read, Is.True);
        Assert.That(rows["Id"], Is.EqualTo("7"));
        Assert.That(await rows.ReadAsync(token), Is.False);
    }

    [Test]
    public async Task NamedPipeConnectionCanBeCanceled()
    {
        using var cancellation = new CancellationTokenSource();
        var open = From.NamedPipe($"pocketcsvreader-{Guid.NewGuid():N}");
        var pending = open(cancellation.Token).AsTask();
        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public async Task TlsRejectsAnUntrustedServerCertificate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = TcpListener.Create(0);
        listener.Start();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=loopback", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        // Schannel needs a private key backed by the user key store for the server handshake.
        var pkcs12 = selfSigned.Export(X509ContentType.Pkcs12);
#if NET10_0_OR_GREATER
        using var certificate = X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.UserKeySet);
#else
#pragma warning disable SYSLIB0057 // On .NET 9 the BCL and Microsoft.Bcl.Cryptography both expose X509CertificateLoader.
        using var certificate = new X509Certificate2(pkcs12, (string?)null, X509KeyStorageFlags.UserKeySet);
#pragma warning restore SYSLIB0057
#endif

        await using var rows = OpenRows(ReaderSource.From(From.Tls("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)));
        var read = rows.ReadAsync(token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        await using var server = new SslStream(peer.GetStream());
        var handshake = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate
        }, token);

        try
        {
            await Assert.CatchAsync<AuthenticationException>(() => read);
        }
        finally
        {
            try { await handshake; }
            catch (AuthenticationException) { }
            catch (IOException) { }
        }
    }

    [Test]
    public async Task CancelingTlsHandshakeClosesTheConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var listener = TcpListener.Create(0);
        listener.Start();
        await using var rows = OpenRows(ReaderSource.From(From.Tls("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)));
        var read = rows.ReadAsync(cancellation.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        await using var connection = peer.GetStream();
        var buffer = new byte[4096];
        Assert.That(await connection.ReadAsync(buffer, timeout.Token), Is.GreaterThan(0));

        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => read.WaitAsync(timeout.Token));
        await connection.CopyToAsync(Stream.Null, timeout.Token);
    }

    private static CsvBatchDataReader OpenRows(ReaderSource source)
        => new CsvReaderBuilder().WithDialect(d => d.WithHeader().WithLineTerminator("\n")).Build().ToDataReader(source);
}
