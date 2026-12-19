namespace BlueBox.Core;

internal static class GameEntrances
{
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;

    // Keep the original ordering for explicit --entrance indices. Only complete plans can be aliases.
    internal static void MarkDuplicates(ScanResult report)
    {
        foreach (var game in report.Candidates) game.DuplicateOf = null;
        if (report.Candidates.Count < 2 || report.Truncated || report.DepthLimited || report.ProbeLimited ||
            report.SkippedDirectories != 0 || report.AccessFailures > 0 || report.SelectedDiscImage != null) return;
        var primary = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < report.Candidates.Count; i++)
        {
            var game = report.Candidates[i];
            if (!game.CanExtract || game.CanTrial || game.EngineId.Length == 0 ||
                game.AdditionalEntrances.Count != 0 || game.DiscCompanions.Count != 0 || game.OpticalDiscs.Count != 0 ||
                game.LocalEngineMatches.Count != 0 || game.SelectedDiscImage != null ||
                game.Packages.Count + game.IndependentSources.Count == 0 ||
                game.PackageCoverage.Any(row => row.DirectoryIsPartial || !row.DirectoryReadable && row.SourceRole == "primary"))
                continue;
            string plan;
            try { plan = ReadingPlan(game); }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or NotSupportedException) { continue; }
            if (primary.TryAdd(plan, i)) continue;
            int index = primary[plan];
            string root = report.Candidates[index].Root;
            if (!RecentProject.SameRoot(root, game.Root) && (SafeFiles.Within(root, game.Root) || SafeFiles.Within(game.Root, root)))
                game.DuplicateOf = index;
        }
    }

    private static string ReadingPlan(GameCandidate game)
    {
        string PathKey(string source)
        {
            string full = Path.GetFullPath(source, game.Root);
            if (!SafeFiles.Within(full, game.Root)) throw new InvalidDataException("入口来源超出目录。");
            return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        }

        var entries = new List<string>();
        void AddSources(string role, IEnumerable<string> paths)
        {
            foreach (string path in paths) entries.Add(role + "\0" + PathKey(path));
        }
        AddSources("package", game.Packages);
        AddSources("scenario", game.LooseScenarios);
        AddSources("video", game.LooseVideos);
        AddSources("signature", game.DetachedVideoSignatures);
        AddSources("meta", game.MetaLooseSources);
        AddSources("protected", game.ProtectedFiles);
        AddSources("fallback", game.LocalArchiveSources);
        foreach (var (path, reader) in game.PackageReaders) entries.Add($"reader\0{PathKey(path)}\0{reader}");
        foreach (var (path, offset) in game.PackageOrigins) entries.Add($"offset\0{PathKey(path)}\0{offset}");
        foreach (var (path, reader) in game.IndependentSources) entries.Add($"independent\0{PathKey(path)}\0{reader}");
        foreach (var (path, role) in game.AuxiliarySources) entries.Add($"auxiliary\0{PathKey(path)}\0{role}");
        foreach (var row in game.PackageCoverage)
            entries.Add($"coverage\0{PathKey(row.Source)}\0{row.Format}\0{row.SourceRole}\0{row.DirectoryReadable}\0{row.DirectoryEntries}\0{row.ContentEntries}\0{row.RejectedEntries}");
        foreach (var trial in game.ReaderTrials)
            entries.Add($"trial\0{trial.Source}\0{trial.Reader}\0{trial.Result}\0{trial.Selection}");
        entries.Sort(StringComparer.Ordinal);
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            game.EngineId, game.ResolutionTier, game.LocalEngineId, game.LocalEngineFallbackAllowed,
            game.EstimatedEntries, entries
        });
    }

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
        CancellationToken token,bool enableSemantic,Func<GameCandidate,string,ProjectSession> extract,Action<AssetRecord> merge,
        List<LocalEngineMatch> localMatches)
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
            if (child.Document.LocalEngineMatches is { } matches) localMatches.AddRange(matches);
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
                if (asset.DiscEntrance is { } disc) asset.DiscEntrance = entry.EngineId + "/" + disc;
                else asset.EntranceEngine=entry.EngineId;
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
            var disc = project.Document.DiscSource == null && child.Document.DiscSource != null
                ? new DiscProjectProjection(child, project.Root, id) : null;
            if (child.Document.CollapsedPatchScripts != null)
                collapsed.UnionWith(disc == null ? child.Document.CollapsedPatchScripts : child.Document.CollapsedPatchScripts.Select(disc.Source));
            foreach(var original in child.Lines)
            {
                var line = disc == null ? original : disc.Line(original);
                if(ids.Add(line.Id))rows.Add(line);
            }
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
