using System.Buffers.Binary;

namespace BlueBox.Core;

public sealed record ReaderTrial(string Source,string Reader,string Result,string Reason,string Detail,string NextCheck)
{
    public string Selection { get; init; } = "";
}

internal static class BatchProbe
{
    private static readonly byte[] Xp3 = [0x58,0x50,0x33,0x0d,0x0a,0x20,0x0a,0x1a,0x8b,0x67,0x01];
    private static bool BankLayout(byte[] head,long length,int width,int minimumSize)
    {
        if(head.Length<16)return false;
        uint count=BinaryPrimitives.ReadUInt32LittleEndian(head);
        uint size=BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
        uint offset=BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8));
        return count is >0 and <=200000 && offset==4L+count*width && size>=minimumSize && offset+(long)size<=length;
    }

    internal static bool Inspect(ScanInventory scan,ScanFile file,byte[] head,bool unknownFallback=false,
        bool plannedOnly=false,FormatFinding? siglusBank=null,string? siglusRoot=null)
    {
        var data=head.AsSpan();
        bool boxedXp3=file.Extension==".xp3" && Xp3VirtualBoxPackage.MatchesHeader(data,file.Length);
        string shape=data.StartsWith("BURIKO ARC20"u8)?"bgi20":data.StartsWith("PackFile    "u8)?"bgi1":
            data.StartsWith(Xp3)||boxedXp3?"xp3":data.StartsWith("PACK"u8)?"pack":"";
        bool namedBank=file.Extension is ".nwk" or ".ovk";
        bool knownShape=shape.Length>0 || namedBank;
        bool bankFallback=file.Extension is ".pak" or ".arc" or ".dat" or ".bin" or ".pkd" or ".xp3";
        string? explicitChoice=null;
        if(plannedOnly){
            if(!knownShape && !bankFallback)return false;
            explicitChoice=scan.ChooseReader?.Invoke(file.Path,head);
            if(explicitChoice==null)return false;
        }else if(unknownFallback ? knownShape || !bankFallback : !knownShape)return false;

        string source=Path.GetRelativePath(scan.Selected,file.Path);
        if(explicitChoice=="skip"){
            scan.Report.ReaderTrials.Add(new(source,"skip","skipped","plan-skipped","读取器计划跳过此来源。","")
                {Selection="显式试读计划"});
            return true;
        }

        var candidates=new List<string>();
        if(explicitChoice!=null)candidates.Add(explicitChoice);
        else if(shape.Length>0){
            candidates.AddRange(ArchiveSignatureHints.Candidates(head).Select(h=>h.Reader).Where(s=>s.Length>0).Distinct());
            string builtin=shape=="pack"?"advdx":shape;
            if(!candidates.Contains(builtin))candidates.Add(builtin);
        }else{
            shape="bank";
            if(namedBank)candidates.Add(file.Extension[1..]);
            if(file.Extension!=".ovk" && BankLayout(head,file.Length,16,IndexedAudioAndPack.OvkPrefix))candidates.Add("ovk");
            if(file.Extension!=".nwk" && BankLayout(head,file.Length,12,IndexedAudioAndPack.NwkPrefix))candidates.Add("nwk");
        }
        if(candidates.Count==0)return false;
        string origin=explicitChoice!=null?"显式试读计划":"本地规则复核";
        string? warning=null;
        foreach(string reader in candidates){
            int before=scan.Findings.Count;
            try{
                switch(reader){
                case "bgi1": case "bgi20":
                    if(reader!=shape)throw new InvalidDataException("BGI 完整包头与目录版本不匹配。");
                    BurikoArchive.Inspect(scan,file,head);break;
                case "xp3":
                    if(!data.StartsWith(Xp3) && !boxedXp3)throw new InvalidDataException("XP3 完整文件头不匹配。");
                    FormatProbes.ProbeContainer(scan,file,"kirikiri",boxedXp3?"XP3 (Enigma Virtual Box 外置)":"XP3",0);break;
                case "ovk" when siglusRoot!=null:
                    scan.Findings.Add(siglusBank??IndexedAudioAndPack.Probe(scan,file,head,reader,
                        engine:SiglusGame.Id,format:SiglusGame.Ovk,recognitionRoot:siglusRoot));break;
                case "advdx": case "ovk": case "nwk":
                    scan.Findings.Add(IndexedAudioAndPack.Probe(scan,file,head,reader,allowSparseBank:explicitChoice!=null));break;
                default:throw new InvalidDataException("没有选择已安装的读取器。");
                }
                var findings=scan.Findings.Skip(before).ToArray();
                var finding=findings.FirstOrDefault(f=>f.NativeReadable) ?? findings.FirstOrDefault()
                    ?? throw new InvalidDataException("读取器没有返回结构证据。");
                string detail=finding.Warning.Length>0?finding.Warning:finding.Description;
                bool directoryOnly=finding.Coverage is {DirectoryReadable:true,VerifiedContent:0};
                string result=directoryOnly?"directory-only":finding.NativeReadable?
                    (finding.Coverage?.VerifiedContent>0?"payload-sampled":"directory-read"):"candidate";
                scan.Report.ReaderTrials.Add(new(source,reader,result,directoryOnly?"payload-unverified":finding.NativeReadable?"accepted":"directory-unverified",
                    detail,finding.Coverage?.NeedsXp3CoExtraction == true ? PackageCoverage.ProtectedXp3Hint :
                    directoryOnly?"核对主体条目的内容与分段":"逐项读取并验证实际载荷"){Selection=origin});
                if(finding.NativeReadable || directoryOnly || finding.Coverage!=null)return true;
                warning=detail;
            }catch(Exception ex) when(ex is IOException or InvalidDataException or ArgumentException or OverflowException){
                warning=ex.Message;
                string reason=warning.Contains("预算")?"budget":warning.Contains("Vorbis")?"payload-signature":"directory-invalid";
                scan.Report.ReaderTrials.Add(new(source,reader,"candidate",reason,warning,"核对格式及条目范围，继续其他可用读取器"){Selection=origin});
            }
        }
        if(!unknownFallback && !scan.Findings.Any(f=>ReferenceEquals(f.File,file))){
            scan.Findings.Add(new(){File=file,EngineId=namedBank?"reallive-voice":shape=="pack"&&file.Extension==".pkd"?"advdx":"unknown",
                Role="archive",Format=(ArchiveSignatureHints.Find(head)??candidates[0])+" 候选",Description="读取方式待验证",Warning=warning??""});
            return true;
        }
        return false;
    }
}
