using System.Reflection.PortableExecutable;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static PEHeaders ArchivePeHeaders(DirectoryReader reader)
    {
        using var input=File.OpenRead(reader.PathName);
        using var pe=new PEReader(input);
        try
        {
            var headers=pe.PEHeaders;
            Check(headers.PEHeader!=null);
            return headers;
        }
        catch(BadImageFormatException ex){throw new InvalidDataException("封包的 PE 文件头无效",ex);}
    }

    private static long EvbArchiveBase(DirectoryReader reader)
    {
        if(At(reader.Read(0,4),"EVB\0"u8))return 0;
        Check(At(reader.Read(0,2),"MZ"u8));
        foreach(var section in ArchivePeHeaders(reader).SectionHeaders)
        {
            if(section.Name!=".enigma1")continue;
            long offset=section.PointerToRawData,length=section.SizeOfRawData;
            Check(offset>0 && offset<=reader.Length && length>=4 && length<=reader.Length-offset);
            for(long at=offset;at<=offset+length-4;)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                int size=(int)Math.Min(65536,offset+length-at);
                var area=reader.Read(at,size).AsSpan();
                int marker=area.IndexOf("EVB\0"u8);
                if(marker>=0)return at+marker;
                at+=size-3;
            }
        }
        throw new InvalidDataException("没有找到 EVB 容器标识");
    }

    private static void ReadEvbArchive(DirectoryReader reader)
    {
        long start=EvbArchiveBase(reader);
        var header=reader.Read(start,80).AsSpan();
        Check(At(header,"EVB\0"u8));
        long indexEnd=start+68+U32(header[64..]),listAt=start+79;
        Check(indexEnd>=listAt+4 && indexEnd<=reader.Length && indexEnd-listAt<=32*1024*1024);
        int count=Count(U32(header[76..]));
        var table=reader.Read(listAt,(int)(indexEnd-listAt)).AsSpan();
        var ancestors=new List<(string Path,int Remaining)>{("",count)};
        int cursor=0,visited=0;
        long payload=indexEnd;
        while(ancestors.Count!=0)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(++visited<=200000 && cursor<=table.Length-21 && ancestors.Count<=64);
            uint children=U32(table[(cursor+12)..]);
            cursor+=16;
            string local=EvbName(table,ref cursor);
            var parent=ancestors[^1];
            Check(parent.Remaining>0 && cursor<table.Length);
            ancestors[^1]=(parent.Path,parent.Remaining-1);
            string name=CatalogArchives.SafeName(parent.Path+local);
            byte node=table[cursor++];
            if(node==2)
            {
                Check(cursor<=table.Length-53);
                uint unpacked=U32(table[(cursor+2)..]),stored=U32(table[(cursor+49)..]);
                var method=unpacked==stored?Storage.Plain:Storage.EvbAplib;
                reader.Add(name,payload,stored,method,method==Storage.Plain?0:OutputLength(unpacked));
                payload+=stored;
                cursor+=53;
            }
            else
            {
                Check(node==3 && children<=200000 && cursor<=table.Length-25);
                ancestors.Add((name+"/",(int)children));
                cursor+=25;
            }
            while(ancestors.Count!=0 && ancestors[^1].Remaining==0)ancestors.RemoveAt(ancestors.Count-1);
        }
        Check(table.Length-cursor<=4);
    }

    private static string EvbName(ReadOnlySpan<byte> index,ref int cursor)
    {
        int start=cursor;
        while(cursor<=index.Length-2 && cursor-start<=2048)
        {
            if(U16(index[cursor..])==0)
            {
                Check(cursor>start);
                string value=Unicode.GetString(index[start..cursor]);
                cursor+=2;
                return value;
            }
            cursor+=2;
        }
        throw new InvalidDataException("EVB 目录名称无效");
    }

    private static byte[] RestoreEvbMember(ReadOnlySpan<byte> input,int size,CancellationToken token)
    {
        Check(input.Length>=20);
        int header=checked((int)U32(input));
        Check(header>=20 && header<=input.Length && (header-8)%12==0);
        byte[] output=new byte[size];
        int at=header,write=0;
        for(int i=8;i<header;i+=12)
        {
            token.ThrowIfCancellationRequested();
            int stored=checked((int)U32(input[i..]));
            Check(stored>0 && stored<=input.Length-at);
            write+=ExpandAplibBlock(input.Slice(at,stored),output.AsSpan(write),token);
            at+=stored;
        }
        Check(at==input.Length && write==size);
        return output;
    }

    private static int ExpandAplibBlock(ReadOnlySpan<byte> input,Span<byte> output,CancellationToken token)
    {
        Check(!output.IsEmpty);
        var bits=new AplibInput(input);
        output[0]=(byte)bits.Byte();
        int write=1,saved=0;
        bool priorMatch=false;
        for(;;)
        {
            if((write&0xffff)==0)token.ThrowIfCancellationRequested();
            if(!bits.Bit())
            {
                Check(write<output.Length);
                output[write++]=(byte)bits.Byte();
                priorMatch=false;
                continue;
            }
            int distance,amount;
            if(!bits.Bit())
            {
                int prefix=bits.Gamma();
                bool repeat=!priorMatch && prefix==2;
                if(repeat)distance=saved;
                else
                {
                    int prefixBase=priorMatch?2:3;
                    Check(prefix>=prefixBase && prefix-prefixBase<=(int.MaxValue>>8));
                    distance=((prefix-prefixBase)<<8)|bits.Byte();
                }
                amount=bits.Gamma();
                if(!repeat)amount+=distance>=32000?2:distance>=1280?1:distance<128?2:0;
            }
            else if(!bits.Bit())
            {
                int pair=bits.Byte();
                distance=pair>>1;
                if(distance==0)return write;
                amount=2+(pair&1);
            }
            else
            {
                distance=0;
                for(int i=0;i<4;i++)distance=(distance<<1)|(bits.Bit()?1:0);
                Check(write<output.Length && distance<=write);
                byte value=distance==0?(byte)0:output[write-distance];
                output[write++]=value;
                priorMatch=false;
                continue;
            }
            Check(distance>0 && distance<=write && amount<=output.Length-write);
            for(int i=0;i<amount;i++,write++)output[write]=output[write-distance];
            saved=distance;
            priorMatch=true;
        }
    }

    private ref struct AplibInput(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes=bytes;
        private int _position,_remaining,_flags;

        internal int Byte()
        {
            Check(_position<_bytes.Length);
            return _bytes[_position++];
        }

        internal bool Bit()
        {
            if(_remaining==0){_flags=Byte();_remaining=8;}
            return (_flags&(1<<--_remaining))!=0;
        }

        internal int Gamma()
        {
            int value=1;
            do
            {
                Check(value<=LegacyCompression.MaxOutput/2);
                value=(value<<1)|(Bit()?1:0);
            }while(Bit());
            return value;
        }
    }
}
