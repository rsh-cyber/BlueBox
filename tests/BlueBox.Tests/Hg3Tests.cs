using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;

internal static class Hg3Tests
{
    private static byte[] Words(params int[] words)=>words.SelectMany(BitConverter.GetBytes).ToArray();
    private static byte[] Zipped(byte[] bytes){
        using var output=new MemoryStream();
        using(var zip=new ZLibStream(output,CompressionLevel.Fastest,true))zip.Write(bytes);
        return output.ToArray();
    }
    private static byte[] Frame(int bits,params (string Name,byte[] Data)[] image){
        var tags=new[]{("stdinfo",Words(1,2,bits,7,3,20,12,1,0,0))}.Concat(image).ToArray();
        using var output=new MemoryStream();using var w=new BinaryWriter(output);
        for(int i=0;i<tags.Length;i++){
            var (name,bytes)=tags[i];w.Write(Encoding.ASCII.GetBytes(name.PadRight(8,'\0')));
            w.Write(i+1<tags.Length?bytes.Length+16:0);w.Write(bytes.Length);w.Write(bytes);
        }
        return output.ToArray();
    }
    private static byte[] Container(params (int Id,byte[] Frame)[] frames){
        using var output=new MemoryStream();using var w=new BinaryWriter(output);
        w.Write("HG-3"u8);w.Write(12);w.Write(0x300);
        for(int i=0;i<frames.Length;i++){
            w.Write(i+1<frames.Length?frames[i].Frame.Length+8:0);w.Write(frames[i].Id);w.Write(frames[i].Frame);
        }
        return output.ToArray();
    }
    private static byte[] Lossless(int bits){
        byte[] planes=Convert.FromHexString(bits==32?"009450224e90aa00":"001410220e102a00");
        byte[] literals=Zipped(planes), commands=Zipped([17,8]);
        return [..Words(0,2,literals.Length,8,commands.Length,2),..literals,..commands];
    }
    private static ProjectSession Extract(string root,string name,byte[] bytes){
        string game=Path.Combine(root,"HG输入"+name);Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game,"sample.hg3"),bytes);
        var c=new GameCandidate{Root=game,Title=name,Engine="CatSystem2",EngineId="catsystem2",CanExtract=true};
        return new ExtractionService().Extract(c,Path.Combine(root,"HG输出"+name));
    }
    private static byte[] Pixels(string path){
        using var input=File.OpenRead(path);
        var frame=BitmapDecoder.Create(input,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
        var bgra=new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0);
        var result=new byte[8];bgra.CopyPixels(result,4,0);return result;
    }
    internal static void Run(string root,Action<string,Action> test){
        test("HG-3 提取自动转 PNG，24/32 位颜色、上下方向、透明度和多帧坐标",()=>{
            var input=Container((9,Frame(32,("img0000",Lossless(32)))),(22,Frame(24,("img0000",Lossless(24)))));
            var session=Extract(root,"多帧",input);var asset=session.Assets.Single();
            var frames=asset.HgFrames??throw new Exception(asset.Error);
            if(frames.Count!=2 || frames[1].Id!=22 || frames[1].OffsetX!=7 || frames[1].CanvasHeight!=12)throw new Exception("遗漏帧元数据");
            byte[] bgra=[21,39,59,79,5,7,9,11],bgr=[21,39,59,255,5,7,9,255];
            if(!Pixels(asset.PreviewPath).SequenceEqual(bgra) || !Pixels(Path.Combine(session.Root,frames[1].Path)).SequenceEqual(bgr))
                throw new Exception("颜色、行序、行填充或 alpha 错误");
            var report=ProjectOrganizer.Run(session);
            if(report.Hg3Frames!=2 || Directory.GetFiles(Path.Combine(session.Root,ProjectOrganizer.Folder),"*.png",SearchOption.AllDirectories).Length!=2)
                throw new Exception("整理缺失帧");
        });
        test("HG-3 JPEG 可选透明层逐像素应用，旧项目可从原件补转",()=>{
            var image=BitmapSource.Create(1,2,96,96,PixelFormats.Bgr24,null,new byte[]{12,45,200,12,45,200},3);
            var jpeg=new JpegBitmapEncoder{QualityLevel=95};jpeg.Frames.Add(BitmapFrame.Create(image));
            using var output=new MemoryStream();jpeg.Save(output);
            byte[] jpg=output.ToArray(),mask=Zipped([0,192]);
            var session=Extract(root,"JPEG",Container((1,Frame(32,("img_jpg",jpg),("img_al",[..Words(mask.Length,2),..mask]))),(2,Frame(24,("img_jpg",jpg)))));
            var asset=session.Assets.Single();
            File.Delete(asset.PreviewPath);asset.HgFrames=null;asset.PreviewPath="";
            var report=ProjectOrganizer.Run(session);
            var saved=ProjectRepository.Open(session.Root).Assets.Single();var frames=saved.HgFrames??throw new Exception(saved.Error);
            var a=Pixels(saved.PreviewPath);var b=Pixels(Path.Combine(session.Root,frames[1].Path));
            if(report.Hg3Frames!=2 || a[3]!=0 || a[7]!=192 || b[3]!=255 || b[7]!=255 || Math.Abs(a[2]-200)>5 || Math.Abs(a[0]-12)>5)
                throw new Exception("JPEG 颜色、透明度或持久化错误");
        });
        test("HG-3 重复帧编号独立导出，损坏一帧仍可整理前后各帧",()=>{
            byte[] good=Frame(32,("img0000",Lossless(32))),bad=Lossless(24);bad[^2]^=127;
            var session=Extract(root,"重复编号",Container((2,good),(3,Frame(24,("img0000",bad))),(2,good)));
            var report=ProjectOrganizer.Run(session);var a=session.Assets.Single();
            if(a.HgFrames is not {Count:2} frames || frames[0].Path==frames[1].Path || frames[1].Index!=2 ||
                !a.Error.Contains("帧 3") || report.Issues.Count!=1 || report.Hg3Frames!=2)throw new Exception("帧覆盖或未报告坏帧");
        });
        test("HG-3 拒绝损坏块与未知载荷并保留原件",()=>{
            var bad=Lossless(32);bad[^1]^=255;
            foreach(var (name,encoded) in new[]{("坏校验",Frame(32,("img0000",bad))),("未验证",Frame(32,("img_wbp",new byte[]{1,2})))}){
                var bytes=Container((0,encoded));var a=Extract(root,name,bytes).Assets.Single();
                if(a.Error.Length==0 || a.CanPreview || !File.ReadAllBytes(a.RawPath).SequenceEqual(bytes))
                    throw new Exception("失败状态或原文件有误");
            }
        });
    }
}
