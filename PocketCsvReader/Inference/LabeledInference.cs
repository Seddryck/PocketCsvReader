using System.Data;
using PocketCsvReader.Configuration;

namespace PocketCsvReader;

internal static class LabeledInference
{
    internal static LabeledInferenceResult Infer(Stream stream, LabeledInferenceOptions options,
        Func<Stream, LabeledInferenceResult> sample)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("The input stream must be readable.", nameof(stream));
        var position = options.RestoreStreamPosition && stream.CanSeek ? stream.Position : (long?)null;
        try
        {
            using var input = new SampleReplayStream(stream, leaveOpen: true, capture: false, options.MaximumBytes);
            return sample(input);
        }
        finally
        {
            if (position.HasValue) stream.Position = position.Value;
        }
    }

    internal static (LabeledInferenceResult Result, Stream Input) InferAndReplay(Stream stream, LabeledInferenceOptions options, bool leaveOpen,
        Func<Stream, LabeledInferenceResult> sample)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("The input stream must be readable.", nameof(stream));
        var replay = new SampleReplayStream(stream, leaveOpen);
        try
        {
            using var input = new SampleReplayStream(replay, leaveOpen: true, capture: false, options.MaximumBytes);
            var result = sample(input);
            replay.BeginReplay();
            return (result, replay);
        }
        catch
        {
            replay.Dispose();
            throw;
        }
    }

    internal static LabeledInferenceResult Sample(
        IDataReader reader, int maximumRecords, Func<IDataReader, int, Type>? classify = null,
        Func<IEnumerable<string>, Type>? inferTextType = null)
    {
        var samples = new Dictionary<string, ColumnSample>(StringComparer.Ordinal);
        var diagnostics = new List<InferenceDiagnostic>();
        var row = 0;
        while (row < maximumRecords && reader.Read())
        {
            row++;
            for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
            {
                var name = reader.GetName(ordinal);
                if (!samples.TryGetValue(name, out var sample))
                    samples.Add(name, sample = new());
                if (sample.LastRow == row)
                {
                    if (!sample.DuplicateReported)
                    {
                        diagnostics.Add(new("column.duplicate-key", $"Column '{name}' occurs more than once in a record. Inference uses the first occurrence.",
                            InferenceDiagnosticSeverity.Warning));
                        sample.DuplicateReported = true;
                    }
                    continue;
                }

                sample.LastRow = row;
                if (reader.IsDBNull(ordinal))
                {
                    sample.NullCount++;
                    continue;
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
        }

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
            schema.Fields.Add(CsvInference.DescribeField(name, type, nullable, System.Globalization.CultureInfo.InvariantCulture));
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
        => type == typeof(int) ? 0
            : type == typeof(long) ? 1
            : type == typeof(decimal) ? 2
            : type == typeof(double) ? 3
            : -1;

    private sealed class ColumnSample
    {
        public int LastRow;
        public int ValueCount;
        public int NullCount;
        public int EmptyCount;
        public bool DuplicateReported;
        public Type? RuntimeType;
        public List<string> Values { get; } = [];
    }
}
