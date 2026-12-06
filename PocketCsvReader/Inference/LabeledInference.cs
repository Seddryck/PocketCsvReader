using System.Data;
using System.Globalization;
using PocketCsvReader.Configuration;

namespace PocketCsvReader;

internal sealed class LabeledInference(
    LabeledInferenceOptions options, Func<Stream, IDataReader> open,
    Func<IDataReader, int, Type>? classify = null, Func<IEnumerable<string>, Type>? inferTextType = null)
{
    internal LabeledInferenceResult InferFile(string filename)
    {
        using var stream = File.OpenRead(filename);
        return Infer(stream);
    }

    internal LabeledInferenceResult Infer(Stream stream)
    {
        ValidateStream(stream);
        var position = options.RestoreStreamPosition && stream.CanSeek ? stream.Position : (long?)null;
        try
        {
            return Sample(stream);
        }
        finally
        {
            if (position.HasValue) stream.Position = position.Value;
        }
    }

    internal (LabeledInferenceResult Result, Stream Input) InferAndReplay(Stream stream, bool leaveOpen)
    {
        ValidateStream(stream);
        var replay = new SampleReplayStream(stream, leaveOpen);
        try
        {
            var result = Sample(replay);
            replay.BeginReplay();
            return (result, replay);
        }
        catch
        {
            replay.Dispose();
            throw;
        }
    }

    private static void ValidateStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("The input stream must be readable.", nameof(stream));
    }

    private LabeledInferenceResult Sample(Stream stream)
    {
        using var input = new SampleReplayStream(stream, leaveOpen: true, capture: false, options.MaximumBytes);
        using var reader = open(input);
        var samples = new Dictionary<string, ColumnSample>(StringComparer.Ordinal);
        var diagnostics = new List<InferenceDiagnostic>();
        var row = 0;
        while (row < options.MaximumRecords && reader.Read())
            ObserveRow(reader, ++row, samples, diagnostics);

        return DescribeSample(samples, row, diagnostics);
    }

    private void ObserveRow(IDataReader reader, int row, Dictionary<string, ColumnSample> samples,
        List<InferenceDiagnostic> diagnostics)
    {
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            var name = reader.GetName(ordinal);
            if (!samples.TryGetValue(name, out var sample))
            {
                sample = new();
                samples.Add(name, sample);
            }

            if (sample.LastRow == row)
            {
                sample.ReportDuplicate(name, diagnostics);
                continue;
            }

            sample.LastRow = row;
            ObserveValue(reader, ordinal, sample);
        }
    }

    private void ObserveValue(IDataReader reader, int ordinal, ColumnSample sample)
    {
        if (reader.IsDBNull(ordinal))
        {
            sample.NullCount++;
            return;
        }

        var value = reader.GetString(ordinal);
        if (value.Length == 0)
            sample.EmptyCount++;
        else
            sample.ValueCount++;

        if (classify is not null)
            sample.RuntimeType = Promote(sample.RuntimeType, classify(reader, ordinal));
        else if (inferTextType is not null)
            sample.Values.Add(value);
    }

    private LabeledInferenceResult DescribeSample(Dictionary<string, ColumnSample> samples, int row,
        List<InferenceDiagnostic> diagnostics)
    {
        // Indexed descriptors also support valid JSON property names that a named descriptor rejects.
        SchemaDescriptor schema = samples.Keys.Any(string.IsNullOrWhiteSpace)
            ? new SchemaDescriptor.IndexedSchemaDescriptor()
            : new SchemaDescriptor.NamedSchemaDescriptor();
        var columns = new List<InferredColumn>(samples.Count);
        foreach (var (name, sample) in samples)
        {
            var missing = row - sample.ValueCount - sample.EmptyCount - sample.NullCount;
            var type = sample.RuntimeType ?? inferTextType?.Invoke(sample.Values) ?? typeof(string);
            if (sample.ValueCount == 0 && sample.EmptyCount == 0)
            {
                diagnostics.Add(new("column.all-null", $"Column '{name}' has no non-null values in the sample.",
                    InferenceDiagnosticSeverity.Warning));
            }
            var nullable = sample.NullCount != 0 || missing != 0;
            columns.Add(new(name, type, nullable, sample.ValueCount, sample.NullCount, sample.EmptyCount, missing));
            schema.Fields.Add(CsvInference.DescribeField(name, type, nullable, CultureInfo.InvariantCulture));
        }

        if (columns.Count == 0)
            diagnostics.Add(new("schema.no-columns", "No columns were observed in the sample.", InferenceDiagnosticSeverity.Warning));
        return new(schema, row, columns.AsReadOnly(), diagnostics.AsReadOnly());
    }

    private static Type Promote(Type? current, Type next)
    {
        if (current is null || current == next) return next;
        var left = NumericRank(current);
        var right = NumericRank(next);
        if (left < 0 || right < 0) return typeof(string);
        return left > right ? current : next;
    }

    private static int NumericRank(Type type)
    {
        if (type == typeof(int)) return 0;
        if (type == typeof(long)) return 1;
        if (type == typeof(decimal)) return 2;
        return type == typeof(double) ? 3 : -1;
    }

    private sealed class ColumnSample
    {
        private bool _duplicateReported;
        public int LastRow;
        public int ValueCount;
        public int NullCount;
        public int EmptyCount;
        public Type? RuntimeType;
        public List<string> Values { get; } = [];

        public void ReportDuplicate(string name, List<InferenceDiagnostic> diagnostics)
        {
            if (_duplicateReported) return;
            diagnostics.Add(new("column.duplicate-key", $"Column '{name}' occurs more than once in a record. Inference uses the first occurrence.",
                InferenceDiagnosticSeverity.Warning));
            _duplicateReported = true;
        }
    }
}
