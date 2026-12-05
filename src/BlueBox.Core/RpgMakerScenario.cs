using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static class RpgMakerScenario
{
    private const int MaxMessageChars = 64 * 1024;

    private enum Format { Xp, Vx, Ace, Json }
    private readonly record struct Layout(Format Format, string Root)
    {
        internal bool Json => Format == Format.Json;
        internal string Label => Format switch
        {
            Format.Xp => "RPG Maker XP",
            Format.Vx => "RPG Maker VX",
            Format.Ace => "RPG Maker VX Ace",
            _ => "RPG Maker MV/MZ",
        };
    }

    private sealed record MapLabel(string Name, string Source, int Offset);
    private sealed record Command(int Code, int Indent, int Offset, IReadOnlyList<RpgDataNode> Parameters);

    internal static void Read(StaticScenarioContext context)
    {
        var maps = new Dictionary<Layout, Dictionary<int, MapLabel>>();
        var mzLayouts = new HashSet<Layout>();
        foreach (var source in context.Sources.OrderBy(item => FileOrder(item.Member)))
        {
            context.Token.ThrowIfCancellationRequested();
            if (FileLayout(source.Member) is not { } layout) continue;
            string stem = Path.GetFileNameWithoutExtension(source.Member);
            try
            {
                var tree = layout.Json ? RpgMakerJsonReader.Read(source.Data, context.Token)
                    : RubyMarshalReader.Read(source.Data, context.Token);
                var reader = new EventFile(context, source, layout, mzLayouts.Contains(layout));
                if (stem.Equals("MapInfos", StringComparison.OrdinalIgnoreCase))
                    maps.Add(layout, reader.ReadMapInfos(tree));
                else if (stem.Equals("System", StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.ReadSystem(tree)) mzLayouts.Add(layout);
                }
                else if (stem.Equals("CommonEvents", StringComparison.OrdinalIgnoreCase))
                    reader.ReadCommonEvents(tree);
                else if (stem.StartsWith("Map", StringComparison.OrdinalIgnoreCase) && TryId(stem.AsSpan(3), out int mapId))
                {
                    var label = maps.GetValueOrDefault(layout)?.GetValueOrDefault(mapId);
                    reader.ReadMap(tree, stem, label);
                }
                else
                    throw Invalid(tree, "数据文件名不属于静态事件入口");
                context.Parsed(source);
            }
            catch (InvalidDataException error)
            {
                context.Reject(source, error.Message);
            }
        }
    }

    private static int FileOrder(string path) => Path.GetFileNameWithoutExtension(path).ToLowerInvariant() switch
    {
        "mapinfos" => 0,
        "system" => 1,
        _ => 2,
    };

    private static Layout? FileLayout(string member) => Path.GetExtension(member).ToLowerInvariant() switch
    {
        ".rxdata" => new(Format.Xp, ""),
        ".rvdata" => new(Format.Vx, ""),
        ".rvdata2" => new(Format.Ace, ""),
        ".json" => new(Format.Json, member.StartsWith("www/", StringComparison.OrdinalIgnoreCase) ? "www/" : ""),
        _ => null,
    };

    private sealed class EventFile(StaticScenarioContext context, StaticScenarioSource source, Layout layout, bool mz)
    {
        private readonly HashSet<int> commandOffsets = [];

        internal Dictionary<int, MapLabel> ReadMapInfos(RpgDataNode root)
        {
            var labels = new Dictionary<int, MapLabel>();
            foreach (var (id, entry) in Records(root, layout.Json ? null : "RPG::MapInfo", layout.Json))
            {
                if (entry.Value is IReadOnlyDictionary<string, RpgDataNode> fields &&
                    Label(fields.GetValueOrDefault("name")) is { } name)
                    labels.Add(id, new(name, source.Member, entry.Offset));
            }
            return labels;
        }

        internal bool ReadSystem(RpgDataNode root)
        {
            var fields = Fields(root, layout.Json ? null : "RPG::System", "System");
            if (layout.Json)
            {
                if (Label(fields.GetValueOrDefault("gameTitle")) == null ||
                    fields.GetValueOrDefault("startMapId")?.Value is not long ||
                    fields.GetValueOrDefault("partyMembers")?.Value is not IReadOnlyList<RpgDataNode> ||
                    fields.GetValueOrDefault("titleBgm")?.Value is not IReadOnlyDictionary<string, RpgDataNode>)
                    throw Invalid(root, "JSON System 数据库缺少标准字段");
                SystemImage("title1Name", "titles1/", "界面");
                SystemImage("title2Name", "titles2/", "界面");
                SystemImage("battleback1Name", "battlebacks1/", "背景");
                SystemImage("battleback2Name", "battlebacks2/", "背景");
                SystemAudio("titleBgm");
                SystemAudio("battleBgm");
                return IsMzSystem(fields);
            }
            if (layout.Format == Format.Xp)
            {
                SystemImage("title_name", "Titles/", "界面");
                SystemImage("battleback_name", "Battlebacks/", "背景");
            }
            if (layout.Format == Format.Ace)
            {
                SystemImage("title1_name", "Titles1/", "界面");
                SystemImage("title2_name", "Titles2/", "界面");
                SystemImage("battleback1_name", "Battlebacks1/", "背景");
                SystemImage("battleback2_name", "Battlebacks2/", "背景");
            }
            SystemAudio("title_bgm");
            SystemAudio("battle_bgm");
            return false;

            void SystemImage(string field, string folder, string category)
            {
                if (fields.GetValueOrDefault(field) is { } value)
                    UseImage(value, folder, category, layout.Label + " System." + field, value.Offset);
            }
            void SystemAudio(string field)
            {
                if (fields.GetValueOrDefault(field) is { } value)
                    UseAudio(value, "BGM", layout.Label + " System." + field, value.Offset);
            }
        }

        // The published MZ database schema identifies projects that support the fifth Show Text parameter.
        private static bool IsMzSystem(IReadOnlyDictionary<string, RpgDataNode> fields) =>
            fields.GetValueOrDefault("battleSystem")?.Value is long and >= 0 and <= 2 &&
            fields.GetValueOrDefault("titleCommandWindow")?.Value is IReadOnlyDictionary<string, RpgDataNode> options &&
            options.GetValueOrDefault("background")?.Value is long and >= 0 and <= 2 &&
            options.GetValueOrDefault("offsetX")?.Value is long && options.GetValueOrDefault("offsetY")?.Value is long;

        internal void ReadCommonEvents(RpgDataNode root)
        {
            foreach (var (id, entry) in Records(root, layout.Json ? null : "RPG::CommonEvent", indexed: true))
            {
                var fields = Fields(entry, layout.Json ? null : "RPG::CommonEvent", "公共事件");
                string section = $"CommonEvents / 公共事件 {id}";
                if (Label(fields.GetValueOrDefault("name")) is { } name) section += " · " + name;
                ReadCommands(fields.GetValueOrDefault("list"), section, "公共事件列表");
            }
        }

        internal void ReadMap(RpgDataNode root, string stem, MapLabel? label)
        {
            var map = Fields(root, layout.Json ? null : "RPG::Map", "地图");
            if (map.GetValueOrDefault("events") is not { } entries) throw Invalid(root, "地图缺少事件表");
            string mapSection = label == null ? stem : $"{stem} · {label.Name}";
            string evidence = label == null ? "地图文件与事件表" : $"{label.Source} @0x{label.Offset:X} 地图名与事件表";
            foreach (var (id, entry) in Records(entries, layout.Json ? null : "RPG::Event", layout.Json))
            {
                var fields = Fields(entry, layout.Json ? null : "RPG::Event", "地图事件");
                if (fields.GetValueOrDefault("id")?.Value is not long eventId || id != eventId)
                    throw Invalid(entry, "地图事件 ID 与记录位置不一致");
                var pages = Array(fields.GetValueOrDefault("pages"), "事件页");
                for (int index = 0; index < pages.Count; index++)
                {
                    context.Token.ThrowIfCancellationRequested();
                    var page = Fields(pages[index], layout.Json ? null : "RPG::Event::Page", "事件页");
                    ReadCommands(page.GetValueOrDefault("list"), $"{mapSection} / 事件 {id} / 页 {index + 1}", evidence);
                }
            }
        }

        private IEnumerable<(int Id, RpgDataNode Entry)> Records(RpgDataNode root, string? cls, bool indexed)
        {
            if (!indexed)
            {
                foreach (var (key, value) in Fields(root, null, "RPG 数据哈希"))
                {
                    context.Token.ThrowIfCancellationRequested();
                    if (!TryId(key, out int id)) throw Invalid(value, "RPG 数据哈希的 ID 无效");
                    Fields(value, cls, "RPG 数据项");
                    yield return (id, value);
                }
                yield break;
            }
            var entries = Array(root, "RPG 数据数组");
            if (entries.Count > 0 && !IsNil(entries[0])) throw Invalid(entries[0], "RPG 数据数组的索引 0 应为空");
            for (int id = 1; id < entries.Count; id++)
            {
                context.Token.ThrowIfCancellationRequested();
                var entry = entries[id];
                if (IsNil(entry)) continue;
                var fields = Fields(entry, cls, "RPG 数据项");
                if (fields.GetValueOrDefault("id")?.Value is not long number || id != number)
                    throw Invalid(entry, "数据 ID 与数组索引不一致");
                yield return (id, entry);
            }
        }

        private void ReadCommands(RpgDataNode? list, string section, string sectionEvidence)
        {
            var entries = Array(list, "事件命令列表");
            var commands = new Command[entries.Count];
            for (int index = 0; index < entries.Count; index++)
            {
                context.Token.ThrowIfCancellationRequested();
                var node = entries[index];
                var fields = Fields(node, layout.Json ? null : "RPG::EventCommand", "事件命令");
                if (!commandOffsets.Add(node.Offset) ||
                    fields.GetValueOrDefault("code")?.Value is not long code || code is < 0 or > int.MaxValue ||
                    fields.GetValueOrDefault("indent")?.Value is not long indent || indent is < 0 or > int.MaxValue)
                    throw Invalid(node, "事件代码、缩进或命令坐标无效");
                var parameters = Array(fields.GetValueOrDefault("parameters"), "事件命令参数");
                // The editor also stores a blank code 0 row at each conditional body end.
                if (code == 0 && parameters.Count != 0)
                    throw Invalid(node, "空事件命令携带额外参数");
                commands[index] = new((int)code, (int)indent, node.Offset, parameters);
            }
            if (commands.Length > 0 && commands[^1] is not { Code: 0, Indent: 0 })
                throw Invalid(entries[^1], "事件列表缺少结束命令");
            for (int index = 0; index < commands.Length; index++)
            {
                context.Token.ThrowIfCancellationRequested();
                var command = commands[index];
                string coordinate = $"{section} / 命令 {index + 1}";
                switch (command.Code)
                {
                    case 101:
                        int end = index + 1;
                        while (end < commands.Length && commands[end].Code == 401) end++;
                        ShowText(commands.AsSpan(index, end - index), index + 1, section, coordinate, sectionEvidence);
                        index = end - 1;
                        break;
                    case 401: Pending(coordinate, 401, "缺少相邻的 101 显示命令"); break;
                    case 231: ShowPicture(command, coordinate); break;
                    case 241: PlayAudio(command, coordinate, "BGM"); break;
                    case 245: PlayAudio(command, coordinate, "BGS"); break;
                    case 249: PlayAudio(command, coordinate, "ME"); break;
                    case 250: PlayAudio(command, coordinate, "SE"); break;
                    case 355 or 356 or 357: Pending(coordinate, command.Code, "脚本或插件调用的运行时行为待核"); break;
                }
            }
        }

        private void ShowText(ReadOnlySpan<Command> display, int row, string section, string coordinate, string evidence)
        {
            var header = display[0];
            var parameters = header.Parameters;
            var message = new StringBuilder();
            RpgDataNode? face = null;
            long faceIndex = 0;
            string speaker = "";
            if (layout.Format == Format.Xp)
            {
                if (parameters is not [{ Value: string first }] || first.Length > MaxMessageChars)
                {
                    Pending(coordinate, 101, "XP 首行文字参数无效");
                    return;
                }
                message.Append(first);
            }
            else
            {
                if (parameters.Count is < 4 or > 5 || (parameters.Count == 5 && !layout.Json) ||
                    parameters[0].Value is not string || parameters[1].Value is not long index || index is < 0 or > 7 ||
                    parameters[2].Value is not (long and >= 0 and <= 2) || parameters[3].Value is not (long and >= 0 and <= 2))
                {
                    Pending(coordinate, 101, "Show Text 的脸图和窗口参数无效");
                    return;
                }
                face = parameters[0];
                faceIndex = index;
                if (parameters.Count == 5 && mz)
                {
                    speaker = Label(parameters[4]) ?? "";
                    if (speaker.Contains('\\') || (speaker.Length == 0 && parameters[4].Value is not ""))
                    {
                        speaker = "";
                        Pending(coordinate, 101, "MZ 名称含运行时控制符或不是静态名称");
                    }
                }
            }
            bool hasLine = layout.Format == Format.Xp;
            foreach (var line in display[1..])
            {
                context.Token.ThrowIfCancellationRequested();
                if (line.Indent != header.Indent || line.Parameters is not [{ Value: string text }] ||
                    text.Length > MaxMessageChars - message.Length - (hasLine ? 1 : 0))
                {
                    Pending(coordinate, 401, "续行参数、缩进或文字长度无效");
                    return;
                }
                if (hasLine) message.Append('\n');
                message.Append(text);
                hasLine = true;
            }
            if (face is { Value: string name } && name.Length > 0)
            {
                UseImage(face, "Faces/", "立绘", Operation(101, "Show Text · 脸图", coordinate), header.Offset);
                if (AssetName(name) is not null) evidence += $" · 脸图 {name} [{faceIndex}]";
            }
            string value = message.ToString();
            if (!string.IsNullOrWhiteSpace(value))
                context.AddLine(source, value, speaker, header.Offset, row, section,
                    $"{(mz ? "RPG Maker MZ" : layout.Label)} 101/401 · {evidence} · {coordinate}");
        }

        private void ShowPicture(Command command, string coordinate)
        {
            var parameters = command.Parameters;
            if (parameters.Count != 10 || parameters[0].Value is not (long and > 0) ||
                parameters[2].Value is not (long and >= 0 and <= 1) || parameters[3].Value is not (long and >= 0 and <= 1) ||
                parameters.Skip(4).Any(value => value.Value is not long))
            {
                Pending(coordinate, command.Code, "Show Picture 参数不符合标准结构");
                return;
            }
            UseImage(parameters[1], "Pictures/", "场景图像", Operation(231, "Show Picture", coordinate), command.Offset);
        }

        private void PlayAudio(Command command, string coordinate, string role)
        {
            if (command.Parameters is [var value])
                UseAudio(value, role, Operation(command.Code, "Play " + role, coordinate), command.Offset);
            else
                Pending(coordinate, command.Code, "音频调用不是标准参数");
        }

        private void UseAudio(RpgDataNode value, string role, string operation, int offset)
        {
            string? cls = layout.Json ? null : layout.Format == Format.Xp ? "RPG::AudioFile" : "RPG::" + role;
            if (value.ClassName != cls || value.Value is not IReadOnlyDictionary<string, RpgDataNode> fields ||
                fields.GetValueOrDefault("name")?.Value is not string name ||
                fields.GetValueOrDefault("volume")?.Value is not long || fields.GetValueOrDefault("pitch")?.Value is not long ||
                (fields.TryGetValue("pan", out var pan) && pan.Value is not long))
            {
                context.Pending(source.Member + " · " + operation + " · 音频对象或静态名称无效。");
                return;
            }
            if (name.Length == 0) return;
            if (AssetName(name) is not { } filename)
            {
                context.Pending(source.Member + " · " + operation + " · 音频名称超出标准资源路径。");
                return;
            }
            // Desktop MV and MZ select Vorbis. M4A alone cannot pass the current native audio proof.
            string path = layout.Json ? $"{layout.Root}audio/{role.ToLowerInvariant()}/{filename}.ogg" : $"Audio/{role}/{filename}";
            context.Use(source, path, role == "BGM" ? "音乐" : "音效", operation, offset);
        }

        private void UseImage(RpgDataNode value, string folder, string category, string operation, int offset)
        {
            if (value.Value is "") return;
            if (value.Value is not string name || AssetName(name) is not { } filename)
            {
                context.Pending(source.Member + " · " + operation + " · 图像名称超出标准资源路径。");
                return;
            }
            string path = layout.Json ? $"{layout.Root}img/{folder.ToLowerInvariant()}{filename}.png" : $"Graphics/{folder}{filename}";
            context.Use(source, path, category, operation, offset);
        }

        private string Operation(int code, string action, string coordinate) => $"{layout.Label} {code} {action} · {coordinate}";
        private void Pending(string coordinate, int code, string reason) =>
            context.Pending($"{source.Member} · {coordinate} · {code} · {reason}。");
    }

    private static string? AssetName(string name) =>
        name.Length <= 255 && !name.Contains('/') && !name.Contains('\\') ? StaticScenarioFiles.Member(name) : null;

    private static string? Label(RpgDataNode? node) =>
        node?.Value is string { Length: > 0 and <= 256 } value && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)
            ? value : null;

    private static bool TryId(ReadOnlySpan<char> text, out int id) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    private static bool IsNil(RpgDataNode node) => node is { Value: null, ClassName: null };

    private static IReadOnlyDictionary<string, RpgDataNode> Fields(RpgDataNode node, string? cls, string kind) =>
        node.ClassName == cls && node.Value is IReadOnlyDictionary<string, RpgDataNode> fields
            ? fields : throw Invalid(node, kind + "的对象结构无效");

    private static IReadOnlyList<RpgDataNode> Array(RpgDataNode? node, string kind) =>
        node is { ClassName: null, Value: IReadOnlyList<RpgDataNode> items }
            ? items : throw Invalid(node, kind + "的数组结构无效");

    private static InvalidDataException Invalid(RpgDataNode? node, string reason) =>
        new($"RPG Maker @0x{node?.Offset ?? 0:X} {reason}。");
}
