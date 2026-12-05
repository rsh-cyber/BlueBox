using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class ReaderFolderUiAudit
{
    private sealed record Case(string Key,string? Reader,string Folder,string Reference,string? EngineId=null);
    private sealed record OrganizedAsset(string Id,string Category,string Group,string? CategoryEvidence,string Source,string Output);
    private sealed record RawAsset(string Id,string Package,string Path,string Sha256);
    internal static int Run(string manifest,string output)
    {
        _=DataJson.Japanese;
        AppContext.SetSwitch("BlueBox.NoSemantic",true);
        Directory.CreateDirectory(output);
        var cases=DataJson.Load<List<Case>>(manifest);
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/BlueBox;component/Theme.xaml",UriKind.Relative)});
        var dispatcher=Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var frame=new DispatcherFrame();
        var task=Verify();
        task.GetAwaiter().OnCompleted(()=>frame.Continue=false);
        Dispatcher.PushFrame(frame);
        try{task.GetAwaiter().GetResult();return 0;}
        catch(Exception ex){Console.Error.WriteLine(ex.Message);return 1;}

        async Task Verify(){
            var logs=new List<object>();
            var window=new MainWindow(true,Path.Combine(output,"独立验收设置.json"));
            try{
                window.SetOutputFolder(output);
                foreach(var c in cases){
                    var scan=await window.ScanFolderAsync(c.Folder);
                    if(scan==null || c.Reader==null && c.EngineId==null ||
                       c.Reader!=null && !scan.ReaderTrials.Any(r=>r.Reader==c.Reader && r.Reason=="accepted") ||
                       c.EngineId!=null && !scan.Candidates.Any(r=>r.EngineId==c.EngineId && r.CanExtract))
                        throw new InvalidDataException(c.Key+" 窗口自动检索未命中");
                    var button=(Button)window.FindName("ExtractButton");
                    if(!button.IsEnabled)throw new InvalidDataException(c.Key+" 提取按钮未启用");
                    ((CheckBox)window.FindName("AutoComposeBox")).IsChecked=false;
                    string project=window.PlannedOutputFolder;
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var deadline=DateTime.UtcNow.AddMinutes(2);
                    while((!window.CanStartAction || window.CurrentSession?.Root!=project) && DateTime.UtcNow<deadline)await Task.Delay(20);
                    if(window.CurrentSession?.Root!=project)throw new IOException(c.Key+" 窗口提取未结束");
                    if(!File.Exists(Path.Combine(project,"整理结果","资源清单.jsonl")))
                        throw new IOException(c.Key+" "+((TextBlock)window.FindName("StatusText")).Text+" "+window.CurrentSession?.Document.Status);
                    string? profile=window.CurrentSession is { } current ? StaticScenarioFiles.Profile(current) : null;
                    bool compareRaw=c.EngineId=="rgss" || profile!=null && StaticScenarioFiles.IsCatalogProfile(profile);
                    bool batch=compareRaw || c.EngineId is "renpy" or "nscripter" or "yuris";
                    bool native=batch || c.EngineId is "bgi" or "valkyria" or "kirikiri" or "systemnnn" or "livemaker";
                    var (files, remuxedVideo)=await CompareOutputs(c,project,native);
                    int? dialogue=null, playableVoice=null;
                    object? localization=null;
                    object? evidence=null;
                    int? rawByteExactFiles=null;
                    object? storyView=null;
                    if(native){
                        var actualText=TextIndex(project);var expectedText=TextIndex(c.Reference);
                        if(!actualText.Rows.SequenceEqual(expectedText.Rows))
                            throw new InvalidDataException(c.Key+" 窗口文案或音轨关联与独立复跑不同");
                        dialogue=actualText.Rows.Length;playableVoice=actualText.Playable;
                    }
                    if(c.EngineId is "kirikiri" or "systemnnn")localization=CheckLocalization(window,project,c.Reference);
                    if(compareRaw){
                        var actual=RawIndex(project);
                        if(!actual.SequenceEqual(RawIndex(c.Reference)))
                            throw new InvalidDataException(c.Key+" 窗口原件的清单或 SHA-256 与命令行不同");
                        rawByteExactFiles=actual.Length;
                        storyView=CheckDialogueView(window);
                    }
                    if(batch){
                        var rows=OutputRows(Path.Combine(project,ProjectOrganizer.Folder));
                        evidence=rows.GroupBy(row=>row.Category).OrderBy(group=>group.Key).Select(group=>new{
                            category=group.Key,files=group.Count(),withEvidence=group.Count(row=>!string.IsNullOrEmpty(row.CategoryEvidence))});
                        if(c.EngineId=="renpy"){
                            string path=Path.Combine(ProjectOrganizer.Folder,
                                ProjectOrganizer.TranslationFolder(window.CurrentSession!.Document),"逐句对照.txt");
                            string actual=Path.Combine(project,path), expected=Path.Combine(c.Reference,path);
                            if(File.Exists(actual)!=File.Exists(expected) ||
                               File.Exists(actual) && SafeFiles.HashFile(actual)!=SafeFiles.HashFile(expected))
                                throw new InvalidDataException(c.Key+" 窗口翻译对照与命令行不同");
                        }
                    }
                    logs.Add(new{c.Key,c.Reader,c.EngineId,c.Folder,project,files,byteExactFiles=files-remuxedVideo.Count,rawByteExactFiles,remuxedVideo,dialogue,playableVoice,storyView,localization,evidence});
                }
                DataJson.Save(Path.Combine(output,"窗口验收.json"),logs);
                Console.WriteLine($"{logs.Count} folders passed the scan, extract button and organized output checks");
            }finally{window.Close();}
        }
    }
    private static async Task<(int Files,List<object> RemuxedVideo)> CompareOutputs(Case c,string project,bool native){
        string actualRoot=Path.Combine(project,"整理结果"), expectedRoot=Path.Combine(c.Reference,"整理结果");
        var actual=OutputRows(actualRoot);var expected=OutputRows(expectedRoot);
        if(actual.Length==0 || !actual.SequenceEqual(expected))throw new InvalidDataException(c.Key+" 整理清单的来源、分类或输出与独立复跑不同");
        var remuxed=new List<object>();
        foreach(var entry in actual){
            if(string.IsNullOrEmpty(entry.Output))throw new InvalidDataException(c.Key+" 缺少整理文件 "+entry.Id);
            string windowFile=SafeFiles.Child(actualRoot,entry.Output), cliFile=SafeFiles.Child(expectedRoot,entry.Output);
            string windowSha256=SafeFiles.HashFile(windowFile), cliSha256=SafeFiles.HashFile(cliFile);
            if(windowSha256==cliSha256)continue;
            if(!native || entry.Category!="视频" || !entry.Output.EndsWith(".mp4",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(c.Key+" 整理文件 SHA-256 不一致 "+entry.Id);
            // The muxer can arrange identical encoded packets in a different container layout.
            string mediaSha256=await VideoFingerprint(windowFile);
            if(mediaSha256!=await VideoFingerprint(cliFile))throw new InvalidDataException(c.Key+" 视频包或时间戳不一致 "+entry.Id);
            remuxed.Add(new{entry.Id,windowSha256,cliSha256,mediaSha256});
        }
        return (actual.Length,remuxed);
    }
    private static OrganizedAsset[] OutputRows(string root)=>DataJson.ReadLines<OrganizedAsset>(Path.Combine(root,"资源清单.jsonl"))
        .OrderBy(row=>row.Id,StringComparer.Ordinal).ToArray();

    private static RawAsset[] RawIndex(string root)
    {
        return DataJson.ReadLines<AssetRecord>(Path.Combine(root,"assets.jsonl")).Select(asset=>
        {
            ProjectOrganizer.CheckPath(root,asset.RawPath);
            string hash=SafeFiles.HashFile(asset.RawPath);
            if(hash!=asset.Sha256)throw new InvalidDataException("原件散列与提取索引不一致 "+asset.Id);
            return new RawAsset(asset.Id,asset.Package,Path.GetRelativePath(root,asset.RawPath),hash);
        }).OrderBy(asset=>asset.Id,StringComparer.Ordinal).ToArray();
    }

    private static object CheckDialogueView(MainWindow window)
    {
        ((Button)window.FindName("StoryFilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var list=(ListBox)window.FindName("StoryList");
        var preview=(TextBox)window.FindName("TextPreview");
        var player=(ComboBox)window.FindName("VoiceBox");
        var play=(Button)window.FindName("PlayButton");
        var visible=list.Items.Cast<DialogueLine>().ToArray();
        var expected=window.CurrentSession!.Lines.Where(line=>line.IsStoryText && !line.PatchOnly).ToArray();
        if(!visible.Select(line=>line.Id).SequenceEqual(expected.Select(line=>line.Id)))
            throw new InvalidDataException("窗口剧情页缺句、重复或行序不一致");
        foreach(var line in visible)
        {
            list.SelectedItem=line;
            if(!preview.Text.Contains(line.Original,StringComparison.Ordinal) ||
                line.ScriptVariants?.Any(variant=>!preview.Text.Contains(variant.Text,StringComparison.Ordinal))==true ||
                !player.Items.Cast<string>().SequenceEqual(line.VoicePaths) || play.IsEnabled!=(line.VoicePaths.Count>0))
                throw new InvalidDataException("窗口文案、脚本同条版本或配音控件不同 "+line.Id);
        }
        return new { rows=visible.Length,playable=visible.Count(line=>line.VoicePaths.Count>0),
            sameRecordVariants=visible.Count(line=>line.ScriptVariants is { Count: >0 }) };
    }

    private static async Task<string> VideoFingerprint(string path){
        var start=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"tools","ffmpeg","ffprobe.exe")){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
        };
        string fields="stream=index,codec_name,codec_type,width,height,channels,sample_rate,time_base,start_pts,duration_ts,nb_frames,extradata_hash:"+
            "packet=stream_index,pts,dts,duration,size,flags,data_hash";
        foreach(string arg in new[]{"-v","error","-show_streams","-show_packets","-show_data_hash","SHA256","-show_entries",fields,"-of","json",path})
            start.ArgumentList.Add(arg);
        using var process=Process.Start(start)??throw new IOException("无法运行 ffprobe 校验视频");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stdout=process.StandardOutput.ReadToEndAsync(timeout.Token);var stderr=process.StandardError.ReadToEndAsync(timeout.Token);
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw new IOException("ffprobe 视频校验超时");}
        string errors=await stderr;
        if(process.ExitCode!=0 || errors.Length>0)throw new InvalidDataException("ffprobe 无法核验整理视频 "+Path.GetFileName(path));
        using var doc=JsonDocument.Parse(await stdout);
        var streams=doc.RootElement.GetProperty("streams");
        var packets=doc.RootElement.GetProperty("packets").EnumerateArray().ToArray();
        if(!streams.EnumerateArray().Any(s=>s.GetProperty("codec_type").GetString()=="video") || packets.Length==0 ||
           packets.Any(p=>!p.TryGetProperty("data_hash",out _)))throw new InvalidDataException("缺少视频流或包散列 "+Path.GetFileName(path));
        var byStream=packets.OrderBy(p=>p.GetProperty("stream_index").GetInt32());
        string identity=streams.GetRawText()+"\n"+string.Join('\n',byStream.Select(p=>p.GetRawText()));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }
    private static (string[] Rows,int Playable) TextIndex(string root){
        var lines=DataJson.ReadLines<DialogueLine>(Path.Combine(root,"文本","台词与原语音.jsonl")).ToArray();
        var rows=lines.Select(line=>JsonSerializer.Serialize(new{
            line.Id,line.SourceScript,line.SourceLine,line.ScriptOffset,line.Speaker,line.Original,line.Translation,line.ScriptVariants,
            line.NativeSection,line.NativeSectionEvidence,line.NativePageAudioEvents,line.VoiceCall,line.VoiceStatus,
            line.PatchOnly,line.PatchReadings,line.PsbReference,line.PatchSuggestion,
            line.IndexedVoiceEntries,voicePaths=line.VoicePaths.Select(p=>Path.GetRelativePath(root,p)),
        },DataJson.LineOptions)).Order(StringComparer.Ordinal).ToArray();
        return (rows,lines.Count(line=>line.VoicePaths.Count>0));
    }

    private static object CheckLocalization(MainWindow window,string project,string reference){
        var fileProof=new Dictionary<string,string>();
        foreach(string name in new[]{"逐句对照.txt","待核对文本.txt"}){
            string actual=Path.Combine(project,"整理结果","汉化版文本",name), expected=Path.Combine(reference,"整理结果","汉化版文本",name);
            if(File.Exists(actual)!=File.Exists(expected))throw new InvalidDataException("窗口汉化视图与命令行的输出范围不同 "+name);
            if(!File.Exists(actual))continue;
            string hash=SafeFiles.HashFile(actual);
            if(hash!=SafeFiles.HashFile(expected))throw new InvalidDataException("汉化版文本散列不一致 "+name);
            fileProof.Add(name,hash);
        }
        var session=window.CurrentSession??throw new InvalidDataException("窗口缺少结果工程");
        var patch=(Button)window.FindName("PatchFilterButton");
        bool wantsPatch=session.Lines.Any(l=>l.HasPatchText);
        if((patch.Visibility==Visibility.Visible)!=wantsPatch)throw new InvalidDataException("汉化页签与已保存的文案范围不一致");
        int compared=0,pending=0,structural=0;
        if(wantsPatch){
            patch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var story=(ListBox)window.FindName("StoryList");
            var items=story.Items.Cast<DialogueLine>().ToArray();
            compared=items.Count(l=>!l.PatchOnly && l.PatchReadings is {Count:>0});
            pending=items.Count(l=>l.PatchOnly);
            if(compared!=session.Lines.Count(l=>!l.PatchOnly && l.PatchReadings is {Count:>0}) ||
               pending!=session.Lines.Count(l=>l.PatchOnly))throw new InvalidDataException("汉化页签的已确认和待核范围不一致");
            var verified=items.Where(l=>!l.PatchOnly && l.PatchReadings is {Count:>0}).ToArray();
            var structuralRows=verified.Where(l=>l.PatchReadings!.Any(r=>r.Evidence.StartsWith(KagStructuralAlignment.EvidencePrefix,StringComparison.Ordinal))).ToArray();
            structural=structuralRows.Length;
            foreach(var item in verified.Take(1).Concat(structuralRows.Take(1)).Distinct()){
                story.SelectedItem=item;
                string preview=((TextBox)window.FindName("TextPreview")).Text;
                if(!preview.Contains(item.Original,StringComparison.Ordinal) || item.PatchReadings!.Any(r=>!preview.Contains(r.Text,StringComparison.Ordinal)))
                    throw new InvalidDataException("对应预览缺少原文或已验证译文");
            }
        }
        return new{compared,pending,structural,patchTab=wantsPatch,files=fileProof};
    }
}
