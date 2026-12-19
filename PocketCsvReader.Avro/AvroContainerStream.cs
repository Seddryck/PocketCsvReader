using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Avro;

internal interface IAvroSchemaStream : IArrowArrayStream
{
    AvroWriterSchema WriterSchema { get; }
}

internal sealed class AvroContainerStream : IAvroSchemaStream
{
    private readonly ReaderSource.Cursor _cursor;
    private readonly bool _async;
    private readonly bool _strict;
    private readonly Queue<Container> _pending = new();
    private Container? _current;
    private int _index;
    private bool _disposed;
    private bool _exhausted;
    private Schema? _schema;
    private AvroWriterSchema? _writerSchema;

    private AvroContainerStream(ReaderSource.Cursor cursor, bool asynchronous, bool strict)
        => (_cursor, _async, _strict) = (cursor, asynchronous, strict);

    public Schema Schema => _schema ?? throw new InvalidOperationException("The Avro stream has not been initialized.");
    public AvroWriterSchema WriterSchema => _writerSchema ?? throw new InvalidOperationException("The Avro stream has not been initialized.");

    public static async ValueTask<AvroContainerStream> Open(ReaderSource source, bool asynchronous, bool strict,
        bool validateAll, int batchSize, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate(nameof(AvroReader), allowsText: false, useAsync: asynchronous);
        var result = new AvroContainerStream(source.Discover(), asynchronous, strict);
        try
        {
            var first = await result.OpenNext(batchSize, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("The Avro source sequence contains no containers.");
            result._current = first;
            result._schema = first.Stream.Schema;
            result._writerSchema = first.Stream.WriterSchema;
            result.BatchSize = batchSize;
            if (validateAll)
            {
                while (await result.OpenNext(batchSize, token).ConfigureAwait(false) is { } next)
                    result._pending.Enqueue(next);
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private int BatchSize { get; set; }

    private async ValueTask<Container?> OpenNext(int batchSize, CancellationToken token)
    {
        if (_exhausted) return null;
        var input = await _cursor.Next(_async, nameof(AvroReader), token).ConfigureAwait(false);
        if (input is null)
        {
            _exhausted = true;
            return null;
        }
        string name = $"Avro source {++_index} ({input.Path ?? input.Kind})";
        AvroArrowStream? stream = null;
        try
        {
            var bytes = await input.OpenBytes(nameof(AvroReader), _async, seekable: false, token).ConfigureAwait(false);
            stream = _async
                ? await Task.Run(() => AvroArrowStream.Open(bytes, batchSize, false, true, token), CancellationToken.None).ConfigureAwait(false)
                : AvroArrowStream.Open(bytes, batchSize, false, false, token);
            int[] indices = _schema is null ? Enumerable.Range(0, stream.Schema.FieldsList.Count).ToArray() : Align(stream);
            return new(stream, indices, name);
        }
        catch (Exception exception)
        {
            stream?.Dispose();
            if (exception is OperationCanceledException or ReaderSourceNotSupportedException) throw;
            throw new InvalidDataException($"{name}: {exception.Message}", exception);
        }
    }

    private int[] Align(AvroArrowStream stream)
    {
        if (_strict && WriterSchema.Fields.Count != stream.WriterSchema.Fields.Count)
            throw new InvalidDataException("Writer field counts differ.");
        var indices = new int[Schema.FieldsList.Count];
        for (int i = 0; i < indices.Length; i++)
        {
            var field = Schema.FieldsList[i];
            int index = stream.Schema.GetFieldIndex(field.Name, StringComparer.Ordinal);
            if (index < 0)
                throw new InvalidDataException($"Missing Avro field '{field.Name}'.");
            var actual = stream.Schema.FieldsList[index];
            var expectedWriter = WriterSchema.Fields.FirstOrDefault(writer => writer.Name == field.Name);
            var actualWriter = stream.WriterSchema.Fields.FirstOrDefault(writer => writer.Name == field.Name);
            if (field.DataType.TypeId != actual.DataType.TypeId || field.IsNullable != actual.IsNullable ||
                (_strict && (expectedWriter is null || actualWriter is null || !Compatible(expectedWriter, actualWriter))))
                throw new InvalidDataException($"Incompatible Avro field '{field.Name}'.");
            indices[i] = index;
        }
        return indices;
    }

    private static bool Compatible(AvroWriterField expected, AvroWriterField actual)
        => expected.PhysicalType == actual.PhysicalType && expected.LogicalType == actual.LogicalType &&
            expected.IsNullable == actual.IsNullable && expected.FixedSize == actual.FixedSize &&
            expected.Precision == actual.Precision && (expected.Scale ?? 0) == (actual.Scale ?? 0) &&
            (expected.PhysicalType is not ("enum" or "record" or "array" or "map" or "union") ||
                expected.ScalarSchema.GetRawText() == actual.ScalarSchema.GetRawText());

    public async ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            while (true)
            {
                _current ??= _pending.Count != 0 ? _pending.Dequeue() : await OpenNext(BatchSize, cancellationToken).ConfigureAwait(false);
                if (_current is null) return null;
                var batch = await _current.Stream.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false);
                if (batch is not null)
                    return AlignBatch(batch, _current.Indices);
                _current.Stream.Dispose();
                _current = null;
            }
        }
        catch (Exception exception)
        {
            string? name = _current?.Name;
            Dispose();
            if (name is null || exception is OperationCanceledException) throw;
            throw new InvalidDataException($"{name}: {exception.Message}", exception);
        }
    }

    private RecordBatch AlignBatch(RecordBatch batch, int[] indices)
    {
        if (indices.Length == batch.Schema.FieldsList.Count && indices.Select((index, ordinal) => index == ordinal).All(equal => equal))
            return batch;

        var aligned = new RecordBatch(Schema, indices.Select(batch.Column), batch.Length);
        for (int i = 0; i < batch.Schema.FieldsList.Count; i++)
        {
            if (!indices.Contains(i))
                batch.Column(i).Dispose();
        }
        return aligned;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _current?.Stream.Dispose(); }
        finally
        {
            try
            {
                while (_pending.TryDequeue(out var container)) container.Stream.Dispose();
            }
            finally { _cursor.Dispose(); }
        }
    }

    private sealed record Container(AvroArrowStream Stream, int[] Indices, string Name);
}
