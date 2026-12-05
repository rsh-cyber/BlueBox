using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadGraphicsContainer(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "PK/IVORY":IvoryPk(r);break;
            case "SG/cOBJ":IvorySgObjects(r);break;
            case "IAF/MULTI":TriangleFrames(r);break;
            case "CHR/TIGERMAN/FRAMES":TigermanFrames(r);break;
            case "ARCG":WillArcg(r);break;
            default:ReadImageArchive(r,tag);break;
        }
    }

    private static void IvoryPk(DirectoryReader r)
    {
        int width=r.Byte(3)=='2'?8:4;
        long end=ReadField(4);
        Check(end==r.Length);
        byte[]? directory=null,names=null;
        long data=0,dataEnd=0;
        int count=0;
        for(long at=4+width;at<end;)
        {
            var kind=r.Read(at,4);
            long size=ReadField(at+4),header=ReadField(at+4+width);
            Check(header>=4+2*width && size>=header && size<=end-at);
            long storage=at+header;
            if(At(kind,"cLST"u8))
            {
                long options=at+4+2L*width;
                Check(header>=16+2*width && directory==null);
                count=Count(r.Dword(options+4));
                Check(size-header>=count*3L*width);
                directory=r.Read(storage,checked((int)(size-header)));
                IvoryTransform(directory,r.Dword(options+8),r.Cancellation);
            }
            else if(At(kind,"cNAM"u8))
            {
                Check(header>=12+2*width && directory!=null && names==null);
                names=r.Read(storage,checked((int)(size-header)));
                IvoryTransform(names,r.Dword(at+8+2L*width),r.Cancellation);
            }
            else if(At(kind,"cDAT"u8))
            {
                Check(data==0);
                data=storage;dataEnd=at+size;
            }
            at+=size;
        }
        Check(directory!=null && names!=null && data>0);
        for(int i=0;i<count;i++)
        {
            var row=directory.AsSpan(3*i*width,3*width);
            long name=width==8?Offset64(row):U32(row);
            long position=width==8?Offset64(row[width..]):U32(row[width..]);
            long bytes=width==8?Offset64(row[(2*width)..]):U32(row[(2*width)..]);
            Check(name>=0 && name<names!.Length && position>=0 && bytes>=0 && position<=dataEnd-data-bytes);
            string entry=CString(names.AsSpan((int)name),true);
            r.Add(entry,data+position,bytes);
        }

        long ReadField(long start)=>width==8?Offset64(r.Read(start,8)):r.Dword(start);
    }

    internal static void IvoryTransform(Span<byte> b,uint seed,CancellationToken token)
    {
        Span<uint> keys=stackalloc uint[32],swap=stackalloc uint[32];
        for(int step=0;step<32;step++)
        {
            keys[step]=seed;
            swap[step]=(seed^(seed>>1))&0x55555555u;
            seed=BitOperations.RotateLeft(seed,1);
        }
        for(int offset=0;offset<=b.Length-4;offset+=4)
        {
            if((offset&0xffff)==0)token.ThrowIfCancellationRequested();
            int step=(offset>>2)&31;
            uint mask=swap[step],data=U32(b[offset..]);
            uint mixed=((data&mask)<<1)|((data>>1)&mask)|(data&~(mask|(mask<<1)));
            BinaryPrimitives.WriteUInt32LittleEndian(b[offset..],mixed^keys[step]);
        }
    }

    private static void IvorySgObjects(DirectoryReader r)
    {
        for(long position=8;position<=r.Length-8;)
        {
            var header=r.Read(position,8);
            if(!At(header,"cOBJ"u8))break;
            long size=U32(header.AsSpan(4));
            Check(size>=8 && size<=r.Length-position);
            if(size>=24 && At(r.Read(position+16,4),"fSG "u8))
            {
                long bytes=r.Dword(position+20);
                Check(bytes>=44 && bytes<=size-16);
                r.Add($"{r.Stem}#{r.Rows.Count}",position+16,bytes);
            }
            position+=size;
        }
    }

    private static void TriangleFrames(DirectoryReader r)
    {
        for(long at=0;at<r.Length;)
        {
            long length=r.Dword(at+1)+25L;
            Check(length>25 && length<=r.Length-at);
            r.Add($"{r.Stem}#{r.Rows.Count:D3}.IAF",at,length);
            at+=length;
        }
        Check(r.Rows.Count>=2);
    }

    private static void TigermanFrames(DirectoryReader r)
    {
        long first=r.Dword(0),length=r.Dword(4);
        Check(first>=12 && length>=16 && first<=r.Length-length && LegacyPictures.IsZit(r.Read(first,4)));
        r.Add($"{r.Stem}#0.ZIT",first,length);
        for(long at=12;at<=first-36;at+=36)
        {
            long next=r.Dword(at),bytes=r.Dword(at+4);
            if(next==0)continue;
            Check(next>=first+length && bytes>=16 && next<=r.Length-bytes && LegacyPictures.IsZit(r.Read(next,4)));
            r.Add($"{r.Stem}#{r.Rows.Count}.ZIT",next,bytes);
        }
        Check(r.Rows.Count>=2);
    }

    private static void WillArcg(DirectoryReader r)
    {
        Check(r.Dword(4)==0x10000);
        long start=r.Dword(8),length=r.Dword(12);
        int folders=Count(r.Word(16)),count=Count(r.Dword(18));
        Check(start>=22 && length is >0 and <=32*1024*1024 && start<=r.Length-length);
        byte[] table=r.Read(start,(int)length);
        int at=0;
        for(int i=0;i<folders;i++)
        {
            string folder=ReadName(ref at,true);
            Check(at<=table.Length-8);
            long relative=U32(table.AsSpan(at))-start;
            int files=checked((int)U32(table.AsSpan(at+4)));at+=8;
            Check(relative>=0 && relative<table.Length && files>=0 && files<=count-r.Rows.Count);
            int item=(int)relative;
            for(int n=0;n<files;n++)
            {
                string name=ReadName(ref item,false).Replace('?','？');
                if(folder.Length>0)name=folder+"/"+name;
                Check(item<=table.Length-8);
                long position=U32(table.AsSpan(item)),bytes=U32(table.AsSpan(item+4));item+=8;
                Check(position<=r.Length-bytes && (position+bytes<=start || position>=start+length));
                r.Add(name,position,bytes);
            }
        }
        Check(r.Rows.Count==count);

        string ReadName(ref int pos,bool mayBeEmpty)
        {
            Check((uint)pos<(uint)table.Length);
            int n=table[pos];
            Check(n>0 && n<=table.Length-pos);
            var text=table.AsSpan(pos+1,n-1);
            int zero=text.IndexOf((byte)0);
            if(zero>=0)text=text[..zero];
            pos+=n;
            Check(mayBeEmpty || text.Length>0);
            return Japanese.GetString(text);
        }
    }
}
