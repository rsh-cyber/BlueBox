using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BlueBox.Core;

internal static class ValkyriaImage
{
    private static readonly (int W,int H)[] Canvases=[(1024,768),(1024,512),(800,600),(640,480),(512,512),(400,600),(400,200)];
    private static bool Expand(ReadOnlySpan<byte> source,int channels,Span<uint> destination,out int count,CancellationToken token)
    {
        int position=0;
        count=0;
        while(position<source.Length)
        {
            if((position&0xffff)<40) token.ThrowIfCancellationRequested();
            int flags=source[position++];
            if(position==source.Length)return flags==0 && count>0;
            for(int bit=0;bit<8 && position<source.Length;bit++)
            {
                bool repeat=(flags&(1<<bit))!=0;
                int needed=channels+(repeat?2:0);
                if(source.Length-position<needed)return false;
                int run=repeat?1+BinaryPrimitives.ReadUInt16BigEndian(source.Slice(position+channels)):1;
                if(run>1024*768-count)return false;
                if(!destination.IsEmpty)
                {
                    uint pixel=(uint)(source[position]|source[position+1]<<8|source[position+2]<<16) |
                        (uint)(channels==3?255:source[position+3])<<24;
                    destination.Slice(count,run).Fill(pixel);
                }
                count+=run;
                position+=needed;
            }
        }
        return count>0;
    }

    internal static string Status(ProjectSession project)
    {
        var images=project.Assets.Where(a=>a.Name.EndsWith(".odnr",StringComparison.OrdinalIgnoreCase)).ToList();
        return $"ODN 图像已转 PNG {images.Count(a=>a.CanPreview):N0} / {images.Count:N0} 项";
    }
    internal static void Restore(ProjectSession project,OrganizationReport report,CancellationToken token)
    {
        bool changed=false;
        foreach(var a in project.Assets.Where(a=>a.Name.EndsWith(".odnr",StringComparison.OrdinalIgnoreCase) && !a.CanPreview))
        {
            try
            {
                ProjectOrganizer.CheckPath(project.Root,a.RawPath);
                if(SafeFiles.HashFile(a.RawPath)!=a.Sha256)throw new InvalidDataException("ODN 原件哈希已变化");
                Preview(a,project.Root,token);a.Error="";changed=true;
            }
            catch(Exception e) when(e is IOException or InvalidDataException or OverflowException){report.Issues.Add(a.Name+"："+e.Message);}
        }
        if(changed)ProjectRepository.WriteAssetIndex(project);
        project.Document.ImageConversionStatus=Status(project);
    }

    internal static void Preview(AssetRecord asset,string root,CancellationToken token)
    {
        if(asset.DecodedSize>8*1024*1024)throw new InvalidDataException("ODN 图像超出已验证的画幅");
        byte[] packed=File.ReadAllBytes(asset.RawPath);
        string prefix=(asset.OriginalName??asset.Name)[..4];
        int preferred=prefix is "back" or "phii" or "psss"?3:4;
        foreach(int channels in new[]{preferred,7-preferred})
        {
            if(!Expand(packed,channels,[],out int count,token))continue;
            (int w,int h)=prefix=="wind"&&count==1024*256?(1024,256):Canvases.FirstOrDefault(size=>size.W*size.H==count);
            if(w==0)continue;
            byte[] bgra=new byte[4*count];
            Expand(packed,channels,MemoryMarshal.Cast<byte,uint>(bgra.AsSpan()),out _,token);
            var row=new byte[4*w];
            for(int y=0;y<h/2;y++)
            {
                var top=bgra.AsSpan(y*row.Length,row.Length);
                var bottom=bgra.AsSpan((h-1-y)*row.Length,row.Length);
                top.CopyTo(row);bottom.CopyTo(top);row.AsSpan().CopyTo(bottom);
            }
            string target=SafeFiles.Child(Path.Combine(root,"PNG"),Path.ChangeExtension(asset.Id,".png"));
            var png=PgdPng.Encode(new(){Width=w,Height=h,Bgra=bgra},token);
            asset.PreviewSha256=SafeFiles.WriteNew(target,png);asset.PreviewPath=target;
            asset.Width=w;asset.Height=h;asset.PreviewByteLength=png.Length;asset.State="ODN 图像已转 PNG";
            return;
        }
        throw new InvalidDataException("ODN 像素游程或画幅未确认");
    }
}
