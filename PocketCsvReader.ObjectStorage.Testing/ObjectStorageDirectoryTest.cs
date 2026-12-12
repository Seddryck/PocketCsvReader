using System.Runtime.CompilerServices;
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

[TestFixture]
public class ObjectStorageDirectoryTest
{
    [Test]
    public async Task ReaderSourceTests_S3OpensOnAsyncReadAndIdentifiesTheObject()
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        const string prefix = "orders/";
        const string path = prefix + "data.csv";
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("Id\n42\n"));
        client.Setup(c => c.ListObjectsV2Async(
                It.Is<ListObjectsV2Request>(r => Matches(r, prefix, null)), token))
            .ReturnsAsync(new ListObjectsV2Response { S3Objects = [new() { Key = path }] });
        client.Setup(c => c.GetObjectAsync("analytics", path, token))
            .ReturnsAsync(new GetObjectResponse { ResponseStream = input });

        var source = ObjectStorageSource.Directory(client.Object, "analytics", prefix, "*.csv");
        var bound = CreateBuilder().From(source).Build();
        await using var rows = bound.ToDataReader();
        client.VerifyNoOtherCalls();

        Assert.That(await rows.ReadAsync(token), Is.True);
        Assert.That(rows["Id"], Is.EqualTo("42"));
        Assert.That(rows.CurrentInput!.Path, Is.EqualTo(path));
        Assert.That(await rows.ReadAsync(token), Is.False);
        Assert.That(input.CanRead, Is.False);
        client.VerifyAll();
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task S3_PaginatesImmediateChildrenAndSkipsRejectedPrefixes(bool useUri, bool flatFile)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        const string prefix = "orders%20archive/";
        const string accepted = prefix + "tag=A%3DB/";
        const string file = accepted + "orders-01.csv";
        var firstPage = new TaskCompletionSource<ListObjectsV2Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.ListObjectsV2Async(
                It.Is<ListObjectsV2Request>(r => Matches(r, prefix, null)), token))
            .Returns(firstPage.Task);
        client.Setup(c => c.ListObjectsV2Async(
                It.Is<ListObjectsV2Request>(r => Matches(r, prefix, "page2")), token))
            .ReturnsAsync(new ListObjectsV2Response { CommonPrefixes = [accepted] });
        client.Setup(c => c.ListObjectsV2Async(
                It.Is<ListObjectsV2Request>(r => Matches(r, accepted, null)), token))
            .ReturnsAsync(new ListObjectsV2Response
            {
                S3Objects = [new() { Key = accepted }, new() { Key = accepted + "ignored.CSV" }, new() { Key = file }]
            });
        var open = new TaskCompletionSource<GetObjectResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.GetObjectAsync("analytics", file, token))
            .Returns(() =>
            {
                openStarted.TrySetResult();
                return open.Task;
            });

        var resolver = new ObjectStorageDirectoryResolver()
            .AddS3("other-bucket", Mock.Of<IAmazonS3>(MockBehavior.Strict))
            .AddS3("analytics", client.Object);
        var builder = CreateBuilder().WithDirectoryResolver(resolver);
        var uri = new Uri("s3://analytics/orders%2520archive/");
        var condition = PartitionCondition.Equal("tag", "A=B");
        IAsyncDataReader dataReader;
        IAsyncEnumerable<PartitionedFile<NamedPartitions>> files;
        if (flatFile)
        {
            var configured = builder.Build();
            var source = useUri ? configured.FromDirectory(uri, "*.csv", resolver)
                : configured.FromDirectory(client.Object, "analytics", prefix, "*.csv");
            var query = source.HiveStyle("orders-{batch}.csv")
                .WithPartitionFilter(condition).WithFilter("Id", "42");
            dataReader = query.ToDataReader();
            files = query.EnumerateFilesAsync(token);
            Assert.Throws<NotSupportedException>(() => query.EnumerateFiles());
        }
        else
        {
            var source = useUri ? builder.FromDirectory(uri, "*.csv")
                : builder.FromDirectory(client.Object, "analytics", prefix, "*.csv");
            var query = source.HiveStyle("orders-{batch}.csv").Build().WithPartitionFilter(condition).WithFilter("Id", "42");
            dataReader = query.ToDataReader();
            files = query.EnumerateFilesAsync(token);
            Assert.Throws<NotSupportedException>(() => query.EnumerateFiles());
        }
        await using var reader = dataReader;
        client.VerifyNoOtherCalls();
        Assert.Throws<NotSupportedException>(() => reader.Read());

        await using var discovery = files.GetAsyncEnumerator();
        var discover = discovery.MoveNextAsync().AsTask();
        Assert.That(discover.IsCompleted, Is.False);
        firstPage.SetResult(new()
        {
            CommonPrefixes = [prefix + "tag=other/"],
            IsTruncated = true,
            NextContinuationToken = "page2"
        });
        Assert.That(await discover, Is.True);
        Assert.That(discovery.Current.Path, Is.EqualTo(file));
        Assert.That(discovery.Current.Partition["tag"], Is.EqualTo("A=B"));
        Assert.That(discovery.Current.Partition["batch"], Is.EqualTo("01"));
        Assert.That(await discovery.MoveNextAsync(), Is.False);
        client.Verify(c => c.GetObjectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        var read = reader.ReadAsync(token);
        await openStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(read.IsCompleted, Is.False);
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("Id\n41\n42\n"));
        open.SetResult(new GetObjectResponse { ResponseStream = stream });
        Assert.That(await read, Is.True);
        Assert.That(reader["Id"], Is.EqualTo("42"));
        Assert.That(await reader.ReadAsync(token), Is.False);
        Assert.That(stream.CanRead, Is.False);
    }

    [TestCase(false, "", false)]
    [TestCase(true, "", false)]
    [TestCase(true, "orders 2026", false)]
    [TestCase(false, "", true)]
    [TestCase(true, "orders 2026", true)]
    public async Task Adls_ListsNonRecursivelyAndLeavesLaterDirectoriesUnvisited(bool useUri, string path, bool flatFile)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var client = new Mock<DataLakeFileSystemClient>(MockBehavior.Strict);
        var fileClient = new Mock<DataLakeFileClient>(MockBehavior.Strict);
        var response = Mock.Of<Response>();
        client.SetupGet(c => c.Uri).Returns(new Uri("https://lake.blob.core.windows.net/warehouse"));
        var prefix = path.Length == 0 ? "" : path + "/";
        var root = path.Length == 0 ? null : path;
        var directory = prefix + "year=2026";
        var file = directory + "/one.csv";
        client.Setup(c => c.GetPathsAsync(root, false, false, token))
            .Returns(AsyncPageable<PathItem>.FromPages(
            [
                Page<PathItem>.FromValues([PathEntry(prefix + "year=2025", true)], "page2", response),
                Page<PathItem>.FromValues(
                    [PathEntry(directory, true), PathEntry(prefix + "year=2027", true)], null, response)
            ]));
        client.Setup(c => c.GetPathsAsync(directory, false, false, token))
            .Returns(AsyncPageable<PathItem>.FromPages(
                [Page<PathItem>.FromValues([PathEntry(file, false)], null, response)]));
        client.Setup(c => c.GetFileClient(file)).Returns(fileClient.Object);
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("Id\n7\n"));
        fileClient.Setup(c => c.ReadStreamingAsync(token)).ReturnsAsync(
            Response.FromValue(DataLakeModelFactory.DataLakeFileReadStreamingResult(stream, null!), response));

        var resolver = new ObjectStorageDirectoryResolver()
            .AddAdls(new DataLakeFileSystemClient(new Uri("https://otherlake.dfs.core.windows.net/warehouse")))
            .AddAdls(new DataLakeFileSystemClient(new Uri("https://lake.dfs.core.windows.net/other-filesystem")))
            .AddAdls(client.Object);
        var builder = CreateBuilder().WithDirectoryResolver(resolver);
        var uri = new Uri($"abfss://warehouse@LAKE.dfs.core.windows.net/{Uri.EscapeDataString(path)}");
        var condition = PartitionCondition.NotEqual("year", "2025");
        var configured = builder.Build();
        var dataReader = flatFile
            ? (useUri ? configured.FromDirectory(uri, "*.csv", resolver) : configured.FromDirectory(client.Object, path, "*.csv"))
                .HiveStyle().WithPartitionFilter(condition).ToDbDataReader()
            : (useUri ? builder.FromDirectory(uri, "*.csv") : builder.FromDirectory(client.Object, path, "*.csv"))
                .HiveStyle().Build().WithPartitionFilter(condition).ToDbDataReader();
        await using (var reader = dataReader)
        {
            Assert.That(await reader.ReadAsync(token), Is.True);
            Assert.That(reader.HasRows, Is.True);
            Assert.That(reader["Id"], Is.EqualTo("7"));
        }
        Assert.That(stream.CanRead, Is.False);
        client.VerifyGet(c => c.Uri, Times.Once);
        client.Verify(c => c.GetPathsAsync(root, false, false, token), Times.Once);
        client.Verify(c => c.GetPathsAsync(directory, false, false, token), Times.Once);
        client.Verify(c => c.GetFileClient(file), Times.Once);
        fileClient.Verify(c => c.ReadStreamingAsync(token), Times.Once);
        client.VerifyNoOtherCalls();
    }

    [TestCase("s3://analytics", "")]
    [TestCase("s3://analytics//orders", "/orders/")]
    public async Task S3_UriResolvesBucketRootAndLeadingSlashInPrefix(string uri, string prefix)
    {
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        client.Setup(c => c.ListObjectsV2Async(
                It.Is<ListObjectsV2Request>(r => Matches(r, prefix, null)), CancellationToken.None))
            .ReturnsAsync(new ListObjectsV2Response());

        var query = CreateBuilder()
            .WithDirectoryResolver(new ObjectStorageDirectoryResolver().AddS3("analytics", client.Object))
            .FromDirectory(new Uri(uri), "*.csv")
            .WithPartitions(p => p.HiveStyle())
            .Build();

        await using var files = query.EnumerateFilesAsync().GetAsyncEnumerator();
        Assert.That(await files.MoveNextAsync(), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PositionalPartitions_DiscoverAtFixedDepthAndOpenOnDemand(bool useAdls)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        var filesystem = new Mock<DataLakeFileSystemClient>(MockBehavior.Strict);
        var fileClient = new Mock<DataLakeFileClient>(MockBehavior.Strict);
        var response = Mock.Of<Response>();
        var listRoot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openFile = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string root = "archive";
        const string year = root + "/2026";
        const string country = year + "/BE";
        const string file = country + "/orders.csv";
        const string laterFile = country + "/later.csv";
        var visits = new List<string>();
        SetupListing(root, [root + "/2025", year], [root + "/shallow.csv"], listRoot.Task);
        SetupListing(year, [year + "/FR", country], [year + "/shallow.csv"], Task.CompletedTask);
        SetupListing(country, [country + "/deeper"], [file, laterFile, country + "/ignored.txt"], Task.CompletedTask);

        var resolver = new ObjectStorageDirectoryResolver();
        Uri uri;
        if (useAdls)
        {
            filesystem.SetupGet(c => c.Uri).Returns(new Uri("https://lake.dfs.core.windows.net/warehouse"));
            filesystem.Setup(c => c.GetFileClient(file)).Returns(fileClient.Object);
            fileClient.Setup(c => c.ReadStreamingAsync(token)).Returns(async () =>
                Response.FromValue(DataLakeModelFactory.DataLakeFileReadStreamingResult(await OpenAsync(), null!), response));
            resolver.AddAdls(filesystem.Object);
            uri = new("abfss://warehouse@lake.dfs.core.windows.net/archive");
        }
        else
        {
            client.Setup(c => c.GetObjectAsync("analytics", file, token)).Returns(async () =>
                new GetObjectResponse { ResponseStream = await OpenAsync() });
            resolver.AddS3("analytics", client.Object);
            uri = new("s3://analytics/archive");
        }

        var query = CreateBuilder().WithDirectoryResolver(resolver).FromDirectory(uri, "*.csv")
            .WithPartitions(p => p.ByDirectoryLevel("year", "country")).Build()
            .WithPartitionFilter(PartitionCondition.Equal("year", "2026"), PartitionCondition.Equal("country", "BE"));
        await using var reader = query.ToDataReader();
        await using var files = query.EnumerateFilesAsync(token).GetAsyncEnumerator();
        Assert.That(visits, Is.Empty);

        var discovery = files.MoveNextAsync().AsTask();
        Assert.That(discovery.IsCompleted, Is.False);
        listRoot.SetResult();
        Assert.That(await discovery, Is.True);
        Assert.That(files.Current.Path, Is.EqualTo(file));
        Assert.That(files.Current.Partition, Is.EquivalentTo(new Dictionary<string, string>
        {
            ["year"] = "2026",
            ["country"] = "BE"
        }));
        Assert.That(await files.MoveNextAsync(), Is.True);
        Assert.That(files.Current.Path, Is.EqualTo(laterFile));
        Assert.That(await files.MoveNextAsync(), Is.False);
        Assert.That(visits, Is.EqualTo(new[] { root, year, country }));
        Assert.That(openStarted.Task.IsCompleted, Is.False);

        var read = reader.ReadAsync(token);
        await openStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(read.IsCompleted, Is.False);
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("Id\n42\n"));
        openFile.SetResult(stream);
        Assert.That(await read, Is.True);
        Assert.That(reader["Id"], Is.EqualTo("42"));
        await reader.DisposeAsync();
        Assert.That(stream.CanRead, Is.False);

        Task<Stream> OpenAsync()
        {
            openStarted.SetResult();
            return openFile.Task;
        }

        void SetupListing(string path, string[] directories, string[] objects, Task ready)
        {
            if (useAdls)
            {
                var entries = directories.Select(name => PathEntry(name, true))
                    .Concat(objects.Select(name => PathEntry(name, false))).ToArray();
                filesystem.Setup(c => c.GetPathsAsync(path, false, false, token)).Returns(() =>
                {
                    visits.Add(path);
                    return new DeferredPathPage(ready, Page<PathItem>.FromValues(entries, null, response));
                });
            }
            else
            {
                client.Setup(c => c.ListObjectsV2Async(
                    It.Is<ListObjectsV2Request>(r => Matches(r, path + "/", null)), token)).Returns(async () =>
                {
                    visits.Add(path);
                    await ready;
                    return new ListObjectsV2Response
                    {
                        CommonPrefixes = directories.Select(name => name + "/").ToList(),
                        S3Objects = objects.Select(name => new S3Object { Key = name }).ToList()
                    };
                });
            }
        }
    }

    private sealed class DeferredPathPage(Task ready, Page<PathItem> page) : AsyncPageable<PathItem>
    {
        public override IAsyncEnumerable<Page<PathItem>> AsPages(string? continuationToken = null, int? pageSizeHint = null)
            => ReadPage();

        private async IAsyncEnumerable<Page<PathItem>> ReadPage([EnumeratorCancellation] CancellationToken token = default)
        {
            await ready.WaitAsync(token);
            yield return page;
        }
    }

    [TestCase("s3://analytics/orders?query")]
    [TestCase("s3://analytics/orders#fragment")]
    [TestCase("s3://user@analytics/orders")]
    [TestCase("s3://analytics:123/orders")]
    [TestCase("abfss://lake.dfs.core.windows.net/orders")]
    public void DirectoryUri_RejectsInvalidStorageLocations(string uri)
    {
        var builder = CreateBuilder().WithDirectoryResolver(new ObjectStorageDirectoryResolver());
        Assert.Throws<ArgumentException>(() => builder.FromDirectory(new Uri(uri), "*.csv"));
    }

    [TestCase("s3://unknown/orders")]
    [TestCase("abfss://warehouse@otherlake.dfs.core.windows.net/orders")]
    [TestCase("abfss://other-filesystem@lake.dfs.core.windows.net/orders")]
    public void DirectoryUri_RequiresMatchingClientRegistration(string uri)
    {
        var resolver = new ObjectStorageDirectoryResolver()
            .AddS3("analytics", Mock.Of<IAmazonS3>(MockBehavior.Strict))
            .AddAdls(new DataLakeFileSystemClient(new Uri("https://lake.dfs.core.windows.net/warehouse")));
        var builder = CreateBuilder().WithDirectoryResolver(resolver);
        Assert.Throws<InvalidOperationException>(() => builder.FromDirectory(new Uri(uri), "*.csv"));
    }

    [Test]
    public void DirectoryUri_RequiresAnAbsoluteUriAndAResolverForTheScheme()
    {
        var builder = CreateBuilder();
        Assert.Throws<ArgumentException>(() => builder.FromDirectory(new Uri("orders", UriKind.Relative), "*.csv"));
        Assert.Throws<InvalidOperationException>(() => builder.FromDirectory(new Uri("s3://analytics/orders"), "*.csv"));

        builder.WithDirectoryResolver(new ObjectStorageDirectoryResolver());
        Assert.Throws<NotSupportedException>(() => builder.FromDirectory(new Uri("https://example.com/orders"), "*.csv"));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false, true)]
    [TestCase(true, false, true)]
    public async Task S3_CancelsListingOrOpeningAndClosesReader(bool cancelOpen, bool flatFile, bool positional = false)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = positional ? "orders/2026/" : "orders/";
        var file = path + "one.csv";
        if (positional && cancelOpen)
        {
            client.Setup(c => c.ListObjectsV2Async(
                    It.Is<ListObjectsV2Request>(r => Matches(r, "orders/", null)), token))
                .ReturnsAsync(new ListObjectsV2Response { CommonPrefixes = [path] });
        }
        var list = client.Setup(c => c.ListObjectsV2Async(
            It.Is<ListObjectsV2Request>(r => Matches(r, cancelOpen ? path : "orders/", null)), token));
        if (cancelOpen)
        {
            list.ReturnsAsync(new ListObjectsV2Response { S3Objects = [new() { Key = file }] });
            client.Setup(c => c.GetObjectAsync("analytics", file, token)).Returns(WaitAsync<GetObjectResponse>);
        }
        else
        {
            list.Returns(WaitAsync<ListObjectsV2Response>);
        }

        var builder = CreateBuilder();
        var source = builder.FromDirectory(client.Object, "analytics", "orders", "*.csv");
        await using var reader = flatFile
            ? builder.Build().FromDirectory(client.Object, "analytics", "orders", "*.csv").HiveStyle().ToDataReader()
            : (positional ? source.ByDirectoryLevel("year") : source.HiveStyle()).Build().ToDataReader();
        var read = reader.ReadAsync(token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => read);
        Assert.That(reader.IsClosed, Is.True);
        Assert.That(await reader.ReadAsync(), Is.False);

        async Task<T> WaitAsync<T>()
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new AssertionException("Expected cancellation.");
        }
    }

    private static CsvReaderBuilder CreateBuilder() => new CsvReaderBuilder()
        .WithDialect(d => d.WithHeader().WithLineTerminator("\n"));

    private static PathItem PathEntry(string name, bool isDirectory)
        => DataLakeModelFactory.PathItem(name, isDirectory, default, default, null, null, null, null);

    private static bool Matches(ListObjectsV2Request request, string prefix, string? continuation)
        => request.BucketName == "analytics" && request.Delimiter == "/" && request.Prefix == prefix
            && request.ContinuationToken == continuation;
}
