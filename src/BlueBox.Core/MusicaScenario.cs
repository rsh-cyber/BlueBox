using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static class MusicaScenario
{
    private static readonly Encoding Japanese = Encoding.GetEncoding(DataJson.Japanese.CodePage,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    internal static bool Read(StaticScenarioContext context)
    {
        bool reclassified = false;
        foreach (var source in context.Sources)
        {
            try
            {
                ReadScript(context, source);
                context.Parsed(source, Japanese.CodePage);
                if (source.Asset.Kind != "script")
                {
                    source.Asset.Kind = "script";
                    source.Asset.Category = "脚本与配置";
                    reclassified = true;
                }
            }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
            {
                context.Reject(source, error.Message);
            }
        }
        return reclassified;
    }

    private static void ReadScript(StaticScenarioContext context, StaticScenarioSource source)
    {
        string section = Path.GetFileNameWithoutExtension(source.Member);
        string sectionEvidence = "Musica .sc · " + source.Member;
        bool scene = false;
        int offset = 0, sourceLine = 0;
        while (offset < source.Data.Length)
        {
            context.Token.ThrowIfCancellationRequested();
            sourceLine++;
            var raw = source.Data.AsSpan(offset);
            int end = raw.IndexOfAny((byte)'\r', (byte)'\n');
            string decoded = Japanese.GetString(end < 0 ? raw : raw[..end]);
            if (decoded.Any(ch => ch != '\t' && char.IsControl(ch)))
                throw new InvalidDataException($"第 {sourceLine} 行含有剧本不支持的控制字符。");
            var line = decoded.AsSpan().TrimStart();
            int start = offset + Japanese.GetByteCount(decoded.AsSpan(0, decoded.Length - line.Length));
            offset += end < 0 ? raw.Length : end + (raw[end..].StartsWith("\r\n"u8) ? 2 : 1);
            if (line.IsEmpty || line[0] != '.') continue;

            var args = line;
            switch (Next(ref args))
            {
                case ".message":
                    Message(context, source, line, start, sourceLine, section, sectionEvidence);
                    scene = true;
                    break;
                case ".select":
                    scene |= Choices(context, source, line, args, start, sourceLine, section, sectionEvidence);
                    break;
                case ".stage":
                    if (StageTarget(args) is { } stage)
                    {
                        context.Use(source, stage, StageCategory(stage), ".stage", start);
                        scene = true;
                    }
                    break;
                case ".char":
                    if (LoadTarget(args) is { } portrait)
                    {
                        context.Use(source, portrait, "立绘", ".char load", start);
                        scene = true;
                    }
                    break;
                case ".animation":
                    if (LoadTarget(args) is { } animation && AnimationCategory(animation) is { } category)
                    {
                        foreach (string frame in context.MusicaFrames(animation))
                            context.Use(source, frame, category, ".animation load", start);
                        scene = true;
                    }
                    break;
                case ".movie":
                    Next(ref args);
                    scene |= Media(context, source, Next(ref args), "视频", ".movie", start);
                    break;
                case ".playBGM":
                    scene |= Media(context, source, Next(ref args), "音乐", ".playBGM", start);
                    break;
                case ".playSE":
                case ".playSE2":
                    string effectOperation = line.StartsWith(".playSE2", StringComparison.Ordinal) ? ".playSE2" : ".playSE";
                    scene |= Media(context, source, Next(ref args), "音效", effectOperation, start);
                    break;
                case ".playVoice":
                    scene |= Media(context, source, Next(ref args), "语音", ".playVoice", start);
                    break;
            }
        }
        if (!scene) throw new InvalidDataException("未找到 Musica 剧本台词或资源指令。");
    }

    private static void Message(StaticScenarioContext context, StaticScenarioSource source, ReadOnlySpan<char> line,
        int offset, int sourceLine, string section, string sectionEvidence)
    {
        string[] fields = line.ToString().Split('\t', 5);
        if (fields.Length != 5 || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int id) || fields[4].Length == 0)
            throw new InvalidDataException($"第 {sourceLine} 行的 .message 制表符字段无效。");
        string speaker = fields[3].Trim();
        string text = fields[4].Replace("\\n", "\n", StringComparison.Ordinal);
        var dialogue = context.AddLine(source, text, speaker, offset, sourceLine, section, sectionEvidence,
            speaker.Length == 0 ? "narration" : "dialogue");
        dialogue.TextId = id;
        dialogue.SpeakerBindingStatus = speaker.Length == 0 ? "narrator" : "named";
        if (Member(fields[2]) is { } voice)
            context.Use(source, voice, "语音", ".message", offset, dialogue, lineNumber: sourceLine, rawId: fields[1]);
    }

    private static bool Choices(StaticScenarioContext context, StaticScenarioSource source, ReadOnlySpan<char> line,
        ReadOnlySpan<char> args, int offset, int sourceLine, string section, string sectionEvidence)
    {
        bool found = false;
        while (!(args = args.TrimStart()).IsEmpty)
        {
            int start = line.Length - args.Length;
            var option = Next(ref args);
            int delimiter = option.LastIndexOf(':');
            if (delimiter <= 0 || delimiter == option.Length - 1) continue;
            context.AddLine(source, option[..delimiter].ToString(), "", offset + Japanese.GetByteCount(line[..start]),
                sourceLine, section, sectionEvidence, "choice");
            found = true;
        }
        return found;
    }

    private static bool Media(StaticScenarioContext context, StaticScenarioSource source, ReadOnlySpan<char> arg,
        string category, string operation, int offset)
    {
        // Musica sound commands allow a position/volume pair after the filename.
        int bracket = arg.IndexOf('[');
        if (bracket > 0 && arg[^1] == ']') arg = arg[..bracket];
        if (Member(arg) is not { } name) return false;
        context.Use(source, name, category, operation, offset);
        return true;
    }

    private static string? LoadTarget(ReadOnlySpan<char> args) => Next(ref args).SequenceEqual("load") &&
        int.TryParse(Next(ref args), NumberStyles.None, CultureInfo.InvariantCulture, out _) ? Member(Next(ref args)) : null;

    private static string? StageTarget(ReadOnlySpan<char> args)
    {
        var slot = Next(ref args);
        if (!slot.SequenceEqual("*") && !int.TryParse(slot, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return null;
        string? image = Member(Next(ref args));
        return image != null && int.TryParse(Next(ref args), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) &&
            int.TryParse(Next(ref args), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ? image : null;
    }

    private static string? Member(ReadOnlySpan<char> arg) => arg.IsEmpty || arg.SequenceEqual("*")
        ? null : StaticScenarioFiles.Member(arg.ToString());

    private static ReadOnlySpan<char> Next(ref ReadOnlySpan<char> args)
    {
        args = args.TrimStart();
        int end = 0;
        while (end < args.Length && !char.IsWhiteSpace(args[end])) end++;
        var token = args[..end];
        args = args[end..];
        return token;
    }

    private static string StageCategory(string path) => Path.GetFileName(path).StartsWith("event", StringComparison.OrdinalIgnoreCase) ? "CG" : "背景";

    private static string? AnimationCategory(string path) => path.ToLowerInvariant() switch
    {
        var name when name.StartsWith("anim/bg/", StringComparison.Ordinal) => "背景",
        var name when name.StartsWith("anim/char/", StringComparison.Ordinal) => "立绘",
        var name when name.StartsWith("anim/cg/", StringComparison.Ordinal) => "CG",
        var name when name.StartsWith("anim/title", StringComparison.Ordinal) => "界面",
        _ => null,
    };

    internal static string? ArchiveCategory(AssetRecord asset) => (asset.Kind, Bank(asset)) switch
    {
        ("image", "bg") => StageCategory(asset.Name),
        ("image", "st") => AnimationCategory(asset.Name) ?? "立绘",
        ("image", "sys") => "界面",
        ("audio", "voice" or "pmvoice") => "语音",
        ("audio", "bgm" or "pmbgm") => "音乐",
        ("audio", "se" or "pmse") => "音效",
        _ => null,
    };

    internal static bool MatchesBank(AssetRecord asset, string category) => category switch
    {
        "语音" => asset.Kind == "audio" && Bank(asset) is "voice" or "pmvoice",
        "音乐" => asset.Kind == "audio" && Bank(asset) is "bgm" or "pmbgm",
        "音效" => asset.Kind == "audio" && Bank(asset) is "se" or "pmse",
        "视频" => asset.Kind == "video" && Bank(asset) == "mov",
        _ => asset.Kind == "image",
    };

    private static string Bank(AssetRecord asset) => LegacyArchives.PazBank(Path.GetFileNameWithoutExtension(asset.Package));
}
