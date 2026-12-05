using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class BurikoTests
{
    internal static void Run(string root, Action<string,Action> test)
    {
        test("ARC20 同包重名、跨包同名、恢复与备份归属",()=>
        {
            string folder=Path.Combine(root,"ARC20输入");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder,"game.exe"),new byte[64]);
            Pack(folder,"one.arc",("same",new byte[]{1}),("same",new byte[]{2}));
            Pack(folder,"two.bin",("same",new byte[]{3}));
            Pack(Path.Combine(folder,"原版文件备份"),"one.arc",("same",new byte[]{4}));
            var scan=new GameScanner().Scan(folder);
            var c=scan.Candidates.Single(c=>c.EngineId=="bgi" && c.Root==folder);
            if(c.EstimatedEntries!=3 || c.Packages.Count!=2 || scan.Candidates.Count(c=>c.EngineId=="bgi")!=2) throw new Exception("备份或重名计数有误");
            var output=Path.Combine(root,"ARC20结果");
            new ExtractionService().Extract(c,output);
            var project=new ExtractionService().Extract(c,output);
            var report=ProjectOrganizer.Run(project);
            if(project.Assets.Count!=3 || report.Assets!=3 || report.Issues.Count>0 ||
                project.Assets.Select(a=>File.ReadAllBytes(a.RawPath).Single()).Order().SequenceEqual(new byte[]{1,2,3})==false ||
                project.Assets.Any(a=>a.OriginalName!="same" || a.ArchiveIndex==null)) throw new Exception("归档来源、原名或目录序号丢失");
            Pack(folder,"bad.arc",("../outside",new byte[]{0}));
            var broken=new GameScanner().Scan(folder).Candidates.Single(c=>c.Root==folder && c.EngineId=="bgi");
            if(broken.Packages.Any(p=>Path.GetFileName(p)=="bad.arc") || !broken.PackageCoverage.Any(p=>!p.DirectoryReadable))
                throw new Exception("损坏目录升格为可提取");
        });
        test("BGI 8×8 CompressedBG v2 的 PNG 像素和错误回退",()=>
        {
            // Constant gray with only DC category 4 (+8) and an AC end marker.
            var body=new byte[128+16+176+4+4];
            Array.Fill(body,(byte)1,0,128);
            body[128+4]=1; body[128+16]=1;
            BitConverter.GetBytes(196).CopyTo(body,128+192);
            body[^4]=0; body[^3]=64; body[^2]=0x40; body[^1]=0;
            byte[] image=new byte[48+body.Length];
            "CompressedBG___\0"u8.CopyTo(image); image[16]=8; image[18]=8; image[20]=8; image[40]=128; image[44]=128; image[46]=2;
            uint key=0;
            for(int i=0;i<128;i++){uint prod=unchecked(key*22695477u); key=unchecked(prod+1);body[i]=unchecked((byte)(body[i]+(prod>>16)));}
            body.CopyTo(image,48);
            string dir=Path.Combine(root,"ARC20灰阶");
            byte[] bad=(byte[])image.Clone();bad[44]++;
            Pack(dir,"image",("gray",image),("broken",bad));
            var c=new GameScanner().Scan(dir).Candidates.Single(x=>x.EngineId=="bgi");
            var project=new ExtractionService().Extract(c,Path.Combine(root,"ARC20灰阶输出"));
            var valid=project.Assets.Single(x=>x.OriginalName=="gray");
            var broken=project.Assets.Single(x=>x.OriginalName=="broken");
            if(!valid.CanPreview || valid.Width!=8 || broken.CanPreview || !File.Exists(broken.RawPath))throw new Exception("灰阶图转换或坏图状态有误："+valid.Error);
            var bitmap=new System.Windows.Media.Imaging.PngBitmapDecoder(new Uri(valid.PreviewPath),System.Windows.Media.Imaging.BitmapCreateOptions.None,System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
            var pixels=new System.Windows.Media.Imaging.FormatConvertedBitmap(bitmap,System.Windows.Media.PixelFormats.Bgra32,null,0);
            var bgra=new byte[256];pixels.CopyPixels(bgra,32,0);
            if (Enumerable.Range(0,64).Any(i=>bgra[i*4]!=129 || bgra[i*4+1]!=129 || bgra[i*4+2]!=129 || bgra[i*4+3]!=255))throw new Exception("DC 像素与独立固定向量不符");
        });
        test("BGI 配音仅关联紧邻的指令与确切原名，重名保留待核对",()=>
        {
            string dir=Path.Combine(root,"BGI文案核验");
            Directory.CreateDirectory(dir);
            var project=new ProjectSession {Root=dir,Document=new(){Engine="BGI / Ethornell"}};
            var words=new List<int>();
            var refs=new List<(int Index,string Text)>();
            void Pointer(string value){refs.Add((words.Count,value));words.Add(0);}
            void Marker(int number){words.Add(0x7f);Pointer("chapter.bss");words.Add(number);}
            void Voice(string name,int line){Marker(line);words.Add(3);Pointer(name);words.Add(0x1a5);}
            void Message(int line)
            {
                Marker(line);words.AddRange([0,1,0,1,0,0,3]);
                Pointer("話者");words.Add(3);Pointer("台詞");words.Add(0x140);
            }
            Voice("a",1);Message(2);
            Voice("dir/b",3);Message(4);
            Voice("a",5);words.Add(0x18);Message(6);
            Voice("twins",7);Message(8);
            using var strings=new MemoryStream();
            foreach(var r in refs)
            {
                words[r.Index]=words.Count*4+(int)strings.Length;
                strings.Write(DataJson.Japanese.GetBytes(r.Text));strings.WriteByte(0);
            }
            string script=Path.Combine(dir,"neutral.bsc");
            using(var bw=new BinaryWriter(File.Create(script))){
                bw.Write("BurikoCompiledScriptVer1.00\0"u8);bw.Write(4);
                foreach(int x in words)bw.Write(x);bw.Write(strings.ToArray());
            }
            project.Assets.Add(new(){Name="neutral.bsc",Id="scene",Kind="script",Category="剧情脚本",RawPath=script,Sha256=SafeFiles.HashFile(script)});
            foreach(string track in new[]{"a","b","twins","twins"}){
                string file=Path.Combine(dir,project.Assets.Count+".wav");File.WriteAllBytes(file,DemoData.Tone());
                project.Assets.Add(new(){Name=track+".wav",OriginalName=track,Kind="audio",RawPath=file,Id=file,Sha256=SafeFiles.HashFile(file)});
            }
            ProjectTextService.Run(project);
            string[] expected=["script-filename","missing-reference","no-direct-reference","ambiguous-reference"];
            if(!project.Lines.Select(l=>l.VoiceStatus).SequenceEqual(expected) || project.Lines.Any(l=>l.Speaker!="話者" || l.Original!="台詞") ||
               !project.Lines.Select(l=>l.SourceLine).SequenceEqual(new[]{2,4,6,8}))throw new Exception("按脚本解析文案或配音关联有误");
        });
    }

    internal static void Pack(string dir,string name,params (string Name,byte[] Bytes)[] files)
    {
        Directory.CreateDirectory(dir);
        using var writer=new BinaryWriter(File.Create(Path.Combine(dir,name)));
        writer.Write("BURIKO ARC20"u8); writer.Write(files.Length);
        int offset=0;
        foreach(var item in files)
        {
            byte[] row=new byte[128]; Encoding.ASCII.GetBytes(item.Name).CopyTo(row,0);
            BitConverter.GetBytes(offset).CopyTo(row,96); BitConverter.GetBytes(item.Bytes.Length).CopyTo(row,100);
            writer.Write(row); offset+=item.Bytes.Length;
        }
        foreach(var item in files) writer.Write(item.Bytes);
    }
}
