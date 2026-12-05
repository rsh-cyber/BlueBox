using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Xp3Tests
{
    private static byte[] Pack(byte[] data)
    {
        using var output=new MemoryStream();
        using(var zip=new ZLibStream(output,CompressionLevel.SmallestSize,true))zip.Write(data);
        return output.ToArray();
    }
    private static byte[] Chunk(string type,byte[] payload)
    {
        using var stream=new MemoryStream();using var writer=new BinaryWriter(stream);
        writer.Write(Encoding.ASCII.GetBytes(type));writer.Write((long)payload.Length);writer.Write(payload);
        return stream.ToArray();
    }
    private static uint Checksum(byte[] data)
    {
        long a=1,b=0;
        foreach(byte x in data){a=(a+x)%65521;b=(b+a)%65521;}
        return (uint)((b<<16)|a);
    }
    internal static byte[] Make(string name,byte[] contents,bool transform=false,bool badHash=false)
    {
        // Raw first segment, compressed second; two independently encoded directory blocks.
        using var archive=new MemoryStream();using var w=new BinaryWriter(archive);
        w.Write(new byte[]{0x58,0x50,0x33,13,10,32,10,26,0x8b,0x67,1});
        w.Write((long)19);w.Write((byte)128);w.Write((long)0);
        long pointer=archive.Position;w.Write((long)0);
        byte[] input=transform?contents.Select(b=>(byte)(b^0x57)).ToArray():contents;
        int first=input.Length/2;
        long firstAt=archive.Position;w.Write(input,0,first);
        long secondAt=archive.Position;var zip=Pack(input[first..]);w.Write(zip);

        using var metadata=new MemoryStream();using var info=new BinaryWriter(metadata);
        info.Write(transform?0x80000000u:0u);info.Write((long)contents.Length);info.Write((long)(first+zip.Length));
        info.Write((ushort)name.Length);info.Write(Encoding.Unicode.GetBytes(name));
        using var segments=new MemoryStream();using var seg=new BinaryWriter(segments);
        seg.Write(0u);seg.Write(firstAt);seg.Write((long)first);seg.Write((long)first);
        seg.Write(1u);seg.Write(secondAt);seg.Write((long)input.Length-first);seg.Write((long)zip.Length);
        var fields=Chunk("adlr",BitConverter.GetBytes(Checksum(contents)^(badHash?1u:0u)))
            .Concat(Chunk("segm",segments.ToArray())).Concat(Chunk("info",metadata.ToArray())).ToArray();
        var index=Chunk("File",fields);
        long directory=archive.Position;
        w.Write((byte)1);var compressed=Pack(index);w.Write((long)compressed.Length);w.Write((long)index.Length);w.Write(compressed);
        archive.Position=pointer;w.Write(directory);
        return archive.ToArray();
    }
    internal static byte[] MakeOrdinary(params (string Name,byte[] Contents,bool Packed)[] entries)
    {
        using var archive=new MemoryStream();
        using var output=new BinaryWriter(archive);
        using var index=new MemoryStream();
        output.Write(new byte[]{0x58,0x50,0x33,13,10,32,10,26,0x8b,0x67,1});
        output.Write(0L);
        foreach(var (name,contents,packed) in entries)
        {
            long at=archive.Position;
            byte[] stored=packed?Pack(contents):contents;
            output.Write(stored);
            using var info=new MemoryStream();
            using var metadata=new BinaryWriter(info);
            metadata.Write(0u);metadata.Write((long)contents.Length);metadata.Write((long)stored.Length);
            metadata.Write((ushort)name.Length);metadata.Write(Encoding.Unicode.GetBytes(name));
            using var segm=new MemoryStream();
            using var segment=new BinaryWriter(segm);
            segment.Write(packed?1u:0u);segment.Write(at);segment.Write((long)contents.Length);segment.Write((long)stored.Length);
            index.Write(Chunk("File",Chunk("adlr",BitConverter.GetBytes(Checksum(contents)))
                .Concat(Chunk("segm",segm.ToArray())).Concat(Chunk("info",info.ToArray())).ToArray()));
        }
        long indexAt=archive.Position;
        output.Write((byte)0);output.Write(index.Length);output.Write(index.ToArray());
        archive.Position=11;output.Write(indexAt);
        return archive.ToArray();
    }
    internal static void Run(string root,Action<string,Action> test)
    {
        byte[] plain=Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("*scene\nsample text\n")).ToArray();
        test("XP3 独立索引、续指针和混合分段经过正常提取入口",()=>{
            string folder=Path.Combine(root,"XP3原始");Directory.CreateDirectory(folder);
            string archive=Path.Combine(folder,"story.bundle");File.WriteAllBytes(archive,Make("scene/場面.ks",plain,true));
            var probe=Xp3Archive.Probe(archive,0);if(probe.Count!=1)throw new Exception(probe.Warning);
            var scan=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="kirikiri");
            if(!scan.CanExtract)throw new Exception("XP3 文件签名未接通提取");
            var project=new ExtractionService().Extract(scan,Path.Combine(root,"XP3结果"));
            if(!File.ReadAllBytes(project.Assets.Single().RawPath).SequenceEqual(plain))throw new Exception("分段或还原内容不一致");
        });
        test("同作多入口归并，坏包隔离，重名补丁与相邻游戏保留各自来源",()=>{
            string library=Path.Combine(root,"多游戏样本"),game=Path.Combine(library,"作品甲"),neighbor=Path.Combine(library,"作品乙");
            string patch=Path.Combine(game,"DLC","patch");
            Directory.CreateDirectory(patch);Directory.CreateDirectory(neighbor);
            File.WriteAllBytes(Path.Combine(game,"main.xp3"),Make("shared.txt","base"u8.ToArray()));
            File.WriteAllBytes(Path.Combine(patch,"update.xp3"),Make("shared.txt","patch"u8.ToArray()));
            File.WriteAllBytes(Path.Combine(game,"broken.xp3"),Make("unread.png",plain,badHash:true));
            File.WriteAllBytes(Path.Combine(neighbor,"main.xp3"),Make("neighbor.txt",plain));
            File.WriteAllText(Path.Combine(game,"overlay.tjs"),"// supplementary control script");
            byte[] pixel=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            File.WriteAllBytes(Path.Combine(game,"fg.xp3"),Make("portrait.png",pixel));
            File.WriteAllBytes(Path.Combine(game,"loose.png"),pixel);
            File.WriteAllBytes(Path.Combine(game,"other.bin"),Convert.FromHexString("5247535341440001f5caaddeb4c39987ea89ecf077ff73cb3efd8aa548edb283b4b7ecccc2ccca54594ecda008a8b0272e39ef9127e4b4a89b25c5f99f75db669125"));
            File.WriteAllText(Path.Combine(game,"lost_movie.wmv.sig"),"sidecar fixture");
            string script="[macro name=drawbg][image storage=%pic][endmacro]\n[macro name=bgset][drawbg pic=%file][endmacro]\n*start\n[bgset file=lost_bg]\n[openvideo storage=lost_movie.wmv]\n[image storage=&f.dynamic]\n@fg storage=portrait index=1 vcenter=88\n正文。[p]\n[image storage=unread]\n[return]\n; non-executed example\n[image storage=example_only]\n*anotherlabel\n[if exp=f.flag][return][endif]\n[image storage=after_label]\n";
            File.WriteAllBytes(Path.Combine(game,"scene.xp3"),Make("scenario/story.ks",Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(script)).ToArray()));
            var works=new GameScanner().Scan(library).Candidates.Where(c=>c.CanStart).ToList();
            if(works.Count!=2)throw new Exception("作品识别数 "+works.Count+" "+string.Join(",",works.Select(g=>g.EngineId+"@"+g.Root)));
            var c=works.Single(g=>g.Root==game);
            if(c.EngineId!="kirikiri" || !c.AdditionalEntrances.Any(g=>g.EngineId=="rgss"))throw new Exception("没有归入异格式入口");
            string output=Path.Combine(root,"多入口结果");
            var p=new ExtractionService().Extract(c,output);
            var copies=p.Assets.Where(a=>a.Name=="shared.txt").ToArray();
            if(copies.Length!=2 || copies[0].Sha256==copies[1].Sha256 || p.Assets.Any(a=>a.Name=="neighbor.txt") ||
                !p.Assets.Any(a=>a.Name=="Data/scene.rxdata" && a.EntranceEngine=="rgss") ||
                p.Document.PackageCoverage.Single(a=>a.Source=="broken.xp3").Unexported!=1 ||
                p.Document.PackageCoverage.Single(a=>a.Source=="other.bin").Exported!=2)throw new Exception("跨入口来源或校验数不符");
            ProjectTextService.Run(p);
            ResourceGroups.Apply(p);
            if(!p.Assets.Any(a=>a.Name=="overlay.tjs" && a.Category=="脚本与配置") ||
                !p.Assets.Any(a=>a.Name=="loose.png") || p.Assets.Single(a=>a.Name=="portrait.png").BrowseCategory!="前景层候选")
                throw new Exception("散装来源或脚本前景证据未保留");
            string audit=File.ReadAllText(Path.Combine(output,"诊断","脚本资源依赖.json"));
            using var dependencyDoc=System.Text.Json.JsonDocument.Parse(audit);
            var dependencies=dependencyDoc.RootElement;
            if(dependencies.GetProperty("byState").GetProperty("包内条目校验失败").GetInt32()!=1 ||
                dependencies.GetProperty("byState").GetProperty("仅找到签名旁件").GetInt32()!=1 ||
                dependencies.GetProperty("excludedExamples")[0].GetProperty("name").GetString()!="example_only" ||
                p.Document.MissingDependencies!=4 || !audit.Contains("lost_bg") || !audit.Contains("lost_movie.wmv") || audit.Contains("f.dynamic"))throw new Exception("脚本依赖证据不符："+audit);
            var again=new ExtractionService().Extract(c,output);
            if(again.Assets.Count!=p.Assets.Count || again.Document.PackageCoverage.Single(a=>a.Source=="other.bin").Exported!=2)throw new Exception("再次补提重复或漏算");
        });
        test("KAG 依赖检查采用同名参数的末次赋值",()=>{
            string folder=Path.Combine(root,"重复标签参数");Directory.CreateDirectory(folder);
            const string script="""
                [macro name=draw]
                [image storage=%unused storage=%picture]
                [endmacro]
                *start
                [draw unused=unused_picture picture=[draw PICTURE=present]
                [image storage=present storage=missing_picture]
                [image storage="[bracket.png"]
                [image storage=overridden_picture storage="&f.runtimePicture"]
                """;
            byte[] pixel=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            File.WriteAllBytes(Path.Combine(folder,"scenario.xp3"),Make("scenario/story.ks",Encoding.UTF8.GetBytes(script)));
            File.WriteAllBytes(Path.Combine(folder,"images.xp3"),Make("image/present.png",pixel));
            var game=new GameScanner().Scan(folder).Candidates.Single(g=>g.EngineId=="kirikiri");
            var project=new ExtractionService().Extract(game,Path.Combine(root,"重复标签参数结果"));
            ProjectTextService.Run(project);
            var audit=DataJson.Load<System.Text.Json.JsonElement>(Path.Combine(project.Root,"诊断","脚本资源依赖.json"));
            var names=audit.GetProperty("references").EnumerateArray().Select(g=>g.GetProperty("name").GetString()).ToHashSet();
            if(project.Document.MissingDependencies!=2 || !names.SetEquals(["[bracket.png","missing_picture"]))
                throw new Exception("依赖引用应为最后一个生效参数："+string.Join("、",names));
        });
        test("XP3 归档内偏移相对嵌入起点，损坏校验、越界路径和循环索引均受检",()=>{
            string folder=Path.Combine(root,"XP3检查");Directory.CreateDirectory(folder);
            (int Count,string Warning) Probe(string file,byte[] bytes,int origin=0){
                string path=Path.Combine(folder,file);File.WriteAllBytes(path,bytes);return Xp3Archive.Probe(path,origin);
            }
            var valid=Make("scenario.ks",plain);
            if(Probe("embedded.exe",new byte[96].Concat(valid).ToArray(),96).Count!=1 ||
               Probe("unsafe.xp3",Make("../outside.ks",plain)).Count!=0 ||
               Probe("corrupt.xp3",Make("corrupt.ks",plain,badHash:true)).Count!=0)throw new Exception("偏移、路径或校验未生效");
            var cycle=valid.ToArray();BitConverter.GetBytes((long)19).CopyTo(cycle,28);
            if(Probe("cycle.xp3",cycle).Count!=0 || Probe("truncated.xp3",valid[..^3]).Count!=0)
                throw new Exception("截断或循环目录误报支持");
        });
    }
}
