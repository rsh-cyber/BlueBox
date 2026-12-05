using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class RealLiveBinary
{
    internal static int I(byte[] b,int p)=>BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p,4));
    internal static int U(byte[] b,int p)=>BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p,2));
    internal static void Require(bool valid,string reason)
    {
        if(!valid)throw new InvalidDataException(reason);
    }
    static readonly byte[] Mask=Convert.FromHexString("8be55dc3a1e030440085c074095f5e33c05b8be55dc38b450c85c075148b55ec83c220526a00e8f528010083c40889450c8b45e46a006a005053ff1534b143008b451085c074058b4dec89088a45f084c07578a1e03044008b7de88b750c85c075448b1dd0b0430085ff763781ff000004006a0076438b45f88d55fc5268000004005650ff152cb143006a05ffd3a1e030440081ef0000040081c60000040085c074c58b5df853e8f4fbffff8b450c83c4045f5e5b8be55dc38b55f88d4dfc51575652ff152cb14300ebd88b45e883c020506a00e8472801008b7de88945f48bf0a1e030440083c40885c075568b1dd0b0430085ff764981ff000004006a0076");
    internal static byte[] Expand(byte[] data,int at,int size,bool masked=false,int unit=1,int min=2,int pixelCount=0,
        bool exactEnd = false)
    {
        Require(at>=0 && size>=8 && at<=data.Length-size,"压缩区间越界");
        int pos=0;
        int Next(){
            Require(pos<size,"压缩流提前结束");
            int result=data[at+pos]^(masked?Mask[pos%256]:0);
            pos++;return result;
        }
        int Number()=>Next()|Next()<<8|Next()<<16|Next()<<24;
        int packed=Number(), length=Number();
        Require(packed==size && length>=0 && length<=256*1024*1024,"压缩头长度不符");
        if(unit==3){
            Require(pixelCount>0 && (length==3L*pixelCount || length==4L*pixelCount),"G00 画布与标称展开量不符");
            length=checked(3*pixelCount);
        }
        byte[] output=new byte[length];
        int dest=0;
        while(dest<length){
            int flags=Next();
            for(int bit=1;bit<=128 && dest<length;bit<<=1){
                if((flags&bit)!=0){
                    Require(length-dest>=unit,"末尾像素不完整");
                    for(int j=0;j<unit;j++)output[dest++]=(byte)Next();
                }else{
                    int word=Next()|Next()<<8,distance=(word>>4)*unit, count=((word&15)+min)*unit;
                    Require(distance>0 && distance<=dest && count<=length-dest,"LZ 回溯范围错误");
                    for(int j=0;j<count;j++,dest++)output[dest]=output[dest-distance];
                }
            }
        }
        Require(!exactEnd || pos == size, "压缩区尾部存在未消费的字节。");
        return output;
    }

    internal static byte[] ExpandGallery(byte[] data, int expected)
    {
        const int header = 32;
        Require(data.Length >= header + 8 && (I(data, header + 4) ^ I(Mask, 4)) == expected, "CGTABLE 展开长度与表不符。");
        return Expand(data, header, data.Length - header, masked: true, exactEnd: true);
    }

    internal static IReadOnlySet<string> Album(string path)
    {
        byte[] b=File.ReadAllBytes(path);
        Require(b.Length>=40 && b.AsSpan(0,8).SequenceEqual("CGTABLE\0"u8),"CGTABLE 签名不符");
        int count=I(b,16);
        var decoded=Expand(b,32,b.Length-32,true);
        Require(count>0 && decoded.Length==36L*count,"CGTABLE 记录宽度不符");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<count;i++){
            int at=i*36,n=Array.IndexOf(decoded,(byte)0,at,32)-at;
            Require(n>0,"鉴赏条目名不完整");
            names.Add(DataJson.Japanese.GetString(decoded,at,n));
        }
        return names;
    }
    internal static byte[] Scene(byte[] b,int start,int length,string registry)
    {
        Require(start>=0 && length>=464 && start<=b.Length-length && I(b,start)==464,"场景头不符");
        int compiler=I(b,start+4), offset=I(b,start+32), plain=I(b,start+36), packed=I(b,start+40);
        Require(offset>=464 && packed>=8 && offset<=length-packed,"场景字节码越界");
        Require((I(b,start+offset+4)^I(Mask,4))==plain,"场景内外展开长度不同");
        var bytes=Expand(b,start+offset,packed,true);
        Require(bytes.Length==plain,"场景展开长度不符");
        void Apply(int first,int n,string hex){
            var key=Convert.FromHexString(hex);
            for(int i=0;i<n && first+i<plain;i++)bytes[first+i]^=key[i%key.Length];
        }
        if(compiler==110002 && registry.Equals(@"KEY\CLANNAD_FV",StringComparison.OrdinalIgnoreCase))
            Apply(256,257,"af2ffb6baf3077178748fe2c681ab9f0");
        else if(compiler==1110002 && registry==@"KEY\リトルバスターズ！ＥＸ"){
            Apply(256,128,"a828fd71b423641596488a43620eadf0");Apply(384,128,"ded94a18af231d9aac232548d8d48fa7");
            Apply(512,16,"def1b7691b00798f3a6baf0bbada2257");Apply(528,113,"76f1b7691b00798f3a6baf0bbada2257");
        }else Require(compiler==10002,"未验证的编译器与 REGNAME 组合");
        return bytes;
    }
}
