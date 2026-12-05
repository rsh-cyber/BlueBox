using System.IO;
using BlueBox.Core;
using System.Windows.Media.Imaging;
using System.Text;
using System.Text.Json;

internal static class RealLiveTests
{
    static byte[] Literals(byte[] raw,int declared,int unit=1)
    {
        using var memory=new MemoryStream();using var writer=new BinaryWriter(memory);
        writer.Write(0);writer.Write(declared);
        for(int at=0;at<raw.Length;){
            writer.Write((byte)255);int length=Math.Min(unit*8,raw.Length-at);
            writer.Write(raw,at,length);at+=length;
        }
        var b=memory.ToArray();BitConverter.GetBytes(b.Length).CopyTo(b,0);return b;
    }
    static byte[] Region(bool aliasValid){
        using var memory=new MemoryStream();using var w=new BinaryWriter(memory);
        const int length=116+92+4;
        w.Write(2);w.Write(20);w.Write(length);w.Write(20);w.Write(aliasValid?-length:-length+1);
        byte[] block=new byte[length];block[0]=1;block[2]=1;block[122]=1;block[124]=1;
        new byte[]{4,3,2,255}.CopyTo(block,208);w.Write(block);
        byte[] body=memory.ToArray();
        using var file=new MemoryStream();using var outer=new BinaryWriter(file);
        outer.Write((byte)2);outer.Write((ushort)1);outer.Write((ushort)1);outer.Write(2);outer.Write(new byte[48]);
        outer.Write(Literals(body,body.Length));return file.ToArray();
    }
    internal static void Run(string root,Action<string,Action> test){
        test("Kinetic 改名目录与损坏变体",()=>{
            string folder=Path.Combine(root,"Kinetic文件识别");Directory.CreateDirectory(folder);
            string archive=Path.Combine(folder,"renamed.bin");
            byte[] Make(int relative){
                int[] header=[0,56,72,0,5,7,9,8,16,1,2,8,4,1224];
                int outer=60+header[13];
                byte[] b=new byte[outer+11],p=new byte[72];
                void Set(byte[] buf,int at,int value)=>BitConverter.GetBytes(value).CopyTo(buf,at);
                Set(b,0,outer);
                for(int i=0;i<header.Length;i++)Set(b,4+4*i,header[i]);
                Set(p,0,68);Set(p,4,10);Set(p,8,1);"README.BIN"u8.CopyTo(p.AsSpan(16));
                Set(p,56,11);Set(p,60,relative);
                for(int i=0;i<p.Length;i++)b[60+i/32*36+i%32]=p[i];
                return b;
            }
            File.WriteAllBytes(archive,Make(0));
            var scan=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="kinetic");
            if(!scan.CanExtract || scan.EstimatedEntries!=1)throw new Exception("未按结构读取改名的主包");
            var result=new ExtractionService().Extract(scan,Path.Combine(root,"Kinetic目录输出"));
            if(result.Assets.Count!=2 || result.Document.PackageCoverage.Single().Exported!=1)throw new Exception("目录报告被误计为原包内容");
            var badTail=Make(0);badTail[badTail.Length-12]^=128;
            foreach(var broken in new[]{badTail,Make(10)}){
                File.WriteAllBytes(archive,broken);
                if(new GameScanner().Scan(folder).Candidates.Any(c=>c.EngineId=="kinetic" && c.CanExtract))
                    throw new Exception("损坏周期或越界条目被误接纳");
            }
        });
        test("Kinetic 拆开前缀的图像、损坏音频与包覆盖计数",()=>{
            string input=Path.Combine(root,"新布局媒体");Directory.CreateDirectory(input);
            byte[] g00=new byte[38];BitConverter.GetBytes((ushort)8).CopyTo(g00,1);g00[3]=1;
            BitConverter.GetBytes(33).CopyTo(g00,5);BitConverter.GetBytes(24).CopyTo(g00,9);g00[13]=255;
            for(int i=14;i<g00.Length;i++)g00[i]=(byte)i;
            byte[] directory=new byte[160];void Set(byte[] dst,int at,int v)=>BitConverter.GetBytes(v).CopyTo(dst,at);
            Set(directory,0,156);Set(directory,4,10);Set(directory,8,2);Set(directory,12,1);
            "EV90.G00"u8.CopyTo(directory.AsSpan(16));Set(directory,56,6);Set(directory,68,32);
            "BGM02.OGG"u8.CopyTo(directory.AsSpan(72));Set(directory,112,80);Set(directory,116,6);
            g00.AsSpan(0,32).CopyTo(directory.AsSpan(128));
            int[] header=[0,56,160,0,5,7,9,8,16,1,2,8,6,1224];int outer=60+header[13];
            byte[] pak=new byte[outer+86];Set(pak,0,outer);
            for(int i=0;i<header.Length;i++)Set(pak,4+4*i,header[i]);
            for(int i=0;i<directory.Length;i++)pak[60+i/32*36+i%32]=directory[i];
            g00.AsSpan(32).CopyTo(pak.AsSpan(outer));
            File.WriteAllBytes(Path.Combine(input,"other.dat"),pak);
            var scan=new GameScanner().Scan(input).Candidates.Single(c=>c.EngineId=="kinetic");
            var project=new ExtractionService().Extract(scan,Path.Combine(root,"新布局媒体结果"));
            var png=project.Assets.Single(a=>a.State=="Kinetic-G00");
            if(png.Width!=8 || png.Height!=1 || png.BrowseCategory=="CG" ||
                !File.ReadAllBytes(project.Assets.Single(a=>a.Name=="EV90.G00").RawPath).SequenceEqual(g00) ||
                !project.Assets.Any(a=>a.Name=="BGM02.OGG.stored" && a.Kind!="audio") ||
                project.Document.PackageCoverage.Single().Exported!=2)throw new Exception("前缀还原、分项降级或覆盖计数有误");
        });
        test("Kinetic 图像用途需要同包明确引用",()=>{
            string dir=Path.Combine(root,"陌生图像家族");Directory.CreateDirectory(dir);
            var project=new ProjectSession{Root=dir,Document=new(){Engine="Kinetic Novel / PAK"}};
            AssetRecord Add(string pack,string name,string state,byte[] bytes,string? original=null){
                string dest=Path.Combine(dir,pack,name);Directory.CreateDirectory(Path.GetDirectoryName(dest)!);File.WriteAllBytes(dest,bytes);
                var a=new AssetRecord{Package=pack,Name=name,State=state,RawPath=dest,Sha256=SafeFiles.HashFile(dest),OriginalName=original,
                    Kind=state=="Kinetic-G00"?"image":"metadata",Category="其他图像"};
                project.Assets.Add(a);return a;
            }
            Add("main.pak","GAMEEXE.decoded.ini","Kinetic-配置","#WAKU.007.001.BTN=\"newbutton\""u8.ToArray());
            var ui=Add("main.pak","newbutton.png","Kinetic-G00",[],"newbutton.g00");
            var unrelated=Add("other.pak","newbutton.png","Kinetic-G00",[],"newbutton.g00");
            var misleading=Add("main.pak","EV45.png","Kinetic-G00",[],"EV45.g00");
            ResourceGroups.Apply(project);
            if(ui.BrowseCategory!="界面" || unrelated.BrowseCategory=="界面" || misleading.BrowseCategory=="CG")throw new Exception("同包配置证据未被隔离");
        });
        test("Kinetic 逐句对应区分包号、重名与不一致的正文",()=>{
            string dir=Path.Combine(root,"Kinetic语音证据");Directory.CreateDirectory(dir);
            var project=new ProjectSession{Root=dir,Document=new(){Engine="Kinetic Novel / PAK"}};
            AssetRecord Asset(string package,string name,byte[] bytes,string state,string kind){
                string dest=Path.Combine(dir,package,name);Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllBytes(dest,bytes);
                var a=new AssetRecord{Id=package+"/"+name,Package=package,Name=name,State=state,Kind=kind,
                    Category=kind=="audio"?"语音":"剧情脚本",RawPath=dest,Sha256=SafeFiles.HashFile(dest),DecodedSize=bytes.Length};
                project.Assets.Add(a);return a;
            }
            using var mem=new MemoryStream();using var w=new BinaryWriter(mem);
            for(int i=0;i<2;i++){
                w.Write(Convert.FromHexString("23011700000200012824FF"));w.Write(100010+i);
                w.Write(Convert.FromHexString("24FF000000002940"));w.Write((ushort)(2*i));
                w.Write(DataJson.Japanese.GetBytes("【話者】"));w.Write(Convert.FromHexString("23010A00000200002824125B24FFF30300005D2C"));
                w.Write(DataJson.Japanese.GetBytes(i==0?"「発言」":"「相違」"));w.Write(Convert.FromHexString("292C40"));w.Write((ushort)(2*i+1));
                w.Write(DataJson.Japanese.GetBytes("「発言」"));w.Write(Convert.FromHexString("2300040000000000"));
            }
            Asset("story.pak","SEEN0007.rlbc",mem.ToArray(),"Kinetic 基础场景字节码","script");
            Asset("story.pak","SEEN0007.kidoku",new byte[16],"Kinetic-已读表","other");
            Asset("otherBank","z0002#00010.wav",[7],"NWK 音轨已转 WAV","audio");
            ProjectTextService.Run(project);
            if(project.Document.VoiceLinks!=0)throw new Exception("同槽异包误配");
            Asset("voice","z0001#00010.wav",[8],"NWK 音轨已转 WAV","audio");
            Asset("voice","z0001#00011.wav",[9],"NWK 音轨已转 WAV","audio");
            ProjectTextService.Run(project);
            if(project.Document.VoiceLinks!=1 || project.Lines[0].Speaker!="話者" || project.Lines[0].Original!="「発言」" ||
                project.Lines.Any(l=>l.VoiceName=="z0001#00011.wav"))throw new Exception("姓名和正文的证据链不正确");
            Asset("alternate","z0001#00010.wav",[10],"NWK 音轨已转 WAV","audio");
            ProjectTextService.Run(project);
            if(project.Document.VoiceLinks!=0 || project.Lines[0].VoiceStatus!="ambiguous-reference")throw new Exception("重名音轨误配");
        });
        test("NWK 内容独立试读、损坏轨道隔离、重复提取及待验证状态",()=>{
            string game=Path.Combine(root,"陌生主包"),output=Path.Combine(root,"NWK结果");
            Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game,"main.pak"),new byte[96]);
            byte[] good=new byte[48];
            BitConverter.GetBytes((short)1).CopyTo(good,0);BitConverter.GetBytes((short)16).CopyTo(good,2);
            BitConverter.GetBytes(44100).CopyTo(good,4);BitConverter.GetBytes(-1).CopyTo(good,8);
            BitConverter.GetBytes(4).CopyTo(good,20);good[44]=123;
            using(var w=new BinaryWriter(File.Create(Path.Combine(game,"unfamiliar.NWK")))){
                w.Write(3);for(int i=0;i<3;i++){w.Write(48);w.Write(40+48*i);w.Write(700+i);}
                w.Write(new byte[48]);w.Write(good);w.Write(good);
            }
            var scan=new GameScanner((path,_)=>Path.GetFileName(path)=="main.pak"?"skip":null).Scan(game);
            var candidate=scan.Candidates.Single(c=>c.CanExtract);
            var project=new ExtractionService().Extract(candidate,output);
            ProjectTextService.Run(project);
            var voices=project.Assets.Where(a=>a.BrowseCategory=="语音").ToList();
            if(voices.Count!=2 || voices.Any(a=>a.Category!="语音" || !a.OriginalName!.EndsWith(".nwa") ||
                !File.ReadAllBytes(a.RawPath).AsSpan(44).SequenceEqual(good.AsSpan(44))))throw new Exception("独立 NWK 条目或 PCM 错误");
            if(project.Document.VoiceSupport!="pending-verification" || project.Document.VoiceLinks!=0 ||
                !project.Document.PackageCoverage.Any(row=>row.Source=="main.pak" && !row.DirectoryReadable))throw new Exception("未读主包或配音状态错误");
            var again=new ExtractionService().Extract(candidate,output);
            if(again.Assets.Count!=2 || again.Document.PackageCoverage.Single(row=>row.Format=="NWK").Exported!=2)throw new Exception("重复导出或封包计数错误");
            // An independently recognized but unreadable primary should retain the sidecar during a normal game extraction.
            byte[] broken=new byte[80];"KIF\0"u8.CopyTo(broken);BitConverter.GetBytes(10).CopyTo(broken,4);
            File.WriteAllBytes(Path.Combine(game,"locked.int"),broken);
            var mixed=new GameScanner().Scan(game).Candidates.Single(c=>c.EngineId=="catsystem2");
            var partial=new ExtractionService().Extract(mixed,Path.Combine(root,"陌生布局混合输出"));
            if(partial.Assets.Count(a=>a.BrowseCategory=="语音")!=2 || partial.Document.PackageCoverage.Single(row=>row.Format=="NWK").Exported!=2)
                throw new Exception("不可读的主引擎阻塞了有效独立语音包");
        });
        test("RealLive 整作入口、三通道像素与有依据的区域重用",()=>{
            string game=Path.Combine(root,"RealLive输入");Directory.CreateDirectory(Path.Combine(game,"G00"));
            File.WriteAllText(Path.Combine(game,"GAMEEXE.INI"),"#REGNAME=\"TEST\"");
            byte[] scene=new byte[80000+464+10];
            void Int(int p,int v)=>BitConverter.GetBytes(v).CopyTo(scene,p);
            Int(8,80000);Int(12,474);Int(80000,464);Int(80004,10002);Int(80008,464);
            Int(80032,464);Int(80036,1);Int(80040,10);
            byte[] literal={10,0,0,0,1,0,0,0,1,0};
            byte[] prefix=Convert.FromHexString("8be55dc3a1e030440085");
            for(int i=0;i<10;i++)scene[80464+i]=(byte)(literal[i]^prefix[i]);
            File.WriteAllBytes(Path.Combine(game,"SEEN.TXT"),scene);
            string images=Path.Combine(game,"G00");
            File.WriteAllBytes(Path.Combine(images,"pixel.g00"),new byte[]{0,1,0,1,0}.Concat(Literals([4,3,2],4,3)).ToArray());
            File.WriteAllBytes(Path.Combine(images,"alias.g00"),Region(true));
            File.WriteAllBytes(Path.Combine(images,"broken.g00"),Region(false));
            var candidate=new GameScanner().Scan(game).Candidates.Single(c=>c.EngineId=="reallive");
            var project=new ExtractionService().Extract(candidate,Path.Combine(root,"RealLive输出"));
            var pixels=project.Assets.Where(a=>a.Kind=="image" && a.Package.EndsWith("pixel.g00")).Single();
            var png=new PngBitmapDecoder(new Uri(pixels.RawPath),BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
            byte[] sample=new byte[4];png.CopyPixels(sample,4,0);
            if(!sample.SequenceEqual(new byte[]{4,3,2,255}))throw new Exception("G00 蓝绿红分量与长度不符");
            var aliases=project.Assets.Where(a=>a.Package.EndsWith("alias.g00")).ToList();
            if(aliases.Count!=2 || aliases[0].Sha256!=aliases[1].Sha256)throw new Exception("引用区域未保留");
            using var report=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project.Root,"诊断","提取模块报告.json")));
            if(report.RootElement.GetProperty("rejectedEntries").GetArrayLength()!=1)throw new Exception("无对应块的负长度未被记录");
        });
    }
}
