using System.Globalization;
using MetadataExtractor;
using MetadataDirectory = MetadataExtractor.Directory;

namespace PocketCsvReader.Media;

internal sealed class ExifColumn(ExifTag tag, string name, Type fieldType)
{
    private readonly string _directory = tag.Directory == "IFD0" ? "Exif IFD0" : tag.Directory;
    public string Name { get; } = name;
    public Type FieldType { get; } = fieldType;

    public object Read(IReadOnlyList<MetadataDirectory> directories)
    {
        int remaining = tag.DirectoryOccurrence;
        foreach (var directory in directories)
        {
            if (string.Equals(directory.Name, _directory, StringComparison.Ordinal) && --remaining == 0)
                return ReadValue(directory);
        }
        return DBNull.Value;
    }

    private object ReadValue(MetadataDirectory directory)
    {
        var value = directory.GetObject(tag.Id);
        if (value is null) return DBNull.Value;
        if (FieldType.IsInstanceOfType(value)) return value;

        try
        {
            return ConvertValue(directory, value);
        }
        catch (Exception exception) when (exception is MetadataException or FormatException or InvalidCastException or OverflowException)
        {
            throw new InvalidCastException(
                $"Cannot convert EXIF tag 0x{tag.Id:X} in '{_directory}' to {FieldType.Name} for column '{Name}'.", exception);
        }
    }

    private object ConvertValue(MetadataDirectory directory, object value)
    {
        if (FieldType == typeof(DateTime)) return directory.GetDateTime(tag.Id);
        if (FieldType == typeof(string)) return (object?)directory.GetString(tag.Id) ?? DBNull.Value;
        if (value is StringValue text) value = text.ToString();
        return Convert.ChangeType(value, FieldType, CultureInfo.InvariantCulture);
    }
}
