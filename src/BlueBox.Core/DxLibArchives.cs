using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const uint Dx8Signature=0x00085844;
    private const int DxHuffmanAfterLz=1;
    private static readonly int[] DxGuessVersions=[6,4,3,2,1];
    private static readonly byte[][] DxOldArchiveMasks=[
        Convert.FromHexString("55AA2055550655AA55D57C66"),Convert.FromHexString("90D6EB199CC390520B11E0A3"),
        Convert.FromHexString("9996F8A988C38D923316F1A9"),Convert.FromHexString("A047EBC894CA90B11B1A2393"),
        Convert.FromHexString("9757ED0ACF9CCEF2AB1823FC"),Convert.FromHexString("A007FA6996D487532B131093"),
        Convert.FromHexString("B926EB98AFE7BC95B939F0AD"),Convert.FromHexString("9596F8098BDF8A922B1540BE"),
        Convert.FromHexString("92F6E4689EC19032CB1E00A3"),Convert.FromHexString("9DC6E5099BCF90125B1680AE"),
        Convert.FromHexString("C705CA7D8DE3DEF1D90C85F4")
    ];
    private static readonly byte[][] Dx7ArchivePasswords=["_ppiixxeell_"u8.ToArray(),Convert.FromHexString("6F7566706F7265776D637364")];
    private static readonly byte[][] Dx8ArchivePasswords=["DXARC"u8.ToArray(),"DXLIBARC"u8.ToArray()];
    private static readonly (byte[] Key,byte[] Password)[] Dx7ArchiveKeys=Dx7ArchivePasswords
        .Select(password=>(SHA256.HashData(password),password)).ToArray();

    private static bool IsDxLibArchive(string tag)=>tag is "DXA" or "BIN/DXLIB";

    private static bool DxLibCandidate(ReadOnlySpan<byte> header,long fileLength,string tag)
    {
        if(tag=="BIN/DXLIB")return header.Length>=64 && (U32(header[44..])&~2u)==0;
        if(header.Length<28 || U32(header)==Dx8Signature)return false;
        foreach(var key in DxOldArchiveMasks)
            if(DxVersion(header,key) is >=1 and <=4 or 6)return true;
        foreach(var profile in Dx7ArchiveKeys)
            if(DxVersion(header,profile.Key)==7)return true;
        Span<byte> guessed=stackalloc byte[12];
        foreach(int version in DxGuessVersions)
            if(GuessDxKey(header,fileLength,version,guessed))return true;
        return false;
    }

    private static int DxVersion(ReadOnlySpan<byte> header,ReadOnlySpan<byte> key)
    {
        uint magic=U32(header)^U32(key);
        return (magic&65535)==0x5844?(int)(magic>>16):0;
    }

    private static bool GuessDxKey(ReadOnlySpan<byte> header,long length,int version,Span<byte> key)
    {
        if(length>uint.MaxValue || header.Length<(version==6?48:28))return false;
        header[..12].CopyTo(key);
        key[0]^=(byte)'D';
        key[1]^=(byte)'X';
        key[2]^=(byte)version;
        int baseOffset=version==6?0x30:version>=4?0x1c:0x18;
        key[8]^=(byte)baseOffset;
        uint key0=U32(key);
        if(version==6)
        {
            if(U32(header[12..])!=key0)return false;
            uint key1=U32(header[28..]);
            BinaryPrimitives.WriteUInt32LittleEndian(key[4..],key1);
            var index=BinaryPrimitives.ReadUInt64LittleEndian(header[16..])^key1^((ulong)U32(key[8..])<<32);
            return index>(uint)baseOffset && index<(ulong)length;
        }
        long indexOffset=U32(header[12..])^key0;
        if(indexOffset<=baseOffset || indexOffset>=length)return false;
        long indexLength=length-indexOffset;
        if(indexLength>0xffffff)return false;
        for(int i=0;i<3;i++)key[4+i]^=(byte)(indexLength>>(i*8));
        return true;
    }

    private readonly record struct DxLayout(int Version,int IndexLength,long DataOffset,long IndexOffset,
        int FileTable,int DirectoryTable,int CodePage,uint Flags,int HuffmanKilobytes);
    private readonly record struct DxMember(string Name,long Offset,long Length,Storage Method,int Expanded,byte Phase,
        byte[] Key,int HuffmanSize,int Options);

    private static void ReadDxLibArchive(DirectoryReader reader,string tag)
    {
        byte[] header=reader.Read(0,(int)Math.Min(64,reader.Length));
        var entries=tag=="BIN/DXLIB"?ReadDx8Directory(reader,header):ReadDxOldDirectory(reader,header);
        if(entries==null)throw new InvalidDataException("DXA 档头、索引或密钥无效");
        foreach(var row in entries)
            reader.Add(row.Name,row.Offset,row.Length,row.Method,row.Expanded,row.Phase,
                channels:row.HuffmanSize,bits:row.Options,mask:row.Key);
    }

    private static List<DxMember>? ReadDxOldDirectory(DirectoryReader reader,byte[] header)
    {
        Check(header.Length>=28);
        foreach(var key in DxOldArchiveMasks)
        {
            int version=DxVersion(header,key);
            if(version is >=1 and <=4 or 6 && TryDxLayout(reader,header,key,null,version) is {} match)return match;
        }
        foreach(var profile in Dx7ArchiveKeys)
            if(DxVersion(header,profile.Key)==7 && TryDxLayout(reader,header,profile.Key,profile.Password,7) is {} match)return match;
        Span<byte> guessed=stackalloc byte[12];
        foreach(int version in DxGuessVersions)
            if(GuessDxKey(header,reader.Length,version,guessed) &&
                TryDxLayout(reader,header,guessed.ToArray(),null,version) is {} match)return match;
        return null;
    }

    private static List<DxMember>? ReadDx8Directory(DirectoryReader reader,byte[] header)
    {
        Check(header.Length>=64 && U32(header)==Dx8Signature && (U32(header.AsSpan(44))&~2u)==0);
        foreach(var password in Dx8ArchivePasswords)
            if(TryDxLayout(reader,header,Dx8Mask(password),password,8) is {} match)return match;
        return null;
    }

    private static List<DxMember>? TryDxLayout(DirectoryReader reader,byte[] header,byte[] key,byte[]? password,int version)
    {
        try
        {
            byte[] plain=version==8?header:MaskArchiveBytes((byte[])header.Clone(),key,0,reader.Cancellation);
            var h=ReadDxLayout(plain,version,reader.Length);
            int stored=h.Version==8?checked((int)(reader.Length-h.IndexOffset)):h.IndexLength;
            var table=reader.Read(h.IndexOffset,stored);
            MaskArchiveBytes(table,key,version<6?(int)(h.IndexOffset%key.Length):0,reader.Cancellation);
            if(h.Version==8 && (h.Flags&2)==0)
                table=ExpandDxLz(ExpandDxHuffman(table,reader.Cancellation),h.IndexLength,reader.Cancellation);
            Check(table.Length==h.IndexLength);
            return ReadDxRows(reader,table,h,key,password);
        }
        catch(Exception ex) when(ex is InvalidDataException or OverflowException or IOException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static DxLayout ReadDxLayout(ReadOnlySpan<byte> header,int version,long length)
    {
        bool wide=version>=6;
        Check(header.Length>=(version==8?64:wide?48:28) && U32(header)==(0x5844u|((uint)version<<16)));
        int bytes=checked((int)U32(header[4..]));
        long dataOffset=wide?DxQword(header[8..]):U32(header[8..]);
        long indexOffset=wide?DxQword(header[16..]):U32(header[12..]);
        long rowTable=wide?DxQword(header[24..]):U32(header[16..]);
        long dirTable=wide?DxQword(header[32..]):U32(header[20..]);
        int codePage=wide?checked((int)U32(header[40..])):932;
        uint flags=version==8?U32(header[44..]):0;
        Check(dataOffset>=(version==8?64:wide?48:version>=4?28:24) && indexOffset>=dataOffset && indexOffset<length);
        Check(bytes is >0 and <=32*1024*1024 && rowTable>=0 && dirTable>rowTable && dirTable<bytes);
        Check(version==8 || bytes<=length-indexOffset);
        return new(version,bytes,dataOffset,indexOffset,(int)rowTable,(int)dirTable,codePage,flags,version==8?header[48]:0xff);
    }

    private static long DxQword(ReadOnlySpan<byte> data)=>BinaryPrimitives.ReadInt64LittleEndian(data);

    private static List<DxMember> ReadDxRows(DirectoryReader reader,byte[] table,DxLayout layout,byte[] key,byte[]? password)
    {
        int version=layout.Version;
        bool wide=version>=6;
        int width=wide?8:4;
        int rowWidth=version==8?72:wide?64:version>=2?44:40;
        var names=Encoding.GetEncoding(layout.CodePage,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        var output=new List<DxMember>();
        var visited=new HashSet<int>();
        Visit(0,"",0);
        Check(output.Count>0);
        return output;

        long Field(ReadOnlySpan<byte> area)=>wide?DxQword(area):unchecked((int)U32(area));

        string ReadName(long start)
        {
            Check(start>=0 && start<=layout.FileTable-4);
            int at=(int)start;
            at+=4+4*U16(table.AsSpan(at));
            Check(at<layout.FileTable);
            return CatalogArchives.SafeName(CString(table.AsSpan(at,Math.Min(1024,layout.FileTable-at)),true,names));
        }

        void Visit(int offset,string root,int depth)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(depth<64 && visited.Count<200000 && offset<=table.Length-layout.DirectoryTable-4*width && visited.Add(offset));
            var values=table.AsSpan(layout.DirectoryTable+offset,4*width);
            long nameOffset=Field(values),parentOffset=Field(values[width..]);
            long count=Field(values[(2*width)..]),fileOffset=Field(values[(3*width)..]);
            Check(count is >=0 and <=200000 && fileOffset>=0 && fileOffset<=layout.DirectoryTable-layout.FileTable &&
                count*rowWidth<=layout.DirectoryTable-layout.FileTable-fileOffset);
            if(nameOffset!=-1 && parentOffset!=-1)
            {
                Check(nameOffset>=0 && nameOffset<=layout.DirectoryTable-layout.FileTable-width);
                var name=ReadName(Field(table.AsSpan(layout.FileTable+(int)nameOffset)));
                root+=name+"/";
                Check(root.Length<=1024);
            }
            int start=layout.FileTable+(int)fileOffset;
            for(int i=0;i<count;i++)
            {
                if((i&0x3ff)==0)reader.Cancellation.ThrowIfCancellationRequested();
                var row=table.AsSpan(start+i*rowWidth,rowWidth);
                long relative=wide?DxQword(row[40..]):U32(row[32..]);
                Check(relative>=0);
                if((U32(row[width..])&0x10)!=0)
                {
                    Check(relative>0 && relative<=int.MaxValue);
                    Visit((int)relative,root,depth+1);
                    continue;
                }
                long size=wide?DxQword(row[48..]):U32(row[36..]);
                long lz=wide?DxQword(row[56..]):version>=2?unchecked((int)U32(row[40..])):-1;
                long huffman=version==8?DxQword(row[64..]):-1;
                Check(output.Count<200000 && size is >=0 and <=uint.MaxValue && lz>=-1 && huffman>=-1 &&
                    relative<=layout.IndexOffset-layout.DataOffset);
                long intermediate=lz==-1?size:lz;
                long position=layout.DataOffset+relative,length=intermediate;
                int edges=2*layout.HuffmanKilobytes*1024;
                if(huffman>=0)
                {
                    Check(huffman is >0 and <=LegacyCompression.MaxOutput && intermediate<=LegacyCompression.MaxOutput);
                    length=huffman+(intermediate>edges?intermediate-edges:0);
                }
                Check(length<=layout.IndexOffset-position && (lz==-1 || lz is >=9 and <=LegacyCompression.MaxOutput));
                string name=CatalogArchives.SafeName(root+ReadName(Field(row)));
                byte[] mask=version>=7?DxFileMask(password!,name,version==7?Japanese:names,version):key;
                byte phase=(byte)((version>=6?size:position)%mask.Length);
                var method=huffman>=0?Storage.DxLibHuffman:lz>=0?Storage.DxLibLz:Storage.RepeatingMask;
                int expected=method==Storage.RepeatingMask?0:OutputLength((uint)size);
                int options=(layout.HuffmanKilobytes<<1)|(lz>=0?DxHuffmanAfterLz:0);
                output.Add(new(name,position,length,method,expected,phase,mask,huffman>=0?(int)huffman:0,options));
            }
        }
    }

    private static byte[] DxFileMask(byte[] password,string name,Encoding encoding,int version)
    {
        string suffix=string.Concat(name.Split('/').Reverse().Select(part=>part.ToUpperInvariant()));
        byte[] encoded=encoding.GetBytes(suffix);
        byte[] seed=new byte[password.Length+encoded.Length];
        password.CopyTo(seed,0);
        encoded.CopyTo(seed,password.Length);
        return version==7?SHA256.HashData(seed):Dx8Mask(seed);
    }

    private static byte[] Dx8Mask(ReadOnlySpan<byte> seed)
    {
        Check(seed.Length>=4);
        byte[] first=new byte[(seed.Length+1)/2],second=new byte[seed.Length/2];
        for(int i=0;i<seed.Length;i++)(i%2==0?first:second)[i/2]=seed[i];
        Span<byte> key=stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(key,CatalogArchives.Crc32(first));
        BinaryPrimitives.WriteUInt32LittleEndian(key[4..],CatalogArchives.Crc32(second));
        return key[..7].ToArray();
    }

    private static byte[] RestoreDxPacked(byte[] body,Entry entry,CancellationToken token)
    {
        MaskArchiveBytes(body,entry.Buffer!,entry.Key,token);
        if(entry.Method==Storage.DxLibLz)return ExpandDxLz(body,entry.Expanded,token);
        int prefixLength=entry.Channels,edge=(entry.Bits>>1)*1024;
        byte[] decoded=ExpandDxHuffman(body.AsSpan(0,prefixLength),token);
        if(prefixLength<body.Length)
        {
            Check(decoded.Length==edge*2 && body.Length-prefixLength<=LegacyCompression.MaxOutput-decoded.Length);
            var complete=new byte[decoded.Length+body.Length-prefixLength];
            decoded.AsSpan(0,edge).CopyTo(complete);
            body.AsSpan(prefixLength).CopyTo(complete.AsSpan(edge));
            decoded.AsSpan(edge).CopyTo(complete.AsSpan(complete.Length-edge));
            decoded=complete;
        }
        if((entry.Bits&DxHuffmanAfterLz)!=0)return ExpandDxLz(decoded,entry.Expanded,token);
        Check(decoded.Length==entry.Expanded);
        return decoded;
    }

    private static byte[] ExpandDxLz(ReadOnlySpan<byte> input,int expected,CancellationToken token)
    {
        Check(input.Length>=9 && U32(input)==expected);
        int length=checked((int)U32(input[4..]));
        Check(length>=9 && length<=input.Length);
        byte escape=input[8];
        var output=new byte[expected];
        int read=9,write=0;
        while(read<length)
        {
            if((write&0xffff)==0)token.ThrowIfCancellationRequested();
            byte next=input[read++];
            Check(write<output.Length);
            if(next!=escape)
            {
                output[write++]=next;
                continue;
            }
            Check(read<length);
            int command=input[read++];
            if(command==escape)
            {
                output[write++]=escape;
                continue;
            }
            if(command>escape)command--;
            int count=command>>3;
            if((command&4)!=0)
            {
                Check(read<length);
                count|=input[read++]<<5;
            }
            count+=4;
            int width=(command&3)+1;
            Check(width<=3 && width<=length-read);
            int distance=0;
            for(int i=0;i<width;i++)distance|=input[read++]<<(i*8);
            distance++;
            Check(distance<=write && count<=output.Length-write);
            for(int i=0;i<count;i++,write++)output[write]=output[write-distance];
        }
        Check(write==expected);
        return output;
    }

    private ref struct DxHuffmanHeader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data=data;
        private int _bit;
        internal readonly int Bytes=>(_bit+7)/8;
        internal ulong Read(int count)
        {
            Check(_bit+count<=_data.Length*8L);
            ulong value=0;
            for(int i=0;i<count;i++,_bit++)value=(value<<1)|(uint)((_data[_bit/8]>>(7-_bit%8))&1);
            return value;
        }
    }

    private static byte[] ExpandDxHuffman(ReadOnlySpan<byte> input,CancellationToken token)
    {
        var header=new DxHuffmanHeader(input);
        int sizeBits=(int)header.Read(6)+1;
        ulong expanded=header.Read(sizeBits);
        int packedBits=(int)header.Read(6)+1;
        ulong stored=header.Read(packedBits);
        Check(expanded is >0 and <=LegacyCompression.MaxOutput && stored<=(ulong)input.Length);
        var queue=new PriorityQueue<int,(uint Weight,int Index)>();
        ushort weight=0;
        for(int i=0;i<256;i++)
        {
            int bits=((int)header.Read(3)+1)*2;
            bool subtract=header.Read(1)!=0;
            int step=(int)header.Read(bits);
            weight=unchecked((ushort)(weight+(i>0 && subtract?-step:step)));
            queue.Enqueue(i,(weight,i));
        }
        Check((ulong)(input.Length-header.Bytes)==stored);
        Span<int> positions=stackalloc int[510];
        for(int i=256;i<=510;i++)
        {
            queue.TryDequeue(out int left,out var a);
            queue.TryDequeue(out int right,out var b);
            positions[(i-256)*2]=left;
            positions[(i-256)*2+1]=right;
            queue.Enqueue(i,(a.Weight+b.Weight,i));
        }
        var packed=input[header.Bytes..];
        var output=new byte[(int)expanded];
        long bit=0;
        for(int i=0;i<output.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int node=510;
            while(node>=256)
            {
                int at=(int)(bit>>3);
                Check(at<packed.Length);
                int side=(packed[at]>>(int)(bit&7))&1;
                node=positions[(node-256)*2+side];
                bit++;
            }
            output[i]=(byte)node;
        }
        return output;
    }
}
