using System.Globalization;
using PocketCsvReader.KeyValue.Configuration;

namespace PocketCsvReader.KeyValue;

/// <summary>Infers columns from a bounded sample of LTSV or logfmt records.</summary>
public sealed class KeyValueInference
{
    private readonly LabeledInferenceOptions _options;
    private readonly KeyValueReader _reader;
    private readonly bool _inferTypes;

    public KeyValueInference(KeyValueFormat format, LabeledInferenceOptions? options = null, bool inferTypes = false)
    {
        if (format is not (KeyValueFormat.Ltsv or KeyValueFormat.Logfmt))
            throw new ArgumentOutOfRangeException(nameof(format));
        _options = options ?? new();
        _options.Validate();
        _reader = new(new KeyValueProfile(format));
        _inferTypes = inferTypes;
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

    private LabeledInferenceResult Sample(KeyValueDataReader reader)
        => LabeledInference.Sample(reader, _options.MaximumRecords,
            inferTextType: !_inferTypes ? null : values => CsvInference.InferRuntimeType(values, CultureInfo.InvariantCulture));
}
