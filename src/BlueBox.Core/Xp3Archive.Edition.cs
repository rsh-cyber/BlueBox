namespace BlueBox.Core;

internal sealed record Xp3EditionEvidence(string Family, int Entries, int ProtectedEntries, bool DirectoryReadable,
    string? OfficialProfile, string Stage, string Evidence)
{
    internal bool DeferredByBudget { get; init; }
}

public static partial class Xp3Archive
{
    // Keep the outer File records even when the authenticated name table cannot be resolved.
    private sealed class EditionProbe
    {
        public int Entries, ProtectedEntries, ProtectedPassed;
        public string? ModernFamily, IndexFailure;
        public bool NamesParsed, Completed, MappedCx, DeferredByBudget;
    }

    internal static Xp3EditionEvidence InspectEdition(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0)
                return new("malformed", 0, 0, false, null, "missing-or-empty", "XP3 文件缺失或长度为零");
        }
        catch (Exception error) when (IsFormatError(error))
        {
            return new("malformed", 0, 0, false, null, "directory-unreadable", "无法读取 XP3 文件信息");
        }

        // A local catalog or a previous scan's profile preference must not stand in for built-in coverage.
        var probe = new EditionProbe();
        var official = new Xp3CxCatalog.Snapshot(Xp3NekoProfile.Profiles.Value, []);
        var report = InspectCore(path, 0, official, token, probe);
        if (probe.IndexFailure is { } failure)
            return new(probe.ModernFamily!, probe.Entries, probe.ProtectedEntries, probe.NamesParsed, null,
                probe.NamesParsed ? "profile-unverified" : "name-index", failure)
                { DeferredByBudget = probe.NamesParsed && probe.DeferredByBudget };
        if (!probe.Completed || report.RejectedEntries > 0)
            return new("malformed", probe.Entries, probe.ProtectedEntries, false, null, "directory-unreadable",
                report.RejectedEntries > 0 ? $"XP3 目录有 {report.RejectedEntries} 项未通过结构校验" : "XP3 文件头或目录未通过校验");
        if (report.DirectoryEntries == 0)
            return new("malformed", probe.Entries, probe.ProtectedEntries, false, null, "missing-or-empty", "XP3 没有可用条目");

        var label = report.Protection is { Status: "profile-verified" } coverage ? coverage.VerifiedProfile
            : probe.MappedCx ? "XP3 Cx 204/2F9" : null;
        string family = probe.ModernFamily ?? (probe.ProtectedEntries > 0 || label != null ? "classic-encrypted" : "plain");
        string samples = $"载荷抽验通过 {report.Verified}/{report.Sampled} 项，其中主体 {report.VerifiedContent} 项";
        if (report.Verified == 0 || report.Verified != report.Sampled || report.ContentEntries > 0 && report.VerifiedContent == 0)
            return new(family, probe.Entries, probe.ProtectedEntries, true, null, "profile-unverified",
                $"{samples}，代表载荷校验失败或证据不足");
        if (label != null)
            return new(family, probe.Entries, probe.ProtectedEntries, true, label, "official-profile-matched", samples);
        // Some plain archives carry protection flags. A readable bootstrap alone cannot clear those flags.
        if (probe.ModernFamily != null || probe.ProtectedPassed != probe.ProtectedEntries)
            return new(family, probe.Entries, probe.ProtectedEntries, true, null, "profile-unverified",
                $"{samples}，受保护条目未全部验证且无通过认证的内置配置");
        return new(family, probe.Entries, probe.ProtectedEntries, true, null, "plain-readable", samples);
    }
}
