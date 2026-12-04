using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Apache.Arrow;
using PocketCsvReader.Avro;
using Apache.Arrow.Types;
using Avro;
using Avro.File;
using Avro.Generic;
using Avro.IO;

namespace AvroComparison;

internal static class Program
{
    private const int Rows = 500_000;
    private const int BatchSize = 65_536;
    private const int Trials = 9;

    private static readonly RecordSchema AvroSchema = (RecordSchema)Avro.Schema.Parse("""
        {"type":"record","name":"Event","fields":[
          {"name":"id","type":"long"},
          {"name":"category","type":"int"},
          {"name":"amount","type":"double"},
          {"name":"active","type":"boolean"},
          {"name":"name","type":"string"},
          {"name":"note","type":["null","string"]}
        ]}
        """);

    private static readonly Apache.Arrow.Schema ArrowSchema = new Apache.Arrow.Schema.Builder()
        .Field(f => f.Name("id").DataType(Int64Type.Default).Nullable(false))
        .Field(f => f.Name("category").DataType(Int32Type.Default).Nullable(false))
        .Field(f => f.Name("amount").DataType(DoubleType.Default).Nullable(false))
        .Field(f => f.Name("active").DataType(BooleanType.Default).Nullable(false))
        .Field(f => f.Name("name").DataType(StringType.Default).Nullable(false))
        .Field(f => f.Name("note").DataType(StringType.Default).Nullable(true))
        .Build();

    private static readonly string[] Names = Enumerable.Range(0, 10_000)
        .Select(i => $"client-{i:D5}-café").ToArray();

    private static readonly string[] Notes = ["completed", "en attente", "überprüft", "再試行"];

