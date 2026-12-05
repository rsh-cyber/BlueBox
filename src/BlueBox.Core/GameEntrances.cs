namespace BlueBox.Core;

internal static class GameEntrances
{
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    internal static void Group(List<GameCandidate> games)
    {
        foreach(var group in games.Where(g=>g.CanExtract || g.EngineId=="kirikiri" && g.CanStart)
                    .GroupBy(g=>g.Root,Names).ToArray()){
            var ordered=group.OrderByDescending(g=>g.CanExtract).ThenByDescending(g=>g.Score)
                .ThenByDescending(g=>g.EstimatedEntries).ThenBy(g=>g.EngineId,StringComparer.Ordinal).ToArray();
            if(ordered.Length<2)continue;
            var main=ordered[0];
            var claimed=main.Packages.Concat(main.IndependentSources.Keys).Concat(main.LooseVideos).Concat(main.LooseScenarios).ToHashSet(Names);
            foreach(var other in ordered.Skip(1)){
                // Two possible interpretations of one file are alternatives. Merge the independently owned sources.
                var distinct=other.Packages.Where(path=>!claimed.Contains(path)).ToList();
                var looseVideos=other.LooseVideos.Except(claimed,Names).ToList();
                var looseScenarios=other.LooseScenarios.Except(claimed,Names).ToList();
                if(distinct.Count==0 && looseVideos.Count==0 && looseScenarios.Count==0 && other.IndependentSources.Keys.All(claimed.Contains))continue;
                other.Packages=distinct;
                foreach(var path in other.IndependentSources.Keys.Where(claimed.Contains).ToArray())other.IndependentSources.Remove(path);
                other.LooseVideos=looseVideos;other.LooseScenarios=looseScenarios;
                other.PackageCoverage.RemoveAll(row=>claimed.Contains(Path.Combine(main.Root,row.Source)));
                claimed.UnionWith(distinct);claimed.UnionWith(other.IndependentSources.Keys);claimed.UnionWith(looseVideos);claimed.UnionWith(looseScenarios);
                main.AdditionalEntrances.Add(other);
                main.EstimatedEntries+=other.EstimatedEntries;
                foreach(var trial in other.ReaderTrials)if(!main.ReaderTrials.Contains(trial))main.ReaderTrials.Add(trial);
                games.Remove(other);
            }
            if(main.AdditionalEntrances.Count>0)
                main.Capability+="。同时提取 "+string.Join("、",main.AdditionalEntrances.Select(g=>g.Engine))+" 入口";
        }
    }

    internal static string ChildFolder(string root,string id)
    {
        if(id.Length is 0 or >48 || id.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-'))
            throw new InvalidDataException("附加入口标识无效。");
        string folder=SafeFiles.Child(root,Path.Combine("入口项目",id));
        ProjectOrganizer.CheckPath(root,folder);
        return folder;
    }

    internal static List<PackageCoverage> ExtractAdditional(GameCandidate main,ProjectSession parent,IProgress<WorkProgress>? progress,
        CancellationToken token,bool enableSemantic,Func<GameCandidate,string,ProjectSession> extract,Action<AssetRecord> merge)
    {
        var coverage=new List<PackageCoverage>();
        foreach(var entry in main.AdditionalEntrances){
            token.ThrowIfCancellationRequested();
            if(!ScanInventory.Same(main.Root,entry.Root))throw new InvalidDataException("附加入口不属于当前作品目录。");
            ProjectSession child;
            try { child=extract(entry,ChildFolder(parent.Root,entry.EngineId)); }
            catch(Exception ex) when(ex is InvalidDataException or EndOfStreamException){
                parent.Document.Notes.Add(entry.Engine+" 入口未读完："+ex.Message);
                foreach(var row in entry.PackageCoverage){
                    row.Attempted=true;row.DirectoryIsPartial=true;row.Warning=(row.Warning+" "+ex.Message).Trim();
                    coverage.Add(row);
                }
                continue;
            }
            ProjectTextService.Run(child,progress,token,buildVoiceIndex:false,enableSemantic:enableSemantic);
            PgdConversionService.Run(child,progress,token);
            ResourceGroups.Apply(child,token);
            coverage.AddRange(child.Document.PackageCoverage);
            if (entry.EngineId == "kirikiri")
            {
                foreach (var (source, fingerprint) in child.Document.SourceFingerprints)
                    if (parent.Document.SourceFingerprints.TryGetValue(source, out string? previous) && previous != fingerprint)
                        throw new IOException("输入文件已变化，不能继续旧项目：" + Path.GetFileName(source));
                foreach (var (source, fingerprint) in child.Document.SourceFingerprints)
                    parent.Document.SourceFingerprints[source] = fingerprint;
                DataJson.Save(parent.ProjectFile, parent.Document);
            }
            foreach(var asset in child.Assets){
                token.ThrowIfCancellationRequested();
                asset.EntranceEngine=entry.EngineId;
                if (asset.BrowseCategory != DynamicPortraitModels.Category)
                {
                    asset.Category=asset.BrowseCategory;
                    asset.EntranceBrowseGroup=asset.BrowseGroup.Length>0?asset.BrowseGroup:null;
                    asset.EntranceCategoryEvidence=asset.CategoryEvidence.Length>0?asset.CategoryEvidence:null;
                }
                merge(asset);
            }
            if (entry.EngineId != "kirikiri")
                foreach(var source in child.Document.SourceFingerprints)parent.Document.SourceFingerprints[source.Key]=source.Value;
            if (child.Document.ArchiveCompanions is { } companions)
            {
                parent.Document.ArchiveCompanions ??= new(StringComparer.OrdinalIgnoreCase);
                foreach (var (source, paths) in companions) parent.Document.ArchiveCompanions[source] = paths;
            }
            if(!parent.Document.AdditionalEntrances.Contains(entry.EngineId,Names))parent.Document.AdditionalEntrances.Add(entry.EngineId);
        }
        return coverage;
    }

    internal static void MergeText(ProjectSession project,TextParsingReport report,CancellationToken token)
    {
        if(project.Document.AdditionalEntrances.Count==0)return;
        var rows=new List<DialogueLine>(project.Lines);
        var ids=rows.Select(l=>l.Id).ToHashSet(Names);
        var collapsed=new HashSet<string>(project.Document.CollapsedPatchScripts??[],Names);
        foreach(string id in project.Document.AdditionalEntrances){
            token.ThrowIfCancellationRequested();
            string folder=ChildFolder(project.Root,id);
            if(!File.Exists(Path.Combine(folder,"bluebox.project.json")))continue;
            var child=ProjectRepository.Open(folder,token);
            if(child.Document.CollapsedPatchScripts!=null)collapsed.UnionWith(child.Document.CollapsedPatchScripts);
            foreach(var line in child.Lines)
                if(ids.Add(line.Id))rows.Add(line);
        }
        bool added=rows.Count!=project.Lines.Count;
        if(added)ScenarioText.Save(project,rows);
        project.Document.CollapsedPatchScripts=collapsed.Count==0?null:collapsed.Order(Names).ToList();
        if(!added)return;
        report.DisplayFragments=rows.Count;report.VoiceBindings=rows.Count(l=>l.VoicePaths.Count>0);
        project.Document.TextSupport=report.State="partial";
        project.Document.TextStatus=$"{rows.Count:N0} 段跨入口文案";
        if(report.VoiceBindings>0)project.Document.VoiceSupport="partial";
    }
}
