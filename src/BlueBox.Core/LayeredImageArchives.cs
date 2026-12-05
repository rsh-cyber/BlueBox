using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadImageArchive(DirectoryReader reader,string tag)
    {
        switch(tag)
        {
            case "WIP/MULTI": WillFrames(reader);break;
            case "PNA": PulltopFrames(reader);break;
            case "FG": FrontWingFrames(reader);break;
            case "CHR/GAMESYSTEM": GameSystemChrArchive(reader);break;
            case "ABMP/QLIE": QlieFrameDirectory(reader);break;
            default: ReadResourcePack(reader,tag);break;
        }
    }

    private static void WillFrames(DirectoryReader reader)
    {
        int count=Count(reader.Word(4)),depth=reader.Word(6);
        Check(count is >=2 and <=32767 && depth is 8 or 24);
        long offset=8+24L*count;
        for(int i=0;i<count;i++)
        {
            byte[] row=reader.Read(8+24L*i,24);
            var frame=new FrameGeometry(Signed(U32(row.AsSpan(8))),Signed(U32(row.AsSpan(12))),
                Signed(U32(row)),Signed(U32(row.AsSpan(4))),depth==8?1:3);
            _=frame.ByteCount;
            long bytes=U32(row.AsSpan(20))+(depth==8?1024L:0L);
            byte[] prefix=new byte[32];
            "WIPF"u8.CopyTo(prefix);
            BinaryPrimitives.WriteInt16LittleEndian(prefix.AsSpan(4),1);
            BinaryPrimitives.WriteInt16LittleEndian(prefix.AsSpan(6),(short)depth);
            row.CopyTo(prefix.AsSpan(8));
            reader.Add(AssetOrdinal(reader.Stem,i,4)+".wip",offset,bytes,Storage.PrefixedFrame,mask:prefix,frame:frame);
            offset+=bytes;
        }
    }

    private static void PulltopFrames(DirectoryReader reader)
    {
        int count=Count(reader.Dword(16));
        long offset=20+40L*count;
        Check(offset<reader.Length);
        for(int i=0;i<count;i++)
        {
            byte[] row=reader.Read(20+40L*i,40);
            long size=U32(row.AsSpan(36));
            if(size==0)continue;
            var frame=new FrameGeometry(Signed(U32(row.AsSpan(8))),Signed(U32(row.AsSpan(12))),
                Signed(U32(row.AsSpan(16))),Signed(U32(row.AsSpan(20))),4);
            _=frame.ByteCount;
            reader.Add(AssetOrdinal(reader.Stem,i,3),offset,size,Storage.PnaFrame,frame:frame);
            offset+=size;
        }
    }

    private static void FrontWingFrames(DirectoryReader reader)
    {
        long next=4,first=reader.Length;
        while(next<=first-4 && reader.Dword(next)==1)
        {
            byte[] h=reader.Read(next,428);
            var frame=new FrameGeometry(Signed(U32(h.AsSpan(8))),Signed(U32(h.AsSpan(12))),
                Signed(U32(h.AsSpan(24))),Signed(U32(h.AsSpan(28))),4);
            _=frame.ByteCount;
            string name=Path.GetFileName(CString(h.AsSpan(32,260)));
            long offset=4+U32(h.AsSpan(292)),length=U32(h.AsSpan(296));
            next+=428;
            Check(offset>=next && length>0 && offset<=reader.Length-length);
            first=Math.Min(first,offset);
            reader.Add(reader.Auto(name,offset,length),offset,length,frame:frame);
        }
        Check(next<=first && reader.Rows.Count>=2);
    }

    private static void GameSystemChrArchive(DirectoryReader reader)
    {
        var main=LegacyPictures.GameSystemImageHeader(reader.Read(0,32),reader.Length);
        long offset=main.RgbEnd+4L;
        int size=OutputLength(reader.Dword(main.RgbEnd));
        Check(size>=16 && size<=reader.Length-offset);
        var layer=LegacyPictures.GameSystemLayerHeader(reader.Read(offset,16),size);
        var baseFrame=new FrameGeometry(main.X,main.Y,main.Width,main.Height,4);
        var layerFrame=new FrameGeometry(layer.X,layer.Y,layer.Width,layer.Height,4);
        reader.Add(AssetOrdinal(reader.Stem,0,2),0,main.RgbEnd,Storage.GameSystemBase,frame:baseFrame);
        reader.Add(AssetOrdinal(reader.Stem,1,2),offset,size,Storage.GameSystemLayer,frame:layerFrame);
    }

    private static string AssetOrdinal(string stem,int ordinal,int width)=>
        stem+"#"+ordinal.ToString("D"+width,CultureInfo.InvariantCulture);

    private static byte[] PrefixedImage(byte[] body,byte[] prefix)
    {
        byte[] stored=new byte[checked(prefix.Length+body.Length)];
        prefix.CopyTo(stored,0);
        body.CopyTo(stored,prefix.Length);
        return stored;
    }

    private static byte[] PnaImage(byte[] payload,FrameGeometry frame,CancellationToken token)
    {
        int width=frame.Width,height=frame.Height;
        byte[] image=payload;
        var h=image.AsSpan();
        if(!At(h,[137,80,78,71,13,10,26,10]) && !At(h,[255,216,255]) && !At(h,"BM"u8))
        {
            var wrapped=WrappedPictures.Candidate(h,"",h.Length);
            Check(wrapped!=null);
            image=WrappedPictures.Restore(image,wrapped!,"",token).Body;
        }
        var pixels=HgJpeg.Decode(image,width,height);
        for(int i=0;i<pixels.Length;i+=4)
        {
            if((i&0x3ffff)==0)token.ThrowIfCancellationRequested();
            int alpha=pixels[i+3];
            if(alpha is 0 or 255)continue;
            for(int channel=0;channel<3;channel++)
                pixels[i+channel]=unchecked((byte)(pixels[i+channel]*255/alpha));
        }
        return PgdPng.Encode(new(){Width=width,Height=height,Bgra=pixels},token);
    }
}
