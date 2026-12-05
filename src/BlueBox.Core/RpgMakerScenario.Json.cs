using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class RpgMakerJsonReader
{
    private const int MaxDepth = 64;
    private const int MaxNodes = 1_000_000;
    private const int MaxStringSize = 1024 * 1024;

    internal static RpgDataNode Read(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length > RubyMarshalReader.MaximumBytes)
            throw new InvalidDataException("RPG Maker JSON 超出单文件字节预算。");
        int start = data.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        var reader = new Utf8JsonReader(data.AsSpan(start), new JsonReaderOptions { MaxDepth = MaxDepth });
        var budget = new Budget(start, token);
        try
        {
            if (!reader.Read()) throw budget.Invalid(ref reader, "缺少根值");
            var value = ReadValue(ref reader, budget);
            if (reader.Read()) throw budget.Invalid(ref reader, "根值后存在尾随数据");
            return value;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException or FormatException)
        {
            throw budget.Invalid(ref reader, "JSON 标记、编码或数值无效", ex);
        }
    }

    private static RpgDataNode ReadValue(ref Utf8JsonReader reader, Budget budget)
    {
        int offset = budget.Count(ref reader);
        object? value = reader.TokenType switch
        {
            JsonTokenType.StartObject => ReadObject(ref reader, budget),
            JsonTokenType.StartArray => ReadArray(ref reader, budget),
            JsonTokenType.String => ReadString(ref reader, budget),
            JsonTokenType.Number => ReadNumber(ref reader, budget),
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.Null => null,
            _ => throw budget.Invalid(ref reader, "不接受的 JSON 标记"),
        };
        return new(offset, value);
    }

    private static Dictionary<string, RpgDataNode> ReadObject(ref Utf8JsonReader reader, Budget budget)
    {
        var fields = new Dictionary<string, RpgDataNode>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            int nameOffset = budget.Count(ref reader);
            string key = ReadString(ref reader, budget);
            if (!reader.Read()) throw budget.Invalid(ref reader, "缺少属性值");
            var value = ReadValue(ref reader, budget);
            if (!fields.TryAdd(key, value))
                throw new InvalidDataException($"RPG Maker JSON @0x{nameOffset:X} 存在重复属性。");
        }
        if (reader.TokenType != JsonTokenType.EndObject)
            throw budget.Invalid(ref reader, "对象未结束");
        return fields;
    }

    private static List<RpgDataNode> ReadArray(ref Utf8JsonReader reader, Budget budget)
    {
        var values = new List<RpgDataNode>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            values.Add(ReadValue(ref reader, budget));
        if (reader.TokenType != JsonTokenType.EndArray)
            throw budget.Invalid(ref reader, "数组未结束");
        return values;
    }

    private static string ReadString(ref Utf8JsonReader reader, Budget budget)
    {
        if (reader.ValueSpan.Length > MaxStringSize)
            throw budget.Invalid(ref reader, "字符串超出长度预算");
        return reader.GetString()!;
    }

    private static object ReadNumber(ref Utf8JsonReader reader, Budget budget)
    {
        if (reader.TryGetInt64(out long integer)) return integer;
        if (reader.TryGetDouble(out double number) && double.IsFinite(number)) return number;
        throw budget.Invalid(ref reader, "不支持的数值范围");
    }

    private sealed class Budget(int start, CancellationToken token)
    {
        private int remaining = MaxNodes;
        internal int Count(ref Utf8JsonReader reader)
        {
            token.ThrowIfCancellationRequested();
            if (--remaining < 0) throw Invalid(ref reader, "超出节点预算");
            return Offset(ref reader);
        }
        private int Offset(ref Utf8JsonReader reader) => start + (int)reader.TokenStartIndex;
        internal InvalidDataException Invalid(ref Utf8JsonReader reader, string reason, Exception? inner = null) =>
            new($"RPG Maker JSON @0x{Offset(ref reader):X} {reason}。", inner);
    }
}
