using PocketCsvReader.Configuration;

namespace PocketCsvReader;

internal static class CsvHeaders
{
    // Preserve the existing virtual header hooks for derived character parsers.
    public static string[][] Read(IRecordSource<CsvProfile> source)
        => source is RecordParser parser ? parser.ReadHeaders() : ReadCore(source);

    public static ValueTask<string[][]> ReadAsync(IRecordSource<CsvProfile> source, CancellationToken cancellationToken)
        => source is RecordParser parser ? parser.ReadHeadersAsync(cancellationToken) : ReadCoreAsync(source, cancellationToken);

    public static string[] GetFieldNames(string?[][] headers, DialectDescriptor dialect, SchemaDescriptor? schema = null)
    {
        var names = new string[headers.Max(header => header.Length)];
        var indexedFields = !dialect.Header && schema is { IsMatchingByIndex: true } ? schema.Fields : null;
        if (dialect.Header)
        {
            ReadFieldNames(headers, names, dialect.HeaderJoin);
        }
        else if (indexedFields is not null)
        {
            for (var i = 0; i < Math.Min(names.Length, indexedFields.Length); i++)
                names[i] = indexedFields[i].Name!;
        }

        var ensureUniqueFallback = (dialect.Header && headers.Length == 1) || indexedFields is not null;
        CompleteMissingFieldNames(names, dialect.Header ? 1 : 0, ensureUniqueFallback);
        return names;
    }

    private static void CompleteMissingFieldNames(string[] names, int firstOrdinal, bool ensureUniqueFallback)
    {
        HashSet<string>? usedNames = null;
        for (var i = 0; i < names.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(names[i]))
                continue;

            var positionalName = $"field_{i + firstOrdinal}";
            if (!ensureUniqueFallback)
            {
                names[i] = positionalName;
                continue;
            }

            usedNames ??= new HashSet<string>(names, StringComparer.Ordinal);
            var candidate = positionalName;
            var suffix = 2;
            while (!usedNames.Add(candidate))
                candidate = $"{positionalName}_{suffix++}";
            names[i] = candidate;
        }
    }

    private static void ReadFieldNames(string?[][] headers, string[] names, string headerJoin)
    {
        foreach (var header in headers)
        {
            string? last = null;
            for (var i = 0; i < names.Length; i++)
            {
                if (i < header.Length)
                {
                    var cell = header[i];
                    if (string.IsNullOrEmpty(cell))
                        continue;
                    last = cell;
                }

                // A short row still extends its last label into omitted columns.
                if (last is not null)
                    names[i] = names[i] is { } name ? string.Concat(name, headerJoin, last) : last;
            }
        }
    }

    internal static string[][] ReadCore(IRecordSource<CsvProfile> source)
    {
        var headers = new HeaderRows(source.Profile.Dialect);
        while (headers.NeedsRow)
        {
            source.IsEndOfFile(out var record, out _);
            headers.Add(record.AsMemory());
            PositionTracker.ExcludeRecord(source);
        }
        return headers.ToArray();
    }

    internal static async ValueTask<string[][]> ReadCoreAsync(IRecordSource<CsvProfile> source, CancellationToken cancellationToken)
    {
        var headers = new HeaderRows(source.Profile.Dialect);
        while (headers.NeedsRow)
        {
            var result = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
            headers.Add(result.Record);
            PositionTracker.ExcludeRecord(source);
        }
        return headers.ToArray();
    }

    private sealed class HeaderRows(DialectDescriptor dialect)
    {
        private readonly int _lastRow = dialect.Header ? dialect.HeaderRows.Max() : 0;
        private readonly List<string[]> _headers = new();
        private int _row;
        public bool NeedsRow => _row < _lastRow;

        public void Add(RecordMemory record)
        {
            if (!dialect.HeaderRows.Contains(++_row)) return;
            var values = new string[record.ParsedFields?.Length ?? 0];
            for (int i = 0; i < values.Length; i++)
                values[i] = record.Slice(i).ToString();
            _headers.Add(values);
        }

        public string[][] ToArray() => [.. _headers];
    }
}
