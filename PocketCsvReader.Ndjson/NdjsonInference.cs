using System.Globalization;
using PocketCsvReader.Ndjson.Configuration;

namespace PocketCsvReader.Ndjson;

/// <summary>Infers a tabular projection from a bounded sample of NDJSON records.</summary>
public sealed class NdjsonInference
{
    private readonly LabeledInferenceOptions _options;
    private readonly NdjsonReader _reader;

    public NdjsonInference(LabeledInferenceOptions? options = null, NdjsonDialectDescriptor? dialect = null)
    {
        _options = options ?? new();
        _options.Validate();
        _reader = new(new NdjsonProfile(dialect ?? new NdjsonDialectDescriptor(LineTerminator: "\n")));
    }

    public LabeledInferenceResult Infer(string filename)
    {
        using var stream = File.OpenRead(filename);
        return Infer(stream);
    }

    /// <summary>Samples the stream and leaves it open. Non-seekable input is consumed.</summary>
    public LabeledInferenceResult Infer(Stream stream)
        => LabeledInference.Infer(stream, _options, SampleStream);

    /// <summary>Samples the stream and returns a stream that replays the original input from the sampling start.</summary>
    public (LabeledInferenceResult Result, Stream Input) InferAndReplay(Stream stream, bool leaveOpen = false)
        => LabeledInference.InferAndReplay(stream, _options, leaveOpen, SampleStream);

    private LabeledInferenceResult SampleStream(Stream stream)
    {
        using var reader = _reader.ToDataReader(stream);
        return Sample(reader);
    }

    private LabeledInferenceResult Sample(NdjsonDataReader reader)
        => LabeledInference.Sample(reader, _options.MaximumRecords, (_, ordinal) => Classify(reader.GetRawString(ordinal)));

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
