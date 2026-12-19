namespace BlueBox.Core;

public static partial class Xp3Archive
{
    private const int MaxProfileSampleBytes = 4 * 1024 * 1024;
    private sealed record ProfileSample(Entry Entry, PayloadSample Payload, bool RawStructure)
    {
        public bool RawMatches => Entry.Hash == Payload.Adler32;
    }
    private sealed record ProfileCandidate(IXp3PayloadProfile Source, IXp3PayloadProfile Decoder, int Priority);
    private sealed record ProfileVote(ProfileCandidate Candidate, List<Entry> Proofs, int Structured);

    private static Xp3CxCatalog.Snapshot? OrdinaryCatalog(DirectoryData directory, string path,
        Xp3CxCatalog.Snapshot? catalog, CancellationToken token) =>
        directory.Entries.Any(entry => entry.Protected) ? catalog ?? Xp3CxCatalog.Load(token)
            : ClassicNameCatalog(directory, path, catalog, token);

    private static Xp3CxCatalog.Snapshot? ClassicNameCatalog(DirectoryData directory, string path,
        Xp3CxCatalog.Snapshot? catalog, CancellationToken token)
    {
        if (directory.Entries.Any(entry => entry.RhapsodyNameField != null)) return catalog ?? Xp3CxCatalog.Load(token);
        if (!directory.Entries.Any(entry => entry.Name.Length == 36 &&
            entry.Name.EndsWith(".tlg", StringComparison.OrdinalIgnoreCase))) return null;
        catalog ??= Xp3CxCatalog.Load(token);
        string root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        foreach (var classic in catalog.Profiles.OfType<Xp3ClassicProfile>().Where(profile => profile.NamesOnly))
        {
            foreach (string name in Xp3ClassicCompanions.CompanionNames(classic.Parameters))
                if (File.Exists(Path.Combine(root, Path.GetFileName(name)))) return catalog;
            if (directory.Entries.Any(entry => Xp3ClassicCompanions.IsCompanion(classic.Parameters, entry.Name))) return catalog;
        }
        return null;
    }

    private static ProfileSelection SelectProfile(FileStream input, DirectoryData directory, Xp3CxCatalog.Snapshot catalog,
        string path, CancellationToken token, PayloadProbeBudget? budget = null)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var preferred = catalog.Prefer(root, 0);
        var payloads = new PayloadSamples(input, budget ?? new(), token, transformBudget: 16L * MaxDecodedBytes,
            reuseTrialBuffers: true);
        var candidates = OrdinaryCandidates(directory.Entries, catalog, root, payloads, token);
        bool hasClassic = candidates.Any(item => item.Decoder is Xp3ClassicProfile);
        bool hasPlainNameCandidate = candidates.Any(item => item.Decoder is Xp3ClassicProfile { NamesOnly: true });
        bool singleHash = directory.Entries.Where(entry => entry.Protected).Select(entry => entry.Hash).Distinct().Take(2).Count() == 1;
        var samples = new List<ProfileSample>(8);
        var priority = directory.Entries.Where(entry => entry.Hash != 0 &&
                (entry.Protected || hasPlainNameCandidate) && entry.Plain >= (hasClassic ? 1 : 64) &&
                entry.Plain <= MaxProfileSampleBytes &&
                entry.Stored <= MaxProfileSampleBytes)
            .OrderByDescending(entry => entry.RhapsodyNameField != null)
            .ThenBy(entry => entry.Plain < 64)
            .ThenByDescending(IsStructuralSample)
            .ThenBy(entry => entry.Plain);
        // A long run of aliases must not consume the slots for independent checksums.
        var byChecksum = priority.GroupBy(entry => entry.Hash).ToArray();
        var pool = byChecksum.Select(group => group.First()).Concat(byChecksum.SelectMany(group => group.Skip(1)));
        int reads = 0;
        var cipherHashes = new HashSet<uint>();
        var plainHashes = new HashSet<uint>();
        foreach (var entry in pool)
        {
            token.ThrowIfCancellationRequested();
            if (reads == 16 || cipherHashes.Count == 8) break;
            if (cipherHashes.Contains(entry.Hash)) continue;
            if (!payloads.TryRead(entry, out var sample)) continue;
            reads++;
            if (sample == null) continue;
            bool rawMatches = sample.Adler32 == entry.Hash;
            bool rawStructure = rawMatches && IsStructuralSample(entry) && HasVerifiedStructure(entry, sample.Bytes, token);
            if (rawMatches && !hasPlainNameCandidate &&
                (rawStructure || !IsStructuralSample(entry) && !IsCzPayload(sample.Bytes))) continue;
            if (rawMatches && plainHashes.Count == 8) continue;
            if (!(rawMatches ? plainHashes : cipherHashes).Add(entry.Hash)) continue;
            samples.Add(new(entry, sample, rawStructure));
        }

