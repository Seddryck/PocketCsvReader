namespace PocketCsvReader.Media;

/// <summary>Identifies a tag within a directory exposed by the EXIF parser.</summary>
public readonly record struct ExifTag(string Directory, int Id, int DirectoryOccurrence = 1)
{
    public static ExifTag Make { get; } = new("IFD0", 0x010F);
    public static ExifTag Model { get; } = new("IFD0", 0x0110);
    public static ExifTag Orientation { get; } = new("IFD0", 0x0112);
    public static ExifTag DateTimeOriginal { get; } = new("Exif SubIFD", 0x9003);
    public static ExifTag LensModel { get; } = new("Exif SubIFD", 0xA434);
}

/// <summary>A tag discovered in an image's extracted EXIF payload.</summary>
public readonly record struct ExifTagInfo(ExifTag Tag, string Name);
