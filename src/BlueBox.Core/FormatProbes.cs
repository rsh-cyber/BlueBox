using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class FormatProbes
{
    internal const string EncryptedKifReader = "KIF/Blowfish";
    private static uint U32(ReadOnlySpan<byte> data,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at,4));
    public static void Inspect(ScanInventory scan,ScanFile file,byte[] head)
    {
        var data=head.AsSpan();
        void Add(string engine,string format,string role,bool strong,string description,long entries=0,bool native=false,string warning="") =>
            scan.Findings.Add(new(){File=file,EngineId=engine,Format=format,Role=role,Strong=strong,Description=description,Entries=entries,NativeReadable=native,Warning=warning});
        if(scan.ChooseReader!=null && BatchProbe.Inspect(scan,file,head,plannedOnly:true))return;
        if(KineticArchive.LooksLike(head,file.Length)){
            try{
                var block=scan.Read(file,4,RealLiveBinary.I(head,0)-4);
                var directory=KineticArchive.Directory(block,file.Length);
                Add("kinetic","Kinetic PAK v10","archive",true,"基础目录、前缀表及所有条目边界已验证",directory.Count,true);
            }catch(Exception ex) when(ex is InvalidDataException or DecoderFallbackException or OverflowException){
                Add("kinetic","Kinetic PAK 候选","archive",false,"分块头匹配，基础目录未验证",warning:ex.Message);
            }
            return;
        }
        if(FvpArchive.Inspect(scan,file,head))return;
        if(ValkyriaArchive.Inspect(scan,file,head) || MpegProgramStream.Inspect(scan,file,head) || CatalogArchives.Inspect(scan,file,head))return;
        if(BatchProbe.Inspect(scan,file,head))return;
        if(SystemNnn.Inspect(scan,file,head))return;
        if(data.Length>=12&&data[..4].SequenceEqual("PAC "u8))
        {
            var count=U32(data,8);
            if(count>200000||8L*1024*1024<count*40L||scan.Report.HeaderBytesRead+count*40L>32L*1024*1024)
            {Add("softpal","PAC","archive",false,"PAC 文件头；目录验证达到本次预算",count,warning:"PAC 目录尚未完整验证");return;}
            try {var pac=new SoftpalPac(file.Path);scan.Report.HeaderBytesRead+=count*40L;
                Add("softpal","PAC","archive",true,"PAC 索引结构已验证",pac.Entries.Count,true);}
            catch(InvalidDataException ex){Add("softpal","PAC","archive",false,"PAC 标识，目录结构未通过验证",count,warning:ex.Message);}
        }
        else if(data.Length>=8&&(data[..4].SequenceEqual("EENC"u8)||data[..4].SequenceEqual("EENZ"u8)))
            Add("bruns",Encoding.ASCII.GetString(data[..4]),"resource",true,"Bruns 外层资源标识",1,true);
        else if(data.Length>=4&&U32(data,0)==0xAC9898B0)
            Add("bruns","UM3","audio",true,"UM3 变换头标识",1,true);
        else if(data.Length>=12 && (data.StartsWith("PK\x03\x04"u8) || (data[0]==0x78 && (data[0]*256+data[1])%31==0)))
            Add("unknown","ZIP / zlib 候选","resource",false,"通用容器或压缩头，可试解并检查媒体结构");
        else if(data.Length>=16&&data[..4].SequenceEqual("YPF\0"u8))
            ProbeContainer(scan,file,"yuris","YPF",0);
        else if(file.Extension==".ypf" && YpfArchive.IsMpegPack(head))
            Add("yuris","MPEG-PS","media",false,".ypf 文件包含 MPEG-PS 影音流",1);
        else if(data.Length>=8&&data[..4].SequenceEqual("KIF\0"u8))
        {
            long count=U32(data,4),tableEnd=8+count*72;
            if(count>1000000||tableEnd>file.Length)
            {Add("catsystem2","KIF","archive",false,"KIF 标识，索引尺寸需确认",count,warning:"KIF 索引尺寸不符合当前布局");return;}
            var first=count>0?scan.Read(file,8,72):[];
            if (CatSystemArchive.IsEncrypted(first))
            {
                var result = CatSystemArchive.InspectEncrypted(file.Path, scan.RootFor(file.Directory), scan.Token);
                scan.Findings.Add(new()
                {
                    File = file, EngineId = "catsystem2", Format = "KIF", Role = "archive", Strong = true,
                    ReaderKey = EncryptedKifReader, Entries = result.Entries, NativeReadable = result.Entries > 0,
                    Description = result.Entries > 0 ? "KIF 加密目录范围已核验，已识别的载荷类型与还原名称一致" : "KIF 文件头与密钥条目已识别",
                    Warning = result.Warning
                });
                return;
            }
            var warning="";
            if(count>0)
            {
                var last=scan.Read(file,8+(count-1)*72,72);
                if(last.Length==72&&(long)U32(last,64)+U32(last,68)>file.Length)
                    warning="KIF 目录字段可能经过变换，需对应版本适配";
            }
            bool readable=count is >0 and <=200000 && first.Length==72 && U32(first,64)>=tableEnd && (long)U32(first,64)+U32(first,68)<=file.Length && warning.Length==0;
            Add("catsystem2","KIF","archive",true,"KIF 文件头与索引范围已识别",count,native:readable,warning:warning);
        }
        else if(data.Length>=12&&data[..4].SequenceEqual("HG-3"u8))
            Add("catsystem2","HG-3","image",true,"HG-3 图像文件头");
        else if(data.Length>=12&&data[..4].SequenceEqual("HG-2"u8))
            Add("catsystem2","HG-2","image",true,"HG-2 图像文件头");
        else if(data.Length>=8&&data[..8].SequenceEqual("CatScene"u8))
            Add("catsystem2","CatScene","script",true,"CatScene 剧本文件头");
        else if(data.Length>=32&&data[..4].SequenceEqual("PACL"u8))
        {
            long count=U32(data,16),tableEnd=32+count*32;
            if(count>1000000||tableEnd>file.Length)
            {Add("avg32","PACL","archive",false,"PACL 标识，索引尺寸需确认",count,warning:"PACL 索引范围未通过检查");return;}
            var warning="";
            if(count>0)
            {
                var last=scan.Read(file,32+(count-1)*32,32);
                if(last.Length==32)
                {
                    var end=(long)U32(last,16)+U32(last,20);
                    if(end>file.Length)warning="PACL 尾项按当前布局超出文件 "+(end-file.Length)+" 字节，需专用解析器确认";
                }
            }
            var first=count>0?scan.Read(file,32,32):[];
            var tail=count>0?scan.Read(file,32+(count-1)*32,32):[];
            bool readable=count is >0 and <=200000 && first.Length==32 && tail.Length==32 && U32(first,16)>=tableEnd && U32(tail,16)>=tableEnd &&
                (long)U32(first,16)+U32(first,20)<=file.Length+(count==1?2:0) && (long)U32(tail,16)+U32(tail,20)<=file.Length+2;
            Add("avg32","PACL","archive",true,"PACL 剧本/资源包文件头",count,native:readable,warning:warning);
        }
        else if(data.Length>=32&&(data[..5].SequenceEqual("PDT10"u8)||data[..5].SequenceEqual("PDT11"u8)))
        {
            var width=U32(data,12);var height=U32(data,16);
            if(width>0&&height>0&&width<=32768&&height<=32768)
                Add("avg32",Encoding.ASCII.GetString(data[..5]),"image",true,"PDT 图像文件头与尺寸");
        }
        else if(data.Length>=40&&(data[..4].SequenceEqual("GE \0"u8)||data[..4].SequenceEqual("PGD3"u8)))
            Add("softpal",data[..4].SequenceEqual("PGD3"u8)?"PGD3":"GE-PGD","image",true,"Softpal 图像标识");
        else if(file.Extension==".scn" && data.Length>=40 && data.StartsWith("PSB\0"u8) && BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) is 2 or 3)
            Add("","PSB/SCN","scenario",true,"散装 PSB 场景脚本候选");
        else if(RpaArchive.HasSignature(data))
            ProbeContainer(scan,file,"renpy","RPA",0);
        else if(data.Length>=8 && data[..7].SequenceEqual("RGSSAD\0"u8))
            ProbeContainer(scan,file,"rgss","RGSSAD",0);
        else if(file.Extension is ".sar" or ".nsa" or ".ns2")
            ProbeContainer(scan,file,"nscripter",file.Extension[1..].ToUpperInvariant(),0);
        else if(file.Extension==".odn"&&file.Name.StartsWith("data",StringComparison.OrdinalIgnoreCase))
            Add("valkyria","ODN 布局","resource",false,"data*.odn 命名与资源目录线索；尚未验证内部格式");
        else if(data.Length>=12&&data[..4].SequenceEqual("RIFF"u8)&&data.Slice(8,4).SequenceEqual("WAVE"u8))
            Add("","WAV","audio",true,"RIFF/WAVE 媒体文件头");
        else if(data.Length>=4&&data[..4].SequenceEqual("OggS"u8))
            Add("","Ogg","audio",true,"Ogg 媒体文件头");
        else if(data.Length>=8&&data[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
            Add("","PNG","image",true,"PNG 文件头");
        else if(BatchProbe.Inspect(scan,file,head,unknownFallback:true))return;
        else if(file.Length>=32 && file.Extension is not (".dll" or ".cab") && !AssetKinds.IsVideo(file.Name) &&
                ArchiveSignatureHints.Find(data) is string hint)
            Add("unknown",hint+"（签名候选）","resource",false,"与格式清单中的归档主签名相符。目录和载荷待验证");
    }
    internal static void ProbeContainer(ScanInventory scan,ScanFile file,string engine,string format,long origin)
    {
        if(engine=="kirikiri"){
            var info=Xp3Archive.Inspect(file.Path,origin,scan.Xp3Profiles,scan.Token);
            bool temporary=PackageCoverage.IsTemporaryWorker(file.Name) && info.ContentEntries==0;
            var coverage=new PackageCoverage{
                Format=format,PeripheralKind=file.PeripheralKind,
                Temporary=temporary,DirectoryReadable=info.DirectoryEntries>0 || info.PlaceholderEntries>0 || info.RejectedEntries>0 || info.HasNameMap,
                DirectoryEntries=info.DirectoryEntries,ContentEntries=info.ContentEntries,HasNameMap=info.HasNameMap,
                MappedEntries=info.MappedEntries,RejectedEntries=info.RejectedEntries,PlaceholderEntries=info.PlaceholderEntries,
                Sampled=info.Sampled,Verified=info.Verified,VerifiedContent=info.VerifiedContent,
                DeferredContentSamples=info.DeferredContentSamples,Xp3Protection=info.Protection
            };
            scan.Findings.Add(new(){File=file,EngineId=engine,Format=format,Role="archive",Coverage=coverage,Strong=!temporary,
                NativeReadable=!temporary && info.VerifiedContent>0,Entries=temporary?0:info.DirectoryEntries,EmbeddedOffset=info.ArchiveOrigin,
                Description=temporary?"临时工作包，单独记录":coverage.NeedsXp3CoExtraction?PackageCoverage.ProtectedXp3Hint:
                    coverage.DirectoryReadable?"XP3 目录与内容抽验已记录":"封包头匹配，XP3 目录未通过检查",
                Warning=info.Warning});
            return;
        }
        int count=0;string warning;
        PackageCoverage? nsCoverage=null;
        try{
            if(engine=="nscripter")
                (count,warning,nsCoverage)=NscripterArchive.Probe(file.Path,scan.Token);
            else (count,warning)=engine switch {
                "rgss"=>RgssArchive.Probe(file.Path,scan.Token),
                "renpy"=>RpaArchive.Probe(file.Path,scan.Token),
                _=>YpfArchive.Probe(file.Path,scan.Token)
            };
        }catch(Exception ex) when(ex is IOException or InvalidDataException or ArgumentException or OverflowException or NotSupportedException or UnauthorizedAccessException){warning=ex.Message;}
        if(engine=="nscripter" && nsCoverage==null)
        {
            file.NscripterDirectoryIssue = warning;
            return;
        }
        scan.Findings.Add(new(){File=file,EngineId=engine,Format=format,Role="archive",Strong=true,EmbeddedOffset=origin,
            NativeReadable=count>0,Entries=nsCoverage?.DirectoryEntries??count,Coverage=nsCoverage,
            Description=count>0?"已检查归档索引及当前读取器支持的结构":nsCoverage!=null?
                "NScripter 目录已读，条目声明均未通过当前读取器检查":"发现归档签名，当前变体未通过读取检查",Warning=warning});
    }
    public static void InspectOverlay(ScanInventory scan,ScanFile file,byte[] bytes,long origin)
    {
        if(bytes.AsSpan().StartsWith(LegacyArchives.FusionSignature) || bytes.AsSpan().StartsWith("DPMX"u8))
        {
            CatalogArchives.Inspect(scan,file,bytes);
            return;
        }
        // XP3 retains its existing aligned overlay probe. VFF has its own PE/footer locator.
        for(var at=0;at<=Math.Min(bytes.Length-12,512);at+=4)
        {
            var span=bytes.AsSpan(at);
            if(span.Length>=11&&span[..11].SequenceEqual(new byte[]{0x58,0x50,0x33,0x0D,0x0A,0x20,0x0A,0x1A,0x8B,0x67,0x01}))
            {
                ProbeContainer(scan,file,"kirikiri","XP3 (PE 附带)",origin+at);return;
            }
        }
        if(bytes.Length>0)CatalogArchives.InspectLiveMakerOverlay(scan,file);
    }
}