        ProfileVote? strongest = null;
        int runnerUp = 0;
        foreach (var tier in candidates.GroupBy(candidate => candidate.Priority).OrderBy(group => group.Key))
        {
            var votes = new List<ProfileVote>();
            foreach (var candidate in tier.OrderByDescending(candidate => ReferenceEquals(preferred, candidate.Source)))
            {
                token.ThrowIfCancellationRequested();
                var vote = ScoreProfile(candidate, samples, payloads, root, token);
                if (vote.Proofs.Count == 0) continue;
                votes.Add(vote);
            }
            var leaders = votes.Where(vote => (vote.Candidate.Decoder is not (Xp3ClassicProfile or Xp3ModernProfile) ||
                    vote.Structured > 0) && DistinctiveProfileProof(vote))
                .OrderByDescending(vote => vote.Proofs.Count).Take(2).ToArray();
            if (leaders.Length == 0) continue;
            int second = leaders.Length == 2 ? leaders[1].Proofs.Count : 0;
            var first = leaders[0];
            if (strongest == null || first.Proofs.Count > strongest.Proofs.Count)
            {
                strongest = first;
                runnerUp = second;
            }
            bool eligible = EligibleProfileVote(first, singleHash);
            if (eligible && first.Proofs.Count - second >= (first.Proofs.Count == 1 ? 1 : 2))
                return Select(first, second);
            if (eligible) break;
        }

        RejectUnboundNames(directory);
        return new(null, samples.Count, strongest?.Proofs.Count ?? 0, runnerUp);

