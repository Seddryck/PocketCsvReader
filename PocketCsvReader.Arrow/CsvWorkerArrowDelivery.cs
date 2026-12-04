using Apache.Arrow;

namespace PocketCsvReader.Arrow;

/// <summary>Coalesces worker chunks into the public batch size across input boundaries.</summary>
internal sealed class CsvWorkerArrowDelivery(CsvParallelBatch workers, int batchSize) : IDisposable
{
    private readonly List<CsvArrowBatch> _parts = [];
    private CsvArrowBatch? _pending;
    private int _offset;
    private bool _finished;

    public async ValueTask<CsvArrowBatch?> ReadAsync(bool useAsync, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int length = 0;
        while (length < batchSize)
        {
            if (_pending is null)
            {
                if (_finished)
                    break;

                _pending = (CsvArrowBatch?)await workers.ReadOutputAsync(useAsync, token).ConfigureAwait(false);
                if (_pending is null)
                {
                    _finished = true;
                    break;
                }
            }

            var batch = _pending;
            int take = Math.Min(batchSize - length, batch.Batch.Length - _offset);
            if (_offset == 0 && take == batch.Batch.Length)
            {
                _parts.Add(batch);
                _pending = null;
            }
            else
            {
                _parts.Add(new(batch.Batch.SliceShared(_offset, take), batch.Sources.Slice(_offset, take)));
                _offset += take;
                if (_offset == batch.Batch.Length)
                {
                    batch.Dispose();
                    _pending = null;
                    _offset = 0;
                }
            }

            length += take;
        }

        token.ThrowIfCancellationRequested();
        if (_parts.Count == 0)
            return null;
        if (_parts.Count == 1)
        {
            var batch = _parts[0];
            _parts.Clear();
            return batch;
        }

        return Merge(length);
    }

    private CsvArrowBatch Merge(int length)
    {
        var first = _parts[0].Batch;
        var columns = new IArrowArray[first.ColumnCount];
        var sources = new CsvRowSource[length];
        try
        {
            var chunks = new IArrowArray[_parts.Count];
            for (int column = 0; column < columns.Length; column++)
            {
                for (int part = 0; part < chunks.Length; part++)
                    chunks[part] = _parts[part].Batch.Column(column);
                columns[column] = ArrowArrayConcatenator.Concatenate(chunks);
            }

            int offset = 0;
            foreach (var part in _parts)
            {
                part.Sources.CopyTo(sources.AsMemory(offset));
                offset += part.Batch.Length;
            }
            return new(new RecordBatch(first.Schema, columns, length), sources);
        }
        catch
        {
            foreach (var column in columns)
                column?.Dispose();
            throw;
        }
        finally
        {
            ReleaseParts();
        }
    }

    private void ReleaseParts()
    {
        foreach (var part in _parts)
            part.Dispose();
        _parts.Clear();
    }

    public void Dispose()
    {
        ReleaseParts();
        _pending?.Dispose();
        _pending = null;
    }
}
