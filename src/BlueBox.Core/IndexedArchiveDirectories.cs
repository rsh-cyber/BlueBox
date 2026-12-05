using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void IndexedDirectory(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case Hg2Image.ArchiveKey: CatFrames(r);break;
            case "PAC/SOFTPAL": OldSoftpalPac(r);break;
            case "AFA": AliceAfa(r);break;
            case "DAT/CSPACK": CsPack(r);break;
            case "DAT/CIRCUS": CircusDat(r);break;
            case "BIN/ESC-ARC": Escude(r);break;
            case "ARCC": Hexenhaus(r);break;
            case "PX/LEAF": LeafPx(r);break;
            case "ABMP7": AbmpSeven(r);break;
            case "SERAPH/VOICE": SeraphVoice(r);break;
            case "TCD1": TopCatFirst(r);break;
            case "DAT/AI5WIN": AiFiveDat(r);break;
            case "VSD/AI5WIN":
                long start=8L+r.Dword(4);Check(start<r.Length-12);
                var stamp=r.Read(start,4);Check(At(stamp,[0,0,1,0xba]) || At(stamp,[0,0,1,0xb3]));
                r.Add(r.Stem+".mpg",start,r.Length-start);break;
            case "256/DMOTION": Dmotion(r);break;
            case "DAT/HOT": HotDirectory(r);break;
            case "CMB/VOICE": CmbVoices(r);break;
            case "USF":case "UCA":case "UWF": WestGate(r,tag);break;
            case "ALF": Eushully(r);break;
            case "GRP/EXHIBIT": Exhibit(r);break;
            case "DAT/PAPRIKA": Paprika(r);break;
            default:ReadNamedContainer(r,tag);break;
        }
    }

    private static void CatFrames(DirectoryReader r)
    {
        Check(r.Dword(8)==0x25);
        long start=12;
        int i=0;
        while(start<r.Length)
        {
            var header=r.Read(start,0x4c);
            long next=U32(header.AsSpan(0x40));
            long length=next==0?r.Length-start:next;
            Check(length>=0x4c && length<=r.Length-start && i<8192);
            Hg2Image.FrameInfo(header,length,0x4c);
            r.Add($"{r.Stem}#{i++:D4}",start,length);
            start+=length;
        }
        Check(i>=2);
    }

    private static void OldSoftpalPac(DirectoryReader r)
    {
        int count=Count(r.Dword(0)),width=32;
        const long table=0x3fe;
        long start=table+(width+8L)*count;
        if(start!=r.Dword(table+width+4))
        {
            width=16;
            start=table+(width+8L)*count;
            Check(start==r.Dword(table+width+4));
        }
        Check(start<r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(table+(width+8L)*i,width+8);
            string name=CString(row.AsSpan(0,width));
            long size=U32(row.AsSpan(width)),pos=U32(row.AsSpan(width+4));
            Check(pos>=start && pos<=r.Length-size);
            var kind=AssetKinds.Classify(name).Kind;
            var storage=size>16 && kind is not ("image" or "audio") && r.Byte(pos)=='$'?Storage.SoftpalWord:Storage.Plain;
            r.Add(name,pos,size,storage);
        }
    }

    private static byte[] SoftpalWords(byte[] data,CancellationToken token)
    {
        int shift=4;
        for(int i=16;i<=data.Length-4;i+=4,shift++)
        {
            if((i&0xffff)<4)token.ThrowIfCancellationRequested();
            int n=shift&7;
            data[i]=(byte)((data[i]<<n)|(data[i]>>(8-n)));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i),U32(data.AsSpan(i))^0x084df873^0xff987dee);
        }
        return data;
    }

    private static void AliceAfa(DirectoryReader r)
    {
        Check(At(r.Read(8,8),"AlicArch"u8) && At(r.Read(28,4),"INFO"u8));
        int ver=checked((int)r.Dword(16));
        long payload=r.Dword(24);
        int raw=checked((int)r.Dword(36)), count=Count(r.Dword(40));
        var packed=r.Read(44,checked((int)r.Dword(32)));
        Check(ver is 1 or 2 && payload>=44L+packed.Length && payload<r.Length);
        var index=LegacyCompression.Inflate(packed,r.Cancellation,raw);
        int pos=0;
        var mask=Convert.FromHexString("C8BB8FB7ED43994AA27E5BB06818F888");
        for(int i=0;i<count;i++)
        {
            Check(pos<=index.Length-8);
            int nameLen=checked((int)U32(index.AsSpan(pos))), padded=checked((int)U32(index.AsSpan(pos+4)));
            Check(nameLen>0 && nameLen<=padded && padded<=4096);
            int at=pos+8+padded+(ver==1?12:8);
            Check(at<=index.Length-8);
            string name=CString(index.AsSpan(pos+8,nameLen));
            long off=payload+U32(index.AsSpan(at)),size=U32(index.AsSpan(at+4));pos=at+8;
            if(size>16 && At(r.Read(off,4),"AFF\0"u8))
                r.Add(name,off+16,size-16,Storage.Aff,mask:mask);
            else r.Add(name,off,size);
        }
        Check(pos==index.Length);
    }

    private static void CsPack(DirectoryReader r)
    {
        long first=r.Dword(8);
        int count=Whole(first-12,24);
        long offset=first;
        const string alphabet="_0123456789abcdefghijklmnopqrstuvwxyz_";
        Span<char> letters=stackalloc char[30];
        for(int i=0;i<count;i++)
        {
            var row=r.Read(12+24L*i,24);
            for(int j=0;j<5;j++)
            {
                uint group=U32(row.AsSpan(j*4));
                for(int k=j*6+5;k>=j*6;k--)
                {
                    int digit=(int)(group%40);group/=40;
                    Check(digit<alphabet.Length);
                    letters[k]=digit==0?'\0':alphabet[digit];
                }
            }
            int n=letters.IndexOf('\0');Check(n>0);
            string name=new(letters[..n]);
            int suffix=letters[16..19].IndexOf('\0');
            if(suffix!=0)name+="."+new string(letters.Slice(16,suffix<0?3:suffix));
            long next=U32(row)^U32(row.AsSpan(4))^U32(row.AsSpan(20));
            Check(next>offset);r.Add(name,offset,next-offset);offset=next;
        }
        Check(offset==r.Length);
    }

    private static void CircusDat(DirectoryReader r)
    {
        int slots=Count(r.Dword(0));Check(slots>1);
        foreach(int width in new[]{36,48,60})
        {
            long limit=4L+(width+4)*slots;
            if(limit>=r.Length)continue;
            long offset=r.Dword(4+width), second=r.Dword(8+2*width);
            if(offset<limit || offset>=r.Length || second-offset==r.Dword(width))continue;
            long sentinel=4L+(width+4)*(slots-1);
            if(r.Byte(sentinel)!=0)continue;
            uint terminal=r.Dword(sentinel+width);
            if(terminal!=0 && terminal!=r.Length)continue;
            try
            {
                for(int i=0;i<slots-1;i++)
                {
                    long row=4L+(width+4)*i;
                    string name=CString(r.Read(row,width),true);
                    long next=i+2==slots?r.Length:r.Dword(row+2*width+4);
                    Check(next>offset);
                    r.Add(name,offset,next-offset);offset=next;
                }
                return;
            }
            catch(InvalidDataException){r.Rows.Clear();}
        }
        Check(false);
    }

    private static void Escude(DirectoryReader r)
    {
        Check(At(r.Read(0,7),"ESC-ARC"u8));
        int version=r.Byte(7)-'0';Check(version is 1 or 2);
        uint seed=r.Dword(8);
        uint Key()
        {
            seed^=0x65ac9365;
            seed^=(((seed>>1)^seed)>>3)^(((seed<<1)^seed)<<3);
            return seed;
        }
        int count=Count(r.Dword(12)^Key());
        int table=version==1?16:20,stride=version==1?136:12;
        int nameSize=version==1?0:checked((int)(r.Dword(16)^Key()));
        byte[] index=r.Read(table,count*stride);
        byte[] names=r.Read(table+index.Length,nameSize);
        for(int i=0;i<index.Length;i+=4)
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(i),U32(index.AsSpan(i))^Key());
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*stride,stride);
            int namePos=version==1?0:checked((int)U32(row));
            Check(version==1 || namePos<names.Length);
            string name=CString(version==1?row[..128]:names.AsSpan(namePos,Math.Min(1024,names.Length-namePos)),true);
            long pos=U32(row[^8..]);Check(pos>=table+index.Length+nameSize);
            r.Add(name,pos,U32(row[^4..]));
        }
    }

    private static void Hexenhaus(DirectoryReader r)
    {
        int count=Count(r.Dword(20));
        Check(At(r.Read(42,4),"NAME"u8) && At(r.Read(56,4),"NIDX"u8));
        long addresses=BinaryPrimitives.ReadInt64LittleEndian(r.Read(46,8));
        long eidx=60L+8*count, cinf=eidx+4L+8*count;
        Check(At(r.Read(eidx,4),"EIDX"u8) && At(r.Read(cinf,4),"CINF"u8) && At(r.Read(addresses,4),"ADDR"u8));
        long namePos=cinf+4;
        for(int i=0;i<count;i++)
        {
            int length=r.Word(namePos+6);Check(length is >0 and <=1024 && namePos+12+length<=addresses);
            byte[] name=r.Read(namePos+10,length);
            for(int j=0;j<name.Length;j++)name[j]^=0x69;
            namePos+=12+length;
            long pos=BinaryPrimitives.ReadInt64LittleEndian(r.Read(addresses+6L+i*12,8));
            if(!At(r.Read(pos,4),"FILE"u8))continue;
            long size=r.Dword(pos+24);
            if(size>0)r.Add(CString(name),pos+34,size);
        }
    }

    private static void LeafPx(DirectoryReader r)
    {
        Check(r.Word(16)==0x80 && At(r.Read(20,4),"Leaf"u8));
        int count=Count(r.Dword(0));long start=32+count*4L;
        long offset=start+r.Dword(32);
        for(int i=0;i<count;i++)
        {
            long next=i+1==count?r.Length:start+r.Dword(36+i*4L);
            Check(next>offset);r.Add($"{r.Stem}#{i:D4}",offset,next-offset);offset=next;
        }
    }

    private static void AbmpSeven(DirectoryReader r)
    {
        Check(r.Word(4)=='7');
        long pos=12;
        for(int i=0;pos<r.Length;i++)
        {
            long size=r.Dword(pos);pos+=4;
            if(size==0)break;
            Check(size<=r.Length-pos);
            string name=i==0?r.Stem+"#0.dat":r.Auto($"{r.Stem}#{i}",pos,size);
            r.Add(name,pos,size);pos+=size;
        }
    }

    private static void SeraphVoice(DirectoryReader r)
    {
        int count=Count(r.Word(0));long first=r.Dword(2), data=2+count*4L;
        bool wave=first>=data && first<r.Length;
        if(!wave)data=6+count*12L;
        for(int i=0;i<count;i++)
        {
            long pos=wave?r.Dword(2+i*4L):r.Dword(6+i*12L);
            long size=wave?(i+1==count?r.Length:r.Dword(6+i*4L))-pos:r.Dword(10+i*12L);
            Check(pos>=data && size>0);
            r.Add($"{i:D5}"+(wave?".wav":".ogg"),pos,size);
        }
    }

    private static void TopCatFirst(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        uint table=r.Dword(8), nameAt=r.Dword(12);
        Check(table>=16 && table+4L*(count+1)<=nameAt && nameAt<r.Length);
        var bytes=r.Read(nameAt,checked((int)(r.Length-nameAt)));
        int cursor=0;
        for(int i=0;i<count;i++)
        {
            Check(cursor<bytes.Length);
            var rest=bytes.AsSpan(cursor);
            int len=rest.IndexOf((byte)0);Check(len is >0 and <=1024);
            for(int j=0;j<len;j++)rest[j]=unchecked((byte)(rest[j]-0x57));
            string name=CString(rest[..len]);cursor+=len+1;
            long here=unchecked(r.Dword(table+4L*i)-(table<<((i&7)+8)));
            long end=r.Dword(table+4L*(i+1));
            if(i+1<count)end=unchecked((uint)end-(table<<(((i+1)&7)+8)));
            Check(here>=table+4L*(count+1) && end>here && end<=nameAt);
            r.Add(name,here,end-here);
        }
        Check(bytes.AsSpan(cursor).IndexOfAnyExcept((byte)0)<0);
    }

    private static void AiFiveDat(DirectoryReader r)
    {
        uint layout=r.Dword(4);int count=Count(r.Dword(0)^layout);
        byte key=(byte)r.Byte(35);long minimum=8+count*28L;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(8+28L*i,28);
            long size=U32(row)^layout,pos=U32(row.AsSpan(4))^layout;
            Check(pos>=minimum);
            var name=row.AsSpan(8);
            for(int j=0;j<name.Length;j++)name[j]^=key;
            int term=name.IndexOf((byte)0);Check(term>0);
            foreach(byte value in name[..term])Check(value>=32);
            r.Add(CString(name),pos,size);
        }
    }

    private static void Dmotion(DirectoryReader r)
    {
        Check(At(r.Read(16,4),[46,92,92,92]));
        int groups=Count(r.Word(22));Check(groups<=256);
        long table=r.Dword(24);
        Check(table>=28 && table+groups*16L<=r.Length);
        for(int i=0;i<groups;i++)
        {
            var group=r.Read(table+i*16L,16);
            string ext=CString(group.AsSpan(0,4));
            Check(ext.StartsWith('.') && ext.Length>1);
            int count=U16(group.AsSpan(6));
            long first=U32(group.AsSpan(8));
            for(int j=0;j<count;j++)
            {
                var row=r.Read(first+j*16L,16);
                r.Add(CString(row.AsSpan(0,8)).TrimEnd()+ext,U32(row.AsSpan(8)),U32(row.AsSpan(12)));
            }
        }
    }

    private static void HotDirectory(DirectoryReader r)
    {
        Check(r.Dword(4)==0);
        int count=Count(r.Dword(12));long index=r.Dword(8),tableEnd=index+4L*count;
        Check(index>32 && tableEnd<=r.Length);
        long pos=32L+r.Dword(index);
        for(int i=0;i<count;i++)
        {
            long next=i+1==count?tableEnd:32L+r.Dword(index+4L*(i+1));
            Check(pos<index && next>pos);
            string name=$"{r.Stem}#{i:D5}";
            if(!At(r.Read(pos,3),"HOT"u8))name=r.Auto(name,pos,next-pos);
            r.Add(name,pos,next-pos);pos=next;
        }
    }

    private static void CmbVoices(DirectoryReader r)
    {
        int count=Count(r.Dword(36));long min=44+4L*count;
        Check(r.Dword(0)==min && min<=r.Length);
        long offset=r.Dword(40);
        for(int i=0;i<count;i++)
        {
            long next=r.Dword(44+i*4L);
            Check(offset>=min && next>offset);
            r.Add($"{r.Stem}#{i:D5}",offset,next-offset);offset=next;
        }
        Check(offset==r.Length);
    }

    private static void WestGate(DirectoryReader r,string kind)
    {
        long table=kind switch { "UCA"=>16,"UWF"=>0x14f0,_=>0 };
        long first=r.Dword(table+12);
        int count;
        if(kind=="UCA"){Check(r.Dword(0)==0);count=Count(r.Dword(4));}
        else count=Whole(first-table,16);
        Check(first>=table+count*16L && first<r.Length);
        long offset=first;string? last=null;
        for(int i=0;i<count;i++)
        {
            string name=CString(r.Read(table+i*16L,12));
            Check(name!=last && name.IndexOfAny(Path.GetInvalidFileNameChars())<0);
            long end=i+1==count?r.Length:r.Dword(table+12L+16L*(i+1));
            Check(end>offset);
            Storage mode=Storage.Plain;
            if(kind=="UWF")
            {
                int fmt=r.Word(offset);
                if(fmt>=16 && fmt+6L<end-offset)
                {
                    long pcm=r.Dword(offset+2+fmt);
                    if(pcm<=end-offset-6-fmt)mode=Storage.WestGateWave;
                }
            }
            if(kind=="UCA" && r.Dword(offset)==40)mode=Storage.Dib;
            r.Add(name,offset,end-offset,mode);last=name;offset=end;
        }
    }

    private static byte[] PrefixMask(byte[] data,byte[] mask)
    {
        for(int i=0;i<Math.Min(64,data.Length);i++)data[i]^=mask[i%mask.Length];
        return data;
    }

    private static byte[] WestGateWave(byte[] data)
    {
        int fmt=U16(data), at=2+fmt;
        int size=checked((int)U32(data.AsSpan(at)));
        byte[] output=new byte[28+fmt+size];
        "RIFF"u8.CopyTo(output);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4),output.Length-8);
        "WAVEfmt "u8.CopyTo(output.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(16),fmt);
        data.AsSpan(2,fmt).CopyTo(output.AsSpan(20));
        "data"u8.CopyTo(output.AsSpan(20+fmt));
        data.AsSpan(at,size+4).CopyTo(output.AsSpan(24+fmt));
        return output;
    }

    private static byte[] WrapDib(byte[] data)
    {
        Check(data.Length>=40 && U32(data)==40);
        int bits=U16(data.AsSpan(14));
        Check(bits is 1 or 4 or 8 or 24 or 32 && U32(data.AsSpan(16))==0);
        uint count=U32(data.AsSpan(32));
        if(count==0 && bits<=8)count=1u<<bits;
        Check(count<=256 && 40+4L*count<=data.Length);
        byte[] output=new byte[data.Length+14];
        "BM"u8.CopyTo(output);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(2),output.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(10),54+4*count);
        data.CopyTo(output,14);
        return output;
    }
}
