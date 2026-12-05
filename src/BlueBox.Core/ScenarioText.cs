using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static class ScenarioText
{
    internal static bool HasHeader(AssetRecord a,string root,ReadOnlySpan<byte> magic)
    {
        if(a.Kind is "image" or "audio" or "video" || !SafeFiles.Within(a.RawPath,root) || !File.Exists(a.RawPath))return false;
        try{using var s=File.OpenRead(a.RawPath);Span<byte> header=stackalloc byte[16];int n=s.ReadAtLeast(header,header.Length,false);
            var sample=header[..n];if(sample.StartsWith(new byte[]{239,187,191}))sample=sample[3..];return sample.StartsWith(magic);
        }catch(IOException){return false;}
    }
    internal static string Serialize(IEnumerable<DialogueLine> lines)=>
        string.Concat(lines.Select(l=>JsonSerializer.Serialize(l,DataJson.LineOptions)+"\n"));

    internal static bool SaveNativeParsed(ProjectSession project,List<DialogueLine> lines,TextParsingReport report,CancellationToken token)
    {
        if(report.Errors.Count>0 && project.Lines.Count>0){
            report.State=project.Document.TextSupport;
            report.DisplayFragments=project.Lines.Count;
            report.VoiceBindings=project.Lines.Count(l=>l.VoicePaths.Count>0);
            report.Pending.Add("本轮有原脚本未能通过核验，已保留现有台词索引和资源证据。");
            return false;
        }
        SaveParsed(project,lines,report,token);
        return true;
    }

    internal static void SaveParsed(ProjectSession project,List<DialogueLine> lines,TextParsingReport report,CancellationToken token,string? legacy=null,
        KagScript.StructuralSource? kagStructure=null,IReadOnlyList<ChinesePatchText.YurisOverlay>? yuris=null)
    {
        var classification=ChinesePatchText.Apply(project,lines,report,token,kagStructure,yuris);
        token.ThrowIfCancellationRequested();
        Save(project,lines,legacy);
        report.PatchCandidateScripts=classification.Candidates.Select(c=>c.Script).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        project.Document.PatchDistributions=classification.Declarations.Count>0?classification.Declarations:null;
        project.Document.CollapsedPatchScripts=classification.Collapsed.Count>0?classification.Collapsed:null;
        string path=Path.Combine(project.Root,"诊断","汉化文本来源.json");
        if(classification.Paired+classification.Unpaired+classification.Candidates.Count+classification.Declarations.Count>0 || File.Exists(path))
            DataJson.Save(path,classification);
    }

    internal static void Save(ProjectSession project,List<DialogueLine> lines,string? legacy=null)
    {
        if (project.PendingDialogue is { } pending)
        {
            pending.Stage(lines, legacy);
            return;
        }
        using var standalone = new DialogueUpdate(project, CancellationToken.None);
        standalone.Stage(lines, legacy);
        standalone.Commit();
    }

    internal sealed class DialogueUpdate : IDisposable
    {
        private const string EditedMessage = "已有台词索引包含编辑，已保留。";
        private readonly ProjectSession project;
        private readonly CancellationToken token;
        private readonly string path;
        private readonly string originalHash;
        private readonly List<DialogueLine> originalLines;
        private readonly string? originalVoiceHash;
        private readonly int originalVoiceRevision;
        private string? staged;
        private string? existingHash;
        private bool committed;

        internal DialogueUpdate(ProjectSession project, CancellationToken token)
        {
            this.project = project;
            this.token = token;
            path = Path.Combine(project.Root, "文本", "台词与原语音.jsonl");
            originalHash = project.Document.DialogueHash;
            originalLines = project.Lines;
            originalVoiceHash = project.Document.VoiceTraceIndexHash;
            originalVoiceRevision = project.Document.VoiceTraceRevision;
            project.PendingDialogue = this;
        }

        internal void Stage(List<DialogueLine> lines, string? legacy)
        {
            SafeFiles.CheckProjectPath(project.Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool ownsTemporary = false;
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                {
                    ownsTemporary = true;
                    foreach (var line in lines)
                    {
                        token.ThrowIfCancellationRequested();
                        writer.WriteLine(JsonSerializer.Serialize(line, DataJson.LineOptions));
                    }
                }
                token.ThrowIfCancellationRequested();
                string hash = SafeFiles.HashFile(temporary);
                string? existing = File.Exists(path) ? SafeFiles.HashFile(path) : null;
                // The old on-disk index can be replaced only when its ownership is verified.
                if (staged == null)
                {
                    if (existing != null && existing != hash && existing != originalHash &&
                        (legacy == null || existing != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(legacy)))))
                        throw new IOException(EditedMessage);
                }
                else if (existing != existingHash && existing != hash) throw new IOException(EditedMessage);

                if (staged != null) File.Delete(staged);
                staged = temporary;
                existingHash = existing;
                ownsTemporary = false;
                project.Document.DialogueHash = hash;
                project.Lines = lines;
            }
            finally { if (ownsTemporary) File.Delete(temporary); }
        }

        internal void Commit(Action? saveManifest = null)
        {
            string? backup = null;
            bool replaced = false;
            if (staged != null)
            {
                SafeFiles.CheckProjectPath(project.Root, path);
                string? current = File.Exists(path) ? SafeFiles.HashFile(path) : null;
                if (current != project.Document.DialogueHash)
                {
                    if (current != existingHash) throw new IOException(EditedMessage);
                    if (current != null && saveManifest != null)
                    {
                        backup = staged + ".backup";
                        File.Replace(staged, path, backup);
                    }
                    else File.Move(staged, path, overwrite: true);
                    staged = null;
                    replaced = true;
                }
            }

            try { saveManifest?.Invoke(); }
            catch (Exception saveError)
            {
                if (replaced)
                    try
                    {
                        SafeFiles.CheckProjectPath(project.Root, path);
                        if (backup != null) File.Move(backup, path, overwrite: true);
                        else File.Delete(path);
                    }
                    catch (Exception restoreError) when (restoreError is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        throw new IOException("项目清单提交失败，无法还原台词索引。" +
                            (backup == null ? "" : "旧索引备份：" + backup),
                            new AggregateException(saveError, restoreError));
                    }
                throw;
            }

            committed = true;
            if (backup != null) File.Delete(backup);
        }

        public void Dispose()
        {
            project.PendingDialogue = null;
            if (!committed)
            {
                project.Document.DialogueHash = originalHash;
                project.Document.VoiceTraceIndexHash = originalVoiceHash;
                project.Document.VoiceTraceRevision = originalVoiceRevision;
                project.Lines = originalLines;
            }
            if (staged != null) File.Delete(staged);
        }
    }

    internal static void CleanBruns(IEnumerable<DialogueLine> lines)
    {
        foreach(var line in lines){
            string text=line.Original;
            var tag=Regex.Match(text,@"^\[\$[A-Z]([^\[\]\$\r\n]{1,40})\$K\]");
            if(tag.Success){line.Speaker=tag.Groups[1].Value;text=text[tag.Length..];line.Kind="dialogue";}
            line.Original=Regex.Replace(text,@"\$ss\d+","").Replace("$N","\n").TrimEnd('\n');
        }
    }

    internal static void Avg(ProjectSession project,TextParsingReport report,IProgress<WorkProgress>? progress,CancellationToken token)
    {
        report.Mode="TPC32 显示记录 / PACK 回溯 / 0E30 语音路径";
        var votes=new Dictionary<AvgScenario.Profile,int>();
        var scenes=new List<(AssetRecord Asset,Dictionary<AvgScenario.Profile,int> Evidence)>();
        var audio=project.Assets.Where(a=>a.Kind=="audio").ToLookup(a=>{
            string rel=Path.ChangeExtension(a.Package,null)!.Replace('\\','/');var parts=rel.Split('/');
            return parts.Length>=2?parts[^2]+"/"+parts[^1]:"";
        },StringComparer.OrdinalIgnoreCase);
        var header=new byte[AvgPack.ScenarioPrefixSize];
        var candidates=project.Assets.Where(a=>a.Kind is not ("audio" or "image" or "video"));
        var byId=candidates.ToLookup(a=>a.Id,StringComparer.OrdinalIgnoreCase);
        foreach(var a in candidates){
            token.ThrowIfCancellationRequested();
            if(a.Name.EndsWith(".pack",StringComparison.OrdinalIgnoreCase) && a.Id.EndsWith(".pack",StringComparison.OrdinalIgnoreCase) &&
                a.Package.Length>0 && a.StoredSize>0 && byId[a.Id[..^5]].Any(b=>b.Offset==a.Offset && b.StoredSize==a.StoredSize &&
                    b.Package.Equals(a.Package,StringComparison.OrdinalIgnoreCase) && b.Name.Equals(a.Name[..^5],StringComparison.OrdinalIgnoreCase)))continue;
            bool likely=Regex.IsMatch(a.Name,@"^SEEN\d+\.TXT(?:\.pack)?$",RegexOptions.IgnoreCase);
            bool plainPacl=a.ArchiveLayout==AvgPack.UncompressedPaclLayout;
            try{
                if(!SafeFiles.Within(a.RawPath,project.Root))throw new InvalidDataException("来源越出项目。");
                if(!likely || plainPacl){
                    using var stream=File.OpenRead(a.RawPath);
                    var sample=header.AsSpan(0,stream.ReadAtLeast(header,header.Length,false));
                    if(!sample.StartsWith("TPC32"u8) && (plainPacl || !AvgPack.HasScenarioPrefix(sample)))continue;
                }
                report.ScriptFiles++;
                var evidence=AvgScenario.Load(a,project.Root,token).Evidence();scenes.Add((a,evidence));
                foreach(var pair in evidence)votes[pair.Key]=votes.GetValueOrDefault(pair.Key)+pair.Value;
            }catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException){
                report.FailedScripts++;report.Errors.Add(a.Id+"："+ex.Message);
            }
        }
        var global=votes.Count==1?AvgScenario.Select(votes):null;
        var lines=new List<DialogueLine>();int processed=0;
        foreach(var (asset,evidence) in scenes){
            token.ThrowIfCancellationRequested();
            try{
                var local=AvgScenario.Select(evidence);
                var profile=local??((evidence.Count==0 || (global.HasValue && evidence.Keys.All(k=>k==global)))?global:null);
                if(profile==null)throw new InvalidDataException("编码或显示记录布局缺少一致的证据。");
                var rows=AvgScenario.Load(asset,project.Root,token).Read(asset,profile.Value,token).ToList();
                foreach(var row in rows.Where(l=>l.VoiceName.Length>0)){
                    var files=audio[row.VoiceName].ToArray();
                    if(files.Length==1 && SafeFiles.Within(files[0].RawPath,project.Root) && File.Exists(files[0].RawPath)){
                        row.VoicePaths=[files[0].RawPath];row.VoiceStatus="script-path";row.VoiceEvidence="紧邻显示记录的 0E30 播放命令 · "+row.VoiceName;
                    }else row.VoiceStatus=files.Length>1?"ambiguous-reference":"missing-reference";
                }
                lines.AddRange(rows);report.ParsedScripts++;
                report.Scripts.Add(new{asset.Id,codePage=profile.Value.CodePage,indexed=profile.Value.Indexed,localEvidence=evidence.Values.Sum(),
                    lines=rows.Count,references=rows.Count(l=>l.VoiceName.Length>0),matched=rows.Count(l=>l.VoicePaths.Count>0)});
            }catch(Exception ex) when(ex is IOException or InvalidDataException or ArgumentException){
                report.FailedScripts++;report.Errors.Add(asset.Id+"："+ex.Message);
            }
            progress?.Report(new(){Stage="解析场景与语音",Message=asset.Name,Current=++processed,Total=scenes.Count});
        }
        if(report.ParsedScripts>0){
            try{SaveParsed(project,lines,report,token);}catch(IOException ex){report.Errors.Add(ex.Message);}
        }
        report.Mode+="；"+string.Join("、",votes.Keys.Select(k=>"CP"+k.CodePage+(k.Indexed?" 带书签":" 直接文本")));
        report.Pending=["按已验证的静态显示记录导出；动态姓名、选项与分支顺序需单独解析。"];
        report.DisplayFragments=project.Lines.Count;report.VoiceBindings=project.Lines.Count(l=>l.VoicePaths.Count>0);
        report.UnresolvedReferences=lines.Count(l=>l.VoiceStatus is "ambiguous-reference" or "missing-reference");
        report.State=report.DisplayFragments>0?"partial":"unavailable";
        project.Document.TextSupport=report.State;project.Document.VoiceSupport=report.VoiceBindings>0?"partial":"unavailable";
        project.Document.TextStatus=$"{report.DisplayFragments:N0} 段 TPC32 静态文案";
    }
}
