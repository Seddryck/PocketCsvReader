namespace PocketCsvReader;

/// <summary>Controls how reader columns are materialized in a data table.</summary>
public enum DataTableColumnTypes
{
    /// <summary>Stores ordinary columns as strings and the generated row-number column as an integer.</summary>
    Text,

    /// <summary>Stores parsed values using the reader schema. CSV undeclared columns are strings.</summary>
    Schema
}
