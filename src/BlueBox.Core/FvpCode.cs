using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal sealed class FvpCode
{
    internal readonly record struct Ins(int Offset,int Op,int V,string? Text=null);
    internal readonly List<Ins> Code=[];
    internal readonly Dictionary<int,(int Start,int End)> Functions=[];
    internal readonly HashSet<int> BranchTargets=[];
    internal readonly Dictionary<int,int> Positions=[];
    internal readonly HashSet<int> Literals=[];
    internal readonly List<string> Imports=[];
    internal int Entry;
    internal static readonly Encoding Japanese=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    internal static void Need(bool ok){if(!ok)throw new InvalidDataException("HCB 指令、地址或记录边界未通过核验");}

    internal FvpCode(byte[] b,CancellationToken token){
        int I(int i)=>BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i,4));
        int W(int i)=>BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i,2));
        Need(b.Length>=20);int end=I(0);Need(end>=5 && end<=b.Length-13);Entry=I(end);
        int p=end+11+b[end+10];Need(p<=b.Length-2);int count=W(p);p+=2;
        for(int i=0;i<count;i++){
            Need(p<=b.Length-2);int len=b[p+1];p+=2;Need(len>0 && p<=b.Length-len && b[p+len-1]==0);
            Imports.Add(Encoding.ASCII.GetString(b,p,len-1));p+=len;
        }
        int fn=-1,start=0;
        for(p=4;p<end;){
            if((Code.Count&16383)==0){token.ThrowIfCancellationRequested();Need(Code.Count<4000000);}
            int at=p,op=b[p++];int len=op switch{1 or 3 or 11 or 15 or 17 or 21 or 23=>2,2 or 6 or 7 or 10 or 13=>4,
                12 or 16 or 18 or 22 or 24=>1,4 or 5 or 8 or 9 or 20 or >=25 and <=39=>0,14=>-1,_=>-2};
            Need(len>=-1);int value=0;string? str=null;
            if(len<0){Need(p<end);len=b[p++];Need(len>0 && len<=end-p && b[p+len-1]==0);str=Japanese.GetString(b,p,len-1);Literals.Add(p);}
            else{Need(len<=end-p);value=len switch{1=>b[p],2=>W(p),4=>I(p),_=>0};}
            if(op==1){if(fn>=0)Functions.Add(fn,(start,Code.Count));fn=at;start=Code.Count;}
            Positions.Add(at,Code.Count);Code.Add(new(at,op,value,str));if(op is 6 or 7)BranchTargets.Add(value);
            if(op==3)Need(value<Imports.Count);p+=len;
        }
        Need(fn>=0);Functions.Add(fn,(start,Code.Count));Need(Functions.ContainsKey(Entry));
        Need(BranchTargets.All(Positions.ContainsKey) && Code.Where(x=>x.Op==2).All(x=>Functions.ContainsKey(x.V)));
    }
    internal bool Match(int i,params int[] ops){
        if(i<0||i+ops.Length>Code.Count)return false;
        for(int j=0;j<ops.Length;j++)if(Code[i+j].Op!=ops[j])return false;return true;
    }
    internal bool Sys(int i,string name)=>Code[i].Op==3 && Imports[Code[i].V]==name;
    internal IEnumerable<int> Body(int f){var (a,b)=Functions[f];return Enumerable.Range(a,b-a);}
    internal bool Reaches(int f,HashSet<int> targets,int depth){
        if(targets.Contains(f))return true;
        if(depth==0)return false;
        return Body(f).Where(i=>Code[i].Op==2).Select(i=>Code[i].V).Distinct().Any(v=>Reaches(v,targets,depth-1));
    }
    internal record Display(int TextGlobal,int VoiceGlobal,int Prepare,int Render);
    internal Dictionary<int,Display> Displays(){
        var sinks=new Dictionary<(int Text,int Voice),HashSet<int>>();
        foreach(var f in Functions.Keys){
            var printed=new HashSet<int>();var texts=new HashSet<int>();var voices=new HashSet<int>();
            foreach(int i in Body(f)){
                if(i<2||Code[i-1].Op!=15||Code[i-2].Op!=12)continue;
                if(Sys(i,"TextPrint"))printed.Add(Code[i-1].V);
                if(Sys(i,"HistorySet") && Code[i-2].V==1)texts.Add(Code[i-1].V);
                if(Sys(i,"HistorySet") && Code[i-2].V==2)voices.Add(Code[i-1].V);
            }
            foreach(int t in texts.Intersect(printed))foreach(int v in voices){if(!sinks.TryGetValue((t,v),out var set))sinks[(t,v)]=set=[];set.Add(f);}
        }
        var result=new Dictionary<int,Display>();
        foreach(var f in Functions.Keys){
            var (i,end)=Functions[f];if((Code[i].V&255)!=5 || end-i<7 || !Match(i+1,16,16,16,16,2))continue;
            if(!Enumerable.Range(0,4).All(j=>Code[i+1+j].V==250+j))continue;
            int prep=Code[i+5].V;
            foreach(var (vars,terminals) in sinks){
                if(!Body(prep).Any(j=>Match(j,15,16,26,21) && Code[j].V==vars.Text && Code[j+1].V==251 && Code[j+3].V==vars.Text))continue;
                int[] render=Body(f).Where(j=>j>i+5 && Code[j].Op==2 && Reaches(Code[j].V,terminals,2)).Select(j=>Code[j].V).Distinct().ToArray();
                if(render.Length==1)result[f]=new(vars.Text,vars.Voice,prep,render[0]);
            }
        }
        return result;
    }
    // Accept an argument write only when all returning paths execute it and there are no other writes.
    internal int VoiceArgument(int f,int slot){
        var (start,end)=Functions[f];var writes=Body(f).Where(i=>Code[i].Op==21 && Code[i].V==slot).ToArray();
        if(writes.Length!=1 || writes[0]<=start || Code[writes[0]-1].Op!=16)return -1;
        int argc=Code[start].V&255,arg=Code[writes[0]-1].V-(255-argc);
        if(arg<0||arg>=argc)return -1;
        var seen=new HashSet<int>();var pending=new Stack<int>();pending.Push(start+1);
        while(pending.TryPop(out int i)){
            if(i==writes[0]-1 || !seen.Add(i))continue;
            if(i<=start || i>=end || Code[i].Op is 4 or 5 || i==writes[0])return -1;
            if(Code[i].Op is 6 or 7)pending.Push(Positions[Code[i].V]);
            if(Code[i].Op!=6)pending.Push(i+1);
        }
        return arg;
    }
    internal int? ConstantArgument(int call,int slot,int argc){
        int j=call-1;int? result=null;
        for(int k=argc-1;k>=0;k--){
            bool neg=j>=0 && Code[j].Op==25;if(neg)j--;
            if(j<0 || Code[j].Op is not (8 or 9 or 10 or 11 or 12) || BranchTargets.Contains(Code[j+1].Offset))return null;
            int value=Code[j].Op switch{10=>Code[j].V,11=>(short)Code[j].V,12=>(sbyte)Code[j].V,_=>0};
            if(k==slot && Code[j].Op>=10)result=neg?-value:value;j--;
        }
        return result;
    }
    internal int VoiceDigits(Display display){
        foreach(int i in Body(display.Prepare)){
            // The history voice number is adjusted at playback and passed to the pathname builder.
            if(!Match(i,15,15,2,20,26,15,2) || Code[i].V!=display.VoiceGlobal)continue;
            int loader=Code[i+6].V;
            foreach(var j in Body(loader)){
                if(!Match(j,14,22,16,16,12,3,20,26,22) || Code[j].Text?.TrimEnd('/','\\')!="voice" ||
                   Code[j+1].V!=Code[j+2].V || Code[j+1].V!=Code[j+8].V || Code[j+3].V!=253 || !Sys(j+5,"IntToText"))continue;
                if(Body(loader).Any(x=>x>j+8 && Match(x,16,3) && Code[x].V==Code[j+1].V && Sys(x+1,"AudioLoad"))
                    && Body(loader).Any(x=>Sys(x,"AudioPlay")))return Code[j+4].V;
            }
        }
        return 0;
    }
    internal bool BinaryPlaybackOffset(Display display){
        foreach(int j in Body(display.Prepare)){
            if(!Match(j,15,15,2,20,26,15,2) || Code[j].V!=display.VoiceGlobal)continue;
            int selector=Code[j+2].V;
            int[] ret=Body(selector).Where(i=>Code[i].Op==5).ToArray();
            if(ret.Length!=1)continue;
            int k=ret[0]-10;
            if(!Match(k,16,12,34,7,12,22,6,12,22,16,5))continue;
            if(Code[k+4].V==1 && Code[k+7].V==0 && Code[k+3].V==Code[k+7].Offset &&
                Code[k+6].V==Code[k+9].Offset && Code[k+5].V==Code[k+8].V && Code[k+8].V==Code[k+9].V &&
                !BranchTargets.Contains(Code[k+10].Offset))return true;
        }
        return false;
    }
    internal HashSet<int> NameSetters(){
        var result=new HashSet<int>();
        foreach(int f in Functions.Keys){
            if((Code[Functions[f].Start].V&255)!=2)continue;
            foreach(int i in Body(f).Where(i=>Match(i,16,21) && Code[i].V==253)){
                int slot=Code[i+1].V;
                if(Body(f).Any(k=>k>i && Match(k,15,3) && Code[k].V==slot && Sys(k+1,"TextPrint")))result.Add(f);
            }
        }
        return result;
    }
    internal string Speaker(int call,HashSet<int> setters){
        int f=Forwarded(Code[call].V);var (s,e)=Functions[f];int argc=Code[s].V&255;
        if(argc<=0 || argc>12 || e-s>400 || !Body(f).Any(i=>Code[i].Op==2&&setters.Contains(Code[i].V)))return "";
        int j=call-1;var args=new int?[argc];
        for(int k=argc-1;k>=0;k--){
            bool neg=j>=0 && Code[j].Op==25;if(neg)j--;
            if(j<0 || Code[j].Op is not (8 or 9 or 10 or 11 or 12) || BranchTargets.Contains(Code[j+1].Offset))return "";
            args[k]=Code[j].Op switch{8=>int.MinValue,10=>Code[j].V,11=>(short)Code[j].V,12=>(sbyte)Code[j].V,_=>null};
            if(neg && args[k]!=int.MinValue)args[k]=-args[k];j--;
        }
        var seen=new HashSet<(int,string)>();var pending=new Stack<(int,string)>();pending.Push((s+1,""));
        var names=new HashSet<string>();
        while(pending.TryPop(out var state)){
            var (i,name)=state;if(!seen.Add(state))continue;
            if(i<=s || i>=e || seen.Count>1500)return "";
            if(Code[i].Op is 4 or 5){names.Add(name);continue;}
            if(Code[i].Op==2 && setters.Contains(Code[i].V))name=i>=2 && Code[i-2].Op==14 && Code[i-1].Op is 8 or 14?Code[i-2].Text!.Trim():"";
            if(Code[i].Op==6){pending.Push((Positions[Code[i].V],name));continue;}
            if(Code[i].Op==7){
                bool? truth=null;int k=i-1;
                if(Code[k].Op is 34 or 35){
                    bool neg=Code[k-1].Op==25;int v=neg?k-2:k-1;
                    if(v>s && Code[v].Op==12 && Code[v-1].Op==16){
                        int slot=Code[v-1].V-(255-argc);
                        if(slot>=0 && slot<argc && args[slot] is int value &&
                          !Body(f).Any(n=>Code[n].Op==22 && Code[n].V==Code[v-1].V)){
                            bool eq=value==(neg?-Code[v].V:Code[v].V);truth=Code[k].Op==34?eq:!eq;
                        }
                    }
                }
                if(truth!=true)pending.Push((Positions[Code[i].V],name));if(truth==false)continue;
            }
            pending.Push((i+1,name));
        }
        return names.Count==1?names.First():"";
    }
    internal int Forwarded(int f){
        var seen=new HashSet<int>();
        while(seen.Add(f)){
            var (s,e)=Functions[f];int n=Code[s].V&255;
            if(n>12 || e-s!=n+4 || !Match(s+n+1,2,4,4) ||
                !Enumerable.Range(0,n).All(k=>Code[s+k+1].Op==16 && Code[s+k+1].V==255-n+k))break;
            int target=Code[s+n+1].V;if((Code[Functions[target].Start].V&255)!=n)break;f=target;
        }
        return f;
    }
    internal readonly record struct Cue(int Argument,int Guard=-1,int Value=0,bool WhenEqual=true);
    internal Cue VoiceRule(int f,int slot){
        int plain=VoiceArgument(f,slot);if(plain>=0)return new(plain);
        var (start,end)=Functions[f];int argc=Code[start].V&255;
        var writes=Body(f).Where(i=>Code[i].Op==21 && Code[i].V==slot).ToArray();
        if(writes.Length!=2)return new(-1);int k=writes[0]-5;
        if(k<=start || k+9>=end || (Code[k+2].Op is not (34 or 35)) || !Match(k,16,12,Code[k+2].Op,7,8,21,6,16,21)
            || writes[1]!=k+8 || Code[k+3].V!=Code[k+7].Offset || Code[k+6].V!=Code[k+9].Offset)return new(-1);
        int arg=Code[k+7].V-(255-argc),guard=Code[k].V-(255-argc);
        if(arg<0||arg>=argc||guard<0||guard>=argc || Body(f).Any(j=>Code[j].Op==22 && (Code[j].V==Code[k].V || Code[j].V==Code[k+7].V)))return new(-1);
        var todo=new Stack<int>();todo.Push(start+1);var seen=new HashSet<int>();
        while(todo.TryPop(out int i)){
            if(i==k || !seen.Add(i))continue;
            if(i<=start||i>=end || i>k && i<k+9 || Code[i].Op is 4 or 5)return new(-1);
            if(Code[i].Op is 6 or 7)todo.Push(Positions[Code[i].V]);
            if(Code[i].Op!=6)todo.Push(i+1);
        }
        return new(arg,guard,Code[k+1].V,Code[k+2].Op==35);
    }
}
