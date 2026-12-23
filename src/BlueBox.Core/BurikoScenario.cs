using System.Buffers.Binary;
using System.Collections;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static class BurikoScenario
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private const int MaxBytes = 64 * 1024 * 1024;
    private const int SourceMarker = 0x7f, Message = 0x140, Ruby = 0x14b, MessageVoice = 0x1a5;

    // Some games use a single graphics call for backgrounds, event art and other layers.
    // The last string in a two-string graphics call is the displayed image, after the transition mask.
    private static readonly Dictionary<int, CallShape> MediaCalls = new()
    {
        [0x180] = new("IISI", "audio", "音乐"),
        [0x1a0] = new("IISI", "audio", "音效"),
        [0x1a1] = new("IS", "audio", "音效"),
        [0x1a4] = new("ISI", "audio", "语音"),
        [MessageVoice] = new("S", "audio", "语音"),
        [0x240] = new("IIS", "image", "场景图像"),
        [0x241] = new("IIISS", "image", "场景图像"),
        [0x280] = new("IS", "image", "场景图像"),
        [0x281] = new("IIISS", "image", "场景图像"),
        [0x284] = new("IIS", "image", "场景图像"),
        [0x2c0] = new(new string('I', 14) + "SI", "image", "场景图像"),
        [0x2c2] = new("IIIIIISI", "image", "场景图像"),
        [0x2c4] = new("IIIIIISI", "image", "场景图像"),
        [0x2c6] = new("IISI", "image", "场景图像"),
    };

    private sealed record CallShape(string Arguments, string Kind, string Category);
    private sealed record MediaCall(string Script, string Kind, string Category, string Key, int Opcode, int Offset,
        BurikoSceneImages.Role? Layer = null, int Slot = 0)
    {
        internal string Operation => $"BGI 0x{Opcode:X}";
    }
    private sealed record PendingVoice(MediaCall Call, string Source, int Line, int NextMarker, bool ThroughRuby = false);
    private sealed record IndexedTrack(string Package, BurikoArchive.IndexedAudio Entry);
    internal readonly record struct Argument(int Opcode, int Value);

    internal static void Run(ProjectSession project, TextParsingReport report, CancellationToken token)
    {
        var nativeAssets = project.Assets.Where(a => a.EntranceEngine is null or "bgi");
        var assets = nativeAssets.Where(a => a.Kind is "audio" or "image")
            .SelectMany(a => (a.Kind == "audio" ? new[] { AudioKey(a.OriginalName ?? a.Name) } : ImageKeys(a))
                .Select(key => (Key: key, Asset: a)))
            .ToLookup(pair => pair.Asset.Kind + ":" + pair.Key, pair => pair.Asset, Names);
        var audioProof = new ScriptAudioProof(project.Root, token);
        var imageRoles = BurikoSceneImages.ReadRoles(project, token)
            .Where(pair => pair.Value.Archive.HasCompleteDirectory(project))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var archiveEntries = imageRoles.Count == 0 ? null : nativeAssets
            .Where(asset => asset.ArchiveIndex.HasValue && asset.OriginalName is not null)
            .SelectMany(asset => ImageKeys(asset).Select(key => (Key: key, Asset: asset)))
            .ToLookup(pair => pair.Key, pair => pair.Asset, Names);
        var result = new List<DialogueLine>();
        var calls = new List<MediaCall>();
        report.Mode = "BGI 标记语句、静态文案与资源调用";
        foreach (var asset in nativeAssets.Where(a => a.Category == "剧情脚本" && a.Name.EndsWith(".bsc", StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            report.ScriptFiles++;
            try
            {
                ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
                using var input = File.OpenRead(asset.RawPath);
                if (input.Length is < 32 or > MaxBytes) throw new InvalidDataException("场景大小未通过检查。");
                var bytes = new byte[(int)input.Length];
                input.ReadExactly(bytes);
                if (!Names.Equals(Convert.ToHexString(SHA256.HashData(bytes)), asset.Sha256))
                    throw new InvalidDataException("场景散列未通过检查。");
                var parsed = Parse(bytes, asset.Id, imageRoles, token);
                if (parsed.Lines.Count > 0 || parsed.Calls.Count > 0) report.ParsedScripts++;
                result.AddRange(parsed.Lines);
                calls.AddRange(parsed.Calls);
                report.Scripts.Add(new { asset.Id, lines = parsed.Lines.Count, resourceCalls = parsed.Calls.Count, hasSourceMarkers = parsed.HasSourceMarkers });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            { report.FailedScripts++; report.Errors.Add(asset.Id + "：" + ex.Message); }
        }

        var voiceKeys = calls.Where(call => call.Category == "语音").Select(call => Key(call.Key)).ToHashSet(Names);
        var indexed = IndexTracks(project, voiceKeys, assets, audioProof, token);
        foreach (var line in result.Where(line => line.VoiceCall != null))
            BindVoice(line, assets, indexed, audioProof);

        var uses = new Dictionary<(string Asset, string Category), ScriptResourceUse>();
        foreach (var call in calls)
        {
            token.ThrowIfCancellationRequested();
            if (call.Layer is { } layer && archiveEntries is not null)
            {
                var scoped = archiveEntries[Key(call.Key)].Where(asset => layer.Archive.Matches(asset.Package)).Take(2).ToArray();
                if (scoped is [{ Kind: "image", Error.Length: 0 } image] &&
                    BurikoArchiveAliases.HasCompleteDirectory(project, image.Package))
                {
                    string operation = call.Opcode is 0x2c4 or 0x2c6 ? $"{layer.Operation} 槽 {call.Slot}" : layer.Operation;
                    string reference = $"{layer.Archive.Name}/{call.Key} → {image.Package}#{image.ArchiveIndex}:{image.OriginalName}" +
                        $"（80:38 @0x{layer.Archive.ByteOffset:X}）";
                    uses.TryAdd((image.Id, layer.Category), new(image.Id, call.Script, layer.Category, operation,
                        reference, call.Offset, layer.SupportingScriptId, [layer.Archive.ScriptId, layer.DriverId]));
                }
            }
            var matches = (call.Kind == "audio" ? FindTracks(assets, call.Key, audioProof) : assets["image:" + Key(call.Key)])
                .Take(2).ToArray();
            if (matches.Length != 1) continue;
            var asset = matches[0];
            if (asset.Error.Length != 0 || asset.Kind == "audio" && !audioProof.IsVerified(asset) ||
                call.Category == "语音" && indexed[Key(call.Key)].Any()) continue;
            uses.TryAdd((asset.Id, call.Category), new(asset.Id, call.Script, call.Category, call.Operation, call.Key, call.Offset));
        }
        if (!ScenarioText.SaveNativeParsed(project, result, report, token)) return;
        project.Document.ScriptResourceUses = uses.Values.ToList();
        report.DisplayFragments = result.Count;
        report.VoiceBindings = result.Count(l => l.VoicePaths.Count == 1);
        int indexOnly = result.Count(l => l.VoiceStatus == "indexed-reference");
        report.UnresolvedReferences = result.Count(l => l.VoiceStatus is "missing-reference" or "ambiguous-reference");
        report.Pending = ["静态消息限 0x140，控制流、动态配音及外部汉化覆盖待核对。"];
        int layoutOnly = Math.Max(0, report.ScriptFiles - report.ParsedScripts - report.FailedScripts);
        if (layoutOnly > 0 && report.ParsedScripts == 0)
            report.Pending.Add($"有 {layoutOnly} 个脚本通过了 BGI 布局校验但未命中静态 0x140 对白或媒体调用（可能为非剧情脚本或使用了不同显示指令版本）。");
        report.State = project.Document.TextSupport = result.Count > 0 ? "partial" : "unavailable";
        project.Document.VoiceSupport = report.VoiceBindings + indexOnly > 0 ? "partial" : "unavailable";
        project.Document.TextStatus = $"{result.Count:N0} 段 BGI 静态文案，{report.VoiceBindings:N0} 条已核对配音" +
            (indexOnly > 0 ? $"，{indexOnly:N0} 条仅定位音频目录" : "");
    }

    private static string Key(string name) => name.Replace('\\', '/');

    private static string AudioExtension(string name)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        return extension is ".wav" or ".ogg" ? extension : "";
    }

    private static string AudioKey(string name)
    {
        string key = Key(name);
        return key[..^AudioExtension(key).Length];
    }

    private static IEnumerable<AssetRecord> FindTracks(ILookup<string, AssetRecord> assets, string reference, ScriptAudioProof proof)
    {
        var tracks = assets["audio:" + AudioKey(reference)];
        string extension = AudioExtension(reference);
        return extension.Length == 0 ? tracks : tracks.Where(a => proof.VerifiedExtension(a) == extension);
    }

    private static bool ImageExtension(string suffix) => suffix is ".cbg" or ".png" or ".bmp" or ".jpg" or ".jpeg";

    private static IEnumerable<string> ImageKeys(AssetRecord asset)
    {
        string name = Key(asset.OriginalName ?? asset.Name);
        yield return name;
        string suffix = Path.GetExtension(name).ToLowerInvariant();
        string decoded = Path.GetExtension(asset.Name).ToLowerInvariant();
        if (ImageExtension(suffix)) yield return name[..^suffix.Length];
        else if (ImageExtension(decoded)) yield return name + decoded;
    }

    private static ILookup<string, IndexedTrack> IndexTracks(ProjectSession project, HashSet<string> keys,
        ILookup<string, AssetRecord> assets, ScriptAudioProof audioProof, CancellationToken token)
    {
        var entries = new List<IndexedTrack>();
        string root = project.Document.SourceRoot;
        if (keys.Count == 0 || !Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            return entries.ToLookup(e => e.Entry.Name, Names);

        var stems = keys.Select(AudioKey).ToHashSet(Names);
        var exported = stems.SelectMany(key => assets["audio:" + key]).Distinct()
            .Where(a => a.ArchiveIndex.HasValue && audioProof.IsVerified(a))
            .ToLookup(a => Key(a.Package), Names);
        foreach (var package in project.Document.PackageCoverage.Where(p => p is
            { Temporary: false, DirectoryReadable: true, DirectoryIsPartial: false, Format: BurikoArchive.Format or BurikoArchive.LegacyFormat }))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string path = SafeFiles.Child(root, package.Source);
                ProjectOrganizer.CheckPath(root, path);
                if (!project.Document.SourceFingerprints.TryGetValue(path, out var fingerprint) || fingerprint.Length != 64) continue;
                var known = exported[Key(package.Source)].Where(a => a.OriginalName != null)
                    .GroupBy(a => a.ArchiveIndex!.Value).ToDictionary(g => g.Key, g => Key(g.First().OriginalName!));
                var found = BurikoArchive.FindAudioEntries(path, package.Format, package.DirectoryEntries, fingerprint,
                    (name, row) => !Names.Equals(name, known.GetValueOrDefault(row)) && stems.Contains(AudioKey(name)), token);
                entries.AddRange(found.Select(entry => new IndexedTrack(package.Source, entry)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                // Keep the explicit unresolved reference when its source archive cannot be verified.
            }
        }
        return entries.SelectMany(entry =>
        {
            string stem = AudioKey(entry.Entry.Name);
            return new[] { (Key: stem, Entry: entry), (Key: stem + entry.Entry.Extension, Entry: entry) };
        }).ToLookup(x => x.Key, x => x.Entry, Names);
    }

    private static void BindVoice(DialogueLine line, ILookup<string, AssetRecord> assets,
        ILookup<string, IndexedTrack> indexed, ScriptAudioProof audioProof)
    {
        string key = Key(line.VoiceName);
        var tracks = FindTracks(assets, key, audioProof).Take(2).ToArray();
        var rows = indexed[key].Take(2).ToArray();
        if (tracks.Length > 1 || rows.Length > 1 || tracks.Length == 1 && rows.Length == 1 &&
            !(tracks[0].ArchiveIndex == rows[0].Entry.Index && Names.Equals(Key(tracks[0].Package), Key(rows[0].Package)) &&
                Names.Equals(Key(tracks[0].OriginalName ?? tracks[0].Name), rows[0].Entry.Name)))
        {
            line.VoiceStatus = "ambiguous-reference";
            line.VoiceEvidence += "，项目内有多个同名音轨或归档条目";
        }
        else if (tracks.Length == 1 && audioProof.IsVerified(tracks[0]))
        {
            line.VoicePaths = [tracks[0].RawPath];
            line.VoiceStatus = "script-filename";
            line.VoiceEvidence += "，已校验音频内容及散列";
        }
        else if (rows.Length == 1)
        {
            var row = rows[0];
            string identity = $"{row.Package}#{row.Entry.Index}:{row.Entry.Name}";
            line.IndexedVoiceEntries = [identity];
            line.VoiceStatus = "indexed-reference";
            line.VoiceEvidence += "，已校验原包散列、目录条目及音频内容 " + identity;
        }
        else
        {
            line.VoiceStatus = "missing-reference";
            line.VoiceEvidence += "，当前项目中没有通过校验的音轨或归档条目";
        }
    }

    internal static int Word(ReadOnlySpan<byte> code, int offset) => BinaryPrimitives.ReadInt32LittleEndian(code[offset..]);

    internal static int Width(int opcode) => opcode switch
    {
        0x7b => 16,
        SourceMarker => 12,
        0 or 1 or 2 or 3 or 8 or 9 or 0x0a or 0x17 or 0x19 or 0x3f or 0x7e => 8,
        _ => 4,
    };

    private static (int End, HashSet<int> Targets) CodeBounds(ReadOnlySpan<byte> code, CancellationToken token)
    {
        int end = code.Length, offset = 0;
        var targets = new HashSet<int>();
        int operations = 0;
        while (offset + 4 <= end)
        {
            if ((operations++ & 4095) == 0) token.ThrowIfCancellationRequested();
            int opcode = Word(code, offset), next = offset + Width(opcode);
            if ((uint)opcode >= 0x400 || next > end)
                throw new InvalidDataException($"场景指令无效或截断（offset=0x{offset:X}，opcode=0x{opcode:X}）。");
            if (opcode is 3 or SourceMarker)
            {
                int literal = Word(code, offset + 4);
                if (literal < next || literal >= code.Length)
                    throw new InvalidDataException($"场景字符串偏移越界（offset=0x{offset:X}，literal=0x{literal:X}）。");
                end = Math.Min(end, literal);
            }
            else if (opcode == 1) targets.Add(Word(code, offset + 4));
            offset = next;
        }
        if (offset != end) throw new InvalidDataException($"场景指令与字符串池边界不齐（offset=0x{offset:X}，end=0x{end:X}）。");
        return (end, targets);
    }

    private static HashSet<int> ReadExports(ReadOnlySpan<byte> header, int end)
    {
        var exports = new HashSet<int>();
        // The earliest supported header omits the namespaces/subroutines tables.
        if (header.IsEmpty) return exports;
        int cursor = 0;
        for (int table = 0; table < 2; table++)
        {
            if (cursor > header.Length - 4) throw new InvalidDataException("场景入口表截断。");
            int count = Word(header, cursor);
            cursor += 4;
            if (count < 0 || count > (header.Length - cursor) / (table == 0 ? 1 : 5))
                throw new InvalidDataException("场景入口表数量越界。");
            for (int i = 0; i < count; i++)
            {
                int length = header[cursor..].IndexOf((byte)0);
                if (length < 0) throw new InvalidDataException("场景入口表名称截断。");
                cursor += length + 1;
                if (table == 0) continue;
                if (cursor > header.Length - 4) throw new InvalidDataException("场景入口表偏移截断。");
                int target = Word(header, cursor);
                if (target < 0 || target >= end || (target & 3) != 0) throw new InvalidDataException("场景入口表偏移越界。");
                exports.Add(target);
                cursor += 4;
            }
        }
        return exports;
    }

    internal static string? Literal(ReadOnlySpan<byte> code, int offset, int pool)
    {
        if (offset < pool || offset >= code.Length) return null;
        var value = code.Slice(offset, Math.Min(32768, code.Length - offset));
        int end = value.IndexOf((byte)0);
        if (end < 0) return null;
        try { return DataJson.Japanese.GetString(value[..end]); }
        catch (DecoderFallbackException) { return null; }
    }

    private static bool Matches(ReadOnlySpan<Argument> arguments, string shape)
    {
        if (arguments.Length != shape.Length) return false;
        for (int i = 0; i < arguments.Length; i++)
            if (arguments[i].Opcode != (shape[i] == 'I' ? 0 : 3)) return false;
        return true;
    }

    private static string? ResourceLiteral(ReadOnlySpan<byte> code, ReadOnlySpan<Argument> arguments, int pool)
    {
        string? key = null;
        foreach (var argument in arguments)
        {
            if (argument.Opcode != 3) continue;
            key = Literal(code, argument.Value, pool);
            if (key == null || argument.Value > pool && code[argument.Value - 1] != 0 || key.Any(char.IsControl)) return null;
        }
        return key;
    }

    internal static (int Start, int End, HashSet<int> Targets, HashSet<int> Exports) ReadLayout(byte[] bytes, CancellationToken token)
    {
        if (bytes.Length < 32 || !bytes.AsSpan().StartsWith("BurikoCompiledScriptVer1.00\0"u8))
            throw new InvalidDataException("不支持的场景头。");
        int header = Word(bytes, 28);
        if (header < 4 || header > bytes.Length - 28 || (header & 3) != 0)
            throw new InvalidDataException("场景头大小或对齐无效。");
        int start = 28 + header;
        var code = bytes.AsSpan(start);
        var (end, targets) = CodeBounds(code, token);
        var exports = ReadExports(bytes.AsSpan(32, header - 4), end);
        targets.UnionWith(exports);
        int remaining = targets.Count;
        for (int at = 0; remaining > 0 && at < end; at += Width(Word(code, at)))
        {
            if ((at & 4095) == 0) token.ThrowIfCancellationRequested();
            if (targets.Contains(at)) remaining--;
        }
        if (remaining != 0) throw new InvalidDataException("场景跳转或入口指向非指令边界。");
        return (start, end, targets, exports);
    }

    internal static BitArray ReadReachable(ReadOnlySpan<byte> code, int end, HashSet<int> targets,
        HashSet<int> exports, CancellationToken token)
    {
        var reached = new BitArray(end / 4);
        if (end == 0) return reached;
        var pending = new Stack<int>(exports);
        pending.Push(0);
        int steps = 0;
        while (pending.TryPop(out int offset))
        {
            int directTarget = -1;
            for (; offset < end && !reached[offset / 4];)
            {
                if ((steps++ & 4095) == 0) token.ThrowIfCancellationRequested();
                reached[offset / 4] = true;
                int opcode = Word(code, offset);
                if (targets.Contains(offset)) directTarget = -1;
                if (directTarget >= 0 && (opcode is 0x18 or 0x1a ||
                    opcode == 0x19 && Word(code, offset + 4) is 0 or 1))
                    pending.Push(directTarget);
                if (opcode is 0x18 or 0x1b or 0xf1 or 0xf3 or 0xf4) break;
                directTarget = opcode == 1 ? Word(code, offset + 4) : -1;
                offset += Width(opcode);
            }
        }
        return reached;
    }

    private static (List<DialogueLine> Lines, List<MediaCall> Calls, bool HasSourceMarkers) Parse(byte[] bytes, string script,
        IReadOnlyDictionary<int, BurikoSceneImages.Role> imageRoles, CancellationToken token)
    {
        var (start, end, targets, exports) = ReadLayout(bytes, token);
        var code = bytes.AsSpan(start);
        var reachable = imageRoles.Count == 0 ? null : ReadReachable(code, end, targets, exports, token);
        var lines = new List<DialogueLine>();
        var calls = new List<MediaCall>();
        Span<Argument> buffer = stackalloc Argument[20];
        bool hasSourceMarkers = false;
        for (int at = 0; at < end; at += Width(Word(code, at)))
        {
            if (Word(code, at) == SourceMarker)
            {
                hasSourceMarkers = true;
                break;
            }
        }

        if (!hasSourceMarkers)
        {
            ParseWithoutSourceMarkers(code, start, end, script, targets, reachable, imageRoles, buffer, lines, calls, token);
            return (lines, calls, false);
        }

        PendingVoice? voice = null;
        int lastSource = -1, operations = 0;
        string? source = null;

        for (int offset = 0; offset < end; offset += Width(Word(code, offset)))
        {
            if ((operations++ & 4095) == 0) token.ThrowIfCancellationRequested();
            bool isTarget = targets.Contains(offset);
            if (Word(code, offset) != SourceMarker) continue;
            int pointer = Word(code, offset + 4), line = Word(code, offset + 8);
            if (pointer != lastSource)
            {
                source = Literal(code, pointer, end);
                lastSource = pointer;
            }
            if (voice != null && (voice.NextMarker != offset || line < voice.Line || !Names.Equals(source, voice.Source) || isTarget)) voice = null;
            if (string.IsNullOrWhiteSpace(source) || source.Any(char.IsControl) || line is < 1 or > 10_000_000)
                continue;

            int used = 0, instruction = offset + 12;
            while (instruction < end && Word(code, instruction) is 0 or 3 && used < buffer.Length && !targets.Contains(instruction))
            {
                buffer[used++] = new(Word(code, instruction), Word(code, instruction + 4));
                instruction += 8;
            }
            int opcode = instruction < end && !targets.Contains(instruction) ? Word(code, instruction) : -1;
            var arguments = buffer[..used];
            if (opcode == Ruby && voice is { ThroughRuby: false } && Matches(arguments, "SS") &&
                Literal(code, arguments[0].Value, end) is { Length: > 0 } && Literal(code, arguments[1].Value, end) is { Length: > 0 })
            {
                voice = voice with { NextMarker = instruction + 4, ThroughRuby = true };
                continue;
            }
            if (opcode == Message && (Matches(arguments, "IIISS") || Matches(arguments, "IIIIS") && arguments[3].Value == 0))
            {
                TryEmitMessage(code, start, end, script, instruction, line, arguments, voice, lines);
            }
            voice = null;
            if (!MediaCalls.TryGetValue(opcode, out var shape) || !Matches(arguments, shape.Arguments)) continue;
            string? key = ResourceLiteral(code, arguments, end);
            if (string.IsNullOrWhiteSpace(key)) continue;
            var layer = reachable is not null && reachable[offset / 4] && reachable[instruction / 4] &&
                imageRoles.TryGetValue(opcode, out var role) && role.Accepts(arguments) ? role : null;
            var use = new MediaCall(script, shape.Kind, shape.Category, key, opcode, start + instruction, layer,
                layer is null ? 0 : arguments[^1].Value);
            calls.Add(use);
            if (opcode == MessageVoice) voice = new(use, source, line, instruction + 4);
        }
        return (lines, calls, true);
    }

    private static void ParseWithoutSourceMarkers(
        ReadOnlySpan<byte> code, int start, int end, string script, HashSet<int> targets, BitArray? reachable,
        IReadOnlyDictionary<int, BurikoSceneImages.Role> imageRoles, Span<Argument> buffer,
        List<DialogueLine> lines, List<MediaCall> calls, CancellationToken token)
    {
        PendingVoice? voice = null;
        int used = 0, pushStart = -1, operations = 0;

        for (int offset = 0; offset < end;)
        {
            if ((operations++ & 4095) == 0) token.ThrowIfCancellationRequested();
            if (targets.Contains(offset))
            {
                used = 0;
                pushStart = -1;
                voice = null;
            }
            int opcode = Word(code, offset);
            int width = Width(opcode);
            if (opcode is 0 or 3)
            {
                if (used == 0)
                {
                    if (voice != null && voice.NextMarker != offset) voice = null;
                    pushStart = offset;
                }
                if (used < buffer.Length)
                    buffer[used++] = new(opcode, Word(code, offset + 4));
                else
                {
                    used = 0;
                    pushStart = -1;
                    voice = null;
                }
                offset += width;
                continue;
            }

            var arguments = buffer[..used];
            int stmtStart = pushStart >= 0 ? pushStart : offset;
            used = 0;
            pushStart = -1;

            if (opcode == Ruby && voice is { ThroughRuby: false } && voice.NextMarker == stmtStart &&
                Matches(arguments, "SS") &&
                Literal(code, arguments[0].Value, end) is { Length: > 0 } &&
                Literal(code, arguments[1].Value, end) is { Length: > 0 })
            {
                voice = voice with { NextMarker = offset + width, ThroughRuby = true };
                offset += width;
                continue;
            }

            if (opcode == Message && (Matches(arguments, "IIISS") || Matches(arguments, "IIIIS") && arguments[3].Value == 0))
            {
                PendingVoice? activeVoice = voice != null && voice.NextMarker == stmtStart ? voice : null;
                TryEmitMessage(code, start, end, script, offset, 0, arguments, activeVoice, lines);
                voice = null;
                offset += width;
                continue;
            }

            voice = null;
            if (MediaCalls.TryGetValue(opcode, out var shape) && Matches(arguments, shape.Arguments))
            {
                string? key = ResourceLiteral(code, arguments, end);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    var layer = reachable is not null && reachable[stmtStart / 4] && reachable[offset / 4] &&
                        imageRoles.TryGetValue(opcode, out var role) && role.Accepts(arguments) ? role : null;
                    var use = new MediaCall(script, shape.Kind, shape.Category, key, opcode, start + offset, layer,
                        layer is null ? 0 : arguments[^1].Value);
                    calls.Add(use);
                    if (opcode == MessageVoice) voice = new(use, "", 0, offset + width);
                }
            }
            offset += width;
        }
    }

    private static void TryEmitMessage(
        ReadOnlySpan<byte> code, int start, int end, string script, int instruction, int line,
        ReadOnlySpan<Argument> arguments, PendingVoice? voice, List<DialogueLine> lines)
    {
        string? text = Literal(code, arguments[4].Value, end);
        string? speaker = arguments[3].Opcode == 3 ? Literal(code, arguments[3].Value, end) : "";
        if (string.IsNullOrWhiteSpace(text) || speaker == null ||
            text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return;

        var fragment = new DialogueLine
        {
            Id = script + "#" + instruction / 4, Kind = "script-text", SourceScript = script,
            ScriptOffset = start + instruction, SourceLine = line, Original = text, Speaker = speaker,
            VoiceStatus = "no-direct-reference",
        };
        if (voice != null)
        {
            var call = voice.Call;
            fragment.VoiceName = call.Key;
            fragment.VoiceCall = new(script, call.Operation, call.Key, call.Offset, voice.Line);
            string ruby = voice.ThroughRuby ? "，经相邻的 0x14B 注音" : "";
            fragment.VoiceEvidence = $"{call.Operation} @ {call.Offset}{ruby} → 0x140 @ {fragment.ScriptOffset}";
        }
        lines.Add(fragment);
    }
}
