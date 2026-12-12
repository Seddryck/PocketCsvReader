using Amazon.S3;
using Azure.Storage.Files.DataLake;

namespace PocketCsvReader.ObjectStorage;

/// <summary>Creates inputs from object storage for any reader that accepts a source.</summary>
public static class ObjectStorageSource
{
    /// <summary>Creates a source that opens one S3 object on the first asynchronous read.</summary>
    /// <param name="client">The caller-owned S3 client.</param>
    /// <param name="bucket">The bucket name.</param>
    /// <param name="key">The exact object key.</param>
    public static ReaderSource File(IAmazonS3 client, string bucket, string key)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentException.ThrowIfNullOrEmpty(key);
        return ReaderSource.From(async token =>
        {
            var response = await client.GetObjectAsync(bucket, key, token).ConfigureAwait(false);
            return new DownloadStream(response.ResponseStream, response.Dispose);
        });
    }

    /// <summary>Creates a source that opens one ADLS Gen2 file on the first asynchronous read.</summary>
    /// <param name="client">The caller-owned Data Lake filesystem client.</param>
    /// <param name="path">The path relative to the filesystem.</param>
    public static ReaderSource File(DataLakeFileSystemClient client, string path)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(path);
        return ReaderSource.From(async token =>
        {
            var download = await client.GetFileClient(path).ReadStreamingAsync(token).ConfigureAwait(false);
            var result = download.Value;
            var response = download.GetRawResponse();
            return new DownloadStream(result.Content, () =>
            {
                try { result.Dispose(); }
                finally { response.Dispose(); }
            });
        });
    }

    public static ReaderSource Directory(IAmazonS3 client, string bucket, string prefix, string searchPattern)
        => Create(ObjectStorageDirectoryExtensions.CreateSource(client, bucket, prefix, searchPattern));

    public static ReaderSource Directory(DataLakeFileSystemClient client, string directory, string searchPattern)
        => Create(ObjectStorageDirectoryExtensions.CreateSource(client, directory, searchPattern));

    public static ReaderSource Directory(Uri root, string searchPattern, ObjectStorageDirectoryResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return Create(resolver.ResolveSource(root, searchPattern));
    }

    private static ReaderSource Create(AsyncHivePartitionSource source)
        => ReaderSource.FromAsyncFiles(() => source.Discover([], null, null), source.Open);

    private sealed class DownloadStream(Stream content, Action release) : Stream
    {
        private Action? _release = release;

        public override bool CanRead => _release is not null && content.CanRead;
        public override bool CanSeek => _release is not null && content.CanSeek;
        public override bool CanWrite => false;
        public override long Length => content.Length;
        public override long Position { get => content.Position; set => content.Position = value; }

        public override int Read(byte[] buffer, int offset, int count) => content.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => content.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => content.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => content.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => content.Seek(offset, origin);
        public override void Flush() => content.Flush();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Exchange(ref _release, null)?.Invoke();
            base.Dispose(disposing);
        }
    }
}
