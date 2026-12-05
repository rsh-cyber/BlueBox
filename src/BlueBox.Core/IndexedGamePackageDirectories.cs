using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadIndexedGamePackage(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "NEKOPACK/3": ReadNeko3Directory(r);break;
            case "AXR": ReadAxrDirectory(r);break;
            case "ARC/MICROVISION": ReadMicroVisionDirectory(r);break;
            case "G/GML": ReadGmlDirectory(r);break;
            case "PAK/MD002": ReadMd002Directory(r);break;
            case "PKZ": ReadPkzDirectory(r);break;
            case "CG/DESERT": ReadDesertDirectory(r);break;
            case "CMP": ReadGameSystemCmp(r);break;
            default:ReadProfiledDatabase(r,tag);break;
        }
    }

    private static void ReadNeko3Directory(DirectoryReader r)
    {
        Check(r.Length>1052);
        uint initial=r.Dword(12);
        var key=r.Read(16,1024);
        for(int i=0;i<3+(int)(initial%7);i++)Neko3Transform(key,key,(ushort)initial,true);
        int indexSeed=r.Word(0x410);
        var info=r.Read(0x414,8);
        Neko3Transform(info,key,indexSeed,false);
        long countBytes=U32(info),start=0x41c+countBytes;
        Check(countBytes>=4 && start<r.Length);
        var data=r.Read(0x41c,checked((int)countBytes));
        Neko3Transform(data,key,indexSeed,false,r.Cancellation);
        int dirCount=Count(U32(data)),pos=4;
        for(int d=0;d<dirCount;d++)
        {
            Check(pos<data.Length);
            int nameSize=data[pos++];
            Check(nameSize>0 && nameSize<=data.Length-pos-4);
            string folder=CatalogArchives.SafeName(CString(data.AsSpan(pos,nameSize)));
            pos+=nameSize;
            int files=Count(U32(data.AsSpan(pos)));
            pos+=4;
            for(int i=0;i<files;i++)
            {
                Check(pos<=data.Length-2);
                pos++;
                nameSize=data[pos++];
                Check(nameSize>0 && nameSize<=data.Length-pos-4);
                string name=folder+"/"+CString(data.AsSpan(pos,nameSize));
                pos+=nameSize;
                long offset=start+U32(data.AsSpan(pos));
                pos+=4;
                Check(offset<=r.Length-12);
                int seed=r.Word(offset);
                var h=r.Read(offset+4,8);
                Neko3Transform(h,key,seed,false);
                r.Add(name,offset+12,U32(h),Storage.Neko3Words,channels:seed,mask:key);
            }
        }
        Check(pos==data.Length);
    }

    private static void Neko3Transform(Span<byte> data,ReadOnlySpan<byte> key,int seed,bool initializing,CancellationToken token=default)
    {
        for(int pos=0;pos<=data.Length-4;pos+=4)
        {
            if((pos&0xffff)==0)token.ThrowIfCancellationRequested();
            seed=(seed+0xc3)&511;
            uint stored=U32(data[pos..]),plain=stored^U32(key[seed..]);
            seed+=(ushort)(initializing?stored:plain);
            BinaryPrimitives.WriteUInt32LittleEndian(data[pos..],plain);
        }
    }

    private static uint AxrMix(uint v)
    {
        v^=(v&4095)<<17;
        return ~(v^(v<<18|v>>15));
    }

    private static void AxrWords(Span<byte> b,uint key,CancellationToken token)
    {
        for(int i=0;i<=b.Length-4;i+=4)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            key=AxrMix(key);
            uint value=U32(b[i..])^key;
            BinaryPrimitives.WriteUInt32LittleEndian(b[i..],value);
            key=unchecked(key+value);
        }
    }

    private static void ReadAxrDirectory(DirectoryReader r)
    {
        var h=r.Read(0,16);
        uint key=U32(h.AsSpan(4)),mix=AxrMix(AxrMix(U32(h.AsSpan(8))^U32(h)));
        uint size=mix^key,expected=U32(h.AsSpan(12))^AxrMix(mix);
        int check=h[4];
        for(int i=1;i<8;i++)check^=(h[4+i]>>i | h[4+i]<<(8-i))&255;
        Check(size>=9 && size<=r.Length-16 && size<=32*1024*1024 && check==expected);
        byte[] index=new byte[(size+4)&~3u];
        r.Read(16,(int)size).CopyTo(index,0);
        AxrWords(index,size,r.Cancellation);
        index[size]=0;
        byte[] lookup=new byte[1024];
        AxrWords(lookup,key,r.Cancellation);
        int pos=0;
        long boundary=16L+size;
        while(pos+8<size)
        {
            string name;
            int end=index.AsSpan(pos+8).IndexOf((byte)0);
            if(end==0)break;
            Check(end>0 && pos+8+end<=size);
            name=CString(index.AsSpan(pos+8,end));
            long at=U32(index.AsSpan(pos)),length=U32(index.AsSpan(pos+4));
            Check(at>=boundary);
            r.Add(name,at,length,Storage.RepeatingMask,mask:lookup);
            pos+=8+((end+4)&~3);
        }
    }

    private static uint SpreadUInt32(DirectoryReader r,long offset,int spacing)
    {
        uint result=0;
        for(int i=0;i<4;i++)result|=(uint)r.Byte(offset+spacing*i)<<(8*i);
        return result;
    }

    private static void ReadMicroVisionDirectory(DirectoryReader r)
    {
        int count=Count(SpreadUInt32(r,13,12));
        long baseAt=SpreadUInt32(r,4,12),names=SpreadUInt32(r,8,12);
        long length=names!=0?SpreadUInt32(r,9,12):SpreadUInt32(r,6,12);
        if(names==0)names=SpreadUInt32(r,7,12);
        long limit=(names+length+127)&~127L;
        Check(baseAt>=50 && names>=baseAt+32L*count && limit>=64 && limit<r.Length && length>0);
        for(int i=0;i<count;i++)
        {
            long entry=baseAt+32L*i,label=SpreadUInt32(r,entry+2,7),labelLength=SpreadUInt32(r,entry+3,7);
            long at=SpreadUInt32(r,entry+4,7),size=SpreadUInt32(r,entry+5,7);
            uint expanded=SpreadUInt32(r,entry+6,7);
            Check(label>=names && labelLength>0 && labelLength<=1024 && label<=names+length-labelLength && at>=limit);
            string name=CString(r.Read(label,(int)labelLength));
            bool packed=expanded!=size;
            r.Add(name,at,size,packed?Storage.MicroVisionLz:Storage.Plain,packed?OutputLength(expanded):0);
        }
    }

    private static void ReadGmlDirectory(DirectoryReader r)
    {
        Check(r.Length>20 && At(r.Read(4,4),"ARC\0"u8));
        long baseAt=r.Dword(8),packed=r.Dword(16);
        int unpacked=OutputLength(r.Dword(12));
        Check(baseAt>=20+packed && baseAt<=r.Length && packed>0 && unpacked>=260);
        byte[] code=r.Read(20,checked((int)packed));
        for(int i=0;i<code.Length;i++)code[i]^=255;
        byte[] table=ReadIndexedGameLz(code,unpacked,GameLzMode.Gml,[],r.Cancellation);
        int count=Count(U32(table.AsSpan(256))),pos=260;
        for(int i=0;i<count;i++)
        {
            Check(pos<=table.Length-16);
            long n=U32(table.AsSpan(pos));
            pos+=4;
            Check(n>0 && n<=1024 && n<=table.Length-pos-12);
            string name=CString(table.AsSpan(pos,(int)n));
            pos+=(int)n;
            long at=baseAt+U32(table.AsSpan(pos)),size=U32(table.AsSpan(pos+4));
            Check(size>=4);
            r.Add(name,at,size,Storage.GmlTable,mask:table[..256],channels:unchecked((int)U32(table.AsSpan(pos+8))));
            pos+=12;
        }
        Check(pos==table.Length);
    }

    private static void ReadMd002Directory(DirectoryReader r)
    {
        Check(r.Length>40 && r.Byte(4)=='2' && At(r.Read(33,3),"00V"u8));
        int version=r.Byte(32)-'0',count=Count(r.Dword(36));
        Check(version is >=1 and <=9);
        long directoryEnd=40+48L*count;
        Check(directoryEnd<r.Length);
        bool raw=version is 1 or 5,invert=version is >=5 and <=8;
        uint key=raw?0:version is 2 or 6?uint.MaxValue:r.Dword(28);
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(40+48L*i,48);
            if(version is 4 or 8 or 9)
                for(int j=0;j<28;j++)row[j]^=(byte)(key>>(8*(j&3)));
            uint at=U32(row.AsSpan(36))^key,expanded=U32(row.AsSpan(40))^key,size=U32(row.AsSpan(44))^key;
            if(!raw)
            {
                at=MdPosition(at,1);
                expanded=MdPosition(expanded,2);
                size=MdPosition(size,3);
            }
            Check(at>=directoryEnd);
            bool compressed=U32(row.AsSpan(32))!=0;
            var method=(compressed,invert) switch
            {
                (true,true)=>Storage.Md002Payload,
                (true,false)=>Storage.Lzss,
                (false,true)=>Storage.Xor,
                _=>Storage.Plain
            };
            r.Add(CString(row.AsSpan(0,32)),at,size,method,compressed?OutputLength(expanded):0,255);
        }
        uint MdPosition(uint v,int n)=>version==9?((v&0xffffu)<<(16-n))|(v>>(16+n)):v>>n;
    }

    private static readonly Lazy<byte[]> PkzMask=new(()=>LoadEmbeddedKey("BlueBox.PkzCipher",28));

    private static byte[] LoadEmbeddedKey(string name,int length)
    {
        using var stream=typeof(LegacyArchives).Assembly.GetManifestResourceStream(name);
        Check(stream!=null && stream.Length==length);
        byte[] data=new byte[length];
        stream!.ReadExactly(data);
        return data;
    }

    private static void ReadPkzDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        long start=20+44L*count;
        Check(start<r.Length);
        byte[] index=r.Read(8,checked((int)(start-8)));
        var key=PkzMask.Value;
        PkzTransform(index,key,r.Cancellation);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(12+44*i,44);
            r.Add(CString(row[..32]),start+U32(row[36..]),U32(row[32..]),Storage.PkzPayload,mask:key);
        }
    }

    private static void PkzTransform(Span<byte> data,byte[] key,CancellationToken token)
    {
        for(int i=0;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[i]=(byte)(data[i]^key[i%key.Length]^128);
        }
    }

    private static string? DesertProgram(string archive)
    {
        string? folder=Path.GetDirectoryName(archive);
        string? parent=folder==null?null:Path.GetDirectoryName(folder);
        return parent==null?null:Path.Combine(parent,"DTime.exe");
    }

    private static string[]? ReadDesertNameTable(string? path,int count)
    {
        if(path==null || !File.Exists(path) || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return null;
        try
        {
            using var file=File.OpenRead(path);
            using var pe=new PEReader(file);
            var opt=pe.PEHeaders.PEHeader;
            if(opt==null || opt.ImageBase>0x49e348)return null;
            int rva=(int)(0x49e348-opt.ImageBase);
            var data=pe.GetSectionData(rva);
            if(data.Length<260L*count)return null;
            var lookup=new string[count];
            var reader=data.GetReader();
            for(int i=0;i<count;i++)lookup[i]=CString(reader.ReadBytes(260));
            return lookup;
        }
        catch(Exception e) when(e is IOException or BadImageFormatException or ArgumentOutOfRangeException or InvalidDataException or System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    private static void ReadDesertDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long start=4+4L*count;
        Check(start<r.Length);
        string? companion=DesertProgram(r.PathName);
        string[]? names=companion!=null && SafeFiles.Within(companion,r.Root)?ReadDesertNameTable(companion,count):null;
        long left=r.Dword(4);
        Check(left>start && left<r.Length);
        for(int i=0;i<count;i++)
        {
            long next=i+1==count?0:r.Dword(8+4L*i);
            long end=next==0?r.Length:next;
            Check(end-left>=1032 && end<=r.Length);
            int w=checked((int)r.Dword(left)),h=checked((int)r.Dword(left+4));
            Check(w>0 && h>0 && (long)w*h<=16*1024*1024 &&
                1032+((w+3)&~3)*1L*h<=end-left);
            r.Add(names?[i]??AssetOrdinal(r.Stem,i,4),left,end-left,Storage.DesertCg,frame:new(0,0,w,h,1));
            if(next==0)break;
            left=next;
        }
    }

    private static readonly Lazy<byte[][]> CmpKeys=new(()=>
    {
        using var stream=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.GameSystemCmpKeys");
        return stream==null?[]:JsonSerializer.Deserialize<byte[][]>(stream)??[];
    });

    private static void ReadGameSystemCmp(DirectoryReader r)
    {
        Check(r.Length>=16);
        uint stamp=r.Dword(r.Length-8);
        byte[]? key=stamp==0x4b434150u?null:CmpKeys.Value.FirstOrDefault(k=>k.Length>=4 && (U32(k)^stamp)==0x4b434150u);
        Check(stamp==0x4b434150u || key!=null);
        long entryAt=r.Dword(r.Length-4);
        Check(entryAt<=r.Length-12);
        int size=OutputLength(r.Dword(entryAt));
        long stored=r.Length-12-entryAt;
        Check(stored>0);
        byte[] data=r.Read(entryAt+4,checked((int)stored));
        if(key!=null)MaskArchiveBytes(data,key,0,r.Cancellation);
        byte[] index=ReadIndexedGameLz(data,size,GameLzMode.GameSystem,[],r.Cancellation);
        int pos=0;
        while(pos<index.Length)
        {
            Check(pos<=index.Length-5);
            long left=U32(index.AsSpan(pos));
            int length=2*index[pos+4];
            if(length==0)break;
            Check(pos<=index.Length-14-length);
            bool packed=index[pos+5]!=0;
            string name=CStringUtf16(index.AsSpan(pos+10,length));
            pos+=10+length;
            long right=U32(index.AsSpan(pos));
            Check(right>left && right<=entryAt);
            if(packed)
            {
                Check(right-left>=5);
                r.Add(name,left+4,right-left-4,Storage.GameSystemCmpLz,OutputLength(r.Dword(left)));
            }
            else r.Add(name,left,right-left);
        }
    }
}
