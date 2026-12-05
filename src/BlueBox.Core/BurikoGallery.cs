using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class BurikoGallery
{
    private const int RegisteredRow = 0x139, CheckImages = 0x13c, SourceMarker = 0x7f;
    private const int MaxImagesPerRow = 128;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record Registry(string ScriptId, int WorkAddress, int RowHandler, int CheckHandler);
    private sealed record SceneArchive(BurikoArchiveAliases.Alias Alias, string DriverId, string LoaderId, int LoadOffset);
    private sealed record Launch(string SceneName, string ScriptId, int Selector, int ImageLoad, BurikoArchiveAliases.Alias Archive);
    private sealed record Image(string Name, int Offset);
    private sealed record Row(Image[] Images, string Thumbnail, int Check, int Register);

    internal static void Collect(ProjectSession project, List<ScriptResourceUse> uses, CancellationToken token)
    {
        var aliases = BurikoArchiveAliases.Read(project, token);
        if (aliases.Count == 0 || BurikoScenarioProviders.Read(project, token) is not { } driver) return;
        var entries = project.Assets.Where(a => a.EntranceEngine is null or "bgi" && a.ArchiveIndex.HasValue && a.OriginalName != null)
            .ToLookup(a => Key(a.OriginalName!), Names);
        var sourceArchive = ReadSceneArchive(project, entries, aliases, token);
        if (sourceArchive == null || !sourceArchive.Alias.HasCompleteDirectory(project)) return;
        var registered = SystemPrograms(project, token)
            .Where(item => item.Script.OriginalName is string name && driver.Modules.ContainsKey(name))
            .SelectMany(item => BurikoProgramDispatch.Read(item.Program)
                .Where(row => row.Table == driver.Table && row.Opcode is RegisteredRow or CheckImages)
                .Select(row => (item.Script, item.Program, Row: row))).Take(3).ToArray();
        if (registered is not [var first, var second] || first.Script.Id != second.Script.Id ||
            ReadRegistry(first.Script, first.Program, first.Row, second.Row) is not { } registry) return;

        var added = uses.Select(u => (u.AssetId, u.Category)).ToHashSet();
        var launches = SystemPrograms(project, token)
            .SelectMany(item => ReadLaunches(item.Script, item.Program, registry.WorkAddress, aliases))
            .GroupBy(launch => Key(launch.SceneName), Names);
        foreach (var group in launches)
        {
            token.ThrowIfCancellationRequested();
            var references = group.DistinctBy(launch => (launch.ScriptId, launch.Archive.Name)).Take(2).ToArray();
            if (references is not [var launch] || !launch.Archive.HasCompleteDirectory(project)) continue;
            var sources = entries[group.Key].Where(a => sourceArchive.Alias.Matches(a.Package)).Take(2).ToArray();
            if (sources is not [{ Kind: "script", Error.Length: 0 } script] || !BurikoArchiveAliases.HasCompleteDirectory(project, script.Package) ||
                !script.Name.EndsWith(".bsc", StringComparison.OrdinalIgnoreCase)) continue;

            string[] dependencyIds = [registry.ScriptId, sourceArchive.DriverId, sourceArchive.LoaderId,
                sourceArchive.Alias.ScriptId, launch.Archive.ScriptId];
            string[] dependencies = dependencyIds.Distinct(Names).ToArray();
            foreach (var row in ReadVerifiedRows(project, script, token))
            {
                string operation = $"BGI 鉴赏 0x13C @0x{row.Check:X} → 0x139 @0x{row.Register:X}" +
                    $"（注册处理器 @0x{registry.RowHandler:X}，检查处理器 @0x{registry.CheckHandler:X}，" +
                    $"场景装载 80:30 @0x{sourceArchive.LoadOffset:X}，查看程序 @0x{launch.Selector:X} → 90:10 @0x{launch.ImageLoad:X}）";
                foreach (var image in row.Images)
                    Add(image.Name, image.Offset, "CG", operation + " 原图");
                Add(row.Thumbnail, row.Register, "界面", operation + " 缩略图");
            }

            void Add(string reference, int offset, string category, string operation)
            {
                var assets = entries[Key(reference)].Where(a => launch.Archive.Matches(a.Package)).Take(2).ToArray();
                if (assets is [{ Kind: "image", Error.Length: 0 } asset] &&
                    BurikoArchiveAliases.HasCompleteDirectory(project, asset.Package) && added.Add((asset.Id, category)))
                {
                    string location = $"{launch.Archive.Name}/{reference} → {asset.Package}#{asset.ArchiveIndex}:{asset.OriginalName}" +
                        $"（80:38 @0x{launch.Archive.ByteOffset:X}）";
                    uses.Add(new(asset.Id, script.Id, category, operation, location, offset, launch.ScriptId, dependencies));
                }
            }
        }
    }

    private static IEnumerable<(AssetRecord Script, BurikoProgram Program)> SystemPrograms(ProjectSession project, CancellationToken token) =>
        BurikoProgramImages.ReadPrograms(project, token).Where(item => Names.Equals(item.Script.Package, "sysprg.arc"));

    private static SceneArchive? ReadSceneArchive(ProjectSession project, ILookup<string, AssetRecord> entries,
        IReadOnlyDictionary<string, BurikoArchiveAliases.Alias> aliases, CancellationToken token)
    {
        var drivers = entries["scrdrv._bp"].Where(a => Names.Equals(a.Package, "sysprg.arc")).Take(2).ToArray();
        if (drivers is not [var driver] || !BurikoProgramImages.IsProgramAsset(driver) ||
            BurikoProgram.ReadVerified(project, driver, token) is not { } program) return null;
        var code = program.Instructions;
        var candidates = new List<SceneArchive>();
        for (int i = 0; i < code.Count; i++)
        {
            if (!program.IsStartupReachable(code[i].Offset) || code[i].Opcode != 0x05) continue;
            var load = new BurikoProgram.Cursor(program, i);
            if (!load.Pointer(out int archive) || !load.Pointer(out int provider) || !load.Op(0x80, 0x40) ||
                !load.Number(out int handle) || handle < 0x100 || !load.Op(0x0a, 2) ||
                !Names.Equals(program.Literal(archive, load.Offset), "sysprg.arc") ||
                program.Literal(provider, load.Offset) is not string member || !CallsGlobal(program, i + 5, handle)) continue;
            var scripts = entries[Key(member)].Where(a => Names.Equals(a.Package, "sysprg.arc")).Take(2).ToArray();
            if (scripts is [var script] && BurikoProgramImages.IsProgramAsset(script) &&
                BurikoProgram.ReadVerified(project, script, token) is { } loader &&
                ReadLoaderArchive(loader, aliases) is { } source)
                candidates.Add(new(source.Alias, driver.Id, script.Id, source.Offset));
        }
        return candidates.DistinctBy(item => (item.Alias.Name, item.LoaderId)).Take(2).ToArray() is [var result] ? result : null;
    }

    private static bool CallsGlobal(BurikoProgram program, int first, int handle)
    {
        var code = program.Instructions;
        for (int i = first; i < code.Count; i++)
        {
            if (code[i].Operand != handle || !code[i].IsInteger || !program.IsStartupReachable(code[i].Offset)) continue;
            var call = new BurikoProgram.Cursor(program, i);
            if (call.Number(handle) && call.Op(0x08, 2) && call.Op(0x16)) return true;
        }
        return false;
    }

    private static (BurikoArchiveAliases.Alias Alias, int Offset)? ReadLoaderArchive(BurikoProgram program,
        IReadOnlyDictionary<string, BurikoArchiveAliases.Alias> aliases)
    {
        var code = program.Instructions;
        var handlers = BurikoProgramDispatch.ReachableWithHandlers(program);
        var matches = new Dictionary<string, int>(Names);
        for (int i = 0; i < code.Count; i++)
        {
            if (!program.IsStartupReachable(code[i].Offset) && !handlers.Contains(code[i].Offset)) continue;
            var load = new BurikoProgram.Cursor(program, i);
            if (!load.Pointer(out int archive) || !load.Local(out _) || !load.Op(0x80, 0x30) ||
                program.Literal(archive, load.Offset) is not string name || !aliases.ContainsKey(name)) continue;
            int offset = load.Offset - 2;
            if (load.Save(out int payload) && load.Local(out _) && load.Load(payload) && load.Op(0x09, 2) &&
                load.Pointer(out int header) && load.Op(0x68) && program.Literal(header, load.Offset) == "BurikoCompiledScriptVer1.00")
                matches.TryAdd(name, offset);
        }
        if (matches.Count != 1) return null;
        var candidate = matches.Single();
        return (aliases[candidate.Key], candidate.Value);
    }

    private static Registry? ReadRegistry(AssetRecord script, BurikoProgram program, BurikoProgramDispatch.Registration first,
        BurikoProgramDispatch.Registration second)
    {
        var (row, check) = first.Opcode == RegisteredRow ? (first, second) : (second, first);
        if (row.Opcode != RegisteredRow || check.Opcode != CheckImages) return null;
        var rowCode = BurikoProgramDispatch.Function(program, row.Handler);
        var checkCode = BurikoProgramDispatch.Function(program, check.Handler);
        if (!HasLiterals(program, rowCode, "サムネイル名", "コンテンツタイプ", "コンテンツ名のポインタ配列") ||
            !HasLiterals(program, checkCode, "有効性の格納先", "検査対象コンテンツ数", "コンテンツ名のポインタ配列") ||
            ReadParameters(program, rowCode, row.Handler, 7) is not { } rowArgs ||
            ReadParameters(program, checkCode, check.Handler, 3) is not { } checkArgs ||
            !ChecksAvailability(program, checkCode, checkArgs[2], checkArgs[0]))
            return null;

        for (int i = 0; i + 6 < rowCode.Length; i++)
        {
            var condition = rowCode.AsSpan(i, 7);
            if (!condition[0].IsInteger || condition[0].Operand <= 0 || condition[1] is not { Opcode: 0x08, Operand: 2 } ||
                !condition[2].IsInteger || condition[2].Operand != 0 || condition[3].Opcode != 0x31 ||
                condition[4] is not { Opcode: 0x06, Modifier: 0x15 } || condition[5].Opcode != 0x05 ||
                condition[6] is not { Opcode: 0xb0, Operand: 0x80 } || !BurikoProgramDispatch.Straight(program, condition) ||
                program.Literal(condition[5].Operand, condition[5].Next) != "ギャラリー用ワークが確保されていません")
                continue;
            int work = condition[0].Operand;
            if (StoresContentNames(program, rowCode, work, rowArgs[0], rowArgs[1], rowArgs[5]))
                return new(script.Id, work, row.Handler, check.Handler);
        }
        return null;
    }

    private static int[]? ReadParameters(BurikoProgram program, ReadOnlySpan<BurikoProgram.Instruction> code, int entry, int count)
    {
        int end = 4 + 5 * count;
        if (code.Length < end || code[0].Offset != entry || code[0].Opcode != 0x10 || !code[1].IsInteger ||
            code[2].Opcode != 0x20 || code[3].Opcode != 0x11 || !BurikoProgramDispatch.Straight(program, code[..end]))
            return null;
        var args = new int[count];
        for (int i = 0; i < count; i++)
        {
            var call = code.Slice(4 + i * 5, 5);
            if (!call[0].IsInteger || call[0].Operand < 0x100 || call[1] is not { Opcode: 0x08, Operand: 2 } ||
                call[2].Opcode != 0x16 || call[3] is not { Opcode: 0x04 } local || !Local(local.Operand) ||
                call[4] is not { Opcode: 0x0a, Operand: 2 }) return null;
            args[i] = local.Operand;
        }
        return args.Distinct().Count() == count ? args : null;
    }

    private static bool ChecksAvailability(BurikoProgram program, BurikoProgram.Instruction[] body, int names, int validity)
    {
        var roots = body.Select(item => item.Offset).ToHashSet();
        var code = program.Instructions;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].Opcode != 0x04 || !roots.Contains(code[i].Offset)) continue;
            var row = new BurikoProgram.Cursor(program, i);
            if (ReadIndexedName(ref row, names, out int index, out int resolved) &&
                row.Local(out int buffer) && row.Load(resolved) && row.Op(0x6a) && row.Local(buffer) && row.Op(0x6d) &&
                row.Local(buffer) && row.Op(0x80, 0x85) && row.Save(out int exists) &&
                row.Load(validity) && row.Load(index) && row.Number(4) && row.Op(0x22) && row.Op(0x20) &&
                row.Load(exists) && row.Op(0x09, 2)) return true;
        }
        return false;
    }

    private static bool StoresContentNames(BurikoProgram program, BurikoProgram.Instruction[] body,
        int work, int page, int slot, int names)
    {
        var roots = body.Select(item => item.Offset).ToHashSet();
        int record = -1;
        var code = program.Instructions;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].Opcode != 0x04 || !roots.Contains(code[i].Offset)) continue;
            var row = new BurikoProgram.Cursor(program, i);
            // Gallery records use a 44-byte header followed by 128 names of 32 bytes.
            const int RowWidth = 44 + 128 * 32;
            if (row.Local(out int destination) && row.Number(work) && row.Op(0x08, 2) &&
                row.Number(64) && row.Op(0x20) && row.Load(page) && row.Number(20) && row.Op(0x22) &&
                row.Number(RowWidth) && row.Op(0x22) && row.Op(0x20) && row.Load(slot) &&
                row.Number(RowWidth) && row.Op(0x22) && row.Op(0x20) && row.Op(0x09, 2))
                record = destination;
            if (record < 0) continue;
            row = new(program, i);
            if (ReadIndexedName(ref row, names, out _, out int resolved) && row.Load(record) &&
                row.Number(44) && row.Op(0x20) && row.Local(out _) && row.Op(0x08, 2) && row.Number(32) &&
                row.Op(0x22) && row.Op(0x20) && row.Number(0) && row.Op(0x20) && row.Load(resolved) && row.Op(0x6a))
                return true;
        }
        return false;
    }

    private static bool ReadIndexedName(ref BurikoProgram.Cursor row, int names, out int index, out int resolved)
    {
        index = resolved = 0;
        return row.Load(names) && row.Local(out index) && row.Op(0x08, 2) && row.Number(4) && row.Op(0x22) &&
            row.Op(0x20) && row.Op(0x08, 2) && row.Number(out int resolve) && resolve >= 0x100 &&
            row.Op(0x08, 2) && row.Op(0x16) && row.Save(out resolved);
    }

    private static bool HasLiterals(BurikoProgram program, IEnumerable<BurikoProgram.Instruction> code, params string[] literals)
    {
        var found = code.Where(item => item.Opcode == 0x05).Select(item => program.Literal(item.Operand, item.Next)).ToHashSet();
        return literals.All(found.Contains);
    }

    private static IEnumerable<Launch> ReadLaunches(AssetRecord script, BurikoProgram program, int workAddress,
        IReadOnlyDictionary<string, BurikoArchiveAliases.Alias> aliases)
    {
        var code = program.Instructions;
        var loads = new Dictionary<string, int>(Names);
        bool readsGalleryWork = false;
        for (int i = 0; i < code.Count; i++)
        {
            if (!program.IsStartupReachable(code[i].Offset)) continue;
            var cursor = new BurikoProgram.Cursor(program, i);
            if (cursor.Number(workAddress) && cursor.Op(0x08, 2)) readsGalleryWork = true;
            cursor = new(program, i);
            // The selected row's content-name storage starts at offset eight of each record.
            if (cursor.Pointer(out int archive) && cursor.Local(out _) && cursor.Op(0x08, 2) &&
                cursor.Number(8) && cursor.Op(0x20) && cursor.Op(0x90, 0x10) &&
                program.Literal(archive, cursor.Offset) is string name && aliases.ContainsKey(name))
                loads.TryAdd(name, cursor.Offset - 2);
        }
        if (!readsGalleryWork || loads.Count != 1) yield break;
        var imageLoad = loads.Single();
        for (int i = 0; i < code.Count; i++)
        {
            if (!program.IsStartupReachable(code[i].Offset)) continue;
            var cursor = new BurikoProgram.Cursor(program, i);
            if (!cursor.Local(out _) || !cursor.Op(0x08, 2) || !cursor.Number(0) || !cursor.Op(0x30) ||
                !cursor.Pointer(out int gallery) || !cursor.Pointer(out int replay) || !cursor.Op(0x40) ||
                !cursor.Jump(0x16, out int runner) || !RunsScene(program, runner) ||
                program.Literal(gallery, cursor.Offset) is not string galleryName ||
                program.Literal(replay, cursor.Offset) is not string replayName || Names.Equals(galleryName, replayName))
                continue;
            yield return new(galleryName, script.Id, cursor.Offset - 4, imageLoad.Value, aliases[imageLoad.Key]);
        }
    }

    private static bool RunsScene(BurikoProgram program, int entry)
    {
        var offsets = BurikoProgramDispatch.Function(program, entry).Select(item => item.Offset).ToHashSet();
        var code = program.Instructions;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].Opcode != 0x05 || !offsets.Contains(code[i].Offset)) continue;
            var cursor = new BurikoProgram.Cursor(program, i);
            if (cursor.Pointer(out int archive) && cursor.Pointer(out int runner) && cursor.Op(0x80, 0x40) &&
                cursor.Save(out int loaded) && cursor.Load(loaded) && cursor.Op(0x16) && cursor.Op(0x80, 0x41) &&
                Names.Equals(program.Literal(archive, cursor.Offset), "sysprg.arc") &&
                Names.Equals(program.Literal(runner, cursor.Offset), "scrdrv._bp")) return true;
        }
        return false;
    }

    private static IReadOnlyList<Row> ReadVerifiedRows(ProjectSession project, AssetRecord script, CancellationToken token)
    {
        if (script.Sha256.Length != 64) return [];
        try
        {
            ProjectOrganizer.CheckPath(project.Root, script.RawPath);
            using var input = File.OpenRead(script.RawPath);
            if (input.Length is < 32 or > 64L * 1024 * 1024) return [];
            byte[] bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            return Names.Equals(Convert.ToHexString(SHA256.HashData(bytes)), script.Sha256) ? ReadRows(bytes, token) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return [];
        }
    }

    private static IReadOnlyList<Row> ReadRows(byte[] bytes, CancellationToken token)
    {
        var (start, end, targets, exports) = BurikoScenario.ReadLayout(bytes, token);
        ReadOnlySpan<byte> code = bytes.AsSpan(start);
        var reachable = BurikoScenario.ReadReachable(code, end, targets, exports, token);
        var results = new List<Row>();
        var images = new List<Image>();
        int array = -1, validity = -1, check = -1;
        Span<int> words = stackalloc int[19];
        for (int at = 0; at < end;)
        {
            token.ThrowIfCancellationRequested();
            int opcode = BurikoScenario.Word(code, at);
            int next = at + BurikoScenario.Width(opcode);
            if (opcode != SourceMarker)
            {
                if (!LinearOpcode(code, at, end)) return [];
                at = next;
                continue;
            }

            int source = BurikoScenario.Word(code, at + 4);
            bool straight = reachable[at / 4] && !targets.Contains(at);
            int tail = next;
            while (tail < end && BurikoScenario.Word(code, tail) is not (SourceMarker or 0x1b))
            {
                if (!LinearOpcode(code, tail, end)) return [];
                straight &= reachable[tail / 4] && !targets.Contains(tail);
                tail += BurikoScenario.Width(BurikoScenario.Word(code, tail));
            }
            int count = (tail - next) / 4;
            int line = BurikoScenario.Word(code, at + 8);
            at = tail;
            if (!straight || count > words.Length || line < 1 ||
                BurikoScenario.Literal(code, source, end)?.EndsWith(".bss", StringComparison.OrdinalIgnoreCase) != true)
            {
                images.Clear();
                check = -1;
                continue;
            }
            for (int i = 0; i < count; i++) words[i] = BurikoScenario.Word(code, next + 4 * i);
            var command = words[..count];
            if (command is [2, var store, 0, var slot, 0, 4, 0x22, 0x20, 3, var image, 9, 2] &&
                (slot == 0 || check < 0 && store == array && slot == images.Count) &&
                slot is >= 0 and < MaxImagesPerRow && Local(store) && Name(code, image, end) is string imageName)
            {
                if (slot == 0) images.Clear();
                array = store;
                check = -1;
                images.Add(new(imageName, start + next + 32));
                continue;
            }
            if (command is [2, var inspected, 0, var amount, 2, var valid, CheckImages] && check < 0 &&
                images.Count > 0 && inspected == array && amount == images.Count && valid != array && Local(valid))
            {
                validity = valid;
                check = start + tail - 4;
                continue;
            }
            if (command is [2, var registeredValidity, 2, var registered, 0, var length, 0, 0, 3, var thumbnail,
                    2, var slotLocal, 8, 2, 2, var pageLocal, 8, 2, RegisteredRow] &&
                check >= 0 && registeredValidity == validity && registered == array && length == images.Count &&
                Local(slotLocal) && Local(pageLocal) && new[] { array, validity, slotLocal, pageLocal }.Distinct().Count() == 4 &&
                Name(code, thumbnail, end) is string thumbnailName)
                results.Add(new(images.ToArray(), thumbnailName, check, start + tail - 4));
            images.Clear();
            check = -1;
        }
        return results;
    }

    private static bool LinearOpcode(ReadOnlySpan<byte> code, int at, int end) => BurikoScenario.Word(code, at) switch
    {
        0 or 2 or 3 or 8 or 9 or 0x10 or 0x11 or 0x1e or 0x1f or 0x20 or 0x21 or 0x22 or RegisteredRow or CheckImages => true,
        1 => at + 8 < end && BurikoScenario.Word(code, at + 8) == 0x1e,
        0x1b => at + 4 == end,
        _ => false,
    };

    private static bool Local(int offset) => offset > 0 && (offset & 3) == 0;

    private static string? Name(ReadOnlySpan<byte> code, int offset, int end) =>
        (offset == end || offset > end && offset < code.Length && code[offset - 1] == 0) &&
        BurikoScenario.Literal(code, offset, end) is { Length: > 0 and <= 96 } value && !value.Any(char.IsControl) ? value : null;

    private static string Key(string name) => name.Replace('\\', '/');
}
