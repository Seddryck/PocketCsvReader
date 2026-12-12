using System.Net;
using System.Net.Http;
using System.Text;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public class HttpSourceTests
{
    [Test]
    public async Task HttpSourceOpensOnReadAndDisposesTheStreamWhileLeavingTheClientUsable()
    {
        var uri = new Uri("https://example.com/data.csv");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Id\n1\n"));
        int requests = 0;
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri, Is.EqualTo(uri));
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (++requests == 1)
                response.Content = new StreamContent(stream);
            return Task.FromResult(response);
        }));

        var csv = new CsvReaderBuilder().WithDialect(d => d.WithHeader().WithLineTerminator("\n")).Build();
        await using (var rows = csv.ToDataReader(ReaderSource.From(From.Http(uri, http))))
        {
            Assert.That(requests, Is.Zero);
            Assert.That(await rows.ReadAsync(), Is.True);
            Assert.That(rows["Id"], Is.EqualTo("1"));
        }

        Assert.That(stream.CanRead, Is.False);
        using var next = await http.GetAsync(uri);
        Assert.That(requests, Is.EqualTo(2));
    }

    [Test]
    public async Task CancelingReadCancelsTheHttpRequest()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new StubHttpHandler((_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        }));
        var uri = new Uri("https://example.com/data.csv");
        await using var rows = new CsvReader().ToDataReader(ReaderSource.From(From.Http(uri, http)));

        var read = rows.ReadAsync(cancellation.Token);
        var timeout = TimeSpan.FromSeconds(5);
        await started.Task.WaitAsync(timeout);
        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => read.WaitAsync(timeout));
    }

    private sealed class StubHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
