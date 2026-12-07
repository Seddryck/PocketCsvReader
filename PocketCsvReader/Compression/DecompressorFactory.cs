using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PocketCsvReader.Compression;
public class DecompressorFactory
{
    private enum Kind
    {
        Main,
        Alias
    }

    private Dictionary<string, (IDecompressor Decompressor, Kind Kind)> Decompressors { get; } = [];

    public IDecompressor GetDecompressor(string key)
    {
        if (Decompressors.TryGetValue(NormalizeKey(key), out var result))
            return result.Decompressor;
        throw new ArgumentOutOfRangeException(nameof(key), $"The compression '{key}' is not registered.");
    }

    protected virtual string NormalizeKey(string key)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentException("Key cannot be null or empty", nameof(key));
        key = key.ToLowerInvariant();
        if (key.Length > 0 && key[0] == '.')
            key = key.Substring(1);
        return key;
    }

    public DecompressorFactory(Action<DecompressorFactory> initialize)
        => initialize.Invoke(this);

    public void AddOrReplace(string key, IDecompressor decompressor)
    {
        key = NormalizeKey(key);
        if (!Decompressors.TryAdd(key, (decompressor, Kind.Main)))
            Decompressors[key] = (decompressor, Decompressors[key].Kind);
    }

    public void AddAlias(string targetKey, params string[] aliasKeys)
    {
        targetKey = NormalizeKey(targetKey);

        if (!Decompressors.TryGetValue(targetKey, out var target))
            throw new ArgumentException($"Target decompressor for key '{targetKey}' not found.");

        foreach (var alias in aliasKeys)
        {
            var aliasKey = NormalizeKey(alias);
            Decompressors[aliasKey] = (target.Decompressor, Kind.Alias);
        }
    }

    public void Clear()
        => Decompressors.Clear();

    internal static IDecompressor ForExtraction(string key)
    {
        var decompressor = Streaming().GetDecompressor(key);
        return decompressor is ZipDecompressor ? new ZipDecompressor(ZipDecompressor.DecompressForExtraction) : decompressor;
    }

    public static DecompressorFactory Streaming()
        => new ((factory) =>
            {
                factory.AddOrReplace("gz", GZipDecompressor.Streaming());
                factory.AddAlias("gz", "gzip");
                factory.AddOrReplace("deflate", DeflateDecompressor.Streaming());
                factory.AddAlias("deflate", "zz", "def");
                factory.AddOrReplace("brotli", BrotliDecompressor.Streaming());
                factory.AddAlias("brotli", "br");
                factory.AddOrReplace("zip", ZipDecompressor.Streaming());
                factory.AddAlias("zip", "zipfile");
            });
    public static DecompressorFactory Buffered()
        => new ((factory) =>
            {
                factory.AddOrReplace("gz", GZipDecompressor.Buffered());
                factory.AddAlias("gz", "gzip");
                factory.AddOrReplace("deflate", DeflateDecompressor.Buffered());
                factory.AddAlias("deflate", "zz", "def");
                factory.AddOrReplace("brotli", BrotliDecompressor.Buffered());
                factory.AddAlias("brotli", "br");
                factory.AddOrReplace("zip", ZipDecompressor.Buffered());
                factory.AddAlias("zip", "zipfile");
            });

    public string[] GetSupportedKeys()
        => Decompressors.Keys.Order().ToArray();

    public string[] GetSupportedCompressions()
    {
        var result = new List<string>();
        foreach (var kvp in Decompressors)
        {
            if (kvp.Value.Kind == Kind.Main)
                result.Add(kvp.Key);
        }
        return result.ToArray();
    }
    public string GetCompression(string alias)
    {
        if (!Decompressors.TryGetValue(NormalizeKey(alias), out var result))
            throw new ArgumentOutOfRangeException(nameof(alias), $"The compression '{alias}' is not registered.");
        if (result.Kind == Kind.Main)
            return alias;
        foreach (var kvp in Decompressors)
        {
            if (kvp.Value.Kind == Kind.Main && kvp.Value.Decompressor == result.Decompressor)
                return kvp.Key;
        }
        throw new ArgumentOutOfRangeException(nameof(alias), $"The compression '{alias}' is not registered.");
    }
}
