using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class LiveMakerScripts
{
    internal const string Engine = "LiveMaker";
    private const int MaxScriptBytes = 32 * 1024 * 1024;

    internal static bool HasCatalogScripts(ProjectSession project) =>
        project.Document.Engine == "独立格式读取器" && CatalogScripts(project).Any();

    private static IEnumerable<AssetRecord> CatalogScripts(ProjectSession project)
    {
        var packages = project.Document.PackageCoverage.Where(p => p.Format == "DAT/vf" && p.DirectoryReadable && !p.Temporary)
            .Select(p => p.Source.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return project.Assets.Where(a => IsLsb(a) && packages.Contains(a.Package.Replace('\\', '/')));
    }

    private static bool IsLsb(AssetRecord a) => a.Name.EndsWith(".lsb", StringComparison.OrdinalIgnoreCase) ||
        a.ArchiveMember?.EndsWith(".lsb", StringComparison.OrdinalIgnoreCase) == true;

    internal static void Run(ProjectSession project, TextParsingReport report, CancellationToken token)
    {
        report.Mode = "LiveMaker LSB 116 / TpWord102 静态显示与用途证据";
        report.Pending.Add("文案按静态显示位置和原始分页整理。动态事件、剧情执行顺序、说话人及无直接证据的语音关系待核。");
        var parsedScripts = new List<LiveMakerScript>();
        var scripts = (project.Document.Engine == Engine ? project.Assets.Where(IsLsb) : CatalogScripts(project)).ToArray();
        report.ScriptFiles = scripts.Length;
        foreach (var asset in scripts)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var parsed = LiveMakerCommands.Parse(ReadOriginal(asset, project.Root), asset, token);
                parsedScripts.Add(parsed);
                report.Scripts.Add(new { asset.Id, asset.Name, asset.Sha256, commands = parsed.Commands.Count, parsed.TextBlocks, fragments = parsed.Lines.Count });
                report.ParsedScripts++;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                report.FailedScripts++;
                report.Errors.Add(asset.Id + "：" + error.Message);
            }
            report.Progress?.Report(new() { Stage = "提取脚本文案", Message = asset.Name,
                Current = report.ParsedScripts + report.FailedScripts, Total = scripts.Length });
        }

        List<ScriptResourceUse>? uses = null;
        Dictionary<(string ScriptId, int Offset), ScriptResourceUse>? pageAudio = null;
        if (report.Errors.Count == 0)
        {
            var packages = LiveMakerResources.CompletePackages(project);
            var sources = parsedScripts.Where(script => script.Asset.ArchiveIndex.HasValue &&
                packages.Contains(LiveMakerResources.Slash(script.Asset.Package))).ToArray();
            var references = sources.SelectMany(script => LiveMakerImageRoles.Read(script, sources, token)
                .Concat(LiveMakerAudioRoles.Read(script, sources, token)).Select(reference => (Script: script, Reference: reference)));
            var thumbnails = LiveMakerGallery.CollectThumbnails(project, packages, sources, token);
            uses = LiveMakerResources.Resolve(project, packages, references.Concat(thumbnails), out pageAudio, token);
        }

        foreach (var script in parsedScripts) LiveMakerNarrative.Apply(script, pageAudio, token);
        var lines = parsedScripts.SelectMany(script => script.Lines).ToList();
        if (scripts.Length > 0 && (lines.Count > 0 || project.Lines.Count > 0))
        {
            try
            {
                if (!ScenarioText.SaveNativeParsed(project, lines, report, token))
                    return;
            }
            catch (IOException error)
            {
                report.Errors.Add(error.Message);
                return;
            }
        }

        if (uses != null)
        {
            project.Document.ScriptResourceUses = uses;
            project.Document.LiveMakerResourceInventorySha256 = ScenarioResourceRoles.ArchiveInventoryHash(project, "livemaker", token);
        }

        report.DisplayFragments = project.Lines.Count;
        report.State = report.DisplayFragments > 0 ? "partial" : "unavailable";
        project.Document.TextSupport = report.State;
        project.Document.TextStatus = $"{report.DisplayFragments:N0} 段 LiveMaker 静态文案";
        project.Document.VoiceSupport = "unavailable";
    }

    private static byte[] ReadOriginal(AssetRecord asset, string root)
    {
        ProjectOrganizer.CheckPath(root, asset.RawPath);
        using var stream = File.OpenRead(asset.RawPath);
        if (stream.Length is < 17 or > MaxScriptBytes)
            throw new InvalidDataException("LSB 文件大小超出支持范围。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("LSB 原件哈希不符，已保留。");
        return bytes;
    }
}
