using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly Lazy<byte[]> FrontWingFltTable=new(() =>
    {
        using var source=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.FrontWingFltTable")
            ??throw new InvalidDataException("FLT 查表数据缺失。");
        byte[] data=new byte[256];
        source.ReadExactly(data);
        Check(source.ReadByte()==-1 && data.Distinct().Count()==256);
        return data;
    });
    private static readonly Lazy<Encoding> NextonTitleText=new(()=>
        Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback));

    private static FileInfo? NextonListFile(string path)
    {
        if(Path.GetExtension(path).Equals(".lst",StringComparison.OrdinalIgnoreCase))return null;
        var file=new FileInfo(path+".lst");
        return file.Exists && file.Length is >=48 and <=16*1024*1024 &&
            (file.Attributes&FileAttributes.ReparsePoint)==0?file:null;
    }

    private static void ReadNextonList(DirectoryReader reader)
    {
        var companion=NextonListFile(reader.PathName)
            ??throw new InvalidDataException("Nexton 资源包找不到同名 .lst 目录。");
        var directory=File.ReadAllBytes(companion.FullName);
        Entry[]? moon=TryList(true),next=TryList(false);
        if(moon!=null && next!=null && !moon.SequenceEqual(next))
            throw new InvalidDataException("Nexton 的两种目录在同一文件上成立，需核对目录版本。");
        var entries=moon??next??throw new InvalidDataException("Nexton 的 .lst 目录或条目边界未通过验证。");
        foreach(var entry in entries)reader.Add(entry.Name,entry.Offset,entry.Length,entry.Method,key:entry.Key,role:entry.Role);

        Entry[]? TryList(bool moonScheme)
        {
            int column=moonScheme?44:76,maxName=moonScheme?36:64;
            byte key=moonScheme?(byte)0xCC:directory[3];
            if(key==0)return null;
            uint mask=(uint)key*0x01010101;
            uint rowCount=U32(directory)^mask;
            if(rowCount==0 || rowCount>200000 || 4L+column*rowCount>directory.Length)return null;
            var rows=new Entry[rowCount];
            try
            {
                for(int i=0;i<rows.Length;i++)
                {
                    reader.Cancellation.ThrowIfCancellationRequested();
                    var item=directory.AsSpan(4+i*column,column);
                    long at=U32(item)^mask,size=U32(item[4..])^mask;
                    if(at>reader.Length || size>reader.Length-at)return null;
                    byte[] filename=new byte[maxName];
                    int n=0;
                    for(;n<maxName && item[8+n]!=0;n++)filename[n]=item[8+n]==key?key:(byte)(item[8+n]^key);
                    string name=NextonTitleText.Value.GetString(filename,0,n);
                    byte payloadKey=0;
                    string role="";
                    if(!moonScheme)
                    {
                        int type=unchecked((int)U32(item[72..]));
                        ReadOnlySpan<string> extensions=["LST","SNX","BMP","PNG","WAV","OGG"];
                        if(type is >=0 and <6)name=Path.ChangeExtension(name,extensions[type]);
                        if(type==1)
                        {
                            payloadKey=unchecked((byte)(key+1));
                            role="script";
                        }
                    }
                    name=CatalogArchives.SafeName(name);
                    rows[i]=new(name,at,size,payloadKey==0?Storage.Plain:Storage.Xor,Key:payloadKey,Role:role);
                }
            }
            catch(Exception e) when(e is InvalidDataException or OverflowException or ArgumentException){return null;}
            return rows;
        }
    }

    private static void ReadFrontWingFlt(DirectoryReader reader)
    {
        Check(At(reader.Read(0,16),"LIB_PACKDATA0000"u8));
        int count=Count(reader.Dword(20)),length=checked(256*count);
        long dataStart=256L+length;
        Check(dataStart<=reader.Length);
        byte[] catalog=reader.Read(256,length,LegacyCompression.MaxOutput);
        if(reader.Dword(28)==1)
        {
            byte[] table=FrontWingFltTable.Value;
            for(int i=0;i<catalog.Length;i++)
            {
                if((i&65535)==0)reader.Cancellation.ThrowIfCancellationRequested();
                catalog[i]=table[catalog[i]];
            }
        }
        for(int i=0;i<count;i++)
        {
            var item=catalog.AsSpan(i*256,256);
            int n=0;
            while(n<232 && U16(item[n..])!=0)n+=2;
            Check(n>0);
            string name=Encoding.Unicode.GetString(item[..n]);
            long at=BinaryPrimitives.ReadInt64LittleEndian(item[248..]),lengthOnDisk=U32(item[240..]);
            Check(at>=dataStart);
            byte key=0;
            if(item[235]==1)
            {
                ulong value=(ulong)at;
                for(int j=0;j<8;j++,value>>=8)key^=(byte)value;
            }
            bool zip=item[234]==1;
            uint expanded=U32(item[244..]);
            int bytes=zip && expanded!=0?OutputLength(expanded):0;
            reader.Add(name,at,lengthOnDisk,zip?key==0?Storage.Zlib:Storage.FltZlib:key==0?Storage.Plain:Storage.Xor,
                expanded:bytes,key:key);
        }
    }

    private static byte[] RestoreFltZlib(byte[] stored,Entry item,CancellationToken token)
    {
        for(int i=0;i<stored.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            stored[i]^=item.Key;
        }
        return LegacyCompression.Inflate(stored,token,item.Expanded==0?null:item.Expanded);
    }

    private static void ReadAilDat(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        byte[] sizes=reader.Read(4,4*count);
        long at=4L+4*count;
        int matched=0;
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long length=U32(sizes.AsSpan(i*4));
            if(length==0 || length==uint.MaxValue)continue;
            Check(length<=reader.Length-at);
            string title=string.Concat(reader.Stem,"#",i.ToString("D5",CultureInfo.InvariantCulture));
            if(length<6)
            {
                reader.Add(title,at,length);
                at+=length;
                continue;
            }
            uint mark=reader.Dword(at);
            bool lz=(mark&65535)==1;
            int prefix=lz?6:mark==0 || length>=8 && At(reader.Read(at+4,4),"OggS"u8)?4:6;
            long start=at+prefix,stored=length-prefix;
            uint declared=lz?reader.Dword(at+2):0;
            var method=lz?Storage.Ail:Storage.Plain;
            string name=title;
            if(lz && (declared==0 || declared>LegacyCompression.MaxOutput))method=Storage.Unsupported;
            else
            {
                byte[] body=reader.Read(start,(int)Math.Min(stored,96));
                try
                {
                    byte[] head=lz?DecodeAil(body,(int)Math.Min(declared,16),reader.Cancellation):body;
                    name=ContentName(title,head,false);
                    if(IsAilRecognizedPayload(head))matched++;
                }
                catch(InvalidDataException) when(lz) { method=Storage.Unsupported; }
            }
            reader.Add(name,start,stored,method,method==Storage.Ail?(int)declared:0);
            at+=length;
        }
        long trailing=reader.Length-at;
        Check(trailing<=0x80000 && matched>0 &&
            (trailing==0 || reader.Read(at,(int)trailing).AsSpan().IndexOfAnyExcept((byte)0,(byte)255)<0 || matched>=2));
    }

    private static bool IsAilRecognizedPayload(ReadOnlySpan<byte> header)=>
        header.Length>=4 && U32(header)==0x474E5089 || header.StartsWith("OggS"u8) || header.StartsWith("BM"u8) ||
        header.StartsWith("RIFF"u8) && header.Length>=12 && header[8..].StartsWith("WAVE"u8) ||
        header.Length>=4 && U32(header)==0xBA010000;

    private static bool SafHeader(ReadOnlySpan<byte> head,long length)
    {
        if(head.Length<8 || U16(head[2..]) is 0 or >32767)return false;
        int version=head[1],count=U16(head[2..]);
        return version==5 && 4+32L*count<length ||
            version==6 && 8+16L*count+U32(head[4..])<length && U32(head[4..])>0;
    }

    private static void ReadRitsSaf(DirectoryReader reader)
    {
        var head=reader.Read(0,8);
        Check(SafHeader(head,reader.Length));
        int id=U16(head),count=U16(head.AsSpan(2)),version=id>>8;
        bool v6=version==6,masked=v6?(id&1)!=0:id==0x501;
        int width=v6?16:32,start=v6?8:4,off=v6?4:20;
        byte[] directory=reader.Read(start,count*width);
        byte[] names=v6?reader.Read(start+directory.Length,checked((int)U32(head.AsSpan(4)))):[];
        if(masked)
        {
            for(int i=0;i<directory.Length;i++)directory[i]^=(byte)((v6?239:223)+i%width);
            for(int i=0;i<names.Length;i++)names[i]^=unchecked((byte)(255-i));
        }
        long payload=start+(long)directory.Length+names.Length;
        bool rootDir=IsDirectory(0);
        if(rootDir)
        {
            string name=NameAt(0);
            Walk(name=="root"?"":name,unchecked((int)U32(directory.AsSpan(off))),
                unchecked((int)U32(directory.AsSpan(off+8))),0,false);
        }
        else Walk("",0,count,0,true);

        bool IsDirectory(int at)=>(directory[at+(v6?3:0)]&128)!=0;

        string NameAt(int at)
        {
            if(v6)
            {
                int path=(int)(U32(directory.AsSpan(at))&0x7fffffff);
                Check(path<names.Length);
                return CString(names.AsSpan(path),true);
            }
            byte[] name=directory.AsSpan(at,20).ToArray();
            name[0]&=127;
            return Japanese.GetString(name).TrimEnd('\0',' ');
        }

        void Walk(string dir,int first,int total,int depth,bool flat)
        {
            Check(depth<24 && first>=0 && total>=0 && total<=count-first);
            for(int i=first;i<first+total;i++)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                int at=i*width;
                var row=directory.AsSpan(at,width);
                if(IsDirectory(at))
                {
                    uint next=U32(row[off..]);
                    if(flat || next<first+total)continue;
                    Walk(Join(dir,NameAt(at)),checked((int)next),checked((int)U32(row[(off+8)..])),depth+1,false);
                }
                else
                {
                    long pos=(long)U32(row[off..])<<11,len=U32(row[(off+4)..]);
                    uint unpacked=U32(row[(off+8)..]);
                    Check(pos>=payload);
                    reader.Add(Join(dir,NameAt(at)),pos,len,
                        unpacked==0?Storage.Plain:(id&2)!=0?Storage.Lzss:Storage.Zlib,
                        unpacked==0?0:OutputLength(unpacked));
                }
            }
        }

        static string Join(string folder,string item)=>folder.Length==0?item:folder+"/"+item;
    }

    private static void ReadTailCaf(DirectoryReader reader)
    {
        var header=reader.Read(0,28);
        int count=Count(U32(header.AsSpan(8)));
        long rows=U32(header.AsSpan(12)),width=U32(header.AsSpan(16)),nameAt=U32(header.AsSpan(20));
        int nameSize=checked((int)U32(header.AsSpan(24)));
        long start=nameAt+nameSize;
        Check(rows>=28 && width>=count*20L && nameAt>=rows+width && start<=reader.Length);
        byte[] names=reader.Read(nameAt,nameSize),table=reader.Read(rows,count*20);
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var entry=table.AsSpan(20*i,20);
            int group=unchecked((int)U32(entry[4..])),part=checked((int)U32(entry[8..]));
            Check(part<names.Length);
            string leaf=CString(names.AsSpan(part),true);
            if(group>=0)
            {
                Check(group<names.Length);
                leaf=CString(names.AsSpan(group),true)+"/"+leaf;
            }
            long offset=start+U32(entry[12..]),stored=U32(entry[16..]);
            var method=stored>=4 && IsCafWrapped(reader.Dword(offset))?Storage.TailCaf:Storage.Plain;
            reader.Add(leaf,offset,stored,method);
        }
    }

    private static bool IsCafWrapped(uint signature)=>signature is 0x4E455250 or 0x30504643 or 0x00005048 or 0x00005052;

    private static byte[] ExpandTailCaf(byte[] input,CancellationToken token)
    {
        for(int depth=0;input.Length>=4 && IsCafWrapped(U32(input));depth++)
        {
            token.ThrowIfCancellationRequested();
            Check(depth<16 && input.Length>=12);
            uint type=U32(input);
            int count=OutputLength(U32(input.AsSpan(8)));
            input=type switch
            {
                0x00005048=>ReadCafHuffman(input,count,token),
                0x30504643=>ReadCafRecords(input,count,token),
                _=>ReadCafRuns(input,count,token)
            };
        }
        return input;
    }

    private static byte[] ReadCafRuns(ReadOnlySpan<byte> data,int count,CancellationToken token)
    {
        Check(data.Length>=16);
        byte marker=data[12];
        int source=16,written=0;
        byte[] target=new byte[count];
        while(written<count)
        {
            if((written&65535)==0)token.ThrowIfCancellationRequested();
            byte value=(byte)TakeCaf(data,ref source,1);
            if(value!=marker){target[written++]=value;continue;}
            int run=TakeCaf(data,ref source,1);
            Check(run<=count-written);
            if(run>2)value=(byte)TakeCaf(data,ref source,1);
            target.AsSpan(written,run).Fill(value);
            written+=run;
        }
        return target;
    }

    private static byte[] ReadCafRecords(ReadOnlySpan<byte> data,int count,CancellationToken token)
    {
        byte[] result=new byte[count];
        int source=12,at=0;
        while(at<count)
        {
            token.ThrowIfCancellationRequested();
            int op=TakeCaf(data,ref source,1);
            if(op==15)break;
            if(op==6)
            {
                int distance=TakeCaf(data,ref source,2),length=TakeCaf(data,ref source,2);
                Check(distance>0 && distance<=at && length<=count-at);
                for(int i=0;i<length;i++,at++)result[at]=result[at-distance];
                continue;
            }
            Check(op<=3);
            int run=TakeCaf(data,ref source,(op&1)==0?1:4);
            Check(run>=0 && run<=count-at);
            Span<byte> target=result.AsSpan(at,run);
            if(op<2)
            {
                Check(run<=data.Length-source);
                data.Slice(source,run).CopyTo(target);
                source+=run;
            }
            else target.Fill((byte)TakeCaf(data,ref source,1));
            at+=run;
        }
        return result;
    }

    private static byte[] ReadCafHuffman(ReadOnlySpan<byte> data,int total,CancellationToken token)
    {
        Check(data.Length>=24);
        int root=checked((int)U32(data[12..])),nodes=checked((int)U32(data[16..])+root-255);
        int count=checked((int)U32(data[20..])),position=24;
        Check(root is >=256 and <=511 && nodes is >0 and <=512 && count<=total && position+12*nodes<=data.Length);
        int[] left=new int[512],right=new int[512];
        bool[] present=new bool[512];
        for(int i=0;i<nodes;i++)
        {
            int node=TakeCaf(data,ref position,4);
            int a=TakeCaf(data,ref position,4),b=TakeCaf(data,ref position,4);
            Check(node is >=0 and <512 && !present[node] && a is >=-1 and <512);
            Check(a==-1?node<256:b is >=0 and <512);
            left[node]=a;
            right[node]=b;
            present[node]=true;
        }
        var bits=new BurikoBits(data[position..]);
        byte[] result=new byte[total];
        for(int i=0;i<count;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            int symbol=root,depth=0;
            while(present[symbol] && left[symbol]>=0)
            {
                Check(++depth<512);
                symbol=bits.Take(1)==0?left[symbol]:right[symbol];
            }
            Check(present[symbol] && left[symbol]==-1 && symbol<=255);
            result[i]=(byte)symbol;
        }
        return result;
    }

    private static int TakeCaf(ReadOnlySpan<byte> data,ref int at,int bytes)
    {
        Check(at>=0 && at<=data.Length-bytes);
        int value=bytes==1?data[at]:bytes==2?U16(data[at..]):unchecked((int)U32(data[at..]));
        at+=bytes;
        return value;
    }
}
