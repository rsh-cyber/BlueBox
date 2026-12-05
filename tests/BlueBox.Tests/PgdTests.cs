using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class PgdTests
{
    private sealed class ProgressNow(Action<WorkProgress> action) : IProgress<WorkProgress> { public void Report(WorkProgress value) => action(value); }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static void Throws<T>(Action action) where T : Exception { try { action(); } catch(T) { return; } throw new Exception("Expected "+typeof(T).Name); }
    private static readonly byte[] BasePixels = [10,20,30,255, 40,50,60,128, 70,80,90,64, 100,110,120,0];
    public static void Run(string root, Action<string,Action> test)
    {
        root=Path.Combine(root,"PGD功能样例");Directory.CreateDirectory(root);
        test("GE3 三种行预测与通道顺序",()=>{
            byte[] raw=[0,0,24,0,2,0,3,0, 1,2,4,
                10,20,30,226,226,226, 251,251,251,251,251,251, 20,30,40,238,238,238];
            var image=PgdDecoder.Decode(Ge(2,3,3,raw));
            byte[] wanted=[10,20,30,255,40,50,60,255,15,25,35,255,45,55,65,255,20,30,40,255,50,60,70,255];
            Check(image.Bgra.SequenceEqual(wanted),"行预测、取整、方向或颜色不符");
        });
        test("GE1 色彩平面与透明度",()=>{
            var image=PgdDecoder.Decode(Ge(2,1,1,[44,255,11,22,33,66,77,99]));
            Check(image.Bgra.SequenceEqual(new byte[]{77,33,11,44,99,66,22,255}),"GE1 平面顺序错误");
        });
        test("GE2 色彩平面与裁剪",()=>{
            var gray=PgdDecoder.Decode(Ge(2,2,2,[0,0,10,20,30,40]));
            Check(gray.Bgra.SequenceEqual(new byte[]{10,10,10,255,20,20,20,255,30,30,30,255,40,40,40,255}),"GE2 灰阶或方向不符");
            var color=PgdDecoder.Decode(Ge(2,2,2,[128,127,128,128,128,128]));
            Check(color.Bgra.SequenceEqual(Enumerable.Repeat(new byte[]{0,82,255,255},4).SelectMany(b=>b)),"GE2 有符号色度或裁剪不符");
        });
        test("PGD 短长回溯与重叠复制",()=>{
            Check(PgdDecoder.ExpandBlock(BlockPayload(8,[2,1,65,0x1B,0]),0).All(b=>b==65),"短回溯错误");
            var longRun=PgdDecoder.ExpandBlock(BlockPayload(301,[2,1,65,0x11,0,40]),0);
            Check(longRun.Length==301&&longRun.All(b=>b==65),"长回溯或重叠复制错误");
        });
        test("PGD 截断、零长度、越界和未知格式拒绝",()=>{
            Throws<InvalidDataException>(()=>PgdDecoder.ExpandBlock(BlockPayload(1,[0,0]),0));
            Throws<InvalidDataException>(()=>PgdDecoder.ExpandBlock(BlockPayload(4,[1,8,0]),0));
            Throws<InvalidDataException>(()=>PgdDecoder.ExpandBlock(BlockPayload(1,[0,2,3]),0));
            Throws<InvalidDataException>(()=>PgdDecoder.ExpandBlock(BlockPayload(int.MaxValue,[0,1,0]),0));
            Throws<NotSupportedException>(()=>PgdDecoder.Decode("PGD2"u8.ToArray()));
            Throws<NotSupportedException>(()=>PgdDecoder.Decode(Ge(1,1,9,[1])));
            Throws<InvalidDataException>(()=>PgdDecoder.Decode(Ge(1,1,1,[1])));
            Throws<InvalidDataException>(()=>PgdDecoder.Decode(Ge(int.MaxValue,2,3,[1])));
        });
        test("PGD3 区域还原、透明度及基底不变",()=>{
            var basis=PgdDecoder.Decode(Ge32(2,2,BasePixels));
            var a=PgdDecoder.Decode(Diff("BASE.PGD",1,0,32,[41,48,63,132]),_=>basis);
            var expected=(byte[])BasePixels.Clone();new byte[]{1,2,3,4}.CopyTo(expected,4);
            Check(a.Bgra.SequenceEqual(expected)&&basis.Bgra.SequenceEqual(BasePixels),"PGD3 BGRA 或外部区域被改变");
            var b=PgdDecoder.Decode(Diff("BASE.PGD",0,1,24,[67,86,93]),_=>basis);
            expected=(byte[])BasePixels.Clone();new byte[]{5,6,7}.CopyTo(expected,8);
            Check(b.Bgra.SequenceEqual(expected),"24位差分没有保留基底 alpha");
            Throws<InvalidDataException>(()=>PgdDecoder.Decode(Diff("BASE.PGD",2,0,32,[0,0,0,0]),_=>basis));
        });
        test("PNG 标准解码保留颜色与零 alpha 像素",()=>{
            var image=new PgdRaster{Width=2,Height=2,Bgra=(byte[])BasePixels.Clone()};
            var file=Path.Combine(root,"PNG标准验证.png");File.WriteAllBytes(file,PgdPng.Encode(image));
            var bitmap=new FormatConvertedBitmap(ImageTools.Load(file),PixelFormats.Bgra32,null,0);
            var pixels=new byte[16];bitmap.CopyPixels(pixels,8,0);
            Check(pixels.SequenceEqual(BasePixels),"PNG 输出颜色、透明度或行方向不符");
        });
        test("正常解包自动生成 PNG 并处理跨包基底",()=>{
            var game=Path.Combine(root,"PGD游戏");Directory.CreateDirectory(game);
            Program.Pack(Path.Combine(game,"st.pac"),[("BASE.PGD",Ge32(2,2,BasePixels)),("DIFF.PGD",Diff("BASE.PGD",1,0,32,[41,48,63,132]))]);
            Program.Pack(Path.Combine(game,"patch.pac"),[("CROSS.PGD",Diff("BASE.PGD",0,1,24,[67,86,93]))]);
            var before=Directory.GetFiles(game).ToDictionary(p=>p,SafeFiles.HashFile);
            var candidate=new GameScanner().Scan(game).Candidates.Single();
            var project=ProjectWorkflow.ExtractAsync(candidate,Path.Combine(root,"自动转换结果")).GetAwaiter().GetResult();
            Check(project.Assets.Count==3&&project.Document.PgdConverted==3&&project.Document.PgdFailed==0,"解包没有自动转换全部PGD");
            Check(project.Assets.All(a=>a.CanPreview&&a.DisplayName.EndsWith(".png")&&a.PreviewSha256==SafeFiles.HashFile(a.PreviewPath)&&a.Sha256==SafeFiles.HashFile(a.RawPath)),"PNG索引或原文件被改变");
            Check(project.Assets.Single(a=>a.Name=="CROSS.PGD").DependencyAssetId=="st.pac/BASE.PGD","跨包基底未追踪");
            Check(before.All(p=>SafeFiles.HashFile(p.Key)==p.Value),"源封包被修改");
            var reopened=ProjectRepository.Open(project.Root);
            Check(reopened.Assets.All(a=>a.CanPreview&&a.Width==2&&a.Height==2),"PNG预览重开后丢失");
        });
        test("TASK-047 PGD 转换将旧项目清单更新到当前程序集版本", () =>
        {
            var project = Project(Path.Combine(root, "版本迁移"));
            project.Document.AppVersion = "0.5.6";
            var report = PgdConversionService.Run(project);
            var reopened = ProjectRepository.Open(project.Root);
            Check(report.Converted == 3 && reopened.Document.AppVersion == AppUpdateService.CurrentVersion,
                $"PGD 转换版本未同步，项目清单记录 {reopened.Document.AppVersion}。");
        });
        test("PGD 暂停后继续并复用已转换 PNG",()=>{
            var project=Project(Path.Combine(root,"暂停续转"));
            using var cts=new CancellationTokenSource();
            Throws<OperationCanceledException>(()=>PgdConversionService.Run(project,new ProgressNow(p=>{if(p.Current==1)cts.Cancel();}),cts.Token));
            var reopened=ProjectRepository.Open(project.Root);Check(reopened.Assets.Count(a=>a.CanPreview)==1,"暂停时未保存转换索引");
            var report=PgdConversionService.Run(reopened);
            Check(report.Converted==3&&report.Reused==1&&report.Failed==0,"续转没有复用已有PNG");
        });
        test("PGD 转换保留用户修改且缺基底不输出残图",()=>{
            var project=Project(Path.Combine(root,"输出保护"));PgdConversionService.Run(project);
            var path=project.Assets[0].PreviewPath;File.WriteAllText(path,"用户修改");
            var report=PgdConversionService.Run(project);
            Check(report.Failed==1&&File.ReadAllText(path)=="用户修改","已修改PNG被覆盖");
            var missing=new ProjectSession{Root=Path.Combine(root,"缺失基底")};Directory.CreateDirectory(missing.Root);
            Add(missing,"st.pac","DIFF.PGD",Diff("MISSING.PGD",0,0,32,[0,0,0,0]));
            var failed=PgdConversionService.Run(missing);
            Check(failed.Failed==1&&!missing.Assets[0].CanPreview&&missing.Assets[0].Error.Contains("基底"),"缺基底未说明或输出了伪图");
        });
        test("PGD 基底循环与不同版本歧义拒绝",()=>{
            var cycle=new ProjectSession{Root=Path.Combine(root,"循环")};Directory.CreateDirectory(cycle.Root);
            Add(cycle,"data.pac","A.PGD",Diff("B.PGD",0,0,32,[0,0,0,0]));Add(cycle,"data.pac","B.PGD",Diff("A.PGD",0,0,32,[0,0,0,0]));
            Check(PgdConversionService.Run(cycle).Failed==2,"循环依赖未拒绝");
            var ambiguous=new ProjectSession{Root=Path.Combine(root,"歧义")};Directory.CreateDirectory(ambiguous.Root);
            Add(ambiguous,"a.pac","BASE.PGD",Ge32(2,2,BasePixels));var altered=(byte[])BasePixels.Clone();altered[0]++;
            Add(ambiguous,"b.pac","BASE.PGD",Ge32(2,2,altered));Add(ambiguous,"c.pac","D.PGD",Diff("BASE.PGD",0,0,32,[0,0,0,0]));
            var report=PgdConversionService.Run(ambiguous);
            Check(report.Converted==2&&report.Failed==1&&ambiguous.Assets[2].Error.Contains("多个不同版本"),"歧义基底被随意选用");
        });
    }
    private static ProjectSession Project(string root)
    {
        var project=new ProjectSession{Root=root};Directory.CreateDirectory(root);
        Add(project,"st.pac","BASE.PGD",Ge32(2,2,BasePixels));
        Add(project,"st.pac","D1.PGD",Diff("BASE.PGD",1,0,32,[41,48,63,132]));
        Add(project,"patch.pac","D2.PGD",Diff("BASE.PGD",0,1,24,[67,86,93]));return project;
    }
    private static void Add(ProjectSession project,string package,string name,byte[] file)
    {
        var path=SafeFiles.Child(project.Root,Path.Combine("资源",package,name));
        var hash=SafeFiles.WriteNew(path,file);project.Assets.Add(new(){Id=package+"/"+name,Name=name,Package=package,Kind="image",Category="立绘",RawPath=path,Sha256=hash,StoredSize=file.Length,DecodedSize=file.Length});
    }
    internal static byte[] Ge32(int width,int height,byte[] colors)
    {
        using var stream=new MemoryStream();using var writer=new BinaryWriter(stream);
        writer.Write((ushort)0);writer.Write((ushort)32);writer.Write((ushort)width);writer.Write((ushort)height);
        for(var y=0;y<height;y++)writer.Write((byte)1);
        var stride=width*4;
        for(var y=0;y<height;y++)for(var x=0;x<stride;x++)
        {var at=y*stride+x;writer.Write(x<4?colors[at]:unchecked((byte)(colors[at-4]-colors[at])));}
        return Ge(width,height,3,stream.ToArray());
    }
    private static byte[] Ge(int width,int height,int mode,byte[] raw)
    {
        var header=new byte[32];"GE \0"u8.CopyTo(header);BitConverter.GetBytes(width).CopyTo(header,12);BitConverter.GetBytes(height).CopyTo(header,16);
        BitConverter.GetBytes((ushort)mode).CopyTo(header,28);return header.Concat(BlockPayload(raw.Length,Literals(raw))).ToArray();
    }
    private static byte[] Diff(string baseName,int x,int y,int bpp,byte[] delta)
    {
        var header=new byte[48];"PGD3"u8.CopyTo(header);BitConverter.GetBytes((ushort)x).CopyTo(header,4);BitConverter.GetBytes((ushort)y).CopyTo(header,6);
        BitConverter.GetBytes((ushort)1).CopyTo(header,8);BitConverter.GetBytes((ushort)1).CopyTo(header,10);BitConverter.GetBytes((ushort)bpp).CopyTo(header,12);
        Encoding.ASCII.GetBytes(baseName).CopyTo(header,14);var raw=new byte[]{1}.Concat(delta).ToArray();return header.Concat(BlockPayload(raw.Length,Literals(raw))).ToArray();
    }
    private static byte[] Literals(byte[] raw)
    {
        using var stream=new MemoryStream();
        for(var pos=0;pos<raw.Length;){stream.WriteByte(0);for(var i=0;i<8&&pos<raw.Length;i++){var count=Math.Min(255,raw.Length-pos);stream.WriteByte((byte)count);stream.Write(raw,pos,count);pos+=count;}}
        return stream.ToArray();
    }
    private static byte[] BlockPayload(int length,byte[] payload)=>BitConverter.GetBytes(length).Concat(BitConverter.GetBytes(payload.Length)).Concat(payload).ToArray();
}
