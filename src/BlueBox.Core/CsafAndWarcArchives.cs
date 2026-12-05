using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const int CsafSectorSize=4096;

    private static void ReadCsafArchive(DirectoryReader reader)
    {
        var h=reader.Read(0,32).AsSpan();
        uint flags=U32(h[4..]);
        Check(At(h,"CSAF"u8) && (flags&0x7fffffffu)==0x10000);
        int count=Count(U32(h[8..]));
        int indexSize=((count*24+31)&-CsafSectorSize)+0xfe0;
        uint namesSize=U32(h[12..]);
        Check(namesSize>0 && (namesSize&1)==0 && namesSize<=32*1024*1024-indexSize);
        byte[] directory=reader.Read(32,indexSize+(int)namesSize);
        bool encrypted=(flags&0x80000000u)!=0;
        byte[]? key=null;
        if(encrypted)
        {
            Check((namesSize&15)==0);
            key=CsafMasterKey();
            using var aes=Aes.Create();
            aes.Key=CsafBlockKey(key,0);
            byte[] names=aes.DecryptCbc(directory.AsSpan(indexSize),"FamilyAdvSystem "u8,PaddingMode.None);
            names.CopyTo(directory,indexSize);
        }
        Check(MD5.HashData(directory).AsSpan().SequenceEqual(h[16..]));
        int nameAt=indexSize;
        long minimum=32L+directory.Length;
        for(int i=0;i<count;i++)
        {
            var row=directory.AsSpan(16+24*i,24);
            long offset=(long)U32(row)<<12,length=U32(row[4..]);
            int end=nameAt;
            while(end<=directory.Length-2 && end-nameAt<=2048 && U16(directory.AsSpan(end))!=0)end+=2;
            Check(end>nameAt && end<=directory.Length-10 && end-nameAt<=2048);
            string name=Unicode.GetString(directory,nameAt,end-nameAt);
            nameAt=end+10;
            Check(offset>=minimum || length==0 && offset==0);
            if(encrypted && length>0)
                Check(offset+((length+CsafSectorSize-1)&-CsafSectorSize)<=reader.Length);
            reader.Add(name,offset,length,encrypted && length>0?Storage.CsafAes:Storage.Plain,mask:key);
        }
    }

    private static byte[] CsafMasterKey()
    {
        byte[] password=Unicode.GetBytes("江ノ島の南");
        var key=new byte[32];
        MD5.HashData(password,key);
        MD5.HashData(password.AsSpan(1,password.Length-2),key.AsSpan(16));
        return key;
    }

    private static byte[] CsafBlockKey(ReadOnlySpan<byte> master,long sector)
    {
        int rotate=(int)(sector&7),start=(int)((sector>>3)&15);
        Span<byte> seed=stackalloc byte[16];
        var key=new byte[32];
        for(int half=0;half<32;half+=16)
        {
            for(int i=0;i<seed.Length;i++)
            {
                byte value=master[half+((start+i)&15)];
                seed[i]=(byte)((value<<rotate)|(value>>(8-rotate)));
            }
            MD5.HashData(seed,key.AsSpan(half));
        }
        return key;
    }

    private static byte[] RestoreCsafEntry(DirectoryReader reader,Entry entry,CancellationToken token)
    {
        Check(entry.Length<=LegacyCompression.MaxOutput);
        var output=new byte[(int)entry.Length];
        Span<byte> plain=stackalloc byte[CsafSectorSize];
        using var aes=Aes.Create();
        for(int i=0;i<output.Length;i+=CsafSectorSize)
        {
            token.ThrowIfCancellationRequested();
            long offset=entry.Offset+i;
            byte[] cipher=reader.Read(offset,CsafSectorSize);
            aes.Key=CsafBlockKey(entry.Buffer!,offset>>12);
            aes.DecryptCbc(cipher,"FamilyAdvSystem "u8,plain,PaddingMode.None);
            plain[..Math.Min(CsafSectorSize,output.Length-i)].CopyTo(output.AsSpan(i));
        }
        return output;
    }

    private static void ReadLegacyWarc(DirectoryReader reader,bool forest)
    {
        var h=reader.Read(0,12).AsSpan();
        Check(At(h,forest?"WARC 1.0"u8:"WARC 1.1"u8));
        uint position=U32(h[8..])^(forest?0u:0xf182ad82u);
        Check(position>=12 && position<reader.Length);
        int rowSize=forest?24:40;
        int bytes=(int)Math.Min(reader.Length-position,forest?0xc000:8192*40);
        Check(bytes%rowSize==0);
        var table=reader.Read(position,bytes);
        if(forest)MaskArchiveBytes(table,[0xfe,0xe5],0,reader.Cancellation);
        else
        {
            for(int i=0;i<bytes;i+=4)
            {
                if((i&0xffff)==0)reader.Cancellation.ThrowIfCancellationRequested();
                var field=table.AsSpan(i,4);
                BinaryPrimitives.WriteUInt32LittleEndian(field,U32(field)^position);
            }
        }
        var used=new HashSet<string>(StringComparer.Ordinal);
        for(int at=0;at<bytes;at+=rowSize)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row=table.AsSpan(at,rowSize);
            uint offset=U32(row[16..]),size=U32(row[20..]);
            if(!forest && (row[0]==0 || row[0]>=0x80))continue;
            Check(offset>=12 && offset<=position && size<=position-offset);
            string name=CString(row[..16]);
            if(!forest && !used.Add(name))continue;
            Storage storage=Storage.Plain;
            if(size>8)
            {
                var sample=reader.Read(offset,8);
                if(forest && At(sample,"Ylz"u8))storage=Storage.WarcForest;
                else if(!forest && (At(sample,"YH1"u8) || At(sample,"YLZ"u8) || At(sample,"YPK"u8)))storage=Storage.WarcRio;
            }
            reader.Add(name,offset,size,storage);
        }
    }

    private static byte[] RestoreLegacyWarc(byte[] member,Entry entry,CancellationToken token)
    {
        int length=OutputLength(U32(member.AsSpan(4)));
        if(entry.Method==Storage.WarcForest)
        {
            member=member[8..];
            MaskArchiveBytes(member,[0xe6],0,token);
            return ExpandWarcLz(member,length,true,token);
        }

        var body=member.AsSpan(8);
        if(At(member,"YPK"u8))
        {
            if(member[3]!=0)MaskWarcWords(body,~0x4b4d4b4du,false,token);
            return LegacyCompression.Inflate(body,token,length);
        }
        if(At(member,"YH1"u8))
        {
            if(member[3]!=0)
                MaskWarcWords(body[..(body.Length&~3)],0x6393528e^0x4b4d,false,token);
            var bits=new byte[(body.Length+3)&~3];
            body.CopyTo(bits);
            for(int i=0;i<bits.Length;i+=4)bits.AsSpan(i,4).Reverse();
            return LegacyCompression.Huffman(bits,length,token);
        }
        if(member[3]!=0)MaskWarcWords(body,0x4b4d4b4d,true,token);
        return ExpandWarcLz(body,length,false,token);
    }

    private static void MaskWarcWords(Span<byte> bytes,uint key,bool shiftedTail,CancellationToken token)
    {
        int wordEnd=bytes.Length&~3;
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int shift=i<wordEnd || shiftedTail?(i&3)*8:0;
            bytes[i]^=(byte)(key>>shift);
        }
    }

    private ref struct WarcControls(ReadOnlySpan<byte> input,bool littleEndian)
    {
        private readonly ReadOnlySpan<byte> _input=input;
        private int _at,_remaining;
        private uint _word;

        internal int Byte()
        {
            Check(_at<_input.Length);
            return _input[_at++];
        }

        internal bool Flag()
        {
            if(_remaining==0)Refill();
            bool bit=(_word&(littleEndian?1u:0x80000000u))!=0;
            _word=littleEndian?_word>>1:_word<<1;
            if(--_remaining==0)Refill();
            return bit;
        }

        internal int Bits(int count)
        {
            int value=0;
            for(int i=0;i<count;i++)value=(value<<1)|(Flag()?1:0);
            return value;
        }

        private void Refill()
        {
            int width=littleEndian?2:4;
            Check(_at<=_input.Length-width);
            _word=littleEndian?(uint)U16(_input[_at..]):U32(_input[_at..]);
            _at+=width;
            _remaining=width*8;
        }
    }

    private static byte[] ExpandWarcLz(ReadOnlySpan<byte> input,int size,bool forest,CancellationToken token)
    {
        var bits=new WarcControls(input,forest);
        var output=new byte[size];
        for(int write=0;write<size;)
        {
            if((write&0xffff)==0)token.ThrowIfCancellationRequested();
            if(bits.Flag())
            {
                output[write++]=(byte)bits.Byte();
                continue;
            }
            var (offset,count)=forest?WarcForestReference(ref bits):WarcRioReference(ref bits);
            if(count==0)break;
            Check(offset<0 && -offset<=write && count<=size-write);
            for(int i=0;i<count;i++,write++)output[write]=output[write+offset];
        }
        return output;
    }

    private static (int Offset,int Count) WarcForestReference(ref WarcControls bits)
    {
        if(!bits.Flag())
        {
            int count=bits.Bits(2)+2;
            return(bits.Byte()-256,count);
        }
        int lo=bits.Byte(),hi=bits.Byte();
        int offset=lo|((hi&~7)<<5)|-0x2000;
        int length=hi&7;
        if(length!=0)return(offset,length+2);
        int extra=bits.Byte();
        return(offset,extra==0?0:extra+9);
    }

    private static (int Offset,int Count) WarcRioReference(ref WarcControls bits)
    {
        bool longMatch=bits.Flag();
        int low=bits.Byte(),offset=low-0x10000,upper=0xff;
        if(!longMatch)
        {
            if(bits.Flag())upper=(0xf7+bits.Bits(3))&255;
            else if(low==255)return(0,0);
            return(offset+(upper<<8),2);
        }
        if(bits.Flag())upper=(upper<<1)|bits.Bits(1);
        else if(bits.Flag()){upper=(upper<<1)|bits.Bits(1);offset-=0x200;}
        else if(bits.Flag()){upper=(upper<<2)|bits.Bits(2);offset-=0x400;}
        else if(bits.Flag()){upper=(upper<<3)|bits.Bits(3);offset-=0x800;}
        else {upper=(upper<<4)|bits.Bits(4);offset-=0x1000;}
        int count=bits.Flag()?3:bits.Flag()?4:bits.Flag()?5+bits.Bits(1):bits.Flag()?7+bits.Bits(2):
            bits.Flag()?11+bits.Bits(3):19+bits.Byte();
        return(offset+((upper&255)<<8),count);
    }
}
