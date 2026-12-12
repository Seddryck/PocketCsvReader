using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace PocketCsvReader;

public static partial class From
{
    /// <summary>Returns a factory that opens a TCP connection for reading.</summary>
    public static Func<CancellationToken, ValueTask<Stream>> Tcp(string host, int port)
    {
        ValidateEndpoint(host, port);
        return token => OpenTcpAsync(host, port, token);
    }

    /// <summary>Returns a factory that opens a TCP connection and authenticates a TLS stream for the host.</summary>
    public static Func<CancellationToken, ValueTask<Stream>> Tls(string host, int port)
    {
        ValidateEndpoint(host, port);
        return async token =>
        {
            Stream connection = await OpenTcpAsync(host, port, token).ConfigureAwait(false);
            SslStream? tls = null;
            try
            {
                tls = new SslStream(connection);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, token)
                    .ConfigureAwait(false);
                return tls;
            }
            catch
            {
                ((Stream?)tls ?? connection).Dispose();
                throw;
            }
        };
    }

    /// <summary>Returns a factory that opens a named pipe for reading.</summary>
    /// <param name="pipeName">The name of the pipe.</param>
    /// <param name="serverName">The server hosting the pipe. A dot selects the local machine. Remote pipes require Windows.</param>
    public static Func<CancellationToken, ValueTask<Stream>> NamedPipe(string pipeName, string serverName = ".")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        return async token =>
        {
            var pipe = new NamedPipeClientStream(serverName, pipeName, PipeDirection.In, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(token).ConfigureAwait(false);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        };
    }

    private static void ValidateEndpoint(string host, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort);
    }

    private static async ValueTask<Stream> OpenTcpAsync(string host, int port, CancellationToken token)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(host, port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
