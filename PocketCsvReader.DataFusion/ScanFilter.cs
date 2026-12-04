using System.Globalization;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Types;
using Apache.DataFusion;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.DataFusion;

internal static class ScanFilter
{
    public static Func<string, bool> ForString(StreamingTableFilter filter)
    {
        if (filter.ValueKind != StreamingTableFilterValueKind.String)
            throw Unsupported(filter);

        var operation = filter.Operator;
        if (operation == StreamingTableFilterOperator.Equal)
            return value => string.Equals(value, filter.Value, StringComparison.Ordinal);
        if (operation == StreamingTableFilterOperator.NotEqual)
            return value => !string.Equals(value, filter.Value, StringComparison.Ordinal);

        var literal = Encoding.UTF8.GetBytes(filter.Value);
        return value => Matches(Encoding.UTF8.GetBytes(value).AsSpan().SequenceCompareTo(literal), operation);
    }

    public static void Apply(CsvReaderBuilder csv, Field field, StreamingTableFilter filter)
    {
        if (field.DataType is StringType)
        {
            var match = ForString(filter);
            csv.WithFilter<string?>(field.Name, value => value is not null && match(value));
            return;
        }

        // Decimal literals stay with DataFusion. The binding sends integer
        // literals as invariant text, including unsigned values above Int64.
        if (filter.ValueKind != StreamingTableFilterValueKind.Integer)
            throw Unsupported(filter);

        var literal = decimal.Parse(filter.Value, NumberStyles.Integer, CultureInfo.InvariantCulture);
        if (field.DataType is Int64Type)
            csv.WithFilter<long>(field.Name, value => Matches(((decimal)value).CompareTo(literal), filter.Operator));
        else if (field.DataType is Decimal128Type)
            csv.WithFilter<decimal>(field.Name, value => Matches(value.CompareTo(literal), filter.Operator));
        else
            throw Unsupported(filter);
    }

    private static bool Matches(int order, StreamingTableFilterOperator operation) => operation switch
    {
        StreamingTableFilterOperator.Equal => order == 0,
        StreamingTableFilterOperator.NotEqual => order != 0,
        StreamingTableFilterOperator.LessThan => order < 0,
        StreamingTableFilterOperator.LessThanOrEqual => order <= 0,
        StreamingTableFilterOperator.GreaterThan => order > 0,
        StreamingTableFilterOperator.GreaterThanOrEqual => order >= 0,
        _ => throw new NotSupportedException($"Unsupported pushed comparison '{operation}'."),
    };

    private static NotSupportedException Unsupported(StreamingTableFilter filter)
        => new($"Unsupported pushed filter on '{filter.Column}' with literal kind '{filter.ValueKind}'.");
}
