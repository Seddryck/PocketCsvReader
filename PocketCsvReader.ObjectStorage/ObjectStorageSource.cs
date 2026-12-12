using Amazon.S3;
using Azure.Storage.Files.DataLake;

namespace PocketCsvReader.ObjectStorage;

/// <summary>Discovers inputs in object storage for any reader that accepts a source.</summary>
public static class ObjectStorageSource
{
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
}
