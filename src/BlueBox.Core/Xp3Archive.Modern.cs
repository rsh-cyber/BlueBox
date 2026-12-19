using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

public static partial class Xp3Archive
{
    private const uint HxIndexTag = 0x34767848;
    private const int MaxModernNameRecords = 200_000;
    private const int MaxModernProbeEntries = 8;
    private readonly record struct ModernIndexBlock(uint Tag, long Position, int Stored, int Expanded);

    private sealed record PayloadSample(byte[] Bytes, uint Adler32);

    // Candidates that agree on an entry's physical layout share its expanded ciphertext.
    private sealed class PayloadSamples(FileStream input, PayloadProbeBudget budget, CancellationToken token,
        long transformBudget = 8L * MaxDecodedBytes, bool reuseTrialBuffers = false)
    {
        private readonly record struct Key(Segment? Single, Segment[]? Multiple, long Plain, long Stored);
        private readonly Dictionary<Key, PayloadSample?> samples = [];
        private readonly Dictionary<int, byte[]>? trialBuffers = reuseTrialBuffers ? [] : null;
        private byte[]? trial;
        private long remainingTransforms = transformBudget;

        public bool TryRead(Entry entry, out PayloadSample? sample)
        {
            Key key = entry.Segments is [var segment]
                ? new(segment, null, entry.Plain, entry.Stored)
                : new(null, entry.Segments, entry.Plain, entry.Stored);
            if (samples.TryGetValue(key, out sample)) return true;
            if (!budget.TryReserve(entry)) return false;
            try
            {
                byte[] bytes = ReadSegments(input, entry, token);
                sample = new(bytes, Adler.Of(bytes));
            }
            catch (Exception error) when (IsFormatError(error)) { sample = null; }
            samples.Add(key, sample);
            return true;
        }

        public byte[]? CopyForTrial(PayloadSample sample)
        {
            if (sample.Bytes.Length > remainingTransforms) return null;
            remainingTransforms -= sample.Bytes.Length;
            int length = sample.Bytes.Length;
            if (trialBuffers != null)
            {
                if (!trialBuffers.TryGetValue(length, out var buffer))
                    trialBuffers.Add(length, buffer = GC.AllocateUninitializedArray<byte>(length));
                sample.Bytes.CopyTo(buffer, 0);
                return buffer;
            }
            if (trial?.Length != length) trial = GC.AllocateUninitializedArray<byte>(length);
            sample.Bytes.CopyTo(trial, 0);
            return trial;
        }
    }

    private static bool IsModernIndexTag(uint tag) =>
        tag is HxIndexTag or 0x3a6e6573 or 0x3a676263 or 0x3a736c64 or 0x3a7a7579;

    private static ModernIndexBlock ReadModernBlock(ReadOnlySpan<byte> payload, uint tag, long origin, long end)
    {
        bool hx = tag == HxIndexTag;
        Check(payload.Length >= (hx ? 14 : 16), "XP3 现代索引区块头截断");
        long start = Position(U64(payload, 0), origin, end);
        uint stored = U32(payload, hx ? 8 : 12);
        uint expanded = hx ? 0 : U32(payload, 8);
        Check(start - origin >= 19 && stored >= (hx ? 26 : 6) && stored <= MaxIndexBytes &&
            stored <= end - start && expanded <= MaxIndexBytes, "XP3 现代索引区块大小或边界异常");
        return new(tag, start, (int)stored, (int)expanded);
    }

    private static DirectoryData ResolveModernDirectory(FileStream input, string path, DirectoryData original,
        List<Entry> pending, uint tag, List<ModernIndexBlock> blocks, bool malformed, long indexBudget, Xp3CxCatalog.Snapshot? catalog,
        PayloadProbeBudget payloadBudget, CancellationToken token, EditionProbe? edition = null)
    {
        string family = tag switch
        {
            HxIndexTag => "Hxv4",
            0x3a6e6573 => "sen:",
            0x3a676263 => "cbg:",
            0x3a736c64 => "dls:",
            _ => "yuz:"
        };
        if (edition != null) edition.ModernFamily = family;
        // The directed trial uses only bounded auxiliary data and reads each stored block once.
        if (malformed) return RejectIndex("索引区块声明无效");
        if (blocks.Any(block => block.Tag != tag) || tag == HxIndexTag && blocks.Count != 1)
            return RejectIndex("索引区块类型冲突");
        if (blocks.Sum(block => (long)Math.Max(block.Stored, block.Expanded)) > indexBudget)
            return RejectIndex("名称索引超出剩余预算");
        var inputs = new byte[blocks.Count][];
        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            token.ThrowIfCancellationRequested();
            input.Position = block.Position;
            var bytes = inputs[i] = GC.AllocateUninitializedArray<byte>(block.Stored);
            for (int offset = 0; offset < bytes.Length; offset += 64 * 1024)
            {
                token.ThrowIfCancellationRequested();
                input.ReadExactly(bytes.AsSpan(offset, Math.Min(64 * 1024, bytes.Length - offset)));
            }
        }

