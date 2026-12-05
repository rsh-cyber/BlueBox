namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadResourcePack(DirectoryReader reader,string tag)
    {
        switch(tag)
        {
            case "DM":DigitalMonkey(reader);break;
            case "PAC/TERIOS":TeriosResources(reader);break;
            case "AR2/NEON":NeonRecords(reader);break;
            case "AR2/IDX":KasaneIndex(reader);break;
            case "WAG/IAF":HexenhausDirectory(reader);break;
            case "PCD/NEJII":NejiiPcm(reader);break;
            case "PAK/MINA/BMP":case "PAK/MINA/SPT":case "PAK/MINA/WAV":MinaRecords(reader,tag);break;
            case "ABB/RAW":PatisserieImages(reader);break;
            case "MNG/FRAMES":MngArchive(reader);break;
            default:FormatImagePackDirectory(reader,tag);break;
        }
    }

    private static void DigitalMonkey(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        long minimum=4+44L*count;
        Check(minimum<reader.Length);
        for(long pos=4;pos<minimum;pos+=44)
        {
            byte[] row=reader.Read(pos,44);
            uint expanded=U32(row.AsSpan(32));
            long length=U32(row.AsSpan(36)),offset=U32(row.AsSpan(40));
            Check(offset>=minimum && length>0);
            reader.Add(CString(row.AsSpan(0,32)),offset,length,Storage.Zlib,expanded==0?0:OutputLength(expanded));
        }
    }

    // The shared Terios PAC mask is generated from this Shift JIS format parameter.
    private static readonly Lazy<byte[]> TeriosMask=new(()=>Japanese.GetBytes(
        "パブロ・ディエゴ・ホセ・フランチスコ・ド・ポール・ジャン・ネボムチェーノ・クリスバン・ クリスピアノ・ド・ラ・ンチシュ・トリニダット・ルイス・イ・ピカソのシプリアーノ･サンティシマ･トリニダードは三位一体の事だったりする")
        .Select(b=>unchecked((byte)~b)).ToArray());

    private static void TeriosResources(DirectoryReader reader)
    {
        const int first=0x40000;
        Check(reader.Length>first);
        for(int row=0;row<first;row+=32)
        {
            byte[] index=reader.Read(row,32);
            if(index[0]==32)return;
            int size=index.AsSpan(0,24).IndexOf((byte)32);
            Check(size>0 && row+32<first && index.AsSpan(0,size).IndexOfAnyInRange((byte)0,(byte)31)<0);
            string name=Japanese.GetString(index,0,size);
            long offset=first+(long)U32(index.AsSpan(24)),length=U32(index.AsSpan(28));
            Check(length>0 && offset<=reader.Length-length);
            if(reader.Byte(offset)==0)reader.Add(name,offset+1,length-1,Storage.RepeatingMask,mask:TeriosMask.Value);
            else reader.Add(name,offset,length);
        }
        throw new InvalidDataException("Terios PAC 目录缺少末尾条目");
    }

    private const byte Ar2Mask=0x55;
    private const uint Ar2WordMask=0x55555555;

    private static void NeonRecords(DirectoryReader reader)
    {
        long at=0;
        while(at<=reader.Length-16)
        {
            long size=reader.Dword(at)^Ar2WordMask;
            long chars=reader.Dword(at+12)^Ar2WordMask;
            at+=16;
            if(size==0 && chars==0)continue;
            Check(chars is >0 and <=256);
            string name=Ar2Name(reader.Read(at,(int)chars));
            at+=chars;
            reader.Add(name,at,size,Storage.Xor,key:Ar2Mask);
            at+=size;
        }
        Check(at==reader.Length);
    }

    private static void KasaneIndex(DirectoryReader reader)
    {
        byte[] index=Sidecar(reader,reader.Stem+".idx");
        Check(index.Length>=4);
        int count=Count(U32(index));
        long at=4;
        for(int i=0;i<count;i++)
        {
            Check(at<=index.Length-20);
            var h=index.AsSpan((int)at,20);
            long stored=U32(h),chars=U32(h[12..]),offset=U32(h[16..]);
            at+=20;
            Check(chars is >0 and <=256 && chars<=index.Length-at);
            string name=Ar2Name(index.AsSpan((int)at,(int)chars));
            at+=chars;
            long inline=reader.Dword(offset+12)^Ar2WordMask;
            Check(inline is >0 and <=256);
            reader.Add(name,offset+16+inline,stored,Storage.Xor,key:Ar2Mask);
        }
        Check(at==index.Length);
    }

    private static string Ar2Name(Span<byte> data)
    {
        for(int i=0;i<data.Length;i++)data[i]^=Ar2Mask;
        return CString(data);
    }

    private static void HexenhausDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(6));
        long tableEnd=74+4L*count;
        Check(tableEnd<reader.Length);
        for(int i=0;i<count;i++)
        {
            long section=ReadNumber(74+4L*i);
            Check(section>=tableEnd && section<=reader.Length-10);
            if(!At(ReadDecoded(section,4),"DATA"u8))continue;
            int parts=Count(ReadNumber(section+4));
            long at=section+10,offset=0,size=0;
            string? name=null;
            for(int part=0;part<parts;part++)
            {
                byte[] h=ReadDecoded(at,8);
                uint length=U32(h.AsSpan(4));
                if(At(h,"FNNE"u8))
                {
                    int chars=checked((int)length)-2;
                    Check(chars is >0 and <=1024);
                    name=Japanese.GetString(ReadDecoded(at+10,chars));
                }
                else if(At(h,"IMGD"u8))
                {
                    offset=at;
                    size=16L+length;
                    Check(size<=reader.Length-at);
                }
                at+=10L+length;
                Check(at<=reader.Length);
            }
            if(size>0 && name!=null)reader.Add(name,offset,size,Storage.SwapNibbles);
        }

        uint ReadNumber(long pos)=>U32(ReadDecoded(pos,4));

        byte[] ReadDecoded(long pos,int size)
        {
            byte[] data=reader.Read(pos,size);
            for(int i=0;i<data.Length;i++)data[i]=SwapNibbles(data[i]);
            return data;
        }
    }
}
