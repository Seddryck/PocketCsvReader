using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Azure;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using Moq;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.ObjectStorage.Testing;

public class ObjectStorageFileTests
{
    private const string Bucket = "analytics";
    private const string Path = "exports/2026/orders + archive.csv";

    [TestCase(true)]
    [TestCase(false)]
    public async Task S3LazilyDownloadsTheExactObjectAndDisposesItsResponse(bool readToEnd)
    {
        using var cancellation = new CancellationTokenSource();
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("Id\n42\n"));
        var response = new GetObjectResponse { ResponseStream = content };
        client.Setup(c => c.GetObjectAsync(Bucket, Path, cancellation.Token)).ReturnsAsync(response);

        var source = ObjectStorageSource.File(client.Object, Bucket, Path);
        await using (var rows = OpenRows(source))
        {
            client.VerifyNoOtherCalls();
            Assert.That(await rows.ReadAsync(cancellation.Token), Is.True);
            Assert.That(rows["Id"], Is.EqualTo("42"));
            Assert.That(content.CanRead, Is.True);
            if (readToEnd)
            {
                Assert.That(await rows.ReadAsync(cancellation.Token), Is.False);
                Assert.That(content.CanRead, Is.False);
            }
        }

        Assert.That(content.CanRead, Is.False);
        Assert.That(response.ResponseStream, Is.Null);
        client.Verify(c => c.GetObjectAsync(Bucket, Path, cancellation.Token), Times.Once);
        client.VerifyNoOtherCalls();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AdlsLazilyDownloadsTheExactFileAndDisposesItsResponse(bool readToEnd)
    {
        using var cancellation = new CancellationTokenSource();
        var client = new Mock<DataLakeFileSystemClient>(MockBehavior.Strict);
        var file = new Mock<DataLakeFileClient>(MockBehavior.Strict);
        var rawResponse = new Mock<Response>(MockBehavior.Strict);
        rawResponse.Setup(r => r.Dispose());
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("Id\n7\n"));
        var result = DataLakeModelFactory.DataLakeFileReadStreamingResult(content, null!);
        client.Setup(c => c.GetFileClient(Path)).Returns(file.Object);
        file.Setup(c => c.ReadStreamingAsync(cancellation.Token))
            .ReturnsAsync(Response.FromValue(result, rawResponse.Object));

        var source = ObjectStorageSource.File(client.Object, Path);
        await using (var rows = OpenRows(source))
        {
            client.VerifyNoOtherCalls();
            file.VerifyNoOtherCalls();
            Assert.That(await rows.ReadAsync(cancellation.Token), Is.True);
            Assert.That(rows["Id"], Is.EqualTo("7"));
            Assert.That(content.CanRead, Is.True);
            if (readToEnd)
            {
                Assert.That(await rows.ReadAsync(cancellation.Token), Is.False);
                Assert.That(content.CanRead, Is.False);
                rawResponse.Verify(r => r.Dispose(), Times.Once);
            }
        }

        Assert.That(content.CanRead, Is.False);
        rawResponse.Verify(r => r.Dispose(), Times.Once);
        client.Verify(c => c.GetFileClient(Path), Times.Once);
        file.Verify(c => c.ReadStreamingAsync(cancellation.Token), Times.Once);
        client.VerifyNoOtherCalls();
        file.VerifyNoOtherCalls();
    }

    [Test]
    public async Task S3ForwardsCancellationToTheDownload()
    {
        using var cancellation = new CancellationTokenSource();
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        var response = new TaskCompletionSource<GetObjectResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.GetObjectAsync(Bucket, Path, cancellation.Token))
            .Returns(() => response.Task.WaitAsync(cancellation.Token));

        await using var rows = OpenRows(ObjectStorageSource.File(client.Object, Bucket, Path));
        var read = rows.ReadAsync(cancellation.Token);
        client.Verify(c => c.GetObjectAsync(Bucket, Path, cancellation.Token), Times.Once);
        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        client.VerifyNoOtherCalls();
    }

    [Test]
    public async Task AdlsForwardsCancellationToTheDownload()
    {
        using var cancellation = new CancellationTokenSource();
        var client = new Mock<DataLakeFileSystemClient>(MockBehavior.Strict);
        var file = new Mock<DataLakeFileClient>(MockBehavior.Strict);
        var response = new TaskCompletionSource<Response<DataLakeFileReadStreamingResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.GetFileClient(Path)).Returns(file.Object);
        file.Setup(c => c.ReadStreamingAsync(cancellation.Token))
            .Returns(() => response.Task.WaitAsync(cancellation.Token));

        await using var rows = OpenRows(ObjectStorageSource.File(client.Object, Path));
        var read = rows.ReadAsync(cancellation.Token);
        client.Verify(c => c.GetFileClient(Path), Times.Once);
        file.Verify(c => c.ReadStreamingAsync(cancellation.Token), Times.Once);
        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        client.VerifyNoOtherCalls();
        file.VerifyNoOtherCalls();
    }

    private static CsvBatchDataReader OpenRows(ReaderSource source)
        => new CsvReaderBuilder().WithDialect(d => d.WithHeader().WithLineTerminator("\n")).Build().ToDataReader(source);
}
