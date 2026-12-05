using System.Globalization;

namespace BlueBox.Core;

internal static partial class NitroplusScenario
{
    private readonly record struct Location(int Start, int Line);
    private sealed record VoiceTag(string Speaker, string? Path, Location At);
    private sealed record Fragment(string Text, string Section, string SectionEvidence, Location At, VoiceTag? Voice);
    private sealed record Resource(string Path, string Category, string Operation, Location At);

    // Older N2System audio uses .ogg for suffixless names. Retain the authored reference
    // and require a unique exported member across the documented spellings.
    internal static IEnumerable<string> ResourceNames(string path, string category)
    {
        yield return path;
        if (category is "语音" or "音乐" or "音效" && !Path.HasExtension(path))
            yield return path + ".ogg";
    }

    internal static void Read(StaticScenarioContext context)
    {
        foreach (var source in context.Sources)
        {
            context.Token.ThrowIfCancellationRequested();
            try
            {
                var decoded = StaticScenarioText.Decode(source.Data, context.Token);
                var reader = new Reader(decoded.Text, context.Token);
                reader.ReadDocument();
                foreach (string pending in reader.Pending)
                    context.Pending(source.Member + " · " + pending);
                if (reader.Fragments.Count == 0 && reader.Resources.Count == 0)
                {
                    context.Reject(source, "没有通过核验的 NSS 静态台词或资源用途。");
                    continue;
                }

                foreach (var resource in reader.Resources)
                    context.Use(source, resource.Path, resource.Category, resource.Operation, decoded.ByteOffset(resource.At.Start));
                foreach (var fragment in reader.Fragments)
                {
                    context.Token.ThrowIfCancellationRequested();
                    var line = context.AddLine(source, fragment.Text, fragment.Voice?.Speaker ?? "",
                        decoded.ByteOffset(fragment.At.Start), fragment.At.Line, fragment.Section, fragment.SectionEvidence);
                    if (fragment.Voice is { Path: not null } voice)
                        context.Use(source, voice.Path, "语音", "<voice>", decoded.ByteOffset(voice.At.Start), line, lineNumber: voice.At.Line);
                }
                context.Parsed(source);
            }
            catch (InvalidDataException error)
            {
                context.Reject(source, error.Message);
            }
        }
    }

    private static string? LiteralMember(string value) =>
        value.IndexOfAny(['$', '#', '@', '%', '{', '}']) < 0 ? StaticScenarioFiles.Member(value) : null;

    private sealed partial class Reader
    {
        internal List<Fragment> Fragments { get; } = [];
        internal List<Resource> Resources { get; } = [];
        internal HashSet<string> Pending { get; } = new(StringComparer.Ordinal);

