using System.Globalization;
using PocketCsvReader.KeyValue.Configuration;

namespace PocketCsvReader.KeyValue;

/// <summary>Infers columns from a bounded sample of LTSV or logfmt records.</summary>
public sealed class KeyValueInference
{
    private readonly LabeledInference _inference;

    public KeyValueInference(KeyValueFormat format, LabeledInferenceOptions? options = null, bool inferTypes = false)
    {
        if (format is not (KeyValueFormat.Ltsv or KeyValueFormat.Logfmt))
            throw new ArgumentOutOfRangeException(nameof(format));
        options ??= new();
        options.Validate();
        var reader = new KeyValueReader(new KeyValueProfile(format));
        _inference = new(options, reader.ToDataReader,
            inferTextType: inferTypes ? static values => CsvInference.InferRuntimeType(values, CultureInfo.InvariantCulture) : null);
    }

    public LabeledInferenceResult Infer(string filename) => _inference.InferFile(filename);

    /// <summary>Samples the stream and leaves it open. Non-seekable input is consumed.</summary>
    public LabeledInferenceResult Infer(Stream stream) => _inference.Infer(stream);

    /// <summary>Samples the stream and returns a stream that replays the original input from the sampling start.</summary>
    public (LabeledInferenceResult Result, Stream Input) InferAndReplay(Stream stream, bool leaveOpen = false)
        => _inference.InferAndReplay(stream, leaveOpen);
}
