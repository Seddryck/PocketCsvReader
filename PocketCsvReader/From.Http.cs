using System.Net.Http;

namespace PocketCsvReader;

public static partial class From
{
    private static readonly HttpClient SharedHttpClient = new();

    /// <summary>Returns a factory that opens an HTTP or HTTPS response body as a stream.</summary>
    /// <param name="uri">The resource URI. Relative URIs require a client with a base address.</param>
    /// <param name="client">The caller-owned client. When omitted, a shared client is used.</param>
    /// <returns>A factory that sends a GET request when invoked and transfers ownership of the stream to the caller.</returns>
    public static Func<CancellationToken, ValueTask<Stream>> Http(Uri uri, HttpClient? client = null)
    {
        ArgumentNullException.ThrowIfNull(uri);
        HttpClient http = client ?? SharedHttpClient;
        return token => new ValueTask<Stream>(http.GetStreamAsync(uri, token));
    }
}
