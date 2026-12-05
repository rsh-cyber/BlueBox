using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class NscripterScenario
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private sealed record Script(StaticScenarioSource Source, Encoding Encoding, string Text, int BomLength);

    internal static void Read(StaticScenarioContext context)
    {
        var sources = SelectStream(context);
        if (sources.Count == 0) return;
        if (!TryDecode(sources, context.Token, out var scripts, out string reason))
        {
            RejectStream(context, sources, reason);
            return;
        }

        var statements = scripts.SelectMany(script => Scan(script, context.Token)).ToArray();
        int define = Array.FindIndex(statements, statement => statement.IsLabel("define"));
        int game = Array.FindIndex(statements, statement => statement.IsCommand("game", ""));
        int start = Array.FindIndex(statements, statement => statement.IsLabel("start"));
        if (define < 0 || game <= define || start <= game ||
            statements.Where(statement => statement.Kind == StatementKind.Label)
                .GroupBy(statement => statement.Name, Names).Any(group => group.Skip(1).Any()))
        {
            RejectStream(context, sources, "缺少可核验的 *define、game、*start 程序块或存在重名标签");
            return;
        }

        var settings = ReadSettings(statements.AsSpan(define + 1, game - define - 1));
        if (!IsBuiltInCall(statements[game], settings))
        {
            RejectStream(context, sources, "game 被自定义命令覆盖，程序块入口待核");
            return;
        }
        if (!statements.Skip(start + 1).Any(statement => IsProgramStatement(statement, settings)))
        {
            RejectStream(context, sources, "程序块没有通过语法检查的静态正文或指令");
            return;
        }
        foreach (var source in sources) context.Parsed(source);

        var headerSources = statements.Take(start + 1).Select(statement => statement.Script.Source).Distinct().ToArray();
        ReadProgram(context, statements, start, settings, headerSources);
    }

    private static IReadOnlyList<StaticScenarioSource> SelectStream(StaticScenarioContext context)
    {
        var byName = context.Sources.ToLookup(source => source.Member, Names);
        bool Exists(string name) => byName.Contains(name) || context.UnavailableMembers.Contains(name);
        StaticScenarioSource? ReadSingle(string name)
        {
            var matches = byName[name].Take(2).ToArray();
            if (matches.Length == 1 && !context.UnavailableMembers.Contains(name)) return matches[0];
            context.Pending($"NScripter 入口脚本 {name} 重名或原件无法核验，脚本流待核");
            return null;
        }

        // Standard ONScripter tries the unpadded name before the padded name at each index.
        string? entry = new[] { "0.txt", "00.txt", "nscr_sec.dat", "nscript.___", "nscript.dat" }.FirstOrDefault(Exists);
        if (entry is null)
        {
            if (context.Sources.Count != 0 || context.UnavailableMembers.Count != 0)
                context.Pending("NScripter 缺少可核验的根目录 0.txt、00.txt 或 nscript.dat 入口");
            return [];
        }
        if (ReadSingle(entry) is not { } first) return [];
        if (entry == "nscript.dat") return [first];
        if (entry is not ("0.txt" or "00.txt"))
        {
            context.Reject(first, $"NScripter 优先入口 {entry} 使用待核的脚本变体");
            return [];
        }

        var result = new List<StaticScenarioSource> { first };
        bool gap = false;
        for (int number = 1; number < 100; number++)
        {
            string unpadded = number.ToString(CultureInfo.InvariantCulture) + ".txt";
            string padded = number.ToString("D2", CultureInfo.InvariantCulture) + ".txt";
            string? name = Exists(unpadded) ? unpadded : Exists(padded) ? padded : null;
            if (name is null)
            {
                gap = true;
                continue;
            }
            if (gap)
            {
                context.Pending($"NScripter 编号脚本 {name} 位于缺号之后，连续脚本流范围待核");
                continue;
            }
            if (ReadSingle(name) is not { } next) return [];
            result.Add(next);
        }
        return result;
    }

    private static void RejectStream(StaticScenarioContext context, IEnumerable<StaticScenarioSource> sources, string reason)
    {
        foreach (var source in sources) context.Reject(source, $"NScripter {reason}");
    }

    private static bool TryDecode(IReadOnlyList<StaticScenarioSource> sources, CancellationToken token, out Script[] scripts, out string reason)
    {
        var bytes = new byte[sources.Count][];
        bool hasBom = false;
        for (int i = 0; i < sources.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            bytes[i] = source.Data;
            if (Names.Equals(source.Member, "nscript.dat"))
            {
                bytes[i] = (byte[])source.Data.Clone();
                for (int j = 0; j < bytes[i].Length; j++) bytes[i][j] ^= 0x84;
            }
            hasBom |= bytes[i].AsSpan().StartsWith(Utf8Bom);
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding[] encodings = hasBom ? [Utf8] : [Utf8, StrictEncoding(932), StrictEncoding(936)];
        scripts = [];
        reason = "脚本流未通过 UTF-8、CP932 或 GBK 严格解码和文本检查";
        foreach (var encoding in encodings)
        {
            var alternative = new Script[sources.Count];
            int i = 0;
            for (; i < sources.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                int bomLength = bytes[i].AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
                string decoded;
                try
                {
                    decoded = encoding.GetString(bytes[i].AsSpan(bomLength));
                    if (encoding.GetByteCount(decoded) != bytes[i].Length - bomLength) break;
                }
                catch (Exception error) when (error is DecoderFallbackException or EncoderFallbackException) { break; }
                if (!IsScriptText(decoded)) break;
                alternative[i] = new Script(sources[i], encoding, decoded, bomLength);
            }
            if (i != alternative.Length) continue;
            if (scripts.Length == 0)
            {
                scripts = alternative;
                continue;
            }
            if (!scripts.Select(script => script.Text).SequenceEqual(alternative.Select(script => script.Text), StringComparer.Ordinal))
            {
                reason = "脚本流存在不同的合法文字解码，编码待核";
                scripts = [];
                return false;
            }
        }
        return scripts.Length != 0;
    }

    private static Encoding StrictEncoding(int codePage) =>
        Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static bool IsScriptText(string text)
    {
        foreach (char value in text)
        {
            if (value is '\t' or '\r' or '\n' || value is >= ' ' and <= '~') continue;
            if (value is '\uFFFD' or '\uFFFE' or '\uFFFF' or '\uFEFF' || char.IsControl(value) ||
                char.GetUnicodeCategory(value) == UnicodeCategory.PrivateUse) return false;
        }
        return true;
    }
}
