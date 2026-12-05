using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed record HgFrameFile(int Id,string Path,string Sha256,long Bytes,int Width,int Height,
    int OffsetX,int OffsetY,int CanvasWidth,int CanvasHeight,string Encoding,int Index=0);

internal static class Hg3Conversion
{
    internal static bool Matches(AssetRecord a)=>a.Name.EndsWith(".hg3",StringComparison.OrdinalIgnoreCase);

    internal static bool Convert(ProjectSession project,AssetRecord a,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try{
            ProjectOrganizer.CheckPath(project.Root,a.RawPath);
            var size=new FileInfo(a.RawPath).Length;
            if(size<20 || size>128*1024*1024)throw new InvalidDataException("HG-3 原件长度超出范围。");
            byte[] data=File.ReadAllBytes(a.RawPath);
            if(!ConvertHash(data).Equals(a.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("HG-3 原件与提取索引的哈希不符。");
            var image=new Hg3Image(data);
            bool multiple=image.Frames.Count>1;
            var files=new List<HgFrameFile>();
            var issues=new List<string>();
            var seenIds=new HashSet<int>();
            var previous=a.HgFrames?.ToLookup(f=>f.Path,StringComparer.OrdinalIgnoreCase);
            for(int i=0;i<image.Frames.Count;i++){
                token.ThrowIfCancellationRequested();
                var frame=image.Frames[i];
                string suffix=seenIds.Add(frame.Id)?"":$"_序{i+1:D4}";
                try{
                    if(frame.Error.Length>0)throw new InvalidDataException(frame.Error);
                    string stem=Path.GetFileNameWithoutExtension(a.Name);
                    string leaf=multiple?$"{stem}_{frame.Id:D4}{suffix}.png":stem+".png";
                    string relative=Path.Combine("PNG","HG-3",a.Id,leaf);
                    string target=SafeFiles.Child(project.Root,relative);
                    ProjectOrganizer.CheckPath(project.Root,target);
                    var cached=previous?[relative].FirstOrDefault();
                    if(cached!=null && cached.Id==frame.Id && File.Exists(target)){
                        if(new FileInfo(target).Length!=cached.Bytes || SafeFiles.HashFile(target)!=cached.Sha256)
                            throw new IOException("PNG 已被编辑，保留文件："+relative);
                        files.Add(cached with {Index=i});continue;
                    }
                    var raster=image.Decode(frame,token);
                    byte[] png=PgdPng.Encode(raster,token);
                    string hash=SafeFiles.WriteNew(target,png);
                    files.Add(new(frame.Id,relative,hash,png.Length,frame.Width,frame.Height,frame.X,frame.Y,
                        frame.CanvasWidth,frame.CanvasHeight,raster.Variant,i));
                }catch(Exception ex) when(ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or OverflowException){
                    issues.Add($"帧 {frame.Id}（文件内第 {i+1} 帧）："+ex.Message);
                }
            }
            if(files.Count==0)throw new InvalidDataException(string.Join(" / ",issues));
            string error=string.Join(" / ",issues);
            bool changed=a.HgFrames==null || !a.HgFrames.SequenceEqual(files) || a.Error!=error;
            a.HgFrames=files;
            var first=files[0];
            a.PreviewPath=SafeFiles.Child(project.Root,first.Path);a.PreviewSha256=first.Sha256;
            a.PreviewByteLength=first.Bytes;a.Width=first.Width;a.Height=first.Height;
            a.OffsetX=first.OffsetX;a.OffsetY=first.OffsetY;a.ImageVariant="HG-3";a.Error=error;
            a.State=$"HG-3 已转 PNG，{files.Count} / {image.Frames.Count} 帧";
            return changed;
        }catch(Exception ex) when(ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or OverflowException){
            bool changed=a.Error!=ex.Message || a.HgFrames!=null;
            a.HgFrames=null;a.PreviewPath="";a.PreviewSha256="";a.PreviewByteLength=0;
            a.Error=ex.Message;a.State="HG-3 原文件已保留，PNG 转换未完成";return changed;
        }
    }

    private static string ConvertHash(byte[] data)=>System.Convert.ToHexString(SHA256.HashData(data));

    internal static void Upgrade(ProjectSession project,OrganizationReport report,IProgress<WorkProgress>? progress,CancellationToken token)
    {
        var assets=project.Assets.Where(Matches).ToList();
        bool changed=false;
        try{
            for(int i=0;i<assets.Count;i++){
                var a=assets[i];
                if(i%20==0)progress?.Report(new(){Stage="HG-3 转 PNG",Message=a.Name,Current=i+1,Total=assets.Count});
                changed|=Convert(project,a,token);
                if(a.Error.Length>0)report.Issues.Add(a.Name+"："+a.Error);
                report.Hg3Frames+=a.HgFrames?.Count??0;
            }
        }finally{
            if(changed){
                string index=Path.Combine(project.Root,"assets.jsonl");ProjectOrganizer.CheckPath(project.Root,index);
                string temp=index+"."+Guid.NewGuid().ToString("N")+".part";
                try{
                    File.WriteAllLines(temp,project.Assets.Select(a=>JsonSerializer.Serialize(a,DataJson.LineOptions)),new UTF8Encoding(false));
                    File.Move(temp,index,true);
                }finally{if(File.Exists(temp))File.Delete(temp);}
            }
        }
    }
}
