using System.Text;

namespace BlueBox.Core;

internal static class BurikoArchiveAliases
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal sealed record Alias(string Name, string ScriptId, int ByteOffset, string Pattern, int DigitOffset, char Digit)
    {
        internal bool Matches(string package)
        {
            if (package.Length != Pattern.Length || package[DigitOffset] != Digit ||
                package.IndexOfAny(['/', '\\', ':']) >= 0) return false;
            for (int i = 0; i < Pattern.Length; i++)
            {
                char expected = Pattern[i];
                if (expected != '?' && char.ToUpperInvariant(expected) != char.ToUpperInvariant(package[i])) return false;
            }
            try { return DataJson.Japanese.GetByteCount(package) == Pattern.Length; }
            catch (EncoderFallbackException) { return false; }
        }

        internal bool HasCompleteDirectory(ProjectSession project) => DirectoryIsComplete(project, Matches, checkSiblingArchives: true);
    }

    internal static bool HasCompleteDirectory(ProjectSession project, string package) =>
        DirectoryIsComplete(project, candidate => Names.Equals(Normalize(candidate), Normalize(package)));

    internal static bool DirectoryIsComplete(ProjectSession project, Func<string, bool> matches, bool checkSiblingArchives = false)
    {
        var covered = new HashSet<string>(Names);
        foreach (var row in project.Document.PackageCoverage.Where(row => !row.Temporary && matches(row.Source)))
            if (row.Incomplete || row.DirectoryEntries < 1 ||
                row.Format is not (BurikoArchive.Format or BurikoArchive.LegacyFormat) || !covered.Add(Normalize(row.Source)))
                return false;
        return covered.Count != 0 && (!checkSiblingArchives || CoversSiblingArchives(project.Document.SourceRoot, matches, covered));
    }

    private static string Normalize(string package) => package.Replace('\\', '/');

    private static bool CoversSiblingArchives(string root, Func<string, bool> matches, HashSet<string> covered)
    {
        // Older BGI projects may have omitted a sibling ARC whose format was unreadable.
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) return true;
        try
        {
            const int maxArchives = 4096;
            int inspected = 0;
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive };
            foreach (string file in Directory.EnumerateFiles(root, "*.arc", options))
            {
                string name = Path.GetFileName(file);
                if (++inspected > maxArchives || matches(name) && !covered.Contains(name)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static IReadOnlyDictionary<string, Alias> Read(ProjectSession project, CancellationToken token)
    {
        var aliases = new Dictionary<string, Alias>(Names);
        var boot = project.Assets.Where(asset => BurikoProgramImages.IsProgramAsset(asset) &&
            Names.Equals(asset.Package, "system.arc") && Names.Equals(asset.OriginalName, "ipl._bp")).Take(2).ToArray();
        if (boot.Length != 1 || !HasCompleteDirectory(project, boot[0].Package) ||
            BurikoProgram.ReadVerified(project, boot[0], token) is not { } program ||
            program.Instructions.Count(instruction => instruction is { Opcode: 0x80, Operand: 0x38 }) != 1) return aliases;

        for (int i = 0; i < program.Instructions.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!program.Instructions[i].IsInteger || !program.IsStartupReachable(program.Instructions[i].Offset) ||
                !ReadRegistration(program, i, boot[0].Id, out var registered)) continue;
            if (aliases.Count != 0) return new Dictionary<string, Alias>(Names);
            foreach (var alias in registered) aliases.Add(alias.Name, alias);
        }
        return aliases;
    }

    private static bool ReadRegistration(BurikoProgram program, int first, string script, out List<Alias> result)
    {
        result = [];
        var code = new BurikoProgram.Cursor(program, first);
        // The startup loop obtains one bounded buffer of NUL-terminated names via 80:25.
        if (!code.Number(out int groups) || groups is < 1 or > 32 ||
            !code.Number(out int capacity) || capacity is < 1 or > 32767 || !code.Op(0x22) ||
            !code.Number(out int slotWidth) || slotWidth is < 16 or > 128 || !code.Op(0x22) || !code.Op(0x80, 0x20) ||
            !code.Save(out int names) || !code.Load(names) || !BufferSize(ref code, slotWidth) ||
            !code.Pointer(out int patternAddress) || !code.Number(0) || !Elements(ref code) || !code.Op(0x80, 0x25) ||
            !code.Save(out int count) || !BufferSize(ref code, 4) || !code.Op(0x80, 0x20) || !code.Save(out int lists) ||
            !code.Load(lists) || !BufferSize(ref code, 4) || !code.Op(0x61) ||
            !code.Load(count) || !code.Number(0) || !code.Op(0x35) || !code.Jump(0x15, out int cleanup, 1))
            return false;

        // Group the returned names by one ASCII digit and place only those pointers in each list.
        if (!code.Local(out int lengths)) return false;
        for (int i = 0; i < groups; i++)
            if (!code.Number(0)) return false;
        if (!code.StoreMany(out int initialized) || initialized != groups ||
            !code.Local(out int nameCursor) || !code.Load(names) || !code.Op(0x09, 2) ||
            !code.Local(out int counter) || !code.Number(0) || !code.Op(0x09, 2)) return false;

        int nextFile = code.Offset;
        if (!code.Enter(nextFile) || !code.Local(out int bucket) || !code.Load(nameCursor) ||
            !code.Number(out int digitOffset) || !code.Op(0x20) || !code.Op(0x08, 0) ||
            !code.Number(out int firstDigit) || firstDigit is < '0' or > '9' ||
            !code.Op(0x21) || !code.Op(0x09, 2) ||
            !code.Load(bucket) || !code.Number(0) || !code.Op(0x33) ||
            !code.Load(bucket) || !code.Number(out int usedGroups) || usedGroups is < 1 || usedGroups > groups ||
            !code.Op(0x34) || !code.Op(0x38) || !code.Jump(0x15, out int skipFile, 1) ||
            !code.Load(nameCursor) || !code.Op(0x68) || !code.Save(out int length) ||
            !code.Load(length) || !code.Number(out int fileLength) || !code.Op(0x30) ||
            !code.Jump(0x15, out int badLength, 1) || badLength != skipFile)
            return false;

        if (!GroupList(ref code) || !BucketLength(ref code, load: true) ||
            !code.Number(2) || !code.Op(0x29) || !code.Op(0x20) || !code.Load(nameCursor) || !code.Op(0x09, 2) ||
            !BucketLength(ref code, load: false) || !BucketLength(ref code, load: true) ||
            !code.Number(1) || !code.Op(0x20) || !code.Op(0x09, 2) ||
            !code.Local(nameCursor) || !code.Load(nameCursor) || !code.Load(length) ||
            !code.Op(0x20) || !code.Number(1) || !code.Op(0x20) || !code.Op(0x09, 2) ||
            !code.Enter(skipFile) || !Increment(ref code, counter) || !code.Load(counter) || !code.Load(count) ||
            !code.Op(0x34) || !code.Jump(0x15, out int repeatFile, 0) || repeatFile != nextFile)
            return false;

        // Register the physical lists with their literal virtual names through 80:38.
        if (!code.Local(out int aliasTable)) return false;
        var literalOffsets = new List<int>();
        while (literalOffsets.Count < usedGroups && code.Pointer(out int literal))
            literalOffsets.Add(literal);
        if (literalOffsets.Count == 0 || !code.StoreMany(out int stores) || stores != literalOffsets.Count ||
            !code.Local(counter) || !code.Number(0) || !code.Op(0x09, 2)) return false;
        int nextAlias = code.Offset;
        if (!code.Enter(nextAlias) || !code.Local(lengths) || !code.Load(counter) || !code.Number(4) ||
            !code.Op(0x22) || !code.Op(0x20) || !code.Op(0x08, 2) || !code.Number(0) ||
            !code.Op(0x35) || !code.Jump(0x15, out int skipAlias, 1) ||
            !code.Local(aliasTable) || !code.Load(counter) || !code.Number(2) ||
            !code.Op(0x29) || !code.Op(0x20) || !code.Op(0x08, 2) ||
            !code.Load(lists) || !code.Load(counter) || !code.Number(capacity) ||
            !code.Op(0x22) || !code.Number(2) || !code.Op(0x29) || !code.Op(0x20))
            return false;

        int register = code.Offset;
        if (!code.Op(0x80, 0x38) || !code.Enter(skipAlias) || !Increment(ref code, counter) ||
            !code.Load(counter) || !code.Number(stores) || !code.Op(0x34) ||
            !code.Jump(0x15, out int repeatAlias, 0) || repeatAlias != nextAlias ||
            !code.Enter(cleanup) || !code.Load(names) || !code.Op(0x80, 0x21) ||
            !code.Load(lists) || !code.Op(0x80, 0x21)) return false;

        // The arrays and scalar locals may not overlap in the frame.
        if (!SeparateLocals((names, 1), (count, 1), (lists, 1), (lengths, groups), (nameCursor, 1),
                (counter, 1), (bucket, 1), (length, 1), (aliasTable, stores)) ||
            program.Literal(patternAddress, code.Offset) is not string pattern || pattern.Length != fileLength ||
            !ArchiveName(pattern, allowQuestion: true) || digitOffset < 0 || digitOffset >= pattern.Length ||
            pattern[digitOffset] != '?' || firstDigit + stores - 1 > '9') return false;

        var knownNames = new HashSet<string>(Names);
        for (int i = 0; i < stores; i++)
        {
            if (program.Literal(literalOffsets[i], code.Offset) is not string alias ||
                !ArchiveName(alias, allowQuestion: false) || !knownNames.Add(alias)) return false;
            result.Add(new(alias, script, register, pattern, digitOffset, (char)(firstDigit + i)));
        }
        return true;

        bool Elements(ref BurikoProgram.Cursor current) =>
            current.Number(groups) && current.Number(capacity) && current.Op(0x22);

        bool BufferSize(ref BurikoProgram.Cursor current, int width) =>
            Elements(ref current) && current.Number(width) && current.Op(0x22);

        bool GroupList(ref BurikoProgram.Cursor current) => current.Load(lists) && current.Load(bucket) &&
            current.Number(capacity) && current.Op(0x22) && current.Number(2) && current.Op(0x29) && current.Op(0x20);

        bool BucketLength(ref BurikoProgram.Cursor current, bool load) =>
            current.Local(lengths) && current.Load(bucket) && current.Number(4) && current.Op(0x22) && current.Op(0x20) &&
            (!load || current.Op(0x08, 2));
    }

    private static bool Increment(ref BurikoProgram.Cursor code, int local) =>
        code.Local(local) && code.Load(local) && code.Number(1) && code.Op(0x20) && code.Op(0x09, 2);

    private static bool SeparateLocals(params (int Offset, int Count)[] locals)
    {
        var slots = new HashSet<int>();
        foreach (var (offset, count) in locals)
            for (int i = 0; i < count; i++)
                if (offset - 4 * i <= 0 || !slots.Add(offset - 4 * i)) return false;
        return true;
    }

    internal static bool ArchiveName(string name, bool allowQuestion = false) =>
        name.Length > 4 && name.EndsWith(".arc", StringComparison.OrdinalIgnoreCase) &&
        name[..^4].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' || allowQuestion && c == '?');
}
