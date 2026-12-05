namespace BlueBox.Core;

internal static partial class NscripterScenario
{
    private sealed record Resource(string Path, string Category, int Sprite = -1);

    private static void ReadProgram(StaticScenarioContext context, Statement[] statements, int start, Settings settings,
        IReadOnlyList<StaticScenarioSource> headerSources)
    {
        Statement section = statements[start];
        bool customTextWait = HasCustomTextWait(statements);
        bool sectionEnded = false;

        DialogueLine Add(Statement statement, Fragment fragment) => context.AddLine(statement.Script.Source, fragment.Text, "",
            fragment.Offset, statement.Line, section.Name, $"{section.Script.Source.Asset.Id} @0x{section.Offset:X} *{section.Name}");
        void Use(Statement statement, Resource resource, string operation, DialogueLine? dialogue = null) =>
            context.Use(statement.Script.Source, resource.Path, resource.Category, "NScripter " + operation, statement.Offset,
                dialogue, headerSources, statement.Line);

        for (int i = start + 1; i < statements.Length; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            Statement statement = statements[i];
            if (statement.Kind == StatementKind.Label)
            {
                section = statement;
                sectionEnded = false;
                continue;
            }
            if (sectionEnded) continue;
            if (statement.Kind == StatementKind.Barrier && IsBuiltInCall(statement, settings))
            {
                if (EndsSection(statement)) sectionEnded = true;
                if (BuiltIn(statement.Name) is "if" or "notif")
                    context.Pending($"{statement.Script.Source.Member} · 条件指令同一行的后续内容待核");
            }
            if (statement.Kind == StatementKind.Display)
            {
                if (TryText(statement, settings, out var fragments, out _))
                    foreach (var fragment in fragments) Add(statement, fragment);
                else Pending(context, statement, "动态或未支持的显示标记");
                continue;
            }

            if (!IsResourceCommand(BuiltIn(statement.Name))) continue;
            if (statement.Kind != StatementKind.Command || !IsBuiltInCall(statement, settings) ||
                !TryResource(statement, out var resource))
            {
                Pending(context, statement, "资源调用参数、动态表达式或自定义命令待核");
                continue;
            }
            if (resource is null) continue;
            if (resource.Category == "语音")
            {
                bool competingClip = i > start + 1 && Adjacent(statements[i - 1], statement) &&
                    IsPossibleClip(BuiltIn(statements[i - 1].Name));
                if (!customTextWait && !competingClip && i + 1 < statements.Length &&
                    statements[i + 1].Kind == StatementKind.Display && Adjacent(statement, statements[i + 1]) &&
                    TryText(statements[i + 1], settings, out var fragments, out bool oneWait) && oneWait)
                {
                    Statement display = statements[++i];
                    var dialogue = Add(display, fragments[0]);
                    if (BuiltIn(statement.Name) == "dwave")
                        context.VoiceCandidate(statement.Script.Source, resource.Path,
                            $"NScripter {statement.Name} 0 · 语音等待通道 · 相邻单一显示段 @0x{dialogue.ScriptOffset:X}",
                            statement.Offset, dialogue, statement.Line);
                    else
                        Use(statement, resource, $"{statement.Name} · 相邻单一显示段 @0x{dialogue.ScriptOffset:X}", dialogue);
                }
                else Pending(context, statement, "语音通道缺少可核验的相邻单一显示段");
                continue;
            }
            if (resource.Sprite >= 0 && i + 1 < statements.Length)
            {
                Statement button = statements[i + 1];
                if (button.Kind == StatementKind.Command && BuiltIn(button.Name) == "spbtn" && Adjacent(statement, button) &&
                    IsBuiltInCall(button, settings) && TryButton(button.Value, resource.Sprite))
                {
                    Use(statement, resource with { Category = "界面" },
                        $"{statement.Name} → {button.Name} {button.Value} @0x{button.Offset:X}");
                    continue;
                }
            }
            Use(statement, resource, statement.Name);
        }
    }

    private static bool HasCustomTextWait(IEnumerable<Statement> statements) => statements.Any(statement =>
    {
        string name = BuiltIn(statement.Name);
        if (name is "clickstr" or "linepage" or "autoclick" or "textgosub" or "pretextgosub" or "luacall") return true;
        return name is "if" or "notif" && (statement.Value.Contains("textgosub", StringComparison.OrdinalIgnoreCase) ||
            statement.Value.Contains("clickstr", StringComparison.OrdinalIgnoreCase) ||
            statement.Value.Contains("linepage", StringComparison.OrdinalIgnoreCase) ||
            statement.Value.Contains("autoclick", StringComparison.OrdinalIgnoreCase));
    });

    private static bool Adjacent(Statement first, Statement second) => first.Script.Source == second.Script.Source &&
        second.Line - first.Line is 0 or 1;

    private static bool IsBuiltInCall(Statement statement, Settings settings) => statement.Name.StartsWith('_') ||
        !settings.UnknownSubroutines && !settings.Shadowed.Contains(statement.Name);