        ProfileSelection Select(ProfileVote vote, int second)
        {
            var profile = vote.Candidate.Decoder;
            var proofs = vote.Proofs;
            if (profile is Xp3ClassicProfile { HasNameTable: true } classic)
                proofs = ApplyClassicNames(input, path, directory, classic, proofs, root, token);
            else RejectUnboundNames(directory);
            catalog.Remember(root, 0, vote.Candidate.Source);
            return new(profile, samples.Count, vote.Proofs.Count, second, proofs);
        }
    }

    private static void RejectUnboundNames(DirectoryData directory)
    {
        int count = directory.Entries.RemoveAll(entry => entry.RhapsodyNameField != null);
        if (count == 0) return;
        directory.Rejected += count;
        directory.IndexDiagnostic = "Rhapsody 二进制文件名未通过独立载荷校验。";
    }

    private static bool EligibleProfileVote(ProfileVote vote, bool singleHash)
    {
        if (vote.Candidate.Decoder is Xp3ClassicProfile { IsBroad: true } or Xp3ClassicProfile { HashAfterCrypt: true })
            return vote.Structured >= 2;
        if (vote.Candidate.Decoder is Xp3ClassicProfile or Xp3ModernProfile && vote.Structured == 0)
            return false;
        return vote.Proofs.Count >= 2 || singleHash && vote.Structured == 1 &&
            vote.Candidate.Decoder is not Xp3ClassicProfile { HasNameTable: true };
    }

    private static bool DistinctiveProfileProof(ProfileVote vote)
    {
        // Hibiki's first 101 bytes are identical to HybridCrypt. The second mask first affects byte 104.
        if (vote.Candidate.Decoder is Xp3ClassicProfile { Kind: Xp3ClassicKind.HibikiCrypt })
            return vote.Proofs.Any(entry => entry.Plain > 104 && (byte)(entry.Hash >> 5) != (byte)(entry.Hash >> 8));
        // These schemes use a single mask before offset 101. Verify at least one entry past that prefix.
        if (vote.Candidate.Decoder is Xp3ClassicProfile { Kind: Xp3ClassicKind.SmxCrypt or Xp3ClassicKind.OkibaCrypt or Xp3ClassicKind.SyangrilaSmartCrypt })
            return vote.Proofs.Any(entry => entry.Plain > 101);
        return true;
    }

    private static ProfileVote ScoreProfile(ProfileCandidate candidate, List<ProfileSample> samples,
        PayloadSamples payloads, string root, CancellationToken token)
    {
        var profile = candidate.Decoder;
        var classic = profile as Xp3ClassicProfile;
        int structured = 0;
        var matched = new List<Entry>();
        foreach (var sample in samples)
        {
            var entry = sample.Entry;
            if (classic == null && entry.Plain < 64) continue;
            if (!entry.Protected && classic?.NamesOnly != true) continue;
            if ((classic?.Kind == Xp3ClassicKind.RhapsodyCrypt) != (entry.RhapsodyNameField != null)) continue;
            string? effectiveName = classic?.HasNameTable == true ? ClassicName(classic, entry, root) : entry.Name;
            if (effectiveName == null) continue;
            if (!string.Equals(effectiveName, entry.Name, StringComparison.Ordinal))
                entry = entry with { Name = effectiveName, StoredName = entry.StoredName ?? entry.Name };
            if (classic?.NamesOnly == true && (!sample.RawMatches || effectiveName == sample.Entry.Name)) continue;
            if (classic?.Kind == Xp3ClassicKind.CzCrypt && (!sample.RawMatches || !IsCzPayload(sample.Payload.Bytes))) continue;
            if (classic?.HashAfterCrypt == true && (!sample.RawMatches || sample.RawStructure || !IsStructuralSample(entry))) continue;
            if (sample.RawMatches && classic is not ({ NamesOnly: true } or { HashAfterCrypt: true } or { Kind: Xp3ClassicKind.CzCrypt }))
                continue;
            try
            {
                if (!CouldRestoreMediaPrefix(profile, entry, sample.Payload.Bytes, token)) continue;
                if (payloads.CopyForTrial(sample.Payload) is not { } decoded) break;
                profile.Decrypt(decoded, entry.Context, token);
                if (!TryFinishProfilePayload(profile, entry, sample.RawMatches, ref decoded, token)) continue;
                bool structure = HasVerifiedStructure(entry, decoded, token);
                if (classic?.HashAfterCrypt == true && !structure) continue;
                if (structure) structured++;
                matched.Add(sample.Entry);
            }
            catch (Exception error) when (IsFormatError(error)) { }
        }
        return new(candidate, matched, structured);
    }

    private static bool IsCzPayload(ReadOnlySpan<byte> bytes) => bytes.StartsWith<byte>([0xfd, 0xd7, 0x90, 0xa5]);

    private static bool CouldRestoreMediaPrefix(IXp3PayloadProfile profile, Entry entry, byte[] bytes, CancellationToken token)
    {
        if (bytes.Length < 256 * 1024 || profile is not (Xp3ClassicProfile or Xp3ModernProfile or Xp3CxProfile or Xp3NekoProfile))
            return true;
        string extension = Path.GetExtension(entry.Name).ToLowerInvariant();
        if (!HasMediaPrefixCheck(extension)) return true;
        if (profile is Xp3CxProfile or Xp3NekoProfile && (!entry.Mapped || extension is not (".png" or ".ogg")))
            return true;
        // These filters decode from the logical start and do not use the trailing bytes to decode the header.
        byte[] prefix = bytes.AsSpan(0, 64).ToArray();
        profile.Decrypt(prefix, entry.Context, token);
        return profile is Xp3ClassicProfile { HasEntryFilter: true } && IsCzPayload(prefix) ||
            MatchesDeclaredMediaPrefix(extension, prefix);
    }

    private static bool HasMediaPrefixCheck(string extension) => extension is
        ".png" or ".ogg" or ".opus" or ".tlg" or ".wmv" or ".asf" or ".wma" or ".wav" or ".jpg" or ".jpeg";

    private static bool MatchesDeclaredMediaPrefix(string extension, ReadOnlySpan<byte> prefix) => extension switch
    {
        ".png" => prefix.StartsWith<byte>([137, 80, 78, 71, 13, 10, 26, 10]),
        ".ogg" or ".opus" => prefix.StartsWith("OggS"u8),
        ".tlg" => TlgImage.HasSignature(prefix),
        ".wmv" or ".asf" or ".wma" => prefix.StartsWith<byte>([0x30, 0x26, 0xb2, 0x75, 0x8e, 0x66, 0xcf, 0x11,
            0xa6, 0xd9, 0x00, 0xaa, 0x00, 0x62, 0xce, 0x6c]),
        ".wav" => prefix.Length >= 12 && (prefix.StartsWith("RIFF"u8) || prefix.StartsWith("RF64"u8) ||
            prefix.StartsWith("RIFX"u8)) && prefix[8..].StartsWith("WAVE"u8),
        ".jpg" or ".jpeg" => prefix.StartsWith<byte>([255, 216, 255]),
        _ => true
    };

    private static bool TryFinishProfilePayload(IXp3PayloadProfile profile, Entry entry, bool rawMatches,
        ref byte[] decoded, CancellationToken token)
    {
        var classic = profile as Xp3ClassicProfile;
        if (classic?.HashAfterCrypt == true ? !rawMatches : Adler.Of(decoded) != entry.Hash) return false;
        if (classic?.HasEntryFilter == true && IsCzPayload(decoded))
        {
            var filtered = Xp3ClassicEntryFilters.TryDecodeCz(decoded, entry.Name, MaxDecodedBytes, token);
            if (filtered == null) return false;
            decoded = filtered;
        }
        else if (classic?.Kind == Xp3ClassicKind.CzCrypt) return false;
        return ProfileMediaValid(profile, entry, decoded, token);
    }

    private static List<ProfileCandidate> OrdinaryCandidates(List<Entry> entries, Xp3CxCatalog.Snapshot catalog,
        string root, PayloadSamples payloads, CancellationToken token)
    {
        var candidates = new List<ProfileCandidate>(catalog.Profiles.Length);
        var byName = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var loose = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        int remainingLooseBytes = 4 * Xp3ClassicCompanions.MaxBytes;
        int remainingRecords = Xp3ClassicCompanions.MaxRecords;
        if (catalog.Profiles.Any(profile => profile is Xp3ClassicProfile { HasCompanionParameters: true }))
            foreach (var entry in entries) byName.TryAdd(entry.Name, entry);
        bool hasBinaryNames = entries.Any(entry => entry.RhapsodyNameField != null);
        foreach (var profile in catalog.Profiles)
        {
            token.ThrowIfCancellationRequested();
            if (profile is Xp3ModernProfile { Kind: Xp3ModernKind.HxCrypt } || profile is Xp3ClassicProfile { IsPlain: true })
                continue;
            if (profile is not Xp3ClassicProfile classic)
            {
                candidates.Add(new(profile, profile, 1));
                continue;
            }
            if (classic.Kind == Xp3ClassicKind.RhapsodyCrypt && !hasBinaryNames) continue;
            var bound = classic;
            if (classic.HasCompanionParameters && remainingRecords > 0)
            {
                var parameters = Xp3ClassicCompanions.Bind(classic.Parameters, ReadLoose,
                    (name, limit) => ReadEmbedded(classic, name, limit), token);
                int records = parameters.CompanionMap?.Count ?? parameters.Thresholds?.Count ?? 0;
                if (records > 0 && records <= remainingRecords)
                {
                    remainingRecords -= records;
                    bound = classic.WithCompanion(parameters);
                }
            }
            if (!bound.NamesOnly || bound.HasCompanion) candidates.Add(new(classic, bound, bound.Priority));
        }
        return MergeSharedDefaults(candidates);

        byte[]? ReadLoose(string leaf, int limit)
        {
            if (!loose.TryGetValue(leaf, out var found))
            {
                loose[leaf] = found = ReadClassicSidecar(root, leaf, Math.Min(limit, remainingLooseBytes), token);
                remainingLooseBytes -= found?.Length ?? 0;
            }
            return found is { } bytes && bytes.Length <= limit ? bytes : null;
        }

        byte[]? ReadEmbedded(Xp3ClassicProfile profile, string name, int limit)
        {
            if (!byName.TryGetValue(name.Replace('\\', '/'), out var entry) || entry.Plain <= 0 ||
                PayloadProbeBudget.Cost(entry) > limit || !payloads.TryRead(entry, out var sample) || sample == null)
                return null;
            if (sample.Adler32 == entry.Hash) return sample.Bytes;
            if (!entry.Protected || payloads.CopyForTrial(sample) is not { } bytes) return null;
            try
            {
                profile.Decrypt(bytes, entry.Context, token);
                return Adler.Of(bytes) == entry.Hash ? bytes : null;
            }
            catch (Exception error) when (IsFormatError(error)) { return null; }
        }
    }

    private static List<ProfileCandidate> MergeSharedDefaults(List<ProfileCandidate> candidates)
    {
        var result = new List<ProfileCandidate>(candidates.Count);
        var shared = new Dictionary<(bool StartupClear, bool Obfuscated), int>();
        foreach (var candidate in candidates)
        {
            if (candidate.Decoder is not Xp3ClassicProfile { SharesDefaultThreshold: true } classic)
            {
                result.Add(candidate);
                continue;
            }
            var key = (classic.Parameters.StartupTjsNotEncrypted, classic.Parameters.ObfuscatedIndex);
            if (shared.TryAdd(key, result.Count))
            {
                result.Add(candidate);
                continue;
            }
            int first = shared[key];
            var previous = (Xp3ClassicProfile)result[first].Decoder;
            if (previous.Kind != classic.Kind)
                result[first] = result[first] with { Decoder = previous.WithSharedThresholdLabel() };
        }
        return result;
    }

    private static byte[]? ReadClassicSidecar(string root, string leaf, int limit, CancellationToken token)
    {
        if (limit <= 0 || leaf.Length is < 1 or > 255 || leaf.Contains('/') || leaf.Contains('\\')) return null;
        try
        {
            string path = SafeFiles.Child(root, leaf);
            if (!File.Exists(path)) return null;
            string drive = Path.GetPathRoot(root)!;
            SafeFiles.CheckProjectPath(drive, path);
            using var input = File.OpenRead(path);
            SafeFiles.CheckProjectPath(drive, path);
            if (input.Length <= 0 || input.Length > limit) return null;
            var bytes = new byte[(int)input.Length];
            for (int offset = 0; offset < bytes.Length; offset += 64 * 1024)
            {
                token.ThrowIfCancellationRequested();
                input.ReadExactly(bytes.AsSpan(offset, Math.Min(bytes.Length - offset, 64 * 1024)));
            }
            return input.ReadByte() == -1 ? bytes : null;
        }
        catch (Exception error) when (IsFormatError(error)) { return null; }
    }

    private static string? ClassicName(Xp3ClassicProfile profile, Entry entry, string root)
    {
        string? fallback = entry.RhapsodyNameField is { } raw ? Xp3ClassicCompanions.RhapsodyName(raw) : entry.Name;
        string? name = entry.RhapsodyNameField is { } binary
            ? Xp3ClassicCompanions.RhapsodyName(binary, profile.Parameters)
            : Xp3ClassicCompanions.MapName(profile.Parameters, entry.Name);
        if (name == null || name == fallback) return fallback;
        try
        {
            SafeFiles.Child(root, name);
            return name.Split('/').All(part => part.Length <= 255) ? name : fallback;
        }
        catch (Exception error) when (IsFormatError(error)) { return fallback; }
    }

    private static List<Entry> ApplyClassicNames(FileStream input, string path, DirectoryData directory,
        Xp3ClassicProfile profile, List<Entry> proofs, string root, CancellationToken token)
    {
        var candidates = new List<Entry>(directory.Entries.Count);
        var updatedProofs = new List<Entry>(proofs.Count);
        var names = directory.Entries.Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in directory.Entries)
        {
            token.ThrowIfCancellationRequested();
            string? name = ClassicName(profile, entry, root);
            if (name == null)
            {
                directory.Reject("Rhapsody 文件名缺少可核对的扩展名或伴随记录。");
                continue;
            }
            var mapped = name == entry.Name || !names.Add(name) ? entry : entry with
                { Name = name.Replace('\\', '/'), StoredName = entry.StoredName ?? entry.Name, Mapped = true };
            candidates.Add(mapped);
            if (proofs.Contains(entry)) updatedProofs.Add(mapped);
        }
        directory.NameMap = true;
        directory.MappingFamily = profile.Kind.ToString();
        directory.Entries.Clear();
        FinishDirectory(input, path, directory, candidates, token);
        return updatedProofs.Where(directory.Entries.Contains).ToList();
    }
}
