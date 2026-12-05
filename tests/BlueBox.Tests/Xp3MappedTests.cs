using System.IO;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;

internal static class Xp3MappedTests
{
    private sealed record FileSpec(string StoredName,string MappedName,byte[] Bytes,uint MapHashDelta=0,byte[]? StoredBytes=null);
    private static uint Sum(byte[] data)
    {
        uint a=1,b=0;
        foreach(byte v in data){a=(a+v)%65521;b=(b+a)%65521;}
        return b<<16|a;
    }
    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var ms=new MemoryStream();
        using(var w=new BinaryWriter(ms,Encoding.UTF8,true))write(w);
        return ms.ToArray();
    }
    private static void Chunk(BinaryWriter w,string name,byte[] bytes){
        w.Write(Encoding.ASCII.GetBytes(name));w.Write((long)bytes.Length);w.Write(bytes);
    }
    private static byte[] Make(params FileSpec[] files)
    {
        return Bytes(w=>{
            w.Write(new byte[]{0x58,0x50,0x33,13,10,32,10,26,0x8b,0x67,1});
            w.Write(0L);
            var offsets=new List<long>();
            foreach(var f in files){offsets.Add(w.BaseStream.Position);w.Write(f.StoredBytes??f.Bytes);}
            long end=w.BaseStream.Position;
            var table=Bytes(index=>{
                for(int i=0;i<files.Length;i++){
                    var f=files[i];var hash=Sum(f.Bytes);
                    Chunk(index,"File",Bytes(fields=>{
                        Chunk(fields,"info",Bytes(info=>{info.Write(0x80000000u);info.Write((long)f.Bytes.Length);
                            info.Write((long)f.Bytes.Length);info.Write((ushort)f.StoredName.Length);info.Write(Encoding.Unicode.GetBytes(f.StoredName));}));
                        Chunk(fields,"segm",Bytes(seg=>{seg.Write(0);seg.Write(offsets[i]);seg.Write((long)f.Bytes.Length);seg.Write((long)f.Bytes.Length);}));
                        Chunk(fields,"adlr",BitConverter.GetBytes(hash));
                    }));
                }
                // Mapping records need not precede their files or use the same order.
                foreach(var f in files.Reverse().Where(f=>f.MappedName.Length>0)){
                    Chunk(index,"hnfn",Bytes(map=>{map.Write(Sum(f.Bytes)^f.MapHashDelta);map.Write((ushort)f.MappedName.Length);
                        map.Write(Encoding.Unicode.GetBytes(f.MappedName));map.Write((ushort)0);}));
                }
            });
            w.Write((byte)0);w.Write((long)table.Length);w.Write(table);
            w.BaseStream.Position=11;w.Write(end);
        });
    }
    private static string NameKey(string name)=>Convert.ToHexString(MD5.HashData(Encoding.Unicode.GetBytes(name))).ToLowerInvariant();
    internal static void WriteMappedPackage(string path, params (string Name, byte[] Original, byte[] Stored)[] files)
    {
        var specs = files.Select(f => new FileSpec(NameKey(f.Name), f.Name, f.Original, 0, f.Stored)).ToArray();
        File.WriteAllBytes(path, Make(specs));
    }
    private static byte[] OggPage(int size,int sequence,bool last=false)
    {
        byte[] page=new byte[27+(size/255+1)+size];"OggS"u8.CopyTo(page);
        page[5]=(byte)(last?4:sequence==0?2:0);BitConverter.GetBytes(1234).CopyTo(page,14);
        BitConverter.GetBytes(sequence).CopyTo(page,18);
        int segments=size/255+1;page[26]=(byte)segments;
        for(int i=0;i<segments;i++)page[27+i]=(byte)(i==segments-1?size%255:255);
        new Random(sequence+27).NextBytes(page.AsSpan(27+segments));
        uint crc=0;
        foreach(byte b in page){crc^=(uint)b<<24;for(int k=0;k<8;k++)crc=(crc<<1)^((crc&0x80000000u)==0?0:0x04C11DB7u);}
        BitConverter.GetBytes(crc).CopyTo(page,22);return page;
    }
    internal static void Run(string root,Action<string,Action> test)
    {
        test("hnfn 按原名校验哈希并校验载荷，独立统计启动与主体",()=>{
            string folder=Path.Combine(root,"hnfn原始游戏");Directory.CreateDirectory(folder);
            string path=Path.Combine(folder,"data.xp3"),name="sound/VOICE_Ｅ.ogg";
            byte[] body=OggPage(70,0);
            File.WriteAllBytes(path,Make(new("startup.tjs","","init"u8.ToArray()),new(NameKey("sound/voice_Ｅ.ogg"),name,body)));
            var probe=Xp3Archive.Inspect(path,0);
            if(probe.DirectoryEntries!=2||probe.ContentEntries!=1||probe.MappedEntries!=1||probe.Verified!=2||probe.VerifiedContent!=1||
               probe.RejectedEntries!=0||!Xp3Archive.MappedNames(path,0).SequenceEqual([name]))throw new Exception(probe.Warning);
            var c=new GameScanner().Scan(folder).Candidates.Single(g=>g.EngineId=="kirikiri");
            var session=new ExtractionService().Extract(c,Path.Combine(root,"hnfn还原"));
            if(!File.ReadAllBytes(session.Assets.Single(a=>a.Name==name).RawPath).SequenceEqual(body))throw new Exception("原名或数据不匹配");
        });
        test("已命名 Ogg 即使归档校验相符也必须通过页面 CRC",()=>{
            string folder=Path.Combine(root,"Ogg格式校验");Directory.CreateDirectory(folder);
            byte[] damaged=OggPage(82,0);damaged[^1]^=32;
            WriteMappedPackage(Path.Combine(folder,"voice.xp3"),("good.ogg",OggPage(82,0),OggPage(82,0)),
                ("bad.ogg",damaged,damaged),("masked.ogg",damaged,damaged.Select(b=>(byte)(b^17)).ToArray()));
            var scan=new GameScanner().Scan(folder).Candidates.Single(g=>g.EngineId=="kirikiri");
            var result=new ExtractionService().Extract(scan,Path.Combine(root,"Ogg格式结果"));
            if(result.Assets.Count!=1 || result.Assets[0].Name!="good.ogg")throw new Exception("损坏的页面被计入成功");
        });
        test("明文与映射的同名启动脚本分别导出，两者都不算作主体资源",()=>{
            string folder=Path.Combine(root,"双启动脚本");Directory.CreateDirectory(folder);
            string digest=NameKey("startup.tjs");byte[] wrapped="wrapped"u8.ToArray(),original="original"u8.ToArray();
            File.WriteAllBytes(Path.Combine(folder,"data.xp3"),Make(new(digest,"startup.tjs",original),new("startup.tjs","",wrapped)));
            var c=new GameScanner().Scan(folder).Candidates.Single(g=>g.EngineId=="kirikiri");
            var project=new ExtractionService().Extract(c,Path.Combine(root,"双启动输出"));
            var row=project.Document.PackageCoverage.Single();
            if(row.Exported!=2 || row.ExportedContent!=0 || row.RejectedEntries!=0 ||
                !File.ReadAllBytes(project.Assets.Single(a=>a.Name=="startup.tjs").RawPath).SequenceEqual(wrapped) ||
                !File.ReadAllBytes(project.Assets.Single(a=>a.Name.EndsWith("/startup.tjs",StringComparison.Ordinal)).RawPath).SequenceEqual(original))
                throw new Exception("同名的两份启动脚本没有得到独立还原。");
        });
        test("含分段掩码与同页双字节差异的 Ogg 通过逐页 CRC 和 XP3 全文件校验",()=>{
            var clear=OggPage(30,0).Concat(OggPage(3000,1)).Concat(OggPage(2500,2)).Concat(OggPage(120,3,true)).ToArray();
            uint hash=Sum(clear);int split=761+(int)(hash&0x204);
            var stored=clear.Select((value,i)=>(byte)(value^(i<split?0x19:0xD1))).ToArray();
            stored[0]^=127;stored[1]^=11;stored[500]^=24;stored[2611]^=93;
            string name="voice/record.ogg",folder=Path.Combine(root,"hnfn音频");
            Directory.CreateDirectory(folder);string path=Path.Combine(folder,"voice.xp3");
            File.WriteAllBytes(path,Make(new FileSpec(NameKey(name),name,clear,0,stored)));
            var game=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="kirikiri");
            var project=new ExtractionService().Extract(game,Path.Combine(root,"hnfn音频结果"));
            if(!File.ReadAllBytes(project.Assets.Single(a=>a.Name==name).RawPath).SequenceEqual(clear))
                throw new Exception("Ogg 恢复后的字节与独立构造样本不符");
        });
        test("吉里吉里引擎动画、PSB 图层、循环标记及辅助文案单独整理",()=>{
            var dir=Path.Combine(root,"辅助文案入口");Directory.CreateDirectory(dir);
            FileSpec Raw(string name,byte[] body)=>new(NameKey(name),name,body);
            byte[] movie=new byte[256];"AJPM"u8.CopyTo(movie);BitConverter.GetBytes(movie.Length).CopyTo(movie,4);
            BitConverter.GetBytes(160).CopyTo(movie,12);
            byte[] layers=new byte[64];"PSB\0"u8.CopyTo(layers);layers[4]=3;layers[8]=44;layers[12]=44;
            File.WriteAllBytes(Path.Combine(dir,"data.xp3"),Make(
                Raw("fx/frame.amv",movie),Raw("ui/panel.pimg",layers),Raw("bgm/song.ogg.sli","#2.00\n"u8.ToArray()),
                Raw("sysscn/help.ks",Encoding.UTF8.GetBytes("表示設定[p]\\\n")),
                Raw("scenario/dummy_replay.ks",Encoding.UTF8.GetBytes("テスト用[p]\n")),
                Raw("scenario/story.ks",Encoding.UTF8.GetBytes("こんにちは[p]\n"))));
            var game=new GameScanner().Scan(dir).Candidates.Single(c=>c.EngineId=="kirikiri");
            var project=new ExtractionService().Extract(game,Path.Combine(root,"辅助文案导出"));
            ProjectTextService.Run(project);ProjectOrganizer.Run(project);
            if(project.Lines.Count!=3 || project.Lines.Count(l=>l.IsStoryText)!=1 ||
                project.Lines.Single(l=>l.Kind=="system-text").Original!="表示設定" ||
                project.Lines.Single(l=>l.Kind=="test-text").Original!="テスト用")throw new Exception("界面或测试脚本混入剧情");
            if(project.Assets.Single(a=>a.Name.EndsWith(".amv")).Kind!="animation" ||
                project.Assets.Single(a=>a.Name.EndsWith(".pimg")).BrowseCategory!="分层图像" ||
                project.Assets.Single(a=>a.Name.EndsWith(".sli")).BrowseCategory!="音频循环标记")throw new Exception("引擎素材未分类");
            foreach(string folder in new[]{"引擎动画","分层图像","音频循环标记","界面文案","测试文案","文案"})
                if(!Directory.Exists(Path.Combine(project.Root,ProjectOrganizer.Folder,folder)))throw new Exception("缺少 "+folder);
        });
        test("分段掩码脚本、SLI 单字节修复及无格式内容区分",()=>{
            const string loopHeader="#2.00\n# Sound Loop Information (utf-8)\n# Generated by WaveLoopManager.cpp\n";
            var loop=Encoding.UTF8.GetBytes(loopHeader+"Link { From=128; To=12; }\n");
            var script=Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("@wait time=20\n",140)));
            var unmapped=Enumerable.Repeat((byte)0xd1,55).ToArray();
            var f=Path.Combine(root,"hnfn脚本");Directory.CreateDirectory(f);
            FileSpec Encode(string name,byte[] clear,bool damage){
                uint hash=Sum(clear);int split=761+(int)(hash&0x204);
                var encoded=clear.Select((v,i)=>(byte)(v^(i<split?0xe1:0x92))).ToArray();
                if(damage){encoded[3]^=0x21;encoded[80]^=0x0f;}
                return new(NameKey(name),name,clear,0,encoded);
            }
            File.WriteAllBytes(Path.Combine(f,"data.xp3"),Make(Encode("bgm/intro.sli",loop,true),
                Encode("scn/start.ks",script,false),Encode("script/invalid.ks",unmapped,false)));
            var c=new GameScanner().Scan(f).Candidates.Single(g=>g.EngineId=="kirikiri");
            var session=new ExtractionService().Extract(c,Path.Combine(root,"hnfn脚本结果"));
            if(!File.ReadAllBytes(session.Assets.Single(a=>a.Name=="scn/start.ks").RawPath).SequenceEqual(script) ||
               !File.ReadAllBytes(session.Assets.Single(a=>a.Name=="bgm/intro.sli").RawPath).SequenceEqual(loop) ||
               session.Assets.Any(a=>a.Name=="script/invalid.ks"))throw new Exception("脚本和循环标记的校验结果异常");
        });
        test("hnfn 无映射、冒用 adlr、路径越界和冲突均不作为可用主体",()=>{
            string dir=Path.Combine(root,"hnfn异常");Directory.CreateDirectory(dir);string path=Path.Combine(dir,"data.xp3");
            File.WriteAllBytes(path,Make(new("startup.tjs","","init"u8.ToArray()),
                new(NameKey("a.png"),"different.png",[1,2,3]),new(NameKey("b.png"),"b.png",[4,5,6],1),
                new(NameKey("../e"),"../e",[7,8,9]),new(NameKey("c.png"),"C.png",[8,8]),new(NameKey("c.png"),"c.png",[8,8])));
            var r=Xp3Archive.Inspect(path,0);
            if(r.DirectoryEntries!=1||r.ContentEntries!=0||r.Verified!=1||r.VerifiedContent!=0||r.RejectedEntries!=5||
               Xp3Archive.MappedNames(path,0).Count!=0)throw new Exception(r.Warning);
        });
    }
}