using System.Globalization;
using PocketCsvReader.Ndjson.Configuration;

namespace PocketCsvReader.Ndjson;

/// <summary>Infers a tabular projection from a bounded sample of NDJSON records.</summary>
public sealed class NdjsonInference
{
    private readonly LabeledInference _inference;

    public NdjsonInference(LabeledInferenceOptions? options = null, NdjsonDialectDescriptor? dialect = null)
    {
        options ??= new();
        options.Validate();
        var reader = new NdjsonReader(new NdjsonProfile(dialect ?? new NdjsonDialectDescriptor(LineTerminator: "\n")));
        _inference = new(options, reader.ToDataReader,
            classify: (row, ordinal) => Classify(((NdjsonDataReader)row).GetRawString(ordinal)));
    }

    public LabeledInferenceResult Infer(string filename) => _inference.InferFile(filename);

    /// <summary>Samples the stream and leaves it open. Non-seekable input is consumed.</summary>
    public LabeledInferenceResult Infer(Stream stream) => _inference.Infer(stream);

    /// <summary>Samples the stream and returns a stream that replays the original input from the sampling start.</summary>
    public (LabeledInferenceResult Result, Stream Input) InferAndReplay(Stream stream, bool leaveOpen = false)
        => _inference.InferAndReplay(stream, leaveOpen);

    private static Type Classify(string value)
    {
        var raw = value.AsSpan().TrimStart();
        if (raw.IsEmpty || raw[0] is '"' or '{' or '[') return typeof(string);
        if (raw[0] is 't' or 'f') return typeof(bool);
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return typeof(int);
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return typeof(long);
        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out _)) return typeof(decimal);
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
            return typeof(double);
        return typeof(string);
    }
}
