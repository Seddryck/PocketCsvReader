using System.Data;
using Apache.Arrow;
using NUnit.Framework;
using ParquetSharp;

namespace PocketCsvReader.Parquet.Testing;

public class ParquetReaderTests
{
    [Test]
    public void ReadsProjectedColumnsAcrossCompressedRowGroups()
    {
        using var stream = CreateFile();
        using var reader = new ParquetReader().ToDataReader(stream, ["Count", "Id"], leaveOpen: true);

        Assert.That(reader.HasRows, Is.True);
        Assert.That(reader.FieldCount, Is.EqualTo(2));
        Assert.That(reader.GetName(0), Is.EqualTo("Count"));
        Assert.That(reader.GetOrdinal("Id"), Is.EqualTo(1));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(int)));
        Assert.That(() => reader.GetValue(0), Throws.InvalidOperationException);

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(1), Is.EqualTo(1));
        Assert.That(reader.IsDBNull(0), Is.True);
        Assert.That(reader["Count"], Is.SameAs(DBNull.Value));

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(20));
        Assert.That(reader.Read(), Is.True);
        var values = new object[2];
        Assert.That(reader.GetValues(values), Is.EqualTo(2));
        Assert.That(values, Is.EqualTo(new object[] { 30, 3 }));
        Assert.That(reader.Read(), Is.False);
        Assert.That(reader.Read(), Is.False);
        Assert.That(() => reader.GetValue(0), Throws.InvalidOperationException);

        reader.Close();
        Assert.That(reader.IsClosed, Is.True);
        Assert.That(stream.CanRead, Is.True);
    }

    [Test]
    public void LoadsTypedDataTableFromFile()
    {
        using var stream = CreateFile();
        var filename = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(filename, stream.ToArray());
            using var reader = new ParquetReader().ToDataReader(filename);
            using var table = new DataTable();
            table.Load(reader);

            Assert.That(table.Columns.Cast<DataColumn>().Select(column => column.ColumnName),
                Is.EqualTo(new[] { "Id", "Name", "Count" }));
            Assert.That(table.Columns["Id"]!.AllowDBNull, Is.False);
            Assert.That(table.Columns["Count"]!.DataType, Is.EqualTo(typeof(int)));
            Assert.That(table.Rows.Count, Is.EqualTo(3));
            Assert.That(table.Rows[0]["Count"], Is.SameAs(DBNull.Value));
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public void EmptyFileHasSchemaAndNoRows()
    {
        using var stream = new MemoryStream();
        using (var writer = new ParquetFileWriter(stream, [new Column<int>("Id")], leaveOpen: true))
            writer.Close();

        stream.Position = 0;
        using var reader = new ParquetReader().ToDataReader(stream);
        Assert.That(reader.GetName(0), Is.EqualTo("Id"));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(int)));
        Assert.That(reader.HasRows, Is.False);
        Assert.That(reader.Read(), Is.False);
        Assert.That(reader.NextResult(), Is.False);
        reader.Close();
        Assert.That(stream.CanRead, Is.False);
    }

    [Test]
    public void RejectsUnknownProjectedColumn()
    {
        using var stream = CreateFile();
        Assert.That(() => new ParquetReader().ToDataReader(stream, ["Missing"], leaveOpen: true),
            Throws.ArgumentException);
        Assert.That(stream.CanRead, Is.True);
    }

    [Test]
    public void RejectsNestedSchema()
    {
        using var stream = new MemoryStream();
        using (var writer = new ParquetFileWriter(stream, [new Column<int[]>("Values")], leaveOpen: true))
            writer.Close();

        stream.Position = 0;
        Assert.That(() => new ParquetReader().ToDataReader(stream), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void ReadsBoundedArrowBatchesWithTypedValuesAndNulls()
    {
        using var stream = CreateFile();
        using var batches = new ParquetReader().ToArrowBatches(stream, batchSize: 2, leaveOpen: true).GetEnumerator();

        Assert.That(batches.MoveNext(), Is.True);
        using var first = batches.Current;
        Assert.That(first.Length, Is.EqualTo(2));
        Assert.That(first.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Id", "Name", "Count" }));
        Assert.That(((StringArray)first.Column(1)).GetString(1), Is.EqualTo("same"));
        Assert.That(((Int32Array)first.Column(2)).IsNull(0), Is.True);

        Assert.That(batches.MoveNext(), Is.True);
        using var second = batches.Current;
        Assert.That(second.Length, Is.EqualTo(1));
        Assert.That(((Int32Array)second.Column(0)).GetValue(0), Is.EqualTo(3));
        Assert.That(batches.MoveNext(), Is.False);
        Assert.That(stream.CanRead, Is.True);
        Assert.That(((Int32Array)first.Column(2)).GetValue(1), Is.EqualTo(20));
    }

    [Test]
    public void DisposingArrowEnumeratorEarlyClosesOwnedStream()
    {
        using var stream = CreateFile();
        var batches = new ParquetReader().ToArrowBatches(stream, batchSize: 1);
        Assert.That(stream.CanRead, Is.True);
        var enumerator = batches.GetEnumerator();
        Assert.That(enumerator.MoveNext(), Is.True);
        using var batch = enumerator.Current;
        enumerator.Dispose();

        Assert.That(stream.CanRead, Is.False);
        Assert.That(batch.Length, Is.EqualTo(1));
        Assert.That(((Int32Array)batch.Column(0)).GetValue(0), Is.EqualTo(1));
    }

    [Test]
    public void ReadsArrowBatchesFromFile()
    {
        using var stream = CreateFile();
        var filename = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(filename, stream.ToArray());
            using var batch = new ParquetReader().ToArrowBatches(filename).Single();
            Assert.That(batch.Length, Is.EqualTo(3));
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public void FailedArrowOpenClosesOwnedStream()
    {
        using var stream = new MemoryStream([0, 0, 0, 0]);
        using var batches = new ParquetReader().ToArrowBatches(stream).GetEnumerator();
        Assert.That(() => batches.MoveNext(), Throws.Exception);
        Assert.That(stream.CanRead, Is.False);
    }

    private static MemoryStream CreateFile()
    {
        var stream = new MemoryStream();
        ParquetSharp.Column[] columns = [new Column<int>("Id"), new Column<string>("Name"), new Column<int?>("Count")];
        using (var writer = new ParquetFileWriter(stream, columns, compression: Compression.Snappy, leaveOpen: true))
        {
            AppendGroup(writer, [1, 2], ["same", "same"], [null, 20]);
            AppendGroup(writer, [3], ["same"], [30]);
            writer.Close();
        }

        stream.Position = 0;
        return stream;
    }

    private static void AppendGroup(ParquetFileWriter writer, int[] ids, string[] names, int?[] counts)
    {
        using var group = writer.AppendRowGroup();
        using (var column = group.NextColumn().LogicalWriter<int>())
            column.WriteBatch(ids);
        using (var column = group.NextColumn().LogicalWriter<string>())
            column.WriteBatch(names);
        using (var column = group.NextColumn().LogicalWriter<int?>())
            column.WriteBatch(counts);
    }
}
