using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class YurisScenario
{
    private sealed record Companions(StaticScenarioSource? SchemaSource, CommandList? Schema, ScriptList? Scripts, LabelList? Labels);
    private sealed record ScriptEdition(StaticScenarioSource Source, string Folder, Companions Companions,
        StaticScenarioSource Table, CommandList Schema, ScriptLayout Layout, uint Key, Encoding TextEncoding)
    {
        internal VerifiedScript Decode() => new(Decrypt(Source.Data, Layout, Key), Layout, Key, TextEncoding);
    }
    private sealed record ScriptProofs(SoundContract? Sound, MessageTextRules? Messages, IReadOnlyDictionary<string, StaticScenarioSource>? VisualCalls);

    internal static void Read(StaticScenarioContext context)
    {
        var main = context.Sources.Where(source => source.Overlay == null)
            .ToDictionary(source => source.Member, StaticScenarioFiles.Names);
        var mainDirectories = new Dictionary<string, Companions>(StaticScenarioFiles.Names);
        var primary = ReadLayer(main, mainDirectories);
        var bases = primary.ToDictionary(item => item.Source.Member, StaticScenarioFiles.Names);
        var primaryFolders = primary.ToLookup(item => item.Folder, StaticScenarioFiles.Names);
        var primaryIndices = new Dictionary<string, Dictionary<int, ScriptEdition>>(StaticScenarioFiles.Names);
        var primaryProofs = new Dictionary<string, ScriptProofs>(StaticScenarioFiles.Names);
        foreach (var directory in primaryFolders)
        {
            var indexed = IndexScripts(directory);
            primaryIndices.Add(directory.Key, indexed);
            var first = directory.First();
            var details = first.Companions;
            SoundContract? sound = null;
            MessageTextRules? messages = null;
            IReadOnlyDictionary<string, StaticScenarioSource>? visualCalls = null;
            if (details.Scripts is { } list && details.Labels is { } labels &&
                labels.Scripts.SelectMany(group => group).Any(label => IsContractLabel(label.Name)) &&
                context.YurisBaseFailure(first.Table, requireContractSource: true) is null &&
                context.YurisBaseFailure(list.Source, requireContractSource: true) is null &&
                context.YurisBaseFailure(labels.Source, requireContractSource: true) is null)
            {
                (StaticScenarioSource Source, VerifiedScript Script)? Resolve(int id) => ResolvePrimary(indexed, id, requireContractSource: true);
                sound = ProveSoundContract(first.Schema, first.Table, list, labels, Resolve, context.Token);
                messages = ProveMessageText(context, first.Table, first.Schema, list, labels, Resolve);
                if (sound != null) visualCalls = ProveVisualCalls(first.Schema, list, labels, Resolve, context.Token);
            }
            primaryProofs.Add(directory.Key, new(sound, messages, visualCalls));
        }
        foreach (var item in primary)
        {
            context.Token.ThrowIfCancellationRequested();
            var (sound, messages, visualCalls) = primaryProofs[item.Folder];
            bool trusted = (sound != null || messages != null) && context.YurisBaseFailure(item.Source, requireContractSource: true) is null;
            ReadUses(context, item.Source, item.Table, item.Decode(), item.Schema, item.Companions.Scripts, item.Companions.Labels,
                trusted ? sound : null, trusted ? messages : null, trusted ? visualCalls : null);
        }
        foreach (var layer in context.Sources.Where(source => source.Overlay != null).GroupBy(source => source.Overlay!, StaticScenarioFiles.Names))
        {
            if (context.YurisOverlayFailure(layer.Key) is { } failure)
            {
                foreach (var source in layer) context.Reject(source, failure);
                continue;
            }
            var translated = ReadLayer(layer.ToDictionary(source => source.Member, StaticScenarioFiles.Names), new(StaticScenarioFiles.Names));
            var patchProofs = new Dictionary<string, MessageTextRules?>(StaticScenarioFiles.Names);
            foreach (var directory in translated.GroupBy(item => item.Folder, StaticScenarioFiles.Names))
            {
                var first = directory.First();
                var original = primaryFolders[directory.Key].FirstOrDefault();
                MessageTextRules? messages = null;
                if (original != null && StaticScenarioFiles.Names.Equals(original.Table.Asset.Sha256, first.Table.Asset.Sha256) &&
                    context.YurisBaseFailure(original.Table) is null &&
                    SelectMetadata(first.Companions.Scripts, original.Companions.Scripts, "yst_list.ybn", item => item.Source) is { } list &&
                    SelectMetadata(first.Companions.Labels, original.Companions.Labels, "ysl.ybn", item => item.Source) is { } labels)
                {
                    var mounted = IndexScripts(directory);
                    var originalIndex = primaryIndices[directory.Key];
                    (StaticScenarioSource Source, VerifiedScript Script)? Resolve(int id)
                    {
                        string member = directory.Key + "yst" + id.ToString("D5", CultureInfo.InvariantCulture);
                        if (mounted.TryGetValue(id, out var edition))
                            return originalIndex.TryGetValue(id, out var baseScript) &&
                                StaticScenarioFiles.Names.Equals(edition.Source.Member, baseScript.Source.Member)
                                    ? (edition.Source, edition.Decode()) : null;
                        if (context.HasMountedYurisMember(layer.Key, member + ".ybn") ||
                            context.HasMountedYurisMember(layer.Key, member + ".ystb")) return null;
                        return ResolvePrimary(originalIndex, id);
                    }
                    messages = ProveMessageText(context, first.Table, first.Schema, list, labels, Resolve);
                }
                patchProofs.Add(directory.Key, messages);

                T? SelectMetadata<T>(T? mounted, T? original, string name, Func<T, StaticScenarioSource> source) where T : class =>
                    mounted ?? (original != null && !context.HasMountedYurisMember(layer.Key, directory.Key + name) &&
                        context.YurisBaseFailure(source(original)) is null ? original : null);
            }
            foreach (var item in translated)
            {
                context.Token.ThrowIfCancellationRequested();
                var script = item.Decode();
                ReadUses(context, item.Source, item.Table, script, item.Schema, item.Companions.Scripts, item.Companions.Labels,
                    null, patchProofs[item.Folder]);
                context.YurisOverlays.Add(ProveEdition(context, item.Source, item.Table, item.Schema, script,
                    bases.GetValueOrDefault(item.Source.Member)));
            }
        }

        (StaticScenarioSource Source, VerifiedScript Script)? ResolvePrimary(Dictionary<int, ScriptEdition> indexed, int id, bool requireContractSource = false) =>
            indexed.TryGetValue(id, out var parsed) && context.YurisBaseFailure(parsed.Source, requireContractSource) is null
                ? (parsed.Source, parsed.Decode()) : null;

        List<ScriptEdition> ReadLayer(Dictionary<string, StaticScenarioSource> members, Dictionary<string, Companions> directories)
        {
            var result = new List<ScriptEdition>();
            var singleInstruction = new List<ScriptEdition>();
            foreach (var source in members.Values)
            {
                context.Token.ThrowIfCancellationRequested();
                if (IsMetadata(source)) continue;
                try
                {
                    var layout = ReadLayout(source.Data, allowRelocatedValues: source.Overlay != null);
                    string folder = source.Member[..(source.Member.LastIndexOf('/') + 1)];
                    var companions = GetCompanions(members, directories, folder);
                    var definitions = companions;
                    if (source.Overlay is { } package && companions.SchemaSource == null)
                    {
                        if (context.HasMountedYurisMember(package, folder + "ysc.ybn"))
                            throw new InvalidDataException("虚拟挂载目录内的 YSCM 不唯一或未通过核验");
                        definitions = GetCompanions(main, mainDirectories, folder);
                        if (definitions.SchemaSource is { } baseTable && context.YurisBaseFailure(baseTable) is { } failure)
                            throw new InvalidDataException("无法复用主包 YSCM：" + failure);
                    }
                    if (definitions.SchemaSource is not { } table)
                        throw new InvalidDataException("缺少唯一、通过核验且与脚本同目录的 YSCM 指令表（ysc.ybn）");
                    if (definitions.Schema is not { } schema || schema.Version != layout.Version)
                        throw new InvalidDataException("YSCM 指令表未通过核验或和 YSTB 版本不符");

                    var script = IsSingleInstructionLayout(layout)
                        ? ReadSingleTerminator(source.Data, layout, schema, 0)
                        : ReadScript(source.Data, layout, schema, context.Token);
                    var edition = new ScriptEdition(source, folder, companions, table, schema, layout,
                        script?.Key ?? 0, script?.TextEncoding ?? DataJson.Japanese);
                    if (script is null) singleInstruction.Add(edition);
                    else
                    {
                        context.Parsed(source, script.TextEncoding.CodePage);
                        result.Add(edition);
                    }
                }
                catch (InvalidDataException exception)
                {
                    context.Reject(source, exception.Message);
                }
            }
            if (singleInstruction.Count > 0)
            {
                var siblingKeys = new Dictionary<ScriptList, HashSet<uint>>(ReferenceEqualityComparer.Instance);
                foreach (var edition in result)
                {
                    context.Token.ThrowIfCancellationRequested();
                    if (IsSingleInstructionLayout(edition.Layout) || KeyGroup(edition) is not { } group) continue;
                    if (!siblingKeys.TryGetValue(group, out var keys)) siblingKeys[group] = keys = [];
                    keys.Add(edition.Key);
                }
                foreach (var edition in singleInstruction)
                {
                    context.Token.ThrowIfCancellationRequested();
                    if (KeyGroup(edition) is not { } group || !siblingKeys.TryGetValue(group, out var keys) || keys.Count != 1)
                    {
                        context.Reject(edition.Source, "单指令 YSTB 缺少同包、同版 YSTL 的唯一已验证 XOR 键。");
                        continue;
                    }
                    uint key = keys.Single();
                    var decoded = ReadSingleTerminator(edition.Source.Data, edition.Layout, edition.Schema, key);
                    if (decoded is null)
                    {
                        context.Reject(edition.Source, "单指令 YSTB 的完整终结指令字或源码行号未通过核验。");
                        continue;
                    }
                    context.Parsed(edition.Source, decoded.TextEncoding.CodePage,
                        $"同包 YSTL {group.Source.Asset.Id} 的唯一已验证 XOR 键 · 同版 YSCM {edition.Table.Asset.Id} · 无操作数终结指令");
                    result.Add(edition with { Key = key, TextEncoding = decoded.TextEncoding });
                }
            }
            return result;

            ScriptList? KeyGroup(ScriptEdition edition)
            {
                if (edition.Source.Overlay != null || edition.Companions.Scripts is not { } group ||
                    group.Version != edition.Layout.Version || !TryScriptIndex(edition.Source.Member, out int id) ||
                    !group.Paths.ContainsKey(id)) return null;
                string package = edition.Source.Asset.Package;
                return StaticScenarioFiles.Names.Equals(package, group.Source.Asset.Package) &&
                    StaticScenarioFiles.Names.Equals(package, edition.Table.Asset.Package) &&
                    context.YurisBaseFailure(edition.Source) is null && context.YurisBaseFailure(group.Source) is null &&
                    context.YurisBaseFailure(edition.Table) is null ? group : null;
            }
        }

        Companions GetCompanions(Dictionary<string, StaticScenarioSource> members, Dictionary<string, Companions> directories, string folder)
        {
            if (directories.TryGetValue(folder, out var existing)) return existing;
            var table = members.GetValueOrDefault(folder + "ysc.ybn");
            var list = members.GetValueOrDefault(folder + "yst_list.ybn");
            var labels = members.GetValueOrDefault(folder + "ysl.ybn");
            var companions = new Companions(table, ReadCompanion(context, table, metadata => ReadCommandList(metadata.Data)),
                ReadCompanion(context, list, metadata => ReadScriptList(metadata, context.Token)),
                ReadCompanion(context, labels, metadata => ReadLabelList(metadata, context.Token)));
            directories.Add(folder, companions);
            return companions;
        }
    }

    private static bool IsContractLabel(string? name) => string.Equals(name, "es.SND", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, CheckName, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<int, ScriptEdition> IndexScripts(IEnumerable<ScriptEdition> versions) => versions
        .Select(item => (Item: item, Index: TryScriptIndex(item.Source.Member, out int index) ? index : -1))
        .Where(entry => entry.Index >= 0).GroupBy(entry => entry.Index).Where(group => group.Count() == 1)
        .ToDictionary(group => group.Key, group => group.Single().Item);

    private static ChinesePatchText.YurisOverlay ProveEdition(StaticScenarioContext context, StaticScenarioSource source,
        StaticScenarioSource table, CommandList schema, VerifiedScript script, ScriptEdition? original)
    {
        var unchanged = new HashSet<int>();
        string? failure = original is null ? "缺少唯一且通过核验的同路径原脚本"
            : context.YurisBaseFailure(original.Source) ?? context.YurisBaseFailure(original.Table);
        if (original != null && failure != null) context.Pending(source.Asset.Id + " · 底本来源待核 · " + failure);
        if (failure == null && !StaticScenarioFiles.Names.Equals(original!.Table.Asset.Sha256, table.Asset.Sha256))
            failure = "两份 YSCM 指令表的 SHA-256 不一致";
        if (failure == null)
        {
            bool same = SameEditionStructure(original!.Decode(), script, schema, unchanged, context.Token);
            if (!context.HasUniqueYurisOverlay(source.Member)) failure = "同逻辑路径存在多个 EVB 覆盖脚本";
            else if (!same) failure = "指令、源行、显示控制或非显示参数存在差异";
        }
        string evidence = $"{ChinesePatchText.YurisMountEvidence}{source.Member} · YSTB v{script.Layout.Version} · " +
            $"同版 YSCM {table.Asset.Id} · 指令、源行、显示控制及非显示参数一致";
        return new(source.Asset.Id, source.Overlay!, script.TextEncoding.CodePage, original?.Source.Asset.Id,
            original?.TextEncoding.CodePage, failure == null ? evidence : null, failure, unchanged);
    }

    private static bool SameEditionStructure(VerifiedScript original, VerifiedScript patch, CommandList schema,
        HashSet<int> unchanged, CancellationToken token)
    {
        if (original.Layout.Version != patch.Layout.Version || original.Layout.Count != patch.Layout.Count ||
            !original.Bytes.AsSpan(HeaderSize, original.Layout.CodeSize).SequenceEqual(patch.Bytes.AsSpan(HeaderSize, patch.Layout.CodeSize)) ||
            !original.Bytes.AsSpan(original.Layout.Lines, original.Layout.Count * sizeof(uint))
                .SequenceEqual(patch.Bytes.AsSpan(patch.Layout.Lines, patch.Layout.Count * sizeof(uint)))) return false;

        int left = original.Layout.Arguments, right = patch.Layout.Arguments;
        bool same = true;
        for (int index = 0; index < original.Layout.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            int start = HeaderSize + index * InstructionSize;
            string name = schema.Commands[original.Bytes[start]];
            int count = original.Bytes[start + 1];
            for (int slot = 0; slot < count; slot++, left += OperandSize, right += OperandSize)
            {
                var one = ReadOperand(original.Bytes, left);
                var two = ReadOperand(patch.Bytes, right);
                if (one.Id != two.Id || one.Type != two.Type || one.Assignment != two.Assignment)
                {
                    same = false;
                    continue;
                }
                if (name == "RETURNCODE" || IsControlTransferOperand(name, count, slot))
                {
                    if (one.Size != two.Size || one.Offset != two.Offset) same = false;
                }
                else if (name == "WORD" && one.Type == 0)
                {
                    var a = original.Value(one);
                    var b = patch.Value(two);
                    if (!SameWordControls(a, original.TextEncoding, b, patch.TextEncoding)) same = false;
                    if (a.SequenceEqual(b)) unchanged.Add(start);
                }
                else if (name is "WORD" or "_" && Literal(original, one) != null && Literal(patch, two) != null)
                {
                    if (original.Value(one).SequenceEqual(patch.Value(two))) unchanged.Add(start);
                }
                else if (!original.Value(one).SequenceEqual(patch.Value(two))) same = false;
            }
        }
        return same;
    }

    private static T? ReadCompanion<T>(StaticScenarioContext context, StaticScenarioSource? source, Func<StaticScenarioSource, T> read)
        where T : class
    {
        if (source is null) return null;
        try
        {
            T value = read(source);
            context.Parsed(source);
            return value;
        }
        catch (InvalidDataException exception)
        {
            context.Reject(source, exception.Message);
            return null;
        }
    }

    private static bool IsMetadata(StaticScenarioSource source)
    {
        string name = Path.GetFileName(source.Member).ToLowerInvariant();
        return name is "ysc.ybn" or "yst_list.ybn" or "ysl.ybn" || HasMagic(source.Data, "YSCF"u8) || HasMagic(source.Data, "YSLB"u8) ||
            HasMagic(source.Data, "YSER"u8) || HasMagic(source.Data, "YSVR"u8) || HasMagic(source.Data, "YSTD"u8);
    }

    private static void ReadUses(StaticScenarioContext context, StaticScenarioSource source, StaticScenarioSource schemaSource,
        VerifiedScript script, CommandList schema, ScriptList? list, LabelList? labels,
        SoundContract? sound, MessageTextRules? messages, IReadOnlyDictionary<string, StaticScenarioSource>? visualCalls = null)
    {
        string format = script.Key == 0 ? "YSTB 明文" : "YSTB 四字节 XOR";
        if (sound != null && HasSoundOverride(script, schema, sound, context.Token))
        {
            context.Pending($"{source.Member} · 改写声音路由表或注册内容，es.SND 引用待核。");
            sound = null;
        }
        string section = source.Member;
        string sectionEvidence = $"{format} v{script.Layout.Version} · CP{script.TextEncoding.CodePage} · {source.Asset.Id} · 指令表 {schemaSource.Asset.Id}";
        ScriptLabel[] scenes = [];
        bool verifiedLabels = false;
        if (list is not null && list.Version == script.Layout.Version && TryScriptIndex(source.Member, out int scriptIndex) &&
            list.Paths.TryGetValue(scriptIndex, out var row))
        {
            section = row.Path;
            sectionEvidence += $" · YSTL {list.Source.Asset.Id} 指向编号 {scriptIndex:D5}";
            scenes = SceneLabels(context, source, script.Layout, labels, scriptIndex, row.LabelCount, out verifiedLabels);
        }

        var voice = sound != null && verifiedLabels ? new VoiceBlock() : null;
        var controlTargets = voice != null ? ControlEntries(script, schema) : null;
        var messageNames = AnalyzeMessageNames(source, script, schema, messages, scenes, verifiedLabels, context.Token);
        var messageSources = messageNames?.SupportingScripts is { Count: > 0 } additionalSources
            ? messages!.SupportingScripts.Concat(additionalSources).ToArray()
            : messages?.SupportingScripts;
        int position = script.Layout.Arguments;
        int nextScene = 0;
        string activeSection = section;
        string activeEvidence = sectionEvidence;
        for (int index = 0; index < script.Layout.Count; index++)
        {
            context.Token.ThrowIfCancellationRequested();
            if (controlTargets?.Contains(index) == true) voice!.Clear();
            if (nextScene < scenes.Length && scenes[nextScene].Instruction == index)
            {
                voice?.Clear();
                var scene = scenes[nextScene++];
                activeSection = scene.Name is null ? section : $"{section} · {scene.Name}";
                activeEvidence = scene.Name is null ? sectionEvidence : $"{sectionEvidence} · YSLB {labels!.Source.Asset.Id} 指令 {index}";
            }
            int offset = HeaderSize + index * InstructionSize;
            byte opcode = script.Bytes[offset];
            int count = script.Bytes[offset + 1];
            string command = schema.Commands[opcode];
            switch (command)
            {
                case "WORD" or "_":
                {
                    var operand = ReadOperand(script.Bytes, position);
                    string? text = command == "WORD" && operand.Type == 0 ? DecodeWord(script.Value(operand), script.TextEncoding) : Literal(script, operand);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var nameState = messageNames?.States.GetValueOrDefault(index) ?? default;
                        var message = ClassifyMessageText(text, messages, nameState);
                        string evidence = activeEvidence;
                        if (messages != null && message.Kind != "script-text")
                        {
                            evidence += " · " + messages.Evidence;
                            if (nameState.EvidenceOffset is int nameOffset) evidence += $" · 姓名窗指令 0x{nameOffset:X}";
                            context.RecordMessageSources(source, messageSources!);
                        }
                        var line = context.AddLine(source, message.Text, message.Speaker, offset, script.Line(index), activeSection, evidence, message.Kind);
                        if (message.Text != text) line.RawText = text;
                        line.SourceScope = $"{source.Member} · YSTB 0x{offset:X}";
                        if (voice?.Cue is { } cue)
                            context.Use(source, cue.Member, "语音", cue.Operation, cue.Offset, line,
                                voice.SupportingScripts(sound!.SupportingScripts), cue.SourceLine, cue.Channel, cue.RawId);
                    }
                    else if (text is null)
                        context.Pending($"{source.Member} · {command} 含动态显示表达式，待核。");
                    voice?.Clear();
                    break;
                }
                case "CG" or "SOUND" when source.Overlay == null:
                    if (command == "SOUND") voice?.Clear();
                    ReadMediaUse(context, source, schemaSource, script, schema.Operands[opcode], position, count, offset, command);
                    break;
                case "GOSUB":
                    if (sound != null && TryReadSoundCall(script, schema.Operands[opcode], position, count, out var call))
                    {
                        if (sound.TryResolve(call, out var route) && call is { Channel: int channel, Id: { } rawId } &&
                            StaticScenarioFiles.Member(route.Reference) is { } reference)
                        {
                            string file = context.YurisSoundMember(reference);
                            string operation = $"YSTB GOSUB es.SND · PINT={channel} · PSTR2={rawId} · {reference}";
                            if (route.Channel == SoundChannel.Voice)
                                voice?.Push(new(file, operation, offset, script.Line(index), channel, rawId));
                            else context.Use(source, file, route.Channel == SoundChannel.Music ? "音乐" : "音效", operation,
                                offset, support: sound.SupportingScripts);
                        }
                        else
                        {
                            voice?.Push(null);
                            context.Pending($"{source.Member} · es.SND 入口参数、声音通道或静态文件路径待核。");
                        }
                    }
                    else if (voice != null && visualCalls != null &&
                        GosubTarget(script, schema.Operands[opcode], position, count) is { } target && visualCalls.TryGetValue(target, out var helper))
                    {
                        voice.CrossVisualCall(helper);
                    }
                    else
                    {
                        voice?.Clear();
                        context.Pending($"{source.Member} · GOSUB 子程序的文本、资源用途与台词绑定待核。");
                    }
                    break;
                case "CGACT" or "CGEND" or "CGINFO" or "WAIT":
                    break;
                default:
                    voice?.Clear();
                    break;
            }
            position += count * OperandSize;
        }
    }

    private sealed record VoiceCue(string Member, string Operation, int Offset, int SourceLine, int Channel, string RawId);

    private static bool HasSoundOverride(VerifiedScript script, CommandList schema, SoundContract sound, CancellationToken token)
    {
        int position = script.Layout.Arguments;
        for (int index = 0; index < script.Layout.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            int start = HeaderSize + index * InstructionSize;
            byte opcode = script.Bytes[start];
            int count = script.Bytes[start + 1];
            if (SoundWritesProtectedVariable(script, schema.Commands[opcode], schema.Operands[opcode], position, count, sound)) return true;
            position += count * OperandSize;
        }
        return false;
    }

    private sealed class VoiceBlock
    {
        private bool sawVoice;
        private List<StaticScenarioSource>? visualSupport;
        internal VoiceCue? Cue { get; private set; }

        internal void Push(VoiceCue? cue)
        {
            Cue = sawVoice ? null : cue;
            sawVoice = true;
        }

        internal void CrossVisualCall(StaticScenarioSource source)
        {
            if (Cue != null) (visualSupport ??= []).Add(source);
        }

        internal IReadOnlyList<StaticScenarioSource> SupportingScripts(IReadOnlyList<StaticScenarioSource> sound) =>
            visualSupport is null ? sound : [.. sound, .. visualSupport];

        internal void Clear()
        {
            sawVoice = false;
            Cue = null;
            visualSupport = null;
        }
    }

    private static IReadOnlyDictionary<string, StaticScenarioSource> ProveVisualCalls(CommandList schema, ScriptList scripts,
        LabelList labels, Func<int, (StaticScenarioSource Source, VerifiedScript Script)?> resolve, CancellationToken token)
    {
        var visualLabels = labels.Scripts.SelectMany(group => group.Select(label => (Script: group.Key, Label: label)))
            .Where(entry => entry.Label.Name is { } name && name.StartsWith("es.SP.", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".SET", StringComparison.OrdinalIgnoreCase))
            .GroupBy(entry => entry.Label.Name!, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
            .Select(group => group.Single()).ToLookup(entry => entry.Script);
        var result = new Dictionary<string, StaticScenarioSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in visualLabels)
        {
            token.ThrowIfCancellationRequested();
            if (!scripts.Paths.TryGetValue(group.Key, out var row) || resolve(group.Key) is not { } script ||
                script.Script.Layout.Version != schema.Version || script.Script.Layout.Count > 25000) continue;
            var entries = labels.Scripts[group.Key].Select(label => label.Instruction).Order().ToArray();
            if (entries.Length != row.LabelCount || entries.Any(point => point >= script.Script.Layout.Count)) continue;
            var code = DecodeSoundInstructions(script.Script, schema, token);
            foreach (var entry in group)
            {
                int start = entry.Label.Instruction;
                int end = entries.Where(point => point > start).DefaultIfEmpty(code.Length).First();
                if (entries.Count(point => point == start) != 1 || end - start is < 2 or > 16 ||
                    code[end - 1] is not { Command: "RETURN", Operands.Length: 0 }) continue;
                // A coordinate setter may read or write numeric array cells and return. No text, audio or control transfer is admitted.
                if (code[start..(end - 1)].All(IsNumericArrayWrite)) result.Add(entry.Label.Name!, script.Source);
            }
        }
        return result;

        static bool IsNumericArrayWrite(SoundInstruction row) => row is { Command: "LET", Operands: [var left, var right] } &&
            left.Descriptor is { Id: 0, Type: 1, Assignment: 0 or 1 } && right.Descriptor is { Id: 0, Type: 1, Assignment: 0 } &&
            ArrayCell(left.Value) && (right.Value is [{ Op: 'N' }] || ArrayCell(right.Value));

        static bool ArrayCell(SoundToken[] value) => value is [var array, var index, { Op: ')' }] && SoundArray(array, '@') &&
            (index.Op == 'N' || Scalar(index, '@'));
    }

    private static HashSet<int> ControlEntries(VerifiedScript script, CommandList schema)
    {
        var targets = new HashSet<int>();
        int position = script.Layout.Arguments;
        for (int index = 0; index < script.Layout.Count; index++)
        {
            int start = HeaderSize + index * InstructionSize;
            string name = schema.Commands[script.Bytes[start]];
            int count = script.Bytes[start + 1];
            for (int slot = 0; slot < count; slot++, position += OperandSize)
            {
                if (!IsControlTransferOperand(name, count, slot)) continue;
                int target = (int)ReadOperand(script.Bytes, position).Size;
                targets.Add(target);
                // Some VM branches resume after the indexed branch marker.
                if (target < script.Layout.Count) targets.Add(target + 1);
            }
        }
        return targets;
    }

    private static void ReadMediaUse(StaticScenarioContext context, StaticScenarioSource source, StaticScenarioSource schemaSource,
        VerifiedScript script, Parameter[] parameters, int start, int count, int offset, string command)
    {
        Operand? file = FindOperand(script, parameters, start, count, "FILE");
        if (file is null) return;
        string operation = $"YSTB {command}.FILE";
        string? path = Literal(script, file.Value);
        if (path is null)
        {
            context.Pending($"{source.Member} · {operation} 含动态或不支持的路径值，待核。");
            return;
        }
        if (path.Length == 0) return;
        if (StaticScenarioFiles.Member(path) is null)
        {
            context.Pending($"{source.Member} · {operation} 路径无法按引擎相对名核验。");
            return;
        }

        if (command == "CG")
        {
            context.Use(source, path, "场景图像", operation, offset, support: [schemaSource]);
            return;
        }
        // The manual names BGM and BGM2 as music lines. Arbitrary SOUND IDs have no built-in line binding.
        // https://yu-ris.net/manual/yu-ris/html/sound/sound.html
        var id = FindOperand(script, parameters, start, count, "ID");
        var channel = id is not null ? Literal(script, id.Value)?.ToUpperInvariant() : null;
        if (channel is "BGM" or "BGM2")
            context.Use(source, path, "音乐", $"{operation} ID={channel}", offset, support: [schemaSource]);
        else
            context.Pending($"{source.Member} · {operation} 缺少可核验的音频用途或台词绑定协议。");
    }

    private static Operand? FindOperand(VerifiedScript script, Parameter[] parameters, int start, int count, string name)
    {
        int id = -1;
        for (int index = 0; index < parameters.Length; index++)
        {
            if (parameters[index].Name != name) continue;
            if (id >= 0 || parameters[index].Type != 3) return null;
            id = index;
        }
        if (id < 0) return null;
        Operand? match = null;
        for (int slot = 0; slot < count; slot++)
        {
            Operand operand = ReadOperand(script.Bytes, start + slot * OperandSize);
            if (operand.Id != id) continue;
            if (match is not null) return null;
            match = operand;
        }
        return match;
    }

    private static bool TryScriptIndex(string member, out int index)
    {
        index = 0;
        var filename = Path.GetFileNameWithoutExtension(member.AsSpan());
        return filename.Length == 8 && filename.StartsWith("yst", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(filename[3..], NumberStyles.None, CultureInfo.InvariantCulture, out index) && index <= ushort.MaxValue;
    }
}
