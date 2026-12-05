namespace BlueBox.Core;

internal static class MpegProgramStream
{
    internal const string Owner="ArcLegacy|GameRes.Formats.Broccoli.MpegVideoOpener";
    private static bool Pack(ReadOnlySpan<byte> h)
    {
        if(h.Length<16 || !h[..4].SequenceEqual(new byte[]{0,0,1,0xba}))return false;
        int next;
        if((h[4]&0xf1)==0x21 && (h[6]&1)==1 && (h[8]&1)==1 && (h[9]&0x80)!=0 && (h[11]&1)!=0)
            next=12;
        else if((h[4]&0xc4)==0x44 && (h[6]&4)!=0 && (h[8]&4)!=0 && (h[9]&1)!=0 && (h[12]&3)==3)
            next=14+(h[13]&7);
        else return false;
        return next+4<=h.Length && h[next]==0 && h[next+1]==0 && h[next+2]==1 && h[next+3]>=0xbb;
    }
    private static bool Ends(ReadOnlySpan<byte> tail)=>tail.SequenceEqual(new byte[]{0,0,1,0xb9});
    internal static bool Inspect(ScanInventory scan,ScanFile file,byte[] head)
    {
        // Standard loose video files already have a separate export path.
        if(AssetKinds.IsVideo(file.Name) || file.Extension is ".ypf" or ".video" || !Pack(head) || !Ends(scan.Read(file,file.Length-4,4)))return false;
        const string detail="MPEG 程序流包头、后续分组与结束码已核对";
        scan.Findings.Add(new(){File=file,EngineId="catalog-archives",Format="MPEG/BROCCOLI",Role="archive",NativeReadable=true,Strong=true,Entries=1,Description=detail});
        scan.Report.ReaderTrials.Add(new(Path.GetRelativePath(scan.Selected,file.Path),Owner,"payload-sampled","accepted",detail,"导出整段并验证视频轨"));
        return true;
    }
    internal static IEnumerable<ResourceSlice> Read(string path)
    {
        using var file=File.OpenRead(path);
        var head=new byte[(int)Math.Min(32,file.Length)];file.ReadExactly(head);
        if(!Pack(head))throw new InvalidDataException("MPEG 程序流包头失效");
        byte[] tail=new byte[4];file.Position=file.Length-4;file.ReadExactly(tail);
        if(!Ends(tail))throw new InvalidDataException("MPEG 程序流结束码失效");
        yield return new(path,Path.ChangeExtension(Path.GetFileName(path),".mpg"),0,file.Length,null,"MPEG/BROCCOLI"){ArchiveIndex=0};
    }
}
