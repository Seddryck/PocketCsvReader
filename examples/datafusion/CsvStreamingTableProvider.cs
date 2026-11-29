using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Apache.DataFusion;
using PocketCsvReader;
using PocketCsvReader.Arrow;
using PocketCsvReader.Configuration;

namespace PocketCsvDataFusion;

internal sealed class CsvStreamingTableProvider : StreamingTableProvider
{
    private readonly CsvReader _csv;
    private readonly string[] _filenames;

    public CsvStreamingTableProvider(string[][] columns, string lineEnding, string[] filenames)
    {
        _filenames = filenames;
        var fields = new List<Field>();
        _csv = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithDelimiter(',').WithHeader()
                .WithLineTerminator(lineEnding == "lf" ? "\n" : "\r\n"))
            .WithSchema(schema =>
            {
                var named = schema.Named();
                foreach (var column in columns)
                {
                    var name = column[0];
                    IArrowType arrowType;
                    switch (column[1])
                    {
                        case "string":
                            named.WithField<string>(name);
                            arrowType = StringType.Default;
                            break;
                        case "int64":
                            named.WithField<long>(name);
                            arrowType = Int64Type.Default;
                            break;
                        default:
                            named.WithNumberField<decimal>(name);
                            arrowType = new Decimal128Type(38, 18);
                            break;
                    }

                    fields.Add(new Field(name, arrowType, nullable: true));
                }

                return named;
            })
            .WithProjection(columns.Select(column => column[0]).ToArray())
            .Build();
        Schema = new Schema(fields, null);
    }

    public override Schema Schema { get; }

    public override IArrowArrayStream Scan() => new CsvFileStream(_csv, Schema, _filenames);

    private sealed class CsvFileStream(CsvReader csv, Schema schema, string[] filenames) : IArrowArrayStream
    {
        private IArrowArrayStream? _current;
        private int _nextFile;
        private bool _disposed;

        public Schema Schema { get; } = schema;

        public async ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                while (_current is not null || _nextFile < filenames.Length)
                {
                    if (_current is null)
                    {
                        _current = await OpenNextFileAsync(filenames[_nextFile++], cancellationToken).ConfigureAwait(false);
                        if (_current is null)
                            continue;
                    }

                    var batch = await _current.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false);
                    if (batch is not null)
                        return batch;

                    _current.Dispose();
                    _current = null;
                }

                return null;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private async ValueTask<IArrowArrayStream?> OpenNextFileAsync(string filename, CancellationToken cancellationToken)
        {
            var input = File.OpenRead(filename);
            IArrowArrayStream? arrow = null;
            try
            {
                if (input.Length == 0)
                    return null;

                arrow = await csv.ToArrowStreamAsync(input, batchSize: 4096, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var fields = arrow.Schema.FieldsList;
                if (fields.Count != Schema.FieldsList.Count || !fields.Zip(Schema.FieldsList).All(pair =>
                    pair.First.Name == pair.Second.Name && pair.First.DataType.TypeId == pair.Second.DataType.TypeId))
                {
                    throw new InvalidDataException($"The parsed columns in '{filename}' do not match the requested schema.");
                }

                return arrow;
            }
            catch
            {
                arrow?.Dispose();
                throw;
            }
            finally
            {
                if (arrow is null)
                    input.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _current?.Dispose();
            _current = null;
        }
    }
}
