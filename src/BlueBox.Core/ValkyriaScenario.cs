using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static class ValkyriaScenario
{
    private const string BackgroundBank = "data00.odn";
    private const string SpriteBank = "data01.odn";
    private const string StoryBank = "data02.odn";
    private const string MusicBank = "data03.odn";
    private const string EffectsBank = "data04.odn";
    private const string MenuBank = "data06.odn";
    private const int SpriteBankLimit = 0x5DE;
    private const int MaxScriptBytes = 4 * 1024 * 1024;
    private const int MaxPhysicalLines = 100_000;
    private const int MaxLineBytes = 16 * 1024;
    private static readonly string[] VoiceBanks = ["snd/data00.odn", "snd/data01.odn", "snd/data02.odn"];

    private static readonly Regex NumericCall = new(
        @"^%(?<name>[A-Za-z][A-Za-z0-9_]*)[ \t]*\([ \t]*(?<args>[0-9]+(?:[ \t]*,[ \t]*[0-9]+)*)[ \t]*\)[ \t]*;[ \t]*(?://.*)?$",
        RegexOptions.CultureInvariant);
    private static readonly Regex MessageCall = new(
        @"^%SetMessage[ \t]*\([ \t]*""(?<text>[^""\x00-\x1f\\]+)""[ \t]*,[ \t]*(?<r>[0-9]{1,3})[ \t]*,[ \t]*(?<g>[0-9]{1,3})[ \t]*,[ \t]*(?<b>[0-9]{1,3})[ \t]*\)[ \t]*;[ \t]*(?://.*)?$",
        RegexOptions.CultureInvariant);

    private sealed record Row(string Text, int Line, int Offset, string Operation, int[] Arguments)
    {
        internal bool Is(string operation, int count) => Operation == operation && Arguments.Length == count;
    }

    private sealed record Script(AssetRecord Asset, bool IsMenu, bool LayoutVerified, List<Row> Rows);
    private sealed record GalleryEntry(string Source, int Offset);

    private sealed class ArchiveLayouts(ProjectDocument project, CancellationToken token)
    {
        private readonly Dictionary<string, ValkyriaArchive.VerifiedDirectory?> oldDirectories = new(StringComparer.OrdinalIgnoreCase);

        internal bool Matches(AssetRecord asset, string layout)
        {
            if (asset.ArchiveLayout != null) return asset.ArchiveLayout == layout;
            if (!oldDirectories.TryGetValue(asset.Package, out var directory))
                oldDirectories[asset.Package] = directory = LoadOriginal(asset.Package);
            if (directory == null || directory.Layout != layout || asset.ArchiveIndex is not int slot || slot < 0 || slot >= directory.Rows.Length)
                return false;
            var row = directory.Rows[slot];
            return row.Offset == asset.Offset && row.Length == asset.StoredSize &&
                StringComparer.OrdinalIgnoreCase.Equals(row.Name, asset.OriginalName ?? Path.GetFileNameWithoutExtension(asset.Name));
        }

        private ValkyriaArchive.VerifiedDirectory? LoadOriginal(string package)
        {
            if (!Path.IsPathFullyQualified(project.SourceRoot)) return null;
            try
            {
                string path = SafeFiles.Child(project.SourceRoot, package);
                ProjectOrganizer.CheckPath(project.SourceRoot, path);
                if (!project.SourceFingerprints.TryGetValue(path, out var fingerprint))
                    fingerprint = project.SourceFingerprints.FirstOrDefault(pair =>
                        StringComparer.OrdinalIgnoreCase.Equals(pair.Key, path)).Value;
                return fingerprint is { Length: 64 } ? ValkyriaArchive.ReadVerifiedDirectory(path, fingerprint, token) : null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }

    private static string Bank(AssetRecord asset) => asset.Package.Replace('\\', '/').ToLowerInvariant();

    private static bool ScriptName(AssetRecord asset, string prefix)
    {
        var stem = asset.OriginalName ?? Path.GetFileNameWithoutExtension(asset.Name);
        return stem.Length == 8 && stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            stem.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static bool Menu(AssetRecord asset, string bank) =>
        (bank == MenuBank || bank == VoiceBanks[1] || bank == VoiceBanks[2]) &&
        (ScriptName(asset, "menu") || ScriptName(asset, "sysm"));

    private static Script Read(ProjectSession project, AssetRecord asset, bool isMenu, bool layoutVerified, CancellationToken token)
    {
        ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
        using var stream = File.OpenRead(asset.RawPath);
        if (stream.Length is <= 0 or > MaxScriptBytes || asset.DecodedSize > 0 && asset.DecodedSize != stream.Length)
            throw new InvalidDataException("ODN 脚本载荷长度越界或已变化。");
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (!StringComparer.OrdinalIgnoreCase.Equals(asset.Sha256, Convert.ToHexString(SHA256.HashData(bytes))))
            throw new InvalidDataException("ODN 脚本哈希不符。");

        var rows = new List<Row>();
        int line = 0;
        for (int start = 0; start < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = Array.IndexOf(bytes, (byte)'\n', start);
            if (end < 0) end = bytes.Length;
            int textEnd = end > start && bytes[end - 1] == '\r' ? end - 1 : end;
            if (++line > MaxPhysicalLines || textEnd - start > MaxLineBytes)
                throw new InvalidDataException("ODN 脚本行数或单行长度超出支持范围。");
            int textStart = start;
            while (textStart < textEnd && bytes[textStart] is (byte)' ' or (byte)'\t') textStart++;
            for (int i = textStart; i < textEnd; i++)
            {
                if (bytes[i] < 32 && bytes[i] != '\t')
                    throw new InvalidDataException("ODN 脚本含有无效控制字节。");
            }
            if (textStart < textEnd)
            {
                string text = DataJson.Japanese.GetString(bytes.AsSpan(textStart, textEnd - textStart)).TrimEnd(' ', '\t');
                rows.Add(NumericRow(text, line, textStart));
            }
            start = end + 1;
        }
        if (rows.Count == 0 || rows[^1].Text is not ("$" or "$EOF") ||
            rows.Take(rows.Count - 1).Any(row => row.Text is "$" or "$EOF"))
            throw new InvalidDataException("ODN 脚本缺少唯一终止记录。");
        return new(asset, isMenu, layoutVerified, rows);
    }

    private static Row NumericRow(string text, int line, int offset)
    {
        if (text.StartsWith('%'))
        {
            var call = NumericCall.Match(text);
            if (call.Success)
            {
                string[] fields = call.Groups["args"].Value.Split(',');
                var arguments = new int[fields.Length];
                for (int i = 0; i < fields.Length; i++)
                {
                    if (!int.TryParse(fields[i].AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out arguments[i]))
                        return new(text, line, offset, "", []);
                }
                return new(text, line, offset, call.Groups["name"].Value, arguments);
            }
        }
        return new(text, line, offset, "", []);
    }

    internal static void Run(ProjectSession project, TextParsingReport report, CancellationToken token)
    {
        report.Mode = "Valkyria CP932 显示指令 / ODN 封包槽位";
        var indexed = project.Assets.Where(a => a.ArchiveIndex is >= 0 && a.EntranceEngine == null)
            .ToLookup(a => (Bank(a), a.ArchiveIndex!.Value));
        var layouts = new ArchiveLayouts(project.Document, token);
        var scripts = new List<Script>();
        int layoutPending = 0;
        foreach (var asset in indexed.SelectMany(group => group).Where(a => a.Kind == "script")
            .OrderBy(a => Bank(a), StringComparer.Ordinal).ThenBy(a => a.ArchiveIndex).ThenBy(a => a.Id, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string bank = Bank(asset);
            bool isMenu = Menu(asset, bank);
            if (!isMenu && (bank != StoryBank || !ScriptName(asset, "scrp"))) continue;
            report.ScriptFiles++;
            try
            {
                if (indexed[(bank, asset.ArchiveIndex!.Value)].Skip(1).Any())
                    throw new InvalidDataException("ODN 脚本槽位重复。");
                bool layoutVerified = layouts.Matches(asset, ValkyriaArchive.Relative16);
                if (!layoutVerified)
                {
                    if (asset.ArchiveLayout != null) throw new InvalidDataException("ODN 脚本目录布局与入口用途不符。");
                    layoutPending++;
                    if (isMenu) continue;
                }
                scripts.Add(Read(project, asset, isMenu, layoutVerified, token));
                report.ParsedScripts++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                report.FailedScripts++;
                report.Errors.Add(asset.Id + "：" + ex.Message);
            }
        }

        var gallery = new Dictionary<int, GalleryEntry>();
        foreach (var script in scripts.Where(s => s.IsMenu))
        {
            foreach (var row in script.Rows.Where(r => r.Is("SetExtraMenu", 9)))
                gallery.TryAdd(row.Arguments[6], new(script.Asset.Id, row.Offset));
        }

        var audio = new ScriptAudioProof(project.Root, token);
        var uses = new Dictionary<(string Asset, string Category), ScriptResourceUse>();
        var lines = new List<DialogueLine>();
        foreach (var script in scripts)
        {
            token.ThrowIfCancellationRequested();
            int before = lines.Count;
            var rows = script.Rows;
            gallery.TryGetValue(script.Asset.ArchiveIndex!.Value, out var galleryEntry);
            for (int i = 0; i < rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[i];
                int[] args = row.Arguments;
                if (script.IsMenu)
                {
                    if (row.Is("SetOptionState", 8) && args[0] < SpriteBankLimit)
                        AddUse(script, row, SpriteBank, args[0], "界面", ".odnr");
                    if (row.Is("SetSaveSysState", 9))
                    {
                        if (args[8] == 0) AddUse(script, row, BackgroundBank, args[0], "界面", ".odnr");
                        else if (args[0] < SpriteBankLimit) AddUse(script, row, SpriteBank, args[0], "界面", ".odnr");
                        if (args[1] < SpriteBankLimit) AddUse(script, row, SpriteBank, args[1], "界面", ".odnr");
                    }
                    continue;
                }

                if (row.Is("ChangeBackGround", 3) || (row.Is("SetBackGround", 2) || row.Is("SetBackGround", 3)))
                {
                    bool isGallery = galleryEntry != null && IsGalleryDisplay(rows, i);
                    AddUse(script, row, BackgroundBank, args[0], isGallery ? "CG" : "场景图像", ".odnr",
                        isGallery ? galleryEntry : null);
                }
                else if ((row.Is("SetCharactor", 9) || row.Is("ChangeCharactor", 9)) && args[0] < SpriteBankLimit)
                    AddUse(script, row, SpriteBank, args[0], "立绘", ".odnr");
                else if (row.Is("SetBGM", 1)) AddUse(script, row, MusicBank, args[0], "音乐", ".ogg");
                else if (row.Is("SetSE", 1)) AddUse(script, row, EffectsBank, args[0], "音效", ".wav");
                else if (VoiceBank(row) is { } voiceBank) AddUse(script, row, voiceBank, args[0], "语音", ".ogg");

                if (row.Text.StartsWith("%SetMessage", StringComparison.Ordinal) && Display(script, i, indexed, layouts, audio) is { } line)
                    lines.Add(line);
            }
            report.Scripts.Add(new { script.Asset.Id, lines = lines.Count - before, kind = script.IsMenu ? "menu" : "scenario", script.LayoutVerified });
        }

        report.Pending = ["仅导出静态显示及相邻 SetCV 调用。分支执行顺序、其他声音操作数和未验证资源槽位留待核对。"];
        if (layoutPending > 0)
            report.Pending.Add($"{layoutPending:N0} 个旧脚本的原封包目录待核。可核验的静态显示仍可导出，槽位引用暂缓确认。");
        if (report.ScriptFiles > 0 && !ScenarioText.SaveNativeParsed(project, lines, report, token)) return;
        project.Document.ScriptResourceUses = uses.Count == 0 ? null : [.. uses.Values];
        report.DisplayFragments = project.Lines.Count;
        report.LiteralStrings = lines.Count;
        report.VoiceBindings = project.Lines.Count(l => l.VoicePaths.Count > 0);
        report.UnresolvedReferences = project.Lines.Count(l => l.VoiceStatus is "missing-reference" or "ambiguous-reference" or "dynamic-reference");
        report.State = report.DisplayFragments > 0 ? "partial" : "unavailable";
        project.Document.TextSupport = report.State;
        project.Document.VoiceSupport = report.VoiceBindings > 0 ? "partial" : "unavailable";
        project.Document.TextStatus = $"{report.DisplayFragments:N0} 段 Valkyria 静态文案";

        void AddUse(Script script, Row row, string bank, int slot, string category, string extension,
            GalleryEntry? gallerySource = null)
        {
            if (!script.LayoutVerified) return;
            var entries = indexed[(bank, slot)].Take(2).ToArray();
            if (entries.Length != 1) return;
            var asset = entries[0];
            string layout = bank switch
            {
                BackgroundBank => ValkyriaArchive.Relative16,
                SpriteBank or EffectsBank => ValkyriaArchive.Absolute16,
                _ => ValkyriaArchive.Absolute24
            };
            if (!Matches(asset, extension) || !layouts.Matches(asset, layout)) return;
            string operation = row.Operation;
            string reference = Reference(bank, slot) + " → " + (asset.OriginalName ?? asset.Name) + " · " + layout;
            if (gallerySource != null)
            {
                operation += "（GetOmake #0/#1 鉴赏显示）";
                reference += $"，入口 {gallerySource.Source} @0x{gallerySource.Offset:X} SetExtraMenu";
            }
            var key = (asset.Id, category);
            if (!uses.ContainsKey(key) && (extension == ".odnr" || audio.IsVerified(asset)))
                uses.Add(key, new(asset.Id, script.Asset.Id, category, operation, reference, row.Offset, gallerySource?.Source));
        }
    }

    private static string? VoiceBank(Row row) => row.Is("SetCV", 2) && row.Arguments[1] < VoiceBanks.Length
        ? VoiceBanks[row.Arguments[1]] : null;

    private static string Reference(string bank, int slot) => $"{bank}[{slot.ToString(CultureInfo.InvariantCulture)}]";

    private static bool Matches(AssetRecord asset, string extension) => asset.Error.Length == 0 &&
        asset.Kind == (extension == ".odnr" ? "image" : "audio") && asset.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    private static bool IsGalleryDisplay(List<Row> rows, int i) => i >= 2 && i + 2 < rows.Count &&
        rows[i].Is("ChangeBackGround", 3) && rows[i - 2].Is("GetOmake", 1) && rows[i - 1].Text == "#0" &&
        rows[i + 1].Is("MoveAll", 1) && rows[i + 1].Arguments[0] == 1 && rows[i + 2].Text == "#1";

    private static DialogueLine? Display(Script script, int i, ILookup<(string, int), AssetRecord> indexed, ArchiveLayouts layouts, ScriptAudioProof audio)
    {
        var rows = script.Rows;
        var row = rows[i];
        if (i + 1 >= rows.Count || !rows[i + 1].Is("MoveAll", 1) || rows[i + 1].Arguments[0] != 1 ||
            rows[i + 1].Line != row.Line + 1) return null;
        var match = MessageCall.Match(row.Text);
        if (!match.Success || !byte.TryParse(match.Groups["r"].Value, out _) || !byte.TryParse(match.Groups["g"].Value, out _) ||
            !byte.TryParse(match.Groups["b"].Value, out _)) return null;
        string raw = match.Groups["text"].Value;
        string text = raw.Replace("/s", "　", StringComparison.Ordinal).Replace("/r", "\n", StringComparison.Ordinal).TrimEnd('\n');
        if (string.IsNullOrWhiteSpace(text)) return null;

        bool nameWindow = i > 0 && rows[i - 1].Line == row.Line - 1 && rows[i - 1].Is("SetNameWindow", 2);
        bool cv = nameWindow && i >= 3 && rows[i - 2].Line == row.Line - 2 && rows[i - 2].Is("SetCV", 2) &&
            rows[i - 3].Line == row.Line - 3 && rows[i - 3].Text.StartsWith('【');
        int labelDistance = cv ? 3 : nameWindow ? 2 : 1;
        int label = i - labelDistance;
        bool hasLabel = label >= 0 && rows[label].Line == row.Line - labelDistance && rows[label].Text.StartsWith('【');
        if (!script.LayoutVerified && !hasLabel) return null;
        string speaker = nameWindow && rows[i - 1].Arguments[0] != 0 && hasLabel ? Speaker(rows[label].Text) : "";
        var line = new DialogueLine
        {
            Id = $"{script.Asset.Id}#{row.Offset}",
            SourceScript = script.Asset.Id,
            SourceLine = row.Line,
            ScriptOffset = row.Offset,
            Kind = speaker.Length > 0 ? "dialogue" : nameWindow && rows[i - 1].Arguments[0] != 0 ? "script-text" : "narration",
            Speaker = speaker,
            Original = text,
            RawText = raw,
            VoiceStatus = "no-direct-reference"
        };
        if (!cv) return line;

        var call = rows[i - 2];
        if (VoiceBank(call) is not { } bank)
        {
            line.VoiceStatus = "dynamic-reference";
            line.VoiceEvidence = $"SetCV @0x{call.Offset:X} 的声库选择值 {call.Arguments[1]} 待核对";
            return line;
        }

        string reference = Reference(bank, call.Arguments[0]);
        line.VoiceName = reference;
        line.VoiceCall = new(script.Asset.Id, "Valkyria SetCV", reference, call.Offset, call.Line);
        line.VoiceEvidence = $"邻接 SetCV @0x{call.Offset:X} → SetMessage @0x{row.Offset:X}，{reference}";
        if (!script.LayoutVerified)
        {
            line.VoiceStatus = "missing-reference";
            line.VoiceEvidence += " · 原脚本封包目录待核";
            return line;
        }
        var entries = indexed[(bank, call.Arguments[0])].Take(2).ToArray();
        if (entries.Length != 1)
        {
            line.VoiceStatus = entries.Length == 0 ? "missing-reference" : "ambiguous-reference";
            return line;
        }
        var asset = entries[0];
        if (asset.Kind != "audio" || !layouts.Matches(asset, ValkyriaArchive.Absolute24))
        {
            line.VoiceStatus = "missing-reference";
            line.VoiceEvidence += " · 未核验到 24 字节绝对目录的音频槽";
            return line;
        }
        line.IndexedVoiceEntries = [asset.Id];
        line.VoiceStatus = "indexed-reference";
        if (Matches(asset, ".ogg") && audio.IsVerified(asset))
        {
            line.VoicePaths = [asset.RawPath];
            line.VoiceStatus = "script-path";
            line.VoiceEvidence += " → " + (asset.OriginalName ?? asset.Name) + " · " + ValkyriaArchive.Absolute24;
        }
        return line;
    }

    private static string Speaker(string label)
    {
        if (!label.StartsWith('【')) return "";
        int closing = label.IndexOf('】', 1);
        if (closing < 2 || closing > 60 || closing + 1 < label.Length && label[closing + 1] == '【') return "";
        return label[1..closing].Trim();
    }
}