    private static void Pending(StaticScenarioContext context, Statement statement, string reason) =>
        context.Pending($"{statement.Script.Source.Member} 第 {statement.Line} 行 @0x{statement.Offset:X} · {reason}");

    private static bool IsPossibleClip(string name) => IsNumberedVoice(name) || name is "wave" or "waveloop" or "dwave" or
        "dwaveloop" or "dwaveplay" or "dwaveplayloop" or "dwaveload";

    private static bool IsResourceCommand(string name) => IsNumberedVoice(name) || name is
        "bg" or "ld" or "lsp" or "lsph" or "btndef" or "setwindow2" or "bgm" or "wave" or "dwave";

    private static bool TryResource(Statement statement, out Resource? resource)
    {
        resource = null;
        string name = BuiltIn(statement.Name);
        if (IsNumberedVoice(name))
        {
            if (statement.Value.Length != 0) return false;
            resource = new("voice/" + name[2..] + ".wav", "语音");
            return true;
        }

        string[] args = Arguments(statement.Value);
        string? path;
        string category;
        int sprite = -1;
        switch (name)
        {
            case "bg" when HasEffect(args, 1):
                string background = Literal(args[0]) ?? args[0];
                if (IsColor(background) || Names.Equals(background, "black") || Names.Equals(background, "white")) return true;
                path = ImagePath(args[0]);
                category = "背景";
                break;
            case "ld" when HasEffect(args, 2) && args[0].ToLowerInvariant() is "l" or "c" or "r":
                path = ImagePath(args[1]);
                category = "立绘";
                break;
            case "lsp" or "lsph" when args.Length is 4 or 5 && Int(args[0], out sprite) && sprite is >= 0 and <= 999 &&
                    Int(args[2], out _) && Int(args[3], out _) &&
                    (args.Length == 4 || Int(args[4], out int opacity) && opacity is >= 0 and <= 255):
                path = ImagePath(args[1]);
                category = "场景图像";
                break;
            case "btndef" when args.Length == 1:
                if (Names.Equals(Literal(args[0]) ?? args[0], "clear")) return true;
                path = ImagePath(args[0]);
                category = "界面";
                break;
            case "setwindow2" when args.Length == 1:
                if (IsColor(Literal(args[0]) ?? args[0])) return true;
                path = ImagePath(args[0]);
                category = "界面";
                break;
            case "bgm" when args.Length == 1 && Literal(args[0]) is { } music && !music.StartsWith('('):
                path = music;
                category = "音乐";
                break;
            case "wave" when args.Length == 1:
                path = Literal(args[0]);
                category = "音效";
                break;
            case "dwave" when args.Length == 2 && Int(args[0], out int channel) && channel is >= 0 and <= 199:
                path = Literal(args[1]);
                // Channel zero supplies a voice-wait candidate. The dedicated dv protocol can prove a voice association.
                category = channel == 0 ? "语音" : "音效";
                break;
            default:
                return false;
        }
        if (path is null || StaticScenarioFiles.Member(path) is null) return false;
        resource = new(path, category, sprite);
        return true;
    }

    private static bool HasEffect(string[] args, int offset) => args.Length > offset && args.Length <= offset + 3 &&
        Int(args[offset], out int effect) && effect is >= 0 and <= 255 &&
        (args.Length == offset + 1 || Int(args[offset + 1], out int duration) && duration >= 0) &&
        (args.Length < offset + 3 || Literal(args[offset + 2]) is not null);

    private static bool TryButton(string arguments, int sprite)
    {
        string[] args = Arguments(arguments);
        return args.Length == 2 && Int(args[0], out int target) && target == sprite && Int(args[1], out int button) && button > 0;
    }

    private static string[] Arguments(string text)
    {
        var args = new List<string>();
        bool quoted = false;
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '"') quoted = !quoted;
            if (text[i] != ',' || quoted) continue;
            args.Add(text[start..i].Trim());
            start = i + 1;
        }
        args.Add(text[start..].Trim());
        return args.ToArray();
    }

    private static string? Literal(string text) => text.Length > 2 && text[0] == '"' && text[^1] == '"' &&
        !text.AsSpan(1, text.Length - 2).Contains('"') ? text[1..^1] : null;

    private static string? ImagePath(string argument)
    {
        if (Literal(argument) is not { } path || IsColor(path)) return null;
        if (!path.StartsWith(':')) return path;
        int separator = path.IndexOf(';');
        if (separator < 2) return null;
        string tag = path[1..separator];
        if (tag[0] is not ('a' or 'c' or 'l' or 'r')) return null;
        if (tag.Length > 1)
        {
            if (tag[1] != '/') return null;
            string[] fields = tag[2..].Split(',');
            if (fields.Length != 3 || !Int(fields[0], out int cells) || cells < 1 ||
                !Int(fields[1], out int duration) || duration < 0 || !Int(fields[2], out int loop) || loop is < 0 or > 3)
                return null;
        }
        return path[(separator + 1)..];
    }
}
