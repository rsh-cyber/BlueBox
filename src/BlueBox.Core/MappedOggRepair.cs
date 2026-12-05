using System.Buffers.Binary;

namespace BlueBox.Core;

// Ogg stores an independent CRC in every page. Use those page syndromes to localize
// changes, then require the XP3 checksum over the complete file, including CRC fields.
internal static class MappedOggRepair
{
    private const int Prime=65521;
    private const int LargestPage=27+255+255*255;
    private static readonly uint[] Crc=BuildTable();
    private static readonly byte[] ReverseIndex=BuildReverse();
    private static readonly int[] Inverses=BuildInverses();
    internal readonly record struct Page(int Start,int Length,uint Syndrome);
    private static uint[] BuildTable()
    {
        var table=new uint[256];
        for(int n=0;n<256;n++){
            uint v=(uint)n<<24;
            for(int bit=0;bit<8;bit++)v=(v<<1)^((v&0x80000000)!=0?0x04c11db7u:0);
            table[n]=v;
        }
        return table;
    }
    private static byte[] BuildReverse()
    {
        var reverse=new byte[256];
        for(int n=0;n<256;n++)reverse[(byte)Crc[n]]=(byte)n;
        return reverse;
    }
    private static int Mod(long v){v%=Prime;return (int)(v<0?v+Prime:v);}
    private static int[] BuildInverses()
    {
        var values=new int[256];values[1]=1;
        for(int i=2;i<256;i++)values[i]=Mod(-(long)(Prime/i)*values[Prime%i]);
        return values;
    }
    private static uint Advance(uint v)=>(v<<8)^Crc[v>>24];
    private static uint Rewind(uint v){
        uint t=ReverseIndex[(byte)v];
        return ((v^Crc[t])>>8)|(t<<24);
    }
    private static uint Syndrome(ReadOnlySpan<byte> page)
    {
        uint v=0;
        for(int i=0;i<page.Length;i++)
            v=(v<<8)^Crc[(v>>24)^((uint)i-22<4?0u:page[i])];
        return v^BinaryPrimitives.ReadUInt32LittleEndian(page[22..]);
    }
    internal static void RefreshChecksum(Span<byte> page)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(page[22..],Syndrome(page)^BinaryPrimitives.ReadUInt32LittleEndian(page[22..]));
    }
    private static int Length(ReadOnlySpan<byte> page){
        if(page.Length<27)return 0;
        int header=27+page[26];
        if(header>page.Length)return 0;
        int body=0;foreach(byte n in page.Slice(27,page[26]))body+=n;
        return header+body;
    }
    internal static bool Validate(ReadOnlySpan<byte> bytes,CancellationToken token)
    {
        if(bytes.IsEmpty)return false;
        while(!bytes.IsEmpty){
            token.ThrowIfCancellationRequested();
            if(bytes.Length<27 || !bytes.StartsWith("OggS"u8) || bytes[4]!=0 || bytes[5]>7)return false;
            int n=Length(bytes);
            if(n<27 || n>bytes.Length || Syndrome(bytes[..n])!=0)return false;
            bytes=bytes[n..];
        }
        return true;
    }
    private static bool Header(ReadOnlySpan<byte> b)
    {
        if(b.Length<27)return false;
        int errors=0;
        for(int i=0;i<4;i++)if(b[i]!="OggS"u8[i])errors++;
        if(b[4]!=0)errors++;
        return errors<=2;
    }
    private static int EndOfPage(byte[] data,int start){
        var bytes=data.AsSpan(start);
        int declared=Length(bytes);
        if(declared>=27 && (declared==bytes.Length || (declared<bytes.Length && Header(bytes[declared..]))))
            return start+declared;
        // The stored segment table may itself contain the defective byte.
        int j=27;
        while(j<=Math.Min(bytes.Length-27,LargestPage)){
            int delta=bytes[j..].IndexOf("OggS"u8);
            if(delta<0)break;
            j+=delta;
            if(j>LargestPage || j+27>bytes.Length)break;
            if(bytes[j+4]==0 && bytes[j+5]<8)return start+j;
            j++;
        }
        return bytes.Length<=LargestPage?data.Length:0;
    }
    private static bool RepairOne(Span<byte> page,uint syndrome)
    {
        for(int j=0;j<4;j++){
            byte changed=(byte)(syndrome>>(8*j));
            if(changed!=0 && ((uint)changed<<(8*j))==syndrome){page[22+j]^=changed;return true;}
        }
        uint v=syndrome;
        for(int i=page.Length-1;i>=0;i--){
            byte delta=ReverseIndex[(byte)v];
            if((uint)i-22>=4 && Crc[delta]==v){page[i]^=delta;return true;}
            v=Rewind(v);
        }
        return false;
    }
    private static uint Adler(ReadOnlySpan<byte> bytes)
    {
        uint a=1,b=0;
        while(!bytes.IsEmpty){
            int take=Math.Min(5552,bytes.Length);
            foreach(byte x in bytes[..take]){a+=x;b+=a;}
            a%=Prime;b%=Prime;bytes=bytes[take..];
        }
        return b<<16|a;
    }
    private static uint[] Basis(int length)
    {
        var basis=new uint[8*length];
        for(int bit=0;bit<8;bit++){
            uint v=Crc[1<<bit];
            for(int i=length-1;i>=0;i--){basis[i*8+bit]=v;v=Advance(v);}
        }
        return basis;
    }
    private static uint Effect(uint[] basis,int pos,byte xor)
    {
        if((uint)pos-22<4)return (uint)xor<<(8*(pos-22));
        int bit=System.Numerics.BitOperations.TrailingZeroCount((uint)xor);uint v=0;
        while(xor!=0){v^=basis[pos*8+bit];xor&=(byte)(xor-1);bit=System.Numerics.BitOperations.TrailingZeroCount((uint)xor);}
        return v;
    }
    private static bool RepairTwo(byte[] data,Page page,uint expected,CancellationToken token)
    {
        uint observed=Adler(data);int deltaA=Mod((expected&65535)-(long)(observed&65535));
        if(deltaA>Prime/2)deltaA-=Prime;
        if(Math.Abs(deltaA)>510)return false;
        int deltaB=Mod((expected>>16)-(long)(observed>>16));
        var basis=Basis(page.Length);
        for(int d1=Math.Max(-255,deltaA-255);d1<=Math.Min(255,deltaA+255);d1++){
            int d2=deltaA-d1;
            if(d1==0 || d2==0)continue;
            token.ThrowIfCancellationRequested();
            int inv=d2>0?Inverses[d2]:-Inverses[-d2];
            // B weights byte i with N-i. With d1+d2 fixed, there is at most
            // one candidate for the second byte inside a page (length < 65521).
            int j=Mod(data.Length-page.Start-(long)inv*(deltaB-(long)(data.Length-page.Start)*d1));
            int step=Mod(-(long)inv*d1);
            for(int i=0;i<page.Length;i++){
                if(j>i && j<page.Length){
                    int first=data[page.Start+i]+d1,second=data[page.Start+j]+d2;
                    if((uint)first<=255 && (uint)second<=255 &&
                        (Effect(basis,i,(byte)(first^data[page.Start+i]))^Effect(basis,j,(byte)(second^data[page.Start+j])))==page.Syndrome){
                        data[page.Start+i]=(byte)first;data[page.Start+j]=(byte)second;
                        if(Length(data.AsSpan(page.Start,page.Length))==page.Length && Adler(data)==expected)return true;
                        data[page.Start+i]=(byte)(first-d1);data[page.Start+j]=(byte)(second-d2);
                    }
                }
                j+=step;if(j>=Prime)j-=Prime;
            }
        }
        return false;
    }

    internal sealed class References
    {
        // A Vorbis setup packet contains decoder codebooks and transforms. Cache only
        // complete packets from this archive, after the enclosing audio passed Adler32.
        private readonly List<byte[]> setups=[];
        internal int Count=>setups.Count;
        private static (int Position,int Size) Setup(ReadOnlySpan<byte> page)
        {
            int offset=27+page[26],start=offset;
            bool continued=(page[5]&1)!=0;
            if(offset>page.Length)return default;
            for(int i=0;i<page[26];i++){
                int size=page[27+i];offset+=size;
                if(offset>page.Length)return default;
                if(size==255)continue;
                var packet=page[start..offset];
                if(!continued && packet.StartsWith("\u0005vorbis"u8))return(start,packet.Length);
                start=offset;continued=false;
            }
            return default;
        }
        internal void Observe(byte[] bytes)
        {
            int at=0;
            // Setup follows the identification and comment headers at the start of the stream.
            for(int index=0;index<8 && at+27<=bytes.Length;index++){
                var rest=bytes.AsSpan(at);
                if(!rest.StartsWith("OggS\0"u8))return;
                int length=Length(rest);
                if(length<27||length>rest.Length)return;
                var (pos,size)=Setup(rest[..length]);
                if(size>0){
                    var packet=rest.Slice(pos,size);
                    foreach(var prior in setups)if(packet.SequenceEqual(prior))return;
                    if(setups.Count<32)setups.Add(packet.ToArray());
                    return;
                }
                at+=length;
            }
        }
        internal bool Repair(byte[] bytes,Page page,uint expected)
        {
            var current=bytes.AsSpan(page.Start,page.Length);
            var (pos,size)=Setup(current);
            if(size==0)return false;
            Span<int> differences=stackalloc int[8];
            foreach(var reference in setups){
                if(reference.Length!=size)continue;
                int count=0;
                for(int i=0;i<size;i++){
                    if(current[pos+i]==reference[i])continue;
                    if(count==differences.Length){count++;break;}
                    differences[count++]=i;
                }
                if(count==0 || count>differences.Length)continue;
                var original=current.ToArray();
                for(int k=0;k<count;k++)current[pos+differences[k]]=reference[differences[k]];
                uint remaining=Syndrome(current);
                if((remaining==0 || RepairOne(current,remaining)) && Length(current)==current.Length && Adler(bytes)==expected)return true;
                original.CopyTo(current);
            }
            return false;
        }
    }

    internal static bool TryRepair(byte[] decoded,uint expectedAdler,CancellationToken token,References? references=null)
    {
        if(!Header(decoded))return false;
        Page? unresolved=null;
        for(int start=0;start<decoded.Length;){
            token.ThrowIfCancellationRequested();
            if(!Header(decoded.AsSpan(start)))return false;
            int end=EndOfPage(decoded,start);
            if(end<=start||end-start<27)return false;
            var page=decoded.AsSpan(start,end-start);
            "OggS"u8.CopyTo(page);page[4]=0;
            uint delta=Syndrome(page);
            if(delta!=0 && !RepairOne(page,delta)){
                if(unresolved!=null)return false;
                unresolved=new(start,page.Length,delta);
            }else if(Length(page)!=page.Length||page[5]>7)return false;
            start=end;
        }
        bool valid=unresolved is { } p ? (references?.Repair(decoded,p,expectedAdler)==true || RepairTwo(decoded,p,expectedAdler,token)) : Adler(decoded)==expectedAdler;
        if(valid)references?.Observe(decoded);
        return valid;
    }
}
