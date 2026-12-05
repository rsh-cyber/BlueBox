using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal static class MappedPngRepair
{
    private const int Window=65537;
    private static readonly uint[] CrcTable=MakeTable();
    private static readonly byte[] ReverseTable=MakeReverse();
    // Normalise a CRC difference to the same end position. Two nibble tables
    // keep the contribution of any single changed byte in 8 MiB.
    private static readonly Lazy<uint[]> Contributions=new(MakeContributions);
    private readonly record struct Chunk(int Start,int Size){
        public int End=>Start+Size;
    }

    // Only reuse metadata from images independently verified in this archive.
    internal sealed class References
    {
        private readonly Dictionary<(int,uint),byte[]> chunks=[];
        private int stored;
        internal void Remember(ReadOnlySpan<byte> data,uint crc){
            if(data.Length is <5 or >32768 || chunks.Count>=256 || stored+data.Length>4*1024*1024 ||
                data[..4].SequenceEqual("IDAT"u8) || chunks.ContainsKey((data.Length,crc)))return;
            chunks.Add((data.Length,crc),data.ToArray());stored+=data.Length;
        }
        internal bool Restore(Span<byte> data,uint crc){
            if(!chunks.TryGetValue((data.Length,crc),out var known))return false;
            int changed=0;
            for(int i=0;i<data.Length;i++)if(data[i]!=known[i] && ++changed>4)return false;
            known.CopyTo(data);return true;
        }
    }

    internal static bool Recover(byte[] bytes,uint expected,CancellationToken token,References? references=null){
        if(bytes.Length<45 || bytes.Length>64*1024*1024)return false;
        ReadOnlySpan<byte> signature=[137,80,78,71,13,10,26,10];
        signature.CopyTo(bytes);
        var chunks=new List<Chunk>();int pos=8;
        while(pos<=bytes.Length-12){
            token.ThrowIfCancellationRequested();
            if(chunks.Count>=131072)return false;
            int size=BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos));
            if(pos==8){size=13;"IHDR"u8.CopyTo(bytes.AsSpan(pos+4));}
            if(!Fits(bytes,pos,size)){
                if(pos>=Window)return false;
                size=RecoverLength(bytes,pos);
                if(!Fits(bytes,pos,size))return false;
            }
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(pos),size);
            chunks.Add(new(pos+4,4+size));pos+=12+size;
        }
        if(pos!=bytes.Length || !bytes.AsSpan(bytes.Length-8,4).SequenceEqual("IEND"u8))return false;
        var unresolved=new List<(Chunk Chunk,uint Difference)>();
        foreach(var c in chunks){
            uint difference=Crc(bytes.AsSpan(c.Start,c.Size),token)^BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(c.End));
            if(difference==0)continue;
            if(c.Start>=Window)return false;
            if(references?.Restore(bytes.AsSpan(c.Start,c.Size),BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(c.End)))==true)continue;
            if(!Single(bytes,c,difference)){
                if(unresolved.Count>0)return false;
                unresolved.Add((c,difference));
            }
        }
        if(unresolved.Count>0 && !Pair(bytes,expected,unresolved[0].Chunk,unresolved[0].Difference,token))return false;
        if(MappedPayload.Adler(bytes)!=expected)return false;
        // PNG chunk CRCs and the archive checksum are independent of the IDAT
        // zlib checksum. Require a valid pixel stream before publishing a repair.
        if(!CheckPixels(bytes,chunks,token))return false;
        if(references!=null)foreach(var c in chunks)references.Remember(bytes.AsSpan(c.Start,c.Size),BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(c.End)));
        return true;
    }

    private static bool Fits(byte[] b,int at,int size){
        if(size<0 || size>b.Length-at-12)return false;
        int next=at+size+12;
        if(next==b.Length || PlausibleNext(b,next))return true;
        if(next>b.Length-12)return false;
        int following=BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(next));
        return following>=0 && following<=b.Length-next-12 && PlausibleNext(b,next+12+following);
    }

    private static int RecoverLength(byte[] b,int at){
        var type=b.AsSpan(at+4,4);
        if(type.SequenceEqual("pHYs"u8))return 9;
        if(type.SequenceEqual("cHRM"u8))return 32;
        if(type.SequenceEqual("sRGB"u8))return 1;
        if(type.SequenceEqual("gAMA"u8))return 4;
        if(type.SequenceEqual("IEND"u8))return 0;
        if(type.SequenceEqual("IDAT"u8) && b.AsSpan(b.Length-8,4).SequenceEqual("IEND"u8))
            return b.Length-at-24;
        // Recover a single damaged length byte only when the next chunk boundary
        // and the original CRC independently identify the same length.
        uint raw=BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
        int found=-1;
        for(int shift=0;shift<32;shift+=8){
            for(uint value=0;value<=255;value++){
                uint candidate=(raw&~(255u<<shift))|(value<<shift);
                if(candidate>(uint)(b.Length-at-12) || candidate>65536)continue;
                int len=(int)candidate,next=at+12+len;
                if(!PlausibleNext(b,next) || Crc(b.AsSpan(at+4,len+4))!=BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(next-4)))continue;
                if(found>=0 && found!=len)return -1;
                found=len;
            }
        }
        return found;
    }

    private static bool PlausibleNext(byte[] bytes,int next){
        if(next==bytes.Length)return true;
        if(next>bytes.Length-12)return false;
        foreach(byte b in bytes.AsSpan(next+4,4))if(!char.IsAsciiLetter((char)b))return false;
        return true;
    }
    internal static bool Validate(byte[] bytes, CancellationToken token, bool allowArchivePadding = false)
    {
        token.ThrowIfCancellationRequested();
        return bytes.Length <= 64 * 1024 * 1024 && ValidatedLength(bytes, token, allowArchivePadding) > 0;
    }

    internal static int ValidatedLength(ReadOnlySpan<byte> bytes, CancellationToken token,
        bool allowArchivePadding = false, bool carve = false)
    {
        token.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length < 45 || !bytes.StartsWith(signature) || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
            return 0;

        var chunks = new List<Chunk>();
        int offset = 8;
        while (offset <= bytes.Length - 12)
        {
            token.ThrowIfCancellationRequested();
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes[offset..]);
            if (length < 0 || length > bytes.Length - offset - 12 || chunks.Count >= 131072) return 0;
            var chunk = new Chunk(offset + 4, length + 4);
            uint expected = BinaryPrimitives.ReadUInt32BigEndian(bytes[chunk.End..]);
            if (Crc(bytes.Slice(chunk.Start, chunk.Size), token) != expected) return 0;
            chunks.Add(chunk);
            offset += length + 12;
            if (bytes.Slice(chunk.Start, 4).SequenceEqual("IEND"u8))
                return (carve || offset == bytes.Length || allowArchivePadding && HasArchivePadding(bytes, offset)) &&
                    CheckPixels(bytes, chunks, token) ? offset : 0;
        }
        return 0;
    }

    private static bool HasArchivePadding(ReadOnlySpan<byte> bytes, int pngEnd)
    {
        // The PNG stream ends at IEND. Some XP3 payloads also store the byte alignment.
        const int alignment = 8;
        int padding = (alignment - pngEnd % alignment) % alignment;
        return bytes.Length - pngEnd == padding && !bytes[pngEnd..].ContainsAnyExcept((byte)0);
    }

    private static bool CheckPixels(ReadOnlySpan<byte> bytes, List<Chunk> chunks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int width = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]);
        int height = BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
        int depth = bytes[24], color = bytes[25];
        if (width < 1 || height < 1 || (long)width * height > 64 * 1024 * 1024 ||
            bytes[26] != 0 || bytes[27] != 0 || bytes[28] > 1)
            return false;
        int channels = color switch
        {
            0 when depth is 1 or 2 or 4 or 8 or 16 => 1,
            3 when depth is 1 or 2 or 4 or 8 => 1,
            2 when depth is 8 or 16 => 3,
            4 when depth is 8 or 16 => 2,
            6 when depth is 8 or 16 => 4,
            _ => 0
        };
        if (channels == 0) return false;

        using var idats = new MemoryStream();
        bool hasPalette = false, hasIdat = false, idatEnded = false;
        for (int i = 0; i < chunks.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var chunk = chunks[i];
            var type = bytes.Slice(chunk.Start, 4);
            foreach (byte value in type) if (!char.IsAsciiLetter((char)value)) return false;
            int length = chunk.Size - 4;
            if (type.SequenceEqual("IDAT"u8))
            {
                if (idatEnded || (color == 3 && !hasPalette)) return false;
                hasIdat = true;
                for (int n = 0; n < length; n += 65536)
                {
                    token.ThrowIfCancellationRequested();
                    idats.Write(bytes.Slice(chunk.Start + 4 + n, Math.Min(65536, length - n)));
                }
                continue;
            }
            if (hasIdat) idatEnded = true;
            if (type.SequenceEqual("IHDR"u8))
            {
                if (i != 0 || length != 13) return false;
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (hasPalette || hasIdat || color is 0 or 4 || length is < 3 or > 768 ||
                    length % 3 != 0 || (color == 3 && length / 3 > 1 << depth))
                    return false;
                hasPalette = true;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (i != chunks.Count - 1 || length != 0) return false;
            }
            else if (type[0] is >= (byte)'A' and <= (byte)'Z')
                return false;
        }
        if (!hasIdat || idats.Length < 6) return false;

        var passes = new List<(int RowLength, int Rows)>(7);
        void AddPass(int x, int y, int dx, int dy)
        {
            if (width <= x || height <= y) return;
            int w = (width - x + dx - 1) / dx, h = (height - y + dy - 1) / dy;
            passes.Add((1 + (int)(((long)w * channels * depth + 7) / 8), h));
        }
        if (bytes[28] == 0) AddPass(0, 0, 1, 1);
        else
        {
            AddPass(0, 0, 8, 8); AddPass(4, 0, 8, 8); AddPass(0, 4, 4, 8);
            AddPass(2, 0, 4, 4); AddPass(0, 2, 2, 4); AddPass(1, 0, 2, 2);
            AddPass(0, 1, 1, 2);
        }

        uint expected = BinaryPrimitives.ReadUInt32BigEndian(idats.GetBuffer().AsSpan((int)idats.Length - 4));
        idats.Position = 0;
        try
        {
            using var zip = new ZLibStream(idats, CompressionMode.Decompress);
            var scratch = new byte[65536];
            int pass = 0, row = 0, column = 0;
            uint a = 1, b = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int size = zip.Read(scratch);
                if (size == 0) break;
                for (int pos = 0; pos < size;)
                {
                    if (pass == passes.Count || (column == 0 && scratch[pos] > 4)) return false;
                    int take = Math.Min(size - pos, passes[pass].RowLength - column);
                    pos += take;
                    column += take;
                    if (column != passes[pass].RowLength) continue;
                    column = 0;
                    if (++row == passes[pass].Rows) { pass++; row = 0; }
                }
                // The decoder may return exactly the requested pixels from a truncated stream.
                // Verify the physical zlib trailer over the already-inflated bytes.
                uint part = MappedPayload.Adler(scratch.AsSpan(0, size));
                b = (uint)((b + (part >> 16) + (ulong)size * (a + MappedPayload.Prime - 1)) % MappedPayload.Prime);
                a = (a + (part & 0xffff) + MappedPayload.Prime - 1) % MappedPayload.Prime;
            }
            return pass == passes.Count && ((b << 16) | a) == expected;
        }
        catch (InvalidDataException) { return false; }
    }

    private static bool Single(byte[] data,Chunk c,uint difference){
        // A changed byte in the stored checksum itself is also possible.
        for(int i=0;i<4 && c.End+i<Window;i++){
            int shift=(3-i)*8;
            if((difference&~(255u<<shift))==0){
                data[c.End+i]^=(byte)(difference>>shift);return true;
            }
        }
        int last=Math.Min(c.End,Window)-1;
        uint residual=difference;
        for(int i=c.End-1;i>last;i--)residual=Back(residual);
        for(int i=last;i>=c.Start;i--){
            byte mask=ReverseTable[residual>>24];
            if(CrcTable[mask]==residual){data[i]^=mask;return true;}
            residual=Back(residual);
        }
        return false;
    }

    private static bool Pair(byte[] data,uint expected,Chunk c,uint difference,CancellationToken token){
        const int mod=MappedPayload.Prime;
        uint before=MappedPayload.Adler(data);
        int sum=((int)(expected&65535)-(int)(before&65535)+mod+mod/2)%mod-mod/2;
        if(Math.Abs(sum)>510)return false;
        int weight=(int)((expected>>16)-(long)(before>>16));
        int product=Mod((long)data.Length*sum-weight);
        uint normal=difference;
        for(int i=c.End;i>Window;i--)normal=Back(normal);
        for(int i=c.End;i<Window;i++)normal=Forward(normal);
        var table=Contributions.Value;
        int last=Math.Min(Window,c.End);
        for(int d1=Math.Max(-255,sum-255);d1<=Math.Min(255,sum+255);d1++){
            token.ThrowIfCancellationRequested();
            int d2=sum-d1;if(d1==0||d2==0)continue;
            int inv=Inverse(d2),step=Mod(-(long)d1*inv);
            int j=Mod((product-(long)c.Start*d1)*inv);
            for(int i=c.Start;i<last;i++){
                int a=data[i],updated=a+d1;
                if((uint)updated<=255){
                    int x=a^updated,slot=i*32;
                    uint target=normal^table[slot+(x&15)]^table[slot+16+(x>>4)];
                    for(int partner=j;partner<last;partner+=mod){
                        if(partner<=i)continue;
                        int b=data[partner],second=b+d2;if((uint)second>255)continue;
                        int y=b^second,s=partner*32;
                        if((table[s+(y&15)]^table[s+16+(y>>4)])==target){
                            data[i]=(byte)updated;data[partner]=(byte)second;return true;
                        }
                    }
                }
                j+=step;if(j>=mod)j-=mod;
            }
        }
        return false;
    }
    private static int Mod(long x)=>(int)((x%MappedPayload.Prime+MappedPayload.Prime)%MappedPayload.Prime);
    private static int Inverse(int x){
        int a=Mod(x),b=MappedPayload.Prime,u=1,v=0;
        while(b!=0){int q=a/b;(a,b)=(b,a%b);(u,v)=(v,u-q*v);}
        return Mod(u);
    }
    private static uint Crc(ReadOnlySpan<byte> bytes, CancellationToken token = default)
    {
        uint crc = uint.MaxValue;
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int n = Math.Min(bytes.Length, 65536);
            foreach (byte b in bytes[..n]) crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
            bytes = bytes[n..];
        }
        return ~crc;
    }
    private static uint[] MakeTable(){
        var t=new uint[256];
        for(uint i=0;i<256;i++){uint v=i;for(int j=0;j<8;j++)v=(v&1)!=0?(v>>1)^0xedb88320u:v>>1;t[i]=v;}
        return t;
    }
    private static byte[] MakeReverse(){
        var r=new byte[256];for(int i=0;i<256;i++)r[CrcTable[i]>>24]=(byte)i;return r;
    }
    private static uint Back(uint v){byte b=ReverseTable[v>>24];return ((v^CrcTable[b])<<8)|b;}
    private static uint Forward(uint v)=>CrcTable[(byte)v]^(v>>8);
    private static uint[] MakeContributions(){
        var values=new uint[Window*32];
        for(int x=0;x<32;x++){
            uint val=CrcTable[x<16?x:((x-16)<<4)];
            for(int i=Window-1;i>=0;i--){values[i*32+x]=val;val=Forward(val);}
        }
        return values;
    }
}
