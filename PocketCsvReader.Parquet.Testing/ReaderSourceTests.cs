using NUnit.Framework;

namespace PocketCsvReader.Parquet.Testing;

public class ReaderSourceTests
{
    [Test]
    public void DecodedInputRequiresAByteStream()
    {
        var reader = new ParquetReader();
        var error = Assert.Throws<ReaderSourceNotSupportedException>(() => reader.ToDataReader(ReaderSource.Text("text")));
        Assert.That(error!.Reason, Is.EqualTo(ReaderSourceRejection.RequiresByteStream));
    }

    [Test]
    public void ForwardOnlyInputRequiresSeekingAndIsDisposed()
    {
        var input = new ForwardOnlyStream();
        var reader = new ParquetReader();
        var error = Assert.Throws<ReaderSourceNotSupportedException>(() => reader.ToDataReader(ReaderSource.From(() => input)));
        Assert.That(error!.Reason, Is.EqualTo(ReaderSourceRejection.RequiresSeekableStream));
        Assert.That(input.CanRead, Is.False);
    }

    private sealed class ForwardOnlyStream : MemoryStream
    {
        public override bool CanSeek => false;
    }
}