        private string? ReadCommand(List<Lexeme> statement, HashSet<string> parameters, string? choice)
        {
            if (statement.Count == 0) return choice;
            var command = statement[0];
            if (command.Kind != LexemeKind.Word) return null;
            string operation = command.Value;
            if (operation is "CreateTextureEX" or "CreateSE" or "CreateBGM" or "MusicStart")
            {
                Pending.Add(operation + " 的原生资源参数待核。");
                return null;
            }
            if (operation == "SetStream")
            {
                Pending.Add("SetStream 操作现有对象，无法单独证明资源用途。");
                return null;
            }
            if (operation is not ("CreateSound" or "CreateChoice" or "CreateTexture" or "CreateClipTexture" or "CreateMovie" or "LoadImage"))
                return null;

            if (ReadArguments(statement, parameters) is not { } args)
            {
                Pending.Add(operation + " 含动态或超出支持范围的参数。");
                return null;
            }

            switch (operation)
            {
                case "CreateChoice" when args is [var name] && LiteralPath(name) is { } handle:
                    return handle;
                case "CreateSound" when args is [var sound, var kind, var file] &&
                    LiteralPath(sound) != null && AudioCategory(kind.Value) is { } category && LiteralPath(file) is { } audioPath:
                    Resources.Add(new(audioPath, category, operation, command.At));
                    break;
                case "CreateMovie" when args.Length is 7 or 8 && LiteralPath(args[0]) != null &&
                    Placement(args) && IsBoolean(args[4]) && IsBoolean(args[5]) && (args.Length == 7 || IsBoolean(args[7])) &&
                    LiteralPath(args[6]) is { } moviePath && Path.HasExtension(moviePath):
                    Resources.Add(new(moviePath, "视频", operation, command.At));
                    break;
                case "CreateTexture" or "CreateClipTexture":
                    int argumentCount = operation == "CreateTexture" ? 5 : 9;
                    if (args.Length == argumentCount && Placement(args) &&
                        (argumentCount == 5 || args[4..8].All(value => IsNumber(value, unsigned: true))) &&
                        LiteralPath(args[^1]) is { } imagePath && Path.HasExtension(imagePath) &&
                        LiteralPath(args[0]) is { } texture)
                    {
                        // These children are dispatched by the engine's choice control as its visible states.
                        // Keep the proof within the consecutive literal calls in this code block.
                        if (choice != null && IsChoiceImage(choice, texture))
                        {
                            Resources.Add(new(imagePath, "界面", operation, command.At));
                            return choice;
                        }
                        Pending.Add(operation + " 的静态纹理缺少可验证的细分用途。");
                        break;
                    }
                    goto default;
                case "LoadImage" when args is [var target, var source] && LiteralPath(target) != null && LiteralPath(source) != null:
                    Pending.Add("LoadImage 的静态图像缺少可验证的细分用途。");
                    break;
                default:
                    Pending.Add(operation + " 含动态或超出支持范围的参数。");
                    break;
            }
            return null;
        }

        private static Lexeme[]? ReadArguments(List<Lexeme> statement, HashSet<string> parameters)
        {
            if (statement.Count < 3 || !statement[1].IsSymbol("(") || !statement[^1].IsSymbol(")"))
                return null;
            if (statement.Count == 3) return [];
            var arguments = new List<Lexeme>();
            int end = statement.Count - 1;
            for (int at = 2; at < end; at++)
            {
                var arg = statement[at];
                if (arg.IsSymbol("-") && at + 1 < end && IsNumber(statement[at + 1], unsigned: true))
                {
                    var number = statement[++at];
                    arg = new(LexemeKind.Word, "-" + number.Value, arg.At);
                }
                if (arg.Kind == LexemeKind.Symbol || parameters.Contains(arg.Value)) return null;
                arguments.Add(arg);
                if (at + 1 == end) break;
                if (!statement[++at].IsSymbol(",") || at + 1 == end) return null;
            }
            return arguments.ToArray();
        }

        private static string? LiteralPath(Lexeme value) => value.Kind == LexemeKind.Quoted
            ? LiteralMember(value.Value) : null;

        private static string? AudioCategory(string value) => value.ToUpperInvariant() switch
        {
            "BGM" => "音乐",
            "SE" => "音效",
            "VOICE" => "语音",
            _ => null,
        };

        private static bool IsChoiceImage(string choice, string texture)
        {
            if (texture.Length <= choice.Length || texture[choice.Length] != '/' ||
                !texture.StartsWith(choice, StringComparison.Ordinal)) return false;
            ReadOnlySpan<char> child = texture.AsSpan(choice.Length + 1);
            int slash = child.IndexOf('/');
            return slash > 0 && slash + 1 < child.Length && child[(slash + 1)..].IndexOf('/') < 0 &&
                child[..slash] is "MouseUsual" or "MouseOver" or "MouseClick";
        }

        private static bool Placement(Lexeme[] args) => IsNumber(args[1]) && Coordinate(args[2]) && Coordinate(args[3]);

        private static bool Coordinate(Lexeme arg) => IsNumber(arg) || arg.Kind == LexemeKind.Word &&
            arg.Value.ToUpperInvariant() is "LEFT" or "RIGHT" or "CENTER" or "TOP" or "BOTTOM" or "MIDDLE";

        private static bool IsNumber(Lexeme arg, bool unsigned = false) => arg.Kind == LexemeKind.Word &&
            int.TryParse(arg.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) && (!unsigned || value >= 0);

        private static bool IsBoolean(Lexeme arg) => arg.Kind == LexemeKind.Word && arg.Value is "true" or "false";
    }
}