        string root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string archiveName = original.VirtualMember ?? Path.GetFileName(path);
        original.Catalog = catalog ??= Xp3CxCatalog.Load(token);
        var cached = catalog.Prefer(root, tag);
        var candidates = catalog.Profiles.OfType<Xp3ModernProfile>().Where(profile => profile.MatchesIndexTag(tag))
            .OrderByDescending(profile => ReferenceEquals(profile, cached))
            .ThenByDescending(profile => profile.Parameters.IndexKeys?.ContainsKey(Path.GetFileName(archiveName)) == true);
        long indexTrialBudget = MaxIndexBytes * 8L;
        long trialCost = blocks.Sum(block => (long)Math.Max(block.Stored, block.Expanded));
        var samples = new PayloadSamples(input, payloadBudget, token);
        bool parsedIndex = false;
        foreach (var profile in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (trialCost > indexTrialBudget) break;
            indexTrialBudget -= trialCost;
            try
            {
                var candidate = new DirectoryData
                {
                    Origin = original.Origin, VirtualMember = original.VirtualMember, Rejected = original.Rejected,
                    NameMap = true, MappingFamily = family, Catalog = catalog, InlineYuzuNames = original.InlineYuzuNames
                };
                candidate.Details.AddRange(original.Details);
                foreach (var (key, value) in original.Maps) candidate.Maps.Add(key, value);
                List<Entry> remapped;
                if (tag == HxIndexTag)
                {
                    var members = Xp3HxIndex.Read(profile.Parameters, path, archiveName, inputs[0], (int)indexBudget, token);
                    remapped = BindHxNames(pending, members, candidate, token);
                }
                else
                {
                    var rows = new List<(uint Hash, string Name)>();
                    int remaining = (int)indexBudget;
                    for (int i = 0; i < blocks.Count; i++)
                    {
                        var names = Xp3Yuzu.ReadNames(profile.Parameters, inputs[i], blocks[i].Expanded, remaining, token,
                            out int expanded);
                        remaining -= expanded;
                        Check(names.Count <= MaxModernNameRecords - rows.Count, "XP3 名称表记录过多");
                        rows.AddRange(names);
                    }
                    remapped = BindYuzuNames(pending, rows, candidate, token);
                }

                if (profile.Parameters.ObfuscatedIndex)
                    ApplyObfuscatedSegments(remapped, token);
                FinishDirectory(input, path, candidate, remapped, token);
                if (edition != null && candidate.Rejected != 0) continue;
                parsedIndex = true;
                if (edition != null) edition.NamesParsed = true;
                var selection = VerifyModernPayloads(candidate.Entries, profile, samples, candidate.Rejected == 0,
                    token, out bool deferred);
                if (selection.Profile == null)
                {
                    if (selection.Samples > original.Selection.Samples) original.Selection = selection;
                    if (deferred && candidate.Entries.Count > original.DeferredDirectoryEntries)
                    {
                        original.DeferredDirectoryEntries = candidate.Entries.Count;
                        original.DeferredContentEntries = candidate.Entries.Count(entry => !IsBootstrap(entry.Name));
                    }
                    continue;
                }
                candidate.Selection = selection;
                catalog.Remember(root, tag, profile);
                return candidate;
            }
            catch (Exception error) when (IsFormatError(error)) { }
        }

        return RejectIndex(original.DeferredDirectoryEntries > 0 ? "名称索引通过结构校验，载荷超出抽验预算，提取时验真" :
            parsedIndex ? "名称索引可读，但独立条目校验不足" : "未找到通过结构校验的索引配置");

