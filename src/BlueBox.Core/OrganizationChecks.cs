namespace BlueBox.Core;

internal static class OrganizationChecks
{
    internal static bool VoiceDirectory(string archive) =>
        (Path.GetDirectoryName(archive)??"").Split([Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar],StringSplitOptions.RemoveEmptyEntries)
            .Any(part=>part.Equals("KOE",StringComparison.OrdinalIgnoreCase)||part.Equals("voice",StringComparison.OrdinalIgnoreCase));

    internal static EvidenceReviewReport Apply(ProjectSession project,IReadOnlyDictionary<string,string>? choices,CancellationToken token,
        Dictionary<(string Kind,string Stem),string>? catalog,ILookup<string,AssetRecord>? imageNames)
    {
        var review=new EvidenceReviewReport();
        var paths=project.Lines.SelectMany(line=>line.VoicePaths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assets=project.Assets.Where(a=>a.Id.Length>0).ToLookup(a=>a.Id,StringComparer.OrdinalIgnoreCase);
        var layout=project.Document.KagLayout;
        var browse=project.BrowseIndex;
        
        review.AmbiguousImageReferences=layout?.AmbiguousImages??0;
        review.VerifiedSceneTransitions=layout?.NextScene.Count??0;
        foreach(var a in project.Assets){
            token.ThrowIfCancellationRequested();
            bool audio=a.Kind=="audio",image=a.Kind=="image";
            bool indexed=audio && a.ArchiveIndex.HasValue && (a.State=="OVK 音轨已校验" || a.Package.EndsWith(".ovk",StringComparison.OrdinalIgnoreCase));
            bool directory=indexed && VoiceDirectory(Path.Combine(project.Document.SourceRoot,a.Package));
            bool bank=directory && a.OriginalName==a.Name &&
                (a.State=="OVK 音轨已校验" || project.Document.Engine=="RealLive / OVK");
            bool referenced=audio && paths.Contains(a.RawPath) &&
                (browse?.Exists(a.RawPath) ?? (SafeFiles.Within(a.RawPath,project.Root) && File.Exists(a.RawPath)));
            var bases=image && a.DependencyAssetId.Length>0?assets[a.DependencyAssetId].Take(2).ToArray():[];
            bool layer=bases.Length==1 && bases[0].Id!=a.Id && SafeFiles.Within(bases[0].RawPath,project.Root) && File.Exists(bases[0].RawPath);
            string check="keep";
            if(choices!=null)check=choices.GetValueOrDefault(a.Id,"keep");
            else if(referenced)check="voice-reference";
            else if(bank)check="voice-bank";
            else if(layer)check="base-image";
            if(check=="voice-reference" && referenced){
                a.BrowseCategory="语音";a.CategoryEvidence=browse==null?"已解析的台词引用指向本音轨":"已解析的台词引用指向本音轨 · 音轨待核验";review.VoiceReferencesChecked++;
            }else if(check=="voice-bank" && bank){
                a.BrowseCategory="语音";a.CategoryEvidence=browse==null?"配音目录、OVK 槽号及已核验的 Ogg/Vorbis 音轨":"配音目录、OVK 槽号 · 音轨待核验";review.VoiceBankTracksChecked++;
            }else if(check=="base-image" && layer)a.CategoryEvidence="已解析的差分记录指向本项目中的基底";
            if(!image || layout==null)continue;
            string stem=Path.GetFileNameWithoutExtension(a.Name);
            string? gallery=null;
            if(imageNames!=null && imageNames[stem].Take(2).Count()==1)catalog?.TryGetValue(("image",stem.ToUpperInvariant()),out gallery);
            layout.Images.TryGetValue(a.Id,out var use);
            if(use==null && gallery is not ("CG" or "CG 缩略图"))continue;
            ReviewImage(a,use,gallery,review);
        }
        return review;
    }

    private static void ReviewImage(AssetRecord asset,KagImageUsage? use,string? gallery,EvidenceReviewReport report)
    {
        bool hasBack=!string.IsNullOrEmpty(use?.Background),hasFront=!string.IsNullOrEmpty(use?.Foreground);
        bool album=!string.IsNullOrEmpty(use?.Gallery),thumb=!string.IsNullOrEmpty(use?.Thumbnail);
        string? csvRole=gallery;
        bool galleryConflict=album && thumb || album && csvRole=="CG 缩略图" || thumb && csvRole=="CG";
        if(album)gallery="CG";
        else if(thumb)gallery="CG 缩略图";
        var notes=new List<string>(3);
        if(hasBack)notes.Add(use!.Background);
        if(hasFront)notes.Add(use!.Foreground);
        if(csvRole is "CG" or "CG 缩略图")notes.Add("cglist.csv 唯一同名图像");
        if(album)notes.Add(use!.Gallery);
        if(thumb)notes.Add(use!.Thumbnail);
        string previous=asset.BrowseCategory;
        string role=previous;
        if(galleryConflict || hasFront && hasBack || hasFront && previous=="立绘" && gallery=="CG"){role="多用途图像";report.ImageConflicts++;}
        else if(gallery is "CG" or "CG 缩略图")role=gallery;
        else if(hasBack && previous=="立绘" || hasFront && previous=="背景"){role="图像用途待验证";report.ImageConflicts++;}
        else if(previous is "其他图像" or "其他资源" or "场景图像" or "图像"){
            role=hasBack?"背景层候选":"前景层候选";report.ImageCandidates++;
        }
        if(role!=previous)asset.BrowseGroup="";
        asset.BrowseCategory=role;
        asset.CategoryEvidence=string.Join("；",notes);
        report.ImagesWithUsage++;
    }
}
