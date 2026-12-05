namespace BlueBox.Core;

// Follow parameter-only calls inside the same basic block. An unknown callee is a barrier.
internal sealed class FvpCueTrace(FvpCode vm,HashSet<int> displays)
{
    private readonly Dictionary<(int,int),FvpCode.Cue> rules=[];
    private readonly Dictionary<(int,int),bool> preserves=[];
    private readonly Dictionary<int,bool> threads=[];
    private readonly Dictionary<(int,int),bool> barriers=[];
    internal record Result(int Call,int Number,int Intervening,bool Confirmed,string Reason);

    internal Result? Before(int text,int scene,int slot){
        var code=vm.Code;int cursor=text,skipped=0;string reason="";
        while(cursor>vm.Functions[scene].Start+1 && skipped<=3){
            if(vm.BranchTargets.Contains(code[cursor].Offset) || code[cursor-1].Op!=2)return null;
            int call=cursor-1,f=vm.Forwarded(code[call].V),argc=code[vm.Functions[f].Start].V&255;
            if(!rules.TryGetValue((f,slot),out var rule))rules[(f,slot)]=rule=vm.VoiceRule(f,slot);
            if(rule.Argument>=0){
                if(rule.Guard>=0 && !(vm.ConstantArgument(call,rule.Guard,argc) is int v && (v==rule.Value)==rule.WhenEqual))return null;
                return vm.ConstantArgument(call,rule.Argument,argc) is int n && n>0?new(call,n,skipped,reason.Length==0,reason):null;
            }
            if(skipped==3 || argc>32)return null;
            int first=call;
            for(int i=0;i<argc;i++){
                if(first<=vm.Functions[scene].Start+1 || vm.BranchTargets.Contains(code[first].Offset))return null;
                --first;if(code[first].Op==25){
                    if(vm.BranchTargets.Contains(code[first].Offset) || --first<=vm.Functions[scene].Start)return null;
                }
                if(code[first].Op is not (8 or 9 or 10 or 11 or 12 or 13 or 14))return null;
            }
            if(!preserves.TryGetValue((f,slot),out bool safe))preserves[(f,slot)]=safe=VisualCall(f,slot);
            if(!safe){
                if(!barriers.TryGetValue((f,slot),out bool barrier))barriers[(f,slot)]=barrier=MayReplaceCue(f,slot);
                if(barrier)return null;
                reason="中间调用包含显示、回看或线程操作；尚未核实该分支的实际路径";
            }
            cursor=first;skipped++;
        }
        return null;
    }
    private bool MayReplaceCue(int f,int slot){
        var pending=new Stack<int>();var seen=new HashSet<int>();pending.Push(f);
        while(pending.TryPop(out int target)){
            if(!seen.Add(target))continue;
            if(displays.Contains(target)||seen.Count>256)return true;
            foreach(int j in vm.Body(target)){
                var op=vm.Code[j];
                if(op.Op is 21 or 23 && op.V==slot || vm.Sys(j,"Load"))return true;
                if(op.Op==2)pending.Push(op.V);
            }
        }
        return false;
    }
    private bool VisualCall(int f,int slot){
        var seen=new HashSet<int>();var queue=new Stack<int>();queue.Push(f);
        while(queue.TryPop(out int target)){
            if(!seen.Add(target))continue;
            if(displays.Contains(target)||seen.Count>256)return false;
            var (start,end)=vm.Functions[target];
            foreach(int i in vm.Body(target)){
                var ins=vm.Code[i];
                if(ins.Op is 6 or 7 && (vm.Positions[ins.V]<=start || vm.Positions[ins.V]>=end))return false;
                if(ins.Op is 21 or 23 && ins.V==slot)return false;
                if(ins.Op==2)queue.Push(ins.V);
                if(ins.Op!=3)continue;
                string name=vm.Imports[ins.V];
                if(name=="ThreadNext"){
                    if(!threads.TryGetValue(slot,out bool ok))threads[slot]=ok=NoScheduledVoiceWrite(slot);
                    if(!ok)return false;
                }else if(!VisualImports.Contains(name))return false;
            }
        }
        return true;
    }
    private bool NoScheduledVoiceWrite(int slot){
        var pending=new Stack<int>();var seen=new HashSet<int>();
        for(int i=0;i<vm.Code.Count;i++){
            if(!vm.Sys(i,"ThreadStart"))continue;
            if(i==0 || vm.Code[i-1].Op!=10 || vm.BranchTargets.Contains(vm.Code[i].Offset) || !vm.Functions.ContainsKey(vm.Code[i-1].V))return false;
            pending.Push(vm.Code[i-1].V);
        }
        while(pending.TryPop(out int f)){
            if(!seen.Add(f))continue;
            var (start,end)=vm.Functions[f];
            foreach(int i in vm.Body(f)){
                var x=vm.Code[i];
                if(x.Op is 21 or 23 && x.V==slot)return false;
                if(x.Op is 6 or 7 && (vm.Positions[x.V]<=start||vm.Positions[x.V]>=end))return false;
                if(x.Op==2)pending.Push(x.V);
            }
        }
        return true;
    }
    private static readonly HashSet<string> VisualImports=["GraphLoad","GraphRGB","MotionAlpha","MotionAlphaTest",
        "MotionMoveS2","MotionMoveS2Test","PartsAssign","PartsLoad","PartsMotion","PartsMotionTest","PartsSelect",
        "PrimGroupIn","PrimGroupOut","PrimSetAlpha","PrimSetBlend","PrimSetDraw","PrimSetNull","PrimSetOP",
        "PrimSetRS","PrimSetSprt","PrimSetXY","PrimSetZ"];
}