    private static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"Rows={Rows}, batch size={BatchSize}, trials={Trials}, server GC={System.Runtime.GCSettings.IsServerGC}");

        if (args.Length != 0 && (args.Length != 2 || args[0] is not ("null" or "deflate") ||
            args[1] is not ("arrow" or "numeric" or "text")))
            throw new ArgumentException("Specify a codec (null or deflate) and workload (arrow, numeric or text), or omit both.");

        string? workload = args.Length == 0 ? null : args[1];
        foreach (var codec in args.Length == 0 ? new[] { "null", "deflate" } : [args[0]])
            RunCodec(codec, workload);
    }

    private static void RunCodec(string codec, string? workload)
    {
        byte[] input = Generate(codec);
        Console.WriteLine($"{codec}: {input.Length} input bytes");
        if (workload is null or "arrow")
        {
            ReadManaged(input, verify: true);
            ReadNative(input, verify: true);
            Console.WriteLine("Verified both readers against every generated field.");
            Compare("Arrow batches", input, ReadManaged, ReadNative);
        }
        if (workload is null or "numeric")
            CompareRows("Typed numeric row", input, readText: false);
        if (workload is null or "text")
            CompareRows("Numeric and string row", input, readText: true);
    }

    private static void CompareRows(string name, byte[] input, bool readText)
        => Compare(name, input, (bytes, _) => ReadManagedRows(bytes, readText),
            (bytes, _) => ReadNativeRows(bytes, readText));

    private static byte[] Generate(string codec)
    {
        using var bytes = new MemoryStream();
        using (var writer = DataFileWriter<GenericRecord>.OpenWriter(
            new GenericDatumWriter<GenericRecord>(AvroSchema), bytes, Codec.CreateCodecFromString(codec), true))
        {
            writer.SetSyncInterval(256 * 1024);
            var record = new GenericRecord(AvroSchema);
            for (int i = 0; i < Rows; i++)
            {
                record.Add(0, (long)i);
                record.Add(1, i % 127);
                record.Add(2, i * 0.125);
                record.Add(3, i % 2 == 0);
                record.Add(4, Names[i % Names.Length]);
                record.Add(5, i % 5 == 0 ? null : Notes[i % Notes.Length]);
                writer.Append(record);
            }
        }
        return bytes.ToArray();
    }

    private static int ReadManaged(byte[] input, bool verify = false)
    {
        using var reader = DataFileReader<GenericRecord>.OpenReader(new MemoryStream(input, writable: false),
            null!, static (writer, reader) => new ReusingDatumReader(writer, reader));
        int seen = 0;
        while (reader.HasNext())
        {
            var id = new Int64Array.Builder().Reserve(BatchSize);
            var category = new Int32Array.Builder().Reserve(BatchSize);
            var amount = new DoubleArray.Builder().Reserve(BatchSize);
            var active = new BooleanArray.Builder().Reserve(BatchSize);
            var name = new StringArray.Builder().Reserve(BatchSize);
            var note = new StringArray.Builder().Reserve(BatchSize);

            int length = 0;
            do
            {
                GenericRecord record = reader.Next();
                id.Append((long)record.GetValue(0));
                category.Append((int)record.GetValue(1));
                amount.Append((double)record.GetValue(2));
                active.Append((bool)record.GetValue(3));
                name.Append((string)record.GetValue(4));
                note.Append((string?)record.GetValue(5));
                length++;
            }
            while (length < BatchSize && reader.HasNext());

            using var batch = new RecordBatch(ArrowSchema,
                [id.Build(), category.Build(), amount.Build(), active.Build(), name.Build(), note.Build()], length);
            if (verify) Verify(batch, seen);
            seen += batch.Length;
        }

        return CheckRowCount(seen);
    }

    private static int ReadNative(byte[] input, bool verify = false)
    {
        int seen = 0;
        foreach (var batch in new AvroReader().ToArrowBatches(new MemoryStream(input, writable: false), BatchSize))
        {
            using (batch)
            {
                if (verify) Verify(batch, seen);
                seen += batch.Length;
            }
        }
        return CheckRowCount(seen);
    }

    private static int ReadManagedRows(byte[] input, bool readText)
    {
        using var reader = DataFileReader<GenericRecord>.OpenReader(new MemoryStream(input, writable: false),
            null!, static (writer, reader) => new ReusingDatumReader(writer, reader));
        long idTotal = 0;
        int textTotal = 0;
        int seen = 0;
        foreach (var row in reader.NextEntries)
        {
            idTotal += (long)row.GetValue(0);
            if (readText)
                textTotal += ((string)row.GetValue(4)).Length;
            seen++;
        }
        return CheckRows(seen, idTotal, textTotal, readText);
    }

    private static int ReadNativeRows(byte[] input, bool readText)
    {
        using var reader = new AvroReader().ToDataReader(new MemoryStream(input, writable: false),
            readText ? ["id", "name"] : ["id"]);
        long idTotal = 0;
        int textTotal = 0;
        int seen = 0;
        while (reader.Read())
        {
            idTotal += reader.GetInt64(0);
            if (readText)
                textTotal += reader.GetString(1).Length;
            seen++;
        }
        return CheckRows(seen, idTotal, textTotal, readText);
    }

    private static int CheckRows(int seen, long idTotal, int textTotal, bool readText)
    {
        if (idTotal != (long)Rows * (Rows - 1) / 2 || textTotal != (readText ? Rows * Names[0].Length : 0))
            throw new InvalidOperationException("Unexpected values in row scan.");
        return CheckRowCount(seen);
    }

    private static void Compare(string name, byte[] input, Func<byte[], bool, int> managedRead, Func<byte[], bool, int> nativeRead)
    {
        Console.WriteLine(name);
        for (int i = 0; i < 4; i++)
        {
            managedRead(input, false);
            nativeRead(input, false);
        }

        var managed = new Sample[Trials];
        var native = new Sample[Trials];
        for (int i = 0; i < Trials; i++)
        {
            if (i % 2 == 0)
            {
                managed[i] = Measure(managedRead, input);
                native[i] = Measure(nativeRead, input);
            }
            else
            {
                native[i] = Measure(nativeRead, input);
                managed[i] = Measure(managedRead, input);
            }
        }

        Print("managed", managed);
        Print("native", native);
        Console.WriteLine($"Median speedup: {Median(managed) / Median(native):F2}x");
    }

    private static int CheckRowCount(int count) =>
        count == Rows ? count : throw new InvalidOperationException($"Unexpected row count {count}.");

    private static void Verify(RecordBatch batch, int offset)
    {
        if (batch.ColumnCount != ArrowSchema.FieldsList.Count || batch.Length > BatchSize ||
            !batch.Schema.FieldsList.Select(f => (f.Name, f.DataType.TypeId, f.IsNullable))
                .SequenceEqual(ArrowSchema.FieldsList.Select(f => (f.Name, f.DataType.TypeId, f.IsNullable))))
            throw new InvalidOperationException("Unexpected output schema or batch size.");

        var id = (Int64Array)batch.Column(0);
        var category = (Int32Array)batch.Column(1);
        var amount = (DoubleArray)batch.Column(2);
        var active = (BooleanArray)batch.Column(3);
        var name = (StringArray)batch.Column(4);
        var note = (StringArray)batch.Column(5);
        for (int j = 0; j < batch.Length; j++)
        {
            int i = offset + j;
            if (id.GetValue(j) != i || category.GetValue(j) != i % 127 ||
                amount.GetValue(j) is not double actualAmount || !(Math.Abs(actualAmount - (i * 0.125)) < 1e-9) ||
                active.GetValue(j) != (i % 2 == 0) ||
                name.GetString(j) != Names[i % Names.Length] ||
                (note.IsNull(j) ? null : note.GetString(j)) != (i % 5 == 0 ? null : Notes[i % Notes.Length]))
                throw new InvalidOperationException($"Output differs at row {i}.");
        }
    }

    private static Sample Measure(Func<byte[], bool, int> run, byte[] input)
    {
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        run(input, false);
        double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return new(milliseconds, GC.GetAllocatedBytesForCurrentThread() - allocated);
    }

    private static double Median(Sample[] samples) =>
        samples.Select(s => s.Milliseconds).Order().ElementAt(samples.Length / 2);

    private static void Print(string name, Sample[] samples)
    {
        double median = Median(samples);
        long allocated = samples.Select(s => s.ManagedBytes).Order().ElementAt(samples.Length / 2);
        Console.WriteLine($"{name}: {median:F2} ms, {Rows / (median * 1000):F2} M rows/s, {allocated / 1048576.0:F2} MiB managed allocations");
        Console.WriteLine($"  trials (ms): {string.Join(", ", samples.Select(s => s.Milliseconds.ToString("F2")))}");
    }

    private sealed class ReusingDatumReader(Avro.Schema writer, Avro.Schema reader) : DatumReader<GenericRecord>
    {
        private readonly GenericDatumReader<GenericRecord> _inner = new(writer, reader);
        private GenericRecord? _record;
        public Avro.Schema ReaderSchema => _inner.ReaderSchema;
        public Avro.Schema WriterSchema => _inner.WriterSchema;

        public GenericRecord Read(GenericRecord reuse, Decoder decoder) => _record = _inner.Read(_record!, decoder);
    }

    private readonly record struct Sample(double Milliseconds, long ManagedBytes);
}
