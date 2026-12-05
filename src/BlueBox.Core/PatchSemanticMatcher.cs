using Microsoft.ML.OnnxRuntime;

namespace BlueBox.Core;

public sealed record PatchOriginalCandidate(string Id,string Script,int Line,string Speaker,string Text,double Cosine);
public sealed class PatchSemanticReport
{
    internal const string RulesOnlyState = "仅规则对照";
    public string Model {get;init;}="multilingual-e5-small / ONNX INT8 CPU";
    public string State {get;set;}="无符合条件的待核段落";
    public int Windows {get;set;}
    public int EvaluatedPatchLines {get;set;}
    public int Suggestions {get;set;}
}

internal sealed class PatchSemanticMatcher(PatchSemanticReport report,IProgress<WorkProgress>? progress,
    bool enableSemantic=true) : IDisposable
{
    private sealed record Window(DialogueLine[] Originals,DialogueLine[] Translations);
    private const int MaxGap=32;
    private const float MinimumSimilarity=0.86f, MinimumSingleCandidateSimilarity=0.90f, MinimumMargin=0.035f;
    private E5Encoder? encoder;
    private bool unavailable;

    internal void Suggest(List<DialogueLine> original,List<DialogueLine> patch,List<(DialogueLine,DialogueLine,string)> fixedPairs,CancellationToken token){
        if(!enableSemantic || unavailable || fixedPairs.Count<2 || fixedPairs.Count==patch.Count || fixedPairs.Count==original.Count)return;
        var left=original.Select((row,i)=>(row,i)).ToDictionary(x=>x.row,x=>x.i);
        var right=patch.Select((row,i)=>(row,i)).ToDictionary(x=>x.row,x=>x.i);
        var anchors=fixedPairs.Select(p=>(Left:left[p.Item1],Right:right[p.Item2])).OrderBy(p=>p.Left).ToArray();
        if(anchors.Zip(anchors.Skip(1)).Any(p=>p.First.Right>=p.Second.Right))return;
        var windows=new List<Window>();
        for(int i=1;i<anchors.Length;i++){
            var start=anchors[i-1];var end=anchors[i];
            int n=end.Left-start.Left-1,m=end.Right-start.Right-1;
            if(n is <1 or >MaxGap || m is <1 or >MaxGap)continue;
            var originals=original.GetRange(start.Left+1,n).Where(Eligible).ToArray();
            var translations=patch.GetRange(start.Right+1,m).Where(Eligible).ToArray();
            if(originals.Length>0 && translations.Length>0)windows.Add(new(originals,translations));
        }
        if(windows.Count==0)return;
        token.ThrowIfCancellationRequested();
        try{
            progress?.Report(new(){Stage="检索待核汉化台词",Message=patch[0].SourceScript,Current=report.Suggestions});
            encoder??=new E5Encoder();
            foreach(var block in windows.Chunk(12)){
                var texts=block.SelectMany(w=>w.Originals.Concat(w.Translations)).Select(l=>l.Original);
                var vectors=encoder.Encode(texts,token);
                foreach(var window in block){
                    token.ThrowIfCancellationRequested();
                    Rank(window,vectors);
                    report.Windows++;report.EvaluatedPatchLines+=window.Translations.Length;
                }
            }
            report.State="本机 CPU 已检索";
        }catch(Exception ex) when(ex is IOException or InvalidDataException or OnnxRuntimeException or
            DllNotFoundException or TypeInitializationException or BadImageFormatException or NotSupportedException){
            unavailable=true;report.State="模型未完成，本次其余段落沿用规则："+ex.GetBaseException().Message;
        }
    }
    private static bool Eligible(DialogueLine line)=>line.VoiceName.Length==0 && line.Original.Length<=512 &&
        line.Original.Count(char.IsLetterOrDigit)>=6 && line.Original.Distinct().Take(4).Count()==4;

    private void Rank(Window window,Dictionary<string,float[]> vectors){
        var original=window.Originals;var patch=window.Translations;
        var scores=new float[patch.Length,original.Length];
        for(int i=0;i<patch.Length;i++)for(int j=0;j<original.Length;j++){
            var a=patch[i];var b=original[j];
            scores[i,j]=a.Kind==b.Kind && string.Equals(a.Speaker,b.Speaker,StringComparison.OrdinalIgnoreCase)
                ? System.Numerics.Tensors.TensorPrimitives.Dot<float>(vectors[a.Original],vectors[b.Original]) : -1f;
        }
        var proposals=new List<(int Patch,int Original,float Score)>();
        for(int i=0;i<patch.Length;i++){
            var (best,value,margin,hasAlternative)=Best(original.Length,j=>scores[i,j]);
            if(value<MinimumSimilarity || margin<MinimumMargin)continue;
            var inverse=Best(patch.Length,j=>scores[j,best]);
            if(inverse.Index!=i || inverse.Margin<MinimumMargin)continue;
            if((!hasAlternative || !inverse.HasAlternative) && value<MinimumSingleCandidateSimilarity)continue;
            proposals.Add((i,best,value));
        }
        foreach(var p in proposals){
            if(proposals.Any(q=>(p.Patch-q.Patch)*(p.Original-q.Original)<0))continue;
            var source=original[p.Original];
            patch[p.Patch].PatchSuggestion=new(source.Id,source.SourceScript,source.SourceLine,source.Speaker,
                source.Original,Math.Round((double)p.Score,4));
            report.Suggestions++;
        }
    }
    private static (int Index,float Score,float Margin,bool HasAlternative) Best(int count,Func<int,float> score){
        int index=-1;float top=-1f,runnerUp=-1f;
        for(int i=0;i<count;i++){
            float value=score(i);
            if(value>top){runnerUp=top;top=value;index=i;}
            else runnerUp=Math.Max(runnerUp,value);
        }
        return(index,top,top-runnerUp,runnerUp>-1f);
    }
    public void Dispose()=>encoder?.Dispose();
}