        DirectoryData RejectIndex(string reason)
        {
            original.IndexDiagnostic = $"{family} {reason}";
            // A visible bootstrap is not a fallback for a failed edition-wide name table.
            if (edition != null)
            {
                edition.IndexFailure = original.IndexDiagnostic;
                edition.DeferredByBudget = original.DeferredDirectoryEntries > 0 && original.Selection.Samples == 0;
                return original;
            }
            original.UnresolvedIndex = ProtectedTypes(pending);
            var visible = new List<Entry>();
            foreach (var entry in pending)
            {
                token.ThrowIfCancellationRequested();
                bool legacyMapped = original.Maps.GetValueOrDefault(entry.Name) is { } map && map.Hash == entry.Hash;
                if (!legacyMapped && (IsDigestName(entry.Name) || entry.Name == "$" ||
                    tag == HxIndexTag && entry.Protected && Path.GetExtension(entry.Name).Length == 0))
                {
                    if (entry.Protected)
                    {
                        original.UnresolvedIndexSample ??= [];
                        if (original.UnresolvedIndexSample.Count < PackageCoverage.NameSampleLimit)
                            original.UnresolvedIndexSample.Add(entry.Name);
                    }
                    if (original.DeferredDirectoryEntries == 0) original.Reject("名称索引尚未验真");
                    continue;
                }
                visible.Add(entry);
            }
            FinishDirectory(input, path, original, visible, token);
            return original;
        }
    }

    private static List<Entry> BindHxNames(List<Entry> pending, Dictionary<string, Xp3HxIndex.Member> members,
        DirectoryData directory, CancellationToken token)
    {
        var result = new List<Entry>(pending.Count);
        int matched = 0, unnamed = 0;
        foreach (var entry in pending)
        {
            token.ThrowIfCancellationRequested();
            if (!members.TryGetValue(entry.Name, out var member))
            {
                if (!entry.Protected || IsBootstrap(entry.Name) ||
                    directory.Maps.GetValueOrDefault(entry.Name) is { } map && map.Hash == entry.Hash) result.Add(entry);
                else directory.Reject("Hxv4 缺少条目编号对应的索引元数据");
                continue;
            }
            matched++;
            if (member.Name == null) unnamed++;
            result.Add(entry with
            {
                Name = member.Name?.Replace('\\', '/') ?? $"__xp3_hx__/{(uint)member.Id:X8}",
                StoredName = entry.Name, Mapped = member.Name != null, HxId = member.Id, HxKey = member.Key, ModernIndex = true
            });
        }
        Check(matched > 0, "Hxv4 索引没有对应的 XP3 条目");
        if (unnamed != 0) directory.IndexDiagnostic = $"Hxv4 有 {unnamed} 个名称缺少可核对的伴随名表，保留条目编号";
        return result;
    }

    private static List<Entry> BindYuzuNames(List<Entry> pending, List<(uint Hash, string Name)> rows,
        DirectoryData directory, CancellationToken token)
    {
        var encoded = pending.Where(entry => IsDigestName(entry.Name)).ToArray();
        var digests = new Dictionary<string, int>(rows.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            string digest = Convert.ToHexString(MD5.HashData(FileNameEncoding.GetBytes(rows[i].Name.ToLowerInvariant())));
            if (!digests.TryAdd(digest, i)) digests[digest] = -1;
        }

        // Exact names claim a row first. Salted names can use the complete ordinal
        // Adler sequence when it agrees with every available exact pair.
        bool ordered = rows.Count == encoded.Length;
        var matches = new int[encoded.Length];
        Array.Fill(matches, -1);
        var used = new bool[rows.Count];
        for (int i = 0; i < encoded.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = encoded[i];
            if (ordered && entry.Hash != rows[i].Hash) ordered = false;
            if (!digests.TryGetValue(entry.Name, out int row)) continue;
            Check(row >= 0 && !used[row] && rows[row].Hash == entry.Hash, "XP3 名称摘要记录冲突");
            matches[i] = row;
            used[row] = true;
            if (i != row) ordered = false;
        }

        if (ordered)
        {
            for (int i = 0; i < matches.Length; i++) matches[i] = i;
        }
        else
        {
            var unmatchedRows = new Dictionary<uint, int>();
            for (int i = 0; i < rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!used[i] && !unmatchedRows.TryAdd(rows[i].Hash, i)) unmatchedRows[rows[i].Hash] = -1;
            }
            var unmatchedEntries = new Dictionary<uint, int>();
            for (int i = 0; i < encoded.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (matches[i] < 0 && !unmatchedEntries.TryAdd(encoded[i].Hash, i)) unmatchedEntries[encoded[i].Hash] = -1;
            }
            foreach (var (hash, entry) in unmatchedEntries)
            {
                token.ThrowIfCancellationRequested();
                if (entry >= 0 && unmatchedRows.TryGetValue(hash, out int row)) matches[entry] = row;
            }
        }

        var result = new List<Entry>(pending.Count);
        int index = 0, mapped = 0;
        foreach (var entry in pending)
        {
            token.ThrowIfCancellationRequested();
            string? name = null;
            if (IsDigestName(entry.Name))
            {
                int row = matches[index++];
                if (row < 0)
                {
                    if (directory.Maps.GetValueOrDefault(entry.Name) is { } legacy && legacy.Hash == entry.Hash)
                    {
                        result.Add(entry);
                        continue;
                    }
                    directory.Reject("XP3 名称表缺少唯一的文件名对应记录");
                    continue;
                }
                name = rows[row].Name;
                mapped++;
            }
            else if (entry.Name == "$") name = "startup.tjs";
            result.Add(name == null ? entry : entry with
                { Name = name.Replace('\\', '/'), StoredName = entry.Name, Mapped = true, ModernIndex = true });
        }
        Check(mapped != 0, "XP3 名称表未对应任何编码文件名");
        return result;
    }

    private static void ApplyObfuscatedSegments(List<Entry> entries, CancellationToken token)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (!entry.ModernIndex || !entry.Protected || entry.Segments is not [var first, ..] ||
                entry.Segments.Length == 1 && entry.Plain == first.Plain && entry.Stored == first.Stored) continue;
            entries[i] = entry with { Plain = first.Plain, Stored = first.Stored, Segments = [first] };
        }
    }

    private static ProfileSelection VerifyModernPayloads(List<Entry> entries, Xp3ModernProfile profile,
        PayloadSamples samples, bool completeIndex, CancellationToken token, out bool deferred)
    {
        var ordered = entries.Where(entry => entry.ModernIndex && entry.Protected && entry.Hash != 0 &&
                entry.Plain > 0 && PayloadProbeBudget.Cost(entry) <= MaxDecodedBytes)
            .OrderBy(entry => PayloadProbeBudget.Cost(entry) > MaxProbePayloadBytes)
            .ThenByDescending(IsStructuralSample)
            .ThenBy(entry => Math.Max(entry.Plain, entry.Stored));
        var proofs = new List<Entry>(2);
        var hashes = new HashSet<uint>();
        bool structuralProof = false;
        bool overBudget = false, reachedLimit = false;
        int sampled = 0;
        deferred = false;
        foreach (var entry in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (hashes.Contains(entry.Hash)) continue;
            if (sampled >= MaxModernProbeEntries)
            {
                reachedLimit = true;
                break;
            }
            if (!samples.TryRead(entry, out var sample))
            {
                overBudget |= IsStructuralSample(entry) && !IsBootstrap(entry.Name);
                continue;
            }
            sampled++;
            if (sample == null) return new(null, sampled, proofs.Count, 0);
            if (sample.Adler32 == entry.Hash) continue;
            byte[]? data = samples.CopyForTrial(sample);
            if (data == null) return new(null, sampled, proofs.Count, 0);
            try
            {
                profile.Decrypt(data, entry.Context, token);
                if (Adler.Of(data) != entry.Hash || !ProfileMediaValid(profile, entry, data, token))
                    return new(null, sampled, proofs.Count, 0);
                hashes.Add(entry.Hash);
                proofs.Add(entry);
                structuralProof |= HasVerifiedStructure(entry, data, token);
                if (proofs.Count >= 2 && structuralProof)
                    return new(profile, sampled, proofs.Count, 0, proofs);
            }
            catch (Exception error) when (IsFormatError(error)) { return new(null, sampled, proofs.Count, 0); }
        }
        // A validated auxiliary index and a complete, structurally valid Adler sample
        // corroborate each other when a second payload cannot fit in the probe budget.
        if (proofs.Count == 1 && structuralProof && completeIndex && !reachedLimit)
            return new(profile, sampled, 1, 0, proofs);
        deferred = completeIndex && overBudget && !reachedLimit;
        return new(null, sampled, proofs.Count, 0);
    }

    private static bool IsStructuralSample(Entry entry) => entry.HxId.HasValue ||
        Path.GetExtension(entry.Name).ToLowerInvariant() is ".tlg" or ".png" or ".ogg" or ".opus" or
            ".scn" or ".psb" or ".tjs" or ".ks" or ".pimg" or ".pbd" or ".jpg" or ".jpeg" or ".wav" or
            ".wmv" or ".asf" or ".wma" or ".mpg" or ".mpeg" or ".amv" or ".sli" or
            ".asd" or ".txt" or ".ini" or ".func" or ".csv" or ".otf" or ".ttf";
}
