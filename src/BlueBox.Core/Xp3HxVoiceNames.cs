namespace BlueBox.Core;

// Supplied only by the desktop after reading the live script receipts. Never read candidate paths.
internal sealed record CoVoiceMatch(int Index, string Name, string Domain, string Salt, string FileHash, string DomainHash);

internal sealed partial class Xp3HxNameResolver
{
    internal const int MaxVoiceStems = 100_000;
    private static readonly string[] VoiceSalts = ["xp3hnp", ""];
    private static readonly string[] VoiceExtensions = [".ogg", ".opus", ".wav", ".flac", ".mp3", ".m4a"];
    private static readonly string[] VoiceFolders = ["voice", "sound", "se", "voices", "sound/voice", "audio/voice"];

    internal CoVoiceMatch[] MatchVoiceIndex(IEnumerable<CoHxMemberIdentity> entries, IEnumerable<string> stems,
        int maxFiles, CancellationToken token, IReadOnlyCollection<string>? declaredMounts = null)
    {
        var stored = new Dictionary<string,List<CoHxMemberIdentity>>(StringComparer.OrdinalIgnoreCase);
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plain = new Dictionary<string,List<CoHxMemberIdentity>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (item.ArchiveSlot == 0 && item.FileHash.Length == 64 && item.DomainHash.Length == 16)
            {
                domains.Add(item.DomainHash);
                if (!stored.TryGetValue(item.FileHash, out var ids)) stored.Add(item.FileHash, ids = []);
                ids.Add(item);
            }
            else if (item.ArchiveSlot == -1 && IsSafePath(item.StoredName))
            {
                string path = item.StoredName.Replace('\\','/');
                if (!plain.TryGetValue(path, out var ids)) plain.Add(path, ids = []);
                ids.Add(item);
            }
        }
        var matches = new Dictionary<int, CoVoiceMatch>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mounts = new Dictionary<(string, string),string>();
        string Mount(string domain, string salt)
        {
            if (mounts.TryGetValue((domain, salt), out var hash)) return hash;
            hash = DomainHash(domain, salt);
            if (mounts.Count < 8192) mounts.Add((domain, salt), hash);
            return hash;
        }
        // Resolve the mounted directory once. A leaf alone must never select a member.
        var declared = new Dictionary<(string Salt, string Domain), string>();
        foreach (var folder in declaredMounts ?? [])
        {
            token.ThrowIfCancellationRequested();
            foreach (var salt in VoiceSalts)
            foreach (var domain in new[] { folder, folder + "/" })
            {
                string dh = Mount(domain, salt);
                if (domains.Contains(dh)) declared[(salt, dh)] = domain;
            }
        }
        foreach (var raw in stems)
        {
            token.ThrowIfCancellationRequested();
            if (raw.Length is 0 or > 120 || !raw.All(c => char.IsLetterOrDigit(c) || c is '_' or '-') ||
                !IsSafePath(raw) || !seen.Add(raw)) continue;
            if (seen.Count > MaxVoiceStems) throw new HxExtractionError("voice-limit");
            string stem = raw.ToLowerInvariant();
            int split = stem.IndexOf('_');
            string[] folders = split is > 0 and <= 24
                ? [.. VoiceFolders, stem[..split], "voice/" + stem[..split]] : VoiceFolders;
            // Finish all matches of the current stem before cutting the sample. A cutoff must
            // not turn a same-name conflict into an apparently unique playable reference.
            var group = new Dictionary<int,CoVoiceMatch>();
            foreach (string extension in VoiceExtensions)
            {
                string name = stem + extension;
                if (plain.Count != 0)
                    foreach (var folder in folders.Prepend(""))
                    {
                        string path = folder.Length == 0 ? name : folder + "/" + name;
                        if (plain.TryGetValue(path, out var list))
                            foreach (var item in list)
                                group[item.OuterIndex] = new(item.OuterIndex, path, "", "plain", "", "");
                    }
                if (stored.Count == 0) continue;
                foreach (string salt in VoiceSalts)
                {
                    // A bare leaf hash is shared by every matching mount for this salt.
                    string? leafHash = null;
                    void Lookup(string domain, string file, string logical)
                    {
                        string dh = Mount(domain, salt);
                        if (!domains.Contains(dh)) return;
                        string fh = file == name ? (leafHash ??= FileHash(name, salt)) : FileHash(file, salt);
                        if (!stored.TryGetValue(fh, out var candidates)) return;
                        foreach (var id in candidates)
                            if (id.DomainHash.Equals(dh, StringComparison.OrdinalIgnoreCase) && IsSafePath(logical))
                                group[id.OuterIndex] = new(id.OuterIndex, logical, domain, salt, fh, dh);
                    }
                    if (declared.Count != 0)
                    {
                        leafHash = FileHash(name, salt);
                        if (stored.TryGetValue(leafHash, out var leaves))
                            foreach (var item in leaves)
                                if (declared.TryGetValue((salt, item.DomainHash.ToUpperInvariant()), out string? domain))
                                    group[item.OuterIndex] = new(item.OuterIndex, domain.TrimEnd('/') + "/" + name,
                                        domain, salt, leafHash, item.DomainHash);
                    }
                    Lookup("", name, name);
                    foreach (string folder in folders)
                    {
                        string path = folder + "/" + name;
                        Lookup(folder, name, path);
                        Lookup(folder + "/", name, path);
                        Lookup("", path, path);
                    }
                }
            }
            if (group.Count + matches.Count > maxFiles) continue;
            foreach (var (index, hit) in group)
            {
                if (hit.Salt != "plain")
                {
                    string key = hit.DomainHash + hit.FileHash;
                    if (!pairs.TryAdd(key, hit.Name) && pairs[key] != hit.Name)
                        throw new HxExtractionError("ambiguous-reference");
                }
                matches.Add(index, hit);
            }
            if (matches.Count >= maxFiles) break;
        }
        return matches.Values.ToArray();
    }
}